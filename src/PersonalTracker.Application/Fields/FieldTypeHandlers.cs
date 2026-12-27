using System.Globalization;

namespace PersonalTracker.Application.Fields;

public abstract class FieldTypeHandlerBase : IFieldTypeHandler
{
    private static readonly AggregationType[] CountOnly = [AggregationType.Count];

    public abstract FieldType Type { get; }
    public abstract string Label { get; }
    public abstract ValueKind Kind { get; }
    public virtual ValueKind KindFor(Field field) => Kind;

    public virtual bool IsReference => false;
    public virtual bool IsSearchable => Kind is not (ValueKind.Boolean or ValueKind.DateTime);
    public virtual bool IsSearchableFor(Field field) => IsSearchable;
    public virtual IReadOnlyList<AggregationType> Aggregations => CountOnly;
    public virtual IReadOnlyList<AggregationType> AggregationsFor(Field field) => Aggregations;

    public virtual FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors) => new();

    public abstract object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error);

    public virtual string? ToDisplayText(JsonElement value, Field field) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        JsonValueKind.True => "Yes",
        JsonValueKind.False => "No",
        JsonValueKind.Array => string.Join(", ", JsonValues.Strings(value)),
        _ => null
    };
}

// ---------------------------------------------------------------- text-like

public sealed class TextFieldHandler(FieldType type, string label, int maxLength) : FieldTypeHandlerBase
{
    public override FieldType Type => type;
    public override string Label => label;
    public override ValueKind Kind => ValueKind.Text;

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        string raw;
        if (value.ValueKind == JsonValueKind.String)
            raw = value.GetString()!;
        else if (RichTextContent.IsRichTextDocument(value))
            raw = RichTextContent.ExtractPlainText(value);
        else
        {
            error = "Must be text.";
            return null;
        }

        var s = raw.Trim();
        if (s.Length == 0) return null;
        if (s.Length > maxLength) { error = $"Must be at most {maxLength} characters."; return null; }
        return s;
    }
}

public sealed class RichTextFieldHandler : FieldTypeHandlerBase
{
    public override FieldType Type => FieldType.RichText;
    public override string Label => "Rich text";
    public override ValueKind Kind => ValueKind.Text;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var placeholder = input?.Placeholder?.Trim();
        if (string.IsNullOrEmpty(placeholder)) placeholder = null;
        else if (placeholder.Length > 160)
            errors.Add("config.placeholder", "Placeholder must be at most 160 characters.");

        JsonElement? defaultValue = null;
        if (input?.DefaultValue is { } rawDefault && !JsonValues.IsEmpty(rawDefault))
        {
            var normalized = RichTextContent.NormalizeAndValidate(rawDefault, out var err);
            if (err is not null) errors.Add("config.defaultValue", err);
            else defaultValue = normalized;
        }

        return new FieldConfig
        {
            Placeholder = placeholder,
            DefaultValue = defaultValue
        };
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error) =>
        RichTextContent.NormalizeAndValidate(value, out error);

    public override string? ToDisplayText(JsonElement value, Field field)
    {
        var text = RichTextContent.ExtractPlainText(value);
        return text.Length > 0 ? text : null;
    }
}

public sealed class ChecklistFieldHandler : FieldTypeHandlerBase
{
    public override FieldType Type => FieldType.Checklist;
    public override string Label => "Checklist";
    public override ValueKind Kind => ValueKind.Text;
    public override bool IsSearchable => false;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors) => new()
    {
        GroupLabel = CleanLabel(input?.GroupLabel, "config.groupLabel", errors),
        ItemLabel = CleanLabel(input?.ItemLabel, "config.itemLabel", errors),
        DoneLabel = CleanLabel(input?.DoneLabel, "config.doneLabel", errors)
    };

    private static string? CleanLabel(string? raw, string errorKey, ErrorBag errors)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > 40)
        {
            errors.Add(errorKey, "Label must be at most 40 characters.");
            return trimmed[..40];
        }
        return trimmed;
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error) =>
        ChecklistContent.NormalizeAndValidate(value, out error);

    public override string? ToDisplayText(JsonElement value, Field field) =>
        ChecklistContent.ToSummaryText(value);
}

public sealed class UrlFieldHandler : FieldTypeHandlerBase
{
    public override FieldType Type => FieldType.Url;
    public override string Label => "URL";
    public override ValueKind Kind => ValueKind.Text;

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        if (value.ValueKind != JsonValueKind.String) { error = "Must be a URL."; return null; }
        var s = value.GetString()!.Trim();
        if (s.Length == 0) return null;
        if (s.Length > 2048) { error = "Must be at most 2048 characters."; return null; }
        // Only http/https: rejects javascript:, data:, file: etc. which would be XSS vectors when rendered as links.
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
        {
            error = "Enter a full web address starting with http:// or https://.";
            return null;
        }
        return s;
    }
}

public sealed class FormulaFieldHandler : FieldTypeHandlerBase
{
    private static readonly AggregationType[] Numeric =
        [AggregationType.Count, AggregationType.Sum, AggregationType.Average, AggregationType.Min, AggregationType.Max];
    private static readonly AggregationType[] CountOnly = [AggregationType.Count];

    public override FieldType Type => FieldType.Formula;
    public override string Label => "Formula";
    public override ValueKind Kind => ValueKind.Number;
    public override IReadOnlyList<AggregationType> Aggregations => Numeric;

    public override ValueKind KindFor(Field field) => field.Config.FormulaResultType switch
    {
        FormulaResultType.Text => ValueKind.Text,
        FormulaResultType.Boolean => ValueKind.Boolean,
        FormulaResultType.Date => ValueKind.Date,
        FormulaResultType.DateTime => ValueKind.DateTime,
        _ => ValueKind.Number
    };

    public override bool IsSearchableFor(Field field) =>
        KindFor(field) is ValueKind.Text or ValueKind.Number or ValueKind.Date;

    public override IReadOnlyList<AggregationType> AggregationsFor(Field field) =>
        KindFor(field) == ValueKind.Number ? Numeric : CountOnly;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var formula = input?.Formula?.Trim();
        if (string.IsNullOrEmpty(formula))
            errors.Add("config.formula", "Enter a formula.");
        else if (formula.Length > 2000)
            errors.Add("config.formula", "A formula can be at most 2,000 characters.");

        var resultType = input?.FormulaResultType ?? FormulaResultType.Number;
        if (!Enum.IsDefined(resultType))
        {
            errors.Add("config.formulaResultType", "Choose a valid formula result type.");
            resultType = FormulaResultType.Number;
        }

        return new FieldConfig { Formula = formula, FormulaResultType = resultType };
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = "Formula fields are read-only.";
        return null;
    }
}

// ---------------------------------------------------------------- numbers

public sealed class NumberFieldHandler(FieldType type, string label, bool isCurrency) : FieldTypeHandlerBase
{
    private const decimal MaxMagnitude = 1_000_000_000_000_000m;
    private static readonly AggregationType[] Numeric =
        [AggregationType.Count, AggregationType.Sum, AggregationType.Average, AggregationType.Min, AggregationType.Max];

    public override FieldType Type => type;
    public override string Label => label;
    public override ValueKind Kind => ValueKind.Number;
    public override IReadOnlyList<AggregationType> Aggregations => Numeric;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var config = new FieldConfig
        {
            Min = input?.Min,
            Max = input?.Max,
            UseGrouping = isCurrency ? null : input?.UseGrouping
        };
        if (isCurrency)
        {
            var code = input?.Currency?.Trim().ToUpperInvariant();
            if (string.IsNullOrEmpty(code)) code = "USD";
            if (code.Length != 3 || !code.All(char.IsAsciiLetterUpper))
                errors.Add("config.currency", "Use a 3-letter currency code such as INR or USD.");
            config.Currency = code;
        }
        if (config.Min is not null && config.Max is not null && config.Min > config.Max)
            errors.Add("config.min", "Minimum cannot be greater than maximum.");
        return config;
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var d))
        {
            error = "Must be a number.";
            return null;
        }
        if (Math.Abs(d) > MaxMagnitude) { error = "This number is too large."; return null; }
        if (isCurrency) d = decimal.Round(d, 2, MidpointRounding.AwayFromZero);
        if (field.Config.Min is { } min && d < min) { error = $"Must be at least {min.ToString(CultureInfo.InvariantCulture)}."; return null; }
        if (field.Config.Max is { } max && d > max) { error = $"Must be at most {max.ToString(CultureInfo.InvariantCulture)}."; return null; }
        return d;
    }
}

public sealed class RatingFieldHandler : FieldTypeHandlerBase
{
    private static readonly AggregationType[] Rating =
        [AggregationType.Count, AggregationType.Average, AggregationType.Min, AggregationType.Max];

    public override FieldType Type => FieldType.Rating;
    public override string Label => "Rating";
    public override ValueKind Kind => ValueKind.Number;
    public override IReadOnlyList<AggregationType> Aggregations => Rating;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var max = input?.Max ?? 5m;
        if (max < 3 || max > 10 || max != decimal.Truncate(max))
        {
            errors.Add("config.max", "Rating scale must be a whole number between 3 and 10.");
            max = 5m;
        }
        return new FieldConfig { Max = max };
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var n)) { error = "Must be a whole number."; return null; }
        if (n == 0) return null; // 0 means "no rating"
        var max = (int)(field.Config.Max ?? 5m);
        if (n < 1 || n > max) { error = $"Must be between 1 and {max}."; return null; }
        return (decimal)n;
    }
}

// ---------------------------------------------------------------- dates

public sealed class DateFieldHandler : FieldTypeHandlerBase
{
    private static readonly AggregationType[] Dates = [AggregationType.Count, AggregationType.Min, AggregationType.Max];

    public override FieldType Type => FieldType.Date;
    public override string Label => "Date";
    public override ValueKind Kind => ValueKind.Date;
    public override IReadOnlyList<AggregationType> Aggregations => Dates;

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        if (!JsonValues.TryGetDate(value, out var date)) { error = "Use the format yyyy-MM-dd."; return null; }
        return date.ToString(JsonValues.DateFormat, CultureInfo.InvariantCulture);
    }
}

public sealed class DateTimeFieldHandler : FieldTypeHandlerBase
{
    private static readonly AggregationType[] Dates = [AggregationType.Count, AggregationType.Min, AggregationType.Max];

    public override FieldType Type => FieldType.DateTime;
    public override string Label => "Date & time";
    public override ValueKind Kind => ValueKind.DateTime;
    public override IReadOnlyList<AggregationType> Aggregations => Dates;

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        if (!JsonValues.TryGetInstant(value, out var utc)) { error = "Enter a valid date and time."; return null; }
        return utc.ToString(JsonValues.InstantFormat, CultureInfo.InvariantCulture);
    }
}

// ---------------------------------------------------------------- boolean

public sealed class BooleanFieldHandler : FieldTypeHandlerBase
{
    public override FieldType Type => FieldType.Boolean;
    public override string Label => "Yes / No";
    public override ValueKind Kind => ValueKind.Boolean;

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        switch (value.ValueKind)
        {
            case JsonValueKind.True: return true;
            case JsonValueKind.False: return false;
            default: error = "Must be true or false."; return null;
        }
    }
}

// ---------------------------------------------------------------- select

public sealed class SelectFieldHandler(bool multiple) : FieldTypeHandlerBase
{
    public override FieldType Type => multiple ? FieldType.MultiSelect : FieldType.Select;
    public override string Label => multiple ? "Multi select" : "Select";
    public override ValueKind Kind => multiple ? ValueKind.MultiChoice : ValueKind.Choice;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var options = (input?.Options ?? new List<string>())
            .Select(o => o?.Trim() ?? string.Empty)
            .Where(o => o.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (options.Count == 0) errors.Add("config.options", "Add at least one option.");
        if (options.Count > 50) errors.Add("config.options", "A field can have at most 50 options.");
        if (options.Any(o => o.Length > 60)) errors.Add("config.options", "Each option must be at most 60 characters.");
        return new FieldConfig { Options = options };
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        var options = field.Config.Options ?? new List<string>();
        // Leniency: a value that is already stored stays valid even if its option was later removed.
        var stored = existing.HasValue
            ? JsonValues.Strings(existing.Value).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? Canonical(string s) =>
            options.FirstOrDefault(o => string.Equals(o, s, StringComparison.OrdinalIgnoreCase))
            ?? (stored.Contains(s) ? s : null);

        if (!multiple)
        {
            if (value.ValueKind != JsonValueKind.String) { error = "Must be one of the options."; return null; }
            var s = value.GetString()!.Trim();
            if (s.Length == 0) return null;
            var canonical = Canonical(s);
            if (canonical is null) { error = $"'{s}' is not one of the options."; return null; }
            return canonical;
        }

        if (value.ValueKind != JsonValueKind.Array) { error = "Must be a list of options."; return null; }
        var result = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) { error = "Every choice must be text."; return null; }
            var s = item.GetString()!.Trim();
            if (s.Length == 0) continue;
            var canonical = Canonical(s);
            if (canonical is null) { error = $"'{s}' is not one of the options."; return null; }
            if (!result.Contains(canonical, StringComparer.OrdinalIgnoreCase)) result.Add(canonical);
        }
        if (result.Count > 100) { error = "Too many choices selected."; return null; }
        return result.Count == 0 ? null : result;
    }
}

// ---------------------------------------------------------------- references

public sealed class ReferenceFieldHandler(bool multiple) : FieldTypeHandlerBase
{
    private static readonly AggregationType[] CountOnly = [AggregationType.Count];

    public override FieldType Type => multiple ? FieldType.MultiReference : FieldType.Reference;
    public override string Label => multiple ? "Multi reference" : "Reference";
    public override ValueKind Kind => multiple ? ValueKind.MultiChoice : ValueKind.Choice;
    public override bool IsReference => true;
    public override IReadOnlyList<AggregationType> Aggregations => CountOnly;

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var target = input?.TargetCollectionId;
        if (target is null || target == Guid.Empty)
            errors.Add("config.targetCollectionId", "Choose the collection to reference.");
        else if (target != context.CollectionId && !context.UserCollectionIds.Contains(target.Value))
            errors.Add("config.targetCollectionId", "The selected collection was not found.");
        return new FieldConfig { TargetCollectionId = target };
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = null;
        if (!multiple)
        {
            if (value.ValueKind != JsonValueKind.String || !Guid.TryParse(value.GetString(), out var id) || id == Guid.Empty)
            {
                error = "Must be a valid record.";
                return null;
            }
            return id.ToString();
        }

        if (value.ValueKind != JsonValueKind.Array) { error = "Must be a list of records."; return null; }
        var ids = new List<string>();
        foreach (var item in value.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String || !Guid.TryParse(item.GetString(), out var id) || id == Guid.Empty)
            {
                error = "Every entry must be a valid record.";
                return null;
            }
            var s = id.ToString();
            if (!ids.Contains(s)) ids.Add(s);
        }
        if (ids.Count > 500) { error = "Too many records selected."; return null; }
        return ids.Count == 0 ? null : ids;
    }

    /// <summary>Raw ids are not human readable; labels are resolved separately.</summary>
    public override string? ToDisplayText(JsonElement value, Field field) => null;
}

public sealed class RelationComputedFieldHandler(bool isRollup) : FieldTypeHandlerBase
{
    private static readonly AggregationType[] Numeric =
        [AggregationType.Count, AggregationType.Sum, AggregationType.Average, AggregationType.Min, AggregationType.Max];
    private static readonly AggregationType[] Dates =
        [AggregationType.Count, AggregationType.Min, AggregationType.Max];
    private static readonly AggregationType[] CountOnly = [AggregationType.Count];

    public override FieldType Type => isRollup ? FieldType.Rollup : FieldType.Lookup;
    public override string Label => isRollup ? "Rollup" : "Lookup";
    public override ValueKind Kind => ValueKind.Text;
    public override IReadOnlyList<AggregationType> Aggregations => Numeric;

    public override ValueKind KindFor(Field field)
    {
        if (!isRollup && field.Config.RelationIsMultiple == true)
            return ValueKind.MultiChoice;
        return field.Config.ComputedValueKind ?? ValueKind.Text;
    }

    public override bool IsSearchableFor(Field field) =>
        KindFor(field) != ValueKind.Boolean && KindFor(field) != ValueKind.DateTime;

    public override IReadOnlyList<AggregationType> AggregationsFor(Field field) => KindFor(field) switch
    {
        ValueKind.Number => Numeric,
        ValueKind.Date or ValueKind.DateTime => Dates,
        _ => CountOnly
    };

    public override FieldConfig NormalizeConfig(FieldConfig? input, ConfigContext context, ErrorBag errors)
    {
        var relationFieldName = input?.RelationFieldName?.Trim();
        if (string.IsNullOrEmpty(relationFieldName))
            errors.Add("config.relationFieldName", "Choose a reference field.");
        else if (relationFieldName.Length > 80)
            errors.Add("config.relationFieldName", "The reference field name is too long.");

        var targetFieldKey = input?.TargetFieldKey?.Trim();
        if (string.IsNullOrEmpty(targetFieldKey))
            errors.Add("config.targetFieldKey", "Choose a field from the referenced collection.");
        else if (targetFieldKey.Length > 120)
            errors.Add("config.targetFieldKey", "The selected target field is invalid.");

        AggregationType? rollupAggregation = null;
        if (isRollup)
        {
            var value = input?.RollupAggregation ?? AggregationType.Count;
            if (value is not (AggregationType.Count or AggregationType.Sum or AggregationType.Average or AggregationType.Min or AggregationType.Max))
                errors.Add("config.rollupAggregation", "Choose a supported rollup aggregation.");
            else
                rollupAggregation = value;
        }

        return new FieldConfig
        {
            RelationFieldName = relationFieldName,
            TargetFieldKey = targetFieldKey,
            RollupAggregation = rollupAggregation
        };
    }

    public override object? NormalizeValue(JsonElement value, Field field, JsonElement? existing, out string? error)
    {
        error = $"{Label} fields are read-only.";
        return null;
    }
}
