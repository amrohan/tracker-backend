using System.Security.Cryptography;
using System.Text.Json;
using PersonalTracker.Application.Abstractions;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Domain.Entities;
using PersonalTracker.Domain.Exceptions;

namespace PersonalTracker.Application.Services;

public sealed class ShareLinkService(
    IShareLinkRepository repo,
    ICollectionRepository collections,
    IRecordRepository records,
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

    public async Task<PublicCollectionDto> GetPublicCollectionAsync(string token, CancellationToken ct)
    {
        var link = await GetActiveLink(token, ct);

        var col = await collections.GetAsync(link.CollectionId, link.OwnerId, includeFields: true, track: false, ct)
                  ?? throw new NotFoundException("Collection not found.");

        var owner = await users.GetByIdAsync(link.OwnerId, ct);

        return new PublicCollectionDto(
            col.Id, col.Name, col.Description, col.Icon,
            col.CoverType.ToString().ToLowerInvariant(), col.CoverValue,
            col.CoverUpdatedAt.HasValue ? new DateTimeOffset(col.CoverUpdatedAt.Value).ToUnixTimeSeconds() : null,
            col.Fields
               .OrderBy(f => f.SortOrder)
               .Select(f => new PublicFieldDto(f.Id, f.Name, f.Key, f.Type.ToString(), f.IsTitle, f.ShowInList))
               .ToList(),
            owner?.DisplayName ?? "Unknown");
    }

    public async Task<PublicRecordListDto> GetPublicRecordsAsync(string token, int page, int pageSize, CancellationToken ct)
    {
        var link = await GetActiveLink(token, ct);

        pageSize = Math.Clamp(pageSize, 1, 100);
        page = Math.Max(1, page);

        // Fetch all records for the owner's collection, no user-scoped filter needed here
        var all = await records.ListByCollectionAsync(link.CollectionId, link.OwnerId, track: false, ct);
        var total = all.Count;
        var items = all
            .OrderByDescending(r => r.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .Select(r => new PublicRecordDto(
                r.Id,
                DeserializeValues(r.Data),
                r.CreatedAt,
                r.UpdatedAt))
            .ToList();

        return new PublicRecordListDto(items, total, page, pageSize);
    }

    // ─── helpers ───────────────────────────────────────────────────────────────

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

    private static IReadOnlyDictionary<string, object?> DeserializeValues(System.Text.Json.JsonDocument doc)
    {
        var dict = new Dictionary<string, object?>();
        foreach (var prop in doc.RootElement.EnumerateObject())
        {
            dict[prop.Name] = prop.Value.ValueKind switch
            {
                System.Text.Json.JsonValueKind.String => prop.Value.GetString(),
                System.Text.Json.JsonValueKind.Number => prop.Value.TryGetInt64(out var l) ? (object?)l : prop.Value.GetDouble(),
                System.Text.Json.JsonValueKind.True => true,
                System.Text.Json.JsonValueKind.False => false,
                System.Text.Json.JsonValueKind.Null => null,
                _ => prop.Value.GetRawText(),
            };
        }
        return dict;
    }

    private static ShareLinkDto ToDto(ShareLink l) =>
        new(l.Id, l.CollectionId, l.Token, l.Label, l.ExpiresAt, l.IsActive, l.CreatedAt);
}
