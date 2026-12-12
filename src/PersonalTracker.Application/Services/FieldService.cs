using PersonalTracker.Application.Formula;
using System.Text.RegularExpressions;

namespace PersonalTracker.Application.Services;

public sealed class FieldService(
    ICurrentUser user,
    ICollectionRepository collections,
    IFieldRepository fields,
    IRecordRepository records,
    IFieldTypeRegistry registry,
    FieldBuilder fieldBuilder,
    RelationFieldConfigValidator relationFieldConfigValidator,
    IUnitOfWork uow,
    TimeProvider clock) : IFieldService
{
    public async Task<FieldDto> AddAsync(Guid collectionId, FieldInput input, CancellationToken ct)
    {
        var userId = user.Id;
        _ = await collections.GetAsync(collectionId, userId, includeFields: false, track: false, ct)
            ?? throw new NotFoundException("Collection not found.");

        var siblings = await fields.ListByCollectionAsync(collectionId, track: true, ct);
        if (siblings.Count >= Limits.MaxFieldsPerCollection)
            throw new ConflictException($"A collection can have at most {Limits.MaxFieldsPerCollection} fields.");

        var errors = new ErrorBag();
        var context = new ConfigContext(collectionId, await collections.GetIdsAsync(userId, ct));
        var sortOrder = siblings.Count == 0 ? 0 : siblings.Max(f => f.SortOrder) + 1;
        var field = fieldBuilder.Build(collectionId, input, sortOrder, siblings, context, errors, clock.GetUtcNow().UtcDateTime);
        await relationFieldConfigValidator.ValidateAndNormalizeAsync(siblings.Append(field).ToList(), errors, ct);
        errors.ThrowIfAny();
        _ = FormulaProgram.Compile(siblings.Append(field).ToList());

        if (field.IsTitle)
            foreach (var sibling in siblings) sibling.IsTitle = false;

        await fields.AddAsync(field, ct);
        await uow.SaveChangesAsync(ct);
        return CollectionMapper.ToDto(field);
    }

    public async Task<FieldDto> UpdateAsync(Guid fieldId, UpdateFieldRequest request, CancellationToken ct)
    {
        var userId = user.Id;
        var field = await fields.GetAsync(fieldId, userId, ct) ?? throw new NotFoundException("Field not found.");
        var siblings = await fields.ListByCollectionAsync(field.CollectionId, track: true, ct);
        var errors = new ErrorBag();

        if (request.Name is not null)
        {
            var name = Rules.Required(request.Name, 80, "name", "Field name", errors);
            if (name.Length > 0 && siblings.Any(s => s.Id != field.Id && string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)))
                errors.Add("name", $"A field named '{name}' already exists.");
            var oldName = field.Name;
            field.Name = name; // the immutable Key is untouched, so stored values stay attached
            foreach (var formulaField in siblings.Where(s => s.Type == FieldType.Formula))
            {
                var formula = formulaField.Config.Formula;
                if (formula is null) continue;
                var renamedFormula = Regex.Replace(
                    formula,
                    "\\{\\s*" + Regex.Escape(oldName) + "\\s*\\}",
                    _ => $"{{{name}}}",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (renamedFormula == formula) continue;
                formulaField.Config = new FieldConfig
                {
                    Formula = renamedFormula,
                    FormulaResultType = formulaField.Config.FormulaResultType
                };
            }
            foreach (var computedField in siblings.Where(s => s.Type is FieldType.Lookup or FieldType.Rollup))
            {
                if (!string.Equals(computedField.Config.RelationFieldName, oldName, StringComparison.OrdinalIgnoreCase))
                    continue;
                computedField.Config = new FieldConfig
                {
                    RelationFieldName = name,
                    TargetFieldKey = computedField.Config.TargetFieldKey,
                    RollupAggregation = computedField.Config.RollupAggregation,
                    TargetFieldType = computedField.Config.TargetFieldType,
                    ComputedValueKind = computedField.Config.ComputedValueKind,
                    RelationIsMultiple = computedField.Config.RelationIsMultiple
                };
            }
        }
        if (request.Description is not null)
            field.Description = Rules.Optional(request.Description, 300, "description", "Description", errors);

        var oldType = field.Type;
        var newType = request.Type ?? oldType;
        var typeChanged = newType != oldType;
        if (typeChanged && (!Enum.IsDefined(newType) || !FieldTypeConversions.CanConvert(oldType, newType)))
        {
            errors.Add("type", $"A {registry.Get(oldType).Label} field cannot be changed to another type here. Add a new field instead.");
            errors.ThrowIfAny();
        }

        var handler = registry.Get(newType);
        List<(TrackerRecord Record, JsonDocument Doc)>? conversions = null;

        if (typeChanged || request.Config is not null)
        {
            var context = new ConfigContext(field.CollectionId, await collections.GetIdsAsync(userId, ct));
            var normalized = handler.NormalizeConfig(request.Config ?? field.Config, context, errors);

            if (!typeChanged && handler.IsReference && normalized.TargetCollectionId != field.Config.TargetCollectionId)
            {
                var existing = await records.ListByCollectionAsync(field.CollectionId, userId, track: false, ct);
                if (existing.Any(r => RecordData.Parse(r.Data).TryGetValue(field.Key, out var v) && !JsonValues.IsEmpty(v)))
                    errors.Add("config.targetCollectionId", "This reference already has values, so its target collection cannot change.");
            }

            field.Config = normalized;
            field.Type = newType;

            if (typeChanged)
                conversions = await ConvertExistingValuesAsync(field, handler, userId, errors, ct);
        }

        if (request.Aggregation is { } aggregation)
        {
            if (newType is FieldType.Lookup or FieldType.Rollup)
                field.Aggregation = aggregation;
            else if (aggregation != AggregationType.None && !handler.AggregationsFor(field).Contains(aggregation))
                errors.Add("aggregation", $"{aggregation} is not available for {handler.Label} fields.");
            else
                field.Aggregation = aggregation;
        }
        else if (newType is not (FieldType.Lookup or FieldType.Rollup) &&
                 field.Aggregation != AggregationType.None &&
                 !handler.AggregationsFor(field).Contains(field.Aggregation))
        {
            field.Aggregation = AggregationType.None; // the old aggregation no longer applies to the new type
        }

        if (request.Required is { } required)
            field.Required = required && newType is not (FieldType.Boolean or FieldType.Formula or FieldType.Lookup or FieldType.Rollup);
        if (request.ShowInList is { } showInList) field.ShowInList = showInList;
        if (request.IsTitle is { } isTitle)
        {
            if (isTitle && newType is (FieldType.Formula or FieldType.Lookup or FieldType.Rollup))
                errors.Add("isTitle", "A computed field cannot be the record title.");
            else
            {
                if (isTitle)
                    foreach (var sibling in siblings.Where(s => s.Id != field.Id)) sibling.IsTitle = false;
                field.IsTitle = isTitle;
            }
        }

        await relationFieldConfigValidator.ValidateAndNormalizeAsync(siblings, errors, ct);
        errors.ThrowIfAny();
        _ = FormulaProgram.Compile(siblings);

        if (conversions is not null)
            foreach (var (record, doc) in conversions)
            {
                var tracked = await records.GetAsync(record.Id, userId, track: true, ct);
                if (tracked is null) continue;
                tracked.Data = doc;
                tracked.Version++;
            }

        await uow.SaveChangesAsync(ct);
        return CollectionMapper.ToDto(field);
    }

    public async Task DeleteAsync(Guid fieldId, CancellationToken ct)
    {
        var userId = user.Id;
        var field = await fields.GetAsync(fieldId, userId, ct) ?? throw new NotFoundException("Field not found.");
        var ownedCollectionIds = await collections.GetIdsAsync(userId, ct);
        var ownedFields = await fields.ListByCollectionsAsync(ownedCollectionIds, ct);
        var dependentComputedFields = ownedFields
            .Where(candidate => candidate.Type is FieldType.Lookup or FieldType.Rollup)
            .Where(computed =>
            {
                var relation = ownedFields.FirstOrDefault(candidate =>
                    candidate.CollectionId == computed.CollectionId &&
                    candidate.Type is FieldType.Reference or FieldType.MultiReference &&
                    string.Equals(candidate.Name, computed.Config.RelationFieldName, StringComparison.OrdinalIgnoreCase));
                return relation?.Config.TargetCollectionId == field.CollectionId &&
                       string.Equals(computed.Config.TargetFieldKey, field.Key, StringComparison.Ordinal);
            })
            .ToList();
        if (dependentComputedFields.Count > 0)
            throw new ConflictException(
                $"This field is used by computed fields ({string.Join(", ", dependentComputedFields.Select(f => f.Name))}). Remove those fields first.");

        // Strip the field's values from every record so no orphaned data is left behind.
        var collectionRecords = await records.ListByCollectionAsync(field.CollectionId, userId, track: true, ct);
        foreach (var record in collectionRecords)
        {
            var data = RecordData.Parse(record.Data);
            if (!data.Remove(field.Key)) continue;
            record.Data = RecordData.ToDocument(data);
            record.Version++;
        }

        var remaining = (await fields.ListByCollectionAsync(field.CollectionId, track: true, ct))
            .Where(f => f.Id != field.Id)
            .OrderBy(f => f.SortOrder)
            .ToList();
        var relationErrors = new ErrorBag();
        await relationFieldConfigValidator.ValidateAndNormalizeAsync(remaining, relationErrors, ct);
        relationErrors.ThrowIfAny();
        _ = FormulaProgram.Compile(remaining);
        for (var i = 0; i < remaining.Count; i++) remaining[i].SortOrder = i;

        fields.Remove(field);
        await uow.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<FieldDto>> ReorderAsync(Guid collectionId, ReorderFieldsRequest request, CancellationToken ct)
    {
        var userId = user.Id;
        _ = await collections.GetAsync(collectionId, userId, includeFields: false, track: false, ct)
            ?? throw new NotFoundException("Collection not found.");

        var list = await fields.ListByCollectionAsync(collectionId, track: true, ct);
        var ids = request.FieldIds ?? new List<Guid>();
        if (ids.Count != list.Count || ids.Distinct().Count() != ids.Count || !list.All(f => ids.Contains(f.Id)))
            throw new RequestValidationException(new Dictionary<string, string[]>
            {
                ["fieldIds"] = ["Provide every field of the collection exactly once."]
            });

        for (var i = 0; i < ids.Count; i++)
            list.First(f => f.Id == ids[i]).SortOrder = i;

        await uow.SaveChangesAsync(ct);
        return list.OrderBy(f => f.SortOrder).Select(CollectionMapper.ToDto).ToList();
    }

    /// <summary>Re-validates stored values against the new type; returns the rewritten records (if any).</summary>
    private async Task<List<(TrackerRecord Record, JsonDocument Doc)>> ConvertExistingValuesAsync(
        Field field, IFieldTypeHandler handler, Guid userId, ErrorBag errors, CancellationToken ct)
    {
        var changes = new List<(TrackerRecord, JsonDocument)>();
        var invalid = 0;
        var existing = await records.ListByCollectionAsync(field.CollectionId, userId, track: false, ct);

        foreach (var record in existing)
        {
            var data = RecordData.Parse(record.Data);
            if (!data.TryGetValue(field.Key, out var value) || JsonValues.IsEmpty(value)) continue;

            var normalized = handler.NormalizeValue(value, field, value, out var error);
            if (error is not null || normalized is null) { invalid++; continue; }

            var rewritten = JsonSerializer.SerializeToElement(normalized, JsonDefaults.Options);
            if (rewritten.GetRawText() == value.GetRawText()) continue;
            data[field.Key] = rewritten;
            changes.Add((record, RecordData.ToDocument(data)));
        }

        if (invalid > 0)
            errors.Add("type", $"{invalid} record(s) contain values that do not fit the {handler.Label} type. Fix or clear them first.");
        return changes;
    }
}
