using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Application.Fields;
using PersonalTracker.Application.Querying;

namespace PersonalTracker.Infrastructure.Persistence.Repositories;

public sealed class RecordPageRepository(AppDbContext db, IFieldTypeRegistry registry) : IRecordPageRepository
{
    private static readonly MethodInfo JsonExistsMethod = typeof(NpgsqlJsonDbFunctionsExtensions).GetMethod(
        nameof(NpgsqlJsonDbFunctionsExtensions.JsonExists),
        [typeof(DbFunctions), typeof(object), typeof(string)])!;
    private static readonly MethodInfo ILikeMethod = typeof(NpgsqlDbFunctionsExtensions).GetMethod(
        nameof(NpgsqlDbFunctionsExtensions.ILike),
        [typeof(DbFunctions), typeof(string), typeof(string), typeof(string)])!;
    private static readonly MethodInfo GetPropertyMethod = typeof(JsonElement).GetMethod(
        nameof(JsonElement.GetProperty), [typeof(string)])!;
    private static readonly MethodInfo StringCompareToMethod = typeof(string).GetMethod(
        nameof(string.CompareTo), [typeof(string)])!;

    public async Task<RecordPage?> TryGetPageAsync(
        Guid collectionId, IReadOnlyList<Field> fields, RecordQuery query,
        int page, int pageSize, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return null;

        var record = Expression.Parameter(typeof(TrackerRecord), "record");
        var predicate = BuildPredicate(record, fields, query);
        if (predicate is null) return null;

        var records = db.Records.AsNoTracking()
            .Where(r => r.CollectionId == collectionId)
            .Where(predicate);
        var ordered = ApplyOrdering(records, record, fields, query);
        if (ordered is null) return null;

        var total = await records.CountAsync(ct);
        var lastPage = Math.Max(1, (int)Math.Ceiling(total / (double)pageSize));
        var currentPage = Math.Clamp(page, 1, lastPage);
        var items = await ordered
            .Skip((currentPage - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new RecordPage(items, total, currentPage, pageSize);
    }

    private Expression<Func<TrackerRecord, bool>>? BuildPredicate(
        ParameterExpression record, IReadOnlyList<Field> fields, RecordQuery query)
    {
        if (query.Filters.Count > Limits.MaxFilters)
            throw FilterEvaluator.Invalid($"You can use at most {Limits.MaxFilters} filters at once.");

        var fieldsById = fields.ToDictionary(f => f.Id);
        var clauses = new List<Expression>();
        foreach (var filter in query.Filters)
        {
            if (!fieldsById.TryGetValue(filter.FieldId, out var field))
                throw FilterEvaluator.Invalid("A filter refers to a field that no longer exists.");

            _ = FilterEvaluator.Compile(field, registry.Get(field.Type), filter);
            var clause = BuildFilter(record, field, filter);
            if (clause is null) return null;
            clauses.Add(clause);
        }

        var tokens = string.IsNullOrWhiteSpace(query.Search)
            ? Array.Empty<string>()
            : query.Search.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Take(10)
                .ToArray();
        if (tokens.Any(token => token.Any(c => c > 0x7f))) return null;

        var searchableFields = fields.Where(f => registry.Get(f.Type).IsSearchableFor(f)).ToList();
        if (searchableFields.Any(f => f.Type is
            FieldType.RichText or FieldType.Reference or FieldType.MultiReference or FieldType.MultiSelect or
                FieldType.Formula or FieldType.Lookup or FieldType.Rollup))
            return null;

        var functions = Expression.Property(null, typeof(EF).GetProperty(nameof(EF.Functions))!);
        foreach (var token in tokens)
        {
            var matches = searchableFields
                .Select(field =>
                {
                    var value = JsonValue(record, field.Key, nameof(JsonElement.GetString));
                    var pattern = Expression.Constant($"%{EscapeLike(token.ToLowerInvariant())}%");
                    return (Expression)Expression.Call(
                        ILikeMethod, functions, value, pattern, Expression.Constant("\\"));
                })
                .ToList();

            clauses.Add(matches.Count == 0
                ? Expression.Constant(false)
                : matches.Aggregate((left, right) => Expression.OrElse(left, right)));
        }

        var body = clauses.Count == 0
            ? Expression.Constant(true)
            : clauses.Aggregate((left, right) => Expression.AndAlso(left, right));
        return Expression.Lambda<Func<TrackerRecord, bool>>(body, record);
    }

    private static Expression? BuildFilter(ParameterExpression record, Field field, RecordFilter filter)
    {
        if (field.Type is not (
            FieldType.Number or FieldType.Currency or FieldType.Rating or FieldType.Boolean or
            FieldType.Date or FieldType.DateTime))
            return null;

        var exists = JsonExists(record, field.Key);
        if (filter.Operator == FilterOperator.IsEmpty) return Expression.Not(exists);
        if (filter.Operator == FilterOperator.IsNotEmpty) return exists;

        var valueType = field.Type switch
        {
            FieldType.Boolean => typeof(bool),
            FieldType.Date or FieldType.DateTime => typeof(string),
            _ => typeof(decimal)
        };
        var value = JsonValue(record, field.Key, field.Type switch
        {
            FieldType.Boolean => nameof(JsonElement.GetBoolean),
            FieldType.Date or FieldType.DateTime => nameof(JsonElement.GetString),
            _ => nameof(JsonElement.GetDecimal)
        });
        if (field.Type == FieldType.Boolean)
            value = Expression.Condition(exists, value, Expression.Constant(false));

        if (!TryGetOperand(filter.Value, field.Type, valueType, out var operand))
            return null;
        var right = Expression.Constant(operand, valueType);

        if (filter.Operator == FilterOperator.Between)
        {
            if (!TryGetOperand(filter.Value2, field.Type, valueType, out var second)) return null;
            var lower = valueType == typeof(decimal)
                ? Math.Min((decimal)operand, (decimal)second)
                : valueType == typeof(string) && string.CompareOrdinal((string)operand, (string)second) > 0
                    ? second
                    : operand;
            var upper = valueType == typeof(decimal)
                ? Math.Max((decimal)operand, (decimal)second)
                : valueType == typeof(string) && string.CompareOrdinal((string)operand, (string)second) > 0
                    ? operand
                    : second;
            if (valueType == typeof(string))
            {
                var lowerCompare = Expression.Call(
                    value, StringCompareToMethod, Expression.Constant((string)lower));
                var upperCompare = Expression.Call(
                    value, StringCompareToMethod, Expression.Constant((string)upper));
                return Expression.AndAlso(exists, Expression.AndAlso(
                    Expression.GreaterThanOrEqual(lowerCompare, Expression.Constant(0)),
                    Expression.LessThanOrEqual(upperCompare, Expression.Constant(0))));
            }
            return Expression.AndAlso(
                Expression.GreaterThanOrEqual(value, Expression.Constant(lower, valueType)),
                Expression.LessThanOrEqual(value, Expression.Constant(upper, valueType)));
        }

        if (valueType == typeof(string))
        {
            if (filter.Operator == FilterOperator.Equal)
                return Expression.Equal(value, right);
            var dateComparison = Expression.Call(value, StringCompareToMethod, right);
            var dateComparisonPredicate = filter.Operator switch
            {
                FilterOperator.Before => Expression.LessThan(dateComparison, Expression.Constant(0)),
                FilterOperator.After => Expression.GreaterThan(dateComparison, Expression.Constant(0)),
                _ => null
            };
            return dateComparisonPredicate is null
                ? null
                : Expression.AndAlso(exists, dateComparisonPredicate);
        }

        var comparison = filter.Operator switch
        {
            FilterOperator.Equal => Expression.Equal(value, right),
            FilterOperator.NotEqual => Expression.NotEqual(value, right),
            FilterOperator.GreaterThan => Expression.GreaterThan(value, right),
            FilterOperator.GreaterThanOrEqual => Expression.GreaterThanOrEqual(value, right),
            FilterOperator.LessThan => Expression.LessThan(value, right),
            FilterOperator.LessThanOrEqual => Expression.LessThanOrEqual(value, right),
            _ => null
        };
        if (comparison is null) return null;

        return filter.Operator == FilterOperator.NotEqual && valueType == typeof(decimal)
            ? Expression.OrElse(Expression.Not(exists), comparison)
            : comparison;
    }

    private static bool TryGetOperand(
        JsonElement? raw, FieldType fieldType, Type type, out object value)
    {
        value = string.Empty;
        if (raw is not { } element) return false;
        if (type == typeof(decimal) && JsonValues.TryGetDecimal(element, out var number))
        {
            value = number;
            return true;
        }
        if (type == typeof(bool) && element.ValueKind is JsonValueKind.True or JsonValueKind.False)
        {
            value = element.ValueKind == JsonValueKind.True;
            return true;
        }
        if (type == typeof(string) && fieldType == FieldType.Date &&
            JsonValues.TryGetDate(element, out var date))
        {
            value = date.ToString(JsonValues.DateFormat, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        if (type == typeof(string) && fieldType == FieldType.DateTime &&
            JsonValues.TryGetInstant(element, out var instant))
        {
            value = instant.ToString(JsonValues.InstantFormat, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }
        return false;
    }

    private static IQueryable<TrackerRecord>? ApplyOrdering(
        IQueryable<TrackerRecord> records, ParameterExpression record,
        IReadOnlyList<Field> fields, RecordQuery query)
    {
        var sortBy = query.SortBy;
        if (string.IsNullOrWhiteSpace(sortBy) ||
            sortBy.Equals("createdAt", StringComparison.OrdinalIgnoreCase))
        {
            var created = Expression.Lambda(
                Expression.Property(record, nameof(TrackerRecord.CreatedAt)), record);
            return ThenOrder(
                Order(records, created, query.SortDirection == SortDirection.Desc
                    ? nameof(Queryable.OrderByDescending) : nameof(Queryable.OrderBy)),
                Expression.Lambda(Expression.Property(record, nameof(TrackerRecord.Id)), record),
                nameof(Queryable.ThenBy));
        }
        if (sortBy.Equals("updatedAt", StringComparison.OrdinalIgnoreCase))
        {
            var updated = Expression.Lambda(
                Expression.Property(record, nameof(TrackerRecord.UpdatedAt)), record);
            return ThenOrder(
                Order(records, updated, query.SortDirection == SortDirection.Desc
                    ? nameof(Queryable.OrderByDescending) : nameof(Queryable.OrderBy)),
                Expression.Lambda(Expression.Property(record, nameof(TrackerRecord.Id)), record),
                nameof(Queryable.ThenBy));
        }

        if (!Guid.TryParse(sortBy, out var fieldId)) return null;
        var field = fields.FirstOrDefault(f => f.Id == fieldId);
        if (field is null) return null;

        var method = field.Type switch
        {
            FieldType.Text or FieldType.LongText or FieldType.Url or FieldType.Select =>
                nameof(JsonElement.GetString),
            FieldType.Number or FieldType.Currency or FieldType.Rating =>
                nameof(JsonElement.GetDecimal),
            FieldType.Date or FieldType.DateTime =>
                nameof(JsonElement.GetString),
            FieldType.Boolean => nameof(JsonElement.GetBoolean),
            _ => null
        };
        if (method is null) return null;

        var exists = JsonExists(record, field.Key);
        var nullsLast = Expression.Lambda(
            Expression.Condition(exists, Expression.Constant(0), Expression.Constant(1)), record);
        var value = JsonValue(record, field.Key, method);
        if (field.Type is FieldType.Text or FieldType.LongText or FieldType.Url or FieldType.Select)
            value = Expression.Call(value, typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!);
        if (field.Type == FieldType.Boolean)
            value = Expression.Condition(exists, value, Expression.Constant(false));

        var ordered = Order(records, nullsLast, nameof(Queryable.OrderBy));
        ordered = ThenOrder(ordered,
            Expression.Lambda(value, record),
            query.SortDirection == SortDirection.Desc ? nameof(Queryable.ThenByDescending) : nameof(Queryable.ThenBy));
        ordered = ThenOrder(ordered,
            Expression.Lambda(Expression.Property(record, nameof(TrackerRecord.CreatedAt)), record),
            nameof(Queryable.ThenByDescending));
        return ThenOrder(ordered,
            Expression.Lambda(Expression.Property(record, nameof(TrackerRecord.Id)), record),
            nameof(Queryable.ThenBy));
    }

    private static IQueryable<TrackerRecord> Order(
        IQueryable<TrackerRecord> source, LambdaExpression selector, string method) =>
        ApplyOrder(source, selector, method);

    private static IQueryable<TrackerRecord> ThenOrder(
        IQueryable<TrackerRecord> source, LambdaExpression selector, string method) =>
        ApplyOrder(source, selector, method);

    private static IQueryable<TrackerRecord> ApplyOrder(
        IQueryable<TrackerRecord> source, LambdaExpression selector, string method)
    {
        var call = Expression.Call(
            typeof(Queryable), method,
            [typeof(TrackerRecord), selector.ReturnType],
            source.Expression, Expression.Quote(selector));
        return source.Provider.CreateQuery<TrackerRecord>(call);
    }

    private static Expression JsonValue(ParameterExpression record, string key, string method)
    {
        var data = Expression.Property(record, nameof(TrackerRecord.Data));
        var root = Expression.Property(data, nameof(JsonDocument.RootElement));
        var property = Expression.Call(root, GetPropertyMethod, Expression.Constant(key));
        var valueMethod = typeof(JsonElement).GetMethod(method, Type.EmptyTypes)!;
        return Expression.Call(property, valueMethod);
    }

    private static Expression JsonExists(ParameterExpression record, string key)
    {
        var functions = Expression.Property(null, typeof(EF).GetProperty(nameof(EF.Functions))!);
        var data = Expression.Convert(
            Expression.Property(record, nameof(TrackerRecord.Data)), typeof(object));
        return Expression.Call(JsonExistsMethod, functions, data, Expression.Constant(key));
    }

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
