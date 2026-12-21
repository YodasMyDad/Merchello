using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Auditing.Factories;

/// <summary>
/// Parameters for creating an <see cref="AuditTrailEntry"/>.
/// All new properties are optional to remain 100% backward-compatible with existing callers.
/// </summary>
public class CreateAuditTrailEntryParameters
{
    public Guid? StoreId { get; init; }

    public required string EntityType { get; init; }

    public required Guid EntityId { get; init; }

    public required AuditAction Action { get; init; }

    public string? ActionDescription { get; init; }

    public string? EntityReference { get; init; }

    public string? FieldName { get; init; }

    public string? OldValue { get; init; }

    public string? NewValue { get; init; }

    public IReadOnlyList<FieldChange>? Changes { get; init; }

    public string? ChangesJson { get; init; }

    public Guid? UserId { get; init; }

    public string? UserName { get; init; }

    public string? UserEmail { get; init; }

    public string? IpAddress { get; init; }

    public string? UserAgent { get; init; }

    public Guid? CorrelationId { get; init; }

    public string? Source { get; init; }

    public Guid? ParentEntityId { get; init; }

    public string? ParentEntityType { get; init; }

    public Dictionary<string, object>? ExtendedData { get; init; }
}
