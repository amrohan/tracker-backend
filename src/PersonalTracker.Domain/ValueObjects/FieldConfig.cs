using System.Text.Json;
using PersonalTracker.Domain.Enums;

namespace PersonalTracker.Domain.ValueObjects;

/// <summary>Type-specific configuration of a field. Only the properties relevant to the type are used.</summary>
public sealed class FieldConfig
{
    public List<string>? Options { get; set; }
    public Guid? TargetCollectionId { get; set; }
    public string? Currency { get; set; }
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public string? Placeholder { get; set; }
    public JsonElement? DefaultValue { get; set; }
    public string? Formula { get; set; }
    public FormulaResultType? FormulaResultType { get; set; }
    public string? RelationFieldName { get; set; }
    public string? TargetFieldKey { get; set; }
    public AggregationType? RollupAggregation { get; set; }
    public FieldType? TargetFieldType { get; set; }
    public ValueKind? ComputedValueKind { get; set; }
    public bool? RelationIsMultiple { get; set; }
    public bool? UseGrouping { get; set; }
    public string? GroupLabel { get; set; }
    public string? ItemLabel { get; set; }
    public string? DoneLabel { get; set; }
}
