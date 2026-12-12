namespace PersonalTracker.Application.Contracts;

// ─── Share Links ─────────────────────────────────────────────────────────────

public sealed record ShareLinkDto(
    Guid Id, Guid CollectionId, string Token, string? Label,
    DateTime? ExpiresAt, bool IsActive, DateTime CreatedAt);

public sealed record CreateShareLinkRequest(string? Label, DateTime? ExpiresAt);
public sealed record CreateRecordShareLinkRequest(bool RequiresSignIn);
public sealed record RecordShareLinkDto(
    Guid Id, Guid RecordId, string Token, bool RequiresSignIn, bool IsActive, DateTime CreatedAt);

// ─── Collaborators ────────────────────────────────────────────────────────────

public sealed record CollaboratorDto(
    Guid Id, Guid CollectionId, string InviteEmail,
    string? CollaboratorDisplayName, string Role, bool Accepted, DateTime CreatedAt,
    string? InviteToken = null, string? CollectionName = null, string? CollectionIcon = null);

public sealed record InviteCollaboratorRequest(string Email, string Role);

// ─── Public view (no-auth) ────────────────────────────────────────────────────

public sealed record PublicFieldDto(
    Guid Id, string Name, string Key, string Type, bool IsTitle, bool ShowInList);

public sealed record PublicCollectionDto(
    Guid Id, string Name, string? Description, string Icon,
    string CoverType, string? CoverValue, long? CoverVersion,
    IReadOnlyList<PublicFieldDto> Fields,
    string OwnerDisplayName);

public sealed record PublicRecordDto(
    Guid Id, IReadOnlyDictionary<string, object?> Values,
    DateTime CreatedAt, DateTime UpdatedAt);

public sealed record PublicRecordListDto(
    IReadOnlyList<PublicRecordDto> Items, int Total, int Page, int PageSize,
    IReadOnlyDictionary<Guid, RecordReferenceDto> References);

public sealed record PublicRecordShareDto(
    PublicCollectionDto Collection, PublicRecordDto Record,
    IReadOnlyDictionary<Guid, RecordReferenceDto> References);
