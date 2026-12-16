namespace Merchello.Core.Reporting.Services.Parameters;

/// <summary>
/// Query parameters for streaming CSV or XLSX report exports.
/// </summary>
public class ReportExportParameters
{
    public required ReportExportType ReportType { get; init; }
    public required ReportExportFormat Format { get; init; }
    public required DateTime StartDate { get; init; }
    public required DateTime EndDate { get; init; }
    public CompareMode CompareMode { get; init; } = CompareMode.Previous;
    public DateTime? ComparisonStartDate { get; init; }
    public DateTime? ComparisonEndDate { get; init; }
    public TimeSeriesGranularity? Granularity { get; init; }
    public int Take { get; init; } = 100;
    public string? CountryCode { get; init; }
    public string? RegionCode { get; init; }
    public Guid? TaxGroupId { get; init; }
    public string? TaxStatus { get; init; }
    public ProductPerformanceGroupBy GroupBy { get; init; } = ProductPerformanceGroupBy.Sku;
    public SalesDimension Dimension { get; init; } = SalesDimension.Channel;
    public string? PaymentProviderAlias { get; init; }
    public string? CurrencyCode { get; init; }
    public Guid? WarehouseId { get; init; }
    public InventoryHealthFilter InventoryFilter { get; init; } = InventoryHealthFilter.All;
    public int DeadStockDays { get; init; } = 60;
    public int MaxCohortMonths { get; init; } = 12;
    public string? Search { get; init; }
    public string? SortBy { get; init; }
    public string? SortDir { get; init; }
}
