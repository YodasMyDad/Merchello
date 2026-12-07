using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Factories;

/// <summary>
/// Parameters for creating an <see cref="AuditTrailEntry"/>.
/// </summary>
public class CreateAuditTrailEntryParameters
{
    public required string EntityType { get; init; }

    public required Guid EntityId { get; init; }

    public required AuditAction Action { get; init; }

    public string? ActionDescription { get; init; }

    public string? EntityReference { get; init; }

    public Guid? UserId { get; init; }

    public string? UserName { get; init; }

    public string? UserEmail { get; init; }

    public string? Source { get; init; }

    public Dictionary<string, object>? ExtendedData { get; init; }
}
