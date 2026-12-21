namespace Merchello.Core.Reporting.Dtos;

/// <summary>
/// Concrete paged report DTO for Tax Liability across jurisdictions, tax groups, rates, and exemption statuses.
/// </summary>
public class TaxLiabilityReportDto
{
    public string CurrencyCode { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public decimal TotalNetSales { get; set; }
    public decimal TotalTaxableSales { get; set; }
    public decimal TotalExemptSales { get; set; }
    public decimal TotalReverseChargeSales { get; set; }
    public decimal TotalZeroRatedSales { get; set; }
    public decimal TotalTaxCollected { get; set; }
    public int TotalInvoiceCount { get; set; }
    public List<string> AvailableCountries { get; set; } = [];
    public List<ReportFilterOptionDto> AvailableCountryOptions { get; set; } = [];
    public List<ReportFilterOptionDto> AvailableRegionOptions { get; set; } = [];
    public List<ReportFilterOptionDto> AvailableTaxGroupOptions { get; set; } = [];
    public int Page { get; set; } = 1;
    public int PageSize { get; set; } = 50;
    public int TotalItems { get; set; }
    public int TotalPages { get; set; }
    public List<TaxLiabilityRowDto> Items { get; set; } = [];
}
