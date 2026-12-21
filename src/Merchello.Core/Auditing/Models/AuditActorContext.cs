namespace Merchello.Core.Auditing.Models;

/// <summary>
/// Snapshot of the current actor and request context captured for audit trail entries.
/// </summary>
public sealed record AuditActorContext(
    Guid? UserId,
    string? UserName,
    string? UserEmail,
    string? IpAddress,
    string? UserAgent,
    Guid? CorrelationId,
    string Source);
