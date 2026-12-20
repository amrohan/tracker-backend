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

public sealed class SavedCollectionViewsIntegrationTests
{
    private sealed class TestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"tracker-saved-views-{Guid.NewGuid():N}";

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
    public async Task Saved_views_are_collection_scoped_user_data_with_validated_view_configuration()
    {
        await using var factory = new TestAppFactory();
        using var client = factory.CreateClient();
        var register = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            $"saved-views-{Guid.NewGuid():N}@example.com", "StrongPass123!", "Saved Views"), JsonDefaults.Options);
        register.EnsureSuccessStatusCode();
        var auth = await register.Content.ReadFromJsonAsync<AuthResponse>(JsonDefaults.Options);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);

        var collectionResponse = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            "View tests", null, "📋", null,
            [
                new FieldInput("Status", FieldType.Select, false, new FieldConfig { Options = ["Open", "Closed"] },
                    AggregationType.None, false, true, null),
                new FieldInput("Due date", FieldType.Date, false, new FieldConfig(),
                    AggregationType.None, false, true, null),
                new FieldInput("Completed", FieldType.Boolean, false, new FieldConfig(),
                    AggregationType.None, false, true, null),
                new FieldInput("Cover URL", FieldType.Url, false, new FieldConfig(),
                    AggregationType.None, false, true, null)
            ]), JsonDefaults.Options);
        collectionResponse.EnsureSuccessStatusCode();
        var collection = await collectionResponse.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options);
        var status = Assert.Single(collection!.Fields, field => field.Name == "Status");
        var dueDate = Assert.Single(collection.Fields, field => field.Name == "Due date");
        var completed = Assert.Single(collection.Fields, field => field.Name == "Completed");
        var coverUrl = Assert.Single(collection.Fields, field => field.Name == "Cover URL");

        var calendarConfig = JsonSerializer.Serialize(new
        {
            dateFieldId = dueDate.Id,
            calendarTitleFieldId = status.Id,
            calendarHighlightFieldId = completed.Id,
            calendarFieldIds = new[] { completed.Id }
        });
        var calendar = await client.PostAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views",
            new SavedCollectionViewRequest("Due dates", "calendar", calendarConfig),
            JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.Created, calendar.StatusCode);

        var galleryConfig = JsonSerializer.Serialize(new { galleryCoverFieldId = coverUrl.Id });
        var gallery = await client.PostAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views",
            new SavedCollectionViewRequest("People gallery", "gallery", galleryConfig),
            JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.Created, gallery.StatusCode);

        var invalidGallery = await client.PostAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views",
            new SavedCollectionViewRequest(
                "Invalid gallery",
                "gallery",
                JsonSerializer.Serialize(new { galleryCoverFieldId = dueDate.Id })),
            JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, invalidGallery.StatusCode);

        var invalidCalendar = await client.PostAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views",
            new SavedCollectionViewRequest(
                "Invalid calendar",
                "calendar",
                JsonSerializer.Serialize(new
                {
                    dateFieldId = dueDate.Id,
                    calendarHighlightFieldId = dueDate.Id
                })),
            JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, invalidCalendar.StatusCode);

        var configJson = JsonSerializer.Serialize(new { groupByFieldId = status.Id, filters = Array.Empty<object>() });
        var create = await client.PostAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views",
            new SavedCollectionViewRequest("Open by status", "kanban", configJson),
            JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = await create.Content.ReadFromJsonAsync<SavedCollectionViewDto>(JsonDefaults.Options);
        Assert.Equal("kanban", created!.Type);
        Assert.Equal("Open by status", created.Name);

        var list = await client.GetFromJsonAsync<SavedCollectionViewDto[]>(
            $"/api/collections/{collection.Id}/saved-views", JsonDefaults.Options);
        Assert.Contains(list!, view => view.Id == created.Id);

        var invalid = await client.PostAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views",
            new SavedCollectionViewRequest(
                "Invalid board",
                "kanban",
                JsonSerializer.Serialize(new { groupByFieldId = dueDate.Id })),
            JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var update = await client.PutAsJsonAsync(
            $"/api/collections/{collection.Id}/saved-views/{created.Id}",
            new SavedCollectionViewRequest("Renamed board", "kanban", configJson),
            JsonDefaults.Options);
        update.EnsureSuccessStatusCode();
        var updated = await update.Content.ReadFromJsonAsync<SavedCollectionViewDto>(JsonDefaults.Options);
        Assert.Equal("Renamed board", updated!.Name);

        var delete = await client.DeleteAsync($"/api/collections/{collection.Id}/saved-views/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    }
}
