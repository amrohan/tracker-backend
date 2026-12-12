using Microsoft.EntityFrameworkCore;
using PersonalTracker.Infrastructure.Persistence;
using Xunit;

namespace PersonalTracker.Tests;

public sealed class NpgsqlJsonQueryTranslationTests
{
    [Fact]
    public void Dynamic_Json_Field_Access_Translates_To_Postgres_Jsonb_Operators()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=translation;Username=test;Password=test")
            .Options;

        using var db = new AppDbContext(options);
        var key = "unit-price";
        var query = db.Records.Where(record =>
            record.Data.RootElement.GetProperty(key).GetDecimal() > 10m);

        var sql = query.ToQueryString();

        Assert.Contains("->>", sql);
        Assert.Contains("unit-price", sql);
        Assert.Contains("10", sql);

        var searchQuery = db.Records.Where(record =>
            EF.Functions.JsonExists(record.Data, key) &&
            EF.Functions.ILike(
                record.Data.RootElement.GetProperty(key).GetString()!,
                "%10%", "\\"));
        var searchSql = searchQuery.ToQueryString();
        Assert.Contains("?", searchSql);
        Assert.Contains("ILIKE", searchSql);

        var dateKey = "due-date";
        var dateQuery = db.Records.Where(record =>
            record.Data.RootElement.GetProperty(dateKey).GetString()!.CompareTo("2026-01-01") >= 0);
        Assert.Contains("->>", dateQuery.ToQueryString());

        var booleanQuery = db.Records.Where(record =>
            record.Data.RootElement.GetProperty("is-active").GetBoolean());
        Assert.Contains("->>", booleanQuery.ToQueryString());
    }
}
