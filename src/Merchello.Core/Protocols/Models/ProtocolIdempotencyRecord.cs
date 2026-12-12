using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Protocols.Models;

/// <summary>
/// Persisted idempotency record for state-changing protocol requests.
/// Enforces replay protection and payload-hash conflict detection (HTTP 409) for at least 24 hours per UCP spec.
/// </summary>
public class ProtocolIdempotencyRecord
{
    public Guid Id { get; set; } = GuidExtensions.NewSequentialGuid;

    /// <summary>
    /// Optional store scope for multi-store UCP idempotency partitioning (null for default/unscoped store).
    /// </summary>
    public Guid? StoreId { get; set; }

    /// <summary>
    /// SHA-256 hex digest of (protocol | agentId | httpMethod | normalizedPath | idempotencyKey).
    /// Enforced unique in the database for atomic single-flight protection.
    /// </summary>
    public string CompositeKeyHash { get; set; } = string.Empty;

    public string Protocol { get; set; } = ProtocolAliases.Ucp;

    public string AgentId { get; set; } = string.Empty;

    public string HttpMethod { get; set; } = string.Empty;

    public string RequestPath { get; set; } = string.Empty;

    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>
    /// SHA-256 hex digest of the exact raw request body bytes.
    /// </summary>
    public string RequestBodyHash { get; set; } = string.Empty;

    /// <summary>
    /// Record state: "in_progress" or "completed".
    /// </summary>
    public string State { get; set; } = "in_progress";

    public int StatusCode { get; set; }

    public string? ResponseContentType { get; set; }

    public string? ResponseBody { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset ExpiresAtUtc { get; set; } = DateTimeOffset.UtcNow.AddHours(48);
}
