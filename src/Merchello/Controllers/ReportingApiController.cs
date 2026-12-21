using Asp.Versioning;
using Merchello.Authorization;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Merchello.Controllers;

[ApiVersion("1.0")]
[ApiExplorerSettings(GroupName = "Merchello")]
[Authorize(Policy = MerchelloAuthorizationPolicies.ReportsRead)]
public class ReportingApiController(
    IReportingService reportingService,
    IFinancialReportingService financialReportingService,
    IReportExportService reportExportService) : MerchelloApiControllerBase
{
    private const int MaxDateRangeDays = 730;

    /// <summary>
    /// Get analytics summary for KPI cards (gross sales, returning customers, orders fulfilled, total orders)
    /// </summary>
    [HttpGet("reporting/summary")]
    [ProducesResponseType<AnalyticsSummaryDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<AnalyticsSummaryDto>> GetSummary(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] CompareMode compareMode = CompareMode.Previous,
        [FromQuery] DateTime? comparisonStartDate = null,
        [FromQuery] DateTime? comparisonEndDate = null,
        [FromQuery] TimeSeriesGranularity? granularity = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return await reportingService.GetAnalyticsSummaryAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            CompareMode = compareMode,
            ComparisonStartDate = comparisonStartDate,
            ComparisonEndDate = comparisonEndDate,
            Granularity = granularity
        }, cancellationToken);
    }

    /// <summary>
    /// Get daily sales time series data for the chart
    /// </summary>
    [HttpGet("reporting/sales-timeseries")]
    [ProducesResponseType<List<TimeSeriesDataPointDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<TimeSeriesDataPointDto>>> GetSalesTimeSeries(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, CompareMode.Previous);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return await reportingService.GetSalesTimeSeriesAsync(startDate, endDate, cancellationToken);
    }

    /// <summary>
    /// Get daily average order value time series data for the chart
    /// </summary>
    [HttpGet("reporting/aov-timeseries")]
    [ProducesResponseType<List<TimeSeriesDataPointDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<List<TimeSeriesDataPointDto>>> GetAovTimeSeries(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, CompareMode.Previous);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return await reportingService.GetAverageOrderValueTimeSeriesAsync(startDate, endDate, cancellationToken);
    }

    /// <summary>
    /// Get sales breakdown (gross, discounts, returns, net, shipping, taxes, total, COGS, gross profit, margin).
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/breakdown")]
    [ProducesResponseType<SalesBreakdownDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<SalesBreakdownDto>> GetBreakdown(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] CompareMode compareMode = CompareMode.Previous,
        [FromQuery] DateTime? comparisonStartDate = null,
        [FromQuery] DateTime? comparisonEndDate = null,
        [FromQuery] TimeSeriesGranularity? granularity = null,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.SalesBreakdown,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                CompareMode = compareMode,
                ComparisonStartDate = comparisonStartDate,
                ComparisonEndDate = comparisonEndDate,
                Granularity = granularity
            });
        }

        return await reportingService.GetSalesBreakdownAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            CompareMode = compareMode,
            ComparisonStartDate = comparisonStartDate,
            ComparisonEndDate = comparisonEndDate,
            Granularity = granularity
        }, cancellationToken);
    }

    /// <summary>
    /// Get sales time series data with period totals, percent change, and configurable granularity.
    /// This is the preferred endpoint - includes backend-calculated totals.
    /// </summary>
    [HttpGet("reporting/sales-timeseries-with-totals")]
    [ProducesResponseType<TimeSeriesResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TimeSeriesResultDto>> GetSalesTimeSeriesWithTotals(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] CompareMode compareMode = CompareMode.Previous,
        [FromQuery] DateTime? comparisonStartDate = null,
        [FromQuery] DateTime? comparisonEndDate = null,
        [FromQuery] TimeSeriesGranularity? granularity = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return await reportingService.GetSalesTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            CompareMode = compareMode,
            ComparisonStartDate = comparisonStartDate,
            ComparisonEndDate = comparisonEndDate,
            Granularity = granularity
        }, cancellationToken);
    }

    /// <summary>
    /// Get average order value time series data with period totals, percent change, and configurable granularity.
    /// This is the preferred endpoint - includes backend-calculated totals.
    /// </summary>
    [HttpGet("reporting/aov-timeseries-with-totals")]
    [ProducesResponseType<TimeSeriesResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TimeSeriesResultDto>> GetAovTimeSeriesWithTotals(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] CompareMode compareMode = CompareMode.Previous,
        [FromQuery] DateTime? comparisonStartDate = null,
        [FromQuery] DateTime? comparisonEndDate = null,
        [FromQuery] TimeSeriesGranularity? granularity = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, granularity);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return await reportingService.GetAverageOrderValueTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            CompareMode = compareMode,
            ComparisonStartDate = comparisonStartDate,
            ComparisonEndDate = comparisonEndDate,
            Granularity = granularity
        }, cancellationToken);
    }

    /// <summary>
    /// Get best-selling products with units, revenue, COGS, profit, and margin.
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/best-sellers")]
    [ProducesResponseType<BestSellersReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BestSellersReportDto>> GetBestSellers(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] int take = 10,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.BestSellers,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                Take = take
            });
        }

        return await financialReportingService.GetBestSellersReportAsync(new BestSellersReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            Take = take
        }, cancellationToken);
    }

    /// <summary>
    /// Get Tax Liability report broken down by Country, Region, Tax Group, Rate, and VAT Reverse-Charge / Exempt status.
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/tax-liability")]
    [ProducesResponseType<TaxLiabilityReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<TaxLiabilityReportDto>> GetTaxLiability(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] string? countryCode = null,
        [FromQuery] string? regionCode = null,
        [FromQuery] Guid? taxGroupId = null,
        [FromQuery] string? taxStatus = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.TaxLiability,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                CountryCode = countryCode,
                RegionCode = regionCode,
                TaxGroupId = taxGroupId,
                TaxStatus = taxStatus,
                SortBy = sortBy,
                SortDir = sortDir
            });
        }

        return await financialReportingService.GetTaxLiabilityReportAsync(new TaxLiabilityReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            CountryCode = countryCode,
            RegionCode = regionCode,
            TaxGroupId = taxGroupId,
            TaxStatus = taxStatus,
            SortBy = sortBy,
            SortDir = sortDir,
            Page = page,
            PageSize = Math.Clamp(pageSize, 1, 500)
        }, cancellationToken);
    }

    /// <summary>
    /// Get Product &amp; SKU Performance report (units sold, revenue, discounts, COGS, profit, margin, return rate)
    /// grouped by SKU, Product, Collection, or Vendor. Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/product-performance")]
    [ProducesResponseType<ProductPerformanceReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ProductPerformanceReportDto>> GetProductPerformance(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] ProductPerformanceGroupBy groupBy = ProductPerformanceGroupBy.Sku,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(groupBy))
        {
            return BadRequest(new { error = "Invalid groupBy value." });
        }

        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.ProductPerformance,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                GroupBy = groupBy,
                Search = search,
                SortBy = sortBy,
                SortDir = sortDir
            });
        }

        return await financialReportingService.GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            GroupBy = groupBy,
            Search = search,
            SortBy = sortBy,
            SortDir = sortDir,
            Page = page,
            PageSize = Math.Clamp(pageSize, 1, 500)
        }, cancellationToken);
    }

    /// <summary>
    /// Get Dimensional Sales report sliced by Channel, Store, Market, Country, Currency, Payment Provider, Discount Code, or Vendor.
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/sales-by-dimension")]
    [ProducesResponseType<DimensionalSalesReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<DimensionalSalesReportDto>> GetSalesByDimension(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] SalesDimension dimension = SalesDimension.Channel,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(dimension))
        {
            return BadRequest(new { error = "Invalid dimension value." });
        }

        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.SalesByDimension,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                Dimension = dimension,
                SortBy = sortBy,
                SortDir = sortDir
            });
        }

        return await financialReportingService.GetDimensionalSalesReportAsync(new DimensionalSalesReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            Dimension = dimension,
            SortBy = sortBy,
            SortDir = sortDir,
            Page = page,
            PageSize = Math.Clamp(pageSize, 1, 500)
        }, cancellationToken);
    }

    /// <summary>
    /// Get Payment, Refund, Chargeback, Dispute &amp; Settlement FX Reconciliation report by provider and currency.
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/payment-reconciliation")]
    [ProducesResponseType<PaymentReconciliationReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PaymentReconciliationReportDto>> GetPaymentReconciliation(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] string? paymentProviderAlias = null,
        [FromQuery] string? currencyCode = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.PaymentReconciliation,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                PaymentProviderAlias = paymentProviderAlias,
                CurrencyCode = currencyCode,
                SortBy = sortBy,
                SortDir = sortDir
            });
        }

        return await financialReportingService.GetPaymentReconciliationReportAsync(new PaymentReconciliationReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            PaymentProviderAlias = paymentProviderAlias,
            CurrencyCode = currencyCode,
            SortBy = sortBy,
            SortDir = sortDir,
            Page = page,
            PageSize = Math.Clamp(pageSize, 1, 500)
        }, cancellationToken);
    }

    /// <summary>
    /// Get Inventory Valuation, Sell-Through, Low Stock &amp; Dead Stock report across warehouses.
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/inventory-valuation")]
    [ProducesResponseType<InventoryValuationReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<InventoryValuationReportDto>> GetInventoryValuation(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] InventoryHealthFilter filter = InventoryHealthFilter.All,
        [FromQuery] int deadStockDays = 60,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 50,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(filter))
        {
            return BadRequest(new { error = "Invalid inventory filter value." });
        }

        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.InventoryValuation,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                WarehouseId = warehouseId,
                InventoryFilter = filter,
                DeadStockDays = deadStockDays,
                Search = search,
                SortBy = sortBy,
                SortDir = sortDir
            });
        }

        return await financialReportingService.GetInventoryValuationReportAsync(new InventoryValuationReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            WarehouseId = warehouseId,
            Filter = filter,
            DeadStockDays = deadStockDays,
            Search = search,
            SortBy = sortBy,
            SortDir = sortDir,
            Page = page,
            PageSize = Math.Clamp(pageSize, 1, 500)
        }, cancellationToken);
    }

    /// <summary>
    /// Get Customer First-Time vs Returning split, LTV Percentiles, and Monthly Cohort Retention matrix.
    /// Supports optional format=csv|xlsx download.
    /// </summary>
    [HttpGet("reporting/customer-cohorts")]
    [ProducesResponseType<CustomerCohortReportDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<CustomerCohortReportDto>> GetCustomerCohorts(
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] int maxCohortMonths = 12,
        [FromQuery] string? format = null,
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        if (!TryParseExportFormat(format, out var exportFormat, out var formatError))
        {
            return BadRequest(new { error = formatError });
        }

        if (exportFormat.HasValue)
        {
            return new ReportExportActionResult(reportExportService, new ReportExportParameters
            {
                ReportType = ReportExportType.CustomerCohorts,
                Format = exportFormat.Value,
                StartDate = startDate,
                EndDate = endDate,
                MaxCohortMonths = maxCohortMonths
            });
        }

        return await financialReportingService.GetCustomerCohortReportAsync(new CustomerCohortReportParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            MaxCohortMonths = maxCohortMonths
        }, cancellationToken);
    }

    /// <summary>
    /// Unified streaming CSV/XLSX download endpoint for any analytics report.
    /// </summary>
    [HttpGet("reporting/export/{reportType}")]
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public IActionResult ExportReport(
        [FromRoute] ReportExportType reportType,
        [FromQuery] DateTime startDate,
        [FromQuery] DateTime endDate,
        [FromQuery] ReportExportFormat format = ReportExportFormat.Csv,
        [FromQuery] CompareMode compareMode = CompareMode.Previous,
        [FromQuery] DateTime? comparisonStartDate = null,
        [FromQuery] DateTime? comparisonEndDate = null,
        [FromQuery] TimeSeriesGranularity? granularity = null,
        [FromQuery] int take = 100,
        [FromQuery] string? countryCode = null,
        [FromQuery] string? regionCode = null,
        [FromQuery] Guid? taxGroupId = null,
        [FromQuery] string? taxStatus = null,
        [FromQuery] ProductPerformanceGroupBy groupBy = ProductPerformanceGroupBy.Sku,
        [FromQuery] SalesDimension dimension = SalesDimension.Channel,
        [FromQuery] string? paymentProviderAlias = null,
        [FromQuery] string? currencyCode = null,
        [FromQuery] Guid? warehouseId = null,
        [FromQuery] InventoryHealthFilter filter = InventoryHealthFilter.All,
        [FromQuery] int deadStockDays = 60,
        [FromQuery] int maxCohortMonths = 12,
        [FromQuery] string? search = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? sortDir = null)
    {
        if (!Enum.IsDefined(reportType))
        {
            return BadRequest(new { error = "Invalid reportType value." });
        }

        if (!Enum.IsDefined(format))
        {
            return BadRequest(new { error = "Invalid export format value." });
        }

        if (!Enum.IsDefined(groupBy) || !Enum.IsDefined(dimension) || !Enum.IsDefined(filter))
        {
            return BadRequest(new { error = "Invalid report filter or grouping parameter." });
        }

        if (!Enum.IsDefined(compareMode))
        {
            return BadRequest(new { error = "Invalid compareMode value." });
        }

        if (granularity.HasValue && !Enum.IsDefined(granularity.Value))
        {
            return BadRequest(new { error = "Invalid granularity value." });
        }

        var effectiveCompareMode = reportType == ReportExportType.SalesBreakdown ? compareMode : CompareMode.None;
        var validationError = ValidateDateRange(startDate, endDate, effectiveCompareMode, comparisonStartDate, comparisonEndDate, granularity);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return new ReportExportActionResult(reportExportService, new ReportExportParameters
        {
            ReportType = reportType,
            Format = format,
            StartDate = startDate,
            EndDate = endDate,
            CompareMode = compareMode,
            ComparisonStartDate = comparisonStartDate,
            ComparisonEndDate = comparisonEndDate,
            Granularity = granularity,
            Take = take,
            CountryCode = countryCode,
            RegionCode = regionCode,
            TaxGroupId = taxGroupId,
            TaxStatus = taxStatus,
            GroupBy = groupBy,
            Dimension = dimension,
            PaymentProviderAlias = paymentProviderAlias,
            CurrencyCode = currencyCode,
            WarehouseId = warehouseId,
            InventoryFilter = filter,
            DeadStockDays = deadStockDays,
            MaxCohortMonths = maxCohortMonths,
            Search = search,
            SortBy = sortBy,
            SortDir = sortDir
        });
    }

    private static bool TryParseExportFormat(string? format, out ReportExportFormat? parsed, out string? error)
    {
        parsed = null;
        error = null;

        if (string.IsNullOrWhiteSpace(format) || string.Equals(format.Trim(), "json", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(format.Trim(), "csv", StringComparison.OrdinalIgnoreCase))
        {
            parsed = ReportExportFormat.Csv;
            return true;
        }

        if (string.Equals(format.Trim(), "xlsx", StringComparison.OrdinalIgnoreCase))
        {
            parsed = ReportExportFormat.Xlsx;
            return true;
        }

        error = "format must be one of: json, csv, xlsx.";
        return false;
    }

    private static string? ValidateDateRange(
        DateTime startDate,
        DateTime endDate,
        CompareMode compareMode = CompareMode.None,
        DateTime? comparisonStartDate = null,
        DateTime? comparisonEndDate = null,
        TimeSeriesGranularity? granularity = null)
    {
        if (!Enum.IsDefined(compareMode))
        {
            return "Invalid compareMode value.";
        }

        if (granularity.HasValue && !Enum.IsDefined(granularity.Value))
        {
            return "Invalid granularity value.";
        }

        var start = startDate.Date;
        var end = endDate.Date;

        if (end < start)
        {
            return "endDate must be greater than or equal to startDate.";
        }

        if ((end - start).TotalDays > MaxDateRangeDays)
        {
            return $"Date range cannot exceed {MaxDateRangeDays} days.";
        }

        if (compareMode == CompareMode.PreviousYear && start.Year < 2)
        {
            return "startDate is too early for previous-year comparison.";
        }

        if (compareMode == CompareMode.Previous)
        {
            var periodLength = (end - start).Days + 1;
            if ((start - DateTime.MinValue).TotalDays < periodLength)
            {
                return "startDate is too early for previous-period comparison.";
            }
        }

        if (compareMode == CompareMode.Custom && comparisonStartDate.HasValue && comparisonEndDate.HasValue)
        {
            var compStart = comparisonStartDate.Value.Date;
            var compEnd = comparisonEndDate.Value.Date;
            if (compEnd < compStart)
            {
                return "comparisonEndDate must be greater than or equal to comparisonStartDate.";
            }

            if ((compEnd - compStart).TotalDays > MaxDateRangeDays)
            {
                return $"Comparison date range cannot exceed {MaxDateRangeDays} days.";
            }
        }

        return null;
    }
}
