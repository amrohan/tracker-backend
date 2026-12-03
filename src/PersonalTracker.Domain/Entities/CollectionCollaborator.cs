namespace PersonalTracker.Domain.Entities;

public enum CollaboratorRole { Viewer, Editor }

/// <summary>
/// Tracks users who have been granted access to a collection that belongs to another user.
/// </summary>
public sealed class CollectionCollaborator
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CollectionId { get; set; }
    public Guid OwnerId { get; set; }

    /// <summary>The user who has been granted access. Null while the invite is pending.</summary>
    public Guid? CollaboratorUserId { get; set; }

    /// <summary>Email the invite was sent to.</summary>
    public string InviteEmail { get; set; } = string.Empty;

    /// <summary>Opaque token in the invite link (null once accepted).</summary>
    public string? InviteToken { get; set; }

    public CollaboratorRole Role { get; set; } = CollaboratorRole.Viewer;

    /// <summary>True once the invitee has accepted the invite.</summary>
    public bool Accepted { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime? AcceptedAt { get; set; }
}
