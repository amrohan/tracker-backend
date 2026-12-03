using System.Security.Cryptography;
using PersonalTracker.Application.Abstractions;
using PersonalTracker.Application.Contracts;
using PersonalTracker.Domain.Entities;
using PersonalTracker.Domain.Exceptions;

namespace PersonalTracker.Application.Services;

public sealed class CollaboratorService(
    ICollaboratorRepository repo,
    ICollectionRepository collections,
    IUserRepository users,
    ICurrentUser currentUser,
    IUnitOfWork uow) : ICollaboratorService
{
    public async Task<IReadOnlyList<CollaboratorDto>> ListAsync(Guid collectionId, CancellationToken ct)
    {
        var uid = currentUser.Id;
        await EnsureOwnerAsync(collectionId, uid, ct);
        var items = await repo.ListByCollectionAsync(collectionId, uid, ct);
        return await ToDtosAsync(items, ct);
    }

    public async Task<CollaboratorDto> InviteAsync(Guid collectionId, InviteCollaboratorRequest request, CancellationToken ct)
    {
        var uid = currentUser.Id;
        await EnsureOwnerAsync(collectionId, uid, ct);

        var email = request.Email.Trim().ToLowerInvariant();
        var role = ParseRole(request.Role);

        // Prevent duplicate invites
        var existing = await repo.GetByEmailAsync(collectionId, email, ct);
        if (existing != null)
        {
            existing.Role = role;
            await uow.SaveChangesAsync(ct);
            return await ToDtoAsync(existing, ct);
        }

        var collab = new CollectionCollaborator
        {
            CollectionId = collectionId,
            OwnerId = uid,
            InviteEmail = email,
            InviteToken = GenerateToken(),
            Role = role,
            Accepted = false,
            CreatedAt = DateTime.UtcNow,
        };
        await repo.AddAsync(collab, ct);
        await uow.SaveChangesAsync(ct);
        return await ToDtoAsync(collab, ct);
    }

    public async Task RemoveAsync(Guid collaboratorId, CancellationToken ct)
    {
        var uid = currentUser.Id;
        var item = await repo.GetAsync(collaboratorId, uid, ct)
                   ?? throw new NotFoundException("Collaborator not found.");
        repo.Remove(item);
        await uow.SaveChangesAsync(ct);
    }

    public async Task<CollaboratorDto> UpdateRoleAsync(Guid collaboratorId, string role, CancellationToken ct)
    {
        var uid = currentUser.Id;
        var item = await repo.GetAsync(collaboratorId, uid, ct)
                   ?? throw new NotFoundException("Collaborator not found.");
        item.Role = ParseRole(role);
        await uow.SaveChangesAsync(ct);
        return await ToDtoAsync(item, ct);
    }

    public async Task<CollaboratorDto> AcceptAsync(string inviteToken, CancellationToken ct)
    {
        var collab = await repo.GetByTokenAsync(inviteToken, ct)
                     ?? throw new NotFoundException("Invite not found or already used.");

        var uid = currentUser.Id;
        if (collab.OwnerId == uid)
            throw new ConflictException("You are the owner of this collection.");

        collab.CollaboratorUserId = uid;
        collab.Accepted = true;
        collab.AcceptedAt = DateTime.UtcNow;
        collab.InviteToken = null; // consume the token

        await uow.SaveChangesAsync(ct);
        return await ToDtoAsync(collab, ct);
    }

    // ─── helpers ───────────────────────────────────────────────────────────────

    private async Task EnsureOwnerAsync(Guid collectionId, Guid uid, CancellationToken ct)
    {
        var col = await collections.GetAsync(collectionId, uid, includeFields: false, track: false, ct)
            ?? throw new NotFoundException("Collection not found.");
        if (col.UserId != uid)
            throw new ForbiddenException("Only the collection owner can manage collaborators.");
    }

    private async Task<IReadOnlyList<CollaboratorDto>> ToDtosAsync(
        IEnumerable<CollectionCollaborator> items, CancellationToken ct)
    {
        var result = new List<CollaboratorDto>();
        foreach (var c in items)
            result.Add(await ToDtoAsync(c, ct));
        return result;
    }

    private async Task<CollaboratorDto> ToDtoAsync(CollectionCollaborator c, CancellationToken ct)
    {
        string? displayName = null;
        if (c.CollaboratorUserId.HasValue)
        {
            var u = await users.GetByIdAsync(c.CollaboratorUserId.Value, ct);
            displayName = u?.DisplayName;
        }

        var col = await collections.GetAsync(c.CollectionId, c.OwnerId, includeFields: false, track: false, ct);

        return new CollaboratorDto(
            c.Id, c.CollectionId, c.InviteEmail,
            displayName, c.Role.ToString().ToLowerInvariant(),
            c.Accepted, c.CreatedAt,
            c.Accepted ? null : c.InviteToken,
            col?.Name, col?.Icon);
    }

    private static CollaboratorRole ParseRole(string s) =>
        s.ToLowerInvariant() switch
        {
            "editor" => CollaboratorRole.Editor,
            _ => CollaboratorRole.Viewer,
        };

    private static string GenerateToken()
    {
        var bytes = RandomNumberGenerator.GetBytes(24);
        return Convert.ToBase64String(bytes)
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
    }
}
