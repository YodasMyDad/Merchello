using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Models;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Factories;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

public class OrderDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    InvoiceFactory invoiceFactory,
    OrderFactory orderFactory,
    LineItemFactory lineItemFactory,
    PaymentFactory paymentFactory,
    ShipmentFactory shipmentFactory,
    CustomerFactory customerFactory,
    AddressFactory addressFactory,
    IWarehouseService warehouseService,
    ICurrencyService currencyService,
    IExchangeRateCache exchangeRateCache,
    IMerchelloStoreSettingsService storeSettingsService,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory recordFactory,
    ILogger<OrderDataSyncProcessor> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null) : IDataSyncEntityProcessor
{
    private const int BatchSize = 50;
    internal const string ExternalFulfillmentIdExtendedDataKey = "DataSync:ExternalFulfillmentId";
    private static readonly JsonSerializerOptions ExportFulfillmentsJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    public DataSyncEntityType EntityType => DataSyncEntityType.Orders;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;

        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("OrderNumber")))
            .ToList();

        var orderGroups = mappedRows
            .GroupBy(r => r.Get("OrderNumber")!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;

        var warehouses = await warehouseService.GetWarehouses(ct);
        var allowedWarehouseIds = warehouses.Select(w => w.Id).ToHashSet();
        var warehousesByName = warehouses
            .Where(w => !string.IsNullOrWhiteSpace(w.Name))
            .GroupBy(w => w.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);
        var defaultWarehouseId = opts.DefaultWarehouseId.HasValue && allowedWarehouseIds.Contains(opts.DefaultWarehouseId.Value)
            ? opts.DefaultWarehouseId.Value
            : warehouses.FirstOrDefault()?.Id ?? Guid.Empty;

        var stampStoreId = context.Run.StoreId ?? storeContext?.GetStampStoreId();
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(ct);
        var isRestrictedStoreScope = await storeContext.IsRestrictedMultiStoreScopeAsync(multiStoreService, ct);

        // Preload existing Invoices, Customers, and 2-tier Product Catalog lookup
        Dictionary<string, Guid> existingInvoiceIdsByNumber;
        Dictionary<string, Guid> customerByEmail;
        HashSet<Guid> currentStoreCustomerIds;
        HashSet<Guid> otherStoreCustomerIds;
        Dictionary<string, CatalogVariantInfo> productBySku;
        Dictionary<string, CatalogVariantInfo> productByNormalizedTitle;
        bool runPersistedInDb;

        using (var preloadScope = efCoreScopeProvider.CreateScope())
        {
            (existingInvoiceIdsByNumber, customerByEmail, currentStoreCustomerIds, otherStoreCustomerIds, productBySku, productByNormalizedTitle, runPersistedInDb) =
                await preloadScope.ExecuteWithContextAsync(async db =>
                {
                    var existingInvRows = await db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Select(i => new { i.Id, i.InvoiceNumber })
                        .ToListAsync(ct);
                    var invMap = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                    foreach (var invRow in existingInvRows)
                    {
                        if (!string.IsNullOrWhiteSpace(invRow.InvoiceNumber))
                        {
                            invMap.TryAdd(invRow.InvoiceNumber, invRow.Id);
                        }
                    }

                    var customers = await db.Customers.AsNoTracking()
                        .Where(c => !c.IsAnonymized && !string.IsNullOrWhiteSpace(c.Email))
                        .Select(c => new { c.Id, c.Email })
                        .ToListAsync(ct);
                    var custMap = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                    foreach (var c in customers)
                    {
                        custMap.TryAdd(c.Email.Trim(), c.Id);
                    }

                    var inCurrentStore = new HashSet<Guid>();
                    var inOtherStore = new HashSet<Guid>();
                    if (isRestrictedStoreScope && storeContext != null)
                    {
                        var scopeFilter = storeContext.GetScopeFilter();
                        var invoicePairs = await db.Invoices.AsNoTracking()
                            .Select(i => new { i.CustomerId, i.StoreId })
                            .Distinct()
                            .ToListAsync(ct);
                        foreach (var pair in invoicePairs)
                        {
                            if (pair.StoreId.MatchesStoreScope(scopeFilter))
                            {
                                inCurrentStore.Add(pair.CustomerId);
                            }
                            else
                            {
                                inOtherStore.Add(pair.CustomerId);
                            }
                        }

                        var runStorePairs = await (
                            from rec in db.DataSyncRunRecords.AsNoTracking()
                            join run in db.DataSyncRuns.AsNoTracking() on rec.RunId equals run.Id
                            where rec.EntityKind == "Customer" && rec.Action == DataSyncRecordAction.Created
                            select new { rec.EntityId, run.StoreId })
                            .Distinct()
                            .ToListAsync(ct);
                        foreach (var pair in runStorePairs)
                        {
                            if (pair.StoreId.MatchesStoreScope(scopeFilter))
                            {
                                inCurrentStore.Add(pair.EntityId);
                            }
                            else
                            {
                                inOtherStore.Add(pair.EntityId);
                            }
                        }
                    }

                    var productQuery = db.Products.AsNoTracking().Include(p => p.ProductRoot).AsQueryable();
                    if (allowedProductRootIds != null)
                    {
                        productQuery = allowedProductRootIds.Count == 0
                            ? productQuery.Where(_ => false)
                            : productQuery.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                    }

                    var products = await productQuery
                        .Select(p => new
                        {
                            p.Id,
                            p.Sku,
                            p.Name,
                            p.CostOfGoods,
                            RootName = p.ProductRoot.RootName,
                            TaxGroupId = p.ProductRoot.TaxGroupId
                        })
                        .ToListAsync(ct);

                    var bySku = new Dictionary<string, CatalogVariantInfo>(StringComparer.OrdinalIgnoreCase);
                    var byTitle = new Dictionary<string, CatalogVariantInfo>(StringComparer.OrdinalIgnoreCase);

                    foreach (var p in products)
                    {
                        var info = new CatalogVariantInfo(p.Id, p.Sku, p.CostOfGoods, p.TaxGroupId);
                        if (!string.IsNullOrWhiteSpace(p.Sku))
                        {
                            bySku.TryAdd(p.Sku.Trim(), info);
                        }

                        var key1 = DataSyncHelpers.NormalizeCatalogLookupKey($"{p.RootName} {p.Name}");
                        if (!string.IsNullOrEmpty(key1))
                        {
                            byTitle.TryAdd(key1, info);
                        }

                        var key2 = DataSyncHelpers.NormalizeCatalogLookupKey(p.Name);
                        if (!string.IsNullOrEmpty(key2))
                        {
                            byTitle.TryAdd(key2, info);
                        }
                    }

                    var hasRunRow = await db.DataSyncRuns.AsNoTracking().AnyAsync(r => r.Id == context.Run.Id, ct);

                    return (invMap, custMap, inCurrentStore, inOtherStore, bySku, byTitle, hasRunRow);
                });
            preloadScope.Complete();
        }

        // Pre-resolve live FX rates for any distinct non-store currencies (fallback only when an order lacks historical FX)
        var fxRateCache = new Dictionary<string, (decimal? Rate, string? Source)>(StringComparer.OrdinalIgnoreCase);
        var distinctCurrencies = orderGroups
            .SelectMany(g =>
            {
                var first = g.First();
                return new[] { first.Get("Currency") ?? storeCurrency, first.Get("StoreCurrency") };
            })
            .Where(c => !string.IsNullOrWhiteSpace(c) && c.Trim().Length == 3)
            .Select(c => c!.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var curr in distinctCurrencies)
        {
            if (string.Equals(curr, storeCurrency, StringComparison.OrdinalIgnoreCase))
            {
                fxRateCache[curr] = (1m, "store-currency");
            }
            else
            {
                var quote = await exchangeRateCache.GetRateQuoteAsync(curr, storeCurrency, ct);
                fxRateCache[curr] = quote is { Rate: > 0m }
                    ? (quote.Rate, quote.Source ?? "exchange-rate-cache")
                    : (null, null);
            }
        }

        var linkedBySkuTotal = 0;
        var linkedByTitleTotal = 0;
        var unlinkedHistoricalTotal = 0;
        var autoCreatedCustomersTotal = 0;
        var fxDriftOrdersTotal = 0;
        var historicalFxOrdersTotal = 0;
        var ordersStatusSyncedTotal = 0;
        var shipmentsCreatedOnSyncTotal = 0;

        for (var batchStart = 0; batchStart < orderGroups.Count; batchStart += BatchSize)
        {
            ct.ThrowIfCancellationRequested();
            var batch = orderGroups.Skip(batchStart).Take(BatchSize).ToList();

            var batchExistingIds = new List<Guid>();
            if (opts.UpdateMode != DataSyncUpdateMode.CreateOnly)
            {
                foreach (var group in batch)
                {
                    var invNum = OrderDataSyncResyncHelper.ResolveInvoiceNumber(group.Key.Trim(), opts);
                    if (existingInvoiceIdsByNumber.TryGetValue(invNum, out var existingId))
                    {
                        batchExistingIds.Add(existingId);
                    }
                }
            }

            var resyncedOrders = new List<(Order Order, OrderStatus Before)>();
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWriteWithContextAsync(async db =>
            {
                var batchExistingInvoicesById = new Dictionary<Guid, Invoice>();
                if (batchExistingIds.Count > 0)
                {
                    var loadedExisting = await db.Invoices
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .AsSplitQuery()
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.Shipments)
                        .Include(i => i.Payments)
                        .Where(i => batchExistingIds.Contains(i.Id))
                        .ToListAsync(ct);

                    foreach (var inv in loadedExisting)
                    {
                        batchExistingInvoicesById[inv.Id] = inv;
                    }
                }

                var batchRecords = new List<DataSyncRunRecord>();
                foreach (var group in batch)
                {
                    var rawOrderNumber = group.Key.Trim();
                    var invoiceNumber = OrderDataSyncResyncHelper.ResolveInvoiceNumber(rawOrderNumber, opts);
                    var rows = group.ToList();
                    var primary = rows[0];

                    if (existingInvoiceIdsByNumber.TryGetValue(invoiceNumber, out var existingInvoiceId))
                    {
                        if (opts.UpdateMode == DataSyncUpdateMode.CreateOnly)
                        {
                            result.ItemsSkipped++;
                            continue;
                        }

                        if (!batchExistingInvoicesById.TryGetValue(existingInvoiceId, out var existingInvoice))
                        {
                            result.ItemsSkipped++;
                            continue;
                        }

                        if (!OrderDataSyncResyncHelper.IsImportedInvoice(existingInvoice))
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Info,
                                DataSyncStage.Import,
                                "native_order_skipped",
                                $"Order '{invoiceNumber}' skipped: existing invoice was not created by DataSync import and will not be modified.",
                                primary.RowNumber,
                                invoiceNumber));
                            continue;
                        }

                        if (OrderExportComparer.IsUnchanged(existingInvoice, rows))
                        {
                            result.ItemsSkipped++;
                            continue;
                        }

                        resyncedOrders.AddRange((existingInvoice.Orders ?? []).Select(o => (o, o.Status)));

                        try
                        {
                            if (TrySyncExistingImportedInvoice(
                                    db,
                                    existingInvoice,
                                    rows,
                                    context.Run.Id,
                                    opts,
                                    out var createdShipmentCountOnSync))
                            {
                                result.ItemsUpdated++;
                                ordersStatusSyncedTotal++;
                                shipmentsCreatedOnSyncTotal += createdShipmentCountOnSync;

                                var updatedRecord = recordFactory.Create(
                                    context.Run.Id,
                                    "Invoice",
                                    existingInvoice.Id,
                                    DataSyncRecordAction.Updated,
                                    invoiceNumber);
                                batchRecords.Add(updatedRecord);
                                result.Records.Add(updatedRecord);
                                context.SharedRecords.Add(updatedRecord);
                            }
                            else
                            {
                                result.ItemsSkipped++;
                            }
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Order re-sync failed for order '{OrderNumber}'", rawOrderNumber);
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Import,
                                "order_resync_exception",
                                $"Failed to sync existing order '{rawOrderNumber}': {ex.Message}",
                                primary.RowNumber,
                                rawOrderNumber));
                        }

                        continue;
                    }

                    try
                    {
                        var createdAtUtc = primary.GetDateTimeUtc("CreatedAt") ?? DateTime.UtcNow;
                        var paidAtUtc = primary.GetDateTimeUtc("PaidAt");
                        var fulfilledAtUtc = primary.GetDateTimeUtc("FulfilledAt");
                        var cancelledAtUtc = primary.GetDateTimeUtc("CancelledAt");

                        // 0. Resolve order currency & historical FX rate BEFORE creating anything.
                        //    Prefer historical FX rate / historical store-currency total carried by the source order
                        //    over today's live exchange rate cache, while still rejecting foreign-currency orders with
                        //    neither a historical rate nor a cached exchange rate.
                        var currencyCode = (primary.Get("Currency") ?? storeCurrency).Trim().ToUpperInvariant();
                        if (currencyCode.Length != 3)
                        {
                            currencyCode = storeCurrency;
                        }

                        var rawStoreCurrency = primary.Get("StoreCurrency")?.Trim().ToUpperInvariant();
                        if (rawStoreCurrency is { Length: not 3 })
                        {
                            rawStoreCurrency = null;
                        }

                        var lineItemRows = rows.Where(r => !string.IsNullOrWhiteSpace(r.Get("LineitemName"))).ToList();
                        var lineGrossSum = lineItemRows.Sum(r => (r.GetDecimal("LineitemPrice") ?? 0m) * Math.Max(1, r.GetInt("LineitemQuantity") ?? 1));
                        var discountAmount = Math.Max(0m, primary.GetDecimal("DiscountAmount") ?? 0m);
                        var shippingCost = Math.Max(0m, primary.GetDecimal("Shipping") ?? 0m);
                        var taxes = Math.Max(0m, primary.GetDecimal("Taxes") ?? 0m);
                        var duties = Math.Max(0m, primary.GetDecimal("Duties") ?? 0m);
                        var rawSubtotal = primary.GetDecimal("Subtotal") ?? Math.Max(0m, lineGrossSum - discountAmount);
                        var total = primary.GetDecimal("Total") ?? (rawSubtotal + shippingCost + taxes + duties);

                        var (fxRate, fxSource, exactHistoricalStoreTotal, usedHistoricalFx) = ResolveOrderExchangeRate(
                            currencyCode,
                            storeCurrency,
                            primary.GetDecimal("ExchangeRate"),
                            rawStoreCurrency,
                            primary.GetDecimal("StoreTotal"),
                            total,
                            fxRateCache);

                        if (!fxRate.HasValue && !string.Equals(currencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Validation,
                                "missing_exchange_rate",
                                $"Order '{invoiceNumber}' skipped: no exchange rate from {currencyCode} to the store currency {storeCurrency} is available, so its store-currency amounts cannot be recorded.",
                                primary.RowNumber,
                                invoiceNumber,
                                field: "Currency",
                                rawValue: primary.Get("Currency")));
                            continue;
                        }

                        if (usedHistoricalFx)
                        {
                            historicalFxOrdersTotal++;
                        }

                        // 1. Resolve or auto-create backdated Customer
                        var rawEmail = primary.Get("Email");
                        var orderPhone = CleanLeadingApostrophe(primary.Get("Phone")) ?? CleanLeadingApostrophe(primary.Get("BillingPhone"));
                        var billingName = primary.Get("BillingName") ?? primary.Get("ShippingName");

                        string customerEmail;
                        var synthesizedEmail = false;
                        if (!string.IsNullOrWhiteSpace(rawEmail) && DataSyncHelpers.IsValidEmail(rawEmail))
                        {
                            customerEmail = rawEmail.Trim().ToLowerInvariant();
                        }
                        else
                        {
                            customerEmail = DataSyncHelpers.SynthesizeMissingEmail(
                                primary.Get("ExternalOrderId"), orderPhone, billingName, null, primary.RowNumber);
                            synthesizedEmail = true;
                        }

                        if (!customerByEmail.TryGetValue(customerEmail, out var customerId))
                        {
                            var (firstName, lastName) = SplitName(billingName);
                            var extData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["DataSync:AutoCreatedFromOrder"] = invoiceNumber
                            };
                            if (synthesizedEmail)
                            {
                                extData["DataSync:SynthesizedEmail"] = true;
                            }

                            var newCustomer = customerFactory.CreateForImport(new ImportCustomerCreationParameters
                            {
                                Email = customerEmail,
                                FirstName = DataSyncHelpers.Truncate(firstName, 200),
                                LastName = DataSyncHelpers.Truncate(lastName, 200),
                                Phone = DataSyncHelpers.Truncate(orderPhone, 50),
                                AcceptsMarketing = primary.GetBool("AcceptsMarketing") ?? false,
                                DateCreatedUtc = createdAtUtc,
                                DateUpdatedUtc = createdAtUtc,
                                ExtendedData = extData
                            });

                            db.Customers.Add(newCustomer);
                            customerId = newCustomer.Id;
                            customerByEmail[customerEmail] = customerId;
                            currentStoreCustomerIds.Add(customerId);
                            autoCreatedCustomersTotal++;
                            var customerRecord = recordFactory.Create(context.Run.Id, "Customer", customerId, DataSyncRecordAction.Created, customerEmail);
                            batchRecords.Add(customerRecord);
                            result.Records.Add(customerRecord);
                            context.SharedRecords.Add(customerRecord);
                        }
                        else if (isRestrictedStoreScope &&
                                 !currentStoreCustomerIds.Contains(customerId) &&
                                 otherStoreCustomerIds.Contains(customerId))
                        {
                            result.ItemsSkipped++;
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
                                DataSyncIssueSeverity.Error,
                                DataSyncStage.Validation,
                                "cross_store_customer_denied",
                                $"Order '{invoiceNumber}' skipped: customer belongs to another store and cannot be linked from this store scope.",
                                primary.RowNumber,
                                invoiceNumber,
                                field: "Email"));
                            continue;
                        }

                        // 2. Build Billing & Shipping Addresses (BillingAddress.Email MUST be populated for ReportingService!)
                        var billingAddress = BuildAddress(primary, "Billing", customerEmail);
                        var shippingAddress = HasAddressFields(primary, "Shipping")
                            ? BuildAddress(primary, "Shipping", customerEmail)
                            : BuildAddress(primary, "Billing", customerEmail);

                        // 3. Multi-currency math & store-currency back-calculation (totals + historical FX resolved in step 0)
                        // In Merchello Invoice: SubTotal is pre-discount merchandise subtotal, Discount is discount total, AdjustedSubTotal = SubTotal - Discount
                        var invoiceSubTotal = lineGrossSum > 0m ? lineGrossSum : (rawSubtotal + discountAmount);
                        var adjustedSubTotal = Math.Max(0m, invoiceSubTotal - discountAmount);

                        // 4. Financial & Fulfillment statuses + FX drift detection
                        var financialStatus = (primary.Get("FinancialStatus") ?? "pending").Trim().ToLowerInvariant();
                        var fulfillmentStatus = (primary.Get("FulfillmentStatus") ?? "unfulfilled").Trim().ToLowerInvariant();
                        var refundedAmount = Math.Max(0m, primary.GetDecimal("RefundedAmount") ?? 0m);
                        var outstandingBalance = primary.GetDecimal("OutstandingBalance") ?? 0m;
                        var isCancelled = cancelledAtUtc.HasValue;

                        var invoiceNotes = new List<InvoiceNote>();
                        var rawNotes = primary.Get("Notes");
                        if (!string.IsNullOrWhiteSpace(rawNotes))
                        {
                            invoiceNotes.Add(new InvoiceNote
                            {
                                DateCreated = createdAtUtc,
                                Author = "Import",
                                VisibleToCustomer = false,
                                Description = rawNotes
                            });
                        }

                        var rawNoteAttrs = primary.Get("NoteAttributes");
                        if (!string.IsNullOrWhiteSpace(rawNoteAttrs))
                        {
                            invoiceNotes.Add(new InvoiceNote
                            {
                                DateCreated = createdAtUtc,
                                Author = "Import",
                                VisibleToCustomer = false,
                                Description = $"Note attributes: {rawNoteAttrs}"
                            });
                        }

                        var invoiceExtendedData = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["DataSync:RunId"] = context.Run.Id.ToString(),
                            ["Shopify:OrderNumber"] = rawOrderNumber,
                            ["Shopify:FinancialStatus"] = financialStatus,
                            ["Shopify:FulfillmentStatus"] = fulfillmentStatus
                        };

                        if (primary.Get("ExternalOrderId") is string extOrderId)
                        {
                            invoiceExtendedData["Shopify:OrderId"] = extOrderId;
                        }

                        if (primary.Get("Source") is string rawSource)
                        {
                            invoiceExtendedData["Shopify:Source"] = rawSource;
                        }

                        if (primary.Get("Tags") is string orderTags)
                        {
                            invoiceExtendedData["Shopify:Tags"] = orderTags;
                        }

                        if (primary.Get("RiskLevel") is string riskLevel)
                        {
                            invoiceExtendedData["Shopify:RiskLevel"] = riskLevel;
                        }

                        var hasFxDrift = (financialStatus == "paid" && Math.Abs(outstandingBalance) >= 0.01m) ||
                                         (financialStatus == "refunded" && total > 0m && Math.Abs(refundedAmount - total) >= 0.01m);
                        if (hasFxDrift)
                        {
                            fxDriftOrdersTotal++;
                            invoiceExtendedData["Shopify:RawOutstandingBalance"] = outstandingBalance;
                            invoiceExtendedData["Shopify:RawRefundedAmount"] = refundedAmount;
                            invoiceNotes.Add(new InvoiceNote
                            {
                                DateCreated = DateTime.UtcNow,
                                Author = "DataSync",
                                VisibleToCustomer = false,
                                Description = $"Shopify FX rounding drift recorded (FinancialStatus={financialStatus}, RawOutstanding={outstandingBalance.ToString("0.00", CultureInfo.InvariantCulture)}, RawRefunded={refundedAmount.ToString("0.00", CultureInfo.InvariantCulture)})."
                            });
                        }

                        if (usedHistoricalFx && fxRate.HasValue)
                        {
                            invoiceExtendedData["DataSync:HistoricalExchangeRate"] = fxRate.Value;
                            if (!string.IsNullOrWhiteSpace(rawStoreCurrency))
                            {
                                invoiceExtendedData["DataSync:SourceShopCurrency"] = rawStoreCurrency;
                            }
                        }

                        var channelDisplay = DataSyncHelpers.MapShopifyChannelDisplayName(primary.Get("Source"));
                        var totalInStoreCurrency = exactHistoricalStoreTotal.HasValue
                            ? currencyService.Round(exactHistoricalStoreTotal.Value, storeCurrency)
                            : ConvertToStoreCurrency(total, fxRate, storeCurrency);
                        var invoice = invoiceFactory.CreateForImport(new ImportInvoiceCreationParameters
                        {
                            InvoiceNumber = invoiceNumber,
                            CustomerId = customerId,
                            StoreId = stampStoreId,
                            BillingAddress = billingAddress,
                            ShippingAddress = shippingAddress,
                            CurrencyCode = currencyCode,
                            StoreCurrencyCode = storeCurrency,
                            PricingExchangeRate = fxRate,
                            PricingExchangeRateSource = fxSource,
                            PricingExchangeRateTimestampUtc = fxRate.HasValue ? createdAtUtc : null,
                            Channel = channelDisplay,
                            SubTotal = invoiceSubTotal,
                            Discount = discountAmount,
                            AdjustedSubTotal = adjustedSubTotal,
                            Tax = taxes + duties,
                            Total = total,
                            SubTotalInStoreCurrency = ConvertToStoreCurrency(invoiceSubTotal, fxRate, storeCurrency),
                            DiscountInStoreCurrency = ConvertToStoreCurrency(discountAmount, fxRate, storeCurrency),
                            TaxInStoreCurrency = ConvertToStoreCurrency(taxes + duties, fxRate, storeCurrency),
                            TotalInStoreCurrency = totalInStoreCurrency,
                            DateCreatedUtc = createdAtUtc,
                            IsCancelled = isCancelled,
                            DateCancelledUtc = cancelledAtUtc,
                            CancellationReason = isCancelled ? "Cancelled in source store" : null,
                            Source = new InvoiceSource
                            {
                                Type = Constants.InvoiceSources.Import,
                                DisplayName = $"Imported ({channelDisplay})",
                                SourceId = primary.Get("ExternalOrderId"),
                                SourceName = context.Run.SourceAdapterAlias,
                                RecordedAtUtc = DateTime.UtcNow
                            },
                            Notes = invoiceNotes,
                            ExtendedData = invoiceExtendedData
                        });

                        // 5. Create Order with mapped OrderStatus and backdated timestamps
                        var warehouseId = ResolveWarehouseId(primary.Get("Location"), opts, warehousesByName, allowedWarehouseIds, defaultWarehouseId);
                        var orderStatus = ResolveOrderStatus(financialStatus, fulfillmentStatus, isCancelled);
                        var order = orderFactory.Create(
                            invoice,
                            warehouseId,
                            Guid.Empty,
                            shippingCost: currencyService.Round(shippingCost, currencyCode),
                            shippingCostInStoreCurrency: ConvertToStoreCurrency(shippingCost, fxRate, storeCurrency),
                            status: orderStatus);

                        order.DateCreated = createdAtUtc;
                        order.DateUpdated = fulfilledAtUtc ?? paidAtUtc ?? createdAtUtc;
                        order.ShippingProviderKey = "imported";
                        order.ShippingServiceName = DataSyncHelpers.Truncate(primary.Get("ShippingMethod"), 255);

                        if (isCancelled)
                        {
                            order.CancelledDate = cancelledAtUtc;
                            order.CancellationReason = "Cancelled in source store";
                        }
                        else if (orderStatus == OrderStatus.Completed)
                        {
                            order.ShippedDate = fulfilledAtUtc ?? createdAtUtc;
                            order.CompletedDate = fulfilledAtUtc ?? createdAtUtc;
                        }
                        else if (orderStatus == OrderStatus.PartiallyShipped)
                        {
                            order.ShippedDate = fulfilledAtUtc ?? createdAtUtc;
                        }

                        // 6. Create LineItems with 2-tier product linkage (SKU -> Normalized Title -> Historical Snapshot)
                        var orderLineItems = new List<LineItem>();
                        var effectiveOrderTaxRate = adjustedSubTotal > 0m && taxes > 0m
                            ? Math.Round(taxes / adjustedSubTotal * 100m, 2, MidpointRounding.AwayFromZero)
                            : 0m;

                        foreach (var liRow in lineItemRows)
                        {
                            var liName = DataSyncHelpers.Truncate(liRow.Get("LineitemName") ?? "Imported Item", 500)!;
                            var liSku = DataSyncHelpers.Truncate(liRow.Get("LineitemSku"), 100);
                            var liQty = Math.Max(1, liRow.GetInt("LineitemQuantity") ?? 1);
                            var liPrice = currencyService.Round(liRow.GetDecimal("LineitemPrice") ?? 0m, currencyCode);
                            var liCompareAt = liRow.GetDecimal("LineitemCompareAtPrice");
                            var liTaxable = liRow.GetBool("LineitemTaxable") ?? (taxes > 0m);

                            CatalogVariantInfo? matchedProduct = null;
                            if (!string.IsNullOrWhiteSpace(liSku) && productBySku.TryGetValue(liSku, out var skuMatch))
                            {
                                matchedProduct = skuMatch;
                                linkedBySkuTotal++;
                            }
                            else if (TryMatchCatalogByTitle(liName, productByNormalizedTitle, out var titleMatch))
                            {
                                matchedProduct = titleMatch;
                                linkedByTitleTotal++;
                            }
                            else
                            {
                                unlinkedHistoricalTotal++;
                            }

                            var liStoreCost = opts.BackfillLineItemCostFromProduct && matchedProduct != null
                                ? matchedProduct.CostOfGoods
                                : 0m;
                            var isForeignCurrency = !string.Equals(currencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase);
                            var liCostInStoreCurrency = isForeignCurrency && liStoreCost > 0m
                                ? currencyService.Round(liStoreCost, storeCurrency)
                                : (decimal?)null;
                            var liPresentmentCost = isForeignCurrency && liStoreCost > 0m && fxRate.HasValue && fxRate.Value > 0m
                                ? currencyService.Round(liStoreCost / fxRate.Value, currencyCode)
                                : liStoreCost;

                            var liExtended = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
                            if (liRow.Get("LineitemFulfillmentStatus") is string liFulStatus)
                            {
                                liExtended["Shopify:LineitemFulfillmentStatus"] = liFulStatus;
                            }

                            if (liRow.GetDecimal("LineitemDiscount") is decimal liDisc && liDisc > 0m)
                            {
                                liExtended["Shopify:LineitemDiscount"] = liDisc;
                            }

                            var lineItem = lineItemFactory.CreateForImport(
                                order.Id,
                                matchedProduct?.ProductId,
                                liName,
                                liSku,
                                LineItemType.Product,
                                liQty,
                                liPrice,
                                ConvertToStoreCurrency(liPrice, fxRate, storeCurrency),
                                liPresentmentCost,
                                liCostInStoreCurrency,
                                liCompareAt,
                                liCompareAt.HasValue ? ConvertToStoreCurrency(liCompareAt.Value, fxRate, storeCurrency) : null,
                                liTaxable,
                                liTaxable ? effectiveOrderTaxRate : 0m,
                                matchedProduct?.TaxGroupId,
                                createdAtUtc,
                                liExtended);

                            orderLineItems.Add(lineItem);
                        }

                        // Order-level discount line item (do NOT double-subtract Lineitem discount; verified 100% against Shopify math)
                        if (discountAmount > 0m)
                        {
                            var discountCode = primary.Get("DiscountCode");
                            var discountName = string.IsNullOrWhiteSpace(discountCode) ? "Discount" : $"Discount ({discountCode})";
                            var discountLine = lineItemFactory.CreateForImport(
                                order.Id,
                                null,
                                DataSyncHelpers.Truncate(discountName, 500)!,
                                DataSyncHelpers.Truncate(discountCode ?? "DISCOUNT", 100),
                                LineItemType.Discount,
                                1,
                                -currencyService.Round(discountAmount, currencyCode),
                                ConvertToStoreCurrency(-discountAmount, fxRate, storeCurrency),
                                0m,
                                0m,
                                null,
                                null,
                                false,
                                0m,
                                null,
                                createdAtUtc,
                                !string.IsNullOrWhiteSpace(discountCode)
                                    ? new Dictionary<string, object> { ["DiscountCode"] = discountCode }
                                    : null);

                            orderLineItems.Add(discountLine);
                        }

                        order.LineItems = orderLineItems;

                        // 7. Create Historical Shipment(s) supporting multi-fulfillment & multi-tracking orders
                        var incomingFulfillments = OrderDataSyncResyncHelper.ExtractIncomingFulfillments(rows);
                        if (!isCancelled &&
                            (orderStatus is OrderStatus.Completed or OrderStatus.PartiallyShipped || incomingFulfillments.Count > 0))
                        {
                            order.Shipments = BuildImportedShipments(
                                order,
                                warehouseId,
                                shippingAddress,
                                orderLineItems,
                                incomingFulfillments,
                                orderStatus,
                                fulfilledAtUtc,
                                createdAtUtc);
                        }

                        invoice.Orders = [order];

                        // 8. Reconcile Payments & Negative Refunds (matching PaymentService.CalculatePaymentStatus 1:1!)
                        var payments = BuildHistoricalPayments(
                            invoice,
                            primary,
                            financialStatus,
                            total,
                            refundedAmount,
                            outstandingBalance,
                            currencyCode,
                            storeCurrency,
                            fxRate,
                            paidAtUtc ?? createdAtUtc,
                            opts.PaymentReconciliationMode);

                        if (payments.Count > 0)
                        {
                            invoice.Payments = payments;
                        }

                        db.Invoices.Add(invoice);
                        existingInvoiceIdsByNumber[invoiceNumber] = invoice.Id;
                        result.ItemsCreated++;
                        var invoiceRecord = recordFactory.Create(context.Run.Id, "Invoice", invoice.Id, DataSyncRecordAction.Created, invoiceNumber);
                        batchRecords.Add(invoiceRecord);
                        result.Records.Add(invoiceRecord);
                        context.SharedRecords.Add(invoiceRecord);
                    }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Order import failed for order '{OrderNumber}'", rawOrderNumber);
                        result.Issues.Add(issueFactory.Create(
                            context.Run.Id,
                            DataSyncIssueSeverity.Error,
                            DataSyncStage.Import,
                            "order_import_exception",
                            $"Failed to import order '{rawOrderNumber}': {ex.Message}",
                            primary.RowNumber,
                            rawOrderNumber));
                    }
                }

                if (runPersistedInDb && batchRecords.Count > 0)
                {
                    db.DataSyncRunRecords.AddRange(batchRecords);
                }

                await db.SaveChangesAsync(ct);
                return true;
                });
                scope.Complete();
            }

            // Stock that arrived in the source store is not announced: that announcement would send an order the
            // source store fulfils to this store's fulfilment provider.
            await OrderStatusChangePublisher.PublishAllAsync(
                notificationPublisher,
                resyncedOrders
                    .DistinctBy(c => c.Order.Id)
                    .Where(c => c.Before != OrderStatus.AwaitingStock || c.Order.Status != OrderStatus.ReadyToFulfill)
                    .ToList(),
                OrderStatusChangeSource.Resync,
                logger);

            result.ItemsProcessed = Math.Min(batchStart + batch.Count, orderGroups.Count);

            if (context.ReportProgressAsync != null)
            {
                await context.ReportProgressAsync(new DataSyncProgressUpdate
                {
                    RunId = context.Run.Id,
                    EntityType = DataSyncEntityType.Orders,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Running,
                    StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                    StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                    Stage = $"Importing orders {result.ItemsProcessed}/{orderGroups.Count}",
                    ProcessedItems = result.ItemsProcessed,
                    TotalItems = orderGroups.Count,
                    CreatedCount = result.ItemsCreated,
                    UpdatedCount = result.ItemsUpdated,
                    SkippedCount = result.ItemsSkipped,
                    WarningCount = result.WarningCount,
                    ErrorCount = result.ErrorCount
                }, ct);
            }
        }

        result.SummaryMetrics["LineItemsLinkedBySku"] = linkedBySkuTotal;
        result.SummaryMetrics["LineItemsLinkedByTitle"] = linkedByTitleTotal;
        result.SummaryMetrics["LineItemsHistoricalUnlinked"] = unlinkedHistoricalTotal;
        result.SummaryMetrics["AutoCreatedCustomers"] = autoCreatedCustomersTotal;
        result.SummaryMetrics["FxDriftOrdersReconciled"] = fxDriftOrdersTotal;
        result.SummaryMetrics["HistoricalFxOrdersPreserved"] = historicalFxOrdersTotal;
        result.SummaryMetrics["OrdersStatusSynced"] = ordersStatusSyncedTotal;
        result.SummaryMetrics["ShipmentsCreatedOnSync"] = shipmentsCreatedOnSyncTotal;

        logger.LogInformation("Order import run {RunId}: created {Created}, updated {Updated}, skipped {Skipped}, SKU-linked {SkuLinked}, Title-linked {TitleLinked}",
            context.Run.Id, result.ItemsCreated, result.ItemsUpdated, result.ItemsSkipped, linkedBySkuTotal, linkedByTitleTotal);

        return result;
    }

    internal int ExportBatchSize { get; set; } = 500;

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var rows = new List<Dictionary<string, string?>>();
        var itemCount = 0;

        await foreach (var inv in StreamInvoicesForExportAsync(cancellationToken))
        {
            itemCount++;
            foreach (var row in MapInvoiceExportRows(inv))
            {
                rows.Add(row);
            }
        }

        return (itemCount, headers, rows);
    }

    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var itemCounter = new int[1];

        var rowCount = await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            StreamExportRowsAsync(itemCounter, cancellationToken),
            sanitizeFormulas: true,
            cancellationToken);

        return (itemCounter[0], rowCount);
    }

    internal static string[] BuildExportHeaders() =>
    [
        "Name", "Email", "Created at", "Financial Status", "Fulfillment Status", "Cancelled at",
        "Currency", "Exchange Rate", "Shop Currency", "Shop Total",
        "Subtotal", "Shipping", "Taxes", "Total", "Discount Amount", "Refunded Amount",
        "Payment Method", "Shipping Method", "Tracking Number", "Tracking Company", "Tracking URL",
        "Merchello:FulfillmentsJson",
        "Lineitem quantity", "Lineitem name", "Lineitem price", "Lineitem sku",
        "Billing Name", "Billing Address1", "Billing City", "Billing Province", "Billing Country", "Billing Zip",
        "Shipping Name", "Shipping Address1", "Shipping City", "Shipping Province", "Shipping Country", "Shipping Zip",
        "Source"
    ];

    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> StreamExportRowsAsync(
        int[] itemCounter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await foreach (var inv in StreamInvoicesForExportAsync(cancellationToken))
        {
            itemCounter[0]++;
            foreach (var row in MapInvoiceExportRows(inv))
            {
                yield return row;
            }
        }
    }

    private async IAsyncEnumerable<Invoice> StreamInvoicesForExportAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var batchSize = Math.Max(1, ExportBatchSize);
        Guid? lastId = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<Invoice> batch;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                batch = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = db.Invoices
                        .AsNoTracking()
                        .ApplyStoreScope(storeContext, i => i.StoreId)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders!)
                            .ThenInclude(o => o.Shipments)
                        .Include(i => i.Payments)
                        .AsSplitQuery();

                    if (lastId.HasValue)
                    {
                        var cursor = lastId.Value;
                        query = query.Where(i => i.Id.CompareTo(cursor) > 0);
                    }

                    return await query
                        .OrderBy(i => i.Id)
                        .Take(batchSize)
                        .ToListAsync(cancellationToken);
                });
                scope.Complete();
            }

            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var inv in batch)
            {
                yield return inv;
            }

            lastId = batch[^1].Id;
            if (batch.Count < batchSize)
            {
                yield break;
            }
        }
    }

    internal static IEnumerable<Dictionary<string, string?>> MapInvoiceExportRows(Invoice inv)
    {
        var primaryOrder = inv.Orders?.FirstOrDefault();
        var productLines = inv.Orders?
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
            .ToList() ?? [];

        var paidTotal = inv.Payments?.Where(p => p.PaymentSuccess && p.Amount > 0).Sum(p => p.Amount) ?? 0m;
        var refundedTotal = inv.Payments?.Where(p => p.PaymentSuccess && p.Amount < 0).Sum(p => Math.Abs(p.Amount)) ?? 0m;
        var financialStatus = refundedTotal >= inv.Total && inv.Total > 0 ? "refunded"
            : refundedTotal > 0 ? "partially_refunded"
            : paidTotal >= inv.Total ? "paid"
            : paidTotal > 0 ? "partially_paid"
            : "pending";

        var fulfillmentStatus = primaryOrder?.Status switch
        {
            OrderStatus.Completed or OrderStatus.Shipped => "fulfilled",
            OrderStatus.PartiallyShipped => "partial",
            _ => "unfulfilled"
        };

        var allShipments = inv.Orders?.SelectMany(o => o.Shipments ?? []).ToList() ?? [];
        var firstShipment = allShipments.FirstOrDefault();
        var firstPayment = inv.Payments?.FirstOrDefault(p => p.PaymentSuccess && p.Amount > 0);
        var shippingTotal = inv.Orders?.Sum(o => o.ShippingCost) ?? 0m;
        string? exportedFulfillmentsJson = null;
        if (allShipments.Count > 0)
        {
            var exportedEntries = allShipments.Select(s => new DataSyncFulfillmentEntry
            {
                ExternalId = s.ExtendedData.TryGetValue(ExternalFulfillmentIdExtendedDataKey, out var extIdObj)
                    ? extIdObj.UnwrapJsonElement()?.ToString()
                    : null,
                FulfilledAtUtc = s.ShippedDate ?? s.DateCreated,
                DeliveredAtUtc = s.ActualDeliveryDate,
                Status = s.Status.ToString(),
                TrackingNumber = s.TrackingNumber,
                TrackingCompany = s.Carrier,
                TrackingUrl = s.TrackingUrl,
                Items = (s.LineItems ?? [])
                    .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
                    .Select(li => new DataSyncFulfillmentLineItem
                    {
                        Sku = li.Sku,
                        Name = li.Name,
                        Quantity = Math.Max(1, li.Quantity)
                    })
                    .ToList()
            }).ToList();
            exportedFulfillmentsJson = JsonSerializer.Serialize(exportedEntries, ExportFulfillmentsJsonOptions);
        }

        var rowCount = Math.Max(1, productLines.Count);

        for (var i = 0; i < rowCount; i++)
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Name"] = inv.InvoiceNumber
            };

            if (i == 0)
            {
                row["Email"] = inv.BillingAddress?.Email;
                row["Created at"] = inv.DateCreated.ToString("O", CultureInfo.InvariantCulture);
                row["Financial Status"] = financialStatus;
                row["Fulfillment Status"] = fulfillmentStatus;
                row["Cancelled at"] = inv.DateCancelled?.ToString("O", CultureInfo.InvariantCulture);
                row["Currency"] = inv.CurrencyCode;
                row["Exchange Rate"] = inv.PricingExchangeRate?.ToString("0.########", CultureInfo.InvariantCulture);
                row["Shop Currency"] = inv.StoreCurrencyCode;
                row["Shop Total"] = inv.TotalInStoreCurrency?.ToString("0.00", CultureInfo.InvariantCulture);
                row["Subtotal"] = inv.AdjustedSubTotal.ToString("0.00", CultureInfo.InvariantCulture);
                row["Shipping"] = shippingTotal.ToString("0.00", CultureInfo.InvariantCulture);
                row["Taxes"] = inv.Tax.ToString("0.00", CultureInfo.InvariantCulture);
                row["Total"] = inv.Total.ToString("0.00", CultureInfo.InvariantCulture);
                row["Discount Amount"] = inv.Discount.ToString("0.00", CultureInfo.InvariantCulture);
                row["Refunded Amount"] = refundedTotal.ToString("0.00", CultureInfo.InvariantCulture);
                row["Payment Method"] = firstPayment?.PaymentMethod;
                row["Shipping Method"] = primaryOrder?.ShippingServiceName;
                row["Tracking Number"] = firstShipment?.TrackingNumber;
                row["Tracking Company"] = firstShipment?.Carrier;
                row["Tracking URL"] = firstShipment?.TrackingUrl;
                row["Merchello:FulfillmentsJson"] = exportedFulfillmentsJson;
                row["Billing Name"] = inv.BillingAddress?.Name;
                row["Billing Address1"] = inv.BillingAddress?.AddressOne;
                row["Billing City"] = inv.BillingAddress?.TownCity;
                row["Billing Province"] = inv.BillingAddress?.CountyState?.RegionCode ?? inv.BillingAddress?.CountyState?.Name;
                row["Billing Country"] = inv.BillingAddress?.CountryCode;
                row["Billing Zip"] = inv.BillingAddress?.PostalCode;
                row["Shipping Name"] = inv.ShippingAddress?.Name;
                row["Shipping Address1"] = inv.ShippingAddress?.AddressOne;
                row["Shipping City"] = inv.ShippingAddress?.TownCity;
                row["Shipping Province"] = inv.ShippingAddress?.CountyState?.RegionCode ?? inv.ShippingAddress?.CountyState?.Name;
                row["Shipping Country"] = inv.ShippingAddress?.CountryCode;
                row["Shipping Zip"] = inv.ShippingAddress?.PostalCode;
                row["Source"] = inv.Channel;
            }

            if (i < productLines.Count)
            {
                var li = productLines[i];
                row["Lineitem quantity"] = li.Quantity.ToString(CultureInfo.InvariantCulture);
                row["Lineitem name"] = li.Name;
                row["Lineitem price"] = li.Amount.ToString("0.00", CultureInfo.InvariantCulture);
                row["Lineitem sku"] = li.Sku;
            }

            yield return row;
        }
    }

    private List<Payment> BuildHistoricalPayments(
        Invoice invoice,
        DataSyncMappedRow primary,
        string financialStatus,
        decimal total,
        decimal refundedAmount,
        decimal outstandingBalance,
        string currencyCode,
        string storeCurrency,
        decimal? fxRate,
        DateTime paidAtUtc,
        DataSyncPaymentReconciliationMode mode)
    {
        var list = new List<Payment>();
        var (paymentAmount, effectiveRefund, isPartial) = OrderDataSyncResyncHelper.CalculateDesiredPaymentAmounts(
            financialStatus,
            total,
            refundedAmount,
            outstandingBalance,
            mode);

        if (paymentAmount <= 0m)
        {
            return list;
        }

        var method = DataSyncHelpers.Truncate(primary.Get("PaymentMethod") ?? "Imported Payment", 350);
        var rawRef = primary.Get("PaymentReferences") ?? primary.Get("PaymentReference") ?? primary.Get("PaymentId");
        var paymentTxId = DataSyncHelpers.Truncate($"IMPORT:{invoice.InvoiceNumber}:PAY:1", 350)!;
        var description = string.IsNullOrWhiteSpace(rawRef)
            ? $"Imported payment ({method})"
            : DataSyncHelpers.Truncate($"Imported payment ({method}) Ref: {rawRef}", 1000);

        var payment = paymentFactory.CreatePayment(
            invoice.Id,
            paymentAmount,
            currencyCode,
            storeCurrency,
            fxRate,
            providerAlias: "imported",
            transactionId: paymentTxId,
            description: description,
            methodDisplayName: method);
        payment.DateCreated = paidAtUtc;
        list.Add(payment);

        if (effectiveRefund > 0m)
        {
            var refundTxId = DataSyncHelpers.Truncate($"IMPORT:{invoice.InvoiceNumber}:REF:1", 350)!;
            var refund = paymentFactory.CreateRefund(
                payment,
                effectiveRefund,
                reason: "Imported historical refund",
                transactionId: refundTxId,
                currencyCode: currencyCode,
                storeCurrencyCode: storeCurrency,
                pricingExchangeRate: fxRate,
                isPartialRefund: isPartial);
            refund.DateCreated = paidAtUtc;
            list.Add(refund);
        }

        return list;
    }

    private bool TrySyncExistingImportedInvoice(
        MerchelloDbContext db,
        Invoice existingInvoice,
        IReadOnlyList<DataSyncMappedRow> rows,
        Guid runId,
        DataSyncImportOptionsDto opts,
        out int createdShipmentCount)
    {
        createdShipmentCount = 0;
        var changed = false;
        var primary = rows[0];

        var financialStatus = (primary.Get("FinancialStatus") ?? "pending").Trim().ToLowerInvariant();
        var fulfillmentStatus = (primary.Get("FulfillmentStatus") ?? "unfulfilled").Trim().ToLowerInvariant();
        var paidAtUtc = primary.GetDateTimeUtc("PaidAt");
        var fulfilledAtUtc = primary.GetDateTimeUtc("FulfilledAt");
        var cancelledAtUtc = primary.GetDateTimeUtc("CancelledAt");
        var refundedAmount = Math.Max(0m, primary.GetDecimal("RefundedAmount") ?? 0m);
        var isCancelled = cancelledAtUtc.HasValue;

        var orders = existingInvoice.Orders?.ToList() ?? [];
        var primaryOrder = orders.FirstOrDefault();

        // 1. Cancellation sync (forward-only; never un-cancels an already cancelled invoice)
        if (isCancelled && !existingInvoice.IsCancelled)
        {
            var cancelDate = cancelledAtUtc ?? DateTime.UtcNow;
            existingInvoice.IsCancelled = true;
            existingInvoice.DateCancelled = cancelDate;
            if (string.IsNullOrWhiteSpace(existingInvoice.CancellationReason))
            {
                existingInvoice.CancellationReason = "Cancelled in source store";
            }

            foreach (var order in orders)
            {
                if (order.Status != OrderStatus.Cancelled)
                {
                    OrderHoldState.SetStatus(order, OrderStatus.Cancelled);
                    order.CustomOrderStatusId = null;
                    order.CustomOrderStatus = null;
                    order.CancelledDate ??= cancelDate;
                    order.CancellationReason ??= "Cancelled in source store";
                    order.DateUpdated = cancelDate;
                }
            }

            changed = true;
        }

        // 2. Forward-only core OrderStatus sync (preserves CustomOrderStatusId if core status does not advance)
        var targetStatus = OrderDataSyncResyncHelper.ResolveOrderStatus(financialStatus, fulfillmentStatus, isCancelled);
        if (primaryOrder != null && OrderDataSyncResyncHelper.ShouldAdvanceOrderStatus(primaryOrder.Status, targetStatus))
        {
            var transitionDate = targetStatus switch
            {
                OrderStatus.Cancelled => cancelledAtUtc ?? DateTime.UtcNow,
                OrderStatus.Completed or OrderStatus.PartiallyShipped => fulfilledAtUtc ?? DateTime.UtcNow,
                _ => paidAtUtc ?? DateTime.UtcNow
            };

            OrderHoldState.SetStatus(primaryOrder, targetStatus);
            primaryOrder.CustomOrderStatusId = null;
            primaryOrder.CustomOrderStatus = null;
            primaryOrder.DateUpdated = transitionDate;

            if (targetStatus == OrderStatus.Completed)
            {
                primaryOrder.ShippedDate ??= transitionDate;
                primaryOrder.CompletedDate ??= transitionDate;
            }
            else if (targetStatus == OrderStatus.PartiallyShipped)
            {
                primaryOrder.ShippedDate ??= transitionDate;
            }
            else if (targetStatus == OrderStatus.Cancelled)
            {
                primaryOrder.CancelledDate ??= transitionDate;
                primaryOrder.CancellationReason ??= "Cancelled in source store";
            }

            changed = true;
        }

        // 3. Shipment creation, multi-fulfillment addition, delivery upgrade, and tracking backfill/update
        if (primaryOrder != null && !isCancelled && !existingInvoice.IsCancelled)
        {
            var incomingFulfillments = OrderDataSyncResyncHelper.ExtractIncomingFulfillments(rows);
            var incomingTrackingNumber = DataSyncHelpers.Truncate(primary.Get("TrackingNumber"), 200);
            var incomingTrackingUrl = DataSyncHelpers.Truncate(primary.Get("TrackingUrl"), 1000);
            var incomingCarrier = DataSyncHelpers.Truncate(primary.Get("TrackingCompany"), 100);
            var shipDate = fulfilledAtUtc ?? DateTime.UtcNow;

            var existingShipments = primaryOrder.Shipments?.ToList() ?? [];
            if (existingShipments.Count == 0)
            {
                if (targetStatus is OrderStatus.Completed or OrderStatus.PartiallyShipped || incomingFulfillments.Count > 0)
                {
                    var effectiveStatus = targetStatus == OrderStatus.Completed || primaryOrder.Status == OrderStatus.Completed
                        ? OrderStatus.Completed
                        : OrderStatus.PartiallyShipped;
                    var newShipments = BuildImportedShipments(
                        primaryOrder,
                        primaryOrder.WarehouseId,
                        existingInvoice.ShippingAddress,
                        primaryOrder.LineItems?.ToList() ?? [],
                        incomingFulfillments,
                        effectiveStatus,
                        fulfilledAtUtc,
                        shipDate);

                    primaryOrder.Shipments ??= [];
                    foreach (var shipment in newShipments)
                    {
                        db.Shipments.Add(shipment);
                        primaryOrder.Shipments.Add(shipment);
                        createdShipmentCount++;
                    }

                    if (newShipments.Count > 0)
                    {
                        changed = true;
                    }
                }
            }
            else if (incomingFulfillments.Count > 1)
            {
                var matchedExistingIds = new HashSet<Guid>();
                var matchedShipmentByEntryIndex = new Dictionary<int, Shipment>();
                var remainingQtyByLineItem = BuildRemainingLineItemQuantities(primaryOrder.LineItems?.ToList() ?? [], existingShipments);
                primaryOrder.Shipments ??= [];

                // Pass 1: Match strictly by ExternalId, then by exact TrackingNumber so later entries cannot be hijacked by untracked fallbacks
                for (var i = 0; i < incomingFulfillments.Count; i++)
                {
                    var entry = incomingFulfillments[i];
                    Shipment? matched = null;
                    if (!string.IsNullOrWhiteSpace(entry.ExternalId))
                    {
                        var extId = entry.ExternalId.Trim();
                        matched = existingShipments.FirstOrDefault(s =>
                            !matchedExistingIds.Contains(s.Id) &&
                            s.ExtendedData.TryGetValue(ExternalFulfillmentIdExtendedDataKey, out var storedIdObj) &&
                            string.Equals(storedIdObj.UnwrapJsonElement()?.ToString()?.Trim(), extId, StringComparison.OrdinalIgnoreCase));
                    }

                    if (matched == null && !string.IsNullOrWhiteSpace(entry.TrackingNumber))
                    {
                        matched = existingShipments.FirstOrDefault(s =>
                            !matchedExistingIds.Contains(s.Id) &&
                            string.Equals(s.TrackingNumber?.Trim(), entry.TrackingNumber.Trim(), StringComparison.OrdinalIgnoreCase));
                    }

                    if (matched != null)
                    {
                        matchedExistingIds.Add(matched.Id);
                        matchedShipmentByEntryIndex[i] = matched;
                    }
                }

                // Pass 2: Untracked fallback ONLY when the existing shipment has no conflicting ExternalFulfillmentId
                for (var i = 0; i < incomingFulfillments.Count; i++)
                {
                    if (matchedShipmentByEntryIndex.ContainsKey(i))
                    {
                        continue;
                    }

                    var entry = incomingFulfillments[i];
                    var entryExtId = entry.ExternalId?.Trim();
                    var fallback = existingShipments.FirstOrDefault(s =>
                    {
                        if (matchedExistingIds.Contains(s.Id) || !string.IsNullOrWhiteSpace(s.TrackingNumber))
                        {
                            return false;
                        }

                        string? storedExtId = null;
                        if (s.ExtendedData.TryGetValue(ExternalFulfillmentIdExtendedDataKey, out var storedIdObj))
                        {
                            storedExtId = storedIdObj.UnwrapJsonElement()?.ToString()?.Trim();
                        }

                        return string.IsNullOrWhiteSpace(storedExtId) ||
                               (!string.IsNullOrWhiteSpace(entryExtId) &&
                                string.Equals(storedExtId, entryExtId, StringComparison.OrdinalIgnoreCase));
                    });

                    if (fallback != null)
                    {
                        matchedExistingIds.Add(fallback.Id);
                        matchedShipmentByEntryIndex[i] = fallback;
                    }
                }

                for (var i = 0; i < incomingFulfillments.Count; i++)
                {
                    var entry = incomingFulfillments[i];
                    if (matchedShipmentByEntryIndex.TryGetValue(i, out var matched))
                    {
                        var shipmentModified = false;
                        if (!string.IsNullOrWhiteSpace(entry.ExternalId) &&
                            !matched.ExtendedData.ContainsKey(ExternalFulfillmentIdExtendedDataKey))
                        {
                            matched.ExtendedData = new Dictionary<string, object>(matched.ExtendedData, StringComparer.OrdinalIgnoreCase)
                            {
                                [ExternalFulfillmentIdExtendedDataKey] = entry.ExternalId.Trim()
                            };
                            shipmentModified = true;
                        }
                        var isEntryDelivered = targetStatus == OrderStatus.Completed ||
                                               entry.DeliveredAtUtc.HasValue ||
                                               IsDeliveredFulfillmentStatus(entry.Status);

                        if (isEntryDelivered && matched.Status != ShipmentStatus.Delivered)
                        {
                            matched.Status = ShipmentStatus.Delivered;
                            matched.ShippedDate ??= entry.FulfilledAtUtc ?? shipDate;
                            matched.ActualDeliveryDate ??= entry.DeliveredAtUtc ?? entry.FulfilledAtUtc ?? shipDate;
                            shipmentModified = true;
                        }

                        if (OrderDataSyncResyncHelper.ShouldUpdateTrackingField(matched.TrackingNumber, entry.TrackingNumber, opts.UpdateMode))
                        {
                            matched.TrackingNumber = entry.TrackingNumber;
                            shipmentModified = true;
                        }

                        if (OrderDataSyncResyncHelper.ShouldUpdateTrackingField(matched.TrackingUrl, entry.TrackingUrl, opts.UpdateMode))
                        {
                            matched.TrackingUrl = entry.TrackingUrl;
                            shipmentModified = true;
                        }

                        if (OrderDataSyncResyncHelper.ShouldUpdateTrackingField(matched.Carrier, entry.TrackingCompany, opts.UpdateMode))
                        {
                            matched.Carrier = entry.TrackingCompany;
                            shipmentModified = true;
                        }

                        if (shipmentModified)
                        {
                            matched.RowVersion = Guid.NewGuid().ToByteArray();
                            changed = true;
                        }
                    }
                    else
                    {
                        var newShipment = CreateShipmentFromFulfillmentEntry(
                            primaryOrder,
                            primaryOrder.WarehouseId,
                            existingInvoice.ShippingAddress,
                            primaryOrder.LineItems?.ToList() ?? [],
                            remainingQtyByLineItem,
                            entry,
                            attachRemainingIfUnmapped: false,
                            targetStatus,
                            fulfilledAtUtc,
                            shipDate);
                        db.Shipments.Add(newShipment);
                        primaryOrder.Shipments.Add(newShipment);
                        createdShipmentCount++;
                        changed = true;
                    }
                }

                if (targetStatus == OrderStatus.Completed)
                {
                    foreach (var s in existingShipments.Where(s => s.Status != ShipmentStatus.Delivered))
                    {
                        s.Status = ShipmentStatus.Delivered;
                        s.ShippedDate ??= shipDate;
                        s.ActualDeliveryDate ??= shipDate;
                        s.RowVersion = Guid.NewGuid().ToByteArray();
                        changed = true;
                    }
                }
            }
            else
            {
                var primaryShipment = existingShipments[0];
                var singleEntry = incomingFulfillments.FirstOrDefault();
                var effTrackNum = singleEntry?.TrackingNumber ?? incomingTrackingNumber;
                var effTrackUrl = singleEntry?.TrackingUrl ?? incomingTrackingUrl;
                var effCarrier = singleEntry?.TrackingCompany ?? incomingCarrier;
                var shipmentModified = false;

                if (!string.IsNullOrWhiteSpace(singleEntry?.ExternalId) &&
                    !primaryShipment.ExtendedData.ContainsKey(ExternalFulfillmentIdExtendedDataKey))
                {
                    primaryShipment.ExtendedData = new Dictionary<string, object>(primaryShipment.ExtendedData, StringComparer.OrdinalIgnoreCase)
                    {
                        [ExternalFulfillmentIdExtendedDataKey] = singleEntry.ExternalId.Trim()
                    };
                    shipmentModified = true;
                }

                var isSingleDelivered = targetStatus == OrderStatus.Completed ||
                                        singleEntry?.DeliveredAtUtc.HasValue == true ||
                                        IsDeliveredFulfillmentStatus(singleEntry?.Status);

                if (isSingleDelivered && primaryShipment.Status != ShipmentStatus.Delivered)
                {
                    primaryShipment.Status = ShipmentStatus.Delivered;
                    primaryShipment.ShippedDate ??= singleEntry?.FulfilledAtUtc ?? shipDate;
                    primaryShipment.ActualDeliveryDate ??= singleEntry?.DeliveredAtUtc ?? singleEntry?.FulfilledAtUtc ?? shipDate;
                    shipmentModified = true;
                }

                if (OrderDataSyncResyncHelper.ShouldUpdateTrackingField(primaryShipment.TrackingNumber, effTrackNum, opts.UpdateMode))
                {
                    primaryShipment.TrackingNumber = effTrackNum;
                    shipmentModified = true;
                }

                if (OrderDataSyncResyncHelper.ShouldUpdateTrackingField(primaryShipment.TrackingUrl, effTrackUrl, opts.UpdateMode))
                {
                    primaryShipment.TrackingUrl = effTrackUrl;
                    shipmentModified = true;
                }

                if (OrderDataSyncResyncHelper.ShouldUpdateTrackingField(primaryShipment.Carrier, effCarrier, opts.UpdateMode))
                {
                    primaryShipment.Carrier = effCarrier;
                    shipmentModified = true;
                }

                if (shipmentModified)
                {
                    primaryShipment.RowVersion = Guid.NewGuid().ToByteArray();
                    changed = true;
                }

                if (targetStatus == OrderStatus.Completed)
                {
                    foreach (var extraShipment in existingShipments.Skip(1).Where(s => s.Status != ShipmentStatus.Delivered))
                    {
                        extraShipment.Status = ShipmentStatus.Delivered;
                        extraShipment.ShippedDate ??= shipDate;
                        extraShipment.ActualDeliveryDate ??= shipDate;
                        extraShipment.RowVersion = Guid.NewGuid().ToByteArray();
                        changed = true;
                    }
                }
            }
        }

        // 4. Payment capture & refund delta reconciliation (reuses invoice's locked currency & FX rate)
        existingInvoice.Payments ??= [];
        var existingPaid = existingInvoice.Payments
            .Where(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment)
            .Sum(p => p.Amount);
        var (desiredPaid, desiredRefund, _) = OrderDataSyncResyncHelper.CalculateDesiredPaymentAmounts(
            financialStatus,
            existingInvoice.Total,
            refundedAmount,
            OrderDataSyncResyncHelper.ReadOutstandingBalance(primary, financialStatus, existingInvoice.Total, existingPaid),
            opts.PaymentReconciliationMode);

        if (desiredPaid > existingPaid + OrderDataSyncResyncHelper.ReconciliationEpsilon)
        {
            var payDelta = currencyService.Round(desiredPaid - existingPaid, existingInvoice.CurrencyCode);
            if (payDelta > 0m)
            {
                var method = DataSyncHelpers.Truncate(primary.Get("PaymentMethod") ?? "Imported Payment", 350);
                var rawRef = primary.Get("PaymentReferences") ?? primary.Get("PaymentReference") ?? primary.Get("PaymentId");
                var txId = NextImportTransactionId(existingInvoice.Payments, $"IMPORT:{existingInvoice.InvoiceNumber}:PAY:");
                var description = string.IsNullOrWhiteSpace(rawRef)
                    ? $"Imported payment synced ({method})"
                    : DataSyncHelpers.Truncate($"Imported payment synced ({method}) Ref: {rawRef}", 1000);

                var payment = paymentFactory.CreatePayment(
                    existingInvoice.Id,
                    payDelta,
                    existingInvoice.CurrencyCode,
                    existingInvoice.StoreCurrencyCode,
                    existingInvoice.PricingExchangeRate,
                    providerAlias: "imported",
                    transactionId: txId,
                    description: description,
                    methodDisplayName: method);
                payment.DateCreated = paidAtUtc ?? DateTime.UtcNow;

                db.Payments.Add(payment);
                existingInvoice.Payments.Add(payment);
                existingPaid += payDelta;
                changed = true;
            }
        }

        var existingRefunded = existingInvoice.Payments
            .Where(p => p.PaymentSuccess && p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund)
            .Sum(p => Math.Abs(p.Amount));

        var parentPayment = existingInvoice.Payments
            .FirstOrDefault(p => p.PaymentSuccess && p.PaymentType == PaymentType.Payment);

        if (parentPayment != null && desiredRefund > existingRefunded + OrderDataSyncResyncHelper.ReconciliationEpsilon)
        {
            var maxAdditionalRefund = Math.Max(0m, existingPaid - existingRefunded);
            var refundDelta = currencyService.Round(
                Math.Min(desiredRefund - existingRefunded, maxAdditionalRefund),
                existingInvoice.CurrencyCode);

            if (refundDelta > 0m)
            {
                var isPartial = (existingRefunded + refundDelta) < (existingPaid - OrderDataSyncResyncHelper.ReconciliationEpsilon);
                var refundTxId = NextImportTransactionId(existingInvoice.Payments, $"IMPORT:{existingInvoice.InvoiceNumber}:REF:");

                var refund = paymentFactory.CreateRefund(
                    parentPayment,
                    refundDelta,
                    reason: "Imported historical refund (synced)",
                    transactionId: refundTxId,
                    currencyCode: existingInvoice.CurrencyCode,
                    storeCurrencyCode: existingInvoice.StoreCurrencyCode,
                    pricingExchangeRate: existingInvoice.PricingExchangeRate,
                    isPartialRefund: isPartial);
                refund.DateCreated = cancelledAtUtc ?? DateTime.UtcNow;

                db.Payments.Add(refund);
                existingInvoice.Payments.Add(refund);
                changed = true;
            }
        }

        if (changed)
        {
            var updatedExtended = new Dictionary<string, object>(existingInvoice.ExtendedData, StringComparer.OrdinalIgnoreCase)
            {
                ["Shopify:FinancialStatus"] = financialStatus,
                ["Shopify:FulfillmentStatus"] = fulfillmentStatus,
                ["DataSync:LastSyncRunId"] = runId.ToString()
            };
            existingInvoice.ExtendedData = updatedExtended;
            existingInvoice.DateUpdated = DateTime.UtcNow;
        }

        return changed;
    }

    private static string NextImportTransactionId(ICollection<Payment> existingPayments, string prefix)
    {
        var usedIds = existingPayments
            .Where(p => !string.IsNullOrWhiteSpace(p.TransactionId))
            .Select(p => p.TransactionId!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        for (var i = 1; i < 1000; i++)
        {
            var candidate = DataSyncHelpers.Truncate($"{prefix}{i}", 350)!;
            if (!usedIds.Contains(candidate))
            {
                return candidate;
            }
        }

        return DataSyncHelpers.Truncate($"{prefix}{Guid.NewGuid():N}", 350)!;
    }

    private decimal? ConvertToStoreCurrency(decimal amount, decimal? pricingExchangeRate, string storeCurrencyCode)
    {
        if (!pricingExchangeRate.HasValue || pricingExchangeRate.Value <= 0m)
        {
            return null;
        }

        return currencyService.Round(amount * pricingExchangeRate.Value, storeCurrencyCode);
    }

    internal static (decimal? Rate, string? Source, decimal? ExactStoreTotal, bool UsedHistorical) ResolveOrderExchangeRate(
        string orderCurrencyCode,
        string storeCurrencyCode,
        decimal? explicitExchangeRate,
        string? sourceStoreCurrency,
        decimal? sourceStoreTotal,
        decimal orderTotal,
        IReadOnlyDictionary<string, (decimal? Rate, string? Source)> liveRateCache)
    {
        if (string.Equals(orderCurrencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return (1m, "store-currency", null, false);
        }

        var sourceMatchesStoreCurrency = string.IsNullOrWhiteSpace(sourceStoreCurrency) ||
                                         string.Equals(sourceStoreCurrency, storeCurrencyCode, StringComparison.OrdinalIgnoreCase);

        if (sourceMatchesStoreCurrency)
        {
            if (explicitExchangeRate is > 0m)
            {
                return (explicitExchangeRate.Value, "historical-import", sourceStoreTotal is > 0m ? sourceStoreTotal : null, true);
            }

            if (sourceStoreTotal is > 0m && orderTotal > 0m)
            {
                var derivedRate = Math.Round(sourceStoreTotal.Value / orderTotal, 8, MidpointRounding.AwayFromZero);
                if (derivedRate > 0m)
                {
                    return (derivedRate, "historical-import", sourceStoreTotal.Value, true);
                }
            }
        }
        else if (!string.IsNullOrWhiteSpace(sourceStoreCurrency) &&
                 liveRateCache.TryGetValue(sourceStoreCurrency, out var crossQuote) &&
                 crossQuote.Rate is > 0m)
        {
            decimal? historicalToSourceShop = explicitExchangeRate is > 0m
                ? explicitExchangeRate.Value
                : (sourceStoreTotal is > 0m && orderTotal > 0m
                    ? Math.Round(sourceStoreTotal.Value / orderTotal, 8, MidpointRounding.AwayFromZero)
                    : null);

            if (historicalToSourceShop is > 0m)
            {
                var crossRate = Math.Round(historicalToSourceShop.Value * crossQuote.Rate.Value, 8, MidpointRounding.AwayFromZero);
                if (crossRate > 0m)
                {
                    return (crossRate, "historical-import-cross-rate", null, true);
                }
            }
        }

        var (cachedRate, cachedSource) = liveRateCache.GetValueOrDefault(orderCurrencyCode, (null, null));
        return (cachedRate, cachedSource, null, false);
    }

    private List<Shipment> BuildImportedShipments(
        Order order,
        Guid warehouseId,
        Address shippingAddress,
        List<LineItem> orderLineItems,
        List<DataSyncFulfillmentEntry> incomingFulfillments,
        OrderStatus orderStatus,
        DateTime? orderFulfilledAtUtc,
        DateTime fallbackDateUtc)
    {
        if (incomingFulfillments.Count == 0)
        {
            var shippedItems = orderLineItems
                .Where(li => li.LineItemType == LineItemType.Product)
                .Select(li => LineItemFactory.CreateShipmentTrackingLineItem(li, li.Quantity))
                .ToList();

            var shipment = shipmentFactory.Create(
                order,
                warehouseId,
                shippingAddress,
                shippedItems,
                trackingNumber: null,
                trackingUrl: null,
                carrier: null);

            var shipDate = orderFulfilledAtUtc ?? fallbackDateUtc;
            shipment.DateCreated = shipDate;
            shipment.ShippedDate = shipDate;
            shipment.Status = orderStatus == OrderStatus.Completed ? ShipmentStatus.Delivered : ShipmentStatus.Shipped;
            if (orderStatus == OrderStatus.Completed)
            {
                shipment.ActualDeliveryDate = shipDate;
            }

            return [shipment];
        }

        var remainingQtyByLineItem = BuildRemainingLineItemQuantities(orderLineItems, existingShipments: []);
        var anyEntryHasItems = incomingFulfillments.Any(f => f.Items.Count > 0);
        var shipments = new List<Shipment>(incomingFulfillments.Count);

        for (var i = 0; i < incomingFulfillments.Count; i++)
        {
            var entry = incomingFulfillments[i];
            // When no per-fulfillment item breakdown was supplied, attach product items to the first shipment only so
            // multi-parcel tracking does not duplicate shipped line item quantities.
            var attachRemaining = !anyEntryHasItems && i == 0;
            var shipment = CreateShipmentFromFulfillmentEntry(
                order,
                warehouseId,
                shippingAddress,
                orderLineItems,
                remainingQtyByLineItem,
                entry,
                attachRemainingIfUnmapped: attachRemaining || incomingFulfillments.Count == 1,
                orderStatus,
                orderFulfilledAtUtc,
                fallbackDateUtc);
            shipments.Add(shipment);
        }

        return shipments;
    }

    private Shipment CreateShipmentFromFulfillmentEntry(
        Order order,
        Guid warehouseId,
        Address shippingAddress,
        List<LineItem> orderLineItems,
        Dictionary<Guid, int> remainingQtyByLineItem,
        DataSyncFulfillmentEntry entry,
        bool attachRemainingIfUnmapped,
        OrderStatus orderStatus,
        DateTime? orderFulfilledAtUtc,
        DateTime fallbackDateUtc)
    {
        var productLines = orderLineItems.Where(li => li.LineItemType == LineItemType.Product).ToList();
        var trackingLineItems = new List<LineItem>();

        foreach (var itemRef in entry.Items)
        {
            var requestedQty = Math.Max(1, itemRef.Quantity);
            var matchedLine = MatchLineItemForFulfillment(productLines, remainingQtyByLineItem, itemRef);
            if (matchedLine == null)
            {
                continue;
            }

            var available = remainingQtyByLineItem.GetValueOrDefault(matchedLine.Id);
            if (available <= 0)
            {
                continue;
            }

            var alloc = Math.Min(available, requestedQty);
            remainingQtyByLineItem[matchedLine.Id] = available - alloc;
            trackingLineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(matchedLine, alloc));
        }

        if (trackingLineItems.Count == 0 && attachRemainingIfUnmapped)
        {
            foreach (var li in productLines)
            {
                var available = remainingQtyByLineItem.GetValueOrDefault(li.Id);
                if (available > 0)
                {
                    remainingQtyByLineItem[li.Id] = 0;
                    trackingLineItems.Add(LineItemFactory.CreateShipmentTrackingLineItem(li, available));
                }
            }
        }

        var shipment = shipmentFactory.Create(
            order,
            warehouseId,
            shippingAddress,
            trackingLineItems,
            trackingNumber: entry.TrackingNumber,
            trackingUrl: entry.TrackingUrl,
            carrier: entry.TrackingCompany);

        var shipDate = entry.FulfilledAtUtc ?? orderFulfilledAtUtc ?? fallbackDateUtc;
        var isDelivered = entry.DeliveredAtUtc.HasValue ||
                          IsDeliveredFulfillmentStatus(entry.Status) ||
                          orderStatus == OrderStatus.Completed;
        shipment.DateCreated = shipDate;
        shipment.ShippedDate = shipDate;
        shipment.Status = isDelivered ? ShipmentStatus.Delivered : ShipmentStatus.Shipped;
        if (isDelivered)
        {
            shipment.ActualDeliveryDate = entry.DeliveredAtUtc ?? shipDate;
        }

        if (!string.IsNullOrWhiteSpace(entry.ExternalId))
        {
            shipment.ExtendedData[ExternalFulfillmentIdExtendedDataKey] = entry.ExternalId.Trim();
        }

        return shipment;
    }

    private static Dictionary<Guid, int> BuildRemainingLineItemQuantities(
        List<LineItem> orderLineItems,
        List<Shipment> existingShipments)
    {
        var remaining = orderLineItems
            .Where(li => li.LineItemType == LineItemType.Product)
            .ToDictionary(li => li.Id, li => li.Quantity);

        foreach (var shipment in existingShipments)
        {
            foreach (var shipped in shipment.LineItems ?? [])
            {
                if (shipped.Id != Guid.Empty && remaining.TryGetValue(shipped.Id, out var cur))
                {
                    remaining[shipped.Id] = Math.Max(0, cur - shipped.Quantity);
                }
            }
        }

        return remaining;
    }

    private static LineItem? MatchLineItemForFulfillment(
        List<LineItem> productLines,
        Dictionary<Guid, int> remainingQtyByLineItem,
        DataSyncFulfillmentLineItem itemRef)
    {
        if (!string.IsNullOrWhiteSpace(itemRef.Sku))
        {
            var bySku = productLines.FirstOrDefault(li =>
                remainingQtyByLineItem.GetValueOrDefault(li.Id) > 0 &&
                string.Equals(li.Sku?.Trim(), itemRef.Sku.Trim(), StringComparison.OrdinalIgnoreCase));
            if (bySku != null)
            {
                return bySku;
            }
        }

        if (!string.IsNullOrWhiteSpace(itemRef.Name))
        {
            var byName = productLines.FirstOrDefault(li =>
                remainingQtyByLineItem.GetValueOrDefault(li.Id) > 0 &&
                string.Equals(li.Name?.Trim(), itemRef.Name.Trim(), StringComparison.OrdinalIgnoreCase));
            if (byName != null)
            {
                return byName;
            }
        }

        return null;
    }

    private static bool IsDeliveredFulfillmentStatus(string? status) =>
        OrderDataSyncResyncHelper.IsDeliveredFulfillmentStatus(status);

    private Address BuildAddress(DataSyncMappedRow row, string prefix, string email) =>
        addressFactory.CreateAddress(
            name: DataSyncHelpers.Truncate(row.Get($"{prefix}Name"), 200),
            addressOne: DataSyncHelpers.Truncate(row.Get($"{prefix}Address1"), 500),
            addressTwo: DataSyncHelpers.Truncate(row.Get($"{prefix}Address2"), 500),
            townCity: DataSyncHelpers.Truncate(row.Get($"{prefix}City"), 200),
            postalCode: DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get($"{prefix}Zip")), 20),
            countryCode: DataSyncHelpers.Truncate(row.Get($"{prefix}Country"), 10),
            countyState: DataSyncHelpers.Truncate(row.Get($"{prefix}ProvinceName") ?? row.Get($"{prefix}Province"), 200),
            regionCode: DataSyncHelpers.Truncate(row.Get($"{prefix}Province"), 10),
            company: DataSyncHelpers.Truncate(row.Get($"{prefix}Company"), 200),
            phone: DataSyncHelpers.Truncate(CleanLeadingApostrophe(row.Get($"{prefix}Phone")), 50),
            email: email);

    private static bool HasAddressFields(DataSyncMappedRow row, string prefix) =>
        !string.IsNullOrWhiteSpace(row.Get($"{prefix}Address1")) ||
        !string.IsNullOrWhiteSpace(row.Get($"{prefix}City")) ||
        !string.IsNullOrWhiteSpace(row.Get($"{prefix}Country"));

    private static OrderStatus ResolveOrderStatus(string financialStatus, string fulfillmentStatus, bool isCancelled) =>
        OrderDataSyncResyncHelper.ResolveOrderStatus(financialStatus, fulfillmentStatus, isCancelled);

    private static Guid ResolveWarehouseId(
        string? locationName,
        DataSyncImportOptionsDto opts,
        Dictionary<string, Guid> warehousesByName,
        HashSet<Guid> allowedWarehouseIds,
        Guid fallbackWarehouseId)
    {
        if (!string.IsNullOrWhiteSpace(locationName))
        {
            if (opts.LocationWarehouseMap.TryGetValue(locationName, out var mappedId) &&
                allowedWarehouseIds.Contains(mappedId))
            {
                return mappedId;
            }

            if (warehousesByName.TryGetValue(locationName, out var exactId))
            {
                return exactId;
            }
        }

        return fallbackWarehouseId;
    }

    private Task<HashSet<Guid>?> ResolveAllowedProductRootIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

    private static bool TryMatchCatalogByTitle(
        string lineItemName,
        Dictionary<string, CatalogVariantInfo> lookup,
        out CatalogVariantInfo? match)
    {
        var fullKey = DataSyncHelpers.NormalizeCatalogLookupKey(lineItemName);
        if (!string.IsNullOrEmpty(fullKey) && lookup.TryGetValue(fullKey, out match))
        {
            return true;
        }

        var dashIdx = lineItemName.LastIndexOf(" - ", StringComparison.Ordinal);
        if (dashIdx > 0)
        {
            var titlePart = lineItemName[..dashIdx];
            var variantPart = lineItemName[(dashIdx + 3)..];
            var combined = DataSyncHelpers.NormalizeCatalogLookupKey($"{titlePart} {variantPart}");
            if (!string.IsNullOrEmpty(combined) && lookup.TryGetValue(combined, out match))
            {
                return true;
            }

            if (variantPart.Contains('/'))
            {
                var parts = variantPart.Split('/', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 2)
                {
                    var swapped = DataSyncHelpers.NormalizeCatalogLookupKey($"{titlePart} {parts[1]} {parts[0]}");
                    if (!string.IsNullOrEmpty(swapped) && lookup.TryGetValue(swapped, out match))
                    {
                        return true;
                    }
                }
            }
        }

        match = null;
        return false;
    }

    private static (string? FirstName, string? LastName) SplitName(string? fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName))
        {
            return (null, null);
        }

        var parts = fullName.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => (null, null),
            1 => (parts[0], null),
            _ => (parts[0], parts[1])
        };
    }

    private static string? CleanLeadingApostrophe(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length >= 2 && value[0] == '\''
            ? value[1..].Trim()
            : value;

    private sealed record CatalogVariantInfo(Guid ProductId, string? Sku, decimal CostOfGoods, Guid TaxGroupId);
}
