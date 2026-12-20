using System.Text.Json;

namespace PersonalTracker.Application.Services;

public sealed class SavedCollectionViewService(
    ICurrentUser user,
    ICollectionRepository collections,
    IFieldRepository fields,
    IFieldTypeRegistry registry,
    ISavedCollectionViewRepository views,
    IUnitOfWork uow,
    TimeProvider clock) : ISavedCollectionViewService
{
    private const int MaxViewsPerCollection = 30;
    private static readonly HashSet<string> SupportedTypes =
        ["table", "kanban", "calendar", "gallery", "timeline"];

    public async Task<IReadOnlyList<SavedCollectionViewDto>> ListAsync(Guid collectionId, CancellationToken ct)
    {
        var userId = user.Id;
        await EnsureCollectionExists(collectionId, userId, ct);
        return (await views.ListAsync(collectionId, userId, ct)).Select(ToDto).ToList();
    }

    public async Task<SavedCollectionViewDto> CreateAsync(
        Guid collectionId, SavedCollectionViewRequest request, CancellationToken ct)
    {
        var userId = user.Id;
        await EnsureCollectionExists(collectionId, userId, ct);
        var existing = await views.ListAsync(collectionId, userId, ct);
        if (existing.Count >= MaxViewsPerCollection)
            throw new ConflictException($"You can save at most {MaxViewsPerCollection} views per collection.");

        var errors = new ErrorBag();
        var name = Rules.Required(request.Name, 80, "name", "Name", errors);
        var collectionFields = await fields.ListByCollectionAsync(collectionId, track: false, ct);
        ValidateConfig(request.Type, request.ConfigJson, collectionFields, errors);
        errors.ThrowIfAny();

        var now = clock.GetUtcNow().UtcDateTime;
        var view = new SavedCollectionView
        {
            CollectionId = collectionId,
            UserId = userId,
            Name = name,
            Type = request.Type,
            ConfigJson = request.ConfigJson,
            CreatedAt = now,
            UpdatedAt = now
        };
        await views.AddAsync(view, ct);
        await uow.SaveChangesAsync(ct);
        return ToDto(view);
    }

    public async Task<SavedCollectionViewDto> UpdateAsync(
        Guid collectionId, Guid id, SavedCollectionViewRequest request, CancellationToken ct)
    {
        var userId = user.Id;
        await EnsureCollectionExists(collectionId, userId, ct);
        var view = await views.GetAsync(id, collectionId, userId, ct)
                   ?? throw new NotFoundException("Saved view not found.");
        var errors = new ErrorBag();
        var name = Rules.Required(request.Name, 80, "name", "Name", errors);
        var collectionFields = await fields.ListByCollectionAsync(collectionId, track: false, ct);
        ValidateConfig(request.Type, request.ConfigJson, collectionFields, errors);
        errors.ThrowIfAny();

        view.Name = name;
        view.Type = request.Type;
        view.ConfigJson = request.ConfigJson;
        view.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        await uow.SaveChangesAsync(ct);
        return ToDto(view);
    }

    public async Task DeleteAsync(Guid collectionId, Guid id, CancellationToken ct)
    {
        var view = await views.GetAsync(id, collectionId, user.Id, ct)
                   ?? throw new NotFoundException("Saved view not found.");
        views.Remove(view);
        await uow.SaveChangesAsync(ct);
    }

    private async Task EnsureCollectionExists(Guid collectionId, Guid userId, CancellationToken ct)
    {
        _ = await collections.GetAsync(collectionId, userId, includeFields: false, track: false, ct)
            ?? throw new NotFoundException("Collection not found.");
    }

    private void ValidateConfig(string type, string configJson, IReadOnlyList<Field> collectionFields, ErrorBag errors)
    {
        if (!SupportedTypes.Contains(type))
        {
            errors.Add("type", "Choose a supported collection view type.");
            return;
        }
        if (string.IsNullOrWhiteSpace(configJson) || configJson.Length > 16_000)
        {
            errors.Add("configJson", "View configuration is required and must be at most 16,000 characters.");
            return;
        }

        JsonDocument document;
        try { document = JsonDocument.Parse(configJson); }
        catch (JsonException)
        {
            errors.Add("configJson", "View configuration must be valid JSON.");
            return;
        }

        using (document)
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                errors.Add("configJson", "View configuration must be a JSON object.");
                return;
            }

            var root = document.RootElement;
            ValidateFieldId(root, "groupByFieldId", collectionFields, errors);
            ValidateFieldId(root, "dateFieldId", collectionFields, errors);
            ValidateFieldId(root, "calendarTitleFieldId", collectionFields, errors);
            ValidateFieldId(root, "calendarHighlightFieldId", collectionFields, errors);
            ValidateFieldId(root, "galleryCoverFieldId", collectionFields, errors);
            ValidateFieldId(root, "sortBy", collectionFields, errors, allowTimestamp: true);

            if (type == "kanban")
            {
                var groupField = TryField(root, "groupByFieldId", collectionFields);
                if (groupField is null)
                    errors.Add("configJson", "Kanban views need a grouping field.");
                else if (registry.Get(groupField.Type).KindFor(groupField) is not (ValueKind.Choice or ValueKind.Boolean))
                    errors.Add("configJson", "Choose a single-choice or boolean field for Kanban columns.");
            }

            if (type is "calendar" or "timeline")
            {
                var dateField = TryField(root, "dateFieldId", collectionFields);
                if (dateField is null)
                    errors.Add("configJson", "Calendar and timeline views need a date field.");
                else if (registry.Get(dateField.Type).KindFor(dateField) is not (ValueKind.Date or ValueKind.DateTime))
                    errors.Add("configJson", "Choose a date or date-time field for this view.");
            }

            if (type == "calendar" &&
                root.TryGetProperty("calendarHighlightFieldId", out var highlightFieldId) &&
                highlightFieldId.ValueKind != JsonValueKind.Null &&
                TryField(root, "calendarHighlightFieldId", collectionFields) is { } highlightField &&
                registry.Get(highlightField.Type).KindFor(highlightField) is not (ValueKind.Choice or ValueKind.Boolean))
                errors.Add("configJson", "Choose a single-choice or boolean field for calendar highlighting.");

            if (type == "gallery" &&
                root.TryGetProperty("galleryCoverFieldId", out var coverFieldId) &&
                coverFieldId.ValueKind != JsonValueKind.Null &&
                TryField(root, "galleryCoverFieldId", collectionFields) is { } coverField &&
                coverField.Type is not FieldType.Url)
                errors.Add("configJson", "Choose a URL field for gallery card covers.");

            if (root.TryGetProperty("calendarFieldIds", out var calendarFields))
            {
                if (calendarFields.ValueKind != JsonValueKind.Array || calendarFields.GetArrayLength() > 3)
                    errors.Add("configJson", "Calendar views can show at most 3 additional fields.");
                else
                {
                    foreach (var item in calendarFields.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String ||
                            !Guid.TryParse(item.GetString(), out var id) ||
                            collectionFields.All(field => field.Id != id))
                        {
                            errors.Add("configJson", "A calendar display field no longer exists.");
                            break;
                        }
                    }
                }
            }

            if (root.TryGetProperty("cardFieldIds", out var cardFields))
            {
                if (cardFields.ValueKind != JsonValueKind.Array || cardFields.GetArrayLength() > 12)
                    errors.Add("configJson", "Gallery views can show at most 12 card fields.");
                else
                {
                    foreach (var item in cardFields.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.String ||
                            !Guid.TryParse(item.GetString(), out var id) ||
                            collectionFields.All(field => field.Id != id))
                        {
                            errors.Add("configJson", "A gallery card field no longer exists.");
                            break;
                        }
                    }
                }
            }

            if (root.TryGetProperty("filters", out var filters) &&
                (filters.ValueKind != JsonValueKind.Array || filters.GetArrayLength() > Limits.MaxFilters))
                errors.Add("configJson", "A saved view has an invalid filter list.");
            else if (root.TryGetProperty("filters", out filters))
            {
                foreach (var filter in filters.EnumerateArray())
                {
                    if (filter.ValueKind != JsonValueKind.Object ||
                        !filter.TryGetProperty("fieldId", out var fieldId) ||
                        fieldId.ValueKind != JsonValueKind.String ||
                        !Guid.TryParse(fieldId.GetString(), out var id) ||
                        collectionFields.All(field => field.Id != id))
                    {
                        errors.Add("configJson", "A saved view contains a filter for a missing field.");
                        break;
                    }
                }
            }
        }
    }

    private static void ValidateFieldId(
        JsonElement root, string property, IReadOnlyList<Field> fields, ErrorBag errors, bool allowTimestamp = false)
    {
        if (!root.TryGetProperty(property, out var value) || value.ValueKind == JsonValueKind.Null ||
            value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(value.GetString()))
            return;
        if (allowTimestamp && value.ValueKind == JsonValueKind.String &&
            value.GetString() is "createdAt" or "updatedAt")
            return;
        if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id) ||
            fields.All(field => field.Id != id))
            errors.Add("configJson", $"The {property} field no longer exists.");
    }

    private static Field? TryField(JsonElement root, string property, IReadOnlyList<Field> fields) =>
        root.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String &&
        Guid.TryParse(value.GetString(), out var id)
            ? fields.FirstOrDefault(field => field.Id == id)
            : null;

    private static SavedCollectionViewDto ToDto(SavedCollectionView view) =>
        new(view.Id, view.CollectionId, view.Name, view.Type, view.ConfigJson, view.CreatedAt, view.UpdatedAt);
}
