using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Models;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reporting.Services;

public class ReportingService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IPaymentService paymentService,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null) : IReportingService
{
    private const int SqlInClauseChunkSize = 500;
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private async Task<string> GetStoreCurrencyCodeAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings.StoreCurrencyCode;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello.StoreCurrencyCode;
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

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Current period invoices (exclude deleted and cancelled)
            var currentInvoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                .Select(i => new InvoiceSummary(i.Id, i.SubTotalInStoreCurrency ?? i.SubTotal, i.DateCreated, i.BillingAddress.Email))
                .ToListAsync(cancellationToken);

            // Calculate current metrics
            var grossSales = currentInvoices.Sum(i => i.SubTotal);
            var totalOrders = currentInvoices.Count;
            var currentOrdersFulfilled = await db.Orders
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                    && o.CompletedDate >= start && o.CompletedDate <= end
                    && o.Status == OrderStatus.Completed)
                .CountAsync(cancellationToken);

            // Identify returning customers in current period (ordered prior to start)
            var currentEmails = currentInvoices
                .Select(i => i.Email)
                .Where(e => !string.IsNullOrWhiteSpace(e))
                .Select(e => e!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var priorReturningEmails = await GetPriorOrderingEmailsAsync(db, currentEmails, start, cancellationToken);
            var returningRate = currentEmails.Count > 0
                ? Math.Round((decimal)priorReturningEmails.Count / currentEmails.Count * 100, 1)
                : 0m;

            // Comparison metrics (only when comparison is enabled)
            decimal grossSalesChange = 0;
            decimal totalOrdersChange = 0;
            decimal ordersFulfilledChange = 0;
            decimal returningRateChange = 0;

            if (comparisonRange is { } comp)
            {
                var comparisonInvoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= comp.comparisonStart && i.DateCreated <= comp.comparisonEnd)
                    .Select(i => new InvoiceSummary(i.Id, i.SubTotalInStoreCurrency ?? i.SubTotal, i.DateCreated, i.BillingAddress.Email))
                    .ToListAsync(cancellationToken);

                var comparisonOrdersFulfilled = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                    .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                        && o.CompletedDate >= comp.comparisonStart && o.CompletedDate <= comp.comparisonEnd
                        && o.Status == OrderStatus.Completed)
                    .CountAsync(cancellationToken);

                var comparisonGrossSales = comparisonInvoices.Sum(i => i.SubTotal);
                var comparisonTotalOrders = comparisonInvoices.Count;

                var comparisonEmails = comparisonInvoices
                    .Select(i => i.Email)
                    .Where(e => !string.IsNullOrWhiteSpace(e))
                    .Select(e => e!.Trim())
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var comparisonPriorEmails = await GetPriorOrderingEmailsAsync(db, comparisonEmails, comp.comparisonStart, cancellationToken);
                var comparisonReturningRate = comparisonEmails.Count > 0
                    ? Math.Round((decimal)comparisonPriorEmails.Count / comparisonEmails.Count * 100, 1)
                    : 0m;

                grossSalesChange = CalculatePercentChange(grossSales, comparisonGrossSales);
                totalOrdersChange = CalculatePercentChange(totalOrders, comparisonTotalOrders);
                ordersFulfilledChange = CalculatePercentChange(currentOrdersFulfilled, comparisonOrdersFulfilled);
                returningRateChange = CalculatePercentChange(returningRate, comparisonReturningRate);
            }

            // Sparkline data - daily values for the period
            var grossSalesSparkline = GetDailySparklineData(currentInvoices, start, end, i => i.SubTotal);
            var totalOrdersSparkline = GetDailySparklineData(currentInvoices, start, end, _ => 1m);

            // Orders fulfilled sparkline - fetch raw data and group in memory (SQLite compatibility)
            var fulfilledOrders = await db.Orders
                .AsNoTracking()
                .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                    && o.CompletedDate >= start && o.CompletedDate <= end
                    && o.Status == OrderStatus.Completed)
                .Select(o => o.CompletedDate!.Value.Date)
                .ToListAsync(cancellationToken);

            var fulfilledByDay = fulfilledOrders
                .GroupBy(d => d)
                .ToDictionary(g => g.Key, g => g.Count());

            List<decimal> ordersFulfilledSparkline = [];
            for (var date = start; date <= end; date = date.AddDays(1))
            {
                var count = fulfilledByDay.GetValueOrDefault(date, 0);
                ordersFulfilledSparkline.Add(count);
            }

            // Daily returning customer rate sparkline (real data)
            var returningCustomerSparkline = GetDailyReturningCustomerSparkline(
                currentInvoices,
                priorReturningEmails,
                start,
                end);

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
        });

        scope.Complete();
        return result;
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
            start, end, comparisonRange, isAverage: false, cancellationToken);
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
            start, end, comparisonRange, isAverage: true, cancellationToken);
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

        return await GetInvoiceTimeSeriesWithTotalsInternalAsync(
            start, end, comparisonRange, isAverage: false, cancellationToken);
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

        return await GetInvoiceTimeSeriesWithTotalsInternalAsync(
            start, end, comparisonRange, isAverage: true, cancellationToken);
    }

    private async Task<TimeSeriesResultDto> GetInvoiceTimeSeriesWithTotalsInternalAsync(
        DateTime start,
        DateTime end,
        (DateTime comparisonStart, DateTime comparisonEnd)? comparisonRange,
        bool isAverage,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Fetch raw data first (SQLite doesn't support GroupBy + decimal aggregate in SQL)
            var currentInvoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                .Select(i => new { i.DateCreated, Total = i.TotalInStoreCurrency ?? i.Total })
                .ToListAsync(cancellationToken);

            var currentData = currentInvoices
                .GroupBy(i => i.DateCreated.Date)
                .ToDictionary(
                    g => g.Key,
                    g => isAverage ? g.Average(i => i.Total) : g.Sum(i => i.Total));

            var periodSum = currentInvoices.Sum(i => i.Total);
            var periodTotal = isAverage
                ? (currentInvoices.Count > 0 ? periodSum / currentInvoices.Count : 0m)
                : periodSum;

            Dictionary<DateTime, decimal>? comparisonData = null;
            decimal comparisonTotal = 0m;
            if (comparisonRange is { } comp)
            {
                var comparisonInvoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= comp.comparisonStart && i.DateCreated <= comp.comparisonEnd)
                    .Select(i => new { i.DateCreated, Total = i.TotalInStoreCurrency ?? i.Total })
                    .ToListAsync(cancellationToken);

                comparisonData = comparisonInvoices
                    .GroupBy(i => i.DateCreated.Date)
                    .ToDictionary(
                        g => g.Key,
                        g => isAverage ? g.Average(i => i.Total) : g.Sum(i => i.Total));

                var compSum = comparisonInvoices.Sum(i => i.Total);
                comparisonTotal = isAverage
                    ? (comparisonInvoices.Count > 0 ? compSum / comparisonInvoices.Count : 0m)
                    : compSum;
            }

            List<TimeSeriesDataPointDto> dataPoints = [];
            var dayIndex = 0;

            for (var date = start; date <= end; date = date.AddDays(1))
            {
                var currentValue = currentData.GetValueOrDefault(date, 0);
                decimal? comparisonValue = null;

                if (comparisonRange is { } cr && comparisonData != null)
                {
                    var comparisonDate = cr.comparisonStart.AddDays(dayIndex);
                    comparisonValue = comparisonData.TryGetValue(comparisonDate, out var val) ? val : null;
                }

                dataPoints.Add(new TimeSeriesDataPointDto(date, currentValue, comparisonValue));
                dayIndex++;
            }

            var hasComparison = dataPoints.Any(d => d.ComparisonValue.HasValue);
            decimal? percentChange = hasComparison
                ? CalculatePercentChange(periodTotal, comparisonTotal)
                : null;

            return new TimeSeriesResultDto(
                DataPoints: dataPoints,
                PeriodTotal: periodTotal,
                ComparisonTotal: hasComparison ? comparisonTotal : null,
                PercentChange: percentChange
            );
        });

        scope.Complete();
        return result;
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

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Current period data via minimal scalar column projections (no entity-graph includes)
            var currentBreakdown = await CalculateBreakdownForPeriodAsync(db, start, end, cancellationToken);

            // Comparison period data (only when comparison is enabled)
            BreakdownData comparisonBreakdown;
            if (comparisonRange is { } comp)
            {
                comparisonBreakdown = await CalculateBreakdownForPeriodAsync(
                    db,
                    comp.comparisonStart,
                    comp.comparisonEnd,
                    cancellationToken);
            }
            else
            {
                comparisonBreakdown = BreakdownData.Empty;
            }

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
            );
        });

        scope.Complete();
        return result;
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

    private async Task<BreakdownData> CalculateBreakdownForPeriodAsync(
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
                i.CurrencyCode,
                i.StoreCurrencyCode,
                i.PricingExchangeRate))
            .ToListAsync(cancellationToken);

        if (invoices.Count == 0)
        {
            return BreakdownData.Empty;
        }

        var invoiceLookup = invoices.ToDictionary(i => i.Id);

        var grossSales = invoices.Sum(i => ResolveInvoiceStoreAmount(
            i.CurrencyCode, i.StoreCurrencyCode, i.PricingExchangeRate, i.SubTotalInStoreCurrency, i.SubTotal));
        var discounts = invoices.Sum(i => ResolveInvoiceStoreAmount(
            i.CurrencyCode, i.StoreCurrencyCode, i.PricingExchangeRate, i.DiscountInStoreCurrency, i.Discount));
        var taxes = invoices.Sum(i => ResolveInvoiceStoreAmount(
            i.CurrencyCode, i.StoreCurrencyCode, i.PricingExchangeRate, i.TaxInStoreCurrency, i.Tax));

        // Calculate shipping from Order.ShippingCost using minimal scalar columns
        var orders = await db.Orders
            .AsNoTracking()
            .Where(o => o.Invoice != null &&
                        !o.Invoice.IsDeleted &&
                        !o.Invoice.IsCancelled &&
                        o.Invoice.DateCreated >= start &&
                        o.Invoice.DateCreated <= end)
            .Select(o => new
            {
                o.InvoiceId,
                o.ShippingCost,
                o.ShippingCostInStoreCurrency
            })
            .ToListAsync(cancellationToken);

        decimal shippingCharges = 0m;
        foreach (var order in orders)
        {
            if (invoiceLookup.TryGetValue(order.InvoiceId, out var inv))
            {
                shippingCharges += ResolveInvoiceStoreAmount(
                    inv.CurrencyCode, inv.StoreCurrencyCode, inv.PricingExchangeRate,
                    order.ShippingCostInStoreCurrency, order.ShippingCost);
            }
        }

        // Calculate returns (successful refunds are stored as negative amounts)
        var refundPayments = await db.Payments
            .AsNoTracking()
            .Where(p => p.PaymentSuccess &&
                        (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund) &&
                        !p.Invoice.IsDeleted &&
                        !p.Invoice.IsCancelled &&
                        p.Invoice.DateCreated >= start &&
                        p.Invoice.DateCreated <= end)
            .Select(p => new
            {
                p.InvoiceId,
                p.Amount,
                p.AmountInStoreCurrency
            })
            .ToListAsync(cancellationToken);

        decimal returns = 0m;
        foreach (var refund in refundPayments)
        {
            if (invoiceLookup.TryGetValue(refund.InvoiceId, out var inv))
            {
                returns += Math.Abs(ResolveInvoiceStoreAmount(
                    inv.CurrencyCode, inv.StoreCurrencyCode, inv.PricingExchangeRate,
                    refund.AmountInStoreCurrency, refund.Amount));
            }
        }

        // Return fees are typically 0 unless you have a specific return fee model
        var returnFees = 0m;

        var netSales = grossSales - discounts - returns;
        var totalSales = netSales + shippingCharges + taxes - returnFees;

        // Calculate cost of goods from order line items (Product, Addon, and Custom types)
        var costLines = await db.LineItems
            .AsNoTracking()
            .Where(li => (li.LineItemType == LineItemType.Product ||
                          li.LineItemType == LineItemType.Addon ||
                          li.LineItemType == LineItemType.Custom) &&
                         li.Order != null &&
                         li.Order.Invoice != null &&
                         !li.Order.Invoice.IsDeleted &&
                         !li.Order.Invoice.IsCancelled &&
                         li.Order.Invoice.DateCreated >= start &&
                         li.Order.Invoice.DateCreated <= end)
            .Select(li => new
            {
                InvoiceId = li.Order!.InvoiceId,
                li.Cost,
                li.CostInStoreCurrency,
                li.Quantity
            })
            .ToListAsync(cancellationToken);

        decimal totalCost = 0m;
        foreach (var line in costLines)
        {
            if (invoiceLookup.TryGetValue(line.InvoiceId, out var inv))
            {
                totalCost += ResolveInvoiceStoreAmount(
                    inv.CurrencyCode, inv.StoreCurrencyCode, inv.PricingExchangeRate,
                    line.CostInStoreCurrency, line.Cost) * line.Quantity;
            }
        }

        var grossProfit = netSales - totalCost;
        var grossProfitMargin = netSales > 0 ? Math.Round(grossProfit / netSales * 100, 2) : 0;

        return new BreakdownData(
            grossSales,
            discounts,
            returns,
            netSales,
            shippingCharges,
            returnFees,
            taxes,
            totalSales,
            totalCost,
            grossProfit,
            grossProfitMargin);
    }

    private sealed record BreakdownInvoiceProjection(
        Guid Id,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Discount,
        decimal? DiscountInStoreCurrency,
        decimal Tax,
        decimal? TaxInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate);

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
            return current > 0 ? 100 : 0;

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

    private static List<decimal> GetDailySparklineData(
        List<InvoiceSummary> items,
        DateTime start,
        DateTime end,
        Func<InvoiceSummary, decimal> valueSelector)
    {
        var totalsByDay = items
            .GroupBy(i => i.DateCreated.Date)
            .ToDictionary(g => g.Key, g => g.Sum(valueSelector));

        List<decimal> result = [];
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            result.Add(totalsByDay.GetValueOrDefault(date, 0m));
        }

        return result;
    }

    private static List<decimal> GetDailyReturningCustomerSparkline(
        List<InvoiceSummary> items,
        HashSet<string> priorReturningEmails,
        DateTime start,
        DateTime end)
    {
        var emailsByDay = items
            .Where(i => !string.IsNullOrWhiteSpace(i.Email))
            .GroupBy(i => i.DateCreated.Date)
            .ToDictionary(
                g => g.Key,
                g => g.Select(i => i.Email!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList());

        var seenInPeriod = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<decimal> result = [];

        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (!emailsByDay.TryGetValue(date, out var dayEmails) || dayEmails.Count == 0)
            {
                result.Add(0m);
                continue;
            }

            var returningCount = dayEmails.Count(e => priorReturningEmails.Contains(e) || seenInPeriod.Contains(e));
            result.Add(Math.Round((decimal)returningCount / dayEmails.Count * 100, 1));

            foreach (var email in dayEmails)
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

        using var scope = efCoreScopeProvider.CreateScope();
        var stats = await scope.ExecuteWithContextAsync(async db =>
        {
            var todaysInvoiceIds = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= today && i.DateCreated < tomorrow)
                .Select(i => i.Id)
                .ToListAsync(cancellationToken);

            var ordersToday = todaysInvoiceIds.Count;
            var itemsOrderedToday = 0;
            var ordersFulfilledToday = 0;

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
                        .Where(li => li.Order != null && chunkIds.Contains(li.Order.InvoiceId))
                        .SumAsync(li => (int?)li.Quantity, cancellationToken) ?? 0;

                    itemsOrderedToday += chunkItems;
                }

                ordersFulfilledToday = todayOrders
                    .GroupBy(o => o.InvoiceId)
                    .Count(g => g.All(o => o.Status == OrderStatus.Shipped || o.Status == OrderStatus.Completed));
            }

            // Pre-filter candidate unpaid invoices in SQL using double aggregates (SQLite & SQL Server compatible)
            // so fully paid historical invoices are never loaded into memory.
            var paymentTotalsByInvoice = db.Payments
                .AsNoTracking()
                .Where(p => p.PaymentSuccess &&
                            (p.PaymentType == PaymentType.Payment ||
                             p.PaymentType == PaymentType.Refund ||
                             p.PaymentType == PaymentType.PartialRefund))
                .Select(p => new
                {
                    p.InvoiceId,
                    SignedAmount = p.PaymentType == PaymentType.Payment
                        ? (double)p.Amount
                        : -Math.Abs((double)p.Amount)
                })
                .GroupBy(p => p.InvoiceId)
                .Select(g => new
                {
                    InvoiceId = g.Key,
                    NetPaid = g.Sum(x => x.SignedAmount)
                });

            var scopedInvoices = db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId);

            var candidateInvoices = await (
                from i in scopedInvoices
                where !i.IsDeleted && !i.IsCancelled && (double)i.Total > 0.0
                join pt in paymentTotalsByInvoice on i.Id equals pt.InvoiceId into ptJoin
                from pt in ptJoin.DefaultIfEmpty()
                where ((double?)pt.NetPaid ?? 0.0) <= (double)i.Total - 0.0001
                select new
                {
                    i.Id,
                    i.Total,
                    i.TotalInStoreCurrency,
                    i.CurrencyCode,
                    i.StoreCurrencyCode,
                    i.PricingExchangeRate,
                    i.DueDate
                }).ToListAsync(cancellationToken);

            // Load payments only for candidate unpaid invoices (chunked; fully paid historical invoices are already excluded)
            var paymentsByInvoice = new Dictionary<Guid, List<Payment>>();
            if (candidateInvoices.Count > 0)
            {
                var candidateIds = candidateInvoices.Select(i => i.Id).ToList();
                var invoiceLookup = candidateInvoices.ToDictionary(i => i.Id);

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

                        if (!paymentsByInvoice.TryGetValue(payment.InvoiceId, out var list))
                        {
                            list = [];
                            paymentsByInvoice[payment.InvoiceId] = list;
                        }

                        list.Add(payment);
                    }
                }
            }

            decimal totalOutstanding = 0;
            int outstandingCount = 0;
            int overdueCount = 0;

            foreach (var invoice in candidateInvoices)
            {
                var invoiceStoreCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
                    ? storeCurrencyCode
                    : invoice.StoreCurrencyCode;

                var storeInvoiceTotal = invoice.TotalInStoreCurrency
                    ?? (!string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase) &&
                        invoice.PricingExchangeRate is > 0m
                            ? currencyService.Round(invoice.Total * invoice.PricingExchangeRate.Value, invoiceStoreCurrency)
                            : invoice.Total);

                var paymentStatus = paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
                {
                    Payments = paymentsByInvoice.GetValueOrDefault(invoice.Id) ?? [],
                    InvoiceTotal = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    InvoiceTotalInStoreCurrency = storeInvoiceTotal,
                    StoreCurrencyCode = invoiceStoreCurrency
                });

                if (paymentStatus.BalanceDue > 0)
                {
                    decimal balanceDueInStoreCurrency;
                    if (paymentStatus.BalanceDueInStoreCurrency.HasValue)
                    {
                        balanceDueInStoreCurrency = paymentStatus.BalanceDueInStoreCurrency.Value;
                    }
                    else if (!string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase) &&
                             invoice.PricingExchangeRate is > 0m)
                    {
                        balanceDueInStoreCurrency = currencyService.Round(
                            paymentStatus.BalanceDue * invoice.PricingExchangeRate.Value,
                            invoiceStoreCurrency);
                    }
                    else if (!string.Equals(invoice.CurrencyCode, invoiceStoreCurrency, StringComparison.OrdinalIgnoreCase) &&
                             invoice.TotalInStoreCurrency.HasValue &&
                             invoice.Total > 0m)
                    {
                        balanceDueInStoreCurrency = currencyService.Round(
                            paymentStatus.BalanceDue * (invoice.TotalInStoreCurrency.Value / invoice.Total),
                            invoiceStoreCurrency);
                    }
                    else
                    {
                        balanceDueInStoreCurrency = paymentStatus.BalanceDue;
                    }

                    totalOutstanding += balanceDueInStoreCurrency;
                    outstandingCount++;

                    if (invoice.DueDate.HasValue && invoice.DueDate.Value < now)
                    {
                        overdueCount++;
                    }
                }
            }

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
        });
        scope.Complete();

        return stats;
    }

    /// <inheritdoc />
    public async Task<DashboardStatsDto> GetDashboardStatsAsync(CancellationToken cancellationToken = default)
    {
        var now = DateTime.UtcNow;
        var thisMonthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var lastMonthStart = thisMonthStart.AddMonths(-1);
        var lastMonthEnd = thisMonthStart;
        var storeCurrencyCode = await GetStoreCurrencyCodeAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var stats = await scope.ExecuteWithContextAsync(async db =>
        {
            var thisMonthInvoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= thisMonthStart)
                .Select(i => new { Total = i.TotalInStoreCurrency ?? i.Total, Email = i.BillingAddress.Email })
                .ToListAsync(cancellationToken);

            var lastMonthInvoices = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= lastMonthStart && i.DateCreated < lastMonthEnd)
                .Select(i => i.TotalInStoreCurrency ?? i.Total)
                .ToListAsync(cancellationToken);

            // Orders stats
            var ordersThisMonth = thisMonthInvoices.Count;
            var ordersLastMonth = lastMonthInvoices.Count;
            var ordersChangePercent = ordersLastMonth > 0
                ? Math.Round(((decimal)(ordersThisMonth - ordersLastMonth) / ordersLastMonth) * 100, 1)
                : (ordersThisMonth > 0 ? 100m : 0m);

            // Revenue stats
            var revenueThisMonth = thisMonthInvoices.Sum(i => i.Total);
            var revenueLastMonth = lastMonthInvoices.Sum();
            var revenueChangePercent = revenueLastMonth > 0
                ? Math.Round(((revenueThisMonth - revenueLastMonth) / revenueLastMonth) * 100, 1)
                : (revenueThisMonth > 0 ? 100m : 0m);

            // Product count
            var productCount = await db.RootProducts.AsNoTracking().CountAsync(cancellationToken);
            var productCountChange = 0;

            // Customer count (unique billing emails, case-insensitive)
            var rawAllEmails = await db.Invoices
                .AsNoTracking()
                .ApplyStoreScope(storeContext, i => i.StoreId)
                .Where(i => !i.IsDeleted && !i.IsCancelled && i.BillingAddress.Email != null)
                .Select(i => i.BillingAddress.Email!)
                .Distinct()
                .ToListAsync(cancellationToken);
            var customerCount = rawAllEmails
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

            var emailsThisMonth = thisMonthInvoices
                .Where(i => !string.IsNullOrWhiteSpace(i.Email))
                .Select(i => i.Email!.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var newCustomersThisMonth = emailsThisMonth.Count(e => !emailsBeforeThisMonth.Contains(e));

            return new DashboardStatsDto
            {
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol,
                OrdersThisMonth = ordersThisMonth,
                OrdersChangePercent = ordersChangePercent,
                RevenueThisMonth = revenueThisMonth,
                RevenueChangePercent = revenueChangePercent,
                ProductCount = productCount,
                ProductCountChange = productCountChange,
                CustomerCount = customerCount,
                CustomerCountChange = newCustomersThisMonth
            };
        });
        scope.Complete();

        return stats;
    }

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
                .Select(i => new
                {
                    i.Id,
                    i.InvoiceNumber,
                    i.DateCreated,
                    BillingName = i.BillingAddress.Name,
                    i.SubTotal,
                    i.Tax,
                    i.Total,
                    i.CurrencyCode,
                    i.StoreCurrencyCode,
                    i.PricingExchangeRate,
                    i.SubTotalInStoreCurrency,
                    i.TaxInStoreCurrency,
                    i.TotalInStoreCurrency
                })
                .ToListAsync(cancellationToken);

            if (invoices.Count == 0)
            {
                return [];
            }

            var orders = await db.Orders
                .AsNoTracking()
                .Where(o => o.Invoice != null
                    && !o.Invoice.IsDeleted
                    && !o.Invoice.IsCancelled
                    && o.Invoice.DateCreated >= start
                    && o.Invoice.DateCreated <= toDateEndOfDay)
                .Select(o => new
                {
                    o.InvoiceId,
                    o.ShippingCost,
                    o.ShippingCostInStoreCurrency
                })
                .ToListAsync(cancellationToken);

            var ordersByInvoice = orders
                .GroupBy(o => o.InvoiceId)
                .ToDictionary(g => g.Key, g => g.ToList());

            var paymentsByInvoice = new Dictionary<Guid, List<Payment>>();
            var invoiceIds = invoices.Select(i => i.Id).ToList();
            foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
            {
                var chunkIds = chunk.ToList();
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
                decimal? shippingTotalInStoreCurrency = isMultiCurrency
                    ? invoiceOrders?.Sum(o => ResolveInvoiceStoreAmount(
                        invoice.CurrencyCode,
                        invoice.StoreCurrencyCode,
                        invoice.PricingExchangeRate,
                        o.ShippingCostInStoreCurrency,
                        o.ShippingCost)) ?? 0m
                    : null;

                result.Add(new OrderExportItemDto
                {
                    InvoiceNumber = invoice.InvoiceNumber,
                    InvoiceDate = invoice.DateCreated,
                    PaymentStatus = paymentDetails.StatusDisplay,
                    BillingName = invoice.BillingName ?? string.Empty,
                    SubTotal = invoice.SubTotal,
                    Tax = invoice.Tax,
                    Shipping = shippingTotal,
                    Total = invoice.Total,
                    CurrencyCode = invoice.CurrencyCode,
                    StoreCurrencyCode = invoice.StoreCurrencyCode,
                    SubTotalInStoreCurrency = invoice.SubTotalInStoreCurrency,
                    TaxInStoreCurrency = invoice.TaxInStoreCurrency,
                    ShippingInStoreCurrency = shippingTotalInStoreCurrency,
                    TotalInStoreCurrency = invoice.TotalInStoreCurrency
                });
            }

            return result;
        });
        scope.Complete();

        return exportItems;
    }

    private decimal ResolveInvoiceStoreAmount(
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

        if (!string.IsNullOrWhiteSpace(currencyCode) &&
            !string.IsNullOrWhiteSpace(storeCurrencyCode) &&
            !string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
            pricingExchangeRate is > 0m)
        {
            return currencyService.Round(presentmentAmount * pricingExchangeRate.Value, storeCurrencyCode);
        }

        return presentmentAmount;
    }
}
