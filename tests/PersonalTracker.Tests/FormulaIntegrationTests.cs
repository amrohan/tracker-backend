using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PersonalTracker.Application.Common;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Domain.Enums;
using PersonalTracker.Domain.ValueObjects;
using PersonalTracker.Infrastructure.Persistence;
using Xunit;

namespace PersonalTracker.Tests;

public sealed class FormulaIntegrationTests
{
    private sealed class TestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"tracker-formula-test-{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("Jwt:SigningKey", "integration-test-signing-key-at-least-32-chars");
            builder.UseSetting("Email:Provider", "Resend");
            builder.UseSetting("Email:FromEmail", "noreply@tracker.example.com");
            builder.UseSetting("Email:FrontendBaseUrl", "https://tracker.example.com");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options => options.UseInMemoryDatabase(_dbName));
            });
        }
    }

    [Fact]
    public async Task Formula_values_are_read_only_computed_and_filterable()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            $"formula-{Guid.NewGuid():N}@example.com", "StrongPass123!", "Formula User"), JsonDefaults.Options);
        register.EnsureSuccessStatusCode();
        var auth = await register.Content.ReadFromJsonAsync<AuthResponse>(JsonDefaults.Options);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        var createdCollection = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            "Formula checks",
            null,
            "🧮",
            null,
            [
                new FieldInput("Amount", FieldType.Number, false, new FieldConfig(), AggregationType.None, false, true, null),
                new FieldInput("Total", FieldType.Formula, false, new FieldConfig
                {
                    Formula = "IF({ Amount } > 10, { Amount } * 2, 0)",
                    FormulaResultType = FormulaResultType.Number
                }, AggregationType.None, false, true, null)
            ]), JsonDefaults.Options);
        createdCollection.EnsureSuccessStatusCode();
        var collection = await createdCollection.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options);
        var amountField = Assert.Single(collection!.Fields, field => field.Name == "Amount");
        var totalField = Assert.Single(collection!.Fields, field => field.Name == "Total");

        var forged = await client.PostAsJsonAsync($"/api/collections/{collection.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement>
            {
                ["amount"] = JsonSerializer.SerializeToElement(12m),
                ["total"] = JsonSerializer.SerializeToElement(999m)
            }, null), JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var createdRecord = await client.PostAsJsonAsync($"/api/collections/{collection.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement>
            {
                ["amount"] = JsonSerializer.SerializeToElement(12m)
            }, null), JsonDefaults.Options);
        createdRecord.EnsureSuccessStatusCode();
        var detail = await createdRecord.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options);
        Assert.Equal(24m, detail!.Record.Values["total"].GetDecimal());

        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Records.SingleAsync(record => record.Id == detail.Record.Id);
        Assert.False(stored.Data.RootElement.TryGetProperty("total", out _));

        var filters = Uri.EscapeDataString(JsonSerializer.Serialize(new[]
        {
            new { fieldId = totalField.Id, @operator = "greaterThan", value = 20 }
        }));
        var list = await client.GetFromJsonAsync<RecordListResult>(
            $"/api/collections/{collection.Id}/records?filters={filters}", JsonDefaults.Options);
        Assert.Equal(1, list!.Total);
        Assert.Equal(24m, list.Items[0].Values["total"].GetDecimal());

        var formulaSearch = await client.GetFromJsonAsync<RecordListResult>(
            $"/api/collections/{collection.Id}/records?search=24", JsonDefaults.Options);
        Assert.Equal(1, formulaSearch!.Total);
        Assert.Equal(24m, formulaSearch.Items[0].Values["total"].GetDecimal());

        var rename = await client.PatchAsJsonAsync($"/api/fields/{amountField.Id}", new UpdateFieldRequest(
            "Principal", null, null, null, null, null, null, null), JsonDefaults.Options);
        rename.EnsureSuccessStatusCode();
        var renamedRecord = await client.GetFromJsonAsync<RecordDetailResult>(
            $"/api/records/{detail.Record.Id}", JsonDefaults.Options);
        Assert.Equal(24m, renamedRecord!.Record.Values["total"].GetDecimal());
    }

    [Fact]
    public async Task Lookup_and_rollup_values_are_computed_read_only_and_block_target_field_deletion()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            $"relations-{Guid.NewGuid():N}@example.com", "StrongPass123!", "Relation User"), JsonDefaults.Options);
        register.EnsureSuccessStatusCode();
        var auth = await register.Content.ReadFromJsonAsync<AuthResponse>(JsonDefaults.Options);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        var targetResponse = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            "Payments", null, "💸", null,
            [
                new FieldInput("Amount", FieldType.Number, false, new FieldConfig(), AggregationType.None, false, true, null)
            ]), JsonDefaults.Options);
        targetResponse.EnsureSuccessStatusCode();
        var target = await targetResponse.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options);
        var amount = Assert.Single(target!.Fields);
        var targetRecordResponse = await client.PostAsJsonAsync($"/api/collections/{target.Id}/records",
            new SaveRecordRequest(new Dictionary<string, JsonElement>
            {
                [amount.Key] = JsonSerializer.SerializeToElement(12m)
            }, null), JsonDefaults.Options);
        targetRecordResponse.EnsureSuccessStatusCode();
        var targetRecord = await targetRecordResponse.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options);

        var sourceResponse = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            "Invoices", null, "🧾", null,
            [
                new FieldInput("Payment", FieldType.Reference, false, new FieldConfig { TargetCollectionId = target!.Id },
                    AggregationType.None, false, true, null),
                new FieldInput("Paid amount", FieldType.Lookup, false, new FieldConfig
                {
                    RelationFieldName = "Payment",
                    TargetFieldKey = amount.Key
                }, AggregationType.Sum, false, true, null),
                new FieldInput("Total paid", FieldType.Rollup, false, new FieldConfig
                {
                    RelationFieldName = "Payment",
                    TargetFieldKey = amount.Key,
                    RollupAggregation = AggregationType.Sum
                }, AggregationType.None, false, true, null),
                new FieldInput("Payment count", FieldType.Rollup, false, new FieldConfig
                {
                    RelationFieldName = "Payment",
                    TargetFieldKey = amount.Key,
                    RollupAggregation = AggregationType.Count
                }, AggregationType.None, false, true, null),
                new FieldInput("Payments", FieldType.MultiReference, false,
                    new FieldConfig { TargetCollectionId = target.Id },
                    AggregationType.None, false, true, null),
                new FieldInput("Payment amounts", FieldType.Lookup, false, new FieldConfig
                {
                    RelationFieldName = "Payments",
                    TargetFieldKey = amount.Key
                }, AggregationType.None, false, true, null)
            ]), JsonDefaults.Options);
        sourceResponse.EnsureSuccessStatusCode();
        var source = await sourceResponse.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options);
        var sourceFields = source!.Fields.ToDictionary(field => field.Name);

        var recordResponse = await client.PostAsJsonAsync($"/api/collections/{source.Id}/records",
            new SaveRecordRequest(new Dictionary<string, JsonElement>
            {
                [sourceFields["Payment"].Key] = JsonSerializer.SerializeToElement(targetRecord!.Record.Id),
                [sourceFields["Payments"].Key] = JsonSerializer.SerializeToElement(new[] { targetRecord.Record.Id })
            }, null), JsonDefaults.Options);
        recordResponse.EnsureSuccessStatusCode();
        var record = await recordResponse.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options);
        Assert.Equal(12m, record!.Record.Values[sourceFields["Paid amount"].Key].GetDecimal());
        Assert.Equal(12m, record.Record.Values[sourceFields["Total paid"].Key].GetDecimal());
        Assert.Equal(1, record.Record.Values[sourceFields["Payment count"].Key].GetInt32());
        var lookupAmounts = record.Record.Values[sourceFields["Payment amounts"].Key];
        Assert.Equal(JsonValueKind.Array, lookupAmounts.ValueKind);
        Assert.Single(lookupAmounts.EnumerateArray());

        var filters = Uri.EscapeDataString(JsonSerializer.Serialize(new[]
        {
            new { fieldId = sourceFields["Paid amount"].Id, @operator = "greaterThan", value = 11 }
        }));
        var filtered = await client.GetFromJsonAsync<RecordListResult>(
            $"/api/collections/{source.Id}/records?filters={filters}", JsonDefaults.Options);
        Assert.Equal(1, filtered!.Total);

        var forged = await client.PatchAsJsonAsync($"/api/records/{record.Record.Id}",
            new SaveRecordRequest(new Dictionary<string, JsonElement>
            {
                [sourceFields["Payment"].Key] = JsonSerializer.SerializeToElement(targetRecord.Record.Id),
                [sourceFields["Paid amount"].Key] = JsonSerializer.SerializeToElement(999m)
            }, record.Record.Version), JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, forged.StatusCode);

        var deleteTargetField = await client.DeleteAsync($"/api/fields/{amount.Id}");
        Assert.Equal(HttpStatusCode.Conflict, deleteTargetField.StatusCode);
    }
}
