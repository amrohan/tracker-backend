namespace PersonalTracker.Application.Fields;

public sealed class RelationFieldConfigValidator(
    IFieldRepository fields,
    IFieldTypeRegistry registry)
{
    public async Task ValidateAndNormalizeAsync(
        IReadOnlyCollection<Field> collectionFields,
        ErrorBag errors,
        CancellationToken ct)
    {
        var targetFields = new Dictionary<Guid, List<Field>>();
        foreach (var computedField in collectionFields.Where(f => f.Type is FieldType.Lookup or FieldType.Rollup))
        {
            var relationName = computedField.Config.RelationFieldName;
            var relation = collectionFields.FirstOrDefault(f =>
                string.Equals(f.Name, relationName, StringComparison.OrdinalIgnoreCase));
            if (relation is null || relation.Type is not (FieldType.Reference or FieldType.MultiReference))
            {
                errors.Add($"fields.{computedField.Name}.config.relationFieldName",
                    "Choose a reference or multi-reference field from this collection.");
                continue;
            }

            if (relation.Config.TargetCollectionId is not { } targetCollectionId)
            {
                errors.Add($"fields.{computedField.Name}.config.relationFieldName",
                    "The selected reference field has no target collection.");
                continue;
            }

            if (!targetFields.TryGetValue(targetCollectionId, out var availableFields))
            {
                availableFields = await fields.ListByCollectionAsync(targetCollectionId, track: false, ct);
                targetFields[targetCollectionId] = availableFields;
            }

            var targetField = availableFields.FirstOrDefault(f =>
                string.Equals(f.Key, computedField.Config.TargetFieldKey, StringComparison.Ordinal));
            if (targetField is null)
            {
                errors.Add($"fields.{computedField.Name}.config.targetFieldKey",
                    "The selected field was not found in the referenced collection.");
                continue;
            }

            if (!IsSupportedTarget(targetField.Type))
            {
                errors.Add($"fields.{computedField.Name}.config.targetFieldKey",
                    "Choose a stored scalar field; references, multi-selects, and computed fields are not supported.");
                continue;
            }

            var targetKind = registry.Get(targetField.Type).KindFor(targetField);
            var multiple = relation.Type == FieldType.MultiReference;
            var resultKind = computedField.Type == FieldType.Lookup && multiple
                ? ValueKind.MultiChoice
                : targetKind;

            if (computedField.Type == FieldType.Rollup)
            {
                var aggregation = computedField.Config.RollupAggregation ?? AggregationType.Count;
                var supported = aggregation switch
                {
                    AggregationType.Count => true,
                    AggregationType.Sum or AggregationType.Average => targetKind == ValueKind.Number,
                    AggregationType.Min or AggregationType.Max =>
                        targetKind is ValueKind.Number or ValueKind.Date or ValueKind.DateTime,
                    _ => false
                };
                if (!supported)
                {
                    errors.Add($"fields.{computedField.Name}.config.rollupAggregation",
                        $"{aggregation} cannot be used with the selected target field.");
                    continue;
                }

                resultKind = aggregation == AggregationType.Count ? ValueKind.Number : targetKind;
            }

            computedField.Config = new FieldConfig
            {
                RelationFieldName = relation.Name,
                TargetFieldKey = targetField.Key,
                RollupAggregation = computedField.Type == FieldType.Rollup
                    ? computedField.Config.RollupAggregation ?? AggregationType.Count
                    : null,
                TargetFieldType = targetField.Type,
                ComputedValueKind = resultKind,
                RelationIsMultiple = multiple
            };

            if (computedField.Aggregation != AggregationType.None &&
                !registry.Get(computedField.Type).AggregationsFor(computedField).Contains(computedField.Aggregation))
                errors.Add($"fields.{computedField.Name}.aggregation",
                    $"{computedField.Aggregation} is not available for this computed field's result type.");
        }
    }

    private static bool IsSupportedTarget(FieldType type) => type is
        FieldType.Text or FieldType.LongText or FieldType.RichText or FieldType.Number or
        FieldType.Currency or FieldType.Date or FieldType.DateTime or FieldType.Boolean or
        FieldType.Select or FieldType.Url or FieldType.Rating;
}
