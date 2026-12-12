using System.Security.Cryptography;
using System.Text.Json;
using PersonalTracker.Application.Abstractions;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Application.Formula;
using PersonalTracker.Domain.Entities;
using PersonalTracker.Domain.Exceptions;

namespace PersonalTracker.Application.Services;

public sealed class ShareLinkService(
    IShareLinkRepository repo,
    ICollectionRepository collections,
    IFieldRepository fields,
    IRecordRepository records,
    IFieldTypeRegistry registry,
    IReferenceResolver resolver,
    IRelationFieldEvaluator relationFieldEvaluator,
    ICurrentUser currentUser,
    IUnitOfWork uow,
    IUserRepository users) : IShareLinkService
{
    public async Task<IReadOnlyList<ShareLinkDto>> ListAsync(Guid collectionId, CancellationToken ct)
    {
        var uid = currentUser.Id;
        await EnsureOwnerAsync(collectionId, uid, ct);
        var links = await repo.ListByCollectionAsync(collectionId, uid, ct);
        return links.Select(ToDto).ToList();
    }

    public async Task<ShareLinkDto> CreateAsync(Guid collectionId, CreateShareLinkRequest request, CancellationToken ct)
    {
        var uid = currentUser.Id;
        await EnsureOwnerAsync(collectionId, uid, ct);

        var link = new ShareLink
        {
            CollectionId = collectionId,
            OwnerId = uid,
            Token = GenerateToken(),
            Label = request.Label?.Trim(),
            ExpiresAt = request.ExpiresAt,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
        };
        await repo.AddAsync(link, ct);
        await uow.SaveChangesAsync(ct);
        return ToDto(link);
    }

    public async Task<ShareLinkDto> RevokeAsync(Guid linkId, CancellationToken ct)
    {
        var link = await GetOwnedLinkAsync(linkId, ct);
        link.IsActive = false;
        await uow.SaveChangesAsync(ct);
        return ToDto(link);
    }

    public async Task DeleteAsync(Guid linkId, CancellationToken ct)
    {
        var link = await GetOwnedLinkAsync(linkId, ct);
        repo.Remove(link);
        await uow.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<RecordShareLinkDto>> ListRecordLinksAsync(
        Guid recordId, CancellationToken ct)
    {
        var ownerId = currentUser.Id;
        await EnsureRecordOwnerAsync(recordId, ownerId, ct);
        var links = await repo.ListByRecordAsync(recordId, ownerId, ct);
        return links.Select(ToRecordDto).ToList();
    }

    public async Task<RecordShareLinkDto> CreateRecordLinkAsync(
        Guid recordId, CreateRecordShareLinkRequest request, CancellationToken ct)
    {
        var ownerId = currentUser.Id;
        var record = await EnsureRecordOwnerAsync(recordId, ownerId, ct);
        var link = new ShareLink
        {
            CollectionId = record.CollectionId,
            OwnerId = ownerId,
            RecordId = recordId,
            Token = GenerateToken(),
            RequiresSignIn = request.RequiresSignIn,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
        };
        await repo.AddAsync(link, ct);
        await uow.SaveChangesAsync(ct);
        return ToRecordDto(link);
    }

    public async Task DeleteRecordLinkAsync(
        Guid recordId, Guid linkId, CancellationToken ct)
    {
        var link = await GetOwnedLinkAsync(linkId, ct);
        if (link.RecordId != recordId)
            throw new NotFoundException("Record share link not found.");
        repo.Remove(link);
        await uow.SaveChangesAsync(ct);
    }

    public async Task<PublicCollectionDto> GetPublicCollectionAsync(string token, CancellationToken ct)
    {
        var link = await GetActiveLink(token, ct);
        if (link.RecordId is not null)
            throw new NotFoundException("Share link not found.");

        return await ToPublicCollectionAsync(link, ct);
    }

    public async Task<PublicRecordListDto> GetPublicRecordsAsync(string token, int page, int pageSize, CancellationToken ct)
    {
        var link = await GetActiveLink(token, ct);
        if (link.RecordId is not null)
            throw new NotFoundException("Share link not found.");

        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);

        // Fetch all records for the owner's collection, no user-scoped filter needed here
        var all = await records.ListByCollectionAsync(link.CollectionId, link.OwnerId, track: false, ct);
        var collectionFields = await fields.ListByCollectionAsync(link.CollectionId, track: false, ct);
        var formulaProgram = FormulaProgram.Compile(collectionFields);
        var total = all.Count;
        var pageRecords = all
            .OrderByDescending(r => r.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToList();
        var pageRows = pageRecords.Select(record =>
            new RecordRow(record, RecordData.Parse(record.Data))).ToList();
        await relationFieldEvaluator.ApplyAsync(link.OwnerId, collectionFields, pageRows, ct);
        foreach (var row in pageRows) formulaProgram.Apply(row.Values);
        var items = pageRows.Select(row => new PublicRecordDto(
            row.Entity.Id, DeserializeValues(row.Values), row.Entity.CreatedAt, row.Entity.UpdatedAt)).ToList();
        var referenceFields = collectionFields
            .Where(f => registry.Get(f.Type).IsReference)
            .ToList();
        var referenceIds = pageRows
            .SelectMany(row => ReferenceIds.From(row, referenceFields))
            .Distinct()
            .ToList();
        var references = await resolver.ResolveAsync(link.OwnerId, referenceIds, ct);

        return new PublicRecordListDto(items, total, page, pageSize, references);
    }

    public async Task<PublicRecordShareDto> GetSharedRecordAsync(
        string token, bool isAuthenticated, CancellationToken ct)
    {
        var link = await GetActiveLink(token, ct);
        if (link.RecordId is not { } recordId)
            throw new NotFoundException("Record share link not found.");
        if (link.RequiresSignIn && !isAuthenticated)
            throw new AuthenticationFailedException("Sign in to open this record.");

        var record = await records.GetAsync(recordId, link.OwnerId, track: false, ct)
                     ?? throw new NotFoundException("Record not found.");
        var collection = await ToPublicCollectionAsync(link, ct);
        var recordFields = await fields.ListByCollectionAsync(
            link.CollectionId, track: false, ct);
        var formulaProgram = FormulaProgram.Compile(recordFields);
        var referenceFields = recordFields
            .Where(f => registry.Get(f.Type).IsReference)
            .ToList();
        var row = new RecordRow(record, RecordData.Parse(record.Data));
        await relationFieldEvaluator.ApplyAsync(link.OwnerId, recordFields, [row], ct);
        formulaProgram.Apply(row.Values);
        var references = await resolver.ResolveAsync(
            link.OwnerId,
            ReferenceIds.From(row, referenceFields),
            ct);
        var publicRecord = new PublicRecordDto(
            record.Id,
            DeserializeValues(row.Values),
            record.CreatedAt,
            record.UpdatedAt);

        return new PublicRecordShareDto(collection, publicRecord, references);
    }

    // ─── helpers ───────────────────────────────────────────────────────────────

    private async Task<TrackerRecord> EnsureRecordOwnerAsync(
        Guid recordId, Guid ownerId, CancellationToken ct)
    {
        var record = await records.GetAsync(recordId, ownerId, track: false, ct)
                     ?? throw new NotFoundException("Record not found.");
        var collection = await collections.GetAsync(
            record.CollectionId, ownerId, includeFields: false, track: false, ct)
                         ?? throw new NotFoundException("Collection not found.");
        if (collection.UserId != ownerId)
            throw new ForbiddenException("Only the collection owner can manage record share links.");
        return record;
    }

    private async Task<PublicCollectionDto> ToPublicCollectionAsync(
        ShareLink link, CancellationToken ct)
    {
        var col = await collections.GetAsync(
                      link.CollectionId, link.OwnerId, includeFields: true, track: false, ct)
                  ?? throw new NotFoundException("Collection not found.");
        var owner = await users.GetByIdAsync(link.OwnerId, ct);

        return new PublicCollectionDto(
            col.Id, col.Name, col.Description, col.Icon,
            col.CoverType.ToString().ToLowerInvariant(), col.CoverValue,
            col.CoverUpdatedAt.HasValue
                ? new DateTimeOffset(col.CoverUpdatedAt.Value).ToUnixTimeSeconds()
                : null,
            col.Fields
                .OrderBy(f => f.SortOrder)
                .Select(f => new PublicFieldDto(
                    f.Id, f.Name, f.Key,
                    JsonNamingPolicy.CamelCase.ConvertName(f.Type.ToString()),
                    f.IsTitle, f.ShowInList))
                .ToList(),
            owner?.DisplayName ?? "Unknown");
    }

    private async Task EnsureOwnerAsync(Guid collectionId, Guid uid, CancellationToken ct)
    {
        var col = await collections.GetAsync(collectionId, uid, includeFields: false, track: false, ct)
            ?? throw new NotFoundException("Collection not found.");
        if (col.UserId != uid)
            throw new ForbiddenException("Only the collection owner can manage share links.");
    }

    private async Task<ShareLink> GetOwnedLinkAsync(Guid linkId, CancellationToken ct)
    {
        var uid = currentUser.Id;
        return await repo.GetAsync(linkId, uid, ct)
               ?? throw new NotFoundException("Share link not found.");
    }

    private async Task<ShareLink> GetActiveLink(string token, CancellationToken ct)
    {
        var link = await repo.GetByTokenAsync(token, ct)
                   ?? throw new NotFoundException("Share link not found.");

        if (!link.IsActive || (link.ExpiresAt.HasValue && link.ExpiresAt.Value < DateTime.UtcNow))
            throw new NotFoundException("This share link is no longer active.");

        return link;
    }

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }

    private static IReadOnlyDictionary<string, object?> DeserializeValues(
        IReadOnlyDictionary<string, JsonElement> values) =>
        values.ToDictionary(item => item.Key, item => ToObject(item.Value));

    private static object? ToObject(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.TryGetInt64(out var integer)
                ? integer
                : value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Null => null,
            JsonValueKind.Array => value.EnumerateArray().Select(ToObject).ToList(),
            JsonValueKind.Object => value
                .EnumerateObject()
                .ToDictionary(item => item.Name, item => ToObject(item.Value)),
            _ => null,
        };

    private static ShareLinkDto ToDto(ShareLink l) =>
        new(l.Id, l.CollectionId, l.Token, l.Label, l.ExpiresAt, l.IsActive, l.CreatedAt);

    private static RecordShareLinkDto ToRecordDto(ShareLink link) =>
        new(link.Id, link.RecordId!.Value, link.Token, link.RequiresSignIn,
            link.IsActive, link.CreatedAt);
}
