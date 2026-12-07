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
    IReportingService reportingService) : MerchelloApiControllerBase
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
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate);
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
    /// Get sales breakdown (gross, discounts, returns, net, shipping, taxes, total)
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
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate);
        if (validationError != null)
        {
            return BadRequest(new { error = validationError });
        }

        return await reportingService.GetSalesBreakdownAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate,
            CompareMode = compareMode,
            ComparisonStartDate = comparisonStartDate,
            ComparisonEndDate = comparisonEndDate,
        }, cancellationToken);
    }

    /// <summary>
    /// Get daily sales time series data with period totals and percent change.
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
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate);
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
        }, cancellationToken);
    }

    /// <summary>
    /// Get daily average order value time series data with period totals and percent change.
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
        CancellationToken cancellationToken = default)
    {
        var validationError = ValidateDateRange(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate);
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
        }, cancellationToken);
    }

    private static string? ValidateDateRange(
        DateTime startDate,
        DateTime endDate,
        CompareMode compareMode = CompareMode.None,
        DateTime? comparisonStartDate = null,
        DateTime? comparisonEndDate = null)
    {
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
