using Merchello.Core.Auditing.Models;

namespace Merchello.Core.Mcp.Security;

public class RecordMcpAuditParameters
{
    public required string EntityType { get; init; }

    public required Guid EntityId { get; init; }

    public required AuditAction Action { get; init; }

    public required string ActionDescription { get; init; }

    public string? EntityReference { get; init; }

    public Guid? UserId { get; init; }

    public string? UserName { get; init; }

    public string? IpHash { get; init; }

    public Dictionary<string, object>? ExtendedData { get; init; }
}
