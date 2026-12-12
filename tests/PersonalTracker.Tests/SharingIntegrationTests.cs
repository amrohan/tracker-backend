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

public sealed class SharingIntegrationTests
{
    private sealed class TestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"tracker-sharing-test-{Guid.NewGuid():N}";

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting(
                "ConnectionStrings:Default",
                "Host=localhost;Database=unused;Username=unused;Password=unused");
            builder.UseSetting(
                "Jwt:SigningKey",
                "integration-test-signing-key-at-least-32-chars");

            builder.ConfigureServices(services =>
            {
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.RemoveAll<AppDbContext>();
                services.AddDbContext<AppDbContext>(options =>
                    options.UseInMemoryDatabase(_dbName));
            });
        }
    }

    [Fact]
    public async Task Record_Share_Modes_Are_Enforced_And_Public_Reference_Labels_Are_Resolved()
    {
        await using var factory = new TestAppFactory();
        using var owner = await CreateAuthenticatedClientAsync(factory);

        var targetCollection = await CreateCollectionAsync(
            owner,
            "Lenders",
            [
                new FieldInput(
                    "Name", FieldType.Text, true, new FieldConfig(),
                    AggregationType.None, true, true, null)
            ]);
        var lender = await CreateRecordAsync(
            owner,
            targetCollection.Id,
            new Dictionary<string, JsonElement>
            {
                ["name"] = JsonSerializer.SerializeToElement("Acme Lending")
            });

        var transactionCollection = await CreateCollectionAsync(
            owner,
            "Transactions",
            [
                new FieldInput(
                    "Lender",
                    FieldType.Reference,
                    false,
                    new FieldConfig { TargetCollectionId = targetCollection.Id },
                    AggregationType.None,
                    false,
                    true,
                    null)
            ]);
        var transaction = await CreateRecordAsync(
            owner,
            transactionCollection.Id,
            new Dictionary<string, JsonElement>
            {
                ["lender"] = JsonSerializer.SerializeToElement(lender.Record.Id.ToString())
            });

        var collectionLinkResponse = await owner.PostAsJsonAsync(
            $"/api/collections/{transactionCollection.Id}/share-links",
            new CreateShareLinkRequest(null, null),
            JsonDefaults.Options);
        collectionLinkResponse.EnsureSuccessStatusCode();
        var collectionLink = await collectionLinkResponse.Content
            .ReadFromJsonAsync<ShareLinkDto>(JsonDefaults.Options);

        var publicCollection = await owner.GetFromJsonAsync<PublicCollectionDto>(
            $"/api/public/share/{collectionLink!.Token}",
            JsonDefaults.Options);
        Assert.Equal(
            "reference",
            Assert.Single(publicCollection!.Fields, field => field.Name == "Lender").Type);

        var publicRecords = await owner.GetFromJsonAsync<PublicRecordListDto>(
            $"/api/public/share/{collectionLink.Token}/records",
            JsonDefaults.Options);
        Assert.Equal("Acme Lending", publicRecords!.References[lender.Record.Id].Label);

        var anonymousLink = await CreateRecordLinkAsync(
            owner, transaction.Record.Id, requiresSignIn: false);
        var anonymousRecord = await owner.GetFromJsonAsync<PublicRecordShareDto>(
            $"/api/public/record-share/{anonymousLink.Token}",
            JsonDefaults.Options);
        Assert.Equal(transaction.Record.Id, anonymousRecord!.Record.Id);
        Assert.Equal("Acme Lending", anonymousRecord.References[lender.Record.Id].Label);

        var signInLink = await CreateRecordLinkAsync(
            owner, transaction.Record.Id, requiresSignIn: true);
        var anonymousDenied = await owner.GetAsync(
            $"/api/public/record-share/{signInLink.Token}");
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousDenied.StatusCode);

        using var otherUser = await CreateAuthenticatedClientAsync(factory);
        var authenticatedRecord = await otherUser.GetFromJsonAsync<PublicRecordShareDto>(
            $"/api/record-share/{signInLink.Token}",
            JsonDefaults.Options);
        Assert.Equal(transaction.Record.Id, authenticatedRecord!.Record.Id);

        var revokeResponse = await owner.DeleteAsync(
            $"/api/records/{transaction.Record.Id}/share-links/{anonymousLink.Id}");
        Assert.Equal(HttpStatusCode.NoContent, revokeResponse.StatusCode);
        var revokedShare = await owner.GetAsync(
            $"/api/public/record-share/{anonymousLink.Token}");
        Assert.Equal(HttpStatusCode.NotFound, revokedShare.StatusCode);
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(
        TestAppFactory factory)
    {
        var client = factory.CreateClient();
        var registerResponse = await client.PostAsJsonAsync(
            "/api/auth/register",
            new RegisterRequest(
                $"share-{Guid.NewGuid():N}@example.com",
                "StrongPass123!",
                "Share User"),
            JsonDefaults.Options);
        registerResponse.EnsureSuccessStatusCode();
        var auth = await registerResponse.Content
            .ReadFromJsonAsync<AuthResponse>(JsonDefaults.Options);
        client.DefaultRequestHeaders.Authorization =
            new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return client;
    }

    private static async Task<CollectionDetailDto> CreateCollectionAsync(
        HttpClient client,
        string name,
        List<FieldInput> fields)
    {
        var response = await client.PostAsJsonAsync(
            "/api/collections",
            new CreateCollectionRequest(name, null, "📋", null, fields),
            JsonDefaults.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content
            .ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options))!;
    }

    private static async Task<RecordDetailResult> CreateRecordAsync(
        HttpClient client,
        Guid collectionId,
        Dictionary<string, JsonElement> values)
    {
        var response = await client.PostAsJsonAsync(
            $"/api/collections/{collectionId}/records",
            new SaveRecordRequest(values, null),
            JsonDefaults.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content
            .ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options))!;
    }

    private static async Task<RecordShareLinkDto> CreateRecordLinkAsync(
        HttpClient client,
        Guid recordId,
        bool requiresSignIn)
    {
        var response = await client.PostAsJsonAsync(
            $"/api/records/{recordId}/share-links",
            new CreateRecordShareLinkRequest(requiresSignIn),
            JsonDefaults.Options);
        response.EnsureSuccessStatusCode();
        return (await response.Content
            .ReadFromJsonAsync<RecordShareLinkDto>(JsonDefaults.Options))!;
    }
}
