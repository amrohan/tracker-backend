namespace PersonalTracker.Domain.Entities;

/// <summary>
/// A cryptographically random token that grants read-only public access to a collection.
/// </summary>
public sealed class ShareLink
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid CollectionId { get; set; }
    public Guid OwnerId { get; set; }
    public Guid? RecordId { get; set; }

    /// <summary>Opaque, URL-safe token (Base64Url, 32 bytes).</summary>
    public string Token { get; set; } = string.Empty;

    /// <summary>Human-readable label set by the owner.</summary>
    public string? Label { get; set; }

    /// <summary>When null the link never expires.</summary>
    public DateTime? ExpiresAt { get; set; }

    public bool IsActive { get; set; } = true;
    public bool RequiresSignIn { get; set; }
    public DateTime CreatedAt { get; set; }
}
