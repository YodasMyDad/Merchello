namespace Merchello.Core.Upgrade.Dtos;

/// <summary>
/// Summary of pre-upgrade unpaid checkout invoices subject to v2's automatic expiration job.
/// </summary>
public class UpgradeLegacyUnpaidInvoicesSummaryDto
{
    public int Count { get; set; }
    public DateTime? OldestDateUtc { get; set; }
    public decimal TotalAmount { get; set; }
    public string CurrencyCode { get; set; } = "USD";
    public string CurrencySymbol { get; set; } = "$";
    public bool IsJobPaused { get; set; }
    public int ConfiguredExpirationHours { get; set; }
    public List<string> SampleInvoiceNumbers { get; set; } = [];
}
