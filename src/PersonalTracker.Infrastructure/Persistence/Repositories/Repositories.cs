using Microsoft.EntityFrameworkCore;

namespace PersonalTracker.Infrastructure.Persistence.Repositories;

public sealed class UserRepository(AppDbContext db) : IUserRepository
{
    public Task<User?> GetByIdAsync(Guid id, CancellationToken ct) =>
        db.Users.FirstOrDefaultAsync(u => u.Id == id, ct);

    public Task<User?> GetByNormalizedEmailAsync(string normalizedEmail, CancellationToken ct) =>
        db.Users.FirstOrDefaultAsync(u => u.NormalizedEmail == normalizedEmail, ct);

    public Task<bool> EmailExistsAsync(string normalizedEmail, CancellationToken ct) =>
        db.Users.AnyAsync(u => u.NormalizedEmail == normalizedEmail, ct);

    public async Task AddAsync(User user, CancellationToken ct) => await db.Users.AddAsync(user, ct);
}

public sealed class RefreshTokenRepository(AppDbContext db) : IRefreshTokenRepository
{
    public Task<RefreshToken?> GetByHashAsync(string tokenHash, CancellationToken ct) =>
        db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    public Task<List<RefreshToken>> GetActiveForUserAsync(Guid userId, DateTime now, CancellationToken ct) =>
        db.RefreshTokens.Where(t => t.UserId == userId && t.RevokedAt == null && t.ExpiresAt > now).ToListAsync(ct);

    public async Task AddAsync(RefreshToken token, CancellationToken ct) => await db.RefreshTokens.AddAsync(token, ct);

    public async Task RemoveExpiredAsync(Guid userId, DateTime olderThan, CancellationToken ct)
    {
        var stale = await db.RefreshTokens
            .Where(t => t.UserId == userId && (t.ExpiresAt < olderThan || (t.RevokedAt != null && t.RevokedAt < olderThan)))
            .ToListAsync(ct);
        db.RefreshTokens.RemoveRange(stale);
    }
}

public sealed class PasswordResetTokenRepository(AppDbContext db) : IPasswordResetTokenRepository
{
    public Task<PasswordResetToken?> GetByHashAsync(string tokenHash, CancellationToken ct) =>
        db.PasswordResetTokens.FirstOrDefaultAsync(t => t.TokenHash == tokenHash, ct);

    public Task<List<PasswordResetToken>> GetActiveForUserAsync(Guid userId, DateTime now, CancellationToken ct) =>
        db.PasswordResetTokens
            .Where(t => t.UserId == userId && t.UsedAt == null && t.ExpiresAt > now)
            .ToListAsync(ct);

    public async Task AddAsync(PasswordResetToken token, CancellationToken ct) =>
        await db.PasswordResetTokens.AddAsync(token, ct);

    public async Task RemoveExpiredAsync(Guid userId, DateTime olderThan, CancellationToken ct)
    {
        var stale = await db.PasswordResetTokens
            .Where(t => t.UserId == userId && (t.ExpiresAt < olderThan || (t.UsedAt != null && t.UsedAt < olderThan)))
            .ToListAsync(ct);
        db.PasswordResetTokens.RemoveRange(stale);
    }
}

public sealed class CollectionRepository(AppDbContext db) : ICollectionRepository
{
    public Task<List<Collection>> ListAsync(Guid userId, CancellationToken ct) =>
        db.Collections.AsNoTracking().Include(c => c.Fields)
            .Where(c => c.UserId == userId || db.CollectionCollaborators.Any(cc => cc.CollectionId == c.Id && cc.CollaboratorUserId == userId && cc.Accepted))
            .OrderBy(c => c.Name).ToListAsync(ct);

    public Task<Collection?> GetAsync(Guid id, Guid userId, bool includeFields, bool track, CancellationToken ct)
    {
        IQueryable<Collection> query = db.Collections;
        if (!track) query = query.AsNoTracking();
        if (includeFields) query = query.Include(c => c.Fields);
        return query.FirstOrDefaultAsync(c => c.Id == id && (
            c.UserId == userId ||
            db.CollectionCollaborators.Any(cc => cc.CollectionId == id && cc.CollaboratorUserId == userId && cc.Accepted)
        ), ct);
    }

    public Task<bool> NameExistsAsync(Guid userId, string name, Guid? excludeId, CancellationToken ct)
    {
        var lowered = name.ToLower();
        return db.Collections.AnyAsync(
            c => c.UserId == userId && c.Name.ToLower() == lowered && (excludeId == null || c.Id != excludeId), ct);
    }

    public Task<int> CountAsync(Guid userId, CancellationToken ct) =>
        db.Collections.CountAsync(c => c.UserId == userId, ct);

    public async Task<HashSet<Guid>> GetIdsAsync(Guid userId, CancellationToken ct) =>
        (await db.Collections.Where(c => c.UserId == userId).Select(c => c.Id).ToListAsync(ct)).ToHashSet();

    public async Task AddAsync(Collection collection, CancellationToken ct) => await db.Collections.AddAsync(collection, ct);

    public void Remove(Collection collection) => db.Collections.Remove(collection);
}

public sealed class FieldRepository(AppDbContext db) : IFieldRepository
{
    public Task<List<Field>> ListByCollectionAsync(Guid collectionId, bool track, CancellationToken ct)
    {
        IQueryable<Field> query = db.Fields;
        if (!track) query = query.AsNoTracking();
        return query.Where(f => f.CollectionId == collectionId).OrderBy(f => f.SortOrder).ToListAsync(ct);
    }

    public Task<List<Field>> ListByCollectionsAsync(IReadOnlyCollection<Guid> collectionIds, CancellationToken ct)
    {
        var ids = collectionIds.ToList();
        return db.Fields.AsNoTracking().Where(f => ids.Contains(f.CollectionId)).ToListAsync(ct);
    }

    public Task<Field?> GetAsync(Guid id, Guid userId, CancellationToken ct) =>
        db.Fields.FirstOrDefaultAsync(f => f.Id == id && f.Collection!.UserId == userId, ct);

    public Task<List<Field>> ListReferenceFieldsAsync(Guid userId, CancellationToken ct) =>
        db.Fields.AsNoTracking()
            .Where(f => f.Collection!.UserId == userId &&
                        (f.Type == FieldType.Reference || f.Type == FieldType.MultiReference))
            .ToListAsync(ct);

    public async Task AddAsync(Field field, CancellationToken ct) => await db.Fields.AddAsync(field, ct);

    public void Remove(Field field) => db.Fields.Remove(field);
}

public sealed class RecordRepository(AppDbContext db) : IRecordRepository
{
    private const int ChunkSize = 500; // stay far below SQLite's bound-parameter limit

    public Task<TrackerRecord?> GetAsync(Guid id, Guid userId, bool track, CancellationToken ct)
    {
        IQueryable<TrackerRecord> query = db.Records;
        if (!track) query = query.AsNoTracking();
        return query.FirstOrDefaultAsync(r => r.Id == id && (
            r.UserId == userId ||
            db.Collections.Any(c => c.Id == r.CollectionId && (c.UserId == userId ||
                db.CollectionCollaborators.Any(cc => cc.CollectionId == c.Id && cc.CollaboratorUserId == userId && cc.Accepted)))
        ), ct);
    }

    public Task<List<TrackerRecord>> ListByCollectionAsync(Guid collectionId, Guid userId, bool track, CancellationToken ct)
    {
        IQueryable<TrackerRecord> query = db.Records;
        if (!track) query = query.AsNoTracking();
        return query.Where(r => r.CollectionId == collectionId).ToListAsync(ct);
    }

    public async Task<List<TrackerRecord>> GetByIdsAsync(Guid userId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var result = new List<TrackerRecord>();
        foreach (var chunk in ids.Distinct().Chunk(ChunkSize))
            result.AddRange(await db.Records.AsNoTracking()
                .Where(r => (r.UserId == userId || db.CollectionCollaborators.Any(cc => cc.CollectionId == r.CollectionId && cc.CollaboratorUserId == userId && cc.Accepted)) && chunk.Contains(r.Id)).ToListAsync(ct));
        return result;
    }

    public async Task<int> CountExistingAsync(Guid userId, Guid collectionId, IReadOnlyCollection<Guid> ids, CancellationToken ct)
    {
        var count = 0;
        foreach (var chunk in ids.Distinct().Chunk(ChunkSize))
            count += await db.Records.CountAsync(
                r => r.CollectionId == collectionId && chunk.Contains(r.Id), ct);
        return count;
    }

    public async Task<IReadOnlyList<CollectionStats>> GetStatsAsync(Guid userId, CancellationToken ct)
    {
        var collectionIds = await db.Collections.AsNoTracking()
            .Where(c => c.UserId == userId || db.CollectionCollaborators.Any(cc => cc.CollectionId == c.Id && cc.CollaboratorUserId == userId && cc.Accepted))
            .Select(c => c.Id)
            .ToListAsync(ct);

        var grouped = await db.Records.AsNoTracking()
            .Where(r => collectionIds.Contains(r.CollectionId))
            .GroupBy(r => r.CollectionId)
            .Select(g => new { CollectionId = g.Key, Count = g.Count(), Last = g.Max(r => r.UpdatedAt) })
            .ToListAsync(ct);
        return grouped.Select(g => new CollectionStats(g.CollectionId, g.Count, g.Last)).ToList();
    }

    public async Task AddAsync(TrackerRecord record, CancellationToken ct) => await db.Records.AddAsync(record, ct);

    public void Remove(TrackerRecord record) => db.Records.Remove(record);
}

public sealed class SavedFilterRepository(AppDbContext db) : ISavedFilterRepository
{
    public Task<List<SavedFilter>> ListAsync(Guid collectionId, Guid userId, CancellationToken ct) =>
        db.SavedFilters.AsNoTracking()
            .Where(f => f.CollectionId == collectionId && f.UserId == userId)
            .OrderBy(f => f.Name)
            .ToListAsync(ct);

    public Task<SavedFilter?> GetAsync(Guid id, Guid userId, CancellationToken ct) =>
        db.SavedFilters.FirstOrDefaultAsync(f => f.Id == id && f.UserId == userId, ct);

    public async Task AddAsync(SavedFilter filter, CancellationToken ct) =>
        await db.SavedFilters.AddAsync(filter, ct);

    public void Remove(SavedFilter filter) => db.SavedFilters.Remove(filter);
}

public sealed class SavedCollectionViewRepository(AppDbContext db) : ISavedCollectionViewRepository
{
    public Task<List<SavedCollectionView>> ListAsync(Guid collectionId, Guid userId, CancellationToken ct) =>
        db.SavedCollectionViews.AsNoTracking()
            .Where(view => view.CollectionId == collectionId && view.UserId == userId)
            .OrderBy(view => view.Name)
            .ToListAsync(ct);

    public Task<SavedCollectionView?> GetAsync(Guid id, Guid collectionId, Guid userId, CancellationToken ct) =>
        db.SavedCollectionViews.FirstOrDefaultAsync(
            view => view.Id == id && view.CollectionId == collectionId && view.UserId == userId, ct);

    public async Task AddAsync(SavedCollectionView view, CancellationToken ct) =>
        await db.SavedCollectionViews.AddAsync(view, ct);

    public void Remove(SavedCollectionView view) => db.SavedCollectionViews.Remove(view);
}

public sealed class ShareLinkRepository(AppDbContext db) : IShareLinkRepository
{
    public Task<List<ShareLink>> ListByCollectionAsync(Guid collectionId, Guid ownerId, CancellationToken ct) =>
        db.ShareLinks.AsNoTracking()
            .Where(l => l.CollectionId == collectionId && l.OwnerId == ownerId && l.RecordId == null)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(ct);

    public Task<List<ShareLink>> ListByRecordAsync(Guid recordId, Guid ownerId, CancellationToken ct) =>
        db.ShareLinks.AsNoTracking()
            .Where(l => l.RecordId == recordId && l.OwnerId == ownerId)
            .OrderByDescending(l => l.CreatedAt)
            .ToListAsync(ct);

    public Task<ShareLink?> GetAsync(Guid id, Guid ownerId, CancellationToken ct) =>
        db.ShareLinks.FirstOrDefaultAsync(l => l.Id == id && l.OwnerId == ownerId, ct);

    public Task<ShareLink?> GetByTokenAsync(string token, CancellationToken ct) =>
        db.ShareLinks.FirstOrDefaultAsync(l => l.Token == token, ct);

    public async Task AddAsync(ShareLink link, CancellationToken ct) =>
        await db.ShareLinks.AddAsync(link, ct);

    public void Remove(ShareLink link) => db.ShareLinks.Remove(link);
}

public sealed class CollaboratorRepository(AppDbContext db) : ICollaboratorRepository
{
    public Task<List<CollectionCollaborator>> ListByCollectionAsync(Guid collectionId, Guid ownerId, CancellationToken ct) =>
        db.CollectionCollaborators.AsNoTracking()
            .Where(c => c.CollectionId == collectionId && c.OwnerId == ownerId)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync(ct);

    public Task<CollectionCollaborator?> GetAsync(Guid id, Guid ownerId, CancellationToken ct) =>
        db.CollectionCollaborators.FirstOrDefaultAsync(c => c.Id == id && c.OwnerId == ownerId, ct);

    public Task<CollectionCollaborator?> GetByTokenAsync(string inviteToken, CancellationToken ct) =>
        db.CollectionCollaborators.FirstOrDefaultAsync(c => c.InviteToken == inviteToken, ct);

    public Task<CollectionCollaborator?> GetByEmailAsync(Guid collectionId, string normalizedEmail, CancellationToken ct) =>
        db.CollectionCollaborators.FirstOrDefaultAsync(
            c => c.CollectionId == collectionId && c.InviteEmail == normalizedEmail, ct);

    public Task<CollectionCollaborator?> GetActiveCollaboratorAsync(Guid collectionId, Guid userId, CancellationToken ct) =>
        db.CollectionCollaborators.FirstOrDefaultAsync(
            c => c.CollectionId == collectionId && c.CollaboratorUserId == userId && c.Accepted, ct);

    public Task<List<CollectionCollaborator>> ListActiveForUserAsync(Guid userId, CancellationToken ct) =>
        db.CollectionCollaborators.AsNoTracking()
            .Where(c => c.CollaboratorUserId == userId && c.Accepted)
            .ToListAsync(ct);

    public async Task AddAsync(CollectionCollaborator collaborator, CancellationToken ct) =>
        await db.CollectionCollaborators.AddAsync(collaborator, ct);

    public void Remove(CollectionCollaborator collaborator) =>
        db.CollectionCollaborators.Remove(collaborator);
}
