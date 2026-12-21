using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.ApiKeys.Models;

/// <summary>
/// Scoped machine-to-machine (M2M) Admin API key for ERP, PIM, middleware, and automation integrations
/// targeting <c>/umbraco/api/v1/*</c> without an Umbraco Backoffice user session.
/// Plaintext key (<c>mk_live_*</c>) is returned once on creation/rotation and never persisted.
/// </summary>
public class CommerceApiKey
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Optional store identifier this API key is pinned to.
    /// <see langword="null"/> indicates an All Stores (global) key that may target any active store.
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// Human-readable display name for this API key (e.g., "ERP Order Sync").
    /// </summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Optional description explaining how this integration key is used.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Public non-secret key prefix (e.g., <c>mk_live_a1b2c3d4</c>) used for display and O(1) lookup.
    /// </summary>
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>
    /// Per-key random hexadecimal salt used with HMAC-SHA256 when verifying the raw secret key.
    /// </summary>
    public string KeySalt { get; set; } = string.Empty;

    /// <summary>
    /// Salted HMAC-SHA256 hexadecimal hash of the raw API key. Never contains plaintext.
    /// </summary>
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>
    /// JSON-serialized array of granted granular <c>Merchello.*</c> permission verbs.
    /// </summary>
    public string PermissionsJson { get; set; } = "[]";

    /// <summary>
    /// Per-key sliding/fixed-window rate limit (requests per minute).
    /// </summary>
    public int RateLimitPerMinute { get; set; } = 120;

    /// <summary>
    /// Optional JSON-serialized array of allowed IP addresses or CIDR ranges (null/empty = allow all).
    /// </summary>
    public string? AllowedIpCidrsJson { get; set; }

    /// <summary>
    /// Optional UTC expiration timestamp. Null means the key does not expire automatically.
    /// </summary>
    public DateTime? ExpiresAtUtc { get; set; }

    /// <summary>
    /// Last UTC timestamp when this key successfully authenticated an API request.
    /// </summary>
    public DateTime? LastUsedAtUtc { get; set; }

    /// <summary>
    /// Non-reversible SHA-256 hash of the client IP address that last used this key.
    /// </summary>
    public string? LastUsedIpHash { get; set; }

    /// <summary>
    /// Whether this API key has been permanently revoked.
    /// </summary>
    public bool IsRevoked { get; set; }

    /// <summary>
    /// UTC timestamp when this key was revoked, if applicable.
    /// </summary>
    public DateTime? RevokedAtUtc { get; set; }

    /// <summary>
    /// Umbraco user key of the administrator who revoked this key.
    /// </summary>
    public Guid? RevokedByUserKey { get; set; }

    /// <summary>
    /// Display/username of the administrator who revoked this key.
    /// </summary>
    public string? RevokedByUserName { get; set; }

    /// <summary>
    /// Umbraco user key of the administrator who created this key.
    /// </summary>
    public Guid? CreatedByUserKey { get; set; }

    /// <summary>
    /// Display/username of the administrator who created this key.
    /// </summary>
    public string? CreatedByUserName { get; set; }

    /// <summary>
    /// UTC timestamp when this key was created.
    /// </summary>
    public DateTime DateCreatedUtc { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// UTC timestamp when this key was last updated.
    /// </summary>
    public DateTime DateUpdatedUtc { get; set; } = DateTime.UtcNow;
}
