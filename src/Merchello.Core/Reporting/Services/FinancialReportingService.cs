using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reporting.Dtos;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Reporting.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Reporting.Services;

public class FinancialReportingService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ICurrencyService currencyService,
    IOptions<MerchelloSettings> settings,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IExchangeRateCache? exchangeRateCache = null,
    ILogger<FinancialReportingService>? logger = null) : IFinancialReportingService
{
    private const int SqlInClauseChunkSize = 500;
    private const int MaxPageSize = 500;
    private readonly MerchelloSettings _settings = settings.Value;

    private async Task<MerchelloSettings> GetRuntimeMerchelloSettingsAsync(CancellationToken ct)
    {
        if (storeSettingsService == null)
        {
            return _settings;
        }

        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello;
    }

    public async Task<BestSellersReportDto> GetBestSellersReportAsync(
        BestSellersReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(parameters.Take, 1, 200);
        var perf = await GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
        {
            StartDate = parameters.StartDate,
            EndDate = parameters.EndDate,
            GroupBy = ProductPerformanceGroupBy.Sku,
            SortBy = "unitssold",
            SortDir = "desc",
            Page = 1,
            PageSize = take
        }, cancellationToken);

        return new BestSellersReportDto
        {
            CurrencyCode = perf.CurrencyCode,
            StartDate = perf.StartDate,
            EndDate = perf.EndDate,
            TotalUnitsSold = perf.TotalUnitsSold,
            TotalNetRevenue = perf.TotalNetRevenue,
            Items = perf.Items.Select(row => new BestSellerItemDto
            {
                ProductId = row.ProductId,
                ProductRootId = row.ProductRootId,
                Sku = row.GroupKey,
                Name = row.Label,
                VariantName = row.SecondaryLabel,
                Vendor = row.Vendor,
                UnitsSold = row.UnitsSold,
                OrderCount = row.OrderCount,
                GrossRevenue = row.GrossRevenue,
                Discounts = row.Discounts,
                NetRevenue = row.NetRevenue,
                TotalCost = row.TotalCost,
                GrossProfit = row.GrossProfit,
                GrossMarginPercent = row.GrossMarginPercent
            }).ToList()
        };
    }

    public async Task<TaxLiabilityReportDto> GetTaxLiabilityReportAsync(
        TaxLiabilityReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrency = runtimeSettings.StoreCurrencyCode;

        TaxLiabilityRawData rawData;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rawData = await scope.ExecuteWithContextAsync(async db =>
            {
                var periodInvoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                    .Select(i => new TaxInvoiceProjection(
                        i.Id,
                        i.StoreId,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.Discount,
                        i.DiscountInStoreCurrency,
                        i.AdjustedSubTotal,
                        i.Tax,
                        i.TaxInStoreCurrency,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.PricesIncludeTax,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.ShippingAddress.CountryCode,
                        i.ShippingAddress.Country,
                        i.ShippingAddress.CountyState.RegionCode,
                        i.ShippingAddress.CountyState.Name,
                        i.BillingAddress.CountryCode,
                        i.BillingAddress.Country,
                        i.BillingAddress.CountyState.RegionCode,
                        i.BillingAddress.CountyState.Name,
                        i.ExtendedData,
                        i.PaymentFee,
                        i.PaymentFeeInStoreCurrency))
                    .ToListAsync(cancellationToken);

                // Successful refunds and lost chargebacks dated within the reporting period
                var refundPayments = await db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund || p.PaymentType == PaymentType.Chargeback)
                        && !p.Invoice.IsDeleted && !p.Invoice.IsCancelled
                        && p.DateCreated >= start && p.DateCreated <= end)
                    .Select(p => new DimRefundProjection(
                        p.Id,
                        p.InvoiceId,
                        p.Amount,
                        p.AmountInStoreCurrency,
                        string.IsNullOrEmpty(p.Invoice.CurrencyCode) ? p.CurrencyCode : p.Invoice.CurrencyCode,
                        p.Invoice.StoreCurrencyCode,
                        p.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                // Completed store-credit RMA settlements without a Payment refund row
                var storeCreditReturns = await db.Returns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.Status == ReturnStatus.Completed
                        && r.DateCompleted.HasValue
                        && r.DateCompleted.Value >= start
                        && r.DateCompleted.Value <= end
                        && r.GiftCardId.HasValue
                        && !r.RefundPaymentId.HasValue
                        && r.Invoice != null
                        && !r.Invoice.IsDeleted
                        && !r.Invoice.IsCancelled)
                    .Select(r => new DimCompletedReturnProjection(
                        r.Id,
                        r.InvoiceId,
                        r.RefundAmount,
                        r.RefundAmountInStoreCurrency,
                        r.RestockingFee,
                        true,
                        string.IsNullOrEmpty(r.CurrencyCode) ? r.Invoice!.CurrencyCode : r.CurrencyCode,
                        r.Invoice!.StoreCurrencyCode,
                        r.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                if (periodInvoices.Count == 0 && refundPayments.Count == 0 && storeCreditReturns.Count == 0)
                {
                    return TaxLiabilityRawData.Empty;
                }

                (refundPayments, storeCreditReturns) = await KeepReturnedSalesAsync(db, refundPayments, storeCreditReturns, cancellationToken);

                var periodInvoiceIds = periodInvoices.Select(i => i.Id).ToHashSet();
                var priorRefundedIds = refundPayments.Select(r => r.InvoiceId)
                    .Concat(storeCreditReturns.Where(r => r.RefundAmount > 0m).Select(r => r.InvoiceId))
                    .Where(id => !periodInvoiceIds.Contains(id))
                    .Distinct()
                    .ToList();

                List<TaxInvoiceProjection> allInvoices = [.. periodInvoices];
                foreach (var chunk in priorRefundedIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var prior = await db.Invoices
                        .AsNoTracking()
                        .Where(i => chunkIds.Contains(i.Id) && !i.IsDeleted && !i.IsCancelled)
                        .Select(i => new TaxInvoiceProjection(
                            i.Id,
                            i.StoreId,
                            i.SubTotal,
                            i.SubTotalInStoreCurrency,
                            i.Discount,
                            i.DiscountInStoreCurrency,
                            i.AdjustedSubTotal,
                            i.Tax,
                            i.TaxInStoreCurrency,
                            i.Total,
                            i.TotalInStoreCurrency,
                            i.PricesIncludeTax,
                            i.CurrencyCode,
                            i.StoreCurrencyCode,
                            i.PricingExchangeRate,
                            i.ShippingAddress.CountryCode,
                            i.ShippingAddress.Country,
                            i.ShippingAddress.CountyState.RegionCode,
                            i.ShippingAddress.CountyState.Name,
                            i.BillingAddress.CountryCode,
                            i.BillingAddress.Country,
                            i.BillingAddress.CountyState.RegionCode,
                            i.BillingAddress.CountyState.Name,
                            i.ExtendedData,
                            i.PaymentFee,
                            i.PaymentFeeInStoreCurrency))
                        .ToListAsync(cancellationToken);
                    allInvoices.AddRange(prior);
                }

                var allInvoiceIds = allInvoices.Select(i => i.Id).ToList();
                List<TaxOrderProjection> orders = [];
                List<TaxLineItemProjection> lineItems = [];
                foreach (var chunk in allInvoiceIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var orderChunk = await db.Orders
                        .AsNoTracking()
                        .Where(o => chunkIds.Contains(o.InvoiceId))
                        .Select(o => new TaxOrderProjection(o.InvoiceId, o.WarehouseId, o.ShippingCost, o.ShippingCostInStoreCurrency))
                        .ToListAsync(cancellationToken);
                    orders.AddRange(orderChunk);

                    var lineChunk = await db.LineItems
                        .AsNoTracking()
                        .Where(li => li.Order != null && chunkIds.Contains(li.Order.InvoiceId)
                            && (li.LineItemType == LineItemType.Product
                                || li.LineItemType == LineItemType.Addon
                                || li.LineItemType == LineItemType.Custom
                                || li.LineItemType == LineItemType.GiftCard
                                || li.LineItemType == LineItemType.Discount
                                || li.LineItemType == LineItemType.PaymentFee))
                        .Select(li => new TaxLineItemProjection(
                            li.Id,
                            li.Order!.InvoiceId,
                            li.ProductId,
                            li.Sku,
                            li.DependantLineItemSku,
                            li.LineItemType,
                            li.Quantity,
                            li.Amount,
                            li.AmountInStoreCurrency,
                            li.IsTaxable,
                            li.TaxRate,
                            li.TaxGroupId,
                            li.ExtendedData))
                        .ToListAsync(cancellationToken);
                    lineItems.AddRange(lineChunk);
                }

                var taxGroups = await db.TaxGroups
                    .AsNoTracking()
                    .Select(tg => new { tg.Id, tg.Name })
                    .ToListAsync(cancellationToken);
                var taxGroupNames = taxGroups.ToDictionary(tg => tg.Id, tg => tg.Name ?? "Tax Group");

                var productIdsMissingTaxGroup = lineItems
                    .Where(li => li.ProductId.HasValue && (!li.TaxGroupId.HasValue || li.TaxGroupId == Guid.Empty))
                    .Select(li => li.ProductId!.Value)
                    .Distinct()
                    .ToList();

                Dictionary<Guid, Guid> productTaxGroups = [];
                foreach (var chunk in productIdsMissingTaxGroup.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var rows = await db.Products
                        .AsNoTracking()
                        .Where(p => chunkIds.Contains(p.Id))
                        .Select(p => new { p.Id, p.ProductRoot.TaxGroupId })
                        .ToListAsync(cancellationToken);
                    foreach (var r in rows)
                    {
                        if (r.TaxGroupId != Guid.Empty)
                        {
                            productTaxGroups[r.Id] = r.TaxGroupId;
                        }
                    }
                }

                var referencedStoreIds = allInvoices
                    .Where(i => i.StoreId.HasValue)
                    .Select(i => i.StoreId!.Value)
                    .Distinct()
                    .ToList();
                var storeRows = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => referencedStoreIds.Contains(s.Id) || s.IsDefault)
                    .Select(s => new TaxStoreConfigProjection(
                        s.Id,
                        s.IsDefault,
                        s.ShippingPricesIncludeTax,
                        s.TaxCalculationSource,
                        s.DefaultWarehouseId,
                        s.HomeTaxCountryCode,
                        s.DefaultShippingCountry))
                    .ToListAsync(cancellationToken);
                var storeConfigs = storeRows.ToDictionary(s => s.Id);
                var defaultStoreConfig = storeRows.FirstOrDefault(s => s.IsDefault);

                // Load origin warehouse addresses when any store or runtime uses Origin-based tax calculation
                Dictionary<Guid, TaxOriginAddressProjection> warehouseOrigins = [];
                var needsOriginAddresses = runtimeSettings.TaxCalculationSource == TaxCalculationSource.Origin
                    || storeRows.Any(s => s.TaxCalculationSource == TaxCalculationSource.Origin);
                if (needsOriginAddresses)
                {
                    var whIds = orders
                        .Where(o => o.WarehouseId != Guid.Empty)
                        .Select(o => o.WarehouseId)
                        .Concat(storeRows.Where(s => s.DefaultWarehouseId.HasValue).Select(s => s.DefaultWarehouseId!.Value))
                        .Distinct()
                        .ToList();

                    foreach (var chunk in whIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var whRows = await db.Warehouses
                            .AsNoTracking()
                            .Where(w => chunkIds.Contains(w.Id))
                            .Select(w => new TaxOriginAddressProjection(
                                w.Id,
                                w.Address.CountryCode,
                                w.Address.Country,
                                w.Address.CountyState.RegionCode,
                                w.Address.CountyState.Name))
                            .ToListAsync(cancellationToken);
                        foreach (var w in whRows)
                        {
                            warehouseOrigins[w.WarehouseId] = w;
                        }
                    }
                }

                return new TaxLiabilityRawData(
                    allInvoices,
                    periodInvoiceIds,
                    orders,
                    lineItems,
                    refundPayments,
                    storeCreditReturns,
                    taxGroupNames,
                    productTaxGroups,
                    storeConfigs,
                    defaultStoreConfig,
                    warehouseOrigins);
            });
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            rawData.Invoices.Select(i => i.StoreCurrencyCode)
                .Concat(rawData.Refunds.Select(r => r.StoreCurrencyCode))
                .Concat(rawData.StoreCreditReturns.Select(r => r.StoreCurrencyCode)),
            reportingCurrency,
            cancellationToken);

        var agg = AggregateTaxLiability(
            rawData,
            fx,
            runtimeSettings);
        fx.LogSkipped(logger, "Tax liability report");

        var availableCountryOptions = agg.Entries
            .Where(e => !string.Equals(e.Row.CountryCode, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => e.Row.CountryCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ReportFilterOptionDto
            {
                Value = g.Key.ToUpperInvariant(),
                Label = g.Select(x => x.Row.CountryName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key.ToUpperInvariant()
            })
            .OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var regionScope = string.IsNullOrWhiteSpace(parameters.CountryCode)
            ? agg.Entries
            : agg.Entries.Where(e => string.Equals(e.Row.CountryCode, parameters.CountryCode.Trim(), StringComparison.OrdinalIgnoreCase));
        var availableRegionOptions = regionScope
            .Where(e => !string.IsNullOrWhiteSpace(e.Row.RegionCode))
            .GroupBy(e => e.Row.RegionCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => new ReportFilterOptionDto
            {
                Value = g.Key.ToUpperInvariant(),
                Label = g.Select(x => x.Row.RegionName).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n)) ?? g.Key.ToUpperInvariant()
            })
            .OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var availableTaxGroupOptions = agg.Entries
            .Where(e => e.Row.TaxGroupId.HasValue)
            .GroupBy(e => e.Row.TaxGroupId!.Value)
            .Select(g => new ReportFilterOptionDto
            {
                Value = g.Key.ToString(),
                Label = g.First().Row.TaxGroupName
            })
            .OrderBy(o => o.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Apply optional filters
        var filtered = agg.Entries.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(parameters.CountryCode))
        {
            var cc = parameters.CountryCode.Trim();
            filtered = filtered.Where(e => string.Equals(e.Row.CountryCode, cc, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(parameters.RegionCode))
        {
            var rc = parameters.RegionCode.Trim();
            filtered = filtered.Where(e => string.Equals(e.Row.RegionCode, rc, StringComparison.OrdinalIgnoreCase));
        }

        if (parameters.TaxGroupId.HasValue)
        {
            filtered = filtered.Where(e => e.Row.TaxGroupId == parameters.TaxGroupId.Value);
        }

        if (!string.IsNullOrWhiteSpace(parameters.TaxStatus))
        {
            var st = parameters.TaxStatus.Trim();
            filtered = filtered.Where(e => string.Equals(e.Row.TaxStatus, st, StringComparison.OrdinalIgnoreCase));
        }

        var filteredEntries = filtered.ToList();
        var filteredInvoiceIds = new HashSet<Guid>();
        foreach (var entry in filteredEntries)
        {
            filteredInvoiceIds.UnionWith(entry.InvoiceIds);
        }

        var filteredRows = filteredEntries.Select(e => e.Row).ToList();
        var sorted = SortTaxLiabilityRows(filteredRows, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        return new TaxLiabilityReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            TotalNetSales = RoundCurrency(filteredRows.Sum(r => r.NetSales), reportingCurrency),
            TotalTaxableSales = RoundCurrency(filteredRows.Sum(r => r.TaxableSales), reportingCurrency),
            TotalExemptSales = RoundCurrency(filteredRows.Sum(r => r.ExemptSales), reportingCurrency),
            TotalReverseChargeSales = RoundCurrency(filteredRows.Where(r => r.IsReverseCharge).Sum(r => r.ExemptSales), reportingCurrency),
            TotalZeroRatedSales = RoundCurrency(filteredRows.Where(r => r.TaxStatus == "ZeroRated").Sum(r => r.ExemptSales), reportingCurrency),
            TotalTaxCollected = RoundCurrency(filteredRows.Sum(r => r.TaxCollected), reportingCurrency),
            TotalInvoiceCount = filteredInvoiceIds.Count,
            AvailableCountries = agg.AvailableCountries,
            AvailableCountryOptions = availableCountryOptions,
            AvailableRegionOptions = availableRegionOptions,
            AvailableTaxGroupOptions = availableTaxGroupOptions,
            Page = page,
            PageSize = pageSize,
            TotalItems = filteredRows.Count,
            TotalPages = totalPages,
            Items = pagedItems
        };
    }

    public async Task<ProductPerformanceReportDto> GetProductPerformanceReportAsync(
        ProductPerformanceReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrency = runtimeSettings.StoreCurrencyCode;

        ProductPerformanceRawData rawData;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rawData = await scope.ExecuteWithContextAsync(async db =>
            {
                var invoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                    .Select(i => new PerfInvoiceProjection(
                        i.Id,
                        i.SubTotal,
                        i.Discount,
                        i.DiscountInStoreCurrency,
                        i.AdjustedSubTotal,
                        i.PricesIncludeTax,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.ExtendedData))
                    .ToListAsync(cancellationToken);

                var orders = invoices.Count == 0
                    ? []
                    : await db.Orders
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                        .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                            && o.Invoice.DateCreated >= start && o.Invoice.DateCreated <= end)
                        .Select(o => new TaxOrderProjection(o.InvoiceId, o.WarehouseId, o.ShippingCost, o.ShippingCostInStoreCurrency))
                        .ToListAsync(cancellationToken);

                var lineItems = invoices.Count == 0
                    ? []
                    : await db.LineItems
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                        .Where(li => li.Order != null && li.Order.Invoice != null
                            && !li.Order.Invoice.IsDeleted && !li.Order.Invoice.IsCancelled
                            && li.Order.Invoice.DateCreated >= start && li.Order.Invoice.DateCreated <= end
                            && (li.LineItemType == LineItemType.Product
                                || li.LineItemType == LineItemType.Addon
                                || li.LineItemType == LineItemType.Custom
                                || li.LineItemType == LineItemType.GiftCard
                                || li.LineItemType == LineItemType.Discount))
                        .Select(li => new PerfLineItemProjection(
                            li.Id,
                            li.Order!.InvoiceId,
                            li.ProductId,
                            li.Sku,
                            li.Name,
                            li.DependantLineItemSku,
                            li.LineItemType,
                            li.Quantity,
                            li.Amount,
                            li.AmountInStoreCurrency,
                            li.Cost,
                            li.CostInStoreCurrency,
                            li.IsTaxable,
                            li.TaxRate,
                            li.ExtendedData))
                        .ToListAsync(cancellationToken);

                // Completed RMA return line items in period (attributed by Return.DateCompleted)
                var returnLines = await db.ReturnLineItems
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, rli => rli.Return!.StoreId)
                    .Where(rli => rli.Return != null
                        && rli.Return.Status == ReturnStatus.Completed
                        && rli.Return.DateCompleted.HasValue
                        && rli.Return.DateCompleted.Value >= start
                        && rli.Return.DateCompleted.Value <= end
                        && rli.Return.Invoice != null
                        && !rli.Return.Invoice.IsDeleted
                        && !rli.Return.Invoice.IsCancelled)
                    .Select(rli => new PerfReturnLineProjection(
                        rli.Id,
                        rli.ReturnId,
                        rli.Return!.InvoiceId,
                        rli.OriginalLineItemId,
                        rli.ProductId,
                        rli.Sku,
                        rli.Name,
                        rli.QuantityRequested,
                        rli.QuantityReceived,
                        rli.Return!.DateReceived,
                        rli.Return.ReturnType,
                        rli.RefundAmount,
                        rli.Return.Invoice!.Tax,
                        rli.Return.Invoice.PricesIncludeTax,
                        rli.Return.Invoice.ExtendedData,
                        string.IsNullOrEmpty(rli.Return.CurrencyCode) ? rli.Return.Invoice.CurrencyCode : rli.Return.CurrencyCode,
                        rli.Return.Invoice.StoreCurrencyCode,
                        rli.Return.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                var returnedSales = await ReturnedSales.LoadAsync(db, returnLines.Select(r => r.InvoiceId), cancellationToken, separateGiftCards: true);
                returnLines = returnLines.ConvertAll(r => r with { RefundAmount = returnedSales.GetForReturn(r.ReturnId, r.RefundAmount, r.CurrencyCode) });

                // Resolve original LineItem tax info so embedded tax can be backed out of tax-inclusive RMA RefundAmount
                Dictionary<Guid, PerfOriginalLineTaxInfo> returnOriginalLineTax = [];
                var originalLineIds = returnLines
                    .Select(r => r.OriginalLineItemId)
                    .Where(id => id != Guid.Empty)
                    .Distinct()
                    .ToList();
                foreach (var chunk in originalLineIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var origRows = await db.LineItems
                        .AsNoTracking()
                        .Where(li => chunkIds.Contains(li.Id))
                        .Select(li => new PerfOriginalLineTaxInfo(li.Id, li.IsTaxable, li.TaxRate))
                        .ToListAsync(cancellationToken);
                    foreach (var orig in origRows)
                    {
                        returnOriginalLineTax[orig.LineItemId] = orig;
                    }
                }

                // Resolve product metadata (root, collections, vendor/brand) for all referenced product IDs
                var productIds = lineItems
                    .Where(li => li.ProductId.HasValue)
                    .Select(li => li.ProductId!.Value)
                    .Concat(returnLines.Where(rl => rl.ProductId.HasValue).Select(rl => rl.ProductId!.Value))
                    .Distinct()
                    .ToList();

                Dictionary<Guid, ProductCatalogMeta> productMeta = [];
                foreach (var chunk in productIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var products = await db.Products
                        .AsNoTracking()
                        .Include(p => p.ProductRoot)
                            .ThenInclude(pr => pr.Collections)
                        .Where(p => chunkIds.Contains(p.Id))
                        .ToListAsync(cancellationToken);

                    foreach (var p in products)
                    {
                        var vendor = ResolveProductVendor(p.ProductRoot?.Vendor, p.ShoppingFeedBrand, p.ProductRoot?.ShoppingFeedBrand, p.ProductRoot?.ExtendedData);
                        var collections = p.ProductRoot?.Collections?
                            .Select(c => (c.Id, c.Name ?? "Unnamed Collection"))
                            .ToList() ?? [];

                        productMeta[p.Id] = new ProductCatalogMeta(
                            p.Id,
                            p.ProductRootId,
                            p.Sku ?? string.Empty,
                            p.ProductRoot?.RootName ?? p.Name ?? p.Sku ?? "Unknown Product",
                            p.Name,
                            vendor,
                            collections);
                    }
                }

                return new ProductPerformanceRawData(invoices, orders, lineItems, returnLines, returnOriginalLineTax, productMeta);
            });
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            rawData.Invoices.Select(i => i.StoreCurrencyCode)
                .Concat(rawData.ReturnLines.Select(r => r.StoreCurrencyCode)),
            reportingCurrency,
            cancellationToken);

        var agg = AggregateProductPerformance(rawData, fx, parameters.GroupBy);
        fx.LogSkipped(logger, "Product performance report");

        var filteredEntries = agg.Entries;
        var hasSearch = !string.IsNullOrWhiteSpace(parameters.Search);
        if (hasSearch)
        {
            var term = parameters.Search!.Trim();
            filteredEntries = agg.Entries.Where(e =>
                e.Row.Label.Contains(term, StringComparison.OrdinalIgnoreCase)
                || e.Row.GroupKey.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (e.Row.SecondaryLabel?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (e.Row.Vendor?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        var filteredRows = filteredEntries.Select(e => e.Row).ToList();
        var sorted = SortProductPerformanceRows(filteredRows, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        PerfTotals activeTotals;
        if (hasSearch)
        {
            // Deduplicate line items, returns, and invoices across matched buckets (prevents double-counting multi-collection products)
            var matchedSalesLineIds = new HashSet<Guid>();
            var matchedReturnLineIds = new HashSet<Guid>();
            var matchedInvoiceIds = new HashSet<Guid>();
            foreach (var entry in filteredEntries)
            {
                matchedSalesLineIds.UnionWith(entry.SalesLineIds);
                matchedReturnLineIds.UnionWith(entry.ReturnLineIds);
                matchedInvoiceIds.UnionWith(entry.InvoiceIds);
            }

            var fUnitsSold = 0;
            var fGross = 0m;
            var fDisc = 0m;
            var fCost = 0m;
            foreach (var lineId in matchedSalesLineIds)
            {
                if (agg.SalesContributions.TryGetValue(lineId, out var sc))
                {
                    fUnitsSold += sc.UnitsSold;
                    fGross += sc.ExVatGross;
                    fDisc += sc.ExVatDiscount;
                    fCost += sc.Cost;
                }
            }

            var fUnitsRet = 0;
            var fRetAmt = 0m;
            foreach (var retId in matchedReturnLineIds)
            {
                if (agg.ReturnContributions.TryGetValue(retId, out var rc))
                {
                    fUnitsRet += rc.UnitsReturned;
                    fRetAmt += rc.ExVatRefund;
                }
            }

            var rGross = RoundCurrency(fGross, reportingCurrency);
            var rDisc = RoundCurrency(fDisc, reportingCurrency);
            var rRet = RoundCurrency(fRetAmt, reportingCurrency);
            activeTotals = new PerfTotals(
                matchedInvoiceIds.Count,
                fUnitsSold,
                fUnitsRet,
                rGross,
                rDisc,
                rRet,
                RoundCurrency(rGross - rDisc - rRet, reportingCurrency),
                RoundCurrency(fCost, reportingCurrency));
        }
        else
        {
            activeTotals = agg.SummaryTotals;
        }

        var totalProfit = RoundCurrency(activeTotals.NetRevenue - activeTotals.TotalCost, reportingCurrency);
        var overallMargin = activeTotals.NetRevenue > 0m ? Math.Round(totalProfit / activeTotals.NetRevenue * 100m, 2) : 0m;
        var overallReturnRate = activeTotals.UnitsSold > 0 ? Math.Round((decimal)activeTotals.UnitsReturned / activeTotals.UnitsSold * 100m, 2) : 0m;

        return new ProductPerformanceReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            GroupBy = parameters.GroupBy,
            TotalOrderCount = activeTotals.OrderCount,
            TotalUnitsSold = activeTotals.UnitsSold,
            TotalUnitsReturned = activeTotals.UnitsReturned,
            OverallReturnRatePercent = overallReturnRate,
            TotalGrossRevenue = activeTotals.GrossRevenue,
            TotalDiscounts = activeTotals.Discounts,
            TotalReturnsAmount = activeTotals.ReturnsAmount,
            TotalNetRevenue = activeTotals.NetRevenue,
            TotalCost = activeTotals.TotalCost,
            TotalGrossProfit = totalProfit,
            OverallGrossMarginPercent = overallMargin,
            Page = page,
            PageSize = pageSize,
            TotalItems = filteredRows.Count,
            TotalPages = totalPages,
            Items = pagedItems
        };
    }

    public async Task<DimensionalSalesReportDto> GetDimensionalSalesReportAsync(
        DimensionalSalesReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrency = runtimeSettings.StoreCurrencyCode;

        // Vendor dimension derives directly from Product Performance grouped by Vendor
        if (parameters.Dimension == SalesDimension.Vendor)
        {
            var vendorPerf = await GetProductPerformanceReportAsync(new ProductPerformanceReportParameters
            {
                StartDate = start,
                EndDate = end,
                GroupBy = ProductPerformanceGroupBy.Vendor,
                Page = 1,
                PageSize = 0
            }, cancellationToken);

            var vendorTotalNet = vendorPerf.TotalNetRevenue;
            var vendorRows = vendorPerf.Items.Select(item => new DimensionalSalesRowDto
            {
                DimensionKey = item.GroupKey,
                Label = item.Label,
                OrderCount = item.OrderCount,
                UnitsSold = item.UnitsSold,
                GrossSales = item.GrossRevenue,
                Discounts = item.Discounts,
                Returns = item.ReturnsAmount,
                NetSales = item.NetRevenue,
                Shipping = 0m,
                Taxes = 0m,
                TotalSales = item.NetRevenue,
                AverageOrderValue = item.OrderCount > 0 ? RoundCurrency(item.NetRevenue / item.OrderCount, reportingCurrency) : 0m,
                ShareOfSalesPercent = vendorTotalNet > 0m ? Math.Round(item.NetRevenue / vendorTotalNet * 100m, 2) : 0m
            }).ToList();

            var sortedVendor = SortDimensionalRows(vendorRows, parameters.SortBy, parameters.SortDir);
            var (vPage, vPageSize, vTotalPages, vPaged) = PaginateAggregatedRows(sortedVendor, parameters.Page, parameters.PageSize);
            return new DimensionalSalesReportDto
            {
                CurrencyCode = reportingCurrency,
                StartDate = start.Date,
                EndDate = end.Date,
                Dimension = SalesDimension.Vendor,
                TotalOrders = vendorPerf.TotalOrderCount,
                TotalUnitsSold = vendorPerf.TotalUnitsSold,
                TotalGrossSales = vendorPerf.TotalGrossRevenue,
                TotalDiscounts = vendorPerf.TotalDiscounts,
                TotalReturns = vendorPerf.TotalReturnsAmount,
                TotalNetSales = vendorPerf.TotalNetRevenue,
                TotalShipping = 0m,
                TotalTaxes = 0m,
                TotalSales = vendorPerf.TotalNetRevenue,
                Page = vPage,
                PageSize = vPageSize,
                TotalItems = vendorRows.Count,
                TotalPages = vTotalPages,
                Items = vPaged
            };
        }

        DimensionalRawData rawData;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rawData = await scope.ExecuteWithContextAsync(async db =>
            {
                var invoices = await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end)
                    .Select(i => new DimInvoiceProjection(
                        i.Id,
                        i.StoreId,
                        i.MarketId,
                        i.Channel,
                        i.Source,
                        i.ShippingAddress.CountryCode,
                        i.ShippingAddress.Country,
                        i.BillingAddress.CountryCode,
                        i.BillingAddress.Country,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.Discount,
                        i.DiscountInStoreCurrency,
                        i.AdjustedSubTotal,
                        i.Tax,
                        i.TaxInStoreCurrency,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.PaymentFee,
                        i.PaymentFeeInStoreCurrency,
                        i.PricesIncludeTax,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.ExtendedData,
                        i.UtmSource,
                        i.UtmMedium,
                        i.UtmCampaign,
                        i.ReferringSite))
                    .ToListAsync(cancellationToken);
                var giftCards = await SoldGiftCards.LoadAsync(
                    db,
                    db.Invoices
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated >= start && i.DateCreated <= end),
                    cancellationToken);
                invoices = invoices.ConvertAll(i => i.Without(giftCards));

                // Refunds/chargebacks attributed to the period by Payment.DateCreated (matches ReportingService.GetSalesBreakdownAsync)
                var refunds = await db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund || p.PaymentType == PaymentType.Chargeback)
                        && !p.Invoice.IsDeleted && !p.Invoice.IsCancelled
                        && p.DateCreated >= start && p.DateCreated <= end)
                    .Select(p => new DimRefundProjection(
                        p.Id,
                        p.InvoiceId,
                        p.Amount,
                        p.AmountInStoreCurrency,
                        string.IsNullOrEmpty(p.Invoice.CurrencyCode) ? p.CurrencyCode : p.Invoice.CurrencyCode,
                        p.Invoice.StoreCurrencyCode,
                        p.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                // Completed RMA returns in period: captures restocking fees and non-payment Store Credit settlements
                var completedReturns = await db.Returns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.Status == ReturnStatus.Completed
                        && r.DateCompleted.HasValue
                        && r.DateCompleted.Value >= start
                        && r.DateCompleted.Value <= end
                        && r.Invoice != null
                        && !r.Invoice.IsDeleted
                        && !r.Invoice.IsCancelled)
                    .Select(r => new DimCompletedReturnProjection(
                        r.Id,
                        r.InvoiceId,
                        r.RefundAmount,
                        r.RefundAmountInStoreCurrency,
                        r.RestockingFee,
                        r.GiftCardId.HasValue && !r.RefundPaymentId.HasValue,
                        string.IsNullOrEmpty(r.CurrencyCode) ? r.Invoice!.CurrencyCode : r.CurrencyCode,
                        r.Invoice!.StoreCurrencyCode,
                        r.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                if (invoices.Count == 0 && refunds.Count == 0 && completedReturns.Count == 0)
                {
                    return DimensionalRawData.Empty;
                }

                (refunds, completedReturns) = await KeepReturnedSalesAsync(db, refunds, completedReturns, cancellationToken);

                var periodInvoiceIdSet = invoices.Select(i => i.Id).ToHashSet();
                var priorRefundedIds = refunds.Select(r => r.InvoiceId)
                    .Concat(completedReturns
                        .Where(r => (r.IsStoreCreditWithoutPayment && r.RefundAmount > 0m) || r.RestockingFee > 0m)
                        .Select(r => r.InvoiceId))
                    .Where(id => !periodInvoiceIdSet.Contains(id))
                    .Distinct()
                    .ToList();

                List<DimInvoiceProjection> priorRefundedInvoices = [];
                foreach (var chunk in priorRefundedIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var prior = await db.Invoices
                        .AsNoTracking()
                        .Where(i => chunkIds.Contains(i.Id) && !i.IsDeleted && !i.IsCancelled)
                        .Select(i => new DimInvoiceProjection(
                            i.Id,
                            i.StoreId,
                            i.MarketId,
                            i.Channel,
                            i.Source,
                            i.ShippingAddress.CountryCode,
                            i.ShippingAddress.Country,
                            i.BillingAddress.CountryCode,
                            i.BillingAddress.Country,
                            i.SubTotal,
                            i.SubTotalInStoreCurrency,
                            i.Discount,
                            i.DiscountInStoreCurrency,
                            i.AdjustedSubTotal,
                            i.Tax,
                            i.TaxInStoreCurrency,
                            i.Total,
                            i.TotalInStoreCurrency,
                            i.PaymentFee,
                            i.PaymentFeeInStoreCurrency,
                            i.PricesIncludeTax,
                            i.CurrencyCode,
                            i.StoreCurrencyCode,
                            i.PricingExchangeRate,
                            i.ExtendedData,
                            i.UtmSource,
                            i.UtmMedium,
                            i.UtmCampaign,
                            i.ReferringSite))
                        .ToListAsync(cancellationToken);
                    var priorGiftCards = await SoldGiftCards.LoadAsync(db, db.Invoices.Where(i => chunkIds.Contains(i.Id)), cancellationToken);
                    priorRefundedInvoices.AddRange(prior.Select(i => i.Without(priorGiftCards)));
                }

                var orders = invoices.Count == 0
                    ? []
                    : await db.Orders
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                        .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                            && o.Invoice.DateCreated >= start && o.Invoice.DateCreated <= end)
                        .Select(o => new TaxOrderProjection(o.InvoiceId, o.WarehouseId, o.ShippingCost, o.ShippingCostInStoreCurrency))
                        .ToListAsync(cancellationToken);

                var units = invoices.Count == 0
                    ? []
                    : await db.LineItems
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                        .Where(li => li.Order != null && li.Order.Invoice != null
                            && !li.Order.Invoice.IsDeleted && !li.Order.Invoice.IsCancelled
                            && li.Order.Invoice.DateCreated >= start && li.Order.Invoice.DateCreated <= end
                            && (li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Addon || li.LineItemType == LineItemType.Custom))
                        .Select(li => new { li.Order!.InvoiceId, li.Quantity })
                        .ToListAsync(cancellationToken);
                var unitsByInvoice = units.GroupBy(u => u.InvoiceId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

                // Discount lines for B2B tax-exempt gross invoices with discounts (non-product discount reconciliation)
                var reconcileGrossIds = invoices
                    .Where(i => i.PricesIncludeTax && i.AdjustedSubTotal < i.SubTotal && i.Discount > 0m)
                    .Select(i => i.Id)
                    .ToList();
                Dictionary<Guid, List<LineItem>> grossDiscountLinesByInvoice = [];
                foreach (var chunk in reconcileGrossIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();
                    var dLines = await db.LineItems
                        .AsNoTracking()
                        .Where(li => li.LineItemType == LineItemType.Discount && li.Order != null && chunkIds.Contains(li.Order.InvoiceId))
                        .Select(li => new { li.Order!.InvoiceId, LineItem = li })
                        .ToListAsync(cancellationToken);
                    foreach (var dl in dLines)
                    {
                        if (!grossDiscountLinesByInvoice.TryGetValue(dl.InvoiceId, out var list))
                        {
                            list = [];
                            grossDiscountLinesByInvoice[dl.InvoiceId] = list;
                        }
                        list.Add(dl.LineItem);
                    }
                }

                var allReferencedInvoiceIds = invoices.Select(i => i.Id)
                    .Concat(priorRefundedInvoices.Select(i => i.Id))
                    .Distinct()
                    .ToList();

                // Store metadata
                var stores = await db.MerchelloStores
                    .AsNoTracking()
                    .Select(s => new { s.Id, s.DisplayName, s.StoreKey, s.IsDefault, s.ShippingPricesIncludeTax })
                    .ToListAsync(cancellationToken);
                var storeNames = stores.ToDictionary(
                    s => s.Id,
                    s => string.IsNullOrWhiteSpace(s.DisplayName) ? s.StoreKey : s.DisplayName);
                var defaultStoreName = stores.FirstOrDefault(s => s.IsDefault) is { } defStore
                    ? (string.IsNullOrWhiteSpace(defStore.DisplayName) ? defStore.StoreKey : defStore.DisplayName)
                    : "Default Store";
                var storeShipIncTax = stores.ToDictionary(s => s.Id, s => s.ShippingPricesIncludeTax);
                var defaultShipIncTax = stores.FirstOrDefault(s => s.IsDefault)?.ShippingPricesIncludeTax;

                // Market names (if needed)
                Dictionary<Guid, string> marketNames = [];
                if (parameters.Dimension == SalesDimension.Market)
                {
                    var marketIds = invoices.Select(i => i.MarketId)
                        .Concat(priorRefundedInvoices.Select(i => i.MarketId))
                        .OfType<Guid>()
                        .Distinct()
                        .ToList();
                    var markets = await db.Markets
                        .AsNoTracking()
                        .Where(m => marketIds.Contains(m.Id))
                        .Select(m => new { m.Id, m.Name })
                        .ToListAsync(cancellationToken);
                    marketNames = markets.ToDictionary(m => m.Id, m => m.Name);
                }

                // Payment providers per invoice (if needed)
                Dictionary<Guid, string> primaryProviderByInvoice = [];
                if (parameters.Dimension == SalesDimension.PaymentProvider)
                {
                    foreach (var chunk in allReferencedInvoiceIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var pays = await db.Payments
                            .AsNoTracking()
                            .Where(p => chunkIds.Contains(p.InvoiceId) && p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
                            .Select(p => new { p.InvoiceId, p.PaymentProviderAlias, p.PaymentMethod, p.Amount })
                            .ToListAsync(cancellationToken);

                        foreach (var grp in pays.GroupBy(p => p.InvoiceId))
                        {
                            var top = grp.OrderByDescending(p => p.Amount).First();
                            var provider = !string.IsNullOrWhiteSpace(top.PaymentProviderAlias)
                                ? top.PaymentProviderAlias
                                : (!string.IsNullOrWhiteSpace(top.PaymentMethod) ? top.PaymentMethod : "Unknown");
                            primaryProviderByInvoice[grp.Key] = provider;
                        }
                    }
                }

                // Discount usages + discount line items (if needed)
                List<DimDiscountUsageProjection> discountUsages = [];
                List<DimDiscountLineProjection> discountLines = [];
                if (parameters.Dimension == SalesDimension.DiscountCode)
                {
                    foreach (var chunk in allReferencedInvoiceIds.Chunk(SqlInClauseChunkSize))
                    {
                        var chunkIds = chunk.ToList();
                        var usages = await db.DiscountUsages
                            .AsNoTracking()
                            .Where(u => chunkIds.Contains(u.InvoiceId))
                            .Select(u => new DimDiscountUsageProjection(
                                u.InvoiceId,
                                u.DiscountId,
                                u.Discount.Name,
                                u.Discount.Code,
                                u.DiscountCouponCodeId,
                                u.Amount))
                            .ToListAsync(cancellationToken);
                        discountUsages.AddRange(usages);

                        var lines = await db.LineItems
                            .AsNoTracking()
                            .Where(li => li.LineItemType == LineItemType.Discount
                                && li.Order != null
                                && chunkIds.Contains(li.Order.InvoiceId))
                            .Select(li => new DimDiscountLineProjection(
                                li.Order!.InvoiceId,
                                li.Name,
                                li.Amount,
                                li.AmountInStoreCurrency,
                                li.ExtendedData))
                            .ToListAsync(cancellationToken);
                        discountLines.AddRange(lines);
                    }

                    // Resolve pooled bulk coupon codes back to their parent campaign/code label when Discount.Code is null
                    var pooledIds = discountUsages
                        .Where(u => u.DiscountCouponCodeId.HasValue && string.IsNullOrWhiteSpace(u.DiscountCode))
                        .Select(u => u.DiscountCouponCodeId!.Value)
                        .Distinct()
                        .ToList();
                    if (pooledIds.Count > 0)
                    {
                        Dictionary<Guid, string> couponCodes = [];
                        foreach (var chunk in pooledIds.Chunk(SqlInClauseChunkSize))
                        {
                            var cIds = chunk.ToList();
                            var rows = await db.DiscountCouponCodes
                                .AsNoTracking()
                                .Where(c => cIds.Contains(c.Id))
                                .Select(c => new { c.Id, c.Code })
                                .ToListAsync(cancellationToken);
                            foreach (var r in rows)
                            {
                                couponCodes[r.Id] = r.Code;
                            }
                        }

                        discountUsages = discountUsages.Select(u =>
                            u.DiscountCouponCodeId.HasValue &&
                            string.IsNullOrWhiteSpace(u.DiscountCode) &&
                            couponCodes.TryGetValue(u.DiscountCouponCodeId.Value, out var pooledCode)
                                ? u with { DiscountCode = pooledCode }
                                : u).ToList();
                    }
                }

                return new DimensionalRawData(
                    invoices,
                    priorRefundedInvoices,
                    orders,
                    unitsByInvoice,
                    refunds,
                    completedReturns,
                    grossDiscountLinesByInvoice,
                    storeNames,
                    defaultStoreName,
                    storeShipIncTax,
                    defaultShipIncTax,
                    marketNames,
                    primaryProviderByInvoice,
                    discountUsages,
                    discountLines);
            });
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            rawData.Invoices.Select(i => i.StoreCurrencyCode)
                .Concat(rawData.PriorRefundedInvoices.Select(i => i.StoreCurrencyCode))
                .Concat(rawData.Refunds.Select(r => r.StoreCurrencyCode))
                .Concat(rawData.CompletedReturns.Select(r => r.StoreCurrencyCode)),
            reportingCurrency,
            cancellationToken);

        var (rows, totals) = AggregateDimensionalSales(
            rawData,
            fx,
            parameters.Dimension,
            runtimeSettings.ShippingPricesIncludeTax);
        fx.LogSkipped(logger, $"Dimensional sales ({parameters.Dimension})");

        var sorted = SortDimensionalRows(rows, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        return new DimensionalSalesReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            Dimension = parameters.Dimension,
            TotalOrders = totals.Orders,
            TotalUnitsSold = totals.Units,
            TotalGrossSales = totals.Gross,
            TotalDiscounts = totals.Discounts,
            TotalReturns = totals.Returns,
            TotalNetSales = totals.Net,
            TotalShipping = totals.Shipping,
            TotalTaxes = totals.Taxes,
            TotalSales = totals.Total,
            Page = page,
            PageSize = pageSize,
            TotalItems = rows.Count,
            TotalPages = totalPages,
            Items = pagedItems
        };
    }

    public async Task<PaymentReconciliationReportDto> GetPaymentReconciliationReportAsync(
        PaymentReconciliationReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrency = runtimeSettings.StoreCurrencyCode;

        List<PaymentReconProjection> rawPayments;
        List<PaymentReconProjection> priorOpenDisputes;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (rawPayments, priorOpenDisputes) = await scope.ExecuteWithContextAsync(async db =>
            {
                // Money stays in the report when its invoice is cancelled or deleted: it was still taken, refunded or disputed
                var periodPayments = await db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && p.DateCreated >= start
                        && p.DateCreated <= end)
                    .Select(p => new PaymentReconProjection(
                        p.PaymentProviderAlias,
                        p.PaymentMethod,
                        p.PaymentType,
                        p.CaptureStatus,
                        p.IsDisputed,
                        p.DisputeStatus,
                        p.Amount,
                        p.AmountInStoreCurrency,
                        p.CurrencyCode,
                        p.Invoice.StoreCurrencyCode,
                        p.Invoice.PricingExchangeRate,
                        p.SettlementCurrencyCode,
                        p.ParentPayment != null ? p.ParentPayment.SettlementCurrencyCode : null,
                        p.SettlementExchangeRate,
                        p.SettlementAmount))
                    .ToListAsync(cancellationToken);

                // Include open disputes opened during [start, end] on payments captured in a prior period
                var priorDisputes = await db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && p.PaymentType == PaymentType.Payment
                        && p.CaptureStatus == PaymentCaptureStatus.Captured
                        && p.IsDisputed
                        && p.DateDisputedUtc.HasValue
                        && p.DateDisputedUtc.Value >= start
                        && p.DateDisputedUtc.Value <= end
                        && (p.DateCreated < start || p.DateCreated > end))
                    .Select(p => new PaymentReconProjection(
                        p.PaymentProviderAlias,
                        p.PaymentMethod,
                        p.PaymentType,
                        p.CaptureStatus,
                        p.IsDisputed,
                        p.DisputeStatus,
                        p.Amount,
                        p.AmountInStoreCurrency,
                        p.CurrencyCode,
                        p.Invoice.StoreCurrencyCode,
                        p.Invoice.PricingExchangeRate,
                        p.SettlementCurrencyCode,
                        p.ParentPayment != null ? p.ParentPayment.SettlementCurrencyCode : null,
                        p.SettlementExchangeRate,
                        p.SettlementAmount))
                    .ToListAsync(cancellationToken);

                return (periodPayments, priorDisputes);
            });
            scope.Complete();
        }

        var sourceCurrencies = rawPayments.Select(p => p.StoreCurrencyCode)
            .Concat(rawPayments.Select(p => p.SettlementCurrencyCode))
            .Concat(rawPayments.Select(p => p.ParentSettlementCurrencyCode))
            .Concat(priorOpenDisputes.Select(p => p.StoreCurrencyCode))
            .Concat(priorOpenDisputes.Select(p => p.SettlementCurrencyCode));
        var fx = await BuildReportingCurrencyConverterAsync(sourceCurrencies, reportingCurrency, cancellationToken);

        var allRows = AggregatePaymentReconciliation(rawPayments, priorOpenDisputes, fx);
        fx.LogSkipped(logger, "Payment reconciliation report");

        var availableProviders = allRows
            .Select(r => r.PaymentProviderAlias)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Select(p => new ReportFilterOptionDto { Value = p, Label = p })
            .ToList();

        var availableCurrencies = allRows
            .Select(r => r.CurrencyCode)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .Select(c => new ReportFilterOptionDto { Value = c.ToUpperInvariant(), Label = c.ToUpperInvariant() })
            .ToList();

        // Filter case-insensitively in memory for identical SQLite / SQL Server behavior
        var filteredRows = allRows.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(parameters.PaymentProviderAlias))
        {
            var alias = parameters.PaymentProviderAlias.Trim();
            filteredRows = filteredRows.Where(r => string.Equals(r.PaymentProviderAlias, alias, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode))
        {
            var cc = parameters.CurrencyCode.Trim();
            filteredRows = filteredRows.Where(r => string.Equals(r.CurrencyCode, cc, StringComparison.OrdinalIgnoreCase));
        }

        var rows = filteredRows.ToList();
        var sorted = SortPaymentReconciliationRows(rows, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        return new PaymentReconciliationReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            TotalCaptured = RoundCurrency(rows.Sum(r => r.CapturedAmount), reportingCurrency),
            TotalAuthorizedPending = RoundCurrency(rows.Sum(r => r.AuthorizedPendingAmount), reportingCurrency),
            TotalRefunded = RoundCurrency(rows.Sum(r => r.RefundedAmount), reportingCurrency),
            TotalChargedBack = RoundCurrency(rows.Sum(r => r.ChargedBackAmount), reportingCurrency),
            TotalOpenDisputes = RoundCurrency(rows.Sum(r => r.OpenDisputeAmount), reportingCurrency),
            TotalNetCollected = RoundCurrency(rows.Sum(r => r.NetCollectedAmount), reportingCurrency),
            TotalGiftCardsRedeemed = RoundCurrency(rows.Sum(r => r.GiftCardsRedeemedAmount), reportingCurrency),
            TotalExpectedStoreAmount = RoundCurrency(rows.Sum(r => r.ExpectedStoreAmount), reportingCurrency),
            TotalGrossSettledAmount = RoundCurrency(rows.Sum(r => r.GrossSettledAmount), reportingCurrency),
            TotalSettledAmount = RoundCurrency(rows.Sum(r => r.SettledAmount), reportingCurrency),
            TotalProviderFeesAmount = RoundCurrency(rows.Sum(r => r.ProviderFeesAmount), reportingCurrency),
            TotalRealizedFxVariance = RoundCurrency(rows.Sum(r => r.RealizedFxVariance), reportingCurrency),
            TotalTransactions = rows.Sum(r => r.CapturedCount + r.AuthorizedPendingCount + r.RefundCount + r.ChargebackCount),
            SettledTransactionCount = rows.Sum(r => r.SettledPaymentCount),
            AvailableProviders = availableProviders,
            AvailableCurrencies = availableCurrencies,
            Page = page,
            PageSize = pageSize,
            TotalItems = rows.Count,
            TotalPages = totalPages,
            Items = pagedItems
        };
    }

    public async Task<InventoryValuationReportDto> GetInventoryValuationReportAsync(
        InventoryValuationReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var deadStockDays = Math.Clamp(parameters.DeadStockDays, 1, 3650);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrency = runtimeSettings.StoreCurrencyCode;
        var lowStockThreshold = runtimeSettings.LowStockThreshold;

        InventoryRawData rawData;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rawData = await scope.ExecuteWithContextAsync(async db =>
            {
                var (allowedProductRootIds, allowedWarehouseIds) = await ResolveStoreCatalogAndWarehouseRestrictionsAsync(db, cancellationToken);

                if (allowedProductRootIds is { Count: 0 } || allowedWarehouseIds is { Count: 0 })
                {
                    return InventoryRawData.Empty;
                }

                var warehousesQuery = db.Warehouses.AsNoTracking();
                if (allowedWarehouseIds != null)
                {
                    warehousesQuery = warehousesQuery.Where(w => allowedWarehouseIds.Contains(w.Id));
                }

                var warehouseOptions = await warehousesQuery
                    .OrderBy(w => w.Name)
                    .Select(w => new InventoryReportWarehouseOptionDto
                    {
                        Id = w.Id,
                        Name = w.Name ?? "Warehouse",
                        Code = w.Code
                    })
                    .ToListAsync(cancellationToken);

                var pwQuery = db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => !pw.Product.ProductRoot.IsDigitalProduct);

                if (!parameters.IncludeUntracked)
                {
                    pwQuery = pwQuery.Where(pw => pw.TrackStock);
                }

                if (allowedWarehouseIds != null)
                {
                    pwQuery = pwQuery.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId));
                }

                if (allowedProductRootIds != null)
                {
                    pwQuery = pwQuery.Where(pw => allowedProductRootIds.Contains(pw.Product.ProductRootId));
                }

                if (parameters.WarehouseId.HasValue)
                {
                    var wid = parameters.WarehouseId.Value;
                    pwQuery = pwQuery.Where(pw => pw.WarehouseId == wid);
                }

                var stockRows = await pwQuery
                    .Select(pw => new InventoryStockProjection(
                        pw.ProductId,
                        pw.Product.ProductRootId,
                        pw.WarehouseId,
                        pw.Warehouse.Name ?? "Warehouse",
                        pw.Product.Sku ?? string.Empty,
                        pw.Product.ProductRoot.RootName ?? pw.Product.Name ?? string.Empty,
                        pw.Product.Name,
                        pw.Product.ProductRoot.Vendor,
                        pw.Product.ShoppingFeedBrand,
                        pw.Product.ProductRoot.ShoppingFeedBrand,
                        pw.Product.ProductRoot.ExtendedData,
                        pw.TrackStock,
                        pw.Stock,
                        pw.ReservedStock,
                        pw.ReorderPoint,
                        pw.Product.CostOfGoods,
                        pw.Product.Price,
                        pw.Product.OnSale,
                        pw.Product.PreviousPrice,
                        pw.Product.SaleStartUtc,
                        pw.Product.SaleEndUtc,
                        pw.Product.DateCreated))
                    .ToListAsync(cancellationToken);

                if (stockRows.Count == 0)
                {
                    return new InventoryRawData([], warehouseOptions, [], []);
                }

                // Aggregate sales in SQL (both int Sum() and DateTime Max() translate safely on SQLite and SQL Server without ef_min/ef_compare)
                var salesBaseQuery = db.LineItems
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                    .Where(li => li.LineItemType == LineItemType.Product
                        && li.ProductId != null
                        && li.Order != null
                        && li.Order.Invoice != null
                        && !li.Order.Invoice.IsDeleted
                        && !li.Order.Invoice.IsCancelled
                        && li.Order.Status != OrderStatus.Cancelled);

                if (parameters.WarehouseId.HasValue)
                {
                    var wid = parameters.WarehouseId.Value;
                    salesBaseQuery = salesBaseQuery.Where(li => li.Order!.WarehouseId == wid);
                }

                var stockProductIds = stockRows.Select(s => s.ProductId).Distinct().ToList();
                Dictionary<(Guid ProductId, Guid WarehouseId), int> periodSales = [];
                Dictionary<(Guid ProductId, Guid WarehouseId), DateTime> lastSoldByKey = [];

                foreach (var chunk in stockProductIds.Chunk(SqlInClauseChunkSize))
                {
                    var chunkIds = chunk.ToList();

                    var periodRows = await salesBaseQuery
                        .Where(li => chunkIds.Contains(li.ProductId!.Value)
                            && li.Order!.Invoice!.DateCreated >= start
                            && li.Order.Invoice.DateCreated <= end)
                        .GroupBy(li => new { ProductId = li.ProductId!.Value, li.Order!.WarehouseId })
                        .Select(g => new { g.Key.ProductId, g.Key.WarehouseId, Quantity = g.Sum(x => x.Quantity) })
                        .ToListAsync(cancellationToken);

                    foreach (var row in periodRows)
                    {
                        periodSales[(row.ProductId, row.WarehouseId)] = row.Quantity;
                    }

                    // Stream minimal (ProductId, WarehouseId, DateCreated) scalar tuples directly into lastSoldByKey
                    // (avoids MERCH010 SQLite Max-in-Select and avoids allocating a full historical List in RAM)
                    var lastSoldStream = salesBaseQuery
                        .Where(li => chunkIds.Contains(li.ProductId!.Value))
                        .Select(li => new
                        {
                            ProductId = li.ProductId!.Value,
                            li.Order!.WarehouseId,
                            li.Order.Invoice!.DateCreated
                        })
                        .AsAsyncEnumerable();

                    await foreach (var row in lastSoldStream.WithCancellation(cancellationToken))
                    {
                        var key = (row.ProductId, row.WarehouseId);
                        if (!lastSoldByKey.TryGetValue(key, out var existing) || row.DateCreated > existing)
                        {
                            lastSoldByKey[key] = row.DateCreated;
                        }
                    }
                }

                return new InventoryRawData(stockRows, warehouseOptions, periodSales, lastSoldByKey);
            });
            scope.Complete();
        }

        var periodDays = Math.Max(1, (end.Date - start.Date).Days + 1);
        var referenceUtc = end.Date < DateTime.UtcNow.Date ? end.Date : DateTime.UtcNow.Date;
        var allRows = BuildInventoryValuationRows(rawData, reportingCurrency, lowStockThreshold, deadStockDays, periodDays, referenceUtc);

        // Apply text search before summary counts so summary matches searched inventory
        if (!string.IsNullOrWhiteSpace(parameters.Search))
        {
            var term = parameters.Search.Trim();
            allRows = allRows.Where(r =>
                r.Sku.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.ProductName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (r.VariantName?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || r.WarehouseName.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (r.Vendor?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        // Compute financial valuation & stock KPIs strictly across tracked rows so untracked stock never inflates asset totals
        var trackedRows = allRows.Where(r => r.TrackStock).ToList();
        var totalCostValue = RoundCurrency(trackedRows.Sum(r => r.InventoryCostValue), reportingCurrency);
        var totalRetailValue = RoundCurrency(trackedRows.Sum(r => r.InventoryRetailValue), reportingCurrency);
        var totalUnitsSold = trackedRows.Sum(r => r.UnitsSoldInPeriod);
        var totalOnHand = trackedRows.Sum(r => Math.Max(0, r.OnHand));
        var totalReserved = trackedRows.Sum(r => r.Reserved);
        var totalAvailable = trackedRows.Sum(r => Math.Max(0, r.Available));
        var totalBackordered = trackedRows.Sum(r => r.Available < 0 ? Math.Abs(r.Available) : 0);
        var avgSellThrough = (totalUnitsSold + totalOnHand) > 0
            ? Math.Round((decimal)totalUnitsSold / (totalUnitsSold + totalOnHand) * 100m, 2)
            : 0m;
        var lowStockCount = trackedRows.Count(r => r.IsLowStock);
        var outOfStockCount = trackedRows.Count(r => r.IsOutOfStock);
        var deadStockRows = trackedRows.Where(r => r.IsDeadStock).ToList();
        var deadStockCount = deadStockRows.Count;
        var deadStockCostValue = RoundCurrency(deadStockRows.Sum(r => r.InventoryCostValue), reportingCurrency);

        // Apply health filter
        var filtered = parameters.Filter switch
        {
            InventoryHealthFilter.LowStock => trackedRows.Where(r => r.IsLowStock).ToList(),
            InventoryHealthFilter.OutOfStock => trackedRows.Where(r => r.IsOutOfStock).ToList(),
            InventoryHealthFilter.DeadStock => deadStockRows,
            InventoryHealthFilter.Healthy => trackedRows.Where(r => r.HealthStatus == "Healthy").ToList(),
            _ => allRows
        };

        // Compute filtered totals across ALL filtered rows BEFORE pagination
        var filteredTracked = filtered.Where(r => r.TrackStock).ToList();
        var filteredTotalOnHand = filteredTracked.Sum(r => Math.Max(0, r.OnHand));
        var filteredTotalReserved = filteredTracked.Sum(r => r.Reserved);
        var filteredTotalAvailable = filteredTracked.Sum(r => Math.Max(0, r.Available));
        var filteredTotalCostValue = RoundCurrency(filteredTracked.Sum(r => r.InventoryCostValue), reportingCurrency);
        var filteredTotalRetailValue = RoundCurrency(filteredTracked.Sum(r => r.InventoryRetailValue), reportingCurrency);
        var filteredTotalUnitsSold = filteredTracked.Sum(r => r.UnitsSoldInPeriod);
        var filteredAvgSellThrough = (filteredTotalUnitsSold + filteredTotalOnHand) > 0
            ? Math.Round((decimal)filteredTotalUnitsSold / (filteredTotalUnitsSold + filteredTotalOnHand) * 100m, 2)
            : 0m;

        var sorted = SortInventoryRows(filtered, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        return new InventoryValuationReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            Filter = parameters.Filter,
            DeadStockDays = deadStockDays,
            LowStockThreshold = lowStockThreshold,
            TotalSkus = trackedRows.Count,
            TotalOnHandUnits = totalOnHand,
            TotalReservedUnits = totalReserved,
            TotalAvailableUnits = totalAvailable,
            TotalBackorderedUnits = totalBackordered,
            TotalInventoryCostValue = totalCostValue,
            TotalInventoryRetailValue = totalRetailValue,
            AverageSellThroughRatePercent = avgSellThrough,
            LowStockCount = lowStockCount,
            OutOfStockCount = outOfStockCount,
            DeadStockCount = deadStockCount,
            DeadStockCostValue = deadStockCostValue,
            FilteredTotalOnHandUnits = filteredTotalOnHand,
            FilteredTotalReservedUnits = filteredTotalReserved,
            FilteredTotalAvailableUnits = filteredTotalAvailable,
            FilteredTotalInventoryCostValue = filteredTotalCostValue,
            FilteredTotalInventoryRetailValue = filteredTotalRetailValue,
            FilteredTotalUnitsSold = filteredTotalUnitsSold,
            FilteredAverageSellThroughRatePercent = filteredAvgSellThrough,
            Warehouses = rawData.Warehouses,
            Page = page,
            PageSize = pageSize,
            TotalItems = filtered.Count,
            TotalPages = totalPages,
            Items = pagedItems
        };
    }

    public async Task<CustomerCohortReportDto> GetCustomerCohortReportAsync(
        CustomerCohortReportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var (start, end) = NormalizeDateRange(parameters.StartDate, parameters.EndDate);
        var maxCohortMonths = Math.Clamp(parameters.MaxCohortMonths, 1, 24);
        var runtimeSettings = await GetRuntimeMerchelloSettingsAsync(cancellationToken);
        var reportingCurrency = runtimeSettings.StoreCurrencyCode;

        // Scope 1: fetch distinct store currencies (small scalar list) so FX converter can be built outside EFCoreScope
        List<string> distinctCurrencies;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            distinctCurrencies = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated <= end)
                    .Select(i => i.StoreCurrencyCode)
                    .Distinct()
                    .ToListAsync(cancellationToken));
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            distinctCurrencies,
            reportingCurrency,
            cancellationToken);

        // Scope 2: stream historical invoices into per-customer accumulators, then take off the refunds, chargebacks and store-credit RMAs
        // (avoids materializing the entire historical Invoices table into RAM)
        var customerRecords = new Dictionary<string, CustomerHistoryAccumulator>(StringComparer.OrdinalIgnoreCase);
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                var invoicesUntilEnd = db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated <= end);
                var giftCards = await SoldGiftCards.LoadAsync(db, invoicesUntilEnd, cancellationToken);
                var invoiceStream = invoicesUntilEnd
                    .Select(i => new CohortInvoiceProjection(
                        i.Id,
                        i.CustomerId,
                        i.BillingAddress.Email,
                        i.DateCreated,
                        i.SubTotal,
                        i.SubTotalInStoreCurrency,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate))
                    .AsAsyncEnumerable();

                await foreach (var invoice in invoiceStream.WithCancellation(cancellationToken))
                {
                    // Who only bought gift cards has not bought from the shop yet
                    if (giftCards.IsOnlyCards(invoice.InvoiceId, invoice.SubTotal))
                    {
                        continue;
                    }

                    var inv = invoice.Without(giftCards);
                    var invStoreCurr = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode) ? reportingCurrency : inv.StoreCurrencyCode;
                    var amount = ResolveReportingAmount(
                        inv.CurrencyCode, invStoreCurr, inv.PricingExchangeRate,
                        inv.TotalInStoreCurrency, inv.Total, fx, recordSkipped: true);
                    if (!amount.HasValue)
                    {
                        continue;
                    }

                    var customerKey = ResolveCohortCustomerKey(inv.CustomerId, inv.Email, inv.InvoiceId);
                    if (!customerRecords.TryGetValue(customerKey, out var acc))
                    {
                        acc = new CustomerHistoryAccumulator(inv.DateCreated);
                        customerRecords[customerKey] = acc;
                    }

                    if (inv.DateCreated < acc.FirstOrderUtc)
                    {
                        acc.FirstOrderUtc = inv.DateCreated;
                    }

                    acc.LifetimeRevenue += amount.Value;
                    acc.LifetimeOrderCount++;

                    var monthKey = new DateTime(inv.DateCreated.Year, inv.DateCreated.Month, 1, 0, 0, 0, DateTimeKind.Utc);
                    acc.MonthlyRevenue[monthKey] = acc.MonthlyRevenue.GetValueOrDefault(monthKey, 0m) + amount.Value;

                    if (inv.DateCreated >= start && inv.DateCreated <= end)
                    {
                        acc.PeriodRevenue += amount.Value;
                        acc.PeriodOrderCount++;
                    }
                }

                // Subtract successful refunds & lost chargebacks (attributed to the parent invoice's customer & month)
                var refunds = await db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund || p.PaymentType == PaymentType.Chargeback)
                        && !p.Invoice.IsDeleted && !p.Invoice.IsCancelled
                        && p.DateCreated <= end
                        && p.Invoice.DateCreated <= end)
                    .Select(p => new CohortRefundProjection(
                        p.Id,
                        p.InvoiceId,
                        p.Invoice.CustomerId,
                        p.Invoice.BillingAddress.Email,
                        p.Invoice.DateCreated,
                        p.Amount,
                        p.AmountInStoreCurrency,
                        string.IsNullOrEmpty(p.Invoice.CurrencyCode) ? p.CurrencyCode : p.Invoice.CurrencyCode,
                        p.Invoice.StoreCurrencyCode,
                        p.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                // Subtract completed store-credit RMA settlements without a Payment refund row
                var storeCredits = await db.Returns
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, r => r.StoreId)
                    .Where(r => r.Status == ReturnStatus.Completed
                        && r.DateCompleted.HasValue
                        && r.DateCompleted.Value <= end
                        && r.GiftCardId.HasValue
                        && !r.RefundPaymentId.HasValue
                        && r.Invoice != null
                        && !r.Invoice.IsDeleted
                        && !r.Invoice.IsCancelled
                        && r.Invoice.DateCreated <= end)
                    .Select(r => new CohortRefundProjection(
                        r.Id,
                        r.InvoiceId,
                        r.Invoice!.CustomerId,
                        r.Invoice.BillingAddress.Email,
                        r.Invoice.DateCreated,
                        r.RefundAmount,
                        r.RefundAmountInStoreCurrency,
                        string.IsNullOrEmpty(r.CurrencyCode) ? r.Invoice.CurrencyCode : r.CurrencyCode,
                        r.Invoice.StoreCurrencyCode,
                        r.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

                refunds.AddRange(storeCredits.Where(c => c.Amount > 0m));
                var returnedSales = await ReturnedSales.LoadAsync(db, refunds.Select(r => r.InvoiceId), cancellationToken, separateGiftCards: true);
                foreach (var refund in refunds)
                {
                    var (amount, inStoreCurrency) = returnedSales.Get(refund.Id, refund.Amount, refund.AmountInStoreCurrency, refund.StoreCurrencyCode);
                    ApplyCohortRefundAdjustment(
                        customerRecords,
                        refund with { Amount = amount, AmountInStoreCurrency = inStoreCurrency },
                        fx, start, end, reportingCurrency);
                }

                return 0;
            });
            scope.Complete();
        }

        var result = BuildCustomerCohortReport(customerRecords, start, end, maxCohortMonths, reportingCurrency);
        fx.LogSkipped(logger, "Customer LTV & cohort report");
        return result;
    }

    /// <summary>
    /// The same refunds and store credits, with only the part that takes back a sale.
    /// </summary>
    private static async Task<(List<DimRefundProjection> Refunds, List<DimCompletedReturnProjection> Returns)> KeepReturnedSalesAsync(
        MerchelloDbContext db,
        List<DimRefundProjection> refunds,
        List<DimCompletedReturnProjection> returns,
        CancellationToken cancellationToken)
    {
        var returnedSales = await ReturnedSales.LoadAsync(
            db,
            refunds.Select(r => r.InvoiceId).Concat(returns.Where(r => r.IsStoreCreditWithoutPayment).Select(r => r.InvoiceId)),
            cancellationToken,
            separateGiftCards: true);
        return (
            refunds.ConvertAll(r =>
            {
                var (amount, inStoreCurrency) = returnedSales.Get(r.Id, r.Amount, r.AmountInStoreCurrency, r.StoreCurrencyCode);
                return r with { Amount = amount, AmountInStoreCurrency = inStoreCurrency };
            }),
            returns.ConvertAll(r =>
            {
                var (amount, inStoreCurrency) = returnedSales.Get(r.Id, r.RefundAmount, r.RefundAmountInStoreCurrency, r.StoreCurrencyCode);
                return r with { RefundAmount = amount, RefundAmountInStoreCurrency = inStoreCurrency };
            }));
    }

    // =========================================================================
    // Tax Liability Aggregation
    // =========================================================================

    private (List<(TaxLiabilityRowDto Row, HashSet<Guid> InvoiceIds)> Entries, List<string> AvailableCountries) AggregateTaxLiability(
        TaxLiabilityRawData raw,
        ReportingCurrencyConverter fx,
        MerchelloSettings runtimeSettings)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        var ordersByInvoice = raw.Orders.GroupBy(o => o.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var linesByInvoice = raw.LineItems.GroupBy(li => li.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var refundsByInvoice = raw.Refunds.GroupBy(r => r.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var storeCreditsByInvoice = raw.StoreCreditReturns.GroupBy(r => r.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());

        var buckets = new Dictionary<TaxBucketKey, TaxBucketAccumulator>();
        var countries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var inv in raw.Invoices)
        {
            var invStoreCurrency = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode)
                ? reportingCurrency
                : inv.StoreCurrencyCode;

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

            var invSubTotal = ToReporting(inv.SubTotalInStoreCurrency, inv.SubTotal);
            var invDiscount = ToReporting(inv.DiscountInStoreCurrency, inv.Discount);
            var invTax = ToReporting(inv.TaxInStoreCurrency, inv.Tax);
            var invTotal = ToReporting(inv.TotalInStoreCurrency, inv.Total);
            var invPaymentFee = inv.PaymentFee.HasValue || inv.PaymentFeeInStoreCurrency.HasValue
                ? ToReporting(inv.PaymentFeeInStoreCurrency, inv.PaymentFee ?? 0m)
                : 0m;

            var invOrders = ordersByInvoice.GetValueOrDefault(inv.Id) ?? [];
            var orderShipping = 0m;
            foreach (var order in invOrders)
            {
                orderShipping += ToReporting(order.ShippingCostInStoreCurrency, order.ShippingCost);
            }

            if (isUnconvertible)
            {
                RecordUnconvertibleInvoice(fx, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, inv.TotalInStoreCurrency, inv.Total);
                continue;
            }

            var storeConfig = inv.StoreId is Guid sid && raw.StoreConfigs.TryGetValue(sid, out var cfg)
                ? cfg
                : raw.DefaultStoreConfig;
            var taxSource = storeConfig?.TaxCalculationSource ?? runtimeSettings.TaxCalculationSource;
            var storeShipFlag = storeConfig?.ShippingPricesIncludeTax ?? runtimeSettings.ShippingPricesIncludeTax;

            var (countryCode, countryName, regionCode, regionName) = ResolveTaxJurisdiction(
                inv, invOrders, storeConfig, raw.WarehouseOrigins, taxSource, runtimeSettings);

            if (!string.Equals(countryCode, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
            {
                countries.Add(countryCode);
            }

            var isTaxExempt = TryReadExtendedBool(inv.ExtendedData, Constants.ExtendedDataKeys.IsTaxExempt, out var exemptFlag) && exemptFlag;
            var exemptionNumber = ReadExtendedString(inv.ExtendedData, Constants.ExtendedDataKeys.TaxExemptionNumber);
            var explicitReverseCharge = TryReadExtendedBool(inv.ExtendedData, Constants.ExtendedDataKeys.IsReverseCharge, out var rcFlag) && rcFlag;
            var isReverseCharge = explicitReverseCharge || (isTaxExempt && !string.IsNullOrWhiteSpace(exemptionNumber));

            var invoiceLines = linesByInvoice.GetValueOrDefault(inv.Id) ?? [];
            var productLines = invoiceLines
                .Where(l => l.LineItemType != LineItemType.Discount && l.LineItemType != LineItemType.PaymentFee)
                .ToList();
            var paymentFeeLines = invoiceLines.Where(l => l.LineItemType == LineItemType.PaymentFee).ToList();
            var discountLines = invoiceLines.Where(l => l.LineItemType == LineItemType.Discount).ToList();

            var (shippingDiscount, paymentFeeDiscount, productDiscountLines) = ClassifyNonProductDiscounts(
                discountLines, invDiscount, orderShipping, ToReporting);
            var productDiscount = Math.Max(0m, invDiscount - shippingDiscount - paymentFeeDiscount);
            var effectiveOrderShipping = Math.Max(0m, orderShipping - shippingDiscount);

            var invoiceBucketContributions = new List<(TaxBucketKey Key, decimal Net, decimal Taxable, decimal Exempt, decimal Tax)>();
            var giftCards = 0m;

            if (productLines.Count > 0)
            {
                // Allocate product discounts to lines (those of one line first, then proportional)
                var lineTaxBases = productLines
                    .Select(line => LineTaxBasis.Create(line.ExtendedData, line.LineItemType, line.IsTaxable, line.TaxRate, inv.PricesIncludeTax))
                    .ToArray();
                var lineGrossList = new List<(TaxLineItemProjection Line, decimal Gross)>(productLines.Count);
                foreach (var line in productLines)
                {
                    var lineGross = ToReportingLineTotal(
                        inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, line.Amount, line.Quantity, ToReporting(line.AmountInStoreCurrency, line.Amount), fx);
                    lineGrossList.Add((line, lineGross * lineTaxBases[lineGrossList.Count].AddedTaxFactor));
                }

                var allocatedDiscounts = AllocateLineDiscounts(lineGrossList, lineTaxBases, productDiscountLines, productDiscount, inv, invStoreCurrency, fx);
                var vatStripRatios = ResolveVatStripRatios(
                    inv,
                    lineTaxBases,
                    lineGrossList.Select((x, idx) => Math.Max(0m, x.Gross - allocatedDiscounts[idx])).ToList(),
                    ToReporting(null, inv.AdjustedSubTotal),
                    isTaxExempt || isReverseCharge);

                for (var idx = 0; idx < lineGrossList.Count; idx++)
                {
                    var (line, lineGross) = lineGrossList[idx];
                    var postDiscount = Math.Max(0m, (lineGross - allocatedDiscounts[idx]) * vatStripRatios[idx]);
                    if (line.LineItemType == LineItemType.GiftCard)
                    {
                        // A sold card takes its share of the discounts, but it is no sale
                        giftCards += postDiscount;
                        continue;
                    }

                    var taxGroupId = line.TaxGroupId is Guid tgId && tgId != Guid.Empty
                        ? tgId
                        : (line.ProductId.HasValue && raw.ProductTaxGroups.TryGetValue(line.ProductId.Value, out var fallbackTg)
                            ? (Guid?)fallbackTg
                            : null);
                    var taxGroupName = taxGroupId.HasValue && raw.TaxGroupNames.TryGetValue(taxGroupId.Value, out var tgName)
                        ? tgName
                        : (ReadExtendedString(line.ExtendedData, Constants.ExtendedDataKeys.TaxGroupName) ?? "Standard");

                    decimal lineNet;
                    decimal lineTax;
                    decimal effectiveRate;
                    string status;

                    if (isReverseCharge || isTaxExempt)
                    {
                        lineNet = RoundCurrency(postDiscount, reportingCurrency);
                        lineTax = 0m;
                        effectiveRate = 0m;
                        status = isReverseCharge ? "ReverseCharge" : "TaxExempt";
                    }
                    else if (!line.IsTaxable || line.TaxRate <= 0m)
                    {
                        lineNet = RoundCurrency(postDiscount, reportingCurrency);
                        lineTax = 0m;
                        effectiveRate = 0m;
                        status = "ZeroRated";
                    }
                    else
                    {
                        effectiveRate = Math.Round(line.TaxRate, 4);
                        if (inv.PricesIncludeTax)
                        {
                            lineNet = RoundCurrency(postDiscount / (1m + (effectiveRate / 100m)), reportingCurrency);
                            lineTax = RoundCurrency(postDiscount - lineNet, reportingCurrency);
                        }
                        else
                        {
                            lineNet = RoundCurrency(postDiscount, reportingCurrency);
                            lineTax = RoundCurrency(lineNet * (effectiveRate / 100m), reportingCurrency);
                        }
                        status = "Taxable";
                    }

                    var key = new TaxBucketKey(countryCode, countryName, regionCode, regionName, taxGroupId, taxGroupName, effectiveRate, status, isReverseCharge, isTaxExempt);
                    invoiceBucketContributions.Add((
                        key,
                        lineNet,
                        status == "Taxable" ? lineNet : 0m,
                        status != "Taxable" ? lineNet : 0m,
                        lineTax));
                }
            }
            else
            {
                // Fallback for legacy/synthetic invoices without LineItems. An invoice with only gift cards has lines.
                var grossNetBase = Math.Max(0m, invSubTotal - productDiscount);
                var status = isReverseCharge ? "ReverseCharge"
                    : isTaxExempt ? "TaxExempt"
                    : invTax > 0m ? "Taxable"
                    : "ZeroRated";

                var netVal = inv.PricesIncludeTax && invTax > 0m
                    ? Math.Max(0m, grossNetBase - invTax)
                    : grossNetBase;
                var rate = netVal > 0m && invTax > 0m ? Math.Round(invTax / netVal * 100m, 2) : 0m;
                var key = new TaxBucketKey(countryCode, countryName, regionCode, regionName, null, "General", rate, status, isReverseCharge, isTaxExempt);
                invoiceBucketContributions.Add((
                    key,
                    RoundCurrency(netVal, reportingCurrency),
                    status == "Taxable" ? RoundCurrency(netVal, reportingCurrency) : 0m,
                    status != "Taxable" ? RoundCurrency(netVal, reportingCurrency) : 0m,
                    RoundCurrency(invTax, reportingCurrency)));
            }

            // Payment fee contribution (explicit LineItemType.PaymentFee lines evaluated before shipping fallback
            // so their tax is attributed to their own tax bucket rather than leaking into shipping/Tax Adjustment).
            if (paymentFeeLines.Count > 0)
            {
                var feeEntries = new List<(TaxLineItemProjection Line, decimal Gross)>(paymentFeeLines.Count);
                foreach (var feeLine in paymentFeeLines)
                {
                    var feeAmt = Math.Max(0m, ToReporting(feeLine.AmountInStoreCurrency, feeLine.Amount) * Math.Max(1, feeLine.Quantity));
                    if (feeAmt > 0m)
                    {
                        feeEntries.Add((feeLine, feeAmt));
                    }
                }

                var rawFeeSum = feeEntries.Sum(e => e.Gross);
                var feeDiscountScale = rawFeeSum > 0m && paymentFeeDiscount > 0m
                    ? Math.Max(0m, rawFeeSum - paymentFeeDiscount) / rawFeeSum
                    : 1m;

                foreach (var (feeLine, feeGross) in feeEntries)
                {
                    var feeNet = RoundCurrency(feeGross * feeDiscountScale, reportingCurrency);
                    if (feeNet <= 0m)
                    {
                        continue;
                    }

                    var feeTaxGroupId = feeLine.TaxGroupId is Guid fTgId && fTgId != Guid.Empty
                        ? (Guid?)fTgId
                        : null;
                    var feeTaxGroupName = feeTaxGroupId.HasValue && raw.TaxGroupNames.TryGetValue(feeTaxGroupId.Value, out var fTgName)
                        ? fTgName
                        : (ReadExtendedString(feeLine.ExtendedData, Constants.ExtendedDataKeys.TaxGroupName) ?? "Payment Fee");

                    decimal feeTax;
                    decimal feeRate;
                    string feeStatus;
                    if (isReverseCharge || isTaxExempt)
                    {
                        feeTax = 0m;
                        feeRate = 0m;
                        feeStatus = isReverseCharge ? "ReverseCharge" : "TaxExempt";
                    }
                    else if (!feeLine.IsTaxable || feeLine.TaxRate <= 0m)
                    {
                        feeTax = 0m;
                        feeRate = 0m;
                        feeStatus = "ZeroRated";
                    }
                    else
                    {
                        feeRate = Math.Round(feeLine.TaxRate, 4);
                        feeTax = RoundCurrency(feeNet * (feeRate / 100m), reportingCurrency);
                        feeStatus = "Taxable";
                    }

                    var feeKey = new TaxBucketKey(countryCode, countryName, regionCode, regionName, feeTaxGroupId, feeTaxGroupName, feeRate, feeStatus, isReverseCharge, isTaxExempt);
                    invoiceBucketContributions.Add((
                        feeKey,
                        feeNet,
                        feeStatus == "Taxable" ? feeNet : 0m,
                        feeStatus != "Taxable" ? feeNet : 0m,
                        feeTax));
                }
            }

            // Shipping contribution (after subtracting FreeShipping discounts)
            if (effectiveOrderShipping > 0m)
            {
                var shippingIncTax = InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(inv.ExtendedData, storeShipFlag);

                var hasEffRate = TryReadExtendedDecimal(inv.ExtendedData, Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var effShipRate) && effShipRate > 0m;

                decimal shipNet;
                decimal shipTax;
                decimal shipRate;
                string shipStatus;

                if (isReverseCharge || isTaxExempt)
                {
                    shipNet = RoundCurrency(effectiveOrderShipping, reportingCurrency);
                    shipTax = 0m;
                    shipRate = 0m;
                    shipStatus = isReverseCharge ? "ReverseCharge" : "TaxExempt";
                }
                else if (hasEffRate)
                {
                    shipRate = Math.Round(effShipRate, 4);
                    if (shippingIncTax)
                    {
                        shipNet = RoundCurrency(effectiveOrderShipping / (1m + (shipRate / 100m)), reportingCurrency);
                        shipTax = RoundCurrency(effectiveOrderShipping - shipNet, reportingCurrency);
                    }
                    else
                    {
                        shipNet = RoundCurrency(effectiveOrderShipping, reportingCurrency);
                        shipTax = RoundCurrency(shipNet * (shipRate / 100m), reportingCurrency);
                    }
                    shipStatus = "Taxable";
                }
                else
                {
                    // EffectiveShippingTaxRate was not stamped: check if unexplained remaining Invoice.Tax belongs to shipping
                    var productTaxSum = invoiceBucketContributions.Sum(c => c.Tax);
                    var remainingTax = RoundCurrency(invTax - productTaxSum, reportingCurrency);
                    var roundingTolerance = Math.Max(0.02m, productLines.Count * 0.01m);
                    var hasTaxableProduct = invoiceBucketContributions.Any(c => c.Key.TaxStatus == "Taxable");

                    if (remainingTax > roundingTolerance || (!hasTaxableProduct && remainingTax > 0m))
                    {
                        if (shippingIncTax)
                        {
                            shipTax = Math.Min(remainingTax, effectiveOrderShipping);
                            shipNet = RoundCurrency(effectiveOrderShipping - shipTax, reportingCurrency);
                        }
                        else
                        {
                            shipNet = RoundCurrency(effectiveOrderShipping, reportingCurrency);
                            shipTax = remainingTax;
                        }
                        shipRate = shipNet > 0m ? Math.Round(shipTax / shipNet * 100m, 4) : 0m;
                        shipStatus = "Taxable";
                    }
                    else
                    {
                        shipNet = RoundCurrency(effectiveOrderShipping, reportingCurrency);
                        shipTax = 0m;
                        shipRate = 0m;
                        shipStatus = "ZeroRated";
                    }
                }

                var shipKey = new TaxBucketKey(countryCode, countryName, regionCode, regionName, null, "Shipping", shipRate, shipStatus, isReverseCharge, isTaxExempt);
                invoiceBucketContributions.Add((
                    shipKey,
                    shipNet,
                    shipStatus == "Taxable" ? shipNet : 0m,
                    shipStatus != "Taxable" ? shipNet : 0m,
                    shipTax));
            }

            // Synthetic payment fee fallback when Invoice.PaymentFee is populated without LineItemType.PaymentFee rows
            if (paymentFeeLines.Count == 0 && invPaymentFee > 0m)
            {
                var effectiveFee = RoundCurrency(Math.Max(0m, invPaymentFee - paymentFeeDiscount), reportingCurrency);
                if (effectiveFee > 0m)
                {
                    var existingTaxSum = invoiceBucketContributions.Sum(c => c.Tax);
                    var remainingFeeTax = RoundCurrency(invTax - existingTaxSum, reportingCurrency);
                    var feeRoundingTol = Math.Max(0.02m, productLines.Count * 0.01m);

                    decimal feeTax;
                    decimal feeRate;
                    string feeStatus;
                    if (isReverseCharge || isTaxExempt)
                    {
                        feeTax = 0m;
                        feeRate = 0m;
                        feeStatus = isReverseCharge ? "ReverseCharge" : "TaxExempt";
                    }
                    else if (remainingFeeTax > feeRoundingTol)
                    {
                        feeTax = remainingFeeTax;
                        feeRate = Math.Round(feeTax / effectiveFee * 100m, 4);
                        feeStatus = "Taxable";
                    }
                    else
                    {
                        feeTax = 0m;
                        feeRate = 0m;
                        feeStatus = "ZeroRated";
                    }

                    var feeKey = new TaxBucketKey(countryCode, countryName, regionCode, regionName, null, "Payment Fee", feeRate, feeStatus, isReverseCharge, isTaxExempt);
                    invoiceBucketContributions.Add((
                        feeKey,
                        effectiveFee,
                        feeStatus == "Taxable" ? effectiveFee : 0m,
                        feeStatus != "Taxable" ? effectiveFee : 0m,
                        feeTax));
                }
            }

            // Reconcile minor rounding remainder with authoritative Invoice.Tax
            var computedTaxSum = invoiceBucketContributions.Sum(c => c.Tax);
            var taxDiff = RoundCurrency(invTax - computedTaxSum, reportingCurrency);
            if (taxDiff != 0m)
            {
                var targetIndex = -1;
                var maxTaxable = -1m;
                for (var idx = 0; idx < invoiceBucketContributions.Count; idx++)
                {
                    if (invoiceBucketContributions[idx].Taxable > maxTaxable && invoiceBucketContributions[idx].Key.TaxStatus == "Taxable")
                    {
                        maxTaxable = invoiceBucketContributions[idx].Taxable;
                        targetIndex = idx;
                    }
                }

                if (targetIndex >= 0)
                {
                    var item = invoiceBucketContributions[targetIndex];
                    var adjustedTax = Math.Max(0m, item.Tax + taxDiff);
                    invoiceBucketContributions[targetIndex] = (item.Key, item.Net, item.Taxable, item.Exempt, adjustedTax);
                }
                else if (taxDiff > 0m)
                {
                    var adjKey = new TaxBucketKey(countryCode, countryName, regionCode, regionName, null, "Tax Adjustment", 0m, "Taxable", false, false);
                    invoiceBucketContributions.Add((adjKey, 0m, 0m, 0m, taxDiff));
                }
            }

            if (IsForeignCurrency(inv.CurrencyCode, invStoreCurrency) || IsForeignCurrency(invStoreCurrency, reportingCurrency))
            {
                ReconcileConvertedNetSales(invoiceBucketContributions, invTotal - giftCards - invTax, reportingCurrency);
            }

            // Add positive sales contributions only for invoices created within [start, end]
            if (raw.PeriodInvoiceIds.Contains(inv.Id))
            {
                foreach (var contrib in invoiceBucketContributions)
                {
                    if (!buckets.TryGetValue(contrib.Key, out var acc))
                    {
                        acc = new TaxBucketAccumulator();
                        buckets[contrib.Key] = acc;
                    }

                    acc.InvoiceIds.Add(inv.Id);
                    acc.NetSales += contrib.Net;
                    acc.TaxableSales += contrib.Taxable;
                    acc.ExemptSales += contrib.Exempt;
                    acc.TaxCollected += contrib.Tax;
                }
            }

            // Deduct proportional tax & sales for successful refunds, chargebacks, and store-credit RMAs dated within [start, end]
            var periodRefundTotal = 0m;
            if (refundsByInvoice.TryGetValue(inv.Id, out var invRefunds))
            {
                foreach (var r in invRefunds)
                {
                    var rStore = string.IsNullOrWhiteSpace(r.StoreCurrencyCode) ? reportingCurrency : r.StoreCurrencyCode;
                    var rAmt = ResolveReportingAmount(r.CurrencyCode, rStore, r.PricingExchangeRate, r.AmountInStoreCurrency, r.Amount, fx, recordSkipped: true);
                    if (rAmt.HasValue)
                    {
                        periodRefundTotal += Math.Abs(rAmt.Value);
                    }
                }
            }

            if (storeCreditsByInvoice.TryGetValue(inv.Id, out var invCredits))
            {
                foreach (var c in invCredits)
                {
                    if (c.RefundAmount <= 0m) continue;
                    var cStore = string.IsNullOrWhiteSpace(c.StoreCurrencyCode) ? reportingCurrency : c.StoreCurrencyCode;
                    var cAmt = ResolveReportingAmount(c.CurrencyCode, cStore, c.PricingExchangeRate, c.RefundAmountInStoreCurrency, c.RefundAmount, fx, recordSkipped: true);
                    if (cAmt.HasValue)
                    {
                        periodRefundTotal += Math.Abs(cAmt.Value);
                    }
                }
            }

            if (periodRefundTotal > 0m && invoiceBucketContributions.Count > 0)
            {
                var contribGrossSum = invoiceBucketContributions.Sum(c => c.Net + c.Tax);
                var denom = Math.Max(contribGrossSum, invTotal - giftCards);
                var refundRatio = denom > 0m ? Math.Min(1m, periodRefundTotal / denom) : 0m;

                if (refundRatio > 0m)
                {
                    foreach (var contrib in invoiceBucketContributions)
                    {
                        if (!buckets.TryGetValue(contrib.Key, out var acc))
                        {
                            acc = new TaxBucketAccumulator();
                            buckets[contrib.Key] = acc;
                        }

                        acc.InvoiceIds.Add(inv.Id);
                        acc.NetSales -= contrib.Net * refundRatio;
                        acc.TaxableSales -= contrib.Taxable * refundRatio;
                        acc.ExemptSales -= contrib.Exempt * refundRatio;
                        acc.TaxCollected -= contrib.Tax * refundRatio;
                    }
                }
            }
        }

        var entries = buckets.Select(kv =>
        {
            var net = RoundCurrency(kv.Value.NetSales, reportingCurrency);
            var taxable = RoundCurrency(kv.Value.TaxableSales, reportingCurrency);
            var exempt = RoundCurrency(kv.Value.ExemptSales, reportingCurrency);
            var tax = RoundCurrency(kv.Value.TaxCollected, reportingCurrency);
            var row = new TaxLiabilityRowDto
            {
                CountryCode = kv.Key.CountryCode,
                CountryName = kv.Key.CountryName,
                RegionCode = kv.Key.RegionCode,
                RegionName = kv.Key.RegionName,
                TaxGroupId = kv.Key.TaxGroupId,
                TaxGroupName = kv.Key.TaxGroupName,
                TaxRate = kv.Key.TaxRate,
                TaxStatus = kv.Key.TaxStatus,
                IsReverseCharge = kv.Key.IsReverseCharge,
                IsTaxExempt = kv.Key.IsTaxExempt,
                InvoiceCount = kv.Value.InvoiceIds.Count,
                NetSales = net,
                TaxableSales = taxable,
                ExemptSales = exempt,
                TaxCollected = tax,
                GrossTotal = RoundCurrency(net + tax, reportingCurrency)
            };
            return (Row: row, kv.Value.InvoiceIds);
        }).ToList();

        var sortedCountries = countries.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        return (entries, sortedCountries);
    }

    private static (string CountryCode, string CountryName, string RegionCode, string RegionName) ResolveTaxJurisdiction(
        TaxInvoiceProjection inv,
        List<TaxOrderProjection> invOrders,
        TaxStoreConfigProjection? storeConfig,
        Dictionary<Guid, TaxOriginAddressProjection> warehouseOrigins,
        TaxCalculationSource taxSource,
        MerchelloSettings runtimeSettings)
    {
        if (taxSource == TaxCalculationSource.Origin)
        {
            var originWarehouseId = invOrders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId
                ?? storeConfig?.DefaultWarehouseId;
            if (originWarehouseId.HasValue &&
                warehouseOrigins.TryGetValue(originWarehouseId.Value, out var wh) &&
                !string.IsNullOrWhiteSpace(wh.CountryCode))
            {
                var cc = wh.CountryCode.Trim().ToUpperInvariant();
                var cn = !string.IsNullOrWhiteSpace(wh.Country) ? wh.Country.Trim() : cc;
                var rc = !string.IsNullOrWhiteSpace(wh.RegionCode) ? wh.RegionCode.Trim().ToUpperInvariant() : string.Empty;
                var rn = !string.IsNullOrWhiteSpace(wh.RegionName) ? wh.RegionName.Trim() : rc;
                return (cc, cn, rc, rn);
            }

            var fallbackOriginCountry = !string.IsNullOrWhiteSpace(storeConfig?.HomeTaxCountryCode)
                ? storeConfig!.HomeTaxCountryCode
                : (!string.IsNullOrWhiteSpace(storeConfig?.DefaultShippingCountry)
                    ? storeConfig!.DefaultShippingCountry
                    : (!string.IsNullOrWhiteSpace(runtimeSettings.HomeTaxCountryCode)
                        ? runtimeSettings.HomeTaxCountryCode
                        : runtimeSettings.DefaultShippingCountry));

            if (!string.IsNullOrWhiteSpace(fallbackOriginCountry))
            {
                var cc = fallbackOriginCountry.Trim().ToUpperInvariant();
                return (cc, cc, string.Empty, string.Empty);
            }
        }

        var destCountryCode = !string.IsNullOrWhiteSpace(inv.ShippingCountryCode)
            ? inv.ShippingCountryCode.Trim().ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(inv.BillingCountryCode) ? inv.BillingCountryCode.Trim().ToUpperInvariant() : "UNKNOWN");
        var destCountryName = !string.IsNullOrWhiteSpace(inv.ShippingCountry)
            ? inv.ShippingCountry.Trim()
            : (!string.IsNullOrWhiteSpace(inv.BillingCountry) ? inv.BillingCountry.Trim() : destCountryCode);
        var destRegionCode = !string.IsNullOrWhiteSpace(inv.ShippingRegionCode)
            ? inv.ShippingRegionCode.Trim().ToUpperInvariant()
            : (!string.IsNullOrWhiteSpace(inv.BillingRegionCode) ? inv.BillingRegionCode.Trim().ToUpperInvariant() : string.Empty);
        var destRegionName = !string.IsNullOrWhiteSpace(inv.ShippingRegionName)
            ? inv.ShippingRegionName.Trim()
            : (!string.IsNullOrWhiteSpace(inv.BillingRegionName) ? inv.BillingRegionName.Trim() : destRegionCode);

        return (destCountryCode, destCountryName, destRegionCode, destRegionName);
    }

    private static (decimal ShippingDiscount, decimal PaymentFeeDiscount, List<TaxLineItemProjection> ProductDiscountLines)
        ClassifyNonProductDiscounts(
            List<TaxLineItemProjection> discountLines,
            decimal invoiceDiscount,
            decimal totalShipping,
            Func<decimal?, decimal, decimal> toReporting)
    {
        if (discountLines.Count == 0 || invoiceDiscount <= 0m)
        {
            return (0m, 0m, discountLines);
        }

        var rawShippingDiscount = 0m;
        var rawPaymentFeeDiscount = 0m;
        var productDiscounts = new List<TaxLineItemProjection>(discountLines.Count);

        foreach (var line in discountLines)
        {
            var category = ReadExtendedString(line.ExtendedData, Constants.ExtendedDataKeys.DiscountCategory);
            var rewardType = ReadExtendedString(line.ExtendedData, "DiscountRewardType");
            var isShipping = string.Equals(category, nameof(DiscountCategory.FreeShipping), StringComparison.OrdinalIgnoreCase);
            var isPaymentFee = string.Equals(rewardType, nameof(DiscountRewardType.PaymentFee), StringComparison.OrdinalIgnoreCase);

            if (isShipping || isPaymentFee)
            {
                var discAmt = Math.Abs(toReporting(line.AmountInStoreCurrency, line.Amount)) * Math.Max(1, line.Quantity);
                if (isShipping)
                {
                    rawShippingDiscount += discAmt;
                }
                if (isPaymentFee)
                {
                    rawPaymentFeeDiscount += discAmt;
                }
            }
            else
            {
                productDiscounts.Add(line);
            }
        }

        var paymentFeeDiscount = Math.Min(rawPaymentFeeDiscount, invoiceDiscount);
        var shippingDiscount = totalShipping > 0m
            ? Math.Min(rawShippingDiscount, Math.Max(0m, invoiceDiscount - paymentFeeDiscount))
            : 0m;

        return (shippingDiscount, paymentFeeDiscount, productDiscounts);
    }

    private static bool IsForeignCurrency(string? currencyCode, string otherCurrencyCode) =>
        !string.IsNullOrWhiteSpace(currencyCode) &&
        !string.Equals(currencyCode, otherCurrencyCode, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The total of a line in the reporting currency. Of a foreign price the whole line is converted, not one unit times
    /// the quantity: the rounding of a single unit would count once for each. Not rounded.
    /// </summary>
    private static decimal ToReportingLineTotal(
        string? currencyCode,
        string invoiceStoreCurrency,
        decimal? pricingExchangeRate,
        decimal unitAmount,
        int quantity,
        decimal convertedUnitAmount,
        ReportingCurrencyConverter fx)
    {
        decimal amountInStoreCurrency;
        if (!IsForeignCurrency(currencyCode, invoiceStoreCurrency))
        {
            amountInStoreCurrency = unitAmount * quantity;
        }
        else if (pricingExchangeRate is > 0m)
        {
            amountInStoreCurrency = unitAmount * quantity * pricingExchangeRate.Value;
        }
        else
        {
            return convertedUnitAmount * quantity;
        }

        return fx.GetRate(invoiceStoreCurrency) is { } storeToReportingConversionRate
            ? amountInStoreCurrency * storeToReportingConversionRate
            : convertedUnitAmount * quantity;
    }

    /// <summary>
    /// Every amount of a foreign invoice is converted and rounded on its own, so its parts can miss its total by a few
    /// minor units. The largest part takes the difference. A larger one has another cause, such as an adjustment after
    /// tax, and stays.
    /// </summary>
    private void ReconcileConvertedNetSales(
        List<(TaxBucketKey Key, decimal Net, decimal Taxable, decimal Exempt, decimal Tax)> contributions,
        decimal netTotal,
        string reportingCurrency)
    {
        var difference = RoundCurrency(netTotal - contributions.Sum(c => c.Net), reportingCurrency);
        var tolerance = currencyService.FromMinorUnits(contributions.Count + 2, reportingCurrency);
        if (difference == 0m || contributions.Count == 0 || Math.Abs(difference) > tolerance)
        {
            return;
        }

        var index = contributions.IndexOf(contributions.MaxBy(c => c.Net));
        var largest = contributions[index];
        contributions[index] = largest with
        {
            Net = largest.Net + difference,
            Taxable = largest.Taxable == 0m ? 0m : largest.Taxable + difference,
            Exempt = largest.Exempt == 0m ? 0m : largest.Exempt + difference
        };
    }

    /// <summary>
    /// Scales lines down to what was charged when tax was taken out of the prices for a tax-exempt buyer, or worked out
    /// again for another country. Lines priced without tax are not scaled: an exempt buyer only skips the tax added to them.
    /// </summary>
    private static decimal[] ResolveVatStripRatios(
        TaxInvoiceProjection inv,
        LineTaxBasis[] lineTaxBases,
        List<decimal> discountedTotals,
        decimal adjustedSubTotal,
        bool isExempt)
    {
        // Where the destination's tax replaced the home tax, each line has its own ratio.
        if (!isExempt && lineTaxBases.Any(basis => basis.DestinationTaxFactor != 1m))
        {
            return lineTaxBases.Select(basis => basis.DestinationTaxFactor).ToArray();
        }

        var ratios = Enumerable.Repeat(1m, lineTaxBases.Length).ToArray();
        if (!inv.PricesIncludeTax || inv.AdjustedSubTotal >= inv.SubTotal || inv.SubTotal <= 0m)
        {
            return ratios;
        }

        var taxInclusiveTotal = 0m;
        var remaining = adjustedSubTotal;
        for (var i = 0; i < lineTaxBases.Length; i++)
        {
            if (lineTaxBases[i].PricesIncludeTax)
            {
                taxInclusiveTotal += discountedTotals[i];
                continue;
            }

            ratios[i] = isExempt ? 1m / lineTaxBases[i].AddedTaxFactor : 1m;
            remaining -= discountedTotals[i] * ratios[i];
        }

        if (taxInclusiveTotal > 0m && remaining < taxInclusiveTotal)
        {
            var ratio = Math.Max(0m, remaining) / taxInclusiveTotal;
            for (var i = 0; i < lineTaxBases.Length; i++)
            {
                if (lineTaxBases[i].PricesIncludeTax)
                {
                    ratios[i] = ratio;
                }
            }
        }

        return ratios;
    }

    private decimal[] AllocateLineDiscounts<TLine>(
        List<(TLine Line, decimal Gross)> lineGrossList,
        LineTaxBasis[] lineTaxBases,
        List<TaxLineItemProjection> discountLines,
        decimal invoiceDiscount,
        TaxInvoiceProjection inv,
        string invStoreCurrency,
        ReportingCurrencyConverter fx)
        where TLine : class
    {
        var allocated = new decimal[lineGrossList.Count];
        if (invoiceDiscount <= 0m || lineGrossList.Count == 0)
        {
            return allocated;
        }

        var remainingDiscount = invoiceDiscount;

        // 1. Discounts of one line, matched by its id. Two lines can have one SKU and still include tax or not, so the
        // SKU only counts for a discount that does not say which line it belongs to.
        if (discountLines.Count > 0)
        {
            foreach (var disc in discountLines)
            {
                var parentIndex = Guid.TryParse(ReadExtendedString(disc.ExtendedData, Constants.ExtendedDataKeys.ParentLineItemId), out var parentId)
                    ? lineGrossList.FindIndex(l => GetIdentity(l.Line).Id == parentId)
                    : -1;
                if (parentIndex < 0 && string.IsNullOrWhiteSpace(disc.DependantLineItemSku))
                {
                    continue;
                }

                var discAmt = Math.Abs(ResolveReportingAmount(
                    inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate,
                    disc.AmountInStoreCurrency, disc.Amount, fx, recordSkipped: false) ?? 0m) * Math.Max(1, disc.Quantity);
                if (discAmt <= 0m)
                {
                    continue;
                }

                var matchingIndices = new List<int>();
                var matchingGross = 0m;
                for (var i = 0; i < lineGrossList.Count; i++)
                {
                    if (parentIndex >= 0
                            ? i == parentIndex
                            : string.Equals(GetIdentity(lineGrossList[i].Line).Sku, disc.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                    {
                        matchingIndices.Add(i);
                        matchingGross += Math.Max(0m, lineGrossList[i].Gross - allocated[i]);
                    }
                }

                if (matchingIndices.Count > 0 && matchingGross > 0m)
                {
                    // The discount is in the terms of the line it belongs to.
                    discAmt *= lineTaxBases[matchingIndices[0]].AddedTaxFactor;
                    var toApply = Math.Min(discAmt, Math.Min(remainingDiscount, matchingGross));
                    foreach (var idx in matchingIndices)
                    {
                        var available = Math.Max(0m, lineGrossList[idx].Gross - allocated[idx]);
                        var share = toApply * (available / matchingGross);
                        allocated[idx] += share;
                    }
                    remainingDiscount -= toApply;
                }
            }
        }

        // 2. Allocate remaining order-level discount proportionally across remaining positive line gross
        if (remainingDiscount > 0m)
        {
            var remainingGrossTotal = 0m;
            for (var i = 0; i < lineGrossList.Count; i++)
            {
                remainingGrossTotal += Math.Max(0m, lineGrossList[i].Gross - allocated[i]);
            }

            if (remainingGrossTotal > 0m)
            {
                var cap = Math.Min(remainingDiscount, remainingGrossTotal);
                for (var i = 0; i < lineGrossList.Count; i++)
                {
                    var available = Math.Max(0m, lineGrossList[i].Gross - allocated[i]);
                    allocated[i] += cap * (available / remainingGrossTotal);
                }
            }
        }

        return allocated;

        static (Guid Id, string? Sku) GetIdentity(TLine line) => line switch
        {
            TaxLineItemProjection taxLine => (taxLine.Id, taxLine.Sku),
            PerfLineItemProjection performanceLine => (performanceLine.Id, performanceLine.Sku),
            _ => default
        };
    }

    // =========================================================================
    // Product & SKU Performance Aggregation
    // =========================================================================

    private PerfAggregationResult AggregateProductPerformance(
        ProductPerformanceRawData raw,
        ReportingCurrencyConverter fx,
        ProductPerformanceGroupBy groupBy)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        var linesByInvoice = raw.LineItems.GroupBy(li => li.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var ordersByInvoice = raw.Orders.GroupBy(o => o.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());

        var buckets = new Dictionary<string, PerfBucketAccumulator>(StringComparer.OrdinalIgnoreCase);
        var salesContributions = new Dictionary<Guid, PerfSalesLineContribution>();
        var returnContributions = new Dictionary<Guid, PerfReturnLineContribution>();
        var allInvoiceIds = new HashSet<Guid>();

        int totalUnitsSold = 0;
        int totalUnitsReturned = 0;
        decimal totalGross = 0m;
        decimal totalDiscounts = 0m;
        decimal totalReturns = 0m;
        decimal totalCost = 0m;

        // 1. Sales line items
        foreach (var inv in raw.Invoices)
        {
            var invStoreCurrency = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode)
                ? reportingCurrency
                : inv.StoreCurrencyCode;

            var isUnconvertible = false;
            decimal ToReporting(decimal? storedInStore, decimal presentment)
            {
                var converted = ResolveReportingAmount(
                    inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate,
                    storedInStore, presentment, fx, recordSkipped: false);
                isUnconvertible |= !converted.HasValue;
                return converted ?? 0m;
            }

            var invLines = linesByInvoice.GetValueOrDefault(inv.Id);
            if (invLines == null || invLines.Count == 0)
            {
                continue;
            }

            // Gift cards take their share of the discounts, but they are no sale
            var productLines = invLines.Where(l => l.LineItemType != LineItemType.Discount).ToList();
            if (productLines.All(l => l.LineItemType == LineItemType.GiftCard))
            {
                continue;
            }

            var discountLines = invLines.Where(l => l.LineItemType == LineItemType.Discount).ToList();
            var invDiscount = ToReporting(inv.DiscountInStoreCurrency, inv.Discount);

            var orderShipping = 0m;
            if (ordersByInvoice.TryGetValue(inv.Id, out var invOrders))
            {
                foreach (var o in invOrders)
                {
                    orderShipping += ToReporting(o.ShippingCostInStoreCurrency, o.ShippingCost);
                }
            }

            var lineGrossList = new List<(PerfLineItemProjection Line, decimal Gross, decimal Cost)>(productLines.Count);
            var lineTaxBases = productLines
                .Select(line => LineTaxBasis.Create(line.ExtendedData, line.LineItemType, line.IsTaxable, line.TaxRate, inv.PricesIncludeTax))
                .ToArray();
            foreach (var line in productLines)
            {
                var gross = ToReportingLineTotal(
                    inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, line.Amount, line.Quantity, ToReporting(line.AmountInStoreCurrency, line.Amount), fx)
                    * lineTaxBases[lineGrossList.Count].AddedTaxFactor;
                var cost = ToReporting(line.CostInStoreCurrency, line.Cost) * line.Quantity;
                lineGrossList.Add((line, gross, cost));
            }

            if (isUnconvertible)
            {
                RecordUnconvertibleInvoice(fx, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, null, inv.SubTotal);
                continue;
            }

            var taxStyleDiscountLines = discountLines
                .Select(d => new TaxLineItemProjection(
                    d.Id, d.InvoiceId, d.ProductId, d.Sku, d.DependantLineItemSku, d.LineItemType,
                    d.Quantity, d.Amount, d.AmountInStoreCurrency, d.IsTaxable, d.TaxRate, null, d.ExtendedData))
                .ToList();

            var (shippingDiscount, paymentFeeDiscount, productDiscountLines) = ClassifyNonProductDiscounts(
                taxStyleDiscountLines, invDiscount, orderShipping, ToReporting);
            var productDiscount = Math.Max(0m, invDiscount - shippingDiscount - paymentFeeDiscount);

            var taxStyleInv = new TaxInvoiceProjection(
                inv.Id, null, inv.SubTotal, null, inv.Discount, inv.DiscountInStoreCurrency, inv.AdjustedSubTotal,
                0m, null, inv.SubTotal, null, inv.PricesIncludeTax, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate,
                null, null, null, null, null, null, null, null, inv.ExtendedData);

            var allocatedDiscounts = AllocateLineDiscounts(
                lineGrossList.Select(x => (x.Line, x.Gross)).ToList(),
                lineTaxBases,
                productDiscountLines,
                productDiscount,
                taxStyleInv,
                invStoreCurrency,
                fx);

            var isTaxExempt = TryReadExtendedBool(inv.ExtendedData, Constants.ExtendedDataKeys.IsTaxExempt, out var exemptFlag) && exemptFlag;
            var exemptionNumber = ReadExtendedString(inv.ExtendedData, Constants.ExtendedDataKeys.TaxExemptionNumber);
            var isReverseCharge = (TryReadExtendedBool(inv.ExtendedData, Constants.ExtendedDataKeys.IsReverseCharge, out var rcFlag) && rcFlag)
                || (isTaxExempt && !string.IsNullOrWhiteSpace(exemptionNumber));

            var vatStripRatios = ResolveVatStripRatios(
                taxStyleInv,
                lineTaxBases,
                lineGrossList.Select((x, idx) => Math.Max(0m, x.Gross - allocatedDiscounts[idx])).ToList(),
                ToReporting(null, inv.AdjustedSubTotal),
                isTaxExempt || isReverseCharge);

            allInvoiceIds.Add(inv.Id);

            for (var idx = 0; idx < lineGrossList.Count; idx++)
            {
                var (line, rawGross, lineCost) = lineGrossList[idx];
                if (line.LineItemType == LineItemType.GiftCard)
                {
                    continue;
                }

                var rawDiscount = allocatedDiscounts[idx];
                var adjustedGross = rawGross * vatStripRatios[idx];
                var adjustedDiscount = rawDiscount * vatStripRatios[idx];

                // Under gross pricing, strip embedded VAT only when tax was actually embedded (never double-strip B2B tax-exempt invoices)
                decimal exVatGross;
                decimal exVatDiscount;
                if (inv.PricesIncludeTax && !isTaxExempt && !isReverseCharge && line.IsTaxable && line.TaxRate > 0m)
                {
                    var divisor = 1m + (line.TaxRate / 100m);
                    exVatGross = RoundCurrency(adjustedGross / divisor, reportingCurrency);
                    exVatDiscount = RoundCurrency(adjustedDiscount / divisor, reportingCurrency);
                }
                else
                {
                    exVatGross = RoundCurrency(adjustedGross, reportingCurrency);
                    exVatDiscount = RoundCurrency(adjustedDiscount, reportingCurrency);
                }

                totalUnitsSold += line.Quantity;
                totalGross += exVatGross;
                totalDiscounts += exVatDiscount;
                totalCost += lineCost;
                salesContributions[line.Id] = new PerfSalesLineContribution(line.Quantity, exVatGross, exVatDiscount, lineCost);

                var meta = line.ProductId.HasValue && raw.ProductMeta.TryGetValue(line.ProductId.Value, out var m) ? m : null;
                foreach (var target in ResolvePerfGroupTargets(groupBy, line.ProductId, line.Sku, line.Name, meta))
                {
                    if (!buckets.TryGetValue(target.Key, out var acc))
                    {
                        acc = new PerfBucketAccumulator(target);
                        buckets[target.Key] = acc;
                    }

                    acc.InvoiceIds.Add(inv.Id);
                    acc.SalesLineIds.Add(line.Id);
                    acc.UnitsSold += line.Quantity;
                    acc.GrossRevenue += exVatGross;
                    acc.Discounts += exVatDiscount;
                    acc.TotalCost += lineCost;
                }
            }
        }

        // 2. Completed RMA returns attributed to the period
        // Even-swap exchanges with zero refund do not reduce net revenue or inflate refund-based return rate.
        foreach (var ret in raw.ReturnLines)
        {
            if (ret.ReturnType == ReturnType.Exchange && ret.RefundAmount <= 0m)
            {
                continue;
            }

            // When receipt was recorded (DateReceived != null), honor QuantityReceived strictly (0 = item not sent back).
            // Only fall back to QuantityRequested when the entire RMA bypassed receipt inspection.
            var qtyReturned = ret.DateReceived.HasValue
                ? Math.Max(0, ret.QuantityReceived)
                : (ret.QuantityReceived > 0 ? ret.QuantityReceived : Math.Max(0, ret.QuantityRequested));

            if (qtyReturned == 0 && ret.RefundAmount == 0m)
            {
                continue;
            }

            var retStoreCurrency = string.IsNullOrWhiteSpace(ret.StoreCurrencyCode)
                ? reportingCurrency
                : ret.StoreCurrencyCode;
            var refundReporting = ResolveReportingAmount(
                ret.CurrencyCode, retStoreCurrency, ret.PricingExchangeRate,
                null, Math.Abs(ret.RefundAmount), fx, recordSkipped: true);

            if (!refundReporting.HasValue)
            {
                continue;
            }

            var refundAbs = Math.Abs(refundReporting.Value);

            // ReturnLineItem.RefundAmount is tax-inclusive when tax was charged on the original taxable non-exempt line;
            // back out tax so ReturnsAmount matches ex-VAT GrossRevenue/Discounts (skip if invoice had zero tax).
            var isReturnInvTaxExempt = TryReadExtendedBool(ret.InvoiceExtendedData, Constants.ExtendedDataKeys.IsTaxExempt, out var rEx) && rEx;
            var returnExemptionNumber = ReadExtendedString(ret.InvoiceExtendedData, Constants.ExtendedDataKeys.TaxExemptionNumber);
            var isReturnInvReverseCharge = (TryReadExtendedBool(ret.InvoiceExtendedData, Constants.ExtendedDataKeys.IsReverseCharge, out var rRc) && rRc)
                || (isReturnInvTaxExempt && !string.IsNullOrWhiteSpace(returnExemptionNumber));
            raw.ReturnOriginalLineTax.TryGetValue(ret.OriginalLineItemId, out var origLineTax);

            var exVatRefund = (ret.InvoiceTax > 0m && !isReturnInvTaxExempt && !isReturnInvReverseCharge && origLineTax is { IsTaxable: true, TaxRate: > 0m })
                ? RoundCurrency(refundAbs / (1m + (origLineTax.TaxRate / 100m)), reportingCurrency)
                : RoundCurrency(refundAbs, reportingCurrency);

            totalUnitsReturned += qtyReturned;
            totalReturns += exVatRefund;
            returnContributions[ret.ReturnLineItemId] = new PerfReturnLineContribution(qtyReturned, exVatRefund);

            var meta = ret.ProductId.HasValue && raw.ProductMeta.TryGetValue(ret.ProductId.Value, out var m) ? m : null;
            foreach (var target in ResolvePerfGroupTargets(groupBy, ret.ProductId, ret.Sku, ret.Name, meta))
            {
                if (!buckets.TryGetValue(target.Key, out var acc))
                {
                    acc = new PerfBucketAccumulator(target);
                    buckets[target.Key] = acc;
                }

                acc.ReturnLineIds.Add(ret.ReturnLineItemId);
                acc.UnitsReturned += qtyReturned;
                acc.ReturnsAmount += exVatRefund;
            }
        }

        var entries = buckets.Values.Select(acc =>
        {
            var gross = RoundCurrency(acc.GrossRevenue, reportingCurrency);
            var disc = RoundCurrency(acc.Discounts, reportingCurrency);
            var retAmt = RoundCurrency(acc.ReturnsAmount, reportingCurrency);
            var net = RoundCurrency(gross - disc - retAmt, reportingCurrency);
            var cost = RoundCurrency(acc.TotalCost, reportingCurrency);
            var profit = RoundCurrency(net - cost, reportingCurrency);
            var margin = net > 0m ? Math.Round(profit / net * 100m, 2) : 0m;
            var returnRate = acc.UnitsSold > 0 ? Math.Round((decimal)acc.UnitsReturned / acc.UnitsSold * 100m, 2) : 0m;

            var row = new ProductPerformanceRowDto
            {
                GroupKey = acc.Target.Key,
                Label = acc.Target.Label,
                SecondaryLabel = acc.Target.SecondaryLabel,
                ProductId = acc.Target.ProductId,
                ProductRootId = acc.Target.ProductRootId,
                CollectionId = acc.Target.CollectionId,
                Vendor = acc.Target.Vendor,
                UnitsSold = acc.UnitsSold,
                OrderCount = acc.InvoiceIds.Count,
                GrossRevenue = gross,
                Discounts = disc,
                ReturnsAmount = retAmt,
                NetRevenue = net,
                TotalCost = cost,
                GrossProfit = profit,
                GrossMarginPercent = margin,
                UnitsReturned = acc.UnitsReturned,
                ReturnRatePercent = returnRate
            };
            return new PerfBucketEntry(row, acc.InvoiceIds, acc.SalesLineIds, acc.ReturnLineIds);
        }).ToList();

        var sumGross = RoundCurrency(totalGross, reportingCurrency);
        var sumDisc = RoundCurrency(totalDiscounts, reportingCurrency);
        var sumRet = RoundCurrency(totalReturns, reportingCurrency);
        var sumNet = RoundCurrency(sumGross - sumDisc - sumRet, reportingCurrency);
        var sumCost = RoundCurrency(totalCost, reportingCurrency);

        return new PerfAggregationResult(
            entries,
            new PerfTotals(allInvoiceIds.Count, totalUnitsSold, totalUnitsReturned, sumGross, sumDisc, sumRet, sumNet, sumCost),
            salesContributions,
            returnContributions);
    }

    private static IEnumerable<PerfGroupTarget> ResolvePerfGroupTargets(
        ProductPerformanceGroupBy groupBy,
        Guid? productId,
        string? sku,
        string? name,
        ProductCatalogMeta? meta)
    {
        var vendor = meta?.Vendor ?? "Unassigned";
        switch (groupBy)
        {
            case ProductPerformanceGroupBy.Product:
            {
                var rootId = meta?.ProductRootId;
                var key = rootId.HasValue ? rootId.Value.ToString("N") : (name ?? sku ?? "unknown");
                var label = meta?.RootName ?? name ?? sku ?? "Unknown Product";
                yield return new PerfGroupTarget(key, label, null, null, rootId, null, vendor);
                break;
            }
            case ProductPerformanceGroupBy.Collection:
            {
                if (meta != null && meta.Collections.Count > 0)
                {
                    foreach (var col in meta.Collections)
                    {
                        yield return new PerfGroupTarget(col.Id.ToString("N"), col.Name, null, null, null, col.Id, null);
                    }
                }
                else
                {
                    yield return new PerfGroupTarget("uncategorized", "Uncategorized", null, null, null, null, null);
                }
                break;
            }
            case ProductPerformanceGroupBy.Vendor:
            {
                var v = string.IsNullOrWhiteSpace(vendor) ? "Unassigned" : vendor.Trim();
                yield return new PerfGroupTarget(v.ToLowerInvariant(), v, null, null, null, null, v);
                break;
            }
            default: // Sku
            {
                var effectiveSku = !string.IsNullOrWhiteSpace(meta?.Sku) ? meta!.Sku
                    : (!string.IsNullOrWhiteSpace(sku) ? sku.Trim() : (productId?.ToString("N") ?? "NO-SKU"));
                var label = meta?.RootName ?? name ?? effectiveSku;
                var secondary = meta?.VariantName != null && !string.Equals(meta.VariantName, label, StringComparison.OrdinalIgnoreCase)
                    ? meta.VariantName
                    : (name != null && !string.Equals(name, label, StringComparison.OrdinalIgnoreCase) ? name : null);
                yield return new PerfGroupTarget(effectiveSku, label, secondary, productId, meta?.ProductRootId, null, vendor);
                break;
            }
        }
    }

    // =========================================================================
    // Dimensional Sales Aggregation
    // =========================================================================

    private (List<DimensionalSalesRowDto> Rows, DimTotals Totals) AggregateDimensionalSales(
        DimensionalRawData raw,
        ReportingCurrencyConverter fx,
        SalesDimension dimension,
        bool runtimeShippingPricesIncludeTax)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        var ordersByInvoice = raw.Orders.GroupBy(o => o.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var refundsByInvoice = raw.Refunds.GroupBy(r => r.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var completedReturnsByInvoice = raw.CompletedReturns.GroupBy(r => r.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var discountUsagesByInvoice = raw.DiscountUsages.GroupBy(u => u.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var discountLinesByInvoice = raw.DiscountLines.GroupBy(l => l.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());

        var buckets = new Dictionary<string, DimBucketAccumulator>(StringComparer.OrdinalIgnoreCase);

        int totalOrders = 0;
        int totalUnits = 0;
        decimal totalGross = 0m;
        decimal totalDiscounts = 0m;
        decimal totalReturns = 0m;
        decimal totalShipping = 0m;
        decimal totalTaxes = 0m;
        decimal totalSales = 0m;

        (decimal ReturnsReporting, decimal RefundedTaxReporting, decimal ReturnFeesReporting, decimal NativeNetReturnDelta) ComputePeriodReturnsForInvoice(DimInvoiceProjection inv)
        {
            var invReturns = 0m;
            var invRefundedTax = 0m;
            var invReturnFees = 0m;
            var nativeDelta = 0m;
            var taxRatio = inv.Total > 0m && inv.Tax > 0m
                ? Math.Clamp(inv.Tax / inv.Total, 0m, 1m)
                : 0m;

            if (refundsByInvoice.TryGetValue(inv.Id, out var invRefunds))
            {
                foreach (var r in invRefunds)
                {
                    var rStore = string.IsNullOrWhiteSpace(r.StoreCurrencyCode) ? reportingCurrency : r.StoreCurrencyCode;
                    var rAmt = ResolveReportingAmount(r.CurrencyCode, rStore, r.PricingExchangeRate, r.AmountInStoreCurrency, r.Amount, fx, recordSkipped: true);
                    if (rAmt.HasValue)
                    {
                        var grossRefund = Math.Abs(rAmt.Value);
                        var refundedTax = taxRatio > 0m ? RoundCurrency(grossRefund * taxRatio, reportingCurrency) : 0m;
                        invReturns += grossRefund - refundedTax;
                        invRefundedTax += refundedTax;
                        nativeDelta -= Math.Abs(r.Amount);
                    }
                }
            }

            if (completedReturnsByInvoice.TryGetValue(inv.Id, out var invCompletedReturns))
            {
                foreach (var cr in invCompletedReturns)
                {
                    var crStore = string.IsNullOrWhiteSpace(cr.StoreCurrencyCode) ? reportingCurrency : cr.StoreCurrencyCode;
                    if (cr.IsStoreCreditWithoutPayment && cr.RefundAmount > 0m)
                    {
                        var creditAmt = ResolveReportingAmount(cr.CurrencyCode, crStore, cr.PricingExchangeRate, cr.RefundAmountInStoreCurrency, cr.RefundAmount, fx, recordSkipped: true);
                        if (creditAmt.HasValue)
                        {
                            var grossCredit = Math.Abs(creditAmt.Value);
                            var refundedTax = taxRatio > 0m ? RoundCurrency(grossCredit * taxRatio, reportingCurrency) : 0m;
                            invReturns += grossCredit - refundedTax;
                            invRefundedTax += refundedTax;
                            nativeDelta -= Math.Abs(cr.RefundAmount);
                        }
                    }

                    if (cr.RestockingFee > 0m)
                    {
                        var feeAmt = ResolveReportingAmount(cr.CurrencyCode, crStore, cr.PricingExchangeRate, null, cr.RestockingFee, fx, recordSkipped: false);
                        if (feeAmt.HasValue)
                        {
                            var feeAbs = Math.Abs(feeAmt.Value);
                            invReturns += feeAbs;
                            invReturnFees += feeAbs;
                        }
                    }
                }
            }

            return (invReturns, invRefundedTax, invReturnFees, nativeDelta);
        }

        List<(string Key, string Label, string? Secondary, decimal DiscountAmount)> ResolveDiscountEntriesForInvoice(
            DimInvoiceProjection inv,
            string invStoreCurrency,
            Func<decimal?, decimal, decimal> toReporting)
        {
            var usages = discountUsagesByInvoice.GetValueOrDefault(inv.Id);
            var discLines = discountLinesByInvoice.GetValueOrDefault(inv.Id);
            var entries = new List<(string Key, string Label, string? Secondary, decimal DiscountAmount)>();

            if (usages != null && usages.Count > 0)
            {
                foreach (var u in usages)
                {
                    var code = !string.IsNullOrWhiteSpace(u.DiscountCode) ? u.DiscountCode.Trim().ToUpperInvariant() : null;
                    var label = code ?? (string.IsNullOrWhiteSpace(u.DiscountName) ? "Automatic Discount" : u.DiscountName.Trim());
                    var secondary = code != null ? u.DiscountName : "Automatic";
                    var key = code != null ? $"code:{code}" : $"disc:{u.DiscountId:N}";
                    // DiscountUsage.Amount is persisted in store currency by InvoiceService.CollectDiscountAmounts
                    var discAmt = toReporting(Math.Abs(u.Amount), Math.Abs(u.Amount));
                    entries.Add((key, label, secondary, discAmt));
                }
            }
            else if (discLines != null && discLines.Count > 0)
            {
                foreach (var dl in discLines)
                {
                    var code = ReadExtendedString(dl.ExtendedData, Constants.ExtendedDataKeys.DiscountCode)?.Trim().ToUpperInvariant();
                    var discName = ReadExtendedString(dl.ExtendedData, Constants.ExtendedDataKeys.DiscountName) ?? dl.Name;
                    var label = code ?? (string.IsNullOrWhiteSpace(discName) ? "Manual Discount" : discName.Trim());
                    var secondary = code != null ? discName : "Line Discount";
                    var key = code != null ? $"code:{code}" : $"line:{label.ToLowerInvariant()}";
                    var discAmt = Math.Abs(toReporting(dl.AmountInStoreCurrency, dl.Amount));
                    entries.Add((key, label, secondary, discAmt));
                }
            }

            return entries;
        }

        void CountGiftCardOrder(DimInvoiceProjection inv, IEnumerable<string> keys)
        {
            foreach (var key in inv.HasOnlyGiftCards ? keys.Distinct(StringComparer.OrdinalIgnoreCase) : [])
            {
                buckets[key].GiftCardOrderCount++;
            }
        }

        // 1. Invoices created within [start, end]
        foreach (var inv in raw.Invoices)
        {
            var invStoreCurrency = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode)
                ? reportingCurrency
                : inv.StoreCurrencyCode;

            var isUnconvertible = false;
            decimal ToReporting(decimal? storedInStore, decimal presentment)
            {
                var converted = ResolveReportingAmount(
                    inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate,
                    storedInStore, presentment, fx, recordSkipped: false);
                isUnconvertible |= !converted.HasValue;
                return converted ?? 0m;
            }

            var subTotal = ToReporting(inv.SubTotalInStoreCurrency, inv.SubTotal);
            var discount = ToReporting(inv.DiscountInStoreCurrency, inv.Discount);
            var tax = ToReporting(inv.TaxInStoreCurrency, inv.Tax);
            var total = ToReporting(inv.TotalInStoreCurrency, inv.Total);
            var paymentFee = inv.PaymentFee.HasValue || inv.PaymentFeeInStoreCurrency.HasValue
                ? ToReporting(inv.PaymentFeeInStoreCurrency, inv.PaymentFee ?? 0m)
                : 0m;

            var shipping = 0m;
            var presentmentShipping = 0m;
            if (ordersByInvoice.TryGetValue(inv.Id, out var invOrders))
            {
                foreach (var o in invOrders)
                {
                    shipping += ToReporting(o.ShippingCostInStoreCurrency, o.ShippingCost);
                    presentmentShipping += o.ShippingCost;
                }
            }

            if (isUnconvertible)
            {
                RecordUnconvertibleInvoice(fx, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, inv.TotalInStoreCurrency, inv.Total);
                continue;
            }

            var nonProductDiscount = raw.GrossDiscountLinesByInvoice.TryGetValue(inv.Id, out var grossDiscLines)
                ? InvoiceTaxShippingHelper.ResolveNonProductDiscount(grossDiscLines, inv.Discount, presentmentShipping)
                : 0m;

            // Reconcile ex-VAT gross/discounts/shipping under gross pricing (mirrors ReportingService.ComputeBreakdown)
            var (exVatGross, exVatDiscount, exVatShipping) = ComputeExVatInvoiceAmounts(
                inv, subTotal, discount, shipping, paymentFee, tax, total, nonProductDiscount,
                raw.StoreShippingPricesIncludeTax, raw.DefaultStoreShippingPricesIncludeTax, runtimeShippingPricesIncludeTax, reportingCurrency);

            var (invReturns, invRefundedTax, invReturnFees, nativeReturnDelta) = ComputePeriodReturnsForInvoice(inv);
            var effectiveTax = tax - invRefundedTax;

            var invNet = exVatGross - exVatDiscount - invReturns;
            var invTotalSales = invNet + exVatShipping + paymentFee + effectiveTax + invReturnFees;
            var invUnits = raw.UnitsByInvoice.GetValueOrDefault(inv.Id, 0);

            if (dimension == SalesDimension.DiscountCode)
            {
                var invoiceDiscountEntries = ResolveDiscountEntriesForInvoice(inv, invStoreCurrency, ToReporting);
                if (invoiceDiscountEntries.Count == 0)
                {
                    continue;
                }

                var discScale = inv.PricesIncludeTax && discount > 0m && exVatDiscount < discount
                    ? exVatDiscount / discount
                    : 1m;
                var scaledEntries = discScale == 1m
                    ? invoiceDiscountEntries
                    : invoiceDiscountEntries
                        .Select(e => (e.Key, e.Label, e.Secondary, DiscountAmount: RoundCurrency(e.DiscountAmount * discScale, reportingCurrency)))
                        .ToList();
                var attributedDiscount = scaledEntries.Sum(e => e.DiscountAmount);
                var attributedNet = exVatGross - attributedDiscount - invReturns;
                var attributedTotalSales = attributedNet + exVatShipping + paymentFee + effectiveTax + invReturnFees;

                totalOrders++;
                totalUnits += invUnits;
                totalGross += exVatGross;
                totalDiscounts += attributedDiscount;
                totalReturns += invReturns;
                totalShipping += exVatShipping;
                totalTaxes += effectiveTax;
                totalSales += attributedTotalSales;

                ProrateToDiscountBuckets(
                    buckets,
                    scaledEntries,
                    orderCountDelta: 1,
                    invUnits,
                    exVatGross,
                    attributedDiscount,
                    invReturns,
                    exVatShipping,
                    effectiveTax,
                    attributedTotalSales);
                CountGiftCardOrder(inv, scaledEntries.Select(e => e.Key));

                continue;
            }

            totalOrders++;
            totalUnits += invUnits;
            totalGross += exVatGross;
            totalDiscounts += exVatDiscount;
            totalReturns += invReturns;
            totalShipping += exVatShipping;
            totalTaxes += effectiveTax;
            totalSales += invTotalSales;

            var (dimKey, dimLabel, dimSecondary, nativeTotal, nativeCurr) = ResolveDimensionKey(inv, dimension, raw);
            var effectiveNative = nativeTotal.HasValue ? nativeTotal.Value + nativeReturnDelta : (decimal?)null;
            AddToDimBucket(buckets, dimKey, dimLabel, dimSecondary,
                orderCountDelta: 1, invUnits, exVatGross, exVatDiscount, invReturns, exVatShipping, effectiveTax, invTotalSales,
                effectiveNative, nativeCurr);
            CountGiftCardOrder(inv, [dimKey]);
        }

        // 2. Cross-period refunds, lost chargebacks, store-credit RMAs & restocking fees for prior-period invoices
        // (attributed to the parent invoice's dimension bucket so DimensionalSales reconciles 1:1 with SalesBreakdown)
        foreach (var priorInv in raw.PriorRefundedInvoices)
        {
            var invStoreCurrency = string.IsNullOrWhiteSpace(priorInv.StoreCurrencyCode)
                ? reportingCurrency
                : priorInv.StoreCurrencyCode;

            var (invReturns, invRefundedTax, invReturnFees, nativeReturnDelta) = ComputePeriodReturnsForInvoice(priorInv);
            if (invReturns == 0m && invRefundedTax == 0m && invReturnFees == 0m)
            {
                continue;
            }

            var invNet = -invReturns;
            var invTaxDelta = -invRefundedTax;
            var invTotalSales = invNet + invTaxDelta + invReturnFees;

            if (dimension == SalesDimension.DiscountCode)
            {
                decimal PriorToReporting(decimal? storedInStore, decimal presentment) =>
                    ResolveReportingAmount(
                        priorInv.CurrencyCode, invStoreCurrency, priorInv.PricingExchangeRate,
                        storedInStore, presentment, fx, recordSkipped: false) ?? 0m;

                var discountEntries = ResolveDiscountEntriesForInvoice(priorInv, invStoreCurrency, PriorToReporting);
                if (discountEntries.Count == 0)
                {
                    continue;
                }

                totalReturns += invReturns;
                totalTaxes += invTaxDelta;
                totalSales += invTotalSales;

                ProrateToDiscountBuckets(
                    buckets,
                    discountEntries,
                    orderCountDelta: 0,
                    units: 0,
                    gross: 0m,
                    discount: 0m,
                    returns: invReturns,
                    shipping: 0m,
                    taxes: invTaxDelta,
                    totalSales: invTotalSales);

                continue;
            }

            totalReturns += invReturns;
            totalTaxes += invTaxDelta;
            totalSales += invTotalSales;

            var (dimKey, dimLabel, dimSecondary, _, nativeCurr) = ResolveDimensionKey(priorInv, dimension, raw);
            decimal? nativeDelta = nativeCurr != null ? nativeReturnDelta : null;
            AddToDimBucket(buckets, dimKey, dimLabel, dimSecondary,
                orderCountDelta: 0, units: 0, gross: 0m, discount: 0m, returns: invReturns, shipping: 0m, taxes: invTaxDelta, totalSales: invTotalSales,
                nativeDelta, nativeCurr);
        }

        var totalSalesDenominator = RoundCurrency(totalSales, reportingCurrency);
        var rows = buckets.Values.Select(b =>
        {
            var gross = RoundCurrency(b.GrossSales, reportingCurrency);
            var disc = RoundCurrency(b.Discounts, reportingCurrency);
            var ret = RoundCurrency(b.Returns, reportingCurrency);
            var net = RoundCurrency(b.GrossSales - b.Discounts - b.Returns, reportingCurrency);
            var ship = RoundCurrency(b.Shipping, reportingCurrency);
            var tax = RoundCurrency(b.Taxes, reportingCurrency);
            var tot = RoundCurrency(b.TotalSales, reportingCurrency);
            var ordersWithSales = b.OrderCount - b.GiftCardOrderCount;
            var aov = ordersWithSales > 0 ? RoundCurrency(tot / ordersWithSales, reportingCurrency) : 0m;
            var share = totalSalesDenominator > 0m ? Math.Round(b.TotalSales / totalSalesDenominator * 100m, 2) : 0m;

            return new DimensionalSalesRowDto
            {
                DimensionKey = b.Key,
                Label = b.Label,
                SecondaryLabel = b.SecondaryLabel,
                OrderCount = b.OrderCount,
                UnitsSold = b.UnitsSold,
                GrossSales = gross,
                Discounts = disc,
                Returns = ret,
                NetSales = net,
                Shipping = ship,
                Taxes = tax,
                TotalSales = tot,
                AverageOrderValue = aov,
                ShareOfSalesPercent = share,
                NativeTotalSales = b.NativeCurrencyCode != null ? RoundCurrency(b.NativeTotalSales, b.NativeCurrencyCode) : null,
                NativeCurrencyCode = b.NativeCurrencyCode
            };
        }).ToList();

        var totals = new DimTotals(
            totalOrders,
            totalUnits,
            RoundCurrency(totalGross, reportingCurrency),
            RoundCurrency(totalDiscounts, reportingCurrency),
            RoundCurrency(totalReturns, reportingCurrency),
            RoundCurrency(totalGross - totalDiscounts - totalReturns, reportingCurrency),
            RoundCurrency(totalShipping, reportingCurrency),
            RoundCurrency(totalTaxes, reportingCurrency),
            totalSalesDenominator);

        return (rows, totals);
    }

    private static void ProrateToDiscountBuckets(
        Dictionary<string, DimBucketAccumulator> buckets,
        List<(string Key, string Label, string? Secondary, decimal DiscountAmount)> entries,
        int orderCountDelta,
        int units,
        decimal gross,
        decimal discount,
        decimal returns,
        decimal shipping,
        decimal taxes,
        decimal totalSales)
    {
        if (entries.Count == 1)
        {
            var entry = entries[0];
            AddToDimBucket(buckets, entry.Key, entry.Label, entry.Secondary,
                orderCountDelta, units, gross, entry.DiscountAmount, returns, shipping, taxes, totalSales,
                nativeTotal: null, nativeCurrency: null);
            return;
        }

        // Prorate multi-discount invoices by each discount's share of total discounts so rows reconcile horizontally and vertically
        var sumEntryDiscount = entries.Sum(e => Math.Max(0m, e.DiscountAmount));
        var weights = new decimal[entries.Count];
        for (var i = 0; i < entries.Count; i++)
        {
            weights[i] = sumEntryDiscount > 0m
                ? Math.Max(0m, entries[i].DiscountAmount) / sumEntryDiscount
                : 1m / entries.Count;
        }

        // Distribute integer units with largest-remainder rounding so sum(units) == units
        var allocatedUnits = new int[entries.Count];
        if (units > 0)
        {
            var remainders = new (int Index, decimal Remainder)[entries.Count];
            var assigned = 0;
            for (var i = 0; i < entries.Count; i++)
            {
                var exact = units * weights[i];
                var floor = (int)Math.Floor(exact);
                allocatedUnits[i] = floor;
                assigned += floor;
                remainders[i] = (i, exact - floor);
            }

            foreach (var rem in remainders.OrderByDescending(r => r.Remainder).Take(Math.Max(0, units - assigned)))
            {
                allocatedUnits[rem.Index]++;
            }
        }

        var effectiveDiscountTotal = discount > 0m ? discount : sumEntryDiscount;
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var w = weights[i];
            AddToDimBucket(
                buckets,
                entry.Key,
                entry.Label,
                entry.Secondary,
                orderCountDelta,
                allocatedUnits[i],
                gross * w,
                effectiveDiscountTotal * w,
                returns * w,
                shipping * w,
                taxes * w,
                totalSales * w,
                nativeTotal: null,
                nativeCurrency: null);
        }
    }

    private static void AddToDimBucket(
        Dictionary<string, DimBucketAccumulator> buckets,
        string key,
        string label,
        string? secondary,
        int orderCountDelta,
        int units,
        decimal gross,
        decimal discount,
        decimal returns,
        decimal shipping,
        decimal taxes,
        decimal totalSales,
        decimal? nativeTotal,
        string? nativeCurrency)
    {
        if (!buckets.TryGetValue(key, out var acc))
        {
            acc = new DimBucketAccumulator(key, label, secondary, nativeCurrency);
            buckets[key] = acc;
        }

        acc.OrderCount += orderCountDelta;
        acc.UnitsSold += units;
        acc.GrossSales += gross;
        acc.Discounts += discount;
        acc.Returns += returns;
        acc.Shipping += shipping;
        acc.Taxes += taxes;
        acc.TotalSales += totalSales;
        if (nativeTotal.HasValue)
        {
            acc.NativeTotalSales += nativeTotal.Value;
        }
    }

    private static (string Key, string Label, string? Secondary, decimal? NativeTotal, string? NativeCurrency) ResolveDimensionKey(
        DimInvoiceProjection inv,
        SalesDimension dimension,
        DimensionalRawData raw)
    {
        switch (dimension)
        {
            case SalesDimension.Channel:
            {
                var sourceType = inv.Source?.Type?.Trim().ToLowerInvariant();
                if (sourceType == Constants.InvoiceSources.Draft)
                {
                    // The source of each one has the number of its own draft order
                    return (sourceType, "Draft Order", null, null, null);
                }

                var label = !string.IsNullOrWhiteSpace(inv.Source?.DisplayName)
                    ? inv.Source!.DisplayName!.Trim()
                    : sourceType switch
                    {
                        Constants.InvoiceSources.Web => "Online Store",
                        Constants.InvoiceSources.Ucp => "UCP Agent",
                        Constants.InvoiceSources.Pos => "Point of Sale",
                        Constants.InvoiceSources.Api => "API",
                        Constants.InvoiceSources.Mobile => "Mobile",
                        Constants.InvoiceSources.Import => "Import",
                        _ when !string.IsNullOrWhiteSpace(inv.Channel) => inv.Channel.Trim(),
                        _ => "Online Store"
                    };
                var key = !string.IsNullOrWhiteSpace(sourceType) ? sourceType : label.ToLowerInvariant();
                return (key, label, inv.Source?.SourceName, null, null);
            }
            case SalesDimension.Store:
            {
                if (inv.StoreId is Guid sid && raw.StoreNames.TryGetValue(sid, out var sName))
                {
                    return (sid.ToString("N"), sName, null, null, null);
                }
                return ("default", raw.DefaultStoreName, null, null, null);
            }
            case SalesDimension.Market:
            {
                if (inv.MarketId is Guid mid && raw.MarketNames.TryGetValue(mid, out var mName))
                {
                    return (mid.ToString("N"), mName, null, null, null);
                }
                return ("unassigned", "Default / Unassigned", null, null, null);
            }
            case SalesDimension.Country:
            {
                var cc = !string.IsNullOrWhiteSpace(inv.ShippingCountryCode)
                    ? inv.ShippingCountryCode.Trim().ToUpperInvariant()
                    : (!string.IsNullOrWhiteSpace(inv.BillingCountryCode) ? inv.BillingCountryCode.Trim().ToUpperInvariant() : "UNKNOWN");
                var name = !string.IsNullOrWhiteSpace(inv.ShippingCountry)
                    ? inv.ShippingCountry.Trim()
                    : (!string.IsNullOrWhiteSpace(inv.BillingCountry) ? inv.BillingCountry.Trim() : cc);
                return (cc, name, cc, null, null);
            }
            case SalesDimension.Currency:
            {
                var curr = string.IsNullOrWhiteSpace(inv.CurrencyCode) ? "UNKNOWN" : inv.CurrencyCode.Trim().ToUpperInvariant();
                return (curr, curr, null, inv.Total, curr);
            }
            case SalesDimension.PaymentProvider:
            {
                var provider = raw.PrimaryProviderByInvoice.TryGetValue(inv.Id, out var p) && !string.IsNullOrWhiteSpace(p)
                    ? p.Trim()
                    : "Unpaid / Pending";
                return (provider.ToLowerInvariant(), provider, null, null, null);
            }
            case SalesDimension.UtmSource:
            {
                var source = inv.UtmSource?.Trim();
                if (string.IsNullOrWhiteSpace(source))
                {
                    return ("\0__direct__", "Direct / Unattributed", null, null, null);
                }

                return (source.ToLowerInvariant(), source, null, null, null);
            }
            case SalesDimension.UtmSourceMedium:
            {
                var source = inv.UtmSource?.Trim();
                var medium = inv.UtmMedium?.Trim();
                if (string.IsNullOrWhiteSpace(source) && string.IsNullOrWhiteSpace(medium))
                {
                    return ("\0__direct__", "Direct / None", null, null, null);
                }

                var effectiveSource = string.IsNullOrWhiteSpace(source) ? "(not set)" : source;
                var effectiveMedium = string.IsNullOrWhiteSpace(medium) ? "(none)" : medium;
                var label = $"{effectiveSource} / {effectiveMedium}";
                var key = $"{effectiveSource.ToLowerInvariant()}|{effectiveMedium.ToLowerInvariant()}";
                return (key, label, null, null, null);
            }
            case SalesDimension.UtmCampaign:
            {
                var campaign = inv.UtmCampaign?.Trim();
                if (string.IsNullOrWhiteSpace(campaign))
                {
                    return ("\0__unattributed__", "Direct / No Campaign", null, null, null);
                }

                return (campaign.ToLowerInvariant(), campaign, null, null, null);
            }
            case SalesDimension.Referrer:
            {
                var host = ExtractReferrerHost(inv.ReferringSite);
                if (string.IsNullOrWhiteSpace(host))
                {
                    return ("\0__direct__", "Direct / None", null, null, null);
                }

                return (host.ToLowerInvariant(), host, null, null, null);
            }
            default:
                return ("other", "Other", null, null, null);
        }
    }

    private static string? ExtractReferrerHost(string? referringSite)
    {
        if (string.IsNullOrWhiteSpace(referringSite))
        {
            return null;
        }

        var trimmed = referringSite.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            !string.IsNullOrWhiteSpace(uri.Host))
        {
            var host = uri.Host.Trim().ToLowerInvariant();
            return host.StartsWith("www.", StringComparison.Ordinal) && host.Length > 4
                ? host[4..]
                : host;
        }

        return trimmed;
    }

    private (decimal ExVatGross, decimal ExVatDiscount, decimal ExVatShipping) ComputeExVatInvoiceAmounts(
        DimInvoiceProjection inv,
        decimal subTotal,
        decimal discount,
        decimal orderShipping,
        decimal paymentFee,
        decimal tax,
        decimal total,
        decimal nonProductDiscount,
        Dictionary<Guid, bool> storeShipIncTax,
        bool? defaultStoreShipIncTax,
        bool runtimeShippingPricesIncludeTax,
        string reportingCurrency)
    {
        if (!inv.PricesIncludeTax)
        {
            return (subTotal, discount, orderShipping);
        }

        if (inv.AdjustedSubTotal < inv.SubTotal)
        {
            var (reconciledSub, reconciledDisc) = InvoiceTaxShippingHelper.ReconcileTaxExemptGrossSubTotalAndDiscount(
                inv.SubTotal, inv.Discount, inv.AdjustedSubTotal, nonProductDiscount, inv.CurrencyCode, currencyService);
            if (inv.SubTotal > 0m && (reconciledSub != inv.SubTotal || reconciledDisc != inv.Discount))
            {
                var scale = subTotal / inv.SubTotal;
                subTotal = RoundCurrency(reconciledSub * scale, reportingCurrency);
                discount = RoundCurrency(reconciledDisc * scale, reportingCurrency);
            }
        }

        var grossNetBase = subTotal - discount;
        var expectedExclusiveTotal = grossNetBase + orderShipping + paymentFee + tax;
        var embeddedTax = Math.Clamp(expectedExclusiveTotal - total, 0m, tax);

        var shippingEmbeddedTax = 0m;
        var storeShipFlag = inv.StoreId is Guid sid && storeShipIncTax.TryGetValue(sid, out var sFlag)
            ? sFlag
            : defaultStoreShipIncTax ?? runtimeShippingPricesIncludeTax;
        var shippingIncTax = InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(inv.ExtendedData, storeShipFlag);

        if (orderShipping > 0m && embeddedTax > 0m && shippingIncTax)
        {
            if (TryReadExtendedDecimal(inv.ExtendedData, Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var effShipRate) && effShipRate > 0m)
            {
                shippingEmbeddedTax = Math.Clamp(
                    RoundCurrency(orderShipping - (orderShipping / (1m + (effShipRate / 100m))), reportingCurrency),
                    0m, embeddedTax);
            }
            else if (grossNetBase + orderShipping > 0m)
            {
                shippingEmbeddedTax = Math.Clamp(
                    RoundCurrency(embeddedTax * (orderShipping / (grossNetBase + orderShipping)), reportingCurrency),
                    0m, embeddedTax);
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
            exVatSubTotal = RoundCurrency(subTotal * (exVatGrossNetBase / grossNetBase), reportingCurrency);
            exVatDiscount = exVatSubTotal - exVatGrossNetBase;
        }
        else
        {
            exVatSubTotal = subTotal - productEmbeddedTax;
            exVatDiscount = discount;
        }

        return (exVatSubTotal, exVatDiscount, exVatShipping);
    }

    // =========================================================================
    // Payment & Settlement FX Reconciliation Aggregation
    // =========================================================================

    private List<PaymentReconciliationRowDto> AggregatePaymentReconciliation(
        List<PaymentReconProjection> payments,
        List<PaymentReconProjection> priorOpenDisputes,
        ReportingCurrencyConverter fx)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        // Bucket by (Provider, PresentmentCurrency) so refunds & chargebacks always net against captured payments
        // even when SettlementCurrencyCode is only stamped on the parent capture.
        var buckets = new Dictionary<(string Provider, string Currency), PaymentReconAccumulator>();

        PaymentReconAccumulator GetOrCreateBucket(string provider, string curr, string? settleCurr)
        {
            var key = (provider.ToLowerInvariant(), curr);
            if (!buckets.TryGetValue(key, out var acc))
            {
                acc = new PaymentReconAccumulator(provider, curr);
                buckets[key] = acc;
            }

            if (!string.IsNullOrWhiteSpace(settleCurr))
            {
                acc.SettlementCurrencies.Add(settleCurr.Trim().ToUpperInvariant());
            }

            return acc;
        }

        foreach (var p in payments)
        {
            var provider = !string.IsNullOrWhiteSpace(p.PaymentProviderAlias)
                ? p.PaymentProviderAlias.Trim()
                : (!string.IsNullOrWhiteSpace(p.PaymentMethod) ? p.PaymentMethod.Trim() : "unknown");
            var curr = string.IsNullOrWhiteSpace(p.CurrencyCode) ? reportingCurrency : p.CurrencyCode.Trim().ToUpperInvariant();
            var invStoreCurr = string.IsNullOrWhiteSpace(p.StoreCurrencyCode) ? reportingCurrency : p.StoreCurrencyCode.Trim().ToUpperInvariant();
            var rawSettleCurr = !string.IsNullOrWhiteSpace(p.SettlementCurrencyCode)
                ? p.SettlementCurrencyCode
                : p.ParentSettlementCurrencyCode;
            var settleCurr = string.IsNullOrWhiteSpace(rawSettleCurr)
                ? string.Empty
                : rawSettleCurr.Trim().ToUpperInvariant();

            var reportingAmount = ResolveReportingAmount(
                curr, invStoreCurr, p.PricingExchangeRate,
                p.AmountInStoreCurrency, p.Amount, fx, recordSkipped: true);
            if (!reportingAmount.HasValue)
            {
                continue;
            }

            var acc = GetOrCreateBucket(provider, curr, settleCurr);
            var absReporting = Math.Abs(reportingAmount.Value);
            var absNative = Math.Abs(p.Amount);

            switch (p.PaymentType)
            {
                case PaymentType.Payment when p.CaptureStatus == PaymentCaptureStatus.Authorized:
                    acc.AuthorizedPendingCount++;
                    acc.AuthorizedPendingAmount += absReporting;
                    break;
                case PaymentType.Payment when p.CaptureStatus == PaymentCaptureStatus.Captured:
                    acc.CapturedCount++;
                    acc.CapturedAmount += absReporting;
                    acc.CapturedNativeAmount += absNative;

                    if (p.IsDisputed && string.Equals(p.DisputeStatus, "open", StringComparison.OrdinalIgnoreCase))
                    {
                        acc.OpenDisputeCount++;
                        acc.OpenDisputeAmount += absReporting;
                    }

                    // Settlement FX reconciliation (strictly separating realized FX variance from gateway processing fees)
                    if (p.SettlementAmount.HasValue || p.SettlementExchangeRate is > 0m)
                    {
                        var effectiveSettleCurr = string.IsNullOrEmpty(settleCurr) ? invStoreCurr : settleCurr;
                        var isCrossCurrencySettlement =
                            !string.Equals(curr, effectiveSettleCurr, StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(effectiveSettleCurr, invStoreCurr, StringComparison.OrdinalIgnoreCase);

                        decimal? grossSettledInReporting = null;
                        decimal? netSettledInReporting = null;

                        if (!isCrossCurrencySettlement)
                        {
                            // Same-currency domestic settlement: zero FX conversion; any delta vs SettlementAmount is gateway processing fee
                            grossSettledInReporting = absReporting;
                            netSettledInReporting = p.SettlementAmount.HasValue
                                ? fx.Convert(Math.Abs(p.SettlementAmount.Value), effectiveSettleCurr)
                                : absReporting;
                        }
                        else if (p.SettlementExchangeRate is > 0m)
                        {
                            var grossSettledInSettleCurr = RoundCurrency(absNative * p.SettlementExchangeRate.Value, effectiveSettleCurr);
                            grossSettledInReporting = fx.Convert(grossSettledInSettleCurr, effectiveSettleCurr);
                            netSettledInReporting = p.SettlementAmount.HasValue
                                ? fx.Convert(Math.Abs(p.SettlementAmount.Value), effectiveSettleCurr)
                                : grossSettledInReporting;
                        }
                        else if (p.SettlementAmount.HasValue)
                        {
                            // Cross-currency without explicit settlement exchange rate
                            netSettledInReporting = fx.Convert(Math.Abs(p.SettlementAmount.Value), effectiveSettleCurr);
                            grossSettledInReporting = netSettledInReporting;
                        }

                        if (grossSettledInReporting.HasValue && netSettledInReporting.HasValue)
                        {
                            acc.SettledPaymentCount++;
                            acc.ExpectedStoreAmount += absReporting;
                            acc.GrossSettledAmount += grossSettledInReporting.Value;
                            acc.SettledAmount += netSettledInReporting.Value;

                            var weight = absNative > 0m ? absNative : 1m;
                            if (p.PricingExchangeRate is > 0m)
                            {
                                acc.PricingRateWeightedSum += weight * p.PricingExchangeRate.Value;
                                acc.PricingRateWeight += weight;
                            }

                            if (p.SettlementExchangeRate is > 0m)
                            {
                                acc.SettlementRateWeightedSum += weight * p.SettlementExchangeRate.Value;
                                acc.SettlementRateWeight += weight;
                            }
                        }
                    }
                    break;
                case PaymentType.Refund:
                case PaymentType.PartialRefund:
                    acc.RefundCount++;
                    acc.RefundedAmount += absReporting;
                    break;
                case PaymentType.Chargeback:
                    acc.ChargebackCount++;
                    acc.ChargedBackAmount += absReporting;
                    break;
            }
        }

        // Open disputes opened during [start, end] for payments captured in a prior period
        foreach (var p in priorOpenDisputes)
        {
            if (!p.IsDisputed || !string.Equals(p.DisputeStatus, "open", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var provider = !string.IsNullOrWhiteSpace(p.PaymentProviderAlias)
                ? p.PaymentProviderAlias.Trim()
                : (!string.IsNullOrWhiteSpace(p.PaymentMethod) ? p.PaymentMethod.Trim() : "unknown");
            var curr = string.IsNullOrWhiteSpace(p.CurrencyCode) ? reportingCurrency : p.CurrencyCode.Trim().ToUpperInvariant();
            var invStoreCurr = string.IsNullOrWhiteSpace(p.StoreCurrencyCode) ? reportingCurrency : p.StoreCurrencyCode.Trim().ToUpperInvariant();
            var settleCurr = string.IsNullOrWhiteSpace(p.SettlementCurrencyCode)
                ? string.Empty
                : p.SettlementCurrencyCode.Trim().ToUpperInvariant();

            var reportingAmount = ResolveReportingAmount(
                curr, invStoreCurr, p.PricingExchangeRate,
                p.AmountInStoreCurrency, p.Amount, fx, recordSkipped: true);
            if (!reportingAmount.HasValue)
            {
                continue;
            }

            var acc = GetOrCreateBucket(provider, curr, settleCurr);
            acc.OpenDisputeCount++;
            acc.OpenDisputeAmount += Math.Abs(reportingAmount.Value);
        }

        return buckets.Values.Select(acc =>
        {
            var captured = RoundCurrency(acc.CapturedAmount, reportingCurrency);
            var refunded = RoundCurrency(acc.RefundedAmount, reportingCurrency);
            var chargedBack = RoundCurrency(acc.ChargedBackAmount, reportingCurrency);
            var expected = RoundCurrency(acc.ExpectedStoreAmount, reportingCurrency);
            var grossSettled = RoundCurrency(acc.GrossSettledAmount, reportingCurrency);
            var settled = RoundCurrency(acc.SettledAmount, reportingCurrency);
            var providerFees = RoundCurrency(grossSettled - settled, reportingCurrency);
            var fxVariance = RoundCurrency(grossSettled - expected, reportingCurrency);

            // The shop got the money of a gift card when it sold the card
            var isGiftCard = string.Equals(acc.Provider, Constants.PaymentProviders.Aliases.GiftCard, StringComparison.OrdinalIgnoreCase);
            var kept = RoundCurrency(captured - refunded - chargedBack, reportingCurrency);
            var settlementCurrencyLabel = acc.SettlementCurrencies.Count == 0
                ? null
                : string.Join(", ", acc.SettlementCurrencies.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));

            return new PaymentReconciliationRowDto
            {
                PaymentProviderAlias = acc.Provider,
                CurrencyCode = acc.CurrencyCode,
                SettlementCurrencyCode = settlementCurrencyLabel,
                CapturedCount = acc.CapturedCount,
                CapturedAmount = captured,
                CapturedNativeAmount = RoundCurrency(acc.CapturedNativeAmount, acc.CurrencyCode),
                AuthorizedPendingCount = acc.AuthorizedPendingCount,
                AuthorizedPendingAmount = RoundCurrency(acc.AuthorizedPendingAmount, reportingCurrency),
                RefundCount = acc.RefundCount,
                RefundedAmount = refunded,
                ChargebackCount = acc.ChargebackCount,
                ChargedBackAmount = chargedBack,
                OpenDisputeCount = acc.OpenDisputeCount,
                OpenDisputeAmount = RoundCurrency(acc.OpenDisputeAmount, reportingCurrency),
                NetCollectedAmount = isGiftCard ? 0m : kept,
                GiftCardsRedeemedAmount = isGiftCard ? kept : 0m,
                SettledPaymentCount = acc.SettledPaymentCount,
                ExpectedStoreAmount = expected,
                GrossSettledAmount = grossSettled,
                SettledAmount = settled,
                ProviderFeesAmount = providerFees,
                RealizedFxVariance = fxVariance,
                AveragePricingRate = acc.PricingRateWeight > 0m ? Math.Round(acc.PricingRateWeightedSum / acc.PricingRateWeight, 6) : null,
                AverageSettlementRate = acc.SettlementRateWeight > 0m ? Math.Round(acc.SettlementRateWeightedSum / acc.SettlementRateWeight, 6) : null
            };
        }).ToList();
    }

    // =========================================================================
    // Inventory Valuation & Health
    // =========================================================================

    private async Task<(HashSet<Guid>? AllowedProductRootIds, HashSet<Guid>? AllowedWarehouseIds)>
        ResolveStoreCatalogAndWarehouseRestrictionsAsync(MerchelloDbContext db, CancellationToken cancellationToken)
    {
        if (storeContext == null)
        {
            return (null, null);
        }

        if (!storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId is Guid activeStoreId &&
            activeStoreId != Guid.Empty)
        {
            var store = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => s.Id == activeStoreId)
                .Select(s => new { s.RestrictCatalogToAssignedProducts, s.RestrictWarehousesToAssigned })
                .FirstOrDefaultAsync(cancellationToken);

            HashSet<Guid>? allowedRoots = null;
            HashSet<Guid>? allowedWarehouses = null;

            if (store?.RestrictCatalogToAssignedProducts == true)
            {
                var ids = await db.MerchelloStoreProducts
                    .AsNoTracking()
                    .Where(sp => sp.StoreId == activeStoreId)
                    .Select(sp => sp.ProductRootId)
                    .ToListAsync(cancellationToken);
                allowedRoots = ids.ToHashSet();
            }

            if (store?.RestrictWarehousesToAssigned == true)
            {
                var ids = await db.MerchelloStoreWarehouses
                    .AsNoTracking()
                    .Where(sw => sw.StoreId == activeStoreId)
                    .Select(sw => sw.WarehouseId)
                    .ToListAsync(cancellationToken);
                allowedWarehouses = ids.ToHashSet();
            }

            return (allowedRoots, allowedWarehouses);
        }

        if (storeContext.GetScopeFilter() is { IsAllStores: true, AllowedStoreIds: { } allowedStoreIds })
        {
            if (allowedStoreIds.Count == 0)
            {
                return ([], []);
            }

            var storeIdList = allowedStoreIds.ToList();
            var stores = await db.MerchelloStores
                .AsNoTracking()
                .Where(s => storeIdList.Contains(s.Id))
                .Select(s => new { s.Id, s.RestrictCatalogToAssignedProducts, s.RestrictWarehousesToAssigned })
                .ToListAsync(cancellationToken);

            if (stores.Count == 0)
            {
                return ([], []);
            }

            HashSet<Guid>? allowedRoots = null;
            if (stores.All(s => s.RestrictCatalogToAssignedProducts))
            {
                var ids = await db.MerchelloStoreProducts
                    .AsNoTracking()
                    .Where(sp => storeIdList.Contains(sp.StoreId))
                    .Select(sp => sp.ProductRootId)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                allowedRoots = ids.ToHashSet();
            }

            HashSet<Guid>? allowedWarehouses = null;
            if (stores.All(s => s.RestrictWarehousesToAssigned))
            {
                var ids = await db.MerchelloStoreWarehouses
                    .AsNoTracking()
                    .Where(sw => storeIdList.Contains(sw.StoreId))
                    .Select(sw => sw.WarehouseId)
                    .Distinct()
                    .ToListAsync(cancellationToken);
                allowedWarehouses = ids.ToHashSet();
            }

            return (allowedRoots, allowedWarehouses);
        }

        return (null, null);
    }

    private List<InventoryValuationRowDto> BuildInventoryValuationRows(
        InventoryRawData raw,
        string reportingCurrency,
        int lowStockThreshold,
        int deadStockDays,
        int periodDays,
        DateTime referenceUtc)
    {
        var rows = new List<InventoryValuationRowDto>(raw.StockRows.Count);
        foreach (var s in raw.StockRows)
        {
            var available = s.Stock - s.ReservedStock;
            var effectiveReorder = s.ReorderPoint ?? lowStockThreshold;
            var unitsSold = raw.PeriodSales.GetValueOrDefault((s.ProductId, s.WarehouseId), 0);
            DateTime? lastSold = raw.LastSoldByKey.TryGetValue((s.ProductId, s.WarehouseId), out var ls) ? ls : null;

            var daysSinceLastSale = lastSold.HasValue
                ? Math.Max(0, (int)(referenceUtc - lastSold.Value.Date).TotalDays)
                : Math.Max(0, (int)(referenceUtc - s.ProductDateCreated.Date).TotalDays);

            // Mutually exclusive health classification (OutOfStock -> DeadStock -> LowStock -> Healthy)
            // so badge counts partition TotalSkus cleanly and stagnant items never contradict DeadStock filters.
            var isOutOfStock = s.TrackStock && available <= 0;
            var isDeadStock = s.TrackStock && !isOutOfStock && s.Stock > 0 && unitsSold == 0 && daysSinceLastSale >= deadStockDays;
            var isLowStock = s.TrackStock && !isOutOfStock && !isDeadStock && available > 0 && available <= effectiveReorder;

            var healthStatus = !s.TrackStock ? "Untracked"
                : isOutOfStock ? "OutOfStock"
                : isDeadStock ? "DeadStock"
                : isLowStock ? "LowStock"
                : "Healthy";

            var denom = s.TrackStock ? unitsSold + Math.Max(0, s.Stock) : 0;
            var sellThrough = denom > 0 ? Math.Round((decimal)unitsSold / denom * 100m, 2) : 0m;

            int? daysRemaining = null;
            if (s.TrackStock && unitsSold > 0 && available > 0)
            {
                var dailyRate = (decimal)unitsSold / periodDays;
                if (dailyRate > 0m)
                {
                    daysRemaining = (int)Math.Round(available / dailyRate, MidpointRounding.AwayFromZero);
                }
            }

            var onHandForValuation = s.TrackStock ? Math.Max(0, s.Stock) : 0;
            var effectiveUnitPrice = ProductSalePricingExtensions.GetEffectiveSalePricing(
                s.Price, s.OnSale, s.PreviousPrice, s.SaleStartUtc, s.SaleEndUtc).EffectivePrice;
            var costValue = RoundCurrency(onHandForValuation * s.CostOfGoods, reportingCurrency);
            var retailValue = RoundCurrency(onHandForValuation * effectiveUnitPrice, reportingCurrency);
            var vendor = ResolveProductVendor(s.RootVendor, s.VariantBrand, s.RootBrand, s.RootExtendedData);

            rows.Add(new InventoryValuationRowDto
            {
                ProductId = s.ProductId,
                ProductRootId = s.ProductRootId,
                WarehouseId = s.WarehouseId,
                WarehouseName = s.WarehouseName,
                Sku = s.Sku,
                ProductName = s.RootName,
                VariantName = !string.Equals(s.VariantName, s.RootName, StringComparison.OrdinalIgnoreCase) ? s.VariantName : null,
                Vendor = vendor,
                TrackStock = s.TrackStock,
                OnHand = s.Stock,
                Reserved = s.ReservedStock,
                Available = available,
                EffectiveReorderPoint = effectiveReorder,
                UnitCost = s.CostOfGoods,
                UnitPrice = effectiveUnitPrice,
                InventoryCostValue = costValue,
                InventoryRetailValue = retailValue,
                UnitsSoldInPeriod = unitsSold,
                SellThroughRatePercent = sellThrough,
                LastSoldUtc = lastSold,
                DaysSinceLastSale = lastSold.HasValue ? daysSinceLastSale : null,
                DaysOfInventoryRemaining = daysRemaining,
                HealthStatus = healthStatus,
                IsLowStock = isLowStock,
                IsOutOfStock = isOutOfStock,
                IsDeadStock = isDeadStock
            });
        }

        return rows;
    }

    // =========================================================================
    // Customer LTV & Cohort Retention Aggregation
    // =========================================================================

    private static string ResolveCohortCustomerKey(Guid customerId, string? email, Guid fallbackInvoiceId)
    {
        if (customerId != Guid.Empty)
        {
            return $"id:{customerId:N}";
        }

        if (!string.IsNullOrWhiteSpace(email))
        {
            return $"email:{email.Trim().ToLowerInvariant()}";
        }

        return $"anon:{fallbackInvoiceId:N}";
    }

    private void ApplyCohortRefundAdjustment(
        Dictionary<string, CustomerHistoryAccumulator> customerRecords,
        CohortRefundProjection refund,
        ReportingCurrencyConverter fx,
        DateTime start,
        DateTime end,
        string reportingCurrency)
    {
        var customerKey = ResolveCohortCustomerKey(refund.CustomerId, refund.Email, refund.InvoiceId);
        if (!customerRecords.TryGetValue(customerKey, out var acc))
        {
            return;
        }

        var invStoreCurr = string.IsNullOrWhiteSpace(refund.StoreCurrencyCode) ? reportingCurrency : refund.StoreCurrencyCode;
        var converted = ResolveReportingAmount(
            refund.CurrencyCode, invStoreCurr, refund.PricingExchangeRate,
            refund.AmountInStoreCurrency, refund.Amount, fx, recordSkipped: false);
        if (!converted.HasValue)
        {
            return;
        }

        var refundAbs = Math.Abs(converted.Value);
        acc.LifetimeRevenue -= refundAbs;

        var invMonthKey = new DateTime(refund.InvoiceDateCreated.Year, refund.InvoiceDateCreated.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        if (acc.MonthlyRevenue.TryGetValue(invMonthKey, out var currentMonthRev))
        {
            acc.MonthlyRevenue[invMonthKey] = currentMonthRev - refundAbs;
        }

        if (refund.InvoiceDateCreated >= start && refund.InvoiceDateCreated <= end)
        {
            acc.PeriodRevenue -= refundAbs;
        }
    }

    private CustomerCohortReportDto BuildCustomerCohortReport(
        Dictionary<string, CustomerHistoryAccumulator> customerRecords,
        DateTime start,
        DateTime end,
        int maxCohortMonths,
        string reportingCurrency)
    {
        // First-time vs Returning in selected period
        var newCustomerCount = 0;
        var returningCustomerCount = 0;
        var newCustomerRevenue = 0m;
        var returningCustomerRevenue = 0m;
        var newCustomerOrders = 0;
        var returningCustomerOrders = 0;

        var allLtvs = new List<decimal>(customerRecords.Count);
        var repeatBuyers = 0;
        var totalLifetimeOrders = 0;

        foreach (var c in customerRecords.Values)
        {
            var clampedLtv = Math.Max(0m, c.LifetimeRevenue);
            allLtvs.Add(clampedLtv);
            totalLifetimeOrders += c.LifetimeOrderCount;
            if (c.LifetimeOrderCount >= 2 && clampedLtv > 0m)
            {
                repeatBuyers++;
            }

            if (c.PeriodOrderCount > 0)
            {
                var clampedPeriodRev = Math.Max(0m, c.PeriodRevenue);
                if (c.FirstOrderUtc >= start && c.FirstOrderUtc <= end)
                {
                    newCustomerCount++;
                    newCustomerRevenue += clampedPeriodRev;
                    newCustomerOrders += c.PeriodOrderCount;
                }
                else
                {
                    returningCustomerCount++;
                    returningCustomerRevenue += clampedPeriodRev;
                    returningCustomerOrders += c.PeriodOrderCount;
                }
            }
        }

        allLtvs.Sort();
        var totalCustomers = customerRecords.Count;
        var avgLtv = totalCustomers > 0 ? RoundCurrency(allLtvs.Sum() / totalCustomers, reportingCurrency) : 0m;
        var medianLtv = RoundCurrency(ComputePercentile(allLtvs, 0.50m), reportingCurrency);
        var p75Ltv = RoundCurrency(ComputePercentile(allLtvs, 0.75m), reportingCurrency);
        var p90Ltv = RoundCurrency(ComputePercentile(allLtvs, 0.90m), reportingCurrency);
        var avgOrders = totalCustomers > 0 ? Math.Round((decimal)totalLifetimeOrders / totalCustomers, 2) : 0m;
        var repeatRate = totalCustomers > 0 ? Math.Round((decimal)repeatBuyers / totalCustomers * 100m, 2) : 0m;

        var periodActiveCustomers = newCustomerCount + returningCustomerCount;
        var periodReturningRate = periodActiveCustomers > 0
            ? Math.Round((decimal)returningCustomerCount / periodActiveCustomers * 100m, 2)
            : 0m;

        // Monthly cohort retention matrix (most recent maxCohortMonths ending at end.Month)
        var endMonth = new DateTime(end.Year, end.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var earliestCohortMonth = endMonth.AddMonths(-(maxCohortMonths - 1));

        var cohortsByMonth = customerRecords.Values
            .GroupBy(c => new DateTime(c.FirstOrderUtc.Year, c.FirstOrderUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc))
            .Where(g => g.Key >= earliestCohortMonth && g.Key <= endMonth)
            .OrderBy(g => g.Key)
            .ToList();

        var maxOffsetObserved = 0;
        var cohortRows = new List<CustomerCohortRowDto>(cohortsByMonth.Count);

        foreach (var grp in cohortsByMonth)
        {
            var cohortMonth = grp.Key;
            var members = grp.ToList();
            var cohortSize = members.Count;
            var cohortTotalRev = RoundCurrency(members.Sum(m => Math.Max(0m, m.LifetimeRevenue)), reportingCurrency);
            var avgCohortLtv = cohortSize > 0 ? RoundCurrency(cohortTotalRev / cohortSize, reportingCurrency) : 0m;

            var monthsElapsed = ((endMonth.Year - cohortMonth.Year) * 12) + (endMonth.Month - cohortMonth.Month);
            var maxOffsetForRow = Math.Min(monthsElapsed, maxCohortMonths - 1);
            if (maxOffsetForRow > maxOffsetObserved)
            {
                maxOffsetObserved = maxOffsetForRow;
            }

            var periods = new List<CustomerCohortPeriodCellDto>(maxOffsetForRow + 1);
            for (var offset = 0; offset <= maxOffsetForRow; offset++)
            {
                var targetMonth = cohortMonth.AddMonths(offset);
                var activeCount = 0;
                var monthRev = 0m;

                foreach (var member in members)
                {
                    // Exclude 100%-refunded months (net revenue <= 0) from active customer retention
                    if (member.MonthlyRevenue.TryGetValue(targetMonth, out var rev) && rev > 0m)
                    {
                        activeCount++;
                        monthRev += rev;
                    }
                }

                var retention = cohortSize > 0 ? Math.Round((decimal)activeCount / cohortSize * 100m, 1) : 0m;
                periods.Add(new CustomerCohortPeriodCellDto
                {
                    MonthOffset = offset,
                    ActiveCustomers = activeCount,
                    RetentionRatePercent = retention,
                    Revenue = RoundCurrency(monthRev, reportingCurrency)
                });
            }

            cohortRows.Add(new CustomerCohortRowDto
            {
                CohortMonth = cohortMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                CohortSize = cohortSize,
                CohortTotalRevenue = cohortTotalRev,
                AverageCohortLtv = avgCohortLtv,
                Periods = periods
            });
        }

        return new CustomerCohortReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            NewCustomerCount = newCustomerCount,
            ReturningCustomerCount = returningCustomerCount,
            NewCustomerRevenue = RoundCurrency(newCustomerRevenue, reportingCurrency),
            ReturningCustomerRevenue = RoundCurrency(returningCustomerRevenue, reportingCurrency),
            NewCustomerOrderCount = newCustomerOrders,
            ReturningCustomerOrderCount = returningCustomerOrders,
            NewCustomerAverageOrderValue = newCustomerOrders > 0 ? RoundCurrency(newCustomerRevenue / newCustomerOrders, reportingCurrency) : 0m,
            ReturningCustomerAverageOrderValue = returningCustomerOrders > 0 ? RoundCurrency(returningCustomerRevenue / returningCustomerOrders, reportingCurrency) : 0m,
            ReturningCustomerRatePercent = periodReturningRate,
            TotalCustomersWithOrders = totalCustomers,
            AverageLtv = avgLtv,
            MedianLtv = medianLtv,
            P75Ltv = p75Ltv,
            P90Ltv = p90Ltv,
            AverageOrdersPerCustomer = avgOrders,
            RepeatPurchaseRatePercent = repeatRate,
            MaxMonthOffset = maxOffsetObserved,
            Cohorts = cohortRows
        };
    }

    private static decimal ComputePercentile(List<decimal> sortedValues, decimal percentile)
    {
        if (sortedValues.Count == 0)
        {
            return 0m;
        }

        if (sortedValues.Count == 1)
        {
            return sortedValues[0];
        }

        var rank = (sortedValues.Count - 1) * percentile;
        var lowerIdx = (int)Math.Floor(rank);
        var upperIdx = (int)Math.Ceiling(rank);
        if (lowerIdx == upperIdx)
        {
            return sortedValues[lowerIdx];
        }

        var fraction = rank - lowerIdx;
        return sortedValues[lowerIdx] + ((sortedValues[upperIdx] - sortedValues[lowerIdx]) * fraction);
    }

    // =========================================================================
    // Sorting & Paging Helpers (Operates on Aggregated Report Buckets)
    // =========================================================================

    private static List<TaxLiabilityRowDto> SortTaxLiabilityRows(List<TaxLiabilityRowDto> rows, string? sortBy, string? sortDir)
    {
        var asc = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        return (sortBy?.Trim().ToLowerInvariant(), asc) switch
        {
            ("country", true) => rows.OrderBy(r => r.CountryName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.RegionName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("country", false) => rows.OrderByDescending(r => r.CountryName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.RegionName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("taxgroup", true) => rows.OrderBy(r => r.TaxGroupName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("taxgroup", false) => rows.OrderByDescending(r => r.TaxGroupName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("rate", true) => rows.OrderBy(r => r.TaxRate).ToList(),
            ("rate", false) => rows.OrderByDescending(r => r.TaxRate).ToList(),
            ("netsales", true) => rows.OrderBy(r => r.NetSales).ToList(),
            ("netsales", false) => rows.OrderByDescending(r => r.NetSales).ToList(),
            ("taxablesales", true) => rows.OrderBy(r => r.TaxableSales).ToList(),
            ("taxablesales", false) => rows.OrderByDescending(r => r.TaxableSales).ToList(),
            ("exemptsales", true) => rows.OrderBy(r => r.ExemptSales).ToList(),
            ("exemptsales", false) => rows.OrderByDescending(r => r.ExemptSales).ToList(),
            ("invoices", true) => rows.OrderBy(r => r.InvoiceCount).ToList(),
            ("invoices", false) => rows.OrderByDescending(r => r.InvoiceCount).ToList(),
            ("taxcollected", true) => rows.OrderBy(r => r.TaxCollected).ToList(),
            _ => rows.OrderByDescending(r => r.TaxCollected).ThenByDescending(r => r.NetSales).ToList()
        };
    }

    private static List<ProductPerformanceRowDto> SortProductPerformanceRows(List<ProductPerformanceRowDto> rows, string? sortBy, string? sortDir)
    {
        var asc = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        return (sortBy?.Trim().ToLowerInvariant(), asc) switch
        {
            ("label", true) => rows.OrderBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList(),
            ("label", false) => rows.OrderByDescending(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList(),
            ("unitssold", true) => rows.OrderBy(r => r.UnitsSold).ThenBy(r => r.NetRevenue).ToList(),
            ("unitssold", false) => rows.OrderByDescending(r => r.UnitsSold).ThenByDescending(r => r.NetRevenue).ToList(),
            ("orders", true) => rows.OrderBy(r => r.OrderCount).ToList(),
            ("orders", false) => rows.OrderByDescending(r => r.OrderCount).ToList(),
            ("grossrevenue", true) => rows.OrderBy(r => r.GrossRevenue).ToList(),
            ("grossrevenue", false) => rows.OrderByDescending(r => r.GrossRevenue).ToList(),
            ("grossprofit", true) => rows.OrderBy(r => r.GrossProfit).ToList(),
            ("grossprofit", false) => rows.OrderByDescending(r => r.GrossProfit).ToList(),
            ("margin", true) => rows.OrderBy(r => r.GrossMarginPercent).ToList(),
            ("margin", false) => rows.OrderByDescending(r => r.GrossMarginPercent).ToList(),
            ("returnrate", true) => rows.OrderBy(r => r.ReturnRatePercent).ToList(),
            ("returnrate", false) => rows.OrderByDescending(r => r.ReturnRatePercent).ToList(),
            ("netrevenue", true) => rows.OrderBy(r => r.NetRevenue).ToList(),
            _ => rows.OrderByDescending(r => r.NetRevenue).ThenByDescending(r => r.UnitsSold).ToList()
        };
    }

    private static List<DimensionalSalesRowDto> SortDimensionalRows(List<DimensionalSalesRowDto> rows, string? sortBy, string? sortDir)
    {
        var asc = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        return (sortBy?.Trim().ToLowerInvariant(), asc) switch
        {
            ("label", true) => rows.OrderBy(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList(),
            ("label", false) => rows.OrderByDescending(r => r.Label, StringComparer.OrdinalIgnoreCase).ToList(),
            ("orders", true) => rows.OrderBy(r => r.OrderCount).ToList(),
            ("orders", false) => rows.OrderByDescending(r => r.OrderCount).ToList(),
            ("grosssales", true) => rows.OrderBy(r => r.GrossSales).ToList(),
            ("grosssales", false) => rows.OrderByDescending(r => r.GrossSales).ToList(),
            ("discounts", true) => rows.OrderBy(r => r.Discounts).ToList(),
            ("discounts", false) => rows.OrderByDescending(r => r.Discounts).ToList(),
            ("netsales", true) => rows.OrderBy(r => r.NetSales).ToList(),
            ("netsales", false) => rows.OrderByDescending(r => r.NetSales).ToList(),
            ("aov", true) => rows.OrderBy(r => r.AverageOrderValue).ToList(),
            ("aov", false) => rows.OrderByDescending(r => r.AverageOrderValue).ToList(),
            ("totalsales", true) => rows.OrderBy(r => r.TotalSales).ToList(),
            _ => rows.OrderByDescending(r => r.TotalSales).ThenByDescending(r => r.OrderCount).ToList()
        };
    }

    private static List<PaymentReconciliationRowDto> SortPaymentReconciliationRows(List<PaymentReconciliationRowDto> rows, string? sortBy, string? sortDir)
    {
        var asc = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        return (sortBy?.Trim().ToLowerInvariant(), asc) switch
        {
            ("provider", true) => rows.OrderBy(r => r.PaymentProviderAlias, StringComparer.OrdinalIgnoreCase).ToList(),
            ("provider", false) => rows.OrderByDescending(r => r.PaymentProviderAlias, StringComparer.OrdinalIgnoreCase).ToList(),
            ("currency", true) => rows.OrderBy(r => r.CurrencyCode, StringComparer.OrdinalIgnoreCase).ToList(),
            ("currency", false) => rows.OrderByDescending(r => r.CurrencyCode, StringComparer.OrdinalIgnoreCase).ToList(),
            ("captured", true) => rows.OrderBy(r => r.CapturedAmount).ToList(),
            ("captured", false) => rows.OrderByDescending(r => r.CapturedAmount).ToList(),
            ("refunded", true) => rows.OrderBy(r => r.RefundedAmount).ToList(),
            ("refunded", false) => rows.OrderByDescending(r => r.RefundedAmount).ToList(),
            ("fxvariance", true) => rows.OrderBy(r => r.RealizedFxVariance).ToList(),
            ("fxvariance", false) => rows.OrderByDescending(r => r.RealizedFxVariance).ToList(),
            ("netcollected", true) => rows.OrderBy(r => r.NetCollectedAmount).ToList(),
            _ => rows.OrderByDescending(r => r.NetCollectedAmount).ThenByDescending(r => r.CapturedAmount).ToList()
        };
    }

    private static List<InventoryValuationRowDto> SortInventoryRows(List<InventoryValuationRowDto> rows, string? sortBy, string? sortDir)
    {
        var asc = string.Equals(sortDir, "asc", StringComparison.OrdinalIgnoreCase);
        return (sortBy?.Trim().ToLowerInvariant(), asc) switch
        {
            ("sku", true) => rows.OrderBy(r => r.Sku, StringComparer.OrdinalIgnoreCase).ToList(),
            ("sku", false) => rows.OrderByDescending(r => r.Sku, StringComparer.OrdinalIgnoreCase).ToList(),
            ("product", true) => rows.OrderBy(r => r.ProductName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("product", false) => rows.OrderByDescending(r => r.ProductName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("warehouse", true) => rows.OrderBy(r => r.WarehouseName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("warehouse", false) => rows.OrderByDescending(r => r.WarehouseName, StringComparer.OrdinalIgnoreCase).ToList(),
            ("onhand", true) => rows.OrderBy(r => r.OnHand).ToList(),
            ("onhand", false) => rows.OrderByDescending(r => r.OnHand).ToList(),
            ("available", true) => rows.OrderBy(r => r.Available).ToList(),
            ("available", false) => rows.OrderByDescending(r => r.Available).ToList(),
            ("unitssold", true) => rows.OrderBy(r => r.UnitsSoldInPeriod).ToList(),
            ("unitssold", false) => rows.OrderByDescending(r => r.UnitsSoldInPeriod).ToList(),
            ("sellthrough", true) => rows.OrderBy(r => r.SellThroughRatePercent).ToList(),
            ("sellthrough", false) => rows.OrderByDescending(r => r.SellThroughRatePercent).ToList(),
            ("dayssincelast", true) => rows.OrderBy(r => r.DaysSinceLastSale ?? int.MaxValue).ToList(),
            ("dayssincelast", false) => rows.OrderByDescending(r => r.DaysSinceLastSale ?? -1).ToList(),
            ("costvalue", true) => rows.OrderBy(r => r.InventoryCostValue).ToList(),
            _ => rows.OrderByDescending(r => r.InventoryCostValue).ThenByDescending(r => r.OnHand).ToList()
        };
    }

    private static (int Page, int PageSize, int TotalPages, List<T> Items) PaginateAggregatedRows<T>(
        List<T> sortedRows,
        int requestedPage,
        int requestedPageSize)
    {
        if (requestedPageSize <= 0)
        {
            return (1, sortedRows.Count, 1, sortedRows);
        }

        var pageSize = Math.Clamp(requestedPageSize, 1, MaxPageSize);
        var totalPages = sortedRows.Count == 0 ? 1 : (int)Math.Ceiling(sortedRows.Count / (double)pageSize);
        var page = Math.Clamp(requestedPage, 1, totalPages);
        var offset = (page - 1) * pageSize;
        var count = Math.Min(pageSize, Math.Max(0, sortedRows.Count - offset));
        var slice = count > 0 ? sortedRows.GetRange(offset, count) : [];
        return (page, pageSize, totalPages, slice);
    }

    // =========================================================================
    // Currency, Date & ExtendedData Helpers
    // =========================================================================

    private decimal RoundCurrency(decimal amount, string currencyCode)
        => currencyService.Round(amount, currencyCode);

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
        var amountInStore = ResolveInvoiceStoreAmount(
            currencyCode, effectiveInvoiceStoreCurrency, pricingExchangeRate, storedInStoreCurrency, presentmentAmount);
        if (!amountInStore.HasValue)
        {
            if (recordSkipped)
            {
                fx.RecordSkipped(currencyCode, effectiveInvoiceStoreCurrency, presentmentAmount);
            }
            return null;
        }

        var converted = fx.Convert(amountInStore.Value, effectiveInvoiceStoreCurrency);
        if (!converted.HasValue && recordSkipped)
        {
            fx.RecordSkipped(effectiveInvoiceStoreCurrency, fx.ReportingCurrencyCode, amountInStore.Value);
        }

        return converted;
    }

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

    private static string? ResolveProductVendor(
        string? rootVendor,
        string? variantBrand,
        string? rootBrand,
        Dictionary<string, object>? rootExtendedData)
    {
        if (!string.IsNullOrWhiteSpace(rootVendor))
        {
            return rootVendor.Trim();
        }

        if (!string.IsNullOrWhiteSpace(variantBrand))
        {
            return variantBrand.Trim();
        }

        if (!string.IsNullOrWhiteSpace(rootBrand))
        {
            return rootBrand.Trim();
        }

        var fromVendor = ReadExtendedString(rootExtendedData, "Vendor");
        if (!string.IsNullOrWhiteSpace(fromVendor))
        {
            return fromVendor.Trim();
        }

        var fromShopifyVendor = ReadExtendedString(rootExtendedData, "Shopify:Vendor");
        return string.IsNullOrWhiteSpace(fromShopifyVendor) ? null : fromShopifyVendor.Trim();
    }

    private static string? ReadExtendedString(Dictionary<string, object>? extendedData, string key)
    {
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return null;
        }

        var unwrapped = raw.UnwrapJsonElement();
        return unwrapped?.ToString();
    }

    private static bool TryReadExtendedBool(Dictionary<string, object>? extendedData, string key, out bool value)
    {
        value = false;
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
        {
            return false;
        }

        var unwrapped = raw.UnwrapJsonElement();
        if (unwrapped is bool b)
        {
            value = b;
            return true;
        }

        return unwrapped != null && bool.TryParse(unwrapped.ToString(), out value);
    }

    private static bool TryReadExtendedDecimal(Dictionary<string, object>? extendedData, string key, out decimal value)
    {
        value = 0m;
        if (extendedData == null || !extendedData.TryGetValue(key, out var raw) || raw == null)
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

        return decimal.TryParse(unwrapped?.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
    }

    // =========================================================================
    // Internal Projections & Accumulators
    // =========================================================================

    private sealed record TaxInvoiceProjection(
        Guid Id,
        Guid? StoreId,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Discount,
        decimal? DiscountInStoreCurrency,
        decimal AdjustedSubTotal,
        decimal Tax,
        decimal? TaxInStoreCurrency,
        decimal Total,
        decimal? TotalInStoreCurrency,
        bool PricesIncludeTax,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        string? ShippingCountryCode,
        string? ShippingCountry,
        string? ShippingRegionCode,
        string? ShippingRegionName,
        string? BillingCountryCode,
        string? BillingCountry,
        string? BillingRegionCode,
        string? BillingRegionName,
        Dictionary<string, object>? ExtendedData,
        decimal? PaymentFee = null,
        decimal? PaymentFeeInStoreCurrency = null);

    private sealed record TaxOrderProjection(
        Guid InvoiceId,
        Guid WarehouseId,
        decimal ShippingCost,
        decimal? ShippingCostInStoreCurrency);

    private sealed record TaxStoreConfigProjection(
        Guid Id,
        bool IsDefault,
        bool ShippingPricesIncludeTax,
        TaxCalculationSource TaxCalculationSource,
        Guid? DefaultWarehouseId,
        string? HomeTaxCountryCode,
        string? DefaultShippingCountry);

    private sealed record TaxOriginAddressProjection(
        Guid WarehouseId,
        string? CountryCode,
        string? Country,
        string? RegionCode,
        string? RegionName);

    private sealed record TaxLineItemProjection(
        Guid Id,
        Guid InvoiceId,
        Guid? ProductId,
        string? Sku,
        string? DependantLineItemSku,
        LineItemType LineItemType,
        int Quantity,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        bool IsTaxable,
        decimal TaxRate,
        Guid? TaxGroupId,
        Dictionary<string, object>? ExtendedData);

    private sealed record TaxLiabilityRawData(
        List<TaxInvoiceProjection> Invoices,
        HashSet<Guid> PeriodInvoiceIds,
        List<TaxOrderProjection> Orders,
        List<TaxLineItemProjection> LineItems,
        List<DimRefundProjection> Refunds,
        List<DimCompletedReturnProjection> StoreCreditReturns,
        Dictionary<Guid, string> TaxGroupNames,
        Dictionary<Guid, Guid> ProductTaxGroups,
        Dictionary<Guid, TaxStoreConfigProjection> StoreConfigs,
        TaxStoreConfigProjection? DefaultStoreConfig,
        Dictionary<Guid, TaxOriginAddressProjection> WarehouseOrigins)
    {
        public static TaxLiabilityRawData Empty { get; } = new([], [], [], [], [], [], [], [], [], null, []);
    }

    private readonly record struct TaxBucketKey(
        string CountryCode,
        string CountryName,
        string RegionCode,
        string RegionName,
        Guid? TaxGroupId,
        string TaxGroupName,
        decimal TaxRate,
        string TaxStatus,
        bool IsReverseCharge,
        bool IsTaxExempt);

    private sealed class TaxBucketAccumulator
    {
        public HashSet<Guid> InvoiceIds { get; } = [];
        public decimal NetSales { get; set; }
        public decimal TaxableSales { get; set; }
        public decimal ExemptSales { get; set; }
        public decimal TaxCollected { get; set; }
    }

    /// <param name="PricesIncludeTax">Whether the line was priced with tax.</param>
    /// <param name="AddedTaxFactor">Takes the line's amount to the terms of its invoice. 1 unless they differ.</param>
    /// <param name="DestinationTaxFactor">Puts the destination's tax in the place of the home tax. 1 unless it was replaced.</param>
    private sealed record LineTaxBasis(bool PricesIncludeTax, decimal AddedTaxFactor, decimal DestinationTaxFactor)
    {
        public static LineTaxBasis Create(
            Dictionary<string, object>? extendedData,
            LineItemType lineItemType,
            bool isTaxable,
            decimal taxRate,
            bool invoicePricesIncludeTax)
        {
            // A gift card has no tax, so there is none to take out of its price
            var pricesIncludeTax = lineItemType != LineItemType.GiftCard &&
                (LineItemTaxBasisExtensions.ReadPricesIncludeTax(extendedData) ?? invoicePricesIncludeTax);
            return new LineTaxBasis(
                pricesIncludeTax,
                invoicePricesIncludeTax && !pricesIncludeTax
                    ? LineItemTaxBasisExtensions.GetTaxFactor(lineItemType, isTaxable, taxRate)
                    : 1m,
                LineItemCrossBorderTaxExtensions.GetDestinationTaxFactor(extendedData, taxRate));
        }
    }

    private sealed record PerfInvoiceProjection(
        Guid Id,
        decimal SubTotal,
        decimal Discount,
        decimal? DiscountInStoreCurrency,
        decimal AdjustedSubTotal,
        bool PricesIncludeTax,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        Dictionary<string, object>? ExtendedData);

    private sealed record PerfLineItemProjection(
        Guid Id,
        Guid InvoiceId,
        Guid? ProductId,
        string? Sku,
        string? Name,
        string? DependantLineItemSku,
        LineItemType LineItemType,
        int Quantity,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        decimal Cost,
        decimal? CostInStoreCurrency,
        bool IsTaxable,
        decimal TaxRate,
        Dictionary<string, object>? ExtendedData);

    private sealed record PerfReturnLineProjection(
        Guid ReturnLineItemId,
        Guid ReturnId,
        Guid InvoiceId,
        Guid OriginalLineItemId,
        Guid? ProductId,
        string? Sku,
        string? Name,
        int QuantityRequested,
        int QuantityReceived,
        DateTime? DateReceived,
        ReturnType ReturnType,
        decimal RefundAmount,
        decimal InvoiceTax,
        bool InvoicePricesIncludeTax,
        Dictionary<string, object>? InvoiceExtendedData,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate);

    private sealed record PerfOriginalLineTaxInfo(
        Guid LineItemId,
        bool IsTaxable,
        decimal TaxRate);

    private sealed record ProductCatalogMeta(
        Guid ProductId,
        Guid ProductRootId,
        string Sku,
        string RootName,
        string? VariantName,
        string? Vendor,
        List<(Guid Id, string Name)> Collections);

    private sealed record ProductPerformanceRawData(
        List<PerfInvoiceProjection> Invoices,
        List<TaxOrderProjection> Orders,
        List<PerfLineItemProjection> LineItems,
        List<PerfReturnLineProjection> ReturnLines,
        Dictionary<Guid, PerfOriginalLineTaxInfo> ReturnOriginalLineTax,
        Dictionary<Guid, ProductCatalogMeta> ProductMeta);

    private sealed record PerfGroupTarget(
        string Key,
        string Label,
        string? SecondaryLabel,
        Guid? ProductId,
        Guid? ProductRootId,
        Guid? CollectionId,
        string? Vendor);

    private sealed class PerfBucketAccumulator(PerfGroupTarget target)
    {
        public PerfGroupTarget Target { get; } = target;
        public HashSet<Guid> InvoiceIds { get; } = [];
        public HashSet<Guid> SalesLineIds { get; } = [];
        public HashSet<Guid> ReturnLineIds { get; } = [];
        public int UnitsSold { get; set; }
        public int UnitsReturned { get; set; }
        public decimal GrossRevenue { get; set; }
        public decimal Discounts { get; set; }
        public decimal ReturnsAmount { get; set; }
        public decimal TotalCost { get; set; }
    }

    private sealed record PerfSalesLineContribution(
        int UnitsSold,
        decimal ExVatGross,
        decimal ExVatDiscount,
        decimal Cost);

    private sealed record PerfReturnLineContribution(
        int UnitsReturned,
        decimal ExVatRefund);

    private sealed record PerfBucketEntry(
        ProductPerformanceRowDto Row,
        HashSet<Guid> InvoiceIds,
        HashSet<Guid> SalesLineIds,
        HashSet<Guid> ReturnLineIds);

    private sealed record PerfAggregationResult(
        List<PerfBucketEntry> Entries,
        PerfTotals SummaryTotals,
        Dictionary<Guid, PerfSalesLineContribution> SalesContributions,
        Dictionary<Guid, PerfReturnLineContribution> ReturnContributions);

    private sealed record PerfTotals(
        int OrderCount,
        int UnitsSold,
        int UnitsReturned,
        decimal GrossRevenue,
        decimal Discounts,
        decimal ReturnsAmount,
        decimal NetRevenue,
        decimal TotalCost);

    private sealed record DimInvoiceProjection(
        Guid Id,
        Guid? StoreId,
        Guid? MarketId,
        string Channel,
        InvoiceSource? Source,
        string? ShippingCountryCode,
        string? ShippingCountry,
        string? BillingCountryCode,
        string? BillingCountry,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Discount,
        decimal? DiscountInStoreCurrency,
        decimal AdjustedSubTotal,
        decimal Tax,
        decimal? TaxInStoreCurrency,
        decimal Total,
        decimal? TotalInStoreCurrency,
        decimal? PaymentFee,
        decimal? PaymentFeeInStoreCurrency,
        bool PricesIncludeTax,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        Dictionary<string, object>? ExtendedData,
        string? UtmSource = null,
        string? UtmMedium = null,
        string? UtmCampaign = null,
        string? ReferringSite = null)
    {
        /// <summary>
        /// True when the order had nothing but gift cards. It then does not count for the average order value.
        /// </summary>
        public bool HasOnlyGiftCards { get; init; }

        public DimInvoiceProjection Without(SoldGiftCards giftCards)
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
                HasOnlyGiftCards = giftCards.IsOnlyCards(Id, SubTotal)
            };
        }
    }

    private sealed record DimRefundProjection(
        Guid Id,
        Guid InvoiceId,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate);

    private sealed record DimCompletedReturnProjection(
        Guid Id,
        Guid InvoiceId,
        decimal RefundAmount,
        decimal? RefundAmountInStoreCurrency,
        decimal RestockingFee,
        bool IsStoreCreditWithoutPayment,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate);

    private sealed record DimDiscountUsageProjection(
        Guid InvoiceId,
        Guid DiscountId,
        string? DiscountName,
        string? DiscountCode,
        Guid? DiscountCouponCodeId,
        decimal Amount);

    private sealed record DimDiscountLineProjection(
        Guid InvoiceId,
        string? Name,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        Dictionary<string, object>? ExtendedData);

    private sealed record DimensionalRawData(
        List<DimInvoiceProjection> Invoices,
        List<DimInvoiceProjection> PriorRefundedInvoices,
        List<TaxOrderProjection> Orders,
        Dictionary<Guid, int> UnitsByInvoice,
        List<DimRefundProjection> Refunds,
        List<DimCompletedReturnProjection> CompletedReturns,
        Dictionary<Guid, List<LineItem>> GrossDiscountLinesByInvoice,
        Dictionary<Guid, string> StoreNames,
        string DefaultStoreName,
        Dictionary<Guid, bool> StoreShippingPricesIncludeTax,
        bool? DefaultStoreShippingPricesIncludeTax,
        Dictionary<Guid, string> MarketNames,
        Dictionary<Guid, string> PrimaryProviderByInvoice,
        List<DimDiscountUsageProjection> DiscountUsages,
        List<DimDiscountLineProjection> DiscountLines)
    {
        public static DimensionalRawData Empty { get; } = new([], [], [], [], [], [], [], [], "Default Store", [], null, [], [], [], []);
    }

    private sealed class DimBucketAccumulator(string key, string label, string? secondaryLabel, string? nativeCurrencyCode)
    {
        public string Key { get; } = key;
        public string Label { get; } = label;
        public string? SecondaryLabel { get; } = secondaryLabel;
        public string? NativeCurrencyCode { get; } = nativeCurrencyCode;
        public int OrderCount { get; set; }

        /// <summary>
        /// The orders that have nothing but gift cards.
        /// </summary>
        public int GiftCardOrderCount { get; set; }
        public int UnitsSold { get; set; }
        public decimal GrossSales { get; set; }
        public decimal Discounts { get; set; }
        public decimal Returns { get; set; }
        public decimal Shipping { get; set; }
        public decimal Taxes { get; set; }
        public decimal TotalSales { get; set; }
        public decimal NativeTotalSales { get; set; }
    }

    private sealed record DimTotals(
        int Orders,
        int Units,
        decimal Gross,
        decimal Discounts,
        decimal Returns,
        decimal Net,
        decimal Shipping,
        decimal Taxes,
        decimal Total);

    private sealed record PaymentReconProjection(
        string? PaymentProviderAlias,
        string? PaymentMethod,
        PaymentType PaymentType,
        PaymentCaptureStatus CaptureStatus,
        bool IsDisputed,
        string? DisputeStatus,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate,
        string? SettlementCurrencyCode,
        string? ParentSettlementCurrencyCode,
        decimal? SettlementExchangeRate,
        decimal? SettlementAmount);

    private sealed class PaymentReconAccumulator(string provider, string currencyCode)
    {
        public string Provider { get; } = provider;
        public string CurrencyCode { get; } = currencyCode;
        public HashSet<string> SettlementCurrencies { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int CapturedCount { get; set; }
        public decimal CapturedAmount { get; set; }
        public decimal CapturedNativeAmount { get; set; }
        public int AuthorizedPendingCount { get; set; }
        public decimal AuthorizedPendingAmount { get; set; }
        public int RefundCount { get; set; }
        public decimal RefundedAmount { get; set; }
        public int ChargebackCount { get; set; }
        public decimal ChargedBackAmount { get; set; }
        public int OpenDisputeCount { get; set; }
        public decimal OpenDisputeAmount { get; set; }
        public int SettledPaymentCount { get; set; }
        public decimal ExpectedStoreAmount { get; set; }
        public decimal GrossSettledAmount { get; set; }
        public decimal SettledAmount { get; set; }
        public decimal PricingRateWeightedSum { get; set; }
        public decimal PricingRateWeight { get; set; }
        public decimal SettlementRateWeightedSum { get; set; }
        public decimal SettlementRateWeight { get; set; }
    }

    private sealed record InventoryStockProjection(
        Guid ProductId,
        Guid ProductRootId,
        Guid WarehouseId,
        string WarehouseName,
        string Sku,
        string RootName,
        string? VariantName,
        string? RootVendor,
        string? VariantBrand,
        string? RootBrand,
        Dictionary<string, object>? RootExtendedData,
        bool TrackStock,
        int Stock,
        int ReservedStock,
        int? ReorderPoint,
        decimal CostOfGoods,
        decimal Price,
        bool OnSale,
        decimal? PreviousPrice,
        DateTime? SaleStartUtc,
        DateTime? SaleEndUtc,
        DateTime ProductDateCreated);

    private sealed record InventoryRawData(
        List<InventoryStockProjection> StockRows,
        List<InventoryReportWarehouseOptionDto> Warehouses,
        Dictionary<(Guid ProductId, Guid WarehouseId), int> PeriodSales,
        Dictionary<(Guid ProductId, Guid WarehouseId), DateTime> LastSoldByKey)
    {
        public static InventoryRawData Empty { get; } = new([], [], [], []);
    }

    private sealed record CohortInvoiceProjection(
        Guid InvoiceId,
        Guid CustomerId,
        string? Email,
        DateTime DateCreated,
        decimal SubTotal,
        decimal? SubTotalInStoreCurrency,
        decimal Total,
        decimal? TotalInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate)
    {
        public CohortInvoiceProjection Without(SoldGiftCards giftCards)
        {
            var cards = giftCards.Get(InvoiceId, SubTotal, SubTotalInStoreCurrency, StoreCurrencyCode);
            return this with
            {
                Total = Total - cards.Paid,
                TotalInStoreCurrency = TotalInStoreCurrency - cards.PaidInStoreCurrency
            };
        }
    }

    private sealed record CohortRefundProjection(
        Guid Id,
        Guid InvoiceId,
        Guid CustomerId,
        string? Email,
        DateTime InvoiceDateCreated,
        decimal Amount,
        decimal? AmountInStoreCurrency,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate);

    private sealed class CustomerHistoryAccumulator(DateTime firstOrderUtc)
    {
        public DateTime FirstOrderUtc { get; set; } = firstOrderUtc;
        public decimal LifetimeRevenue { get; set; }
        public int LifetimeOrderCount { get; set; }
        public decimal PeriodRevenue { get; set; }
        public int PeriodOrderCount { get; set; }
        public Dictionary<DateTime, decimal> MonthlyRevenue { get; } = [];
    }
}
