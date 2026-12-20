namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Customer-scoped audit trail or marketing consent history entry included in a GDPR DSAR export.
/// </summary>
public class DsarAuditTrailEntryDto
{
    public Guid Id { get; set; }

    public string EntityType { get; set; } = string.Empty;

    public Guid EntityId { get; set; }

    public string Action { get; set; } = string.Empty;

    public string? Source { get; set; }

    public string? ActionDescription { get; set; }

    public string? OldValue { get; set; }

    public string? NewValue { get; set; }

    public string? IpAddress { get; set; }

    public string? UserAgent { get; set; }

    public DateTime DateCreatedUtc { get; set; }
}
