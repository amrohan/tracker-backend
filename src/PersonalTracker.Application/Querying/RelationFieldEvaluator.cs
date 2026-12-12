namespace PersonalTracker.Application.Querying;

public interface IRelationFieldEvaluator
{
    Task ApplyAsync(
        Guid userId,
        IReadOnlyList<Field> fields,
        IReadOnlyList<RecordRow> rows,
        CancellationToken ct);
}

public sealed class RelationFieldEvaluator(
    IFieldRepository fields,
    IRecordRepository records,
    IFieldTypeRegistry registry) : IRelationFieldEvaluator
{
    public async Task ApplyAsync(
        Guid userId,
        IReadOnlyList<Field> collectionFields,
        IReadOnlyList<RecordRow> rows,
        CancellationToken ct)
    {
        var computedFields = collectionFields
            .Where(field => field.Type is FieldType.Lookup or FieldType.Rollup)
            .ToList();
        if (computedFields.Count == 0 || rows.Count == 0) return;

        var relationFields = computedFields.ToDictionary(
            field => field.Key,
            field => collectionFields.FirstOrDefault(candidate =>
                candidate.Name.Equals(field.Config.RelationFieldName, StringComparison.OrdinalIgnoreCase)));
        var relationTargets = relationFields
            .Where(pair => pair.Value?.Config.TargetCollectionId is not null)
            .ToDictionary(pair => pair.Key, pair => pair.Value!.Config.TargetCollectionId!.Value);
        var targetFieldsByCollection = new Dictionary<Guid, List<Field>>();
        foreach (var targetCollectionId in relationTargets.Values.Distinct())
            targetFieldsByCollection[targetCollectionId] =
                await fields.ListByCollectionAsync(targetCollectionId, track: false, ct);

        var targetFields = new Dictionary<string, Field>(StringComparer.Ordinal);
        foreach (var computedField in computedFields)
        {
            if (!relationTargets.TryGetValue(computedField.Key, out var collectionId)) continue;
            var targetField = targetFieldsByCollection[collectionId]
                .FirstOrDefault(candidate => candidate.Key == computedField.Config.TargetFieldKey);
            if (targetField is not null) targetFields[computedField.Key] = targetField;
        }

        var relationKeys = relationFields.Values.Where(field => field is not null)
            .Select(field => field!.Key).Distinct(StringComparer.Ordinal).ToList();
        var ids = rows.SelectMany(row => relationKeys
                .Where(key => row.Get(key) is not null)
                .SelectMany(key => JsonValues.Strings(row.Get(key)!.Value)))
            .Select(value => Guid.TryParse(value, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();
        var relatedRecords = ids.Count == 0
            ? []
            : await records.GetByIdsAsync(userId, ids, ct);
        var relatedValues = relatedRecords.ToDictionary(
            record => record.Id,
            record => (record.CollectionId, Values: RecordData.Parse(record.Data)));

        foreach (var row in rows)
        foreach (var computedField in computedFields)
        {
            if (!relationFields.TryGetValue(computedField.Key, out var relationField) ||
                relationField is null ||
                !targetFields.TryGetValue(computedField.Key, out var targetField) ||
                !relationTargets.TryGetValue(computedField.Key, out var targetCollectionId))
                continue;

            var related = row.Get(relationField.Key) is { } relationValue
                ? JsonValues.Strings(relationValue)
                    .Select(value => Guid.TryParse(value, out var id) && relatedValues.TryGetValue(id, out var target)
                        && target.CollectionId == targetCollectionId
                        ? (Found: true, Values: target.Values)
                        : (Found: false, Values: (Dictionary<string, JsonElement>?)null))
                    .Where(item => item.Found && item.Values is not null)
                    .Select(item => item.Values!)
                    .ToList()
                : [];

            if (computedField.Type == FieldType.Lookup)
                ApplyLookup(row, computedField, targetField, related);
            else
                ApplyRollup(row, computedField, targetField, related);
        }
    }

    private void ApplyLookup(
        RecordRow row,
        Field computedField,
        Field targetField,
        IReadOnlyList<Dictionary<string, JsonElement>> related)
    {
        var values = related
            .Where(data => data.TryGetValue(targetField.Key, out var value) && !JsonValues.IsEmpty(value))
            .Select(data => data[targetField.Key])
            .ToList();

        if (computedField.Config.RelationIsMultiple == true)
        {
            var displayValues = values
                .Select(value => registry.Get(targetField.Type).ToDisplayText(value, targetField))
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .ToList();
            if (displayValues.Count > 0)
                row.Values[computedField.Key] = JsonSerializer.SerializeToElement(displayValues, JsonDefaults.Options);
            return;
        }

        if (values.Count == 0) return;
        if (targetField.Type == FieldType.RichText)
        {
            var text = registry.Get(targetField.Type).ToDisplayText(values[0], targetField);
            if (!string.IsNullOrWhiteSpace(text))
                row.Values[computedField.Key] = JsonSerializer.SerializeToElement(text, JsonDefaults.Options);
            return;
        }

        row.Values[computedField.Key] = values[0].Clone();
    }

    private static void ApplyRollup(
        RecordRow row,
        Field computedField,
        Field targetField,
        IReadOnlyList<Dictionary<string, JsonElement>> related)
    {
        var values = related
            .Where(data => data.TryGetValue(targetField.Key, out var value) && !JsonValues.IsEmpty(value))
            .Select(data => data[targetField.Key])
            .ToList();
        object? result = computedField.Config.RollupAggregation switch
        {
            AggregationType.Count => values.Count,
            AggregationType.Sum => Sum(values),
            AggregationType.Average => Average(values),
            AggregationType.Min => Extremum(values, computedField.Config.ComputedValueKind, minimum: true),
            AggregationType.Max => Extremum(values, computedField.Config.ComputedValueKind, minimum: false),
            _ => null
        };
        if (result is not null)
            row.Values[computedField.Key] = JsonSerializer.SerializeToElement(result, JsonDefaults.Options);
    }

    private static decimal? Sum(IEnumerable<JsonElement> values)
    {
        try
        {
            var numbers = values.Select(value => JsonValues.TryGetDecimal(value, out var number) ? number : (decimal?)null)
                .Where(number => number.HasValue)
                .Select(number => number!.Value)
                .ToList();
            return numbers.Count == 0 ? null : numbers.Sum();
        }
        catch (OverflowException) { return null; }
    }

    private static decimal? Average(IEnumerable<JsonElement> values)
    {
        try
        {
            var numbers = values.Select(value => JsonValues.TryGetDecimal(value, out var number) ? number : (decimal?)null)
                .Where(number => number.HasValue)
                .Select(number => number!.Value)
                .ToList();
            return numbers.Count == 0 ? null : numbers.Average();
        }
        catch (OverflowException) { return null; }
    }

    private static object? Extremum(
        IReadOnlyList<JsonElement> values,
        ValueKind? kind,
        bool minimum)
    {
        if (kind == ValueKind.Number)
        {
            var numbers = values.Select(value => JsonValues.TryGetDecimal(value, out var number) ? number : (decimal?)null)
                .Where(number => number.HasValue)
                .Select(number => number!.Value)
                .ToList();
            return numbers.Count == 0 ? null : minimum ? numbers.Min() : numbers.Max();
        }
        if (kind == ValueKind.Date)
        {
            var dates = values.Select(value => JsonValues.TryGetDate(value, out var date) ? date : (DateOnly?)null)
                .Where(date => date.HasValue)
                .Select(date => date!.Value)
                .ToList();
            var result = dates.Count == 0 ? (DateOnly?)null : minimum ? dates.Min() : dates.Max();
            return result?.ToString(JsonValues.DateFormat, System.Globalization.CultureInfo.InvariantCulture);
        }
        if (kind == ValueKind.DateTime)
        {
            var dates = values.Select(value => JsonValues.TryGetInstant(value, out var date) ? date : (DateTime?)null)
                .Where(date => date.HasValue)
                .Select(date => date!.Value)
                .ToList();
            var result = dates.Count == 0 ? (DateTime?)null : minimum ? dates.Min() : dates.Max();
            return result?.ToString(JsonValues.InstantFormat, System.Globalization.CultureInfo.InvariantCulture);
        }
        return null;
    }
}
