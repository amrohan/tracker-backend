using System.Text.Json;
using PersonalTracker.Application.Formula;
using PersonalTracker.Domain.Entities;
using PersonalTracker.Domain.Enums;
using PersonalTracker.Domain.Exceptions;
using PersonalTracker.Domain.ValueObjects;
using Xunit;

namespace PersonalTracker.Tests;

public sealed class FormulaProgramTests
{
    [Fact]
    public void Compiles_dependencies_and_computes_formula_fields()
    {
        var amount = NumberField("Amount", "amount");
        var tax = FormulaField("Tax", "tax", "{Amount} * 0.1");
        var total = FormulaField("Total", "total", "{Amount} + {Tax}");
        var program = FormulaProgram.Compile([amount, tax, total]);
        var values = new Dictionary<string, JsonElement>
        {
            ["amount"] = JsonSerializer.SerializeToElement(100m)
        };

        program.Apply(values);

        Assert.Equal(10m, values["tax"].GetDecimal());
        Assert.Equal(110m, values["total"].GetDecimal());
    }

    [Fact]
    public void Supports_typed_text_and_conditional_expressions()
    {
        var name = new Field { Name = "Name", Key = "name", Type = FieldType.Text };
        var greeting = FormulaField("Greeting", "greeting", "IF({Name} = \"Rohan\", CONCAT(\"Hi \", UPPER({Name})), \"Hello\")",
            FormulaResultType.Text);
        var program = FormulaProgram.Compile([name, greeting]);
        var values = new Dictionary<string, JsonElement>
        {
            ["name"] = JsonSerializer.SerializeToElement("Rohan")
        };

        program.Apply(values);

        Assert.Equal("Hi ROHAN", values["greeting"].GetString());
    }

    [Fact]
    public void Rejects_type_mismatches_and_circular_dependencies()
    {
        var amount = NumberField("Amount", "amount");
        var invalid = FormulaField("Invalid", "invalid", "{Amount} + \"text\"");
        Assert.Throws<RequestValidationException>(() => FormulaProgram.Compile([amount, invalid]));

        var first = FormulaField("First", "first", "{Second}");
        var second = FormulaField("Second", "second", "{First}");
        Assert.Throws<RequestValidationException>(() => FormulaProgram.Compile([first, second]));
    }

    [Fact]
    public void Supports_date_arithmetic_and_returns_null_for_division_by_zero()
    {
        var date = new Field { Name = "Start", Key = "start", Type = FieldType.Date };
        var later = FormulaField("Later", "later", "DATEADD({Start}, 5, \"days\")", FormulaResultType.Date);
        var quotient = FormulaField("Quotient", "quotient", "10 / 0");
        var program = FormulaProgram.Compile([date, later, quotient]);
        var values = new Dictionary<string, JsonElement>
        {
            ["start"] = JsonSerializer.SerializeToElement("2026-01-01")
        };

        program.Apply(values);

        Assert.Equal("2026-01-06", values["later"].GetString());
        Assert.False(values.ContainsKey("quotient"));
    }

    private static Field NumberField(string name, string key) =>
        new() { Name = name, Key = key, Type = FieldType.Number };

    private static Field FormulaField(
        string name,
        string key,
        string expression,
        FormulaResultType resultType = FormulaResultType.Number) =>
        new()
        {
            Name = name,
            Key = key,
            Type = FieldType.Formula,
            Config = new FieldConfig { Formula = expression, FormulaResultType = resultType }
        };
}
