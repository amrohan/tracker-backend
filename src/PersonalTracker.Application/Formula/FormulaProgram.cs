using System.Globalization;
using System.Diagnostics.CodeAnalysis;

namespace PersonalTracker.Application.Formula;

public sealed class FormulaProgram
{
    private const int MaxTokens = 256;
    private readonly IReadOnlyList<(Field Field, Node Expression)> _ordered;

    private FormulaProgram(IReadOnlyList<(Field Field, Node Expression)> ordered) => _ordered = ordered;

    public static FormulaProgram Compile(IReadOnlyList<Field> fields)
    {
        var byName = fields.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var formulas = fields.Where(f => f.Type == FieldType.Formula).ToDictionary(f => f.Key);
        var compiled = new Dictionary<string, Node>(StringComparer.Ordinal);

        foreach (var field in formulas.Values)
        {
            if (string.IsNullOrWhiteSpace(field.Config.Formula))
                throw Invalid(field, "Enter a formula.");
            Node expression;
            try
            {
                expression = new Parser(field.Config.Formula, field, byName).Parse();
            }
            catch (FormulaParseException exception)
            {
                throw exception.ToValidationException();
            }
            catch (FormatException exception)
            {
                throw Invalid(field, exception.Message);
            }
            if (expression.Type != field.Config.FormulaResultType)
                throw Invalid(field, $"This expression returns {expression.Type}, but the selected result type is {field.Config.FormulaResultType}.");
            compiled.Add(field.Key, expression);
        }

        var ordered = new List<(Field Field, Node Expression)>();
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<string>(StringComparer.Ordinal);
        foreach (var field in formulas.Values) Visit(field);
        return new FormulaProgram(ordered);

        void Visit(Field field)
        {
            if (visited.Contains(field.Key)) return;
            if (!visiting.Add(field.Key))
                throw Invalid(field, "Formula fields cannot depend on themselves or form a cycle.");
            var expression = compiled[field.Key];
            foreach (var dependency in expression.Dependencies)
                if (formulas.TryGetValue(dependency, out var dependencyField))
                    Visit(dependencyField);
            visiting.Remove(field.Key);
            visited.Add(field.Key);
            ordered.Add((field, expression));
        }
    }

    public void Apply(Dictionary<string, JsonElement> values)
    {
        foreach (var (field, expression) in _ordered)
        {
            var result = expression.Evaluate(values);
            values.Remove(field.Key);
            if (result is not null)
                values[field.Key] = JsonSerializer.SerializeToElement(result, JsonDefaults.Options);
        }
    }

    private static RequestValidationException Invalid(Field field, string message) =>
        new(new Dictionary<string, string[]> { [$"fields.{field.Name}.config.formula"] = [message] });

    private sealed record Node(
        FormulaResultType Type,
        Func<Dictionary<string, JsonElement>, object?> Evaluate,
        HashSet<string> Dependencies,
        object? Constant = null);

    private sealed class Parser(string source, Field formulaField, IReadOnlyDictionary<string, Field> fields)
    {
        private readonly List<Token> _tokens = Tokenize(source, formulaField).ToList();
        private int _position;

        public Node Parse()
        {
            var expression = ParseOr();
            if (Current.Kind != TokenKind.End) Fail("Unexpected text after the expression.");
            return expression;
        }

        private Node ParseOr()
        {
            var left = ParseAnd();
            while (TakeWord("OR") || TakeOperator("||"))
            {
                var right = ParseAnd();
                Require(left, FormulaResultType.Boolean, "OR requires boolean expressions.");
                Require(right, FormulaResultType.Boolean, "OR requires boolean expressions.");
                left = Binary(left, right, FormulaResultType.Boolean, (a, b) =>
                    a is bool leftValue && b is bool rightValue ? leftValue || rightValue : null);
            }
            return left;
        }

        private Node ParseAnd()
        {
            var left = ParseComparison();
            while (TakeWord("AND") || TakeOperator("&&"))
            {
                var right = ParseComparison();
                Require(left, FormulaResultType.Boolean, "AND requires boolean expressions.");
                Require(right, FormulaResultType.Boolean, "AND requires boolean expressions.");
                left = Binary(left, right, FormulaResultType.Boolean, (a, b) =>
                    a is bool leftValue && b is bool rightValue ? leftValue && rightValue : null);
            }
            return left;
        }

        private Node ParseComparison()
        {
            var left = ParseAdditive();
            if (Current.Kind != TokenKind.Operator || Current.Text is not ("=" or "==" or "!=" or "<>" or "<" or "<=" or ">" or ">="))
                return left;
            var op = Advance().Text;
            var right = ParseAdditive();
            if (left.Type != right.Type) Fail("Comparisons require values of the same type.");
            if (left.Type == FormulaResultType.Boolean && op is not ("=" or "==" or "!=" or "<>"))
                Fail("Boolean values only support equality comparisons.");
            return Binary(left, right, FormulaResultType.Boolean, (a, b) =>
            {
                if (a is null || b is null) return false;
                var comparison = Compare(a, b);
                return op switch
                {
                    "=" or "==" => comparison == 0,
                    "!=" or "<>" => comparison != 0,
                    "<" => comparison < 0,
                    "<=" => comparison <= 0,
                    ">" => comparison > 0,
                    ">=" => comparison >= 0,
                    _ => false
                };
            });
        }

        private Node ParseAdditive()
        {
            var left = ParseMultiplicative();
            while (Current.Kind == TokenKind.Operator && Current.Text is "+" or "-")
            {
                var op = Advance().Text;
                var right = ParseMultiplicative();
                Require(left, FormulaResultType.Number, "Arithmetic operators require numbers.");
                Require(right, FormulaResultType.Number, "Arithmetic operators require numbers.");
                left = Binary(left, right, FormulaResultType.Number, (a, b) =>
                    a is null || b is null ? null : op == "+" ? (decimal)a + (decimal)b : (decimal)a - (decimal)b);
            }
            return left;
        }

        private Node ParseMultiplicative()
        {
            var left = ParseUnary();
            while (Current.Kind == TokenKind.Operator && Current.Text is "*" or "/")
            {
                var op = Advance().Text;
                var right = ParseUnary();
                Require(left, FormulaResultType.Number, "Arithmetic operators require numbers.");
                Require(right, FormulaResultType.Number, "Arithmetic operators require numbers.");
                left = Binary(left, right, FormulaResultType.Number, (a, b) =>
                    a is null || b is null || op == "/" && (decimal)b == 0
                        ? null
                        : op == "*" ? (decimal)a * (decimal)b : (decimal)a / (decimal)b);
            }
            return left;
        }

        private Node ParseUnary()
        {
            if (TakeOperator("-"))
            {
                var operand = ParseUnary();
                Require(operand, FormulaResultType.Number, "Unary minus requires a number.");
                return Unary(operand, FormulaResultType.Number, value => value is null ? null : -(decimal)value);
            }
            if (TakeWord("NOT") || TakeOperator("!"))
            {
                var operand = ParseUnary();
                Require(operand, FormulaResultType.Boolean, "NOT requires a boolean.");
                return Unary(operand, FormulaResultType.Boolean, value => value is null ? null : !(bool)value);
            }
            return ParsePrimary();
        }

        private Node ParsePrimary()
        {
            if (Take(TokenKind.LeftParen))
            {
                var inner = ParseOr();
                Expect(TokenKind.RightParen, "Expected ')'.");
                return inner;
            }

            var token = Advance();
            if (token.Kind == TokenKind.Number)
                return Constant(FormulaResultType.Number, decimal.Parse(token.Text, CultureInfo.InvariantCulture));
            if (token.Kind == TokenKind.String)
                return Constant(FormulaResultType.Text, token.Text);
            if (token.Kind == TokenKind.Field)
            {
                var field = fields.Values.FirstOrDefault(f => string.Equals(f.Name, token.Text, StringComparison.OrdinalIgnoreCase));
                if (field is null) Fail($"Field '{token.Text}' does not exist.");
                var type = FieldResultType(field);
                if (type is null) Fail($"Field '{field.Name}' cannot be used in a formula.");
                return new Node(type.Value, values => ReadValue(values, field), new HashSet<string>([field.Key]));
            }
            if (token.Kind == TokenKind.Identifier)
            {
                if (token.Text.Equals("TRUE", StringComparison.OrdinalIgnoreCase))
                    return Constant(FormulaResultType.Boolean, true);
                if (token.Text.Equals("FALSE", StringComparison.OrdinalIgnoreCase))
                    return Constant(FormulaResultType.Boolean, false);
                if (Take(TokenKind.LeftParen)) return ParseFunction(token.Text);
            }
            Fail("Expected a value, field reference, or function.");
            return Constant(FormulaResultType.Number, 0m);
        }

        private Node ParseFunction(string name)
        {
            var arguments = new List<Node>();
            if (!Take(TokenKind.RightParen))
            {
                do { arguments.Add(ParseOr()); }
                while (Take(TokenKind.Comma));
                Expect(TokenKind.RightParen, "Expected ')' after function arguments.");
            }

            var upper = name.ToUpperInvariant();
            switch (upper)
            {
                case "IF":
                    Arity(arguments, 3, name);
                    Require(arguments[0], FormulaResultType.Boolean, "IF condition must be boolean.");
                    if (arguments[1].Type != arguments[2].Type) Fail("IF result branches must have the same type.");
                    return Combine(arguments[1].Type, arguments, values =>
                    {
                        var condition = arguments[0].Evaluate(values);
                        return condition is null ? null : arguments[(bool)condition ? 1 : 2].Evaluate(values);
                    });
                case "SUM":
                case "AVERAGE":
                case "MIN":
                case "MAX":
                    AtLeast(arguments, 1, name);
                    foreach (var arg in arguments) Require(arg, FormulaResultType.Number, $"{name} accepts only numbers.");
                    return Combine(FormulaResultType.Number, arguments, values =>
                    {
                        var numbers = arguments.Select(a => a.Evaluate(values)).OfType<decimal>().ToList();
                        if (numbers.Count == 0) return null;
                        return upper switch
                        {
                            "SUM" => numbers.Sum(),
                            "AVERAGE" => numbers.Average(),
                            "MIN" => numbers.Min(),
                            _ => numbers.Max()
                        };
                    });
                case "ABS":
                case "ROUND":
                    if (arguments.Count is < 1 or > 2) Fail($"{name} accepts one or two arguments.");
                    Require(arguments[0], FormulaResultType.Number, $"{name} requires a number.");
                    if (arguments.Count == 2) Require(arguments[1], FormulaResultType.Number, "Rounding precision must be a number.");
                    return Combine(FormulaResultType.Number, arguments, values =>
                    {
                        if (arguments[0].Evaluate(values) is not decimal number) return null;
                        if (upper == "ABS") return Math.Abs(number);
                        var precision = arguments.Count == 2 && arguments[1].Evaluate(values) is decimal d ? d : 0m;
                        if (precision is < 0 or > 28 || precision != decimal.Truncate(precision)) return null;
                        return decimal.Round(number, (int)precision, MidpointRounding.AwayFromZero);
                    });
                case "CEILING":
                case "FLOOR":
                    Arity(arguments, 1, name);
                    Require(arguments[0], FormulaResultType.Number, $"{name} requires a number.");
                    return Unary(arguments[0], FormulaResultType.Number, value => value is not decimal number
                        ? null
                        : upper == "CEILING" ? decimal.Ceiling(number) : decimal.Floor(number));
                case "CONCAT":
                    return Combine(FormulaResultType.Text, arguments, values =>
                        string.Concat(arguments.Select(a => ToText(a.Evaluate(values)))));
                case "UPPER":
                case "LOWER":
                case "TRIM":
                    Arity(arguments, 1, name);
                    Require(arguments[0], FormulaResultType.Text, $"{name} requires text.");
                    return Unary(arguments[0], FormulaResultType.Text, value => value is not string text ? null : upper switch
                    {
                        "UPPER" => text.ToUpperInvariant(),
                        "LOWER" => text.ToLowerInvariant(),
                        _ => text.Trim()
                    });
                case "LEN":
                    Arity(arguments, 1, name);
                    Require(arguments[0], FormulaResultType.Text, "LEN requires text.");
                    return Unary(arguments[0], FormulaResultType.Number, value => value is string text ? (decimal)text.Length : null);
                case "ISBLANK":
                    Arity(arguments, 1, name);
                    return Unary(arguments[0], FormulaResultType.Boolean, value => value is null || value is string text && text.Length == 0);
                case "COALESCE":
                    AtLeast(arguments, 1, name);
                    if (arguments.Any(a => a.Type != arguments[0].Type)) Fail("COALESCE arguments must have the same type.");
                    return Combine(arguments[0].Type, arguments, values =>
                        arguments.Select(a => a.Evaluate(values)).FirstOrDefault(value => value is not null));
                case "TODAY":
                    Arity(arguments, 0, name);
                    return Constant(FormulaResultType.Date, DateOnly.FromDateTime(DateTime.UtcNow));
                case "NOW":
                    Arity(arguments, 0, name);
                    return Constant(FormulaResultType.DateTime, DateTime.UtcNow);
                case "YEAR":
                case "MONTH":
                case "DAY":
                    Arity(arguments, 1, name);
                    if (arguments[0].Type is not (FormulaResultType.Date or FormulaResultType.DateTime))
                        Fail($"{name} requires a date or date-time.");
                    return Unary(arguments[0], FormulaResultType.Number, value => value switch
                    {
                        DateOnly date => (decimal)(upper == "YEAR" ? date.Year : upper == "MONTH" ? date.Month : date.Day),
                        DateTime dateTime => (decimal)(upper == "YEAR" ? dateTime.Year : upper == "MONTH" ? dateTime.Month : dateTime.Day),
                        _ => null
                    });
                case "DATEADD":
                    Arity(arguments, 3, name);
                    if (arguments[0].Type is not (FormulaResultType.Date or FormulaResultType.DateTime))
                        Fail("DATEADD requires a date or date-time as its first argument.");
                    Require(arguments[1], FormulaResultType.Number, "DATEADD requires a numeric amount.");
                    Require(arguments[2], FormulaResultType.Text, "DATEADD requires a quoted unit.");
                    var addUnit = UnitArgument(arguments[2], ["days", "weeks", "months", "years", "hours", "minutes", "seconds"], name);
                    if (arguments[0].Type == FormulaResultType.Date && addUnit is "hours" or "minutes" or "seconds")
                        Fail("Date-only values support DATEADD units of days, weeks, months, or years.");
                    return Combine(arguments[0].Type, arguments, values =>
                        TryDateAdd(arguments[0].Evaluate(values), arguments[1].Evaluate(values), addUnit));
                case "DATEDIFF":
                    Arity(arguments, 3, name);
                    if (arguments[0].Type is not (FormulaResultType.Date or FormulaResultType.DateTime) ||
                        arguments[1].Type != arguments[0].Type)
                        Fail("DATEDIFF requires two dates or two date-times of the same type.");
                    Require(arguments[2], FormulaResultType.Text, "DATEDIFF requires a quoted unit.");
                    var differenceUnit = UnitArgument(arguments[2], ["days", "weeks", "hours", "minutes", "seconds"], name);
                    if (arguments[0].Type == FormulaResultType.Date && differenceUnit is "hours" or "minutes" or "seconds")
                        Fail("Date-only values support DATEDIFF units of days or weeks.");
                    return Combine(FormulaResultType.Number, arguments, values =>
                        TryDateDiff(arguments[0].Evaluate(values), arguments[1].Evaluate(values), differenceUnit));
                default:
                    Fail($"Unknown formula function '{name}'.");
                    return Constant(FormulaResultType.Number, 0m);
            }
        }

        private Node Combine(FormulaResultType type, IReadOnlyCollection<Node> nodes, Func<Dictionary<string, JsonElement>, object?> evaluate) =>
            new(type, values => EvaluateSafely(() => evaluate(values)),
                nodes.SelectMany(n => n.Dependencies).ToHashSet(StringComparer.Ordinal));

        private Node Binary(Node left, Node right, FormulaResultType type, Func<object?, object?, object?> operation) =>
            new(type, values => EvaluateSafely(() => operation(left.Evaluate(values), right.Evaluate(values))),
                left.Dependencies.Union(right.Dependencies).ToHashSet(StringComparer.Ordinal));

        private Node Unary(Node operand, FormulaResultType type, Func<object?, object?> operation) =>
            new(type, values => EvaluateSafely(() => operation(operand.Evaluate(values))),
                new HashSet<string>(operand.Dependencies, StringComparer.Ordinal));

        private static Node Constant(FormulaResultType type, object value) =>
            new(type, _ => value, new HashSet<string>(StringComparer.Ordinal), value);

        private static void Require(Node node, FormulaResultType type, string message)
        {
            if (node.Type != type) throw new FormatException(message);
        }

        private static void Arity(IReadOnlyCollection<Node> args, int count, string name)
        {
            if (args.Count != count) throw new FormatException($"{name} requires {count} argument(s).");
        }

        private static void AtLeast(IReadOnlyCollection<Node> args, int count, string name)
        {
            if (args.Count < count) throw new FormatException($"{name} requires at least {count} argument(s).");
        }

        private string UnitArgument(Node node, string[] allowed, string function)
        {
            var unit = node.Constant as string;
            if (unit is null || !allowed.Contains(unit, StringComparer.OrdinalIgnoreCase))
                Fail($"{function} unit must be one of: {string.Join(", ", allowed)}.");
            return unit!.ToLowerInvariant();
        }

        private bool TakeWord(string word)
        {
            if (Current.Kind != TokenKind.Identifier || !Current.Text.Equals(word, StringComparison.OrdinalIgnoreCase)) return false;
            _position++;
            return true;
        }

        private bool TakeOperator(string value)
        {
            if (Current.Kind != TokenKind.Operator || Current.Text != value) return false;
            _position++;
            return true;
        }

        private bool Take(TokenKind kind)
        {
            if (Current.Kind != kind) return false;
            _position++;
            return true;
        }

        private void Expect(TokenKind kind, string message)
        {
            if (!Take(kind)) Fail(message);
        }

        private Token Advance() => _tokens[_position++];
        private Token Current => _tokens[_position];

        [DoesNotReturn]
        private void Fail(string message) => throw new FormulaParseException(formulaField, message);

        private static Token[] Tokenize(string source, Field field)
        {
            var tokens = new List<Token>();
            for (var i = 0; i < source.Length;)
            {
                var c = source[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (c == '{')
                {
                    var end = source.IndexOf('}', i + 1);
                    if (end < 0) throw new FormulaParseException(field, "Unclosed field reference.");
                    var name = source[(i + 1)..end].Trim();
                    if (name.Length == 0) throw new FormulaParseException(field, "Field references cannot be empty.");
                    tokens.Add(new Token(TokenKind.Field, name));
                    EnsureTokenLimit(tokens, field);
                    i = end + 1;
                    continue;
                }
                if (char.IsAsciiDigit(c) || c == '.' && i + 1 < source.Length && char.IsAsciiDigit(source[i + 1]))
                {
                    var start = i++;
                    while (i < source.Length && (char.IsAsciiDigit(source[i]) || source[i] == '.')) i++;
                    var number = source[start..i];
                    if (!decimal.TryParse(number, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _))
                        throw new FormulaParseException(field, $"Invalid number '{number}'.");
                    tokens.Add(new Token(TokenKind.Number, number));
                    EnsureTokenLimit(tokens, field);
                    continue;
                }
                if (c is '"' or '\'')
                {
                    var quote = c;
                    var value = new System.Text.StringBuilder();
                    i++;
                    while (i < source.Length && source[i] != quote)
                    {
                        if (source[i] == '\\' && i + 1 < source.Length) i++;
                        value.Append(source[i++]);
                    }
                    if (i >= source.Length) throw new FormulaParseException(field, "Unclosed text value.");
                    i++;
                    tokens.Add(new Token(TokenKind.String, value.ToString()));
                    EnsureTokenLimit(tokens, field);
                    continue;
                }
                if (c == '_' || char.IsAsciiLetter(c))
                {
                    var start = i++;
                    while (i < source.Length && (source[i] == '_' || char.IsAsciiLetterOrDigit(source[i]))) i++;
                    tokens.Add(new Token(TokenKind.Identifier, source[start..i]));
                    EnsureTokenLimit(tokens, field);
                    continue;
                }
                if (c == '(') { tokens.Add(new Token(TokenKind.LeftParen, "(")); EnsureTokenLimit(tokens, field); i++; continue; }
                if (c == ')') { tokens.Add(new Token(TokenKind.RightParen, ")")); EnsureTokenLimit(tokens, field); i++; continue; }
                if (c == ',') { tokens.Add(new Token(TokenKind.Comma, ",")); EnsureTokenLimit(tokens, field); i++; continue; }
                var op = i + 1 < source.Length ? source.Substring(i, 2) : "";
                if (op is "==" or "!=" or "<>" or "<=" or ">=" or "&&" or "||")
                {
                    tokens.Add(new Token(TokenKind.Operator, op));
                    EnsureTokenLimit(tokens, field);
                    i += 2;
                    continue;
                }
                if (c is '+' or '-' or '*' or '/' or '=' or '<' or '>' or '!')
                {
                    tokens.Add(new Token(TokenKind.Operator, c.ToString()));
                    EnsureTokenLimit(tokens, field);
                    i++;
                    continue;
                }
                throw new FormulaParseException(field, $"Unexpected character '{c}'.");
            }
            tokens.Add(new Token(TokenKind.End, ""));
            return tokens.ToArray();
        }

        private static void EnsureTokenLimit(IReadOnlyCollection<Token> tokens, Field field)
        {
            if (tokens.Count > MaxTokens)
                throw new FormulaParseException(field, $"A formula can contain at most {MaxTokens} expression tokens.");
        }
    }

    private static FormulaResultType? FieldResultType(Field field) => field.Type switch
    {
        FieldType.Text or FieldType.LongText or FieldType.RichText or FieldType.Url or FieldType.Select => FormulaResultType.Text,
        FieldType.Number or FieldType.Currency or FieldType.Rating => FormulaResultType.Number,
        FieldType.Boolean => FormulaResultType.Boolean,
        FieldType.Date => FormulaResultType.Date,
        FieldType.DateTime => FormulaResultType.DateTime,
        FieldType.Formula => field.Config.FormulaResultType,
        FieldType.Lookup or FieldType.Rollup => field.Config.ComputedValueKind switch
        {
            ValueKind.Text or ValueKind.Choice => FormulaResultType.Text,
            ValueKind.Number => FormulaResultType.Number,
            ValueKind.Boolean => FormulaResultType.Boolean,
            ValueKind.Date => FormulaResultType.Date,
            ValueKind.DateTime => FormulaResultType.DateTime,
            _ => null
        },
        _ => null
    };

    private static object? ReadValue(Dictionary<string, JsonElement> values, Field field)
    {
        if (!values.TryGetValue(field.Key, out var value)) return null;
        return FieldResultType(field) switch
        {
            FormulaResultType.Number when JsonValues.TryGetDecimal(value, out var number) => number,
            FormulaResultType.Text when value.ValueKind == JsonValueKind.String => value.GetString(),
            FormulaResultType.Boolean when value.ValueKind is JsonValueKind.True or JsonValueKind.False => value.GetBoolean(),
            FormulaResultType.Date when JsonValues.TryGetDate(value, out var date) => date,
            FormulaResultType.DateTime when JsonValues.TryGetInstant(value, out var instant) => instant,
            _ => null
        };
    }

    private static int Compare(object left, object right) => left switch
    {
        decimal a when right is decimal b => a.CompareTo(b),
        string a when right is string b => string.Compare(a, b, StringComparison.OrdinalIgnoreCase),
        bool a when right is bool b => a.CompareTo(b),
        DateOnly a when right is DateOnly b => a.CompareTo(b),
        DateTime a when right is DateTime b => a.CompareTo(b),
        _ => 0
    };

    private static string ToText(object? value) => value switch
    {
        null => "",
        decimal number => number.ToString(CultureInfo.InvariantCulture),
        DateOnly date => date.ToString(JsonValues.DateFormat, CultureInfo.InvariantCulture),
        DateTime dateTime => dateTime.ToString(JsonValues.InstantFormat, CultureInfo.InvariantCulture),
        bool boolean => boolean ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? ""
    };

    private static object? EvaluateSafely(Func<object?> evaluate)
    {
        try { return evaluate(); }
        catch (OverflowException) { return null; }
    }

    private static object? TryDateAdd(object? date, object? amount, string unit)
    {
        if (amount is not decimal count) return null;
        try
        {
            return date switch
            {
                DateOnly day when count == decimal.Truncate(count) => unit switch
                {
                    "days" => day.AddDays((int)count),
                    "weeks" => day.AddDays(checked((int)count * 7)),
                    "months" => day.AddMonths((int)count),
                    "years" => day.AddYears((int)count),
                    _ => null
                },
                DateTime instant => unit switch
                {
                    "days" => instant.AddDays((double)count),
                    "weeks" => instant.AddDays((double)(count * 7)),
                    "months" when count == decimal.Truncate(count) => instant.AddMonths((int)count),
                    "years" when count == decimal.Truncate(count) => instant.AddYears((int)count),
                    "hours" => instant.AddHours((double)count),
                    "minutes" => instant.AddMinutes((double)count),
                    "seconds" => instant.AddSeconds((double)count),
                    _ => null
                },
                _ => null
            };
        }
        catch (ArgumentOutOfRangeException) { return null; }
        catch (OverflowException) { return null; }
    }

    private static decimal? TryDateDiff(object? start, object? end, string unit)
    {
        if (start is DateOnly firstDate && end is DateOnly lastDate)
        {
            var days = lastDate.DayNumber - firstDate.DayNumber;
            return unit switch
            {
                "days" => days,
                "weeks" => days / 7m,
                _ => null
            };
        }
        if (start is DateTime first && end is DateTime last)
        {
            var difference = last - first;
            return unit switch
            {
                "days" => (decimal)difference.TotalDays,
                "weeks" => (decimal)difference.TotalDays / 7m,
                "hours" => (decimal)difference.TotalHours,
                "minutes" => (decimal)difference.TotalMinutes,
                "seconds" => (decimal)difference.TotalSeconds,
                _ => null
            };
        }
        return null;
    }

    private enum TokenKind { Number, String, Identifier, Field, Operator, LeftParen, RightParen, Comma, End }
    private sealed record Token(TokenKind Kind, string Text);

    private sealed class FormulaParseException : Exception
    {
        private readonly Field _field;

        public FormulaParseException(Field field, string message) : base(message) => _field = field;

        public RequestValidationException ToValidationException() =>
            Invalid(_field, Message);
    }
}
