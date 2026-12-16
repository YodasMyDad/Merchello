using System.Globalization;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Helpers;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Returns.Models;
using Merchello.Core.Reporting.Dtos;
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
                var invoices = await db.Invoices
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
                        i.ExtendedData))
                    .ToListAsync(cancellationToken);

                if (invoices.Count == 0)
                {
                    return TaxLiabilityRawData.Empty;
                }

                var orders = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                    .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                        && o.Invoice.DateCreated >= start && o.Invoice.DateCreated <= end)
                    .Select(o => new TaxOrderProjection(o.InvoiceId, o.ShippingCost, o.ShippingCostInStoreCurrency))
                    .ToListAsync(cancellationToken);

                var lineItems = await db.LineItems
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                    .Where(li => li.Order != null && li.Order.Invoice != null
                        && !li.Order.Invoice.IsDeleted && !li.Order.Invoice.IsCancelled
                        && li.Order.Invoice.DateCreated >= start && li.Order.Invoice.DateCreated <= end
                        && (li.LineItemType == LineItemType.Product
                            || li.LineItemType == LineItemType.Addon
                            || li.LineItemType == LineItemType.Custom
                            || li.LineItemType == LineItemType.Discount))
                    .Select(li => new TaxLineItemProjection(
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

                var grossStoreIds = invoices
                    .Where(i => i.PricesIncludeTax && i.StoreId.HasValue)
                    .Select(i => i.StoreId!.Value)
                    .Distinct()
                    .ToList();
                var needsDefaultStore = invoices.Any(i => i.PricesIncludeTax && !i.StoreId.HasValue);
                Dictionary<Guid, bool> storeShipIncTax = [];
                bool? defaultStoreShipIncTax = null;
                if (grossStoreIds.Count > 0 || needsDefaultStore)
                {
                    var storeRows = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => grossStoreIds.Contains(s.Id) || (needsDefaultStore && s.IsDefault))
                        .Select(s => new { s.Id, s.IsDefault, s.ShippingPricesIncludeTax })
                        .ToListAsync(cancellationToken);
                    storeShipIncTax = storeRows.ToDictionary(s => s.Id, s => s.ShippingPricesIncludeTax);
                    defaultStoreShipIncTax = storeRows.FirstOrDefault(s => s.IsDefault)?.ShippingPricesIncludeTax;
                }

                return new TaxLiabilityRawData(
                    invoices,
                    orders,
                    lineItems,
                    taxGroupNames,
                    productTaxGroups,
                    storeShipIncTax,
                    defaultStoreShipIncTax);
            });
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            rawData.Invoices.Select(i => i.StoreCurrencyCode),
            reportingCurrency,
            cancellationToken);

        var (allRows, totalInvoices, availableCountries) = AggregateTaxLiability(
            rawData,
            fx,
            runtimeSettings.ShippingPricesIncludeTax);
        fx.LogSkipped(logger, "Tax liability report");

        // Apply optional filters
        var filtered = allRows.AsEnumerable();
        if (!string.IsNullOrWhiteSpace(parameters.CountryCode))
        {
            var cc = parameters.CountryCode.Trim();
            filtered = filtered.Where(r => string.Equals(r.CountryCode, cc, StringComparison.OrdinalIgnoreCase));
        }

        if (!string.IsNullOrWhiteSpace(parameters.RegionCode))
        {
            var rc = parameters.RegionCode.Trim();
            filtered = filtered.Where(r => string.Equals(r.RegionCode, rc, StringComparison.OrdinalIgnoreCase));
        }

        if (parameters.TaxGroupId.HasValue)
        {
            filtered = filtered.Where(r => r.TaxGroupId == parameters.TaxGroupId.Value);
        }

        if (!string.IsNullOrWhiteSpace(parameters.TaxStatus))
        {
            var st = parameters.TaxStatus.Trim();
            filtered = filtered.Where(r => string.Equals(r.TaxStatus, st, StringComparison.OrdinalIgnoreCase));
        }

        var filteredList = filtered.ToList();
        var sorted = SortTaxLiabilityRows(filteredList, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        return new TaxLiabilityReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            TotalNetSales = RoundCurrency(filteredList.Sum(r => r.NetSales), reportingCurrency),
            TotalTaxableSales = RoundCurrency(filteredList.Sum(r => r.TaxableSales), reportingCurrency),
            TotalExemptSales = RoundCurrency(filteredList.Sum(r => r.ExemptSales), reportingCurrency),
            TotalReverseChargeSales = RoundCurrency(filteredList.Where(r => r.IsReverseCharge).Sum(r => r.ExemptSales), reportingCurrency),
            TotalZeroRatedSales = RoundCurrency(filteredList.Where(r => r.TaxStatus == "ZeroRated").Sum(r => r.ExemptSales), reportingCurrency),
            TotalTaxCollected = RoundCurrency(filteredList.Sum(r => r.TaxCollected), reportingCurrency),
            TotalInvoiceCount = totalInvoices,
            AvailableCountries = availableCountries,
            Page = page,
            PageSize = pageSize,
            TotalItems = filteredList.Count,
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
                        i.AdjustedSubTotal,
                        i.PricesIncludeTax,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate,
                        i.ExtendedData))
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
                        rli.OriginalLineItemId,
                        rli.ProductId,
                        rli.Sku,
                        rli.Name,
                        rli.QuantityReceived > 0 ? rli.QuantityReceived : rli.QuantityRequested,
                        rli.RefundAmount,
                        string.IsNullOrEmpty(rli.Return!.CurrencyCode) ? rli.Return.Invoice!.CurrencyCode : rli.Return.CurrencyCode,
                        rli.Return.Invoice!.StoreCurrencyCode,
                        rli.Return.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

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

                return new ProductPerformanceRawData(invoices, lineItems, returnLines, productMeta);
            });
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            rawData.Invoices.Select(i => i.StoreCurrencyCode)
                .Concat(rawData.ReturnLines.Select(r => r.StoreCurrencyCode)),
            reportingCurrency,
            cancellationToken);

        var (rows, summaryTotals) = AggregateProductPerformance(rawData, fx, parameters.GroupBy);
        fx.LogSkipped(logger, "Product performance report");

        var filtered = rows;
        if (!string.IsNullOrWhiteSpace(parameters.Search))
        {
            var term = parameters.Search.Trim();
            filtered = rows.Where(r =>
                r.Label.Contains(term, StringComparison.OrdinalIgnoreCase)
                || r.GroupKey.Contains(term, StringComparison.OrdinalIgnoreCase)
                || (r.SecondaryLabel?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false)
                || (r.Vendor?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false))
                .ToList();
        }

        var sorted = SortProductPerformanceRows(filtered, parameters.SortBy, parameters.SortDir);
        var (page, pageSize, totalPages, pagedItems) = PaginateAggregatedRows(sorted, parameters.Page, parameters.PageSize);

        var useFilteredTotals = !string.IsNullOrWhiteSpace(parameters.Search);
        var totalUnitsSold = useFilteredTotals ? filtered.Sum(r => r.UnitsSold) : summaryTotals.UnitsSold;
        var totalUnitsReturned = useFilteredTotals ? filtered.Sum(r => r.UnitsReturned) : summaryTotals.UnitsReturned;
        var totalGross = useFilteredTotals ? RoundCurrency(filtered.Sum(r => r.GrossRevenue), reportingCurrency) : summaryTotals.GrossRevenue;
        var totalDiscounts = useFilteredTotals ? RoundCurrency(filtered.Sum(r => r.Discounts), reportingCurrency) : summaryTotals.Discounts;
        var totalReturns = useFilteredTotals ? RoundCurrency(filtered.Sum(r => r.ReturnsAmount), reportingCurrency) : summaryTotals.ReturnsAmount;
        var totalNet = useFilteredTotals ? RoundCurrency(filtered.Sum(r => r.NetRevenue), reportingCurrency) : summaryTotals.NetRevenue;
        var totalCost = useFilteredTotals ? RoundCurrency(filtered.Sum(r => r.TotalCost), reportingCurrency) : summaryTotals.TotalCost;
        var totalProfit = RoundCurrency(totalNet - totalCost, reportingCurrency);
        var overallMargin = totalNet > 0m ? Math.Round(totalProfit / totalNet * 100m, 2) : 0m;
        var overallReturnRate = totalUnitsSold > 0 ? Math.Round((decimal)totalUnitsReturned / totalUnitsSold * 100m, 2) : 0m;

        return new ProductPerformanceReportDto
        {
            CurrencyCode = reportingCurrency,
            StartDate = start.Date,
            EndDate = end.Date,
            GroupBy = parameters.GroupBy,
            TotalUnitsSold = totalUnitsSold,
            TotalUnitsReturned = totalUnitsReturned,
            OverallReturnRatePercent = overallReturnRate,
            TotalGrossRevenue = totalGross,
            TotalDiscounts = totalDiscounts,
            TotalReturnsAmount = totalReturns,
            TotalNetRevenue = totalNet,
            TotalCost = totalCost,
            TotalGrossProfit = totalProfit,
            OverallGrossMarginPercent = overallMargin,
            Page = page,
            PageSize = pageSize,
            TotalItems = filtered.Count,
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
                TotalOrders = vendorRows.Sum(r => r.OrderCount),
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
                        i.ExtendedData))
                    .ToListAsync(cancellationToken);

                if (invoices.Count == 0)
                {
                    return DimensionalRawData.Empty;
                }

                var orders = await db.Orders
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, o => o.Invoice!.StoreId)
                    .Where(o => o.Invoice != null && !o.Invoice.IsDeleted && !o.Invoice.IsCancelled
                        && o.Invoice.DateCreated >= start && o.Invoice.DateCreated <= end)
                    .Select(o => new TaxOrderProjection(o.InvoiceId, o.ShippingCost, o.ShippingCostInStoreCurrency))
                    .ToListAsync(cancellationToken);

                var units = await db.LineItems
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, li => li.Order!.Invoice!.StoreId)
                    .Where(li => li.Order != null && li.Order.Invoice != null
                        && !li.Order.Invoice.IsDeleted && !li.Order.Invoice.IsCancelled
                        && li.Order.Invoice.DateCreated >= start && li.Order.Invoice.DateCreated <= end
                        && (li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Addon || li.LineItemType == LineItemType.Custom))
                    .Select(li => new { li.Order!.InvoiceId, li.Quantity })
                    .ToListAsync(cancellationToken);
                var unitsByInvoice = units.GroupBy(u => u.InvoiceId).ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

                var invoiceIds = invoices.Select(i => i.Id).ToList();

                // Refunds/chargebacks attributed to these invoices within period
                var refunds = await db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && (p.PaymentType == PaymentType.Refund || p.PaymentType == PaymentType.PartialRefund || p.PaymentType == PaymentType.Chargeback)
                        && !p.Invoice.IsDeleted && !p.Invoice.IsCancelled
                        && p.DateCreated >= start && p.DateCreated <= end)
                    .Select(p => new DimRefundProjection(
                        p.InvoiceId,
                        p.Amount,
                        p.AmountInStoreCurrency,
                        string.IsNullOrEmpty(p.Invoice.CurrencyCode) ? p.CurrencyCode : p.Invoice.CurrencyCode,
                        p.Invoice.StoreCurrencyCode,
                        p.Invoice.PricingExchangeRate))
                    .ToListAsync(cancellationToken);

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
                    var markets = await db.Markets
                        .AsNoTracking()
                        .Select(m => new { m.Id, m.Name })
                        .ToListAsync(cancellationToken);
                    marketNames = markets.ToDictionary(m => m.Id, m => m.Name);
                }

                // Payment providers per invoice (if needed)
                Dictionary<Guid, string> primaryProviderByInvoice = [];
                if (parameters.Dimension == SalesDimension.PaymentProvider)
                {
                    foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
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
                    foreach (var chunk in invoiceIds.Chunk(SqlInClauseChunkSize))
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
                    orders,
                    unitsByInvoice,
                    refunds,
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
                .Concat(rawData.Refunds.Select(r => r.StoreCurrencyCode)),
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
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rawPayments = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Payments
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, p => p.Invoice.StoreId)
                    .Where(p => p.PaymentSuccess
                        && !p.Invoice.IsDeleted
                        && !p.Invoice.IsCancelled
                        && p.DateCreated >= start
                        && p.DateCreated <= end);

                if (!string.IsNullOrWhiteSpace(parameters.PaymentProviderAlias))
                {
                    var alias = parameters.PaymentProviderAlias.Trim();
                    query = query.Where(p => p.PaymentProviderAlias == alias || p.PaymentMethod == alias);
                }

                if (!string.IsNullOrWhiteSpace(parameters.CurrencyCode))
                {
                    var cc = parameters.CurrencyCode.Trim();
                    query = query.Where(p => p.CurrencyCode == cc);
                }

                return await query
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
                        p.SettlementExchangeRate,
                        p.SettlementAmount))
                    .ToListAsync(cancellationToken);
            });
            scope.Complete();
        }

        var sourceCurrencies = rawPayments.Select(p => p.StoreCurrencyCode)
            .Concat(rawPayments.Select(p => p.SettlementCurrencyCode));
        var fx = await BuildReportingCurrencyConverterAsync(sourceCurrencies, reportingCurrency, cancellationToken);

        var rows = AggregatePaymentReconciliation(rawPayments, fx);
        fx.LogSkipped(logger, "Payment reconciliation report");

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
            TotalExpectedStoreAmount = RoundCurrency(rows.Sum(r => r.ExpectedStoreAmount), reportingCurrency),
            TotalSettledAmount = RoundCurrency(rows.Sum(r => r.SettledAmount), reportingCurrency),
            TotalRealizedFxVariance = RoundCurrency(rows.Sum(r => r.RealizedFxVariance), reportingCurrency),
            TotalTransactions = rows.Sum(r => r.CapturedCount + r.AuthorizedPendingCount + r.RefundCount + r.ChargebackCount),
            SettledTransactionCount = rows.Sum(r => r.SettledPaymentCount),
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
                        pw.Product.DateCreated))
                    .ToListAsync(cancellationToken);

                if (stockRows.Count == 0)
                {
                    return new InventoryRawData([], warehouseOptions, [], []);
                }

                // Load sales history (minimal scalar projection — in-memory max/sum for SQLite compatibility)
                var salesQuery = db.LineItems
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
                    salesQuery = salesQuery.Where(li => li.Order!.WarehouseId == wid);
                }

                var salesLines = await salesQuery
                    .Select(li => new InventorySaleProjection(
                        li.ProductId!.Value,
                        li.Order!.WarehouseId,
                        li.Quantity,
                        li.Order.Invoice!.DateCreated))
                    .ToListAsync(cancellationToken);

                var periodSales = salesLines
                    .Where(s => s.DateCreated >= start && s.DateCreated <= end)
                    .GroupBy(s => (s.ProductId, s.WarehouseId))
                    .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

                var lastSoldByKey = salesLines
                    .GroupBy(s => (s.ProductId, s.WarehouseId))
                    .ToDictionary(g => g.Key, g => g.Max(x => x.DateCreated));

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

        // Compute KPIs across all matching warehouse/search rows before health pill filtering
        var totalCostValue = RoundCurrency(allRows.Sum(r => r.InventoryCostValue), reportingCurrency);
        var totalRetailValue = RoundCurrency(allRows.Sum(r => r.InventoryRetailValue), reportingCurrency);
        var totalUnitsSold = allRows.Sum(r => r.UnitsSoldInPeriod);
        var totalOnHand = allRows.Sum(r => Math.Max(0, r.OnHand));
        var avgSellThrough = (totalUnitsSold + totalOnHand) > 0
            ? Math.Round((decimal)totalUnitsSold / (totalUnitsSold + totalOnHand) * 100m, 2)
            : 0m;
        var lowStockCount = allRows.Count(r => r.IsLowStock);
        var outOfStockCount = allRows.Count(r => r.IsOutOfStock);
        var deadStockRows = allRows.Where(r => r.IsDeadStock).ToList();
        var deadStockCount = deadStockRows.Count;
        var deadStockCostValue = RoundCurrency(deadStockRows.Sum(r => r.InventoryCostValue), reportingCurrency);

        // Apply health filter
        var filtered = parameters.Filter switch
        {
            InventoryHealthFilter.LowStock => allRows.Where(r => r.IsLowStock).ToList(),
            InventoryHealthFilter.OutOfStock => allRows.Where(r => r.IsOutOfStock).ToList(),
            InventoryHealthFilter.DeadStock => deadStockRows,
            InventoryHealthFilter.Healthy => allRows.Where(r => r.HealthStatus == "Healthy").ToList(),
            _ => allRows
        };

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
            TotalSkus = allRows.Count,
            TotalOnHandUnits = allRows.Sum(r => r.OnHand),
            TotalReservedUnits = allRows.Sum(r => r.Reserved),
            TotalAvailableUnits = allRows.Sum(r => r.Available),
            TotalInventoryCostValue = totalCostValue,
            TotalInventoryRetailValue = totalRetailValue,
            AverageSellThroughRatePercent = avgSellThrough,
            LowStockCount = lowStockCount,
            OutOfStockCount = outOfStockCount,
            DeadStockCount = deadStockCount,
            DeadStockCostValue = deadStockCostValue,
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

        List<CohortInvoiceProjection> allInvoices;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            allInvoices = await scope.ExecuteWithContextAsync(async db =>
                await db.Invoices
                    .AsNoTracking()
                    .ApplyStoreScope(storeContext, i => i.StoreId)
                    .Where(i => !i.IsDeleted && !i.IsCancelled && i.DateCreated <= end)
                    .Select(i => new CohortInvoiceProjection(
                        i.CustomerId,
                        i.BillingAddress.Email,
                        i.DateCreated,
                        i.Total,
                        i.TotalInStoreCurrency,
                        i.CurrencyCode,
                        i.StoreCurrencyCode,
                        i.PricingExchangeRate))
                    .ToListAsync(cancellationToken));
            scope.Complete();
        }

        var fx = await BuildReportingCurrencyConverterAsync(
            allInvoices.Select(i => i.StoreCurrencyCode),
            reportingCurrency,
            cancellationToken);

        var result = AggregateCustomerCohorts(allInvoices, fx, start, end, maxCohortMonths, reportingCurrency);
        fx.LogSkipped(logger, "Customer LTV & cohort report");
        return result;
    }

    // =========================================================================
    // Tax Liability Aggregation
    // =========================================================================

    private (List<TaxLiabilityRowDto> Rows, int TotalInvoices, List<string> AvailableCountries) AggregateTaxLiability(
        TaxLiabilityRawData raw,
        ReportingCurrencyConverter fx,
        bool runtimeShippingPricesIncludeTax)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        var ordersByInvoice = raw.Orders.GroupBy(o => o.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());
        var linesByInvoice = raw.LineItems.GroupBy(li => li.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());

        var buckets = new Dictionary<TaxBucketKey, TaxBucketAccumulator>();
        var countedInvoices = 0;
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

            var invOrders = ordersByInvoice.GetValueOrDefault(inv.Id) ?? [];
            var orderShipping = 0m;
            var presentmentShipping = 0m;
            foreach (var order in invOrders)
            {
                orderShipping += ToReporting(order.ShippingCostInStoreCurrency, order.ShippingCost);
                presentmentShipping += order.ShippingCost;
            }

            if (isUnconvertible)
            {
                RecordUnconvertibleInvoice(fx, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, inv.TotalInStoreCurrency, inv.Total);
                continue;
            }

            countedInvoices++;

            var countryCode = !string.IsNullOrWhiteSpace(inv.ShippingCountryCode)
                ? inv.ShippingCountryCode.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(inv.BillingCountryCode) ? inv.BillingCountryCode.Trim().ToUpperInvariant() : "UNKNOWN");
            var countryName = !string.IsNullOrWhiteSpace(inv.ShippingCountry)
                ? inv.ShippingCountry.Trim()
                : (!string.IsNullOrWhiteSpace(inv.BillingCountry) ? inv.BillingCountry.Trim() : countryCode);
            var regionCode = !string.IsNullOrWhiteSpace(inv.ShippingRegionCode)
                ? inv.ShippingRegionCode.Trim().ToUpperInvariant()
                : (!string.IsNullOrWhiteSpace(inv.BillingRegionCode) ? inv.BillingRegionCode.Trim().ToUpperInvariant() : string.Empty);
            var regionName = !string.IsNullOrWhiteSpace(inv.ShippingRegionName)
                ? inv.ShippingRegionName.Trim()
                : (!string.IsNullOrWhiteSpace(inv.BillingRegionName) ? inv.BillingRegionName.Trim() : regionCode);

            if (!string.Equals(countryCode, "UNKNOWN", StringComparison.OrdinalIgnoreCase))
            {
                countries.Add(countryCode);
            }

            var isTaxExempt = TryReadExtendedBool(inv.ExtendedData, Constants.ExtendedDataKeys.IsTaxExempt, out var exemptFlag) && exemptFlag;
            var exemptionNumber = ReadExtendedString(inv.ExtendedData, Constants.ExtendedDataKeys.TaxExemptionNumber);
            var explicitReverseCharge = TryReadExtendedBool(inv.ExtendedData, "IsReverseCharge", out var rcFlag) && rcFlag;
            var isReverseCharge = explicitReverseCharge || (isTaxExempt && !string.IsNullOrWhiteSpace(exemptionNumber));

            var invoiceLines = linesByInvoice.GetValueOrDefault(inv.Id) ?? [];
            var productLines = invoiceLines.Where(l => l.LineItemType != LineItemType.Discount).ToList();
            var discountLines = invoiceLines.Where(l => l.LineItemType == LineItemType.Discount).ToList();

            var invoiceBucketContributions = new List<(TaxBucketKey Key, decimal Net, decimal Taxable, decimal Exempt, decimal Tax)>();

            if (productLines.Count > 0)
            {
                // Allocate product discounts to lines (targeted by DependantLineItemSku first, then proportional)
                var lineGrossList = new List<(TaxLineItemProjection Line, decimal Gross)>(productLines.Count);
                foreach (var line in productLines)
                {
                    var lineGross = ToReporting(line.AmountInStoreCurrency, line.Amount) * line.Quantity;
                    lineGrossList.Add((line, lineGross));
                }

                var allocatedDiscounts = AllocateLineDiscounts(lineGrossList, discountLines, invDiscount, inv, invStoreCurrency, fx);

                // If gross pricing & tax-exempt stripped home VAT, scale line gross down to VAT-stripped AdjustedSubTotal
                var vatStripRatio = 1m;
                if (inv.PricesIncludeTax && inv.AdjustedSubTotal < inv.SubTotal && inv.SubTotal > 0m)
                {
                    var rawGrossPostDiscount = lineGrossList.Select((x, idx) => Math.Max(0m, x.Gross - allocatedDiscounts[idx])).Sum();
                    var adjustedReporting = ToReporting(null, inv.AdjustedSubTotal);
                    if (rawGrossPostDiscount > 0m && adjustedReporting < rawGrossPostDiscount)
                    {
                        vatStripRatio = adjustedReporting / rawGrossPostDiscount;
                    }
                }

                for (var idx = 0; idx < lineGrossList.Count; idx++)
                {
                    var (line, lineGross) = lineGrossList[idx];
                    var postDiscount = Math.Max(0m, (lineGross - allocatedDiscounts[idx]) * vatStripRatio);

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
                // Fallback for legacy/synthetic invoices without LineItems
                var grossNetBase = Math.Max(0m, invSubTotal - invDiscount);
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

            // Shipping contribution
            if (orderShipping > 0m)
            {
                var storeShipFlag = inv.StoreId is Guid sid && raw.StoreShippingPricesIncludeTax.TryGetValue(sid, out var sFlag)
                    ? sFlag
                    : raw.DefaultStoreShippingPricesIncludeTax ?? runtimeShippingPricesIncludeTax;
                var shippingIncTax = inv.PricesIncludeTax &&
                    InvoiceTaxShippingHelper.ResolveLockedInvoiceShippingPricesIncludeTax(inv.ExtendedData, storeShipFlag);

                var hasEffRate = TryReadExtendedDecimal(inv.ExtendedData, Constants.ExtendedDataKeys.EffectiveShippingTaxRate, out var effShipRate) && effShipRate > 0m;

                decimal shipNet;
                decimal shipTax;
                decimal shipRate;
                string shipStatus;

                if (isReverseCharge || isTaxExempt)
                {
                    shipNet = RoundCurrency(orderShipping, reportingCurrency);
                    shipTax = 0m;
                    shipRate = 0m;
                    shipStatus = isReverseCharge ? "ReverseCharge" : "TaxExempt";
                }
                else if (hasEffRate)
                {
                    shipRate = Math.Round(effShipRate, 4);
                    if (shippingIncTax)
                    {
                        shipNet = RoundCurrency(orderShipping / (1m + (shipRate / 100m)), reportingCurrency);
                        shipTax = RoundCurrency(orderShipping - shipNet, reportingCurrency);
                    }
                    else
                    {
                        shipNet = RoundCurrency(orderShipping, reportingCurrency);
                        shipTax = RoundCurrency(shipNet * (shipRate / 100m), reportingCurrency);
                    }
                    shipStatus = "Taxable";
                }
                else
                {
                    shipNet = RoundCurrency(orderShipping, reportingCurrency);
                    shipTax = 0m;
                    shipRate = 0m;
                    shipStatus = "ZeroRated";
                }

                var shipKey = new TaxBucketKey(countryCode, countryName, regionCode, regionName, null, "Shipping", shipRate, shipStatus, isReverseCharge, isTaxExempt);
                invoiceBucketContributions.Add((
                    shipKey,
                    shipNet,
                    shipStatus == "Taxable" ? shipNet : 0m,
                    shipStatus != "Taxable" ? shipNet : 0m,
                    shipTax));
            }

            // Reconcile computed line+shipping tax with authoritative Invoice.Tax so report sums match Invoice.Tax cleanly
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

            var seenKeysForInvoice = new HashSet<TaxBucketKey>();
            foreach (var contrib in invoiceBucketContributions)
            {
                if (!buckets.TryGetValue(contrib.Key, out var acc))
                {
                    acc = new TaxBucketAccumulator();
                    buckets[contrib.Key] = acc;
                }

                if (seenKeysForInvoice.Add(contrib.Key))
                {
                    acc.InvoiceCount++;
                }

                acc.NetSales += contrib.Net;
                acc.TaxableSales += contrib.Taxable;
                acc.ExemptSales += contrib.Exempt;
                acc.TaxCollected += contrib.Tax;
            }
        }

        var rows = buckets.Select(kv =>
        {
            var net = RoundCurrency(kv.Value.NetSales, reportingCurrency);
            var taxable = RoundCurrency(kv.Value.TaxableSales, reportingCurrency);
            var exempt = RoundCurrency(kv.Value.ExemptSales, reportingCurrency);
            var tax = RoundCurrency(kv.Value.TaxCollected, reportingCurrency);
            return new TaxLiabilityRowDto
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
                InvoiceCount = kv.Value.InvoiceCount,
                NetSales = net,
                TaxableSales = taxable,
                ExemptSales = exempt,
                TaxCollected = tax,
                GrossTotal = RoundCurrency(net + tax, reportingCurrency)
            };
        }).ToList();

        var sortedCountries = countries.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        return (rows, countedInvoices, sortedCountries);
    }

    private decimal[] AllocateLineDiscounts<TLine>(
        List<(TLine Line, decimal Gross)> lineGrossList,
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

        // 1. Targeted discounts matched by DependantLineItemSku
        if (discountLines.Count > 0)
        {
            foreach (var disc in discountLines)
            {
                if (string.IsNullOrWhiteSpace(disc.DependantLineItemSku))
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
                    var sku = lineGrossList[i].Line switch
                    {
                        TaxLineItemProjection tl => tl.Sku,
                        PerfLineItemProjection pl => pl.Sku,
                        _ => null
                    };
                    if (string.Equals(sku, disc.DependantLineItemSku, StringComparison.OrdinalIgnoreCase))
                    {
                        matchingIndices.Add(i);
                        matchingGross += Math.Max(0m, lineGrossList[i].Gross - allocated[i]);
                    }
                }

                if (matchingIndices.Count > 0 && matchingGross > 0m)
                {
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
    }

    // =========================================================================
    // Product & SKU Performance Aggregation
    // =========================================================================

    private (List<ProductPerformanceRowDto> Rows, PerfTotals SummaryTotals) AggregateProductPerformance(
        ProductPerformanceRawData raw,
        ReportingCurrencyConverter fx,
        ProductPerformanceGroupBy groupBy)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        var linesByInvoice = raw.LineItems.GroupBy(li => li.InvoiceId).ToDictionary(g => g.Key, g => g.ToList());

        var buckets = new Dictionary<string, PerfBucketAccumulator>(StringComparer.OrdinalIgnoreCase);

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

            var productLines = invLines.Where(l => l.LineItemType != LineItemType.Discount).ToList();
            if (productLines.Count == 0)
            {
                continue;
            }

            var discountLines = invLines.Where(l => l.LineItemType == LineItemType.Discount).ToList();
            var invDiscount = ToReporting(null, inv.Discount);

            var lineGrossList = new List<(PerfLineItemProjection Line, decimal Gross, decimal Cost)>(productLines.Count);
            foreach (var line in productLines)
            {
                var gross = ToReporting(line.AmountInStoreCurrency, line.Amount) * line.Quantity;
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
                    d.InvoiceId, d.ProductId, d.Sku, d.DependantLineItemSku, d.LineItemType,
                    d.Quantity, d.Amount, d.AmountInStoreCurrency, d.IsTaxable, d.TaxRate, null, d.ExtendedData))
                .ToList();

            var taxStyleInv = new TaxInvoiceProjection(
                inv.Id, null, inv.SubTotal, null, inv.Discount, null, inv.AdjustedSubTotal,
                0m, null, inv.SubTotal, null, inv.PricesIncludeTax, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate,
                null, null, null, null, null, null, null, null, inv.ExtendedData);

            var allocatedDiscounts = AllocateLineDiscounts(
                lineGrossList.Select(x => (x.Line, x.Gross)).ToList(),
                taxStyleDiscountLines,
                invDiscount,
                taxStyleInv,
                invStoreCurrency,
                fx);

            for (var idx = 0; idx < lineGrossList.Count; idx++)
            {
                var (line, rawGross, lineCost) = lineGrossList[idx];
                var rawDiscount = allocatedDiscounts[idx];

                // Under gross pricing, strip embedded VAT so gross/discounts/net are ex-VAT and profit margins are accurate
                decimal exVatGross;
                decimal exVatDiscount;
                if (inv.PricesIncludeTax && line.IsTaxable && line.TaxRate > 0m)
                {
                    var divisor = 1m + (line.TaxRate / 100m);
                    exVatGross = RoundCurrency(rawGross / divisor, reportingCurrency);
                    exVatDiscount = RoundCurrency(rawDiscount / divisor, reportingCurrency);
                }
                else
                {
                    exVatGross = RoundCurrency(rawGross, reportingCurrency);
                    exVatDiscount = RoundCurrency(rawDiscount, reportingCurrency);
                }

                totalUnitsSold += line.Quantity;
                totalGross += exVatGross;
                totalDiscounts += exVatDiscount;
                totalCost += lineCost;

                var meta = line.ProductId.HasValue && raw.ProductMeta.TryGetValue(line.ProductId.Value, out var m) ? m : null;
                foreach (var target in ResolvePerfGroupTargets(groupBy, line.ProductId, line.Sku, line.Name, meta))
                {
                    if (!buckets.TryGetValue(target.Key, out var acc))
                    {
                        acc = new PerfBucketAccumulator(target);
                        buckets[target.Key] = acc;
                    }

                    acc.InvoiceIds.Add(inv.Id);
                    acc.UnitsSold += line.Quantity;
                    acc.GrossRevenue += exVatGross;
                    acc.Discounts += exVatDiscount;
                    acc.TotalCost += lineCost;
                }
            }
        }

        // 2. Completed returns attributed to the period
        foreach (var ret in raw.ReturnLines)
        {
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
            totalUnitsReturned += ret.QuantityReturned;
            totalReturns += refundAbs;

            var meta = ret.ProductId.HasValue && raw.ProductMeta.TryGetValue(ret.ProductId.Value, out var m) ? m : null;
            foreach (var target in ResolvePerfGroupTargets(groupBy, ret.ProductId, ret.Sku, ret.Name, meta))
            {
                if (!buckets.TryGetValue(target.Key, out var acc))
                {
                    acc = new PerfBucketAccumulator(target);
                    buckets[target.Key] = acc;
                }

                acc.UnitsReturned += ret.QuantityReturned;
                acc.ReturnsAmount += refundAbs;
            }
        }

        var rows = buckets.Values.Select(acc =>
        {
            var gross = RoundCurrency(acc.GrossRevenue, reportingCurrency);
            var disc = RoundCurrency(acc.Discounts, reportingCurrency);
            var retAmt = RoundCurrency(acc.ReturnsAmount, reportingCurrency);
            var net = RoundCurrency(gross - disc - retAmt, reportingCurrency);
            var cost = RoundCurrency(acc.TotalCost, reportingCurrency);
            var profit = RoundCurrency(net - cost, reportingCurrency);
            var margin = net > 0m ? Math.Round(profit / net * 100m, 2) : 0m;
            var returnRate = acc.UnitsSold > 0 ? Math.Round((decimal)acc.UnitsReturned / acc.UnitsSold * 100m, 2) : 0m;

            return new ProductPerformanceRowDto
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
        }).ToList();

        var sumGross = RoundCurrency(totalGross, reportingCurrency);
        var sumDisc = RoundCurrency(totalDiscounts, reportingCurrency);
        var sumRet = RoundCurrency(totalReturns, reportingCurrency);
        var sumNet = RoundCurrency(sumGross - sumDisc - sumRet, reportingCurrency);
        var sumCost = RoundCurrency(totalCost, reportingCurrency);

        return (rows, new PerfTotals(totalUnitsSold, totalUnitsReturned, sumGross, sumDisc, sumRet, sumNet, sumCost));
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
            if (ordersByInvoice.TryGetValue(inv.Id, out var invOrders))
            {
                foreach (var o in invOrders)
                {
                    shipping += ToReporting(o.ShippingCostInStoreCurrency, o.ShippingCost);
                }
            }

            if (isUnconvertible)
            {
                RecordUnconvertibleInvoice(fx, inv.CurrencyCode, invStoreCurrency, inv.PricingExchangeRate, inv.TotalInStoreCurrency, inv.Total);
                continue;
            }

            // Reconcile ex-VAT gross/discounts/shipping under gross pricing (mirrors ReportingService.ComputeBreakdown)
            var (exVatGross, exVatDiscount, exVatShipping) = ComputeExVatInvoiceAmounts(
                inv, subTotal, discount, shipping, paymentFee, tax, total,
                raw.StoreShippingPricesIncludeTax, raw.DefaultStoreShippingPricesIncludeTax, runtimeShippingPricesIncludeTax, reportingCurrency);

            var invReturns = 0m;
            if (refundsByInvoice.TryGetValue(inv.Id, out var invRefunds))
            {
                foreach (var r in invRefunds)
                {
                    var rStore = string.IsNullOrWhiteSpace(r.StoreCurrencyCode) ? reportingCurrency : r.StoreCurrencyCode;
                    var rAmt = ResolveReportingAmount(r.CurrencyCode, rStore, r.PricingExchangeRate, r.AmountInStoreCurrency, r.Amount, fx, recordSkipped: false);
                    if (rAmt.HasValue)
                    {
                        invReturns += Math.Abs(rAmt.Value);
                    }
                }
            }

            var invNet = exVatGross - exVatDiscount - invReturns;
            var invTotalSales = invNet + exVatShipping + paymentFee + tax;
            var invUnits = raw.UnitsByInvoice.GetValueOrDefault(inv.Id, 0);

            if (dimension == SalesDimension.DiscountCode)
            {
                var usages = discountUsagesByInvoice.GetValueOrDefault(inv.Id);
                var discLines = discountLinesByInvoice.GetValueOrDefault(inv.Id);

                var invoiceDiscountEntries = new List<(string Key, string Label, string? Secondary, decimal DiscountAmount)>();

                if (usages != null && usages.Count > 0)
                {
                    foreach (var u in usages)
                    {
                        var code = !string.IsNullOrWhiteSpace(u.DiscountCode) ? u.DiscountCode.Trim().ToUpperInvariant() : null;
                        var label = code ?? (string.IsNullOrWhiteSpace(u.DiscountName) ? "Automatic Discount" : u.DiscountName.Trim());
                        var secondary = code != null ? u.DiscountName : "Automatic";
                        var key = code != null ? $"code:{code}" : $"disc:{u.DiscountId:N}";
                        var discAmt = ToReporting(null, Math.Abs(u.Amount));
                        invoiceDiscountEntries.Add((key, label, secondary, discAmt));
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
                        var discAmt = Math.Abs(ToReporting(dl.AmountInStoreCurrency, dl.Amount));
                        invoiceDiscountEntries.Add((key, label, secondary, discAmt));
                    }
                }

                if (invoiceDiscountEntries.Count == 0)
                {
                    continue;
                }

                totalOrders++;
                totalUnits += invUnits;
                totalGross += exVatGross;
                totalDiscounts += exVatDiscount;
                totalReturns += invReturns;
                totalShipping += exVatShipping;
                totalTaxes += tax;
                totalSales += invTotalSales;

                foreach (var entry in invoiceDiscountEntries)
                {
                    AddToDimBucket(buckets, entry.Key, entry.Label, entry.Secondary,
                        invUnits, exVatGross, entry.DiscountAmount, invReturns, exVatShipping, tax, invTotalSales,
                        nativeTotal: null, nativeCurrency: null);
                }

                continue;
            }

            totalOrders++;
            totalUnits += invUnits;
            totalGross += exVatGross;
            totalDiscounts += exVatDiscount;
            totalReturns += invReturns;
            totalShipping += exVatShipping;
            totalTaxes += tax;
            totalSales += invTotalSales;

            var (dimKey, dimLabel, dimSecondary, nativeTotal, nativeCurr) = ResolveDimensionKey(inv, dimension, raw);
            AddToDimBucket(buckets, dimKey, dimLabel, dimSecondary,
                invUnits, exVatGross, exVatDiscount, invReturns, exVatShipping, tax, invTotalSales,
                nativeTotal, nativeCurr);
        }

        var sumTotalSales = buckets.Values.Sum(b => b.TotalSales);
        var rows = buckets.Values.Select(b =>
        {
            var gross = RoundCurrency(b.GrossSales, reportingCurrency);
            var disc = RoundCurrency(b.Discounts, reportingCurrency);
            var ret = RoundCurrency(b.Returns, reportingCurrency);
            var net = RoundCurrency(b.GrossSales - b.Discounts - b.Returns, reportingCurrency);
            var ship = RoundCurrency(b.Shipping, reportingCurrency);
            var tax = RoundCurrency(b.Taxes, reportingCurrency);
            var tot = RoundCurrency(b.TotalSales, reportingCurrency);
            var aov = b.OrderCount > 0 ? RoundCurrency(tot / b.OrderCount, reportingCurrency) : 0m;
            var share = sumTotalSales > 0m ? Math.Round(b.TotalSales / sumTotalSales * 100m, 2) : 0m;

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
            RoundCurrency(totalSales, reportingCurrency));

        return (rows, totals);
    }

    private static void AddToDimBucket(
        Dictionary<string, DimBucketAccumulator> buckets,
        string key,
        string label,
        string? secondary,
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

        acc.OrderCount++;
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
                var label = !string.IsNullOrWhiteSpace(inv.Source?.DisplayName)
                    ? inv.Source!.DisplayName!.Trim()
                    : sourceType switch
                    {
                        Constants.InvoiceSources.Web => "Online Store",
                        Constants.InvoiceSources.Ucp => "UCP Agent",
                        Constants.InvoiceSources.Draft => "Draft Order",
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
            default:
                return ("other", "Other", null, null, null);
        }
    }

    private (decimal ExVatGross, decimal ExVatDiscount, decimal ExVatShipping) ComputeExVatInvoiceAmounts(
        DimInvoiceProjection inv,
        decimal subTotal,
        decimal discount,
        decimal orderShipping,
        decimal paymentFee,
        decimal tax,
        decimal total,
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
                inv.SubTotal, inv.Discount, inv.AdjustedSubTotal, 0m, inv.CurrencyCode, currencyService);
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
        ReportingCurrencyConverter fx)
    {
        var reportingCurrency = fx.ReportingCurrencyCode;
        var buckets = new Dictionary<(string Provider, string Currency, string SettlementCurrency), PaymentReconAccumulator>();

        foreach (var p in payments)
        {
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

            var key = (provider.ToLowerInvariant(), curr, settleCurr);
            if (!buckets.TryGetValue(key, out var acc))
            {
                acc = new PaymentReconAccumulator(provider, curr, string.IsNullOrEmpty(settleCurr) ? null : settleCurr);
                buckets[key] = acc;
            }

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

                    // Settlement FX reconciliation
                    if (p.SettlementAmount.HasValue || p.SettlementExchangeRate is > 0m)
                    {
                        var effectiveSettleCurr = string.IsNullOrEmpty(settleCurr) ? invStoreCurr : settleCurr;
                        decimal? settledInReporting = null;

                        if (p.SettlementAmount.HasValue)
                        {
                            settledInReporting = fx.Convert(Math.Abs(p.SettlementAmount.Value), effectiveSettleCurr);
                        }
                        else if (p.SettlementExchangeRate is > 0m)
                        {
                            var settledInSettleCurr = RoundCurrency(absNative * p.SettlementExchangeRate.Value, effectiveSettleCurr);
                            settledInReporting = fx.Convert(settledInSettleCurr, effectiveSettleCurr);
                        }

                        if (settledInReporting.HasValue)
                        {
                            acc.SettledPaymentCount++;
                            acc.ExpectedStoreAmount += absReporting;
                            acc.SettledAmount += settledInReporting.Value;

                            if (p.PricingExchangeRate is > 0m)
                            {
                                acc.PricingRateSum += p.PricingExchangeRate.Value;
                                acc.PricingRateCount++;
                            }

                            if (p.SettlementExchangeRate is > 0m)
                            {
                                acc.SettlementRateSum += p.SettlementExchangeRate.Value;
                                acc.SettlementRateCount++;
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

        return buckets.Values.Select(acc =>
        {
            var captured = RoundCurrency(acc.CapturedAmount, reportingCurrency);
            var refunded = RoundCurrency(acc.RefundedAmount, reportingCurrency);
            var chargedBack = RoundCurrency(acc.ChargedBackAmount, reportingCurrency);
            var expected = RoundCurrency(acc.ExpectedStoreAmount, reportingCurrency);
            var settled = RoundCurrency(acc.SettledAmount, reportingCurrency);

            return new PaymentReconciliationRowDto
            {
                PaymentProviderAlias = acc.Provider,
                CurrencyCode = acc.CurrencyCode,
                SettlementCurrencyCode = acc.SettlementCurrencyCode,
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
                NetCollectedAmount = RoundCurrency(captured - refunded - chargedBack, reportingCurrency),
                SettledPaymentCount = acc.SettledPaymentCount,
                ExpectedStoreAmount = expected,
                SettledAmount = settled,
                RealizedFxVariance = RoundCurrency(settled - expected, reportingCurrency),
                AveragePricingRate = acc.PricingRateCount > 0 ? Math.Round(acc.PricingRateSum / acc.PricingRateCount, 6) : null,
                AverageSettlementRate = acc.SettlementRateCount > 0 ? Math.Round(acc.SettlementRateSum / acc.SettlementRateCount, 6) : null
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

            var isOutOfStock = s.TrackStock && available <= 0;
            var isLowStock = s.TrackStock && available > 0 && available <= effectiveReorder;
            var isDeadStock = s.TrackStock && s.Stock > 0 && unitsSold == 0 && daysSinceLastSale >= deadStockDays;

            var healthStatus = !s.TrackStock ? "Untracked"
                : isOutOfStock ? "OutOfStock"
                : isLowStock ? "LowStock"
                : isDeadStock ? "DeadStock"
                : "Healthy";

            var denom = unitsSold + Math.Max(0, s.Stock);
            var sellThrough = denom > 0 ? Math.Round((decimal)unitsSold / denom * 100m, 2) : 0m;

            int? daysRemaining = null;
            if (unitsSold > 0 && available > 0)
            {
                var dailyRate = (decimal)unitsSold / periodDays;
                if (dailyRate > 0m)
                {
                    daysRemaining = (int)Math.Round(available / dailyRate, MidpointRounding.AwayFromZero);
                }
            }

            var onHandForValuation = Math.Max(0, s.Stock);
            var costValue = RoundCurrency(onHandForValuation * s.CostOfGoods, reportingCurrency);
            var retailValue = RoundCurrency(onHandForValuation * s.Price, reportingCurrency);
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
                UnitPrice = s.Price,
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

    private CustomerCohortReportDto AggregateCustomerCohorts(
        List<CohortInvoiceProjection> rawInvoices,
        ReportingCurrencyConverter fx,
        DateTime start,
        DateTime end,
        int maxCohortMonths,
        string reportingCurrency)
    {
        var customerRecords = new Dictionary<string, CustomerHistoryAccumulator>(StringComparer.OrdinalIgnoreCase);

        foreach (var inv in rawInvoices)
        {
            var invStoreCurr = string.IsNullOrWhiteSpace(inv.StoreCurrencyCode) ? reportingCurrency : inv.StoreCurrencyCode;
            var amount = ResolveReportingAmount(
                inv.CurrencyCode, invStoreCurr, inv.PricingExchangeRate,
                inv.TotalInStoreCurrency, inv.Total, fx, recordSkipped: true);
            if (!amount.HasValue)
            {
                continue;
            }

            var customerKey = !string.IsNullOrWhiteSpace(inv.Email)
                ? inv.Email.Trim().ToLowerInvariant()
                : inv.CustomerId.ToString("N");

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
            allLtvs.Add(c.LifetimeRevenue);
            totalLifetimeOrders += c.LifetimeOrderCount;
            if (c.LifetimeOrderCount >= 2)
            {
                repeatBuyers++;
            }

            if (c.PeriodOrderCount > 0)
            {
                if (c.FirstOrderUtc >= start && c.FirstOrderUtc <= end)
                {
                    newCustomerCount++;
                    newCustomerRevenue += c.PeriodRevenue;
                    newCustomerOrders += c.PeriodOrderCount;
                }
                else
                {
                    returningCustomerCount++;
                    returningCustomerRevenue += c.PeriodRevenue;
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
            var cohortTotalRev = RoundCurrency(members.Sum(m => m.LifetimeRevenue), reportingCurrency);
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
                    if (member.MonthlyRevenue.TryGetValue(targetMonth, out var rev))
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
        Dictionary<string, object>? ExtendedData);

    private sealed record TaxOrderProjection(
        Guid InvoiceId,
        decimal ShippingCost,
        decimal? ShippingCostInStoreCurrency);

    private sealed record TaxLineItemProjection(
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
        List<TaxOrderProjection> Orders,
        List<TaxLineItemProjection> LineItems,
        Dictionary<Guid, string> TaxGroupNames,
        Dictionary<Guid, Guid> ProductTaxGroups,
        Dictionary<Guid, bool> StoreShippingPricesIncludeTax,
        bool? DefaultStoreShippingPricesIncludeTax)
    {
        public static TaxLiabilityRawData Empty { get; } = new([], [], [], [], [], [], null);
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
        public int InvoiceCount { get; set; }
        public decimal NetSales { get; set; }
        public decimal TaxableSales { get; set; }
        public decimal ExemptSales { get; set; }
        public decimal TaxCollected { get; set; }
    }

    private sealed record PerfInvoiceProjection(
        Guid Id,
        decimal SubTotal,
        decimal Discount,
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
        Guid OriginalLineItemId,
        Guid? ProductId,
        string? Sku,
        string? Name,
        int QuantityReturned,
        decimal RefundAmount,
        string CurrencyCode,
        string StoreCurrencyCode,
        decimal? PricingExchangeRate);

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
        List<PerfLineItemProjection> LineItems,
        List<PerfReturnLineProjection> ReturnLines,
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
        public int UnitsSold { get; set; }
        public int UnitsReturned { get; set; }
        public decimal GrossRevenue { get; set; }
        public decimal Discounts { get; set; }
        public decimal ReturnsAmount { get; set; }
        public decimal TotalCost { get; set; }
    }

    private sealed record PerfTotals(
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
        Dictionary<string, object>? ExtendedData);

    private sealed record DimRefundProjection(
        Guid InvoiceId,
        decimal Amount,
        decimal? AmountInStoreCurrency,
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
        List<TaxOrderProjection> Orders,
        Dictionary<Guid, int> UnitsByInvoice,
        List<DimRefundProjection> Refunds,
        Dictionary<Guid, string> StoreNames,
        string DefaultStoreName,
        Dictionary<Guid, bool> StoreShippingPricesIncludeTax,
        bool? DefaultStoreShippingPricesIncludeTax,
        Dictionary<Guid, string> MarketNames,
        Dictionary<Guid, string> PrimaryProviderByInvoice,
        List<DimDiscountUsageProjection> DiscountUsages,
        List<DimDiscountLineProjection> DiscountLines)
    {
        public static DimensionalRawData Empty { get; } = new([], [], [], [], [], "Default Store", [], null, [], [], [], []);
    }

    private sealed class DimBucketAccumulator(string key, string label, string? secondaryLabel, string? nativeCurrencyCode)
    {
        public string Key { get; } = key;
        public string Label { get; } = label;
        public string? SecondaryLabel { get; } = secondaryLabel;
        public string? NativeCurrencyCode { get; } = nativeCurrencyCode;
        public int OrderCount { get; set; }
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
        decimal? SettlementExchangeRate,
        decimal? SettlementAmount);

    private sealed class PaymentReconAccumulator(string provider, string currencyCode, string? settlementCurrencyCode)
    {
        public string Provider { get; } = provider;
        public string CurrencyCode { get; } = currencyCode;
        public string? SettlementCurrencyCode { get; } = settlementCurrencyCode;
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
        public decimal SettledAmount { get; set; }
        public decimal PricingRateSum { get; set; }
        public int PricingRateCount { get; set; }
        public decimal SettlementRateSum { get; set; }
        public int SettlementRateCount { get; set; }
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
        DateTime ProductDateCreated);

    private sealed record InventorySaleProjection(
        Guid ProductId,
        Guid WarehouseId,
        int Quantity,
        DateTime DateCreated);

    private sealed record InventoryRawData(
        List<InventoryStockProjection> StockRows,
        List<InventoryReportWarehouseOptionDto> Warehouses,
        Dictionary<(Guid ProductId, Guid WarehouseId), int> PeriodSales,
        Dictionary<(Guid ProductId, Guid WarehouseId), DateTime> LastSoldByKey)
    {
        public static InventoryRawData Empty { get; } = new([], [], [], []);
    }

    private sealed record CohortInvoiceProjection(
        Guid CustomerId,
        string? Email,
        DateTime DateCreated,
        decimal Total,
        decimal? TotalInStoreCurrency,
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
