namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for the Tax Liability report.
/// </summary>
public class TaxLiabilityReportParameters
{
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public string? CountryCode { get; init; }
    public string? RegionCode { get; init; }
    public Guid? TaxGroupId { get; init; }
    public string? TaxStatus { get; init; }
    public string? SortBy { get; init; }
    public string? SortDir { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 50;
}
