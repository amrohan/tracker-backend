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
}
