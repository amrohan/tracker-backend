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

        var rename = await client.PatchAsJsonAsync($"/api/fields/{amountField.Id}", new UpdateFieldRequest(
            "Principal", null, null, null, null, null, null, null), JsonDefaults.Options);
        rename.EnsureSuccessStatusCode();
        var renamedRecord = await client.GetFromJsonAsync<RecordDetailResult>(
            $"/api/records/{detail.Record.Id}", JsonDefaults.Options);
        Assert.Equal(24m, renamedRecord!.Record.Values["total"].GetDecimal());
    }
}
