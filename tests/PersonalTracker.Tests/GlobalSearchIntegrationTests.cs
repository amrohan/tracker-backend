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

public sealed class GlobalSearchIntegrationTests
{
    private sealed class TestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"tracker-global-search-test-{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Default", "Host=localhost;Database=unused;Username=unused;Password=unused");
            builder.UseSetting("Jwt:SigningKey", "integration-test-signing-key-at-least-32-chars");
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
    public async Task Global_search_returns_matches_across_accessible_collections_only()
    {
        await using var factory = new TestAppFactory();
        using var owner = await CreateAuthenticatedClientAsync(factory, "Owner");

        var books = await CreateCollectionAsync(owner, "Books");
        var movies = await CreateCollectionAsync(owner, "Movies");
        var book = await CreateRecordAsync(owner, books.Id, "Forrest Gump book");
        var movie = await CreateRecordAsync(owner, movies.Id, "Forrest Gump movie");

        var response = await owner.GetFromJsonAsync<GlobalSearchResultDto>("/api/search?q=Forrest", JsonDefaults.Options);
        Assert.NotNull(response);
        Assert.Equal(2, response.Records.Count);
        Assert.Contains(response.Records, result =>
            result.CollectionId == books.Id && result.Record.Id == book.Record.Id);
        Assert.Contains(response.Records, result =>
            result.CollectionId == movies.Id && result.Record.Id == movie.Record.Id);
        Assert.All(response.Records, result => Assert.Equal("title", result.TitleFieldKey));

        using var otherUser = await CreateAuthenticatedClientAsync(factory, "Other");
        var inaccessible = await otherUser.GetFromJsonAsync<GlobalSearchResultDto>(
            "/api/search?q=Forrest", JsonDefaults.Options);
        Assert.Empty(inaccessible!.Records);

        var tooShort = await owner.GetFromJsonAsync<GlobalSearchResultDto>("/api/search?q=F", JsonDefaults.Options);
        Assert.Empty(tooShort!.Records);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(TestAppFactory factory, string displayName)
    {
        var client = factory.CreateClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            $"{displayName.ToLowerInvariant()}-{Guid.NewGuid():N}@example.com",
            "StrongPass123!",
            displayName), JsonDefaults.Options);
        register.EnsureSuccessStatusCode();
        var auth = await register.Content.ReadFromJsonAsync<AuthResponse>(JsonDefaults.Options);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return client;
    }

    private static async Task<CollectionDetailDto> CreateCollectionAsync(HttpClient client, string name)
    {
        var response = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            name,
            null,
            "📁",
            null,
            [new FieldInput("Title", FieldType.Text, false, new FieldConfig(),
                AggregationType.None, true, true, null)]), JsonDefaults.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options))!;
    }

    private static async Task<RecordDetailResult> CreateRecordAsync(HttpClient client, Guid collectionId, string title)
    {
        var response = await client.PostAsJsonAsync($"/api/collections/{collectionId}/records",
            new SaveRecordRequest(new Dictionary<string, JsonElement>
            {
                ["title"] = JsonSerializer.SerializeToElement(title)
            }, null), JsonDefaults.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options))!;
    }
}
