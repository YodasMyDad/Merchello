namespace Merchello.Core.Customers.Dtos;

/// <summary>
/// Metadata header for a GDPR Art. 15 / Art. 20 DSAR export package.
/// </summary>
public class DsarExportMetadataDto
{
    public string SchemaVersion { get; set; } = "1.0";

    public DateTime ExportedAtUtc { get; set; }

    public string? StoreName { get; set; }

    public Guid CustomerId { get; set; }

    public bool IsAnonymized { get; set; }

    public DateTime? DateAnonymizedUtc { get; set; }

    public bool IncludedOperationalLogs { get; set; }

    public bool IncludedInternalNotes { get; set; }
}
