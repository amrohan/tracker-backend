using System.Text.Json;

namespace PersonalTracker.Application.Common;

/// <summary>
/// Validation, normalization, and summary helpers for grouped checklist field values
/// (e.g. TV seasons/episodes, course modules/lessons, project phases/tasks).
/// </summary>
public static class ChecklistContent
{
    public const string DocumentType = "checklist";
    public const int MaxGroups = 200;
    public const int MaxItemsPerGroup = 500;
    public const int MaxTotalItems = 5000;
    public const int MaxTitleLength = 200;
    public const int MaxNotesLength = 4000;
    public const int MaxIdLength = 100;

    public static bool IsChecklistDocument(JsonElement value) =>
        value.ValueKind == JsonValueKind.Object &&
        value.TryGetProperty("type", out var typeProp) &&
        typeProp.ValueKind == JsonValueKind.String &&
        string.Equals(typeProp.GetString(), DocumentType, StringComparison.Ordinal);

    public static JsonElement? NormalizeAndValidate(JsonElement value, out string? error)
    {
        error = null;
        if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return null;

        if (!IsChecklistDocument(value))
        {
            error = "Checklist value must be a valid checklist document.";
            return null;
        }

        if (!value.TryGetProperty("groups", out var groupsProp) || groupsProp.ValueKind != JsonValueKind.Array)
        {
            error = "Checklist must contain a groups array.";
            return null;
        }

        var normalizedGroups = new List<object>();
        var totalItems = 0;

        foreach (var groupEl in groupsProp.EnumerateArray())
        {
            if (normalizedGroups.Count >= MaxGroups)
            {
                error = $"A checklist can have at most {MaxGroups} groups.";
                return null;
            }

            if (groupEl.ValueKind != JsonValueKind.Object)
            {
                error = "Each checklist group must be an object.";
                return null;
            }

            var groupId = ReadString(groupEl, "id", MaxIdLength) ?? Guid.NewGuid().ToString("N");
            var groupTitle = ReadString(groupEl, "title", MaxTitleLength);
            if (string.IsNullOrWhiteSpace(groupTitle))
            {
                error = "Each group must have a title.";
                return null;
            }

            var normalizedItems = new List<object>();
            if (groupEl.TryGetProperty("items", out var itemsProp))
            {
                if (itemsProp.ValueKind != JsonValueKind.Array)
                {
                    error = "Each group's items must be an array.";
                    return null;
                }

                foreach (var itemEl in itemsProp.EnumerateArray())
                {
                    if (normalizedItems.Count >= MaxItemsPerGroup)
                    {
                        error = $"A group can have at most {MaxItemsPerGroup} items.";
                        return null;
                    }
                    if (totalItems >= MaxTotalItems)
                    {
                        error = $"A checklist can have at most {MaxTotalItems} items total.";
                        return null;
                    }
                    if (itemEl.ValueKind != JsonValueKind.Object)
                    {
                        error = "Each checklist item must be an object.";
                        return null;
                    }

                    var itemId = ReadString(itemEl, "id", MaxIdLength) ?? Guid.NewGuid().ToString("N");
                    var itemTitle = ReadString(itemEl, "title", MaxTitleLength);
                    if (string.IsNullOrWhiteSpace(itemTitle))
                    {
                        error = "Each item must have a title.";
                        return null;
                    }

                    var isChecked = itemEl.TryGetProperty("checked", out var checkedProp) &&
                                    checkedProp.ValueKind == JsonValueKind.True;

                    var watchedDate = ReadOptionalDate(itemEl, "watchedDate");
                    var rating = ReadOptionalRating(itemEl, "rating");
                    var notes = ReadString(itemEl, "notes", MaxNotesLength);

                    normalizedItems.Add(new Dictionary<string, object?>
                    {
                        ["id"] = itemId,
                        ["title"] = itemTitle.Trim(),
                        ["checked"] = isChecked,
                        ["watchedDate"] = watchedDate,
                        ["rating"] = rating,
                        ["notes"] = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim()
                    });
                    totalItems++;
                }
            }

            normalizedGroups.Add(new Dictionary<string, object?>
            {
                ["id"] = groupId,
                ["title"] = groupTitle.Trim(),
                ["items"] = normalizedItems
            });
        }

        if (normalizedGroups.Count == 0)
            return null;

        var doc = new Dictionary<string, object?>
        {
            ["type"] = DocumentType,
            ["groups"] = normalizedGroups
        };
        return JsonSerializer.SerializeToElement(doc, JsonDefaults.Options);
    }

    public static string? ToSummaryText(JsonElement value)
    {
        if (!IsChecklistDocument(value) ||
            !value.TryGetProperty("groups", out var groupsProp) ||
            groupsProp.ValueKind != JsonValueKind.Array)
            return null;

        var total = 0;
        var done = 0;
        foreach (var groupEl in groupsProp.EnumerateArray())
        {
            if (groupEl.ValueKind != JsonValueKind.Object ||
                !groupEl.TryGetProperty("items", out var itemsProp) ||
                itemsProp.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var itemEl in itemsProp.EnumerateArray())
            {
                if (itemEl.ValueKind != JsonValueKind.Object) continue;
                total++;
                if (itemEl.TryGetProperty("checked", out var checkedProp) &&
                    checkedProp.ValueKind == JsonValueKind.True)
                    done++;
            }
        }

        if (total == 0) return null;
        var percent = (int)Math.Round(done * 100.0 / total);
        return $"{done}/{total} ({percent}%)";
    }

    private static string? ReadString(JsonElement obj, string propName, int maxLength)
    {
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.String)
            return null;
        var s = prop.GetString();
        if (s is null) return null;
        return s.Length > maxLength ? s[..maxLength] : s;
    }

    private static string? ReadOptionalDate(JsonElement obj, string propName)
    {
        var raw = ReadString(obj, propName, 32)?.Trim();
        if (string.IsNullOrEmpty(raw)) return null;
        return DateOnly.TryParse(raw, out var date)
            ? date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : null;
    }

    private static decimal? ReadOptionalRating(JsonElement obj, string propName)
    {
        if (!obj.TryGetProperty(propName, out var prop) || prop.ValueKind != JsonValueKind.Number)
            return null;
        if (!prop.TryGetDecimal(out var num)) return null;
        return num is >= 0 and <= 10 ? num : null;
    }
}
