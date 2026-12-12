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
using PersonalTracker.Application.Abstractions;
using PersonalTracker.Application.Common;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Domain.Enums;
using PersonalTracker.Domain.ValueObjects;
using PersonalTracker.Infrastructure.Persistence;
using Xunit;

namespace PersonalTracker.Tests;

public sealed class RichTextFieldIntegrationTests
{
    private sealed class StubEmailService : IEmailService
    {
        public Task SendAsync(EmailMessage message, CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class TestAppFactory : WebApplicationFactory<Program>
    {
        private readonly string _dbName = $"tracker-richtext-test-{Guid.NewGuid():N}";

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
                services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(_dbName));

                services.RemoveAll<IEmailService>();
                services.AddSingleton<IEmailService>(new StubEmailService());
            });
        }
    }

    private static async Task<HttpClient> CreateAuthenticatedClientAsync(TestAppFactory factory)
    {
        var client = factory.CreateClient();
        var reg = await client.PostAsJsonAsync("/api/auth/register", new RegisterRequest(
            $"rt-{Guid.NewGuid():N}@example.com",
            "Journal User",
            "StrongPass123!"
        ));
        reg.EnsureSuccessStatusCode();
        var auth = await reg.Content.ReadFromJsonAsync<AuthResponse>(JsonDefaults.Options);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.AccessToken);
        return client;
    }

    private static JsonElement SampleDoc(string headingText, string paragraphText, bool taskChecked = true, string href = "https://example.com")
    {
        return JsonSerializer.SerializeToElement(new
        {
            type = "doc",
            content = new object[]
            {
                new
                {
                    type = "heading",
                    attrs = new { level = 2 },
                    content = new object[] { new { type = "text", text = headingText } }
                },
                new
                {
                    type = "paragraph",
                    content = new object[]
                    {
                        new
                        {
                            type = "text",
                            marks = new object[] { new { type = "strong" }, new { type = "em" } },
                            text = paragraphText
                        },
                        new
                        {
                            type = "text",
                            marks = new object[] { new { type = "link", attrs = new { href, target = "_blank" } } },
                            text = " reference"
                        }
                    }
                },
                new
                {
                    type = "task_list",
                    content = new object[]
                    {
                        new
                        {
                            type = "task_item",
                            attrs = new { @checked = taskChecked },
                            content = new object[]
                            {
                                new { type = "paragraph", content = new object[] { new { type = "text", text = "Verify checklist" } } }
                            }
                        }
                    }
                },
                new
                {
                    type = "blockquote",
                    content = new object[]
                    {
                        new { type = "paragraph", content = new object[] { new { type = "text", text = "Quoted note" } } }
                    }
                }
            }
        }, JsonDefaults.Options);
    }

    [Fact]
    public async Task RichText_Metadata_FieldConfig_RecordLifecycle_Search_Filter_Sort_And_Export_Work()
    {
        await using var factory = new TestAppFactory();
        using var client = await CreateAuthenticatedClientAsync(factory);

        // 1. Metadata catalog exposes richText
        var metaResp = await client.GetAsync("/api/meta/field-types");
        metaResp.EnsureSuccessStatusCode();
        var meta = await metaResp.Content.ReadFromJsonAsync<List<FieldTypeInfoDto>>(JsonDefaults.Options);
        var rtInfo = Assert.Single(meta!, m => m.Type == FieldType.RichText);
        Assert.Equal(ValueKind.Text, rtInfo.Kind);
        Assert.True(rtInfo.Sortable);
        Assert.Contains(FilterOperator.Contains, rtInfo.Operators);

        // 2. Create collection with required RichText field + placeholder & defaultValue
        var defaultDoc = SampleDoc("Default Heading", "Starter note");
        var createColResp = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            "Daily Journal",
            "Structured entries",
            "📔",
            null,
            [
                new FieldInput("Title", FieldType.Text, true, new FieldConfig(), AggregationType.None, true, true, null),
                new FieldInput("Body", FieldType.RichText, true, new FieldConfig
                {
                    Placeholder = "Write your reflection...",
                    DefaultValue = defaultDoc
                }, AggregationType.Count, false, true, "Formatted journal notes")
            ]
        ), JsonDefaults.Options);
        createColResp.EnsureSuccessStatusCode();
        var col = await createColResp.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options);
        var bodyField = Assert.Single(col!.Fields, f => f.Key == "body");
        Assert.Equal("Write your reflection...", bodyField.Config.Placeholder);
        Assert.True(bodyField.Config.DefaultValue.HasValue);

        // 3. Reject empty ProseMirror doc when RichText field is required
        var emptyDoc = JsonSerializer.SerializeToElement(new
        {
            type = "doc",
            content = new[] { new { type = "paragraph" } }
        }, JsonDefaults.Options);
        var invalidEmpty = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement>
            {
                ["title"] = JsonSerializer.SerializeToElement("Day 1", JsonDefaults.Options),
                ["body"] = emptyDoc
            },
            null
        ), JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, invalidEmpty.StatusCode);

        // 4. Create formatted record, fetch, and edit it
        var doc1 = SampleDoc("Beta Entry", "Alpha focus notes");
        var rec1Resp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement>
            {
                ["title"] = JsonSerializer.SerializeToElement("Day 1", JsonDefaults.Options),
                ["body"] = doc1
            },
            null
        ), JsonDefaults.Options);
        rec1Resp.EnsureSuccessStatusCode();
        var rec1 = await rec1Resp.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options);
        Assert.Equal("doc", rec1!.Record.Values["body"].GetProperty("type").GetString());

        // Create second record for sort/search/filter
        var doc2 = SampleDoc("Zebra Entry", "Zebra summary", taskChecked: false);
        var rec2Resp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement>
            {
                ["title"] = JsonSerializer.SerializeToElement("Day 2", JsonDefaults.Options),
                ["body"] = doc2
            },
            null
        ), JsonDefaults.Options);
        rec2Resp.EnsureSuccessStatusCode();

        // Patch first record preserving structured JSON
        var updatedDoc1 = SampleDoc("Updated Heading", "Alpha updated notes");
        var patchResp = await client.PatchAsJsonAsync($"/api/records/{rec1.Record.Id}", new SaveRecordRequest(
            new Dictionary<string, JsonElement> { ["body"] = updatedDoc1 },
            rec1.Record.Version
        ), JsonDefaults.Options);
        patchResp.EnsureSuccessStatusCode();
        var patched = await patchResp.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options);
        Assert.Contains("Alpha updated notes", RichTextContent.ExtractPlainText(patched!.Record.Values["body"]));

        // 5. Search works on extracted plain text
        var searchResp = await client.GetAsync($"/api/collections/{col.Id}/records?search=Alpha");
        searchResp.EnsureSuccessStatusCode();
        var searchList = await searchResp.Content.ReadFromJsonAsync<RecordListResult>(JsonDefaults.Options);
        Assert.Equal(1, searchList!.Total);
        Assert.Equal(rec1.Record.Id, searchList.Items[0].Id);

        // 6. Filter works with Contains on RichText field
        var filterJson = Uri.EscapeDataString(JsonSerializer.Serialize(new[]
        {
            new { fieldId = bodyField.Id, @operator = "contains", value = "Zebra" }
        }));
        var filterResp = await client.GetAsync($"/api/collections/{col.Id}/records?filters={filterJson}");
        filterResp.EnsureSuccessStatusCode();
        var filterList = await filterResp.Content.ReadFromJsonAsync<RecordListResult>(JsonDefaults.Options);
        Assert.Equal(1, filterList!.Total);

        // 7. Sort works by plain text
        var sortResp = await client.GetAsync($"/api/collections/{col.Id}/records?sortBy={bodyField.Id}&sortDir=asc");
        sortResp.EnsureSuccessStatusCode();
        var sortedList = await sortResp.Content.ReadFromJsonAsync<RecordListResult>(JsonDefaults.Options);
        Assert.Equal(2, sortedList!.Total);
        Assert.Equal(rec1.Record.Id, sortedList.Items[0].Id); // "Updated Heading..." < "Zebra Entry..."

        // 8. Export CSV outputs clean plain text instead of raw JSON or HTML tags
        var csvResp = await client.GetAsync($"/api/collections/{col.Id}/records/export");
        csvResp.EnsureSuccessStatusCode();
        var csvText = await csvResp.Content.ReadAsStringAsync();
        Assert.Contains("Alpha updated notes reference", csvText);
        Assert.DoesNotContain("\"type\":\"doc\"", csvText);

        // 9. Bulk Import preserves both plain text and serialized ProseMirror JSON
        var importedSerialized = SampleDoc("Imported Title", "Formatted import line").GetRawText();
        var importResp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/import", new ImportRequest(
            [
                new ImportMapping(0, col.Fields.First(f => f.Key == "title").Id, null, false),
                new ImportMapping(1, bodyField.Id, null, false)
            ],
            [
                ["Imported Plain", "Plain text body"],
                ["Imported Rich", importedSerialized]
            ],
            new ImportOptions(false, MissingPolicy.Error, MissingPolicy.Error, "UTC"),
            DryRun: false
        ), JsonDefaults.Options);
        importResp.EnsureSuccessStatusCode();
        var importResult = await importResp.Content.ReadFromJsonAsync<ImportResult>(JsonDefaults.Options);
        Assert.Equal(2, importResult!.Imported);

        var importedSearch = await client.GetFromJsonAsync<RecordListResult>(
            $"/api/collections/{col.Id}/records?search=Formatted",
            JsonDefaults.Options);
        Assert.Equal(1, importedSearch!.Total);
        Assert.Equal("doc", importedSearch.Items[0].Values["body"].GetProperty("type").GetString());
    }

    [Fact]
    public async Task RichText_Security_And_TypeConversion_WorkSafely()
    {
        await using var factory = new TestAppFactory();
        using var client = await CreateAuthenticatedClientAsync(factory);

        var colResp = await client.PostAsJsonAsync("/api/collections", new CreateCollectionRequest(
            "Notes", null, "📝", null,
            [
                new FieldInput("Content", FieldType.RichText, false, new FieldConfig(), AggregationType.None, true, true, null)
            ]
        ), JsonDefaults.Options);
        colResp.EnsureSuccessStatusCode();
        var col = await colResp.Content.ReadFromJsonAsync<CollectionDetailDto>(JsonDefaults.Options);
        var field = Assert.Single(col!.Fields);

        // Reject base64 image payloads
        var base64Doc = JsonSerializer.SerializeToElement(new
        {
            type = "doc",
            content = new object[]
            {
                new { type = "image", attrs = new { src = "data:image/png;base64,iVBORw0KGgo=" } }
            }
        }, JsonDefaults.Options);

        var imgResp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement> { ["content"] = base64Doc },
            null
        ), JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, imgResp.StatusCode);

        // Reject javascript: link payloads
        var jsLinkDoc = SampleDoc("Bad link", "Click", href: "javascript:alert(1)");
        var jsResp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement> { ["content"] = jsLinkDoc },
            null
        ), JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, jsResp.StatusCode);

        // Reject malformed object payloads
        var malformed = JsonSerializer.SerializeToElement(new { foo = "bar" }, JsonDefaults.Options);
        var malResp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement> { ["content"] = malformed },
            null
        ), JsonDefaults.Options);
        Assert.Equal(HttpStatusCode.BadRequest, malResp.StatusCode);

        // Valid plain-text import/creation wraps cleanly into ProseMirror JSON
        var plainResp = await client.PostAsJsonAsync($"/api/collections/{col.Id}/records", new SaveRecordRequest(
            new Dictionary<string, JsonElement>
            {
                ["content"] = JsonSerializer.SerializeToElement("Line one\nLine two", JsonDefaults.Options)
            },
            null
        ), JsonDefaults.Options);
        plainResp.EnsureSuccessStatusCode();
        var plainCreated = await plainResp.Content.ReadFromJsonAsync<RecordDetailResult>(JsonDefaults.Options);
        Assert.Equal("doc", plainCreated!.Record.Values["content"].GetProperty("type").GetString());

        // Type conversion RichText -> LongText extracts plain text cleanly
        var convertResp = await client.PatchAsJsonAsync($"/api/fields/{field.Id}", new UpdateFieldRequest(
            null, FieldType.LongText, null, null, null, null, null, null
        ), JsonDefaults.Options);
        convertResp.EnsureSuccessStatusCode();

        var afterConvert = await client.GetFromJsonAsync<RecordDetailResult>($"/api/records/{plainCreated.Record.Id}", JsonDefaults.Options);
        Assert.Equal(JsonValueKind.String, afterConvert!.Record.Values["content"].ValueKind);
        Assert.Contains("Line one", afterConvert.Record.Values["content"].GetString());

        // Type conversion LongText -> RichText wraps plain text back into structured JSON
        var backResp = await client.PatchAsJsonAsync($"/api/fields/{field.Id}", new UpdateFieldRequest(
            null, FieldType.RichText, null, null, null, null, null, null
        ), JsonDefaults.Options);
        backResp.EnsureSuccessStatusCode();

        var afterBack = await client.GetFromJsonAsync<RecordDetailResult>($"/api/records/{plainCreated.Record.Id}", JsonDefaults.Options);
        Assert.Equal("doc", afterBack!.Record.Values["content"].GetProperty("type").GetString());
    }

}
