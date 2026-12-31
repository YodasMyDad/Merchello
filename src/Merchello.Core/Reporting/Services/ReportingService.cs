using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reporting.Services;

public class ReportingService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IExchangeRateCache? exchangeRateCache = null,
    ILogger<ReportingService>? logger = null) : IReportingService
{
    private const int SqlInClauseChunkSize = 500;
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken ct)
        => (await GetRuntimeMerchelloSettingsAsync(ct)).StoreCurrencyCode;

    private async Task<MerchelloSettings> GetRuntimeMerchelloSettingsAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    public Task<AnalyticsSummaryDto> GetAnalyticsSummaryAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default)
        => GetAnalyticsSummaryAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate
        }, cancellationToken);

    public async Task<AnalyticsSummaryDto> GetAnalyticsSummaryAsync(
        AnalyticsQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var comparisonRange = ResolveComparisonRange(start, end, parameters);
        var effectiveGranularity = ResolveEffectiveGranularity(start, end, parameters.Granularity);
        var reportingCurrencyCode = await GetStoreCurrencyCodeAsync(cancellationToken);

        List<AnalyticsInvoiceProjection> rawCurrentInvoices;
        List<AnalyticsInvoiceProjection> rawComparisonInvoices = [];
        int currentOrdersFulfilled;
        int comparisonOrdersFulfilled = 0;
        HashSet<string> priorReturningEmails;
        HashSet<string> comparisonPriorEmails = new(StringComparer.OrdinalIgnoreCase);
        List<DateTime> fulfilledOrders;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var dbData = await scope.ExecuteWithContextAsync(async db =>
            {
                // Current period invoices (exclude deleted and cancelled)
                var current = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                    .Select(i => new AnalyticsInvoiceProjection(
                        i.Id,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.DateCreated,
                        i.BillingAddress.Email))
                    .ToListAsync(cancellationToken);
                var giftCards = await LoadSoldGiftCardsAsync(db, start, end, cancellationToken);
                current = current.ConvertAll(i => i.Without(giftCards));

                var currentFulfilled = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                    .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                        && o.CompletedDate >= start && o.CompletedDate <= end
                        && o.Status == OrderStatus.Completed)
                    .CountAsync(cancellationToken);

                // Identify returning customers in current period (ordered prior to start)
                var currentEmails = current
                    .Select(i => i.Email)
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var priorEmails = await GetPriorOrderingEmailsAsync(db, currentEmails, start, cancellationToken);

                List<AnalyticsInvoiceProjection> comparison = [];
                var compFulfilled = 0;
                var compPriorEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                if (comparisonRange is { } comp)
                {
                    comparison = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= comp.comparisonStart && i.DateCreated <= comp.comparisonEnd)
                        .Select(i => new AnalyticsInvoiceProjection(
                            i.Id,
                            i.SubTotal,
                            i.SubTotalInStoreCurrency,
                            i.CurrencyCode,
                            i.StoreCurrencyCode,
                            i.PricingExchangeRate,
                            i.DateCreated,
                            i.BillingAddress.Email))
                        .ToListAsync(cancellationToken);
                    var comparisonGiftCards = await LoadSoldGiftCardsAsync(db, comp.comparisonStart, comp.comparisonEnd, cancellationToken);
                    comparison = comparison.ConvertAll(i => i.Without(comparisonGiftCards));

                    compFulfilled = await db.Orders
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                        .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                            && o.CompletedDate >= comp.comparisonStart && o.CompletedDate <= comp.comparisonEnd
                            && o.Status == OrderStatus.Completed)
                        .CountAsync(cancellationToken);

                    var comparisonEmails = comparison
                        .Select(i => i.Email)
                        .Where(e => !string.IsNullOrWhiteSpace(e))
                        .Select(e => e!.Trim())
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    compPriorEmails = await GetPriorOrderingEmailsAsync(db, comparisonEmails, comp.comparisonStart, cancellationToken);
                }

                // Orders fulfilled sparkline - fetch raw data and group in memory (SQLite compatibility)
                var fulfilled = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                    .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                        && o.CompletedDate >= start && o.CompletedDate <= end
                        && o.Status == OrderStatus.Completed)
                    .Select(o => o.CompletedDate!.Value)
                    .ToListAsync(cancellationToken);

                return (current, comparison, currentFulfilled, compFulfilled, priorEmails, compPriorEmails, fulfilled);
            });

            scope.Complete();
            (rawCurrentInvoices, rawComparisonInvoices, currentOrdersFulfilled, comparisonOrdersFulfilled,
                priorReturningEmails, comparisonPriorEmails, fulfilledOrders) = dbData;
        }

        // Convert multi-store currencies into reportingCurrencyCode outside EFCoreScope
        var fx = await BuildReportingCurrencyConverterAsync(
            rawCurrentInvoices.Select(i => i.StoreCurrencyCode)
                .Concat(rawComparisonInvoices.Select(i => i.StoreCurrencyCode)),
            reportingCurrencyCode,
            cancellationToken);

        // Unconvertible amounts are excluded from the sales totals (never counted 1:1); the orders still count.
        var currentInvoices = rawCurrentInvoices
            .Select(i => new InvoiceSummary(
                i.Id,
                ResolveReportingAmount(
                    i.CurrencyCode,
                    i.StoreCurrencyCode,
                    i.PricingExchangeRate,
                    i.SubTotalInStoreCurrency,
                    i.SubTotal,
                    fx) ?? 0m,
                i.DateCreated,
                i.Email))
            .ToList();

        var grossSales = currentInvoices.Sum(i => i.SubTotal);
        var totalOrders = currentInvoices.Count;

        var currentDistinctEmails = currentInvoices
            .Select(i => i.Email)
            .Where(e => !string.IsNullOrWhiteSpace(e))
            .Select(e => e!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var returningRate = currentDistinctEmails.Count > 0
            ? Math.Round((decimal)priorReturningEmails.Count / currentDistinctEmails.Count * 100, 1)
            : 0m;

        decimal grossSalesChange = 0;
        decimal totalOrdersChange = 0;
        decimal ordersFulfilledChange = 0;
        decimal returningRateChange = 0;

        if (comparisonRange.HasValue)
        {
            var comparisonGrossSales = rawComparisonInvoices.Sum(i => ResolveReportingAmount(
                i.CurrencyCode,
                i.StoreCurrencyCode,
                i.PricingExchangeRate,
                i.SubTotalInStoreCurrency,
                i.SubTotal,
                fx) ?? 0m);
            var comparisonTotalOrders = rawComparisonInvoices.Count;

            var comparisonDistinctEmails = rawComparisonInvoices
                .Select(i => i.Email)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var comparisonReturningRate = comparisonDistinctEmails.Count > 0
                ? Math.Round((decimal)comparisonPriorEmails.Count / comparisonDistinctEmails.Count * 100, 1)
                : 0m;

            grossSalesChange = CalculatePercentChange(grossSales, comparisonGrossSales);
            totalOrdersChange = CalculatePercentChange(totalOrders, comparisonTotalOrders);
            ordersFulfilledChange = CalculatePercentChange(currentOrdersFulfilled, comparisonOrdersFulfilled);
            returningRateChange = CalculatePercentChange(returningRate, comparisonReturningRate);
        }

        // Sparkline data - hourly for hourly granularity (e.g. Today), daily otherwise
        var sparklineGranularity = effectiveGranularity == TimeSeriesGranularity.Hourly
            ? TimeSeriesGranularity.Hourly
            : TimeSeriesGranularity.Daily;
        var sparklineBuckets = GenerateTimeBuckets(start, end, sparklineGranularity);

        var grossSalesSparkline = GetSparklineData(currentInvoices, sparklineBuckets, sparklineGranularity, i => i.SubTotal);
        var totalOrdersSparkline = GetSparklineData(currentInvoices, sparklineBuckets, sparklineGranularity, _ => 1m);

        var fulfilledByBucket = fulfilledOrders
            .GroupBy(d => GetTimeBucketKey(d, sparklineGranularity))
            .ToDictionary(g => g.Key, g => g.Count());

        List<decimal> ordersFulfilledSparkline = new(sparklineBuckets.Count);
        foreach (var bucket in sparklineBuckets)
        {
            ordersFulfilledSparkline.Add(fulfilledByBucket.GetValueOrDefault(bucket, 0));
        }

        // Returning customer rate sparkline (real data)
        var returningCustomerSparkline = GetReturningCustomerSparkline(
            currentInvoices,
            priorReturningEmails,
            sparklineBuckets,
            sparklineGranularity);

        fx.LogSkipped(logger, "Analytics summary");

        return new AnalyticsSummaryDto(
            GrossSales: grossSales,
            GrossSalesChange: grossSalesChange,
            ReturningCustomerRate: returningRate,
            ReturningCustomerRateChange: returningRateChange,
            OrdersFulfilled: currentOrdersFulfilled,
            OrdersFulfilledChange: ordersFulfilledChange,
            TotalOrders: totalOrders,
            TotalOrdersChange: totalOrdersChange,
            GrossSalesSparkline: grossSalesSparkline,
            ReturningCustomerSparkline: returningCustomerSparkline,
            OrdersFulfilledSparkline: ordersFulfilledSparkline,
            TotalOrdersSparkline: totalOrdersSparkline
        );
    }

    public async Task<List<TimeSeriesDataPointDto>> GetSalesTimeSeriesAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(startDate, endDate);
        var periodLength = (end.Date - start.Date).Days + 1;
        var comparisonRange = TryCreatePreviousPeriodRange(start, periodLength);

        var result = await GetInvoiceTimeSeriesWithTotalsInternalAsync(
            start, end, comparisonRange, isAverage: false, TimeSeriesGranularity.Daily, cancellationToken);
        return result.DataPoints;
    }

    public async Task<List<TimeSeriesDataPointDto>> GetAverageOrderValueTimeSeriesAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(startDate, endDate);
        var periodLength = (end.Date - start.Date).Days + 1;
        var comparisonRange = TryCreatePreviousPeriodRange(start, periodLength);

        var result = await GetInvoiceTimeSeriesWithTotalsInternalAsync(
            start, end, comparisonRange, isAverage: true, TimeSeriesGranularity.Daily, cancellationToken);
        return result.DataPoints;
    }

    public Task<TimeSeriesResultDto> GetSalesTimeSeriesWithTotalsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default)
        => GetSalesTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate
        }, cancellationToken);

    public async Task<TimeSeriesResultDto> GetSalesTimeSeriesWithTotalsAsync(
        AnalyticsQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var comparisonRange = ResolveComparisonRange(start, end, parameters);
        var granularity = ResolveEffectiveGranularity(start, end, parameters.Granularity);

        return await GetInvoiceTimeSeriesWithTotalsInternalAsync(
            start, end, comparisonRange, isAverage: false, granularity, cancellationToken);
    }

    public Task<TimeSeriesResultDto> GetAverageOrderValueTimeSeriesWithTotalsAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default)
        => GetAverageOrderValueTimeSeriesWithTotalsAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate
        }, cancellationToken);

    public async Task<TimeSeriesResultDto> GetAverageOrderValueTimeSeriesWithTotalsAsync(
        AnalyticsQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var comparisonRange = ResolveComparisonRange(start, end, parameters);
        var granularity = ResolveEffectiveGranularity(start, end, parameters.Granularity);

        return await GetInvoiceTimeSeriesWithTotalsInternalAsync(
            start, end, comparisonRange, isAverage: true, granularity, cancellationToken);
    }

    private async Task<TimeSeriesResultDto> GetInvoiceTimeSeriesWithTotalsInternalAsync(
        DateTime start,
        DateTime end,
        (DateTime comparisonStart, DateTime comparisonEnd)? comparisonRange,
        bool isAverage,
        TimeSeriesGranularity granularity,
        CancellationToken cancellationToken)
    {
        var reportingCurrencyCode = await GetStoreCurrencyCodeAsync(cancellationToken);

        List<TimeSeriesInvoiceProjection> rawCurrentInvoices;
        List<TimeSeriesInvoiceProjection> rawComparisonInvoices = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var dbData = await scope.ExecuteWithContextAsync(async db =>
            {
                // Fetch raw data first (SQLite doesn't support GroupBy + decimal aggregate in SQL)
                var current = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                    .Select(i => new TimeSeriesInvoiceProjection(
                        i.Id,
                        i.DateCreated,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate))
                    .ToListAsync(cancellationToken);
                current = WithoutGiftCards(current, await LoadSoldGiftCardsAsync(db, start, end, cancellationToken));

                List<TimeSeriesInvoiceProjection> comparison = [];
                if (comparisonRange is { } comp)
                {
                    comparison = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= comp.comparisonStart && i.DateCreated <= comp.comparisonEnd)
                        .Select(i => new TimeSeriesInvoiceProjection(
                            i.Id,
                            i.DateCreated,
                            i.SubTotal,
                            i.SubTotalInStoreCurrency,
                            i.Total,
                            i.TotalInStoreCurrency,
                            i.CurrencyCode,
                            i.StoreCurrencyCode,
                            i.PricingExchangeRate))
                        .ToListAsync(cancellationToken);
                    comparison = WithoutGiftCards(
                        comparison,
                        await LoadSoldGiftCardsAsync(db, comp.comparisonStart, comp.comparisonEnd, cancellationToken));
                }

                return (current, comparison);

                // An order with only gift cards is no order with a value, so it does not lower the average
                List<TimeSeriesInvoiceProjection> WithoutGiftCards(List<TimeSeriesInvoiceProjection> invoices, SoldGiftCards giftCards) =>
                    invoices
                        .Where(i => !isAverage || !giftCards.IsOnlyCards(i.Id, i.SubTotal))
                        .Select(i => i.Without(giftCards))
                        .ToList();
            });

            scope.Complete();
            (rawCurrentInvoices, rawComparisonInvoices) = dbData;
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            rawCurrentInvoices.Select(i => i.StoreCurrencyCode)
                .Concat(rawComparisonInvoices.Select(i => i.StoreCurrencyCode)),
            reportingCurrencyCode,
            cancellationToken);

        // Invoices whose amount cannot be converted are left out of both the totals and the averages.
        var currentInvoices = rawCurrentInvoices
            .Select(i => new
            {
                i.DateCreated,
                Total = ResolveReportingAmount(
                    i.CurrencyCode,
                    i.StoreCurrencyCode,
                    i.PricingExchangeRate,
                    i.TotalInStoreCurrency,
                    i.Total,
                    fx)
            })
            .Where(i => i.Total.HasValue)
            .Select(i => new { i.DateCreated, Total = i.Total!.Value })
            .ToList();

        var currentData = currentInvoices
            .GroupBy(i => GetTimeBucketKey(i.DateCreated, granularity))
            .ToDictionary(
                g => g.Key,
                g => isAverage ? g.Average(i => i.Total) : g.Sum(i => i.Total));

        var periodSum = currentInvoices.Sum(i => i.Total);
        var periodTotal = isAverage
            ? (currentInvoices.Count > 0 ? periodSum / currentInvoices.Count : 0m)
            : periodSum;

        Dictionary<DateTime, decimal>? comparisonData = null;
        List<DateTime>? comparisonBuckets = null;
        decimal comparisonTotal = 0m;
        if (comparisonRange is { } compRange)
        {
            var comparisonInvoices = rawComparisonInvoices
                .Select(i => new
                {
                    i.DateCreated,
                    Total = ResolveReportingAmount(
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.TotalInStoreCurrency,
                        i.Total,
                        fx)
                })
                .Where(i => i.Total.HasValue)
                .Select(i => new { i.DateCreated, Total = i.Total!.Value })
                .ToList();

            comparisonData = comparisonInvoices
                .GroupBy(i => GetTimeBucketKey(i.DateCreated, granularity))
                .ToDictionary(
                    g => g.Key,
                    g => isAverage ? g.Average(i => i.Total) : g.Sum(i => i.Total));
            comparisonBuckets = GenerateTimeBuckets(compRange.comparisonStart, compRange.comparisonEnd, granularity);

            var compSum = comparisonInvoices.Sum(i => i.Total);
            comparisonTotal = isAverage
                ? (comparisonInvoices.Count > 0 ? compSum / comparisonInvoices.Count : 0m)
                : compSum;
        }

        var currentBuckets = GenerateTimeBuckets(start, end, granularity);
        List<TimeSeriesDataPointDto> dataPoints = new(currentBuckets.Count);

        for (var i = 0; i < currentBuckets.Count; i++)
        {
            var bucketDate = currentBuckets[i];
            var currentValue = currentData.GetValueOrDefault(bucketDate, 0);
            decimal? comparisonValue = null;

            if (comparisonData != null && comparisonBuckets != null && i < comparisonBuckets.Count)
            {
                var comparisonDate = comparisonBuckets[i];
                comparisonValue = comparisonData.TryGetValue(comparisonDate, out var val) ? val : null;
            }

            dataPoints.Add(new TimeSeriesDataPointDto(bucketDate, currentValue, comparisonValue));
        }

        var hasComparison = dataPoints.Any(d => d.ComparisonValue.HasValue);
        decimal? percentChange = hasComparison
            ? CalculatePercentChange(periodTotal, comparisonTotal)
            : null;

        fx.LogSkipped(logger, isAverage ? "Average order value" : "Sales time series");

        return new TimeSeriesResultDto(
            DataPoints: dataPoints,
            PeriodTotal: periodTotal,
            ComparisonTotal: hasComparison ? comparisonTotal : null,
            PercentChange: percentChange
        )
        {
            Granularity = granularity
        };
    }

    public Task<SalesBreakdownDto> GetSalesBreakdownAsync(
        DateTime startDate,
        DateTime endDate,
        CancellationToken cancellationToken = default)
        => GetSalesBreakdownAsync(new AnalyticsQueryParameters
        {
            StartDate = startDate,
            EndDate = endDate
        }, cancellationToken);

    public async Task<SalesBreakdownDto> GetSalesBreakdownAsync(
        AnalyticsQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var comparisonRange = ResolveComparisonRange(start, end, parameters);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrencyCode = runtimeSettings.StoreCurrencyCode;

        BreakdownPeriodRaw currentRaw;
        BreakdownPeriodRaw? comparisonRaw = null;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var dbData = await scope.ExecuteWithContextAsync(async db =>
            {
                var current = await LoadBreakdownPeriodRawAsync(db, start, end, cancellationToken);
                BreakdownPeriodRaw? comparison = null;
                if (comparisonRange is { } comp)
                {
                    comparison = await LoadBreakdownPeriodRawAsync(
                        db,
                        comp.comparisonStart,
                        comp.comparisonEnd,
                        cancellationToken);
                }

                return (current, comparison);
            });

            scope.Complete();
            (currentRaw, comparisonRaw) = dbData;
        }

        var sourceCurrencies = currentRaw.Invoices.Select(i => i.StoreCurrencyCode)
            .Concat(currentRaw.Refunds.Select(r => r.StoreCurrencyCode))
            .Concat(currentRaw.CompletedReturns.Select(r => r.StoreCurrencyCode));
        if (comparisonRaw != null)
        {
            sourceCurrencies = sourceCurrencies
                .Concat(comparisonRaw.Invoices.Select(i => i.StoreCurrencyCode))
                .Concat(comparisonRaw.Refunds.Select(r => r.StoreCurrencyCode))
                .Concat(comparisonRaw.CompletedReturns.Select(r => r.StoreCurrencyCode));
        }

        var fx = await BuildReportingCurrencyConverterAsync(sourceCurrencies, reportingCurrencyCode, cancellationToken);
        var currentBreakdown = ComputeBreakdown(currentRaw, fx, runtimeSettings.ShippingPricesIncludeTax);
        var comparisonBreakdown = comparisonRaw != null
            ? ComputeBreakdown(comparisonRaw, fx, runtimeSettings.ShippingPricesIncludeTax)
            : BreakdownData.Empty;
        fx.LogSkipped(logger, "Sales breakdown");

        return new SalesBreakdownDto(
            GrossSales: currentBreakdown.GrossSales,
            GrossSalesChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.GrossSales, comparisonBreakdown.GrossSales) : 0,
            Discounts: currentBreakdown.Discounts,
            DiscountsChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.Discounts, comparisonBreakdown.Discounts) : 0,
            Returns: currentBreakdown.Returns,
            ReturnsChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.Returns, comparisonBreakdown.Returns) : 0,
            NetSales: currentBreakdown.NetSales,
            NetSalesChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.NetSales, comparisonBreakdown.NetSales) : 0,
            ShippingCharges: currentBreakdown.ShippingCharges,
            ShippingChargesChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.ShippingCharges, comparisonBreakdown.ShippingCharges) : 0,
            ReturnFees: currentBreakdown.ReturnFees,
            ReturnFeesChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.ReturnFees, comparisonBreakdown.ReturnFees) : 0,
            Taxes: currentBreakdown.Taxes,
            TaxesChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.Taxes, comparisonBreakdown.Taxes) : 0,
            TotalSales: currentBreakdown.TotalSales,
            TotalSalesChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.TotalSales, comparisonBreakdown.TotalSales) : 0,
            TotalCost: currentBreakdown.TotalCost,
            TotalCostChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.TotalCost, comparisonBreakdown.TotalCost) : 0,
            GrossProfit: currentBreakdown.GrossProfit,
            GrossProfitChange: comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.GrossProfit, comparisonBreakdown.GrossProfit) : 0,
            GrossProfitMargin: currentBreakdown.GrossProfitMargin,
            GrossProfitMarginChange: comparisonRange.HasValue ? currentBreakdown.GrossProfitMargin - comparisonBreakdown.GrossProfitMargin : 0
        )
        {
            PaymentFees = currentBreakdown.PaymentFees,
            PaymentFeesChange = comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.PaymentFees, comparisonBreakdown.PaymentFees) : 0,
            GiftCardsSold = currentBreakdown.GiftCardsSold,
            GiftCardsSoldChange = comparisonRange.HasValue ? CalculatePercentChange(currentBreakdown.GiftCardsSold, comparisonBreakdown.GiftCardsSold) : 0,
            CurrencyCode = reportingCurrencyCode
        };
    }

    public async Task<List<Product>> GetBestSellersAsync(
        int take = 8,
        DateTime? fromDate = null,
        DateTime? toDate = null,
        CancellationToken cancellationToken = default)
    {
        if (take <= 0)
            return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Join directly to Order + Invoice in SQL (avoids loading all order IDs and 2100-parameter IN clause limit)
            var lineItemsQuery = db.LineItems
                .AsNoTracking()
                .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                .Where(li => li.LineItemType == LineItemType.Product
                          && li.ProductId != null
                          && li.Order != null
                          && li.Order.Invoice != null
                          && !li.Order.Invoice.IsDeleted
                          && !li.Order.Invoice.IsCancelled
                          && li.Order.Status >= OrderStatus.Processing
                          && li.Order.Status != OrderStatus.Cancelled
                          && li.Order.Status != OrderStatus.OnHold);

            if (fromDate.HasValue)
            {
                lineItemsQuery = lineItemsQuery.Where(li => li.Order!.DateCreated >= fromDate.Value);
            }

            if (toDate.HasValue)
            {
                lineItemsQuery = lineItemsQuery.Where(li => li.Order!.DateCreated <= toDate.Value);
            }

            var lineItems = await lineItemsQuery
                .Select(li => new { li.ProductId, li.Quantity })
                .ToListAsync(cancellationToken);

            if (lineItems.Count == 0)
            {
                return [];
            }

            // Aggregate in memory for SQLite compatibility
            var productSales = lineItems
                .GroupBy(li => li.ProductId!.Value)
                .Select(g => new { ProductId = g.Key, TotalQuantity = g.Sum(li => li.Quantity) })
                .OrderByDescending(x => x.TotalQuantity)
                .Take(take)
                .ToList();

            // Get full product details with ProductRoot (chunked for SQL Server parameter limit)
            var productIds = productSales.Select(x => x.ProductId).ToList();
            List<Product> products = [];
            foreach (var chunk in productIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                    .Where(p => chunkIds.Contains(p.Id))
                    .ToListAsync(cancellationToken);
                products.AddRange(batch);
            }

            var productLookup = products.ToDictionary(p => p.Id);

            // Preserve sales order
            return productSales
                .Where(ps => productLookup.ContainsKey(ps.ProductId))
                .Select(ps => productLookup[ps.ProductId])
                .ToList();
        });

        scope.Complete();
        return result;
    }

    private async Task<BreakdownPeriodRaw> LoadBreakdownPeriodRawAsync(
        MerchelloDbContext db,
        DateTime start,
        DateTime end,
        CancellationToken cancellationToken)
    {
        var invoices = await db.Invoices
            .AsNoTracking()
            .ApplyStoreScope(storeContext, i => i.StoreId)
            .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
            .Select(i => new BreakdownInvoiceProjection(
                i.Id,
                i.SubTotal,
                i.SubTotalInStoreCurrency,
                i.Discount,
                i.DiscountInStoreCurrency,
                i.Tax,
                i.TaxInStoreCurrency,
                i.Total,
                i.TotalInStoreCurrency,
                i.PaymentFee,
                i.PaymentFeeInStoreCurrency,
                i.PricesIncludeTax,
                i.ExtendedData,
                i.CurrencyCode,
                i.StoreCurrencyCode,
                i.PricingExchangeRate,
                i.StoreId,
                i.AdjustedSubTotal))
            .ToListAsync(cancellationToken);
        var giftCards = await LoadSoldGiftCardsAsync(db, start, end, cancellationToken);
        invoices = invoices.ConvertAll(i => i.Without(giftCards));

        // Calculate returns and lost chargebacks attributed to the period when the refund/chargeback occurred
        // (by refund/chargeback Payment.DateCreated, not original Invoice.DateCreated). An earlier period can still change:
        // how much of a refund takes back a sale depends on everything that happened to the invoice later (see ReturnedSales).
        var refundPayments = await db.Payments
            .AsNoTracking()
            .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
            .Where(p => p.PaymentSuccess &&
                        (p.PaymentType == PaymentType.Refund ||
                         p.PaymentType == PaymentType.PartialRefund ||
                         p.PaymentType == PaymentType.Chargeback) &&
                        !p.Invoice.IsDeleted &&
                        !p.Invoice.IsCancelled &&
                        p.DateCreated >= start &&
                        p.DateCreated <= end)
            .Select(p => new BreakdownRefundProjection(
                p.Id,
                p.InvoiceId,
                p.Amount,
                p.AmountInStoreCurrency,
                string.IsNullOrEmpty(p.Invoice.CurrencyCode) ? p.CurrencyCode : p.Invoice.CurrencyCode,
                p.Invoice.StoreCurrencyCode,
                p.Invoice.PricingExchangeRate,
                p.Invoice.Tax,
                p.Invoice.Total))
            .ToListAsync(cancellationToken);

        // Completed RMA returns in period: captures restocking fees and non-payment Store Credit settlements
        var completedReturns = await db.Returns
            .AsNoTracking()
            .ApplyStoreScope(storeContext, r => r.StoreId)
            .Where(r => r.Status == Returns.Models.ReturnStatus.Completed &&
                        r.DateCompleted.HasValue &&
                        r.DateCompleted.Value >= start &&
                        r.DateCompleted.Value <= end &&
                        r.Invoice != null &&
                        !r.Invoice.IsDeleted &&
                        !r.Invoice.IsCancelled)
            .Select(r => new BreakdownCompletedReturnProjection(
                r.Id,
                r.InvoiceId,
                r.RefundAmount,
                r.RefundAmountInStoreCurrency,
                r.RestockingFee,
                r.GiftCardId.HasValue && !r.RefundPaymentId.HasValue,
                string.IsNullOrEmpty(r.CurrencyCode) ? r.Invoice!.CurrencyCode : r.CurrencyCode,
                r.Invoice!.StoreCurrencyCode,
                r.Invoice.PricingExchangeRate,
                r.Invoice.Tax,
                r.Invoice.Total))
            .ToListAsync(cancellationToken);

        var returnedSales = await ReturnedSales.LoadAsync(
            db,
            refundPayments.Select(r => r.InvoiceId).Concat(completedReturns.Where(r => r.IsStoreCreditWithoutPayment).Select(r => r.InvoiceId)),
            cancellationToken,
            separateGiftCards: true);
        refundPayments = refundPayments.ConvertAll(r =>
        {
            var (amount, inStoreCurrency) = returnedSales.Get(r.Id, r.Amount, r.AmountInStoreCurrency, r.StoreCurrencyCode);
            var (cards, cardsInStoreCurrency) = returnedSales.GetGiftCards(r.Id, r.Amount, r.AmountInStoreCurrency, r.StoreCurrencyCode);
            return r with
            {
                Amount = amount,
                AmountInStoreCurrency = inStoreCurrency,
                GiftCards = cards,
                GiftCardsInStoreCurrency = cardsInStoreCurrency,
                InvoiceTotal = r.InvoiceTotal - returnedSales.GetGiftCardsOfInvoice(r.InvoiceId)
            };
        });
        completedReturns = completedReturns.ConvertAll(r =>
        {
            var (amount, inStoreCurrency) = returnedSales.Get(r.Id, r.RefundAmount, r.RefundAmountInStoreCurrency, r.StoreCurrencyCode);
            return r with
            {
                RefundAmount = amount,
                RefundAmountInStoreCurrency = inStoreCurrency,
                InvoiceTotal = r.InvoiceTotal - returnedSales.GetGiftCardsOfInvoice(r.InvoiceId)
            };
        });

        if (invoices.Count == 0)
        {
            return refundPayments.Count == 0 && completedReturns.Count == 0
                ? BreakdownPeriodRaw.Empty
                : new BreakdownPeriodRaw([], [], refundPayments, completedReturns, [], [], null, []);
        }

        // Owning stores' ShippingPricesIncludeTax (fallback when a gross invoice carries no locked snapshot/override).
        // StoreId == null is the legacy default store. Resolved once per store, never per invoice.
        var grossStoreIds = invoices
            .Where(i => i.PricesIncludeTax && i.StoreId.HasValue)
            .Select(i => i.StoreId!.Value)
            .Distinct()
            .ToList();
        var needsDefaultStore = invoices.Any(i => i.PricesIncludeTax && !i.StoreId.HasValue);
        Dictionary<Guid, bool> storeShippingPricesIncludeTax = [];
        bool? defaultStoreShippingPricesIncludeTax = null;
        if (grossStoreIds.Count > 0 || needsDefaultStore)
        {
            var storeRows = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => grossStoreIds.Contains(s.Id) || (needsDefaultStore && s.IsDefault))
                .Select(s => new { s.Id, s.IsDefault, s.ShippingPricesIncludeTax })
                .ToListAsync(cancellationToken);

            storeShippingPricesIncludeTax = storeRows.ToDictionary(s => s.Id, s => s.ShippingPricesIncludeTax);
            defaultStoreShippingPricesIncludeTax = storeRows.FirstOrDefault(s => s.IsDefault)?.ShippingPricesIncludeTax;
        }

        // Discount lines are only needed to reconcile gross invoices whose VAT was stripped (tax-exempt buyer)
        // or re-based (cross-border) and that carry a discount.
        var reconcileInvoiceIds = invoices
            .Where(i => i.PricesIncludeTax && i.AdjustedSubTotal < i.SubTotal && i.Discount > 0m)
            .Select(i => i.Id)
            .ToList();
        Dictionary<Guid, List<LineItem>> discountLinesByInvoice = [];
        foreach (var chunk in reconcileInvoiceIds.Chunk(SqlInClauseChunkSize))
        {
            var chunkIds = chunk.ToList();
            var discountLines = await db.LineItems
                .AsNoTracking()
                .Where(li => li.LineItemType == LineItemType.Discount &&
                             li.Order != null &&
                             chunkIds.Contains(li.Order.InvoiceId))
                .Select(li => new { li.Order!.InvoiceId, LineItem = li })
                .ToListAsync(cancellationToken);

            foreach (var line in discountLines)
            {
                if (!discountLinesByInvoice.TryGetValue(line.InvoiceId, out var list))
                {
                    list = [];
                    discountLinesByInvoice[line.InvoiceId] = list;
                }

                list.Add(line.LineItem);
            }
        }

        // Calculate shipping from Order.ShippingCost using minimal scalar columns
        var orders = await db.Orders
            .AsNoTracking()
            .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
            .Where(o => o.Invoice != null &&
                        !o.Invoice.IsDeleted &&
                        !o.Invoice.IsCancelled &&
                        o.Invoice.DateCreated >= start &&
                        o.Invoice.DateCreated <= end)
            .Select(o => new BreakdownOrderProjection(
                o.InvoiceId,
                o.ShippingCost,
                o.ShippingCostInStoreCurrency))
            .ToListAsync(cancellationToken);

        // Calculate cost of goods from order line items (Product, Addon, and Custom types)
        var costLines = await db.LineItems
            .AsNoTracking()
            .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
            .Where(li => (li.LineItemType == LineItemType.Product ||
                          li.LineItemType == LineItemType.Addon ||
                          li.LineItemType == LineItemType.Custom) &&
                         li.Order != null &&
                         li.Order.Invoice != null &&
                         !li.Order.Invoice.IsDeleted &&
                         !li.Order.Invoice.IsCancelled &&
                         li.Order.Invoice.DateCreated >= start &&
                         li.Order.Invoice.DateCreated <= end)
            .Select(li => new BreakdownCostProjection(
                li.Order!.InvoiceId,
                li.Cost,
                li.CostInStoreCurrency,
                li.Quantity))
            .ToListAsync(cancellationToken);

        return new BreakdownPeriodRaw(
            invoices,
            orders,
            refundPayments,
            completedReturns,
            costLines,
            storeShippingPricesIncludeTax,
            defaultStoreShippingPricesIncludeTax,
            discountLinesByInvoice);
    }

    private BreakdownData ComputeBreakdown(
        BreakdownPeriodRaw raw,
        ReportingCurrencyConverter fx,
        bool runtimeShippingPricesIncludeTax)
    {
        if (raw.Invoices.Count == 0 && raw.Refunds.Count == 0 && raw.CompletedReturns.Count == 0)
        {
            return BreakdownData.Empty;
        }

        var reportingCurrencyCode = fx.ReportingCurrencyCode;
        var ordersByInvoice = raw.Orders
            .GroupBy(o => o.InvoiceId)
            .ToDictionary(g => g.Key, g => g.ToList());
        var costsByInvoice = raw.CostLines
            .GroupBy(c => c.InvoiceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        decimal grossSales = 0m;
        decimal discounts = 0m;
        decimal returns = 0m;
        decimal shippingCharges = 0m;
        decimal paymentFees = 0m;
        decimal taxes = 0m;
        decimal totalCost = 0m;
        decimal giftCardsSold = 0m;

        foreach (var inv in raw.Invoices)
        {
            var invStoreCurrency = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode)
                ? reportingCurrencyCode
                : inv.StoreCurrencyCode;

            // An invoice with any amount that cannot be converted is excluded as a whole (never counted 1:1).
            var isUnconvertible = false;
            decimal ToReporting(decimal? storedInStore, decimal presentment)
            {
                var converted = ResolveReportingAmount(
                    inv.CurrencyCode,
                    invStoreCurrency,
                    inv.PricingExchangeRate,
                    storedInStore,
                    presentment,
                    fx,
                    recordSkipped: false);
                isUnconvertible |= !converted.HasValue;
                return converted ?? 0m;
            }

            var subTotal = ToReporting(inv.SubTotalInStoreCurrency, inv.SubTotal);
            var discount = ToReporting(inv.DiscountInStoreCurrency, inv.Discount);
            var tax = ToReporting(inv.TaxInStoreCurrency, inv.Tax);
            var total = ToReporting(inv.TotalInStoreCurrency, inv.Total);
            var giftCards = ToReporting(inv.GiftCardsInStoreCurrency, inv.GiftCards);
            var paymentFee = inv.PaymentFee.HasValue || inv.PaymentFeeInStoreCurrency.HasValue
                ? ToReporting(inv.PaymentFeeInStoreCurrency, inv.PaymentFee ?? 0m)
                : 0m;

            var orderShipping = 0m;
            var presentmentShipping = 0m;
            if (ordersByInvoice.TryGetValue(inv.Id, out var invOrders))
            {
                foreach (var order in invOrders)
                {
                    orderShipping += ToReporting(order.ShippingCostInStoreCurrency, order.ShippingCost);
                    presentmentShipping += order.ShippingCost;
                }
            }

            if (inv.PricesIncludeTax && inv.AdjustedSubTotal < inv.SubTotal)
            {
                // VAT stripped for a tax-exempt buyer (or re-based for cross-border VAT) lives in AdjustedSubTotal;
                // reconcile it in the invoice currency exactly as the PDF/confirmation do (no-op for ordinary invoices).
                var nonProductDiscount = raw.DiscountLinesByInvoice.TryGetValue(inv.Id, out var discountLines)
                    ? InvoiceTaxShippingHelper.ResolveNonProductDiscount(discountLines, inv.Discount, presentmentShipping)
                    : 0m;
                var (reconciledSubTotal, reconciledDiscount) = InvoiceTaxShippingHelper.ReconcileTaxExemptGrossSubTotalAndDiscount(
                    inv.SubTotal,
                    inv.Discount,
                    inv.AdjustedSubTotal,
                    nonProductDiscount,
                    inv.CurrencyCode,
                    currencyService);

                if (reconciledSubTotal != inv.SubTotal || reconciledDiscount != inv.Discount)
                {
                    subTotal = ToReporting(null, reconciledSubTotal);
                    discount = ToReporting(null, reconciledDiscount);
                }
            }

            var invoiceCost = 0m;
            if (costsByInvoice.TryGetValue(inv.Id, out var invCosts))
            {
                foreach (var line in invCosts)
                {
                    invoiceCost += ToReporting(line.CostInStoreCurrency, line.Cost) * line.Quantity;
                }
            }

            if (isUnconvertible)
            {
                RecordUnconvertibleInvoice(fx, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, inv.TotalInStoreCurrency, inv.Total);
                continue;
            }

            totalCost += invoiceCost;
            giftCardsSold += giftCards;

            if (!inv.PricesIncludeTax)
            {
                grossSales += subTotal;
                discounts += discount;
                shippingCharges += orderShipping;
                paymentFees += paymentFee;
                taxes += tax;
            }
            else
            {
                // Under gross pricing, SubTotal (and optionally Shipping) already contains embedded VAT.
                // Derive the exact embedded tax backed into this invoice so Taxes are never double-counted
                // in TotalSales and GrossProfit is computed against ex-VAT NetSales.
                var grossNetBase = subTotal - discount;
                var expectedExclusiveTotal = grossNetBase + orderShipping + paymentFee + tax;
                var embeddedTax = Math.Clamp(expectedExclusiveTotal - total, 0m, tax);

                var shippingEmbeddedTax = 0m;
                var storeShippingPricesIncludeTax = inv.StoreId is Guid storeId &&
                    raw.StoreShippingPricesIncludeTax.TryGetValue(storeId, out var storeFlag)
                        ? storeFlag
                        : raw.DefaultStoreShippingPricesIncludeTax ?? runtimeShippingPricesIncludeTax;
                var shippingIncludesTax = InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(
                    inv.ExtendedData,
                    storeShippingPricesIncludeTax);

                if (orderShipping > 0m && embeddedTax > 0m && shippingIncludesTax)
                {
                    if (TryReadExtendedDecimal(inv.ExtendedData, Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var effShipRate))
                    {
                        if (effShipRate > 0m)
                        {
                            shippingEmbeddedTax = Math.Clamp(
                                currencyService.Round(orderShipping - (orderShipping / (1m + (effShipRate / 100m))), reportingCurrencyCode),
                                0m,
                                embeddedTax);
                        }
                    }
                    else if (grossNetBase + orderShipping > 0m)
                    {
                        shippingEmbeddedTax = Math.Clamp(
                            currencyService.Round(embeddedTax * (orderShipping / (grossNetBase + orderShipping)), reportingCurrencyCode),
                            0m,
                            embeddedTax);
                    }
                }

                var productEmbeddedTax = embeddedTax - shippingEmbeddedTax;
                var exVatShipping = orderShipping - shippingEmbeddedTax;
                var exVatGrossNetBase = grossNetBase - productEmbeddedTax;

                decimal exVatSubTotal;
                decimal exVatDiscount;
                if (productEmbeddedTax == 0m)
                {
                    exVatSubTotal = subTotal;
                    exVatDiscount = discount;
                }
                else if (discount == 0m)
                {
                    exVatSubTotal = subTotal - productEmbeddedTax;
                    exVatDiscount = 0m;
                }
                else if (grossNetBase > 0m)
                {
                    exVatSubTotal = currencyService.Round(subTotal * (exVatGrossNetBase / grossNetBase), reportingCurrencyCode);
                    exVatDiscount = exVatSubTotal - exVatGrossNetBase;
                }
                else
                {
                    exVatSubTotal = subTotal - productEmbeddedTax;
                    exVatDiscount = discount;
                }

                grossSales += exVatSubTotal;
                discounts += exVatDiscount;
                shippingCharges += exVatShipping;
                paymentFees += paymentFee;
                taxes += tax;
            }
        }

        foreach (var refund in raw.Refunds)
        {
            var refundStoreCurrency = string.IsNullOrWhiteSpace(refund.StoreCurrencyCode)
                ? reportingCurrencyCode
                : refund.StoreCurrencyCode;
            var converted = ResolveReportingAmount(
                refund.CurrencyCode,
                refundStoreCurrency,
                refund.PricingExchangeRate,
                refund.AmountInStoreCurrency,
                refund.Amount,
                fx,
                recordSkipped: false);

            if (!converted.HasValue)
            {
                RecordUnconvertibleInvoice(
                    fx,
                    refund.CurrencyCode,
                    refundStoreCurrency,
                    refund.PricingExchangeRate,
                    refund.AmountInStoreCurrency,
                    refund.Amount);
                continue;
            }

            if (refund.GiftCards != 0m)
            {
                giftCardsSold -= Math.Abs(ResolveReportingAmount(
                    refund.CurrencyCode,
                    refundStoreCurrency,
                    refund.PricingExchangeRate,
                    refund.GiftCardsInStoreCurrency,
                    refund.GiftCards,
                    fx,
                    recordSkipped: false) ?? 0m);
            }

            var grossRefund = Math.Abs(converted.Value);
            var taxRatio = refund.InvoiceTotal > 0m && refund.InvoiceTax > 0m
                ? Math.Clamp(refund.InvoiceTax / refund.InvoiceTotal, 0m, 1m)
                : 0m;
            var refundedTax = taxRatio > 0m
                ? currencyService.Round(grossRefund * taxRatio, reportingCurrencyCode)
                : 0m;
            returns += grossRefund - refundedTax;
            taxes -= refundedTax;
        }

        var returnFees = 0m;
        foreach (var completedReturn in raw.CompletedReturns)
        {
            var retStoreCurrency = string.IsNullOrWhiteSpace(completedReturn.StoreCurrencyCode)
                ? reportingCurrencyCode
                : completedReturn.StoreCurrencyCode;

            // Store credit settlements have no Payment refund row, so include them in Returns (splitting out refunded tax)
            if (completedReturn.IsStoreCreditWithoutPayment && completedReturn.RefundAmount > 0m)
            {
                var creditConverted = ResolveReportingAmount(
                    completedReturn.CurrencyCode,
                    retStoreCurrency,
                    completedReturn.PricingExchangeRate,
                    completedReturn.RefundAmountInStoreCurrency,
                    completedReturn.RefundAmount,
                    fx,
                    recordSkipped: false);
                if (creditConverted.HasValue)
                {
                    var grossCredit = Math.Abs(creditConverted.Value);
                    var taxRatio = completedReturn.InvoiceTotal > 0m && completedReturn.InvoiceTax > 0m
                        ? Math.Clamp(completedReturn.InvoiceTax / completedReturn.InvoiceTotal, 0m, 1m)
                        : 0m;
                    var refundedTax = taxRatio > 0m
                        ? currencyService.Round(grossCredit * taxRatio, reportingCurrencyCode)
                        : 0m;
                    returns += grossCredit - refundedTax;
                    taxes -= refundedTax;
                }
            }

            // Restocking fees represent retained return fee revenue: add to gross Returns and offset in ReturnFees
            if (completedReturn.RestockingFee > 0m)
            {
                var feeConverted = ResolveReportingAmount(
                    completedReturn.CurrencyCode,
                    retStoreCurrency,
                    completedReturn.PricingExchangeRate,
                    null,
                    completedReturn.RestockingFee,
                    fx,
                    recordSkipped: false);
                if (feeConverted.HasValue)
                {
                    var feeAbs = Math.Abs(feeConverted.Value);
                    returns += feeAbs;
                    returnFees += feeAbs;
                }
            }
        }

        var netSales = grossSales - discounts - returns;
        var totalSales = netSales + shippingCharges + paymentFees + taxes + returnFees;
        var grossProfit = netSales - totalCost;
        var grossProfitMargin = netSales > 0 ? Math.Round(grossProfit / netSales * 100, 2) : 0;

        return new BreakdownData(
            grossSales,
            discounts,
            returns,
            netSales,
            shippingCharges,
            paymentFees,
            returnFees,
            taxes,
            totalSales,
            totalCost,
            grossProfit,
            grossProfitMargin)
        {
            GiftCardsSold = giftCardsSold
        };
    }

    /// <summary>
    /// The gift cards on the invoices of a period.
    /// </summary>
    private Task<SoldGiftCards> LoadSoldGiftCardsAsync(MerchelloDbContext db, DateTime start, DateTime end, CancellationToken cancellationToken) =>
        SoldGiftCards.LoadAsync(
            db,
            db.Invoices
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end),
            cancellationToken);

    private sealed record AnalyticsInvoiceProjection(
        Guid Id,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        DateTime DateCreated,
        string? Email)
    {
        public AnalyticsInvoiceProjection Without(SoldGiftCards giftCards)
        {
            var cards = giftCards.Get(Id, SubTotal, SubTotalInStoreCurrency, StoreCurrencyCode);
            return this with { SubTotal = SubTotal - cards.Price, SubTotalInStoreCurrency = SubTotalInStoreCurrency - cards.PriceInStoreCurrency };
        }
    }

    private sealed record TimeSeriesInvoiceProjection(
        Guid Id,
        DateTime DateCreated,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Total,
        decimal? TotalInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate)
    {
        public TimeSeriesInvoiceProjection Without(SoldGiftCards giftCards)
        {
            var cards = giftCards.Get(Id, SubTotal, SubTotalInStoreCurrency, StoreCurrencyCode);
            return this with { Total = Total - cards.Paid, TotalInStoreCurrency = TotalInStoreCurrency - cards.PaidInStoreCurrency };
        }
    }

    private sealed record BreakdownInvoiceProjection(
        Guid Id,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Discount,
        decimal? DiscountInStoreCurrency,
        decimal Tax,
        decimal? TaxInStoreCurrency,
        decimal Total,
        decimal? TotalInStoreCurrency,
        decimal? PaymentFee,
        decimal? PaymentFeeInStoreCurrency,
        bool PricesIncludeTax,
        Dictionary<string, object>? ExtendedData,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        Guid? StoreId,
        decimal AdjustedSubTotal)
    {
        public decimal GiftCards { get; init; }
        public decimal? GiftCardsInStoreCurrency { get; init; }

        public BreakdownInvoiceProjection Without(SoldGiftCards giftCards)
        {
            var cards = giftCards.Get(Id, SubTotal, SubTotalInStoreCurrency, StoreCurrencyCode);
            return this with
            {
                SubTotal = SubTotal - cards.Price,
                SubTotalInStoreCurrency = SubTotalInStoreCurrency - cards.PriceInStoreCurrency,
                Discount = Discount - cards.Discount,
                DiscountInStoreCurrency = DiscountInStoreCurrency - cards.DiscountInStoreCurrency,
                AdjustedSubTotal = AdjustedSubTotal - cards.Paid,
                Total = Total - cards.Paid,
                TotalInStoreCurrency = TotalInStoreCurrency - cards.PaidInStoreCurrency,
                GiftCards = cards.Paid,
                GiftCardsInStoreCurrency = cards.PaidInStoreCurrency
            };
        }
    }

    private sealed record BreakdownOrderProjection(
        Guid InvoiceId,
        decimal ShippingCost,
        decimal? ShippingCostInStoreCurrency);

    private sealed record BreakdownRefundProjection(
        Guid Id,
        Guid InvoiceId,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        decimal InvoiceTax,
        decimal InvoiceTotal)
    {
        public decimal GiftCards { get; init; }
        public decimal? GiftCardsInStoreCurrency { get; init; }
    }

    private sealed record BreakdownCompletedReturnProjection(
        Guid Id,
        Guid InvoiceId,
        decimal RefundAmount,
        decimal? RefundAmountInStoreCurrency,
        decimal RestockingFee,
        bool IsStoreCreditWithoutPayment,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        decimal InvoiceTax,
        decimal InvoiceTotal);

    private sealed record BreakdownCostProjection(
        Guid InvoiceId,
        decimal Cost,
        decimal? CostInStoreCurrency,
        int Quantity);

    private sealed record BreakdownPeriodRaw(
        List<BreakdownInvoiceProjection> Invoices,
        List<BreakdownOrderProjection> Orders,
        List<BreakdownRefundProjection> Refunds,
        List<BreakdownCompletedReturnProjection> CompletedReturns,
        List<BreakdownCostProjection> CostLines,
        Dictionary<Guid, bool> StoreShippingPricesIncludeTax,
        bool? DefaultStoreShippingPricesIncludeTax,
        Dictionary<Guid, List<LineItem>> DiscountLinesByInvoice)
    {
        public static BreakdownPeriodRaw Empty { get; } = new([], [], [], [], [], [], null, []);
    }

    private static (DateTime start, DateTime end) NormalizeDateRange(DateTime startDate, DateTime endDate)
    {
        var start = startDate.Date;
        var endDay = endDate.Date;
        if (endDay < start)
        {
            (start, endDay) = (endDay, start);
        }

        var end = endDay < DateTime.MaxValue.Date
            ? endDay.AddDays(1).AddTicks(-1)
            : DateTime.MaxValue;
        return (start, end);
    }

    private static (DateTime comparisonStart, DateTime comparisonEnd)? TryCreatePreviousPeriodRange(
        DateTime start,
        int periodLength)
    {
        if ((start - DateTime.MinValue).TotalDays < periodLength)
        {
            return null;
        }

        return (start.AddDays(-periodLength), start.AddTicks(-1));
    }

    private static (DateTime comparisonStart, DateTime comparisonEnd)? ResolveComparisonRange(
        DateTime start,
        DateTime end,
        AnalyticsQueryParameters parameters)
    {
        switch (parameters.CompareMode)
        {
            case CompareMode.None:
                return null;

            case CompareMode.PreviousYear:
                if (start.Year < 2 || end.Year < 2)
                {
                    return null;
                }
                return (start.AddYears(-1), end.AddYears(-1));

            case CompareMode.Custom when parameters.ComparisonStartDate.HasValue && parameters.ComparisonEndDate.HasValue:
                return NormalizeDateRange(parameters.ComparisonStartDate.Value, parameters.ComparisonEndDate.Value);

            default: // Previous (and Custom fallback when dates missing)
            {
                var periodLength = (end.Date - start.Date).Days + 1;
                return TryCreatePreviousPeriodRange(start, periodLength);
            }
        }
    }

    private static decimal CalculatePercentChange(decimal current, decimal previous)
    {
        if (previous == 0)
            return current > 0 ? 100 : current < 0 ? -100 : 0;

        return Math.Round((current - previous) / Math.Abs(previous) * 100, 1);
    }

    private async Task<HashSet<string>> GetPriorOrderingEmailsAsync(
        MerchelloDbContext db,
        List<string> emails,
        DateTime beforeDate,
        CancellationToken cancellationToken)
    {
        var priorEmails = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (emails.Count == 0)
            return priorEmails;

        var normalizedLower = emails
            .Select(e => e.ToLowerInvariant())
            .Distinct()
            .ToList();

        foreach (var chunk in normalizedLower.Chunk(SqlInClauseChunkSize))
        {
            var chunkList = chunk.ToList();
            var matched = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated < beforeDate)
                .Where(i => i.BillingAddress.Email != null && chunkList.Contains(i.BillingAddress.Email.ToLower()))
                .Select(i => i.BillingAddress.Email!)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var email in matched)
            {
                priorEmails.Add(email.Trim());
            }
        }

        return priorEmails;
    }

    internal static TimeSeriesGranularity ResolveEffectiveGranularity(
        DateTime start,
        DateTime end,
        TimeSeriesGranularity? requested)
    {
        if (!requested.HasValue)
        {
            return TimeSeriesGranularity.Daily;
        }

        var totalDays = (end.Date - start.Date).Days + 1;
        return requested.Value switch
        {
            TimeSeriesGranularity.Auto when totalDays <= 1 => TimeSeriesGranularity.Hourly,
            TimeSeriesGranularity.Auto when totalDays <= 90 => TimeSeriesGranularity.Daily,
            TimeSeriesGranularity.Auto when totalDays <= 365 => TimeSeriesGranularity.Weekly,
            TimeSeriesGranularity.Auto => TimeSeriesGranularity.Monthly,
            TimeSeriesGranularity.Hourly when totalDays > 31 => TimeSeriesGranularity.Daily,
            _ => requested.Value
        };
    }

    internal static DateTime GetTimeBucketKey(DateTime timestamp, TimeSeriesGranularity granularity)
    {
        return granularity switch
        {
            TimeSeriesGranularity.Hourly => new DateTime(timestamp.Year, timestamp.Month, timestamp.Day, timestamp.Hour, 0, 0, DateTimeKind.Utc),
            TimeSeriesGranularity.Weekly => GetMondayOfWeek(timestamp.Date),
            TimeSeriesGranularity.Monthly => new DateTime(timestamp.Year, timestamp.Month, 1, 0, 0, 0, DateTimeKind.Utc),
            _ => new DateTime(timestamp.Year, timestamp.Month, timestamp.Day, 0, 0, 0, DateTimeKind.Utc)
        };
    }

    internal static List<DateTime> GenerateTimeBuckets(DateTime start, DateTime end, TimeSeriesGranularity granularity)
    {
        List<DateTime> buckets = [];
        switch (granularity)
        {
            case TimeSeriesGranularity.Hourly:
            {
                var startHour = new DateTime(start.Year, start.Month, start.Day, 0, 0, 0, DateTimeKind.Utc);
                var endHour = new DateTime(end.Year, end.Month, end.Day, 23, 0, 0, DateTimeKind.Utc);
                for (var dt = startHour; dt <= endHour; dt = dt.AddHours(1))
                {
                    buckets.Add(dt);
                }
                break;
            }
            case TimeSeriesGranularity.Weekly:
            {
                var startWeek = GetMondayOfWeek(start.Date);
                var endWeek = GetMondayOfWeek(end.Date);
                for (var dt = startWeek; dt <= endWeek; dt = dt.AddDays(7))
                {
                    buckets.Add(dt);
                }
                break;
            }
            case TimeSeriesGranularity.Monthly:
            {
                var startMonth = new DateTime(start.Year, start.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                var endMonth = new DateTime(end.Year, end.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                for (var dt = startMonth; dt <= endMonth; dt = dt.AddMonths(1))
                {
                    buckets.Add(dt);
                }
                break;
            }
            default:
            {
                var startDay = new DateTime(start.Year, start.Month, start.Day, 0, 0, 0, DateTimeKind.Utc);
                var endDay = new DateTime(end.Year, end.Month, end.Day, 0, 0, 0, DateTimeKind.Utc);
                for (var dt = startDay; dt <= endDay; dt = dt.AddDays(1))
                {
                    buckets.Add(dt);
                }
                break;
            }
        }

        return buckets;
    }

    private static DateTime GetMondayOfWeek(DateTime date)
    {
        var diff = ((int)date.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        var monday = date.AddDays(-diff);
        return new DateTime(monday.Year, monday.Month, monday.Day, 0, 0, 0, DateTimeKind.Utc);
    }

    private static List<decimal> GetSparklineData(
        List<InvoiceSummary> items,
        List<DateTime> buckets,
        TimeSeriesGranularity granularity,
        Func<InvoiceSummary, decimal> valueSelector)
    {
        var totalsByBucket = items
            .GroupBy(i => GetTimeBucketKey(i.DateCreated, granularity))
            .ToDictionary(g => g.Key, g => g.Sum(valueSelector));

        List<decimal> result = new(buckets.Count);
        foreach (var bucket in buckets)
        {
            result.Add(totalsByBucket.GetValueOrDefault(bucket, 0m));
        }

        return result;
    }

    private static List<decimal> GetReturningCustomerSparkline(
        List<InvoiceSummary> items,
        HashSet<string> priorReturningEmails,
        List<DateTime> buckets,
        TimeSeriesGranularity granularity)
    {
        var emailsByBucket = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Email))
            .GroupBy(i => GetTimeBucketKey(i.DateCreated, granularity))
            .ToDictionary(
                g => g.Key,
                g => g.Select(i => i.Email!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        var seenInPeriod = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<decimal> result = new(buckets.Count);

        foreach (var bucket in buckets)
        {
            if (!emailsByBucket.TryGetValue(bucket, out var bucketEmails) || bucketEmails.Count == 0)
            {
                result.Add(0m);
                continue;
            }

            var returningCount = bucketEmails.Count(e => priorReturningEmails.Contains(e) || seenInPeriod.Contains(e));
            result.Add(Math.Round((decimal)returningCount / bucketEmails.Count * 100, 1));

            foreach (var email in bucketEmails)
            {
                seenInPeriod.Add(email);
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<OrderStatsDto> GetOrderStatsAsync(CancellationToken cancellationToken = default)
    {
        var today = DateTime.UtcNow.Date;
        var tomorrow = today.AddDays(1);
        var now = DateTime.UtcNow;
        var storeCurrencyCode = await GetStoreCurrencyCodeAsync(cancellationToken);

        int ordersToday;
        int itemsOrderedToday;
        int ordersFulfilledToday;
        List<OutstandingCandidateProjection> candidateInvoices;
        Dictionary<Guid, List<Payment>> paymentsByInvoice;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var dbData = await scope.ExecuteWithContextAsync(async db =>
            {
                var todaysInvoiceIds = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= today && i.DateCreated < tomorrow)
                    .Select(i => i.Id)
                    .ToListAsync(cancellationToken);

                var todayCount = todaysInvoiceIds.Count;
                var itemsToday = 0;
                var fulfilledToday = 0;

                if (todaysInvoiceIds.Count > 0)
                {
                    List<(Guid InvoiceId, OrderStatus Status)> todayOrders = [];
                    foreach (var chunk in todaysInvoiceIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var orderBatch = await db.Orders
                            .AsNoTracking()
                            .Where(o => chunkIds.Contains(o.InvoiceId))
                            .Select(o => new { o.InvoiceId, o.Status })
                            .ToListAsync(cancellationToken);

                        todayOrders.AddRange(orderBatch.Select(o => (o.InvoiceId, o.Status)));

                        var chunkItems = await db.LineItems
                            .AsNoTracking()
                            .Where(li => li.Order != null
                                && chunkIds.Contains(li.Order.InvoiceId)
                                && li.LineItemType != LineItemType.Discount
                                && li.LineItemType != LineItemType.PaymentFee)
                            .SumAsync(li => (int?)li.Quantity, cancellationToken) ?? 0;

                        itemsToday += chunkItems;
                    }

                    fulfilledToday = todayOrders
                        .GroupBy(o => o.InvoiceId)
                        .Count(g => g.All(o => o.Status == OrderStatus.Shipped || o.Status == OrderStatus.Completed));
                }

                // Pre-filter candidate unpaid invoices in SQL using double aggregates (SQLite & SQL Server compatible)
                // matching InvoiceBalanceRule.IsSettled / CalculatePaymentStatus semantics (only Captured payments count as paid).
                const double eps = 0.00001;
                var paymentTotalsByInvoice = db.Payments
                    .AsNoTracking()
                    .Where(p => p.PaymentSuccess &&
                                ((p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured) ||
                                 p.PaymentType == PaymentType.Refund ||
                                 p.PaymentType == PaymentType.PartialRefund ||
                                 p.PaymentType == PaymentType.Chargeback))
                    .Select(p => new
                    {
                        p.InvoiceId,
                        PaidAmount = p.PaymentType == PaymentType.Payment ? (double)p.Amount : 0.0,
                        RefundAmount = p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund
                            ? Math.Abs((double)p.Amount)
                            : 0.0,
                        ChargebackAmount = p.PaymentType == PaymentType.Chargeback
                            ? Math.Abs((double)p.Amount)
                            : 0.0,
                        RefundNotOwed = p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund
                            ? (double?)p.AuthorizedAmount ?? 0.0
                            : 0.0,
                        OlderRefunds = (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) && p.AuthorizedAmount == null
                            ? 1
                            : 0
                    })
                    .GroupBy(p => p.InvoiceId)
                    .Select(g => new
                    {
                        InvoiceId = g.Key,
                        TotalPaid = g.Sum(x => x.PaidAmount),
                        TotalRefunded = g.Sum(x => x.RefundAmount),
                        TotalChargedBack = g.Sum(x => x.ChargebackAmount),
                        RefundsNotOwed = g.Sum(x => x.RefundNotOwed),
                        OlderRefunds = g.Sum(x => x.OlderRefunds)
                    });

                var scopedInvoices = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId);

                var candidates = await (
                    from i in scopedInvoices
                    where !i.IsDeleted && !i.IsCancelled && (double)i.Total > eps
                    join pt in paymentTotalsByInvoice on i.Id equals pt.InvoiceId into ptJoin
                    from pt in ptJoin.DefaultIfEmpty()
                    let totalPaid = (double?)pt.TotalPaid ?? 0.0
                    let totalRefunded = (double?)pt.TotalRefunded ?? 0.0
                    let totalChargedBack = (double?)pt.TotalChargedBack ?? 0.0
                    let netPaid = totalPaid - totalRefunded - totalChargedBack
                    let refundsNotOwed = (double?)pt.RefundsNotOwed ?? 0.0
                    let hasOlderRefunds = ((int?)pt.OlderRefunds ?? 0) > 0
                    where (hasOlderRefunds ? totalPaid - totalChargedBack : netPaid + refundsNotOwed) < (double)i.Total - eps &&
                          !(totalRefunded > eps && netPaid <= eps) &&
                          !(totalChargedBack > eps && netPaid <= eps)
                    select new OutstandingCandidateProjection(
                        i.Id,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.DueDate)).ToListAsync(cancellationToken);

                // Load payments only for candidate unpaid invoices (chunked; fully paid/refunded historical invoices are excluded)
                var paymentsMap = new Dictionary<Guid, List<Payment>>();
                if (candidates.Count > 0)
                {
                    var candidateIds = candidates.Select(i => i.Id).ToList();
                    var invoiceLookup = candidates.ToDictionary(i => i.Id);

                    foreach (var chunk in candidateIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var payments = await db.Payments
                            .AsNoTracking()
                            .Where(p => chunkIds.Contains(p.InvoiceId))
                            .ToListAsync(cancellationToken);

                        foreach (var payment in payments)
                        {
                            var inv = invoiceLookup[payment.InvoiceId];
                            if (!payment.AmountInStoreCurrency.HasValue)
                            {
                                var invStoreCurrency = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode)
                                    ? storeCurrencyCode
                                    : inv.StoreCurrencyCode;
                                payment.AmountInStoreCurrency =
                                    !string.Equals(payment.CurrencyCode, invStoreCurrency, StringComparison.OrdinalIgnoreCase) &&
                                    inv.PricingExchangeRate is > 0m
                                        ? currencyService.Round(payment.Amount * inv.PricingExchangeRate.Value, invStoreCurrency)
                                        : payment.Amount;
                            }

                            if (!paymentsMap.TryGetValue(payment.InvoiceId, out var list))
                            {
                                list = [];
                                paymentsMap[payment.InvoiceId] = list;
                            }

                            list.Add(payment);
                        }
                    }
                }

                return (todayCount, itemsToday, fulfilledToday, candidates, paymentsMap);
            });

            scope.Complete();
            (ordersToday, itemsOrderedToday, ordersFulfilledToday, candidateInvoices, paymentsByInvoice) = dbData;
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            candidateInvoices.Select(i => i.StoreCurrencyCode),
            storeCurrencyCode,
            cancellationToken);

        decimal totalOutstanding = 0;
        int outstandingCount = 0;
        int overdueCount = 0;

        foreach (var invoice in candidateInvoices)
        {
            var invoiceStoreCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
                ? storeCurrencyCode
                : invoice.StoreCurrencyCode;

            var storeInvoiceTotal = ResolveInvoiceStoreAmount(
                invoice.CurrencyCode,
                invoiceStoreCurrency,
                invoice.PricingExchangeRate,
                invoice.TotalInStoreCurrency,
                invoice.Total);

            var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = paymentsByInvoice.GetValueOrDefault(invoice.Id) ?? [],
                InvoiceTotal = invoice.Total,
                CurrencyCode = invoice.CurrencyCode,
                InvoiceTotalInStoreCurrency = storeInvoiceTotal,
                StoreCurrencyCode = invoiceStoreCurrency
            });

            if (InvoiceBalanceRule.IsSettled(paymentStatus))
            {
                continue;
            }

            if (!storeInvoiceTotal.HasValue)
            {
                // Foreign-currency invoice without a locked rate or store-currency amounts: never count it 1:1.
                fx.RecordSkipped(invoice.CurrencyCode, invoiceStoreCurrency, paymentStatus.BalanceDue);
                continue;
            }

            decimal balanceDueInInvoiceStoreCurrency;
            if (paymentStatus.BalanceDueInStoreCurrency.HasValue)
            {
                balanceDueInInvoiceStoreCurrency = paymentStatus.BalanceDueInStoreCurrency.Value;
            }
            else if (!string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase) &&
                     invoice.PricingExchangeRate is > 0m)
            {
                balanceDueInInvoiceStoreCurrency = currencyService.Round(
                    paymentStatus.BalanceDue * invoice.PricingExchangeRate.Value,
                    invoiceStoreCurrency);
            }
            else if (!string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase) &&
                     invoice.TotalInStoreCurrency.HasValue &&
                     invoice.Total > 0m)
            {
                balanceDueInInvoiceStoreCurrency = currencyService.Round(
                    paymentStatus.BalanceDue * (invoice.TotalInStoreCurrency.Value / invoice.Total),
                    invoiceStoreCurrency);
            }
            else
            {
                balanceDueInInvoiceStoreCurrency = paymentStatus.BalanceDue;
            }

            var balanceInReportingCurrency = fx.Convert(balanceDueInInvoiceStoreCurrency, invoiceStoreCurrency);
            if (!balanceInReportingCurrency.HasValue)
            {
                fx.RecordSkipped(invoiceStoreCurrency, storeCurrencyCode, balanceDueInInvoiceStoreCurrency);
                continue;
            }

            if (balanceInReportingCurrency.Value <= 0m)
            {
                continue;
            }

            totalOutstanding += balanceInReportingCurrency.Value;
            outstandingCount++;

            if (invoice.DueDate.HasValue && invoice.DueDate.Value < now)
            {
                overdueCount++;
            }
        }

        fx.LogSkipped(logger, "Order stats");

        return new OrderStatsDto
        {
            OrdersToday = ordersToday,
            ItemsOrderedToday = itemsOrderedToday,
            OrdersFulfilledToday = ordersFulfilledToday,
            TotalOutstandingValue = totalOutstanding,
            OutstandingInvoiceCount = outstandingCount,
            OverdueInvoiceCount = overdueCount,
            CurrencyCode = storeCurrencyCode
        };
    }

    /// <inheritdoc />
    public async Task<DashboardStatsDto> GetDashboardStatsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var thisMonthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var lastMonthStart = thisMonthStart.AddMonths(-1);
        var lastMonthEnd = thisMonthStart;
        var storeCurrencyCode = await GetStoreCurrencyCodeAsync(cancellationToken);

        List<DashboardInvoiceProjection> thisMonthInvoices;
        List<DashboardInvoiceProjection> lastMonthInvoices;
        int productCount;
        int customerCount;
        int newCustomersThisMonth;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            var dbData = await scope.ExecuteWithContextAsync(async db =>
            {
                var thisMonth = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= thisMonthStart)
                    .Select(i => new DashboardInvoiceProjection(
                        i.Id,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.BillingAddress.Email))
                    .ToListAsync(cancellationToken);
                var giftCards = await LoadSoldGiftCardsAsync(db, lastMonthStart, DateTime.MaxValue, cancellationToken);
                thisMonth = thisMonth.ConvertAll(i => i.Without(giftCards));

                var lastMonth = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= lastMonthStart && i.DateCreated < lastMonthEnd)
                    .Select(i => new DashboardInvoiceProjection(
                        i.Id,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        null))
                    .ToListAsync(cancellationToken);
                lastMonth = lastMonth.ConvertAll(i => i.Without(giftCards));

                // Product count (scoped to assigned store catalog allow-list for both single-store and restricted All-Stores scope)
                int prodCount;
                if (storeContext != null &&
                    !storeContext.IsAllStoresScope &&
                    storeContext.CurrentStoreId is Guid activeStoreId &&
                    activeStoreId != Guid.Empty)
                {
                    var restrictCatalog = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.Id == activeStoreId)
                        .Select(s => s.RestrictCatalogToAssignedProducts)
                        .FirstOrDefaultAsync(cancellationToken);

                    prodCount = restrictCatalog
                        ? await db.MerchelloStoreProducts
                            .AsNoTracking()
                            .Where(sp => sp.StoreId == activeStoreId && db.RootProducts.Any(rp => rp.Id == sp.ProductRootId))
                            .CountAsync(cancellationToken)
                        : await db.RootProducts.AsNoTracking().CountAsync(cancellationToken);
                }
                else if (storeContext?.GetScopeFilter() is { IsAllStores: true, AllowedStoreIds: { } allowedStoreIds })
                {
                    if (allowedStoreIds.Count == 0)
                    {
                        prodCount = 0;
                    }
                    else
                    {
                        var allowedIdList = allowedStoreIds.ToList();
                        var allowedStores = await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => allowedIdList.Contains(s.Id))
                            .Select(s => new { s.Id, s.RestrictCatalogToAssignedProducts })
                            .ToListAsync(cancellationToken);

                        if (allowedStores.Count == 0)
                        {
                            prodCount = 0;
                        }
                        else if (allowedStores.Any(s => !s.RestrictCatalogToAssignedProducts))
                        {
                            prodCount = await db.RootProducts.AsNoTracking().CountAsync(cancellationToken);
                        }
                        else
                        {
                            var restrictedStoreIds = allowedStores.Select(s => s.Id).ToList();
                            prodCount = await db.MerchelloStoreProducts
                                .AsNoTracking()
                                .Where(sp => restrictedStoreIds.Contains(sp.StoreId) && db.RootProducts.Any(rp => rp.Id == sp.ProductRootId))
                                .Select(sp => sp.ProductRootId)
                                .Distinct()
                                .CountAsync(cancellationToken);
                        }
                    }
                }
                else
                {
                    prodCount = await db.RootProducts.AsNoTracking().CountAsync(cancellationToken);
                }

                // Customer count (unique billing emails, case-insensitive)
                var rawAllEmails = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.BillingAddress.Email != null)
                    .Select(i => i.BillingAddress.Email!)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                var totalCustomers = rawAllEmails
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Count();

                // New customers this month (O(1) case-insensitive HashSet lookup)
                var rawEmailsBeforeThisMonth = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated < thisMonthStart && i.BillingAddress.Email != null)
                    .Select(i => i.BillingAddress.Email!)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                var emailsBeforeThisMonth = new HashSet<string>(
                    rawEmailsBeforeThisMonth.Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()),
                    StringComparer.OrdinalIgnoreCase);

                var emailsThisMonth = thisMonth
                    .Where(i => !string.IsNullOrWhiteSpace(i.Email))
                    .Select(i => i.Email!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var newCustThisMonth = emailsThisMonth.Count(e => !emailsBeforeThisMonth.Contains(e));

                return (thisMonth, lastMonth, prodCount, totalCustomers, newCustThisMonth);
            });

            scope.Complete();
            (thisMonthInvoices, lastMonthInvoices, productCount, customerCount, newCustomersThisMonth) = dbData;
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            thisMonthInvoices.Select(i => i.StoreCurrencyCode)
                .Concat(lastMonthInvoices.Select(i => i.StoreCurrencyCode)),
            storeCurrencyCode,
            cancellationToken);

        // Orders stats
        var ordersThisMonth = thisMonthInvoices.Count;
        var ordersLastMonth = lastMonthInvoices.Count;
        var ordersChangePercent = ordersLastMonth > 0
            ? Math.Round(((decimal)(ordersThisMonth - ordersLastMonth) / ordersLastMonth) * 100, 1)
            : (ordersThisMonth > 0 ? 100m : 0m);

        // Revenue stats (converted to reporting storeCurrencyCode; unconvertible amounts are excluded, never 1:1)
        var revenueThisMonth = thisMonthInvoices.Sum(i => ResolveReportingAmount(
            i.CurrencyCode,
            i.StoreCurrencyCode,
            i.PricingExchangeRate,
            i.TotalInStoreCurrency,
            i.Total,
            fx) ?? 0m);
        var revenueLastMonth = lastMonthInvoices.Sum(i => ResolveReportingAmount(
            i.CurrencyCode,
            i.StoreCurrencyCode,
            i.PricingExchangeRate,
            i.TotalInStoreCurrency,
            i.Total,
            fx) ?? 0m);
        var revenueChangePercent = revenueLastMonth > 0
            ? Math.Round(((revenueThisMonth - revenueLastMonth) / revenueLastMonth) * 100, 1)
            : (revenueThisMonth > 0 ? 100m : 0m);
        fx.LogSkipped(logger, "Dashboard stats");

        return new DashboardStatsDto
        {
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol,
            OrdersThisMonth = ordersThisMonth,
            OrdersChangePercent = ordersChangePercent,
            RevenueThisMonth = revenueThisMonth,
            RevenueChangePercent = revenueChangePercent,
            ProductCount = productCount,
            ProductCountChange = 0,
            CustomerCount = customerCount,
            CustomerCountChange = newCustomersThisMonth
        };
    }

    private sealed record OutstandingCandidateProjection(
        Guid Id,
        decimal Total,
        decimal? TotalInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        DateTime? DueDate);

    private sealed record DashboardInvoiceProjection(
        Guid Id,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Total,
        decimal? TotalInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        string? Email)
    {
        public DashboardInvoiceProjection Without(SoldGiftCards giftCards)
        {
            var cards = giftCards.Get(Id, SubTotal, SubTotalInStoreCurrency, StoreCurrencyCode);
            return this with { Total = Total - cards.Paid, TotalInStoreCurrency = TotalInStoreCurrency - cards.PaidInStoreCurrency };
        }
    }

    /// <summary>
    /// The largest number of orders in one export.
    /// </summary>
    internal int MaxOrdersExportRows { get; init; } = 50_000;

    /// <inheritdoc />
    public async Task<List<OrderExportItemDto>> GetOrdersForExportAsync(
        DateTime fromDate,
        DateTime toDate,
        CancellationToken cancellationToken = default)
    {
        var (start, toDateEndOfDay) = NormalizeDateRange(fromDate, toDate);

        using var scope = efCoreScopeProvider.CreateScope();
        var exportItems = await scope.ExecuteWithContextAsync(async db =>
        {
            // Project only scalar invoice columns required for export (skip Notes, ExtendedData, LineItems, Shipments)
            var invoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted
                    && !i.IsCancelled
                    && i.DateCreated >= start
                    && i.DateCreated <= toDateEndOfDay)
                .OrderBy(i => i.DateCreated)
                .Take(MaxOrdersExportRows + 1)
                .Select(i => new
                {
                    i.Id,
                    i.InvoiceNumber,
                    i.DateCreated,
                    BillingName = i.BillingAddress.Name,
                    i.PricesIncludeTax,
                    i.SubTotal,
                    i.Discount,
                    i.AdjustedSubTotal,
                    i.PaymentFee,
                    i.Tax,
                    i.Total,
                    i.CurrencyCode,
                    i.StoreCurrencyCode,
                    i.PricingExchangeRate,
                    i.SubTotalInStoreCurrency,
                    i.DiscountInStoreCurrency,
                    i.PaymentFeeInStoreCurrency,
                    i.TaxInStoreCurrency,
                    i.TotalInStoreCurrency
                })
                .ToListAsync(cancellationToken);

            if (invoices.Count == 0)
            {
                return [];
            }

            if (invoices.Count > MaxOrdersExportRows)
            {
                throw new OrderExportTooLargeException(MaxOrdersExportRows);
            }

            var invoiceIds = invoices.Select(i => i.Id).ToList();
            var ordersByInvoice = new Dictionary<Guid, List<(decimal ShippingCost, decimal? ShippingCostInStoreCurrency)>>();
            var paymentsByInvoice = new Dictionary<Guid, List<Payment>>();
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var chunkOrders = await db.Orders
                    .AsNoTracking()
                    .Where(o => chunkIds.Contains(o.InvoiceId))
                    .Select(o => new
                    {
                        o.InvoiceId,
                        o.ShippingCost,
                        o.ShippingCostInStoreCurrency
                    })
                    .ToListAsync(cancellationToken);

                foreach (var order in chunkOrders)
                {
                    if (!ordersByInvoice.TryGetValue(order.InvoiceId, out var orderList))
                    {
                        orderList = [];
                        ordersByInvoice[order.InvoiceId] = orderList;
                    }

                    orderList.Add((order.ShippingCost, order.ShippingCostInStoreCurrency));
                }

                var payments = await db.Payments
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.InvoiceId) && p.PaymentSuccess)
                    .ToListAsync(cancellationToken);

                foreach (var payment in payments)
                {
                    if (!paymentsByInvoice.TryGetValue(payment.InvoiceId, out var list))
                    {
                        list = [];
                        paymentsByInvoice[payment.InvoiceId] = list;
                    }

                    list.Add(payment);
                }
            }

            // The amounts to show can only be found from the lines when tax was taken out of the prices, for example for an
            // exempt buyer, or when the delivery is priced on another basis than the products
            var shownByInvoice = new Dictionary<Guid, (ShownLinePrices Prices, ShownInvoiceCharges Charges)>();
            foreach (var chunk in invoices
                .Where(i => (i.PricesIncludeTax && i.AdjustedSubTotal != i.SubTotal - i.Discount) ||
                            i.Total != i.SubTotal - i.Discount + (i.PaymentFee ?? 0m) + (i.PricesIncludeTax ? 0m : i.Tax) +
                            (ordersByInvoice.GetValueOrDefault(i.Id)?.Sum(o => o.ShippingCost) ?? 0m))
                .Select(i => i.Id)
                .Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
                var chunkInvoices = await db.Invoices
                    .AsNoTracking()
                    .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                    .AsSplitQuery()
                    .Where(i => chunkIds.Contains(i.Id))
                    .ToListAsync(cancellationToken);
                foreach (var chunkInvoice in chunkInvoices)
                {
                    var prices = ShownLinePrices.For(chunkInvoice, currencyService);
                    shownByInvoice[chunkInvoice.Id] = (prices, ShownInvoiceCharges.For(chunkInvoice, prices, currencyService));
                }
            }

            List<OrderExportItemDto> result = new(invoices.Count);

            foreach (var invoice in invoices)
            {
                var payments = paymentsByInvoice.TryGetValue(invoice.Id, out var invoicePayments)
                    ? invoicePayments
                    : [];
                var paymentDetails = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = payments,
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode
                });

                var invoiceOrders = ordersByInvoice.TryGetValue(invoice.Id, out var orderList)
                    ? orderList
                    : null;
                var shippingTotal = invoiceOrders?.Sum(o => o.ShippingCost) ?? 0m;
                var isMultiCurrency = !string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
                                      !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
                                      !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase);
                var orderShippingInStoreCurrency = isMultiCurrency
                    ? invoiceOrders?.Select(o => ResolveInvoiceStoreAmount(
                        invoice.CurrencyCode,
                        invoice.StoreCurrencyCode,
                        invoice.PricingExchangeRate,
                        o.ShippingCostInStoreCurrency,
                        o.ShippingCost)).ToList() ?? []
                    : null;

                // Unknown (null) rather than a 1:1 figure when an order's shipping has no store-currency amount.
                decimal? shippingTotalInStoreCurrency = orderShippingInStoreCurrency == null ||
                                                        orderShippingInStoreCurrency.Any(amount => !amount.HasValue)
                    ? null
                    : orderShippingInStoreCurrency.Sum(amount => amount!.Value);

                var (shownPrices, shownCharges) = shownByInvoice.GetValueOrDefault(invoice.Id);
                var subTotal = shownPrices?.SubTotal ?? invoice.SubTotal;
                var discount = shownPrices?.Discount ?? invoice.Discount;
                var shipping = shownCharges?.Shipping ?? shippingTotal;
                var paymentFee = shownCharges?.PaymentFee ?? invoice.PaymentFee ?? 0m;
                var adjustmentsAfterTax = shownCharges?.AdjustmentsAfterTax ?? 0m;
                decimal? ToStoreCurrency(decimal shown, decimal stored, decimal? storedInStoreCurrency) => shown == stored
                    ? storedInStoreCurrency
                    : ResolveInvoiceStoreAmount(invoice.CurrencyCode, invoice.StoreCurrencyCode, invoice.PricingExchangeRate, null, shown);

                result.Add(new OrderExportItemDto
                {
                    InvoiceNumber = invoice.InvoiceNumber,
                    InvoiceDate = invoice.DateCreated,
                    PaymentStatus = paymentDetails.StatusDisplay,
                    BillingName = invoice.BillingName ?? string.Empty,
                    PricesIncludeTax = invoice.PricesIncludeTax,
                    SubTotal = subTotal,
                    Discount = discount,
                    PaymentFee = paymentFee,
                    Tax = invoice.Tax,
                    Shipping = shipping,
                    AdjustmentsAfterTax = adjustmentsAfterTax,
                    Total = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode,
                    SubTotalInStoreCurrency = ToStoreCurrency(subTotal, invoice.SubTotal, invoice.SubTotalInStoreCurrency),
                    DiscountInStoreCurrency = ToStoreCurrency(discount, invoice.Discount, invoice.DiscountInStoreCurrency),
                    PaymentFeeInStoreCurrency = ToStoreCurrency(paymentFee, invoice.PaymentFee ?? 0m, invoice.PaymentFeeInStoreCurrency),
                    TaxInStoreCurrency = invoice.TaxInStoreCurrency,
                    ShippingInStoreCurrency = ToStoreCurrency(shipping, shippingTotal, shippingTotalInStoreCurrency),
                    AdjustmentsAfterTaxInStoreCurrency = ToStoreCurrency(adjustmentsAfterTax, 0m, null),
                    TotalInStoreCurrency = invoice.TotalInStoreCurrency
                });
            }

            return result;
        });
        scope.Complete();

        return exportItems;
    }

    /// <summary>
    /// Resolves an invoice amount in the invoice's store currency: the locked <c>*InStoreCurrency</c> value, the
    /// presentment amount when the invoice was charged in the store currency, or presentment x locked
    /// <c>PricingExchangeRate</c>. Returns <c>null</c> when none applies (never assumes 1:1 across currencies).
    /// </summary>
    private decimal? ResolveInvoiceStoreAmount(
        string? currencyCode,
        string? storeCurrencyCode,
        decimal? pricingExchangeRate,
        decimal? storedInStoreCurrency,
        decimal presentmentAmount)
    {
        if (storedInStoreCurrency.HasValue)
        {
            return storedInStoreCurrency.Value;
        }

        if (string.IsNullOrWhiteSpace(currencyCode) ||
            string.IsNullOrWhiteSpace(storeCurrencyCode) ||
            string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return presentmentAmount;
        }

        return pricingExchangeRate is > 0m
            ? currencyService.Round(presentmentAmount * pricingExchangeRate.Value, storeCurrencyCode)
            : null;
    }

    /// <summary>
    /// Resolves an invoice amount in the reporting currency, or <c>null</c> when it cannot be converted. Unless
    /// <paramref name="recordSkipped"/> is false the excluded amount is tallied on <paramref name="fx"/> for the
    /// report's warning.
    /// </summary>
    private decimal? ResolveReportingAmount(
        string? currencyCode,
        string? invoiceStoreCurrencyCode,
        decimal? pricingExchangeRate,
        decimal? storedInStoreCurrency,
        decimal presentmentAmount,
        ReportingCurrencyConverter fx,
        bool recordSkipped = true)
    {
        var effectiveInvoiceStoreCurrency = string.IsNullOrWhiteSpace(invoiceStoreCurrencyCode)
            ? fx.ReportingCurrencyCode
            : invoiceStoreCurrencyCode;
        var amountInInvoiceStoreCurrency = ResolveInvoiceStoreAmount(
            currencyCode,
            effectiveInvoiceStoreCurrency,
            pricingExchangeRate,
            storedInStoreCurrency,
            presentmentAmount);
        if (!amountInInvoiceStoreCurrency.HasValue)
        {
            if (recordSkipped)
            {
                fx.RecordSkipped(currencyCode, effectiveInvoiceStoreCurrency, presentmentAmount);
            }

            return null;
        }

        var converted = fx.Convert(amountInInvoiceStoreCurrency.Value, effectiveInvoiceStoreCurrency);
        if (!converted.HasValue && recordSkipped)
        {
            fx.RecordSkipped(effectiveInvoiceStoreCurrency, fx.ReportingCurrencyCode, amountInInvoiceStoreCurrency.Value);
        }

        return converted;
    }

    /// <summary>
    /// Tallies an invoice excluded from a report as a whole, against the conversion step that is missing.
    /// </summary>
    private void RecordUnconvertibleInvoice(
        ReportingCurrencyConverter fx,
        string? currencyCode,
        string invoiceStoreCurrency,
        decimal? pricingExchangeRate,
        decimal? totalInStoreCurrency,
        decimal total)
    {
        var storeTotal = ResolveInvoiceStoreAmount(currencyCode, invoiceStoreCurrency, pricingExchangeRate, totalInStoreCurrency, total);
        if (storeTotal.HasValue)
        {
            fx.RecordSkipped(invoiceStoreCurrency, fx.ReportingCurrencyCode, storeTotal.Value);
        }
        else
        {
            fx.RecordSkipped(currencyCode, invoiceStoreCurrency, total);
        }
    }

    private Task<ReportingCurrencyConverter> BuildReportingCurrencyConverterAsync(
        IEnumerable<string?> sourceCurrencies,
        string reportingCurrencyCode,
        CancellationToken cancellationToken)
        => ReportingCurrencyConverter.CreateAsync(
            exchangeRateCache,
            currencyService,
            sourceCurrencies,
            reportingCurrencyCode,
            cancellationToken);

    private static bool TryReadExtendedDecimal(
        Dictionary<string, object>? extendedData,
        string key,
        out decimal value)
    {
        value = 0m;
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw))
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is decimal d)
        {
            value = d;
            return true;
        }

        if (unwrapped is double dbl)
        {
            value = (decimal)dbl;
            return true;
        }

        if (unwrapped is int i)
        {
            value = i;
            return true;
        }

        return decimal.TryParse(
            unwrapped?.ToString(),
            NumberStyles.Any,
            CultureInfo.InvariantCulture,
            out value);
    }
}
