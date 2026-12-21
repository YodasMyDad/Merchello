namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Single jurisdiction/tax-group/rate/status row in the Tax Liability report.
/// </summary>
public class TaxLiabilityRowDto
{
    public string CountryCode { get; set; } = string.Empty;
    public string CountryName { get; set; } = string.Empty;
    public string RegionCode { get; set; } = string.Empty;
    public string RegionName { get; set; } = string.Empty;
    public Guid? TaxGroupId { get; set; }
    public string TaxGroupName { get; set; } = string.Empty;
    public decimal TaxRate { get; set; }
    public string TaxStatus { get; set; } = string.Empty;
    public bool IsReverseCharge { get; set; }
    public bool IsTaxExempt { get; set; }
    public int InvoiceCount { get; set; }
    public decimal NetSales { get; set; }
    public decimal TaxableSales { get; set; }
    public decimal ExemptSales { get; set; }
    public decimal TaxCollected { get; set; }
    public decimal GrossTotal { get; set; }
}
