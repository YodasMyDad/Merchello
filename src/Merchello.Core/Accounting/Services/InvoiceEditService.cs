using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Services;
using Merchello.Core.Discounts.Models;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Discounts.Services;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Helpers;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Merchello.Core.Warehouses.Helpers;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

public partial class InvoiceEditService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IShippingService shippingService,
    IShippingProviderManager shippingProviderManager,
    IInventoryService inventoryService,
    ICurrencyService currencyService,
    ILineItemService lineItemService,
    ITaxService taxService,
    ITaxProviderManager taxProviderManager,
    IOrderGroupingStrategyResolver strategyResolver,
    LineItemFactory lineItemFactory,
    BasketFactory basketFactory,
    OrderFactory orderFactory,
    IOptions<MerchelloSettings> settings,
    ILogger<InvoiceEditService> logger,
    IDiscountEngine? discountEngine = null,
    IDiscountService? discountService = null,
    ITaxOrchestrationService? taxOrchestrationService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IProductService? productService = null,
    IPaymentService? paymentService = null,
    IMerchelloNotificationPublisher? notificationPublisher = null,
    IShippingCostResolver? shippingCostResolver = null,
    Merchello.Core.Warehouses.Services.Interfaces.IWarehouseService? warehouseService = null,
    IPriceResolutionService? priceResolutionService = null,
    IStoreContext? storeContext = null,
    IMarketService? marketService = null,
    ICustomerSegmentService? customerSegmentService = null,
    Umbraco.Cms.Core.Services.IMemberService? memberService = null,
    Umbraco.Cms.Core.Services.IMemberGroupService? memberGroupService = null) : IInvoiceEditService
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    /// <summary>
    /// Resolves the store scope target for an invoice so callers can synchronously enter
    /// <see cref="StoreScopeFilterExtensions.BeginResolvedStoreScope"/> before touching runtime settings,
    /// providers, discounts, or warehouse allow-lists (critical when editing Store B invoices in All Stores mode).
    /// </summary>
    private async Task<(Guid? InvoiceStoreId, (Guid StoreId, string? StoreKey, bool IsDefault)? ScopeTarget)> ResolveInvoiceStoreScopeTargetAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var row = await db.Invoices
                .AsNoTracking()
                .Where(i => i.Id == invoiceId && !i.IsDeleted)
                .Select(i => new { i.Id, i.StoreId })
                .FirstOrDefaultAsync(cancellationToken);

            if (row == null)
            {
                return ((Guid?)null, ((Guid StoreId, string? StoreKey, bool IsDefault)?)null);
            }

            (Guid StoreId, string? StoreKey, bool IsDefault)? target = null;
            if (storeContext != null)
            {
                if (row.StoreId.HasValue && row.StoreId.Value != Guid.Empty)
                {
                    if (storeContext.IsAllStoresScope || storeContext.CurrentStoreId != row.StoreId.Value)
                    {
                        var st = await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => s.Id == row.StoreId.Value)
                            .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                            .FirstOrDefaultAsync(cancellationToken);

                        target = st != null
                            ? (st.Id, st.StoreKey, st.IsDefault)
                            : (row.StoreId.Value, (string?)null, false);
                    }
                }
                else if (storeContext.IsAllStoresScope)
                {
                    var defaultSt = await db.MerchelloStores
                        .AsNoTracking()
                        .Where(s => s.IsDefault)
                        .Select(s => new { s.Id, s.StoreKey, s.IsDefault })
                        .FirstOrDefaultAsync(cancellationToken);

                    target = defaultSt != null
                        ? (defaultSt.Id, defaultSt.StoreKey, defaultSt.IsDefault)
                        : (Guid.Empty, Constants.MultiStore.DefaultStoreKey, true);
                }
            }

            return (row.StoreId, target);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Prices a product added to an invoice as its own customer would be charged, and tells whether that price and
    /// the product's add-ons include tax. Call it outside any EFCoreScope.
    /// </summary>
    private async Task<AddedProductPrice> ResolveAddedProductPriceAsync(
        Invoice invoice,
        Guid productId,
        EffectiveSalePricing salePricing,
        int quantity,
        string presentmentCurrencyCode,
        string storeCurrencyCode,
        bool storePricesIncludeTax,
        PricingAudience audience,
        CancellationToken cancellationToken)
    {
        var cataloguePrice = ConvertStoreToPresentmentCurrency(invoice, salePricing.EffectivePrice, presentmentCurrencyCode, storeCurrencyCode);
        if (priceResolutionService == null)
        {
            return new AddedProductPrice(cataloguePrice, storePricesIncludeTax, storePricesIncludeTax);
        }

        var resolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
        {
            ProductId = productId,
            BasePriceInStoreCurrency = salePricing.EffectivePrice,
            CompareAtPriceInStoreCurrency = salePricing.CompareAtPrice,
            StoreCurrencyCode = storeCurrencyCode,
            TargetCurrencyCode = presentmentCurrencyCode,
            Quantity = Math.Max(1, quantity),
            CountryCode = invoice.ShippingAddress?.CountryCode,
            MarketId = invoice.MarketId,
            CustomerSegmentIds = audience.CustomerSegmentIds,
            MemberGroupKeys = audience.MemberGroupKeys,
            MemberGroupNames = audience.MemberGroupNames,
            StorePricesIncludeTax = storePricesIncludeTax
        }, cancellationToken);

        // Outside a price list, the market decides, then the store.
        var cataloguePricesIncludeTax = resolved.PricesIncludeTax;
        if (resolved.PriceListId.HasValue)
        {
            var market = resolved.MarketId.HasValue && marketService != null
                ? await marketService.GetMarketByIdAsync(resolved.MarketId.Value, cancellationToken)
                : null;
            cataloguePricesIncludeTax = market?.PricesIncludeTax ?? storePricesIncludeTax;
        }

        return resolved.IsFixedPresentmentOverride &&
               string.Equals(resolved.CurrencyCode, presentmentCurrencyCode, StringComparison.OrdinalIgnoreCase)
            ? new AddedProductPrice(
                currencyService.Round(resolved.UnitPrice, presentmentCurrencyCode),
                resolved.PricesIncludeTax,
                cataloguePricesIncludeTax)
            : new AddedProductPrice(cataloguePrice, cataloguePricesIncludeTax, cataloguePricesIncludeTax);
    }

    /// <summary>
    /// Finds the segments and member groups of the invoice's customer. The signed-in user is a member of staff, so the
    /// groups come from the member linked to the customer. Call it outside any EFCoreScope.
    /// </summary>
    private async Task<PricingAudience> ResolvePricingAudienceAsync(Invoice invoice, CancellationToken cancellationToken)
    {
        if (invoice.CustomerId == Guid.Empty)
        {
            return new PricingAudience(null, null, null);
        }

        var segmentIds = customerSegmentService != null
            ? await customerSegmentService.GetCustomerSegmentIdsAsync(invoice.CustomerId, cancellationToken)
            : null;

        Guid? memberKey;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            memberKey = await scope.ExecuteWithContextAsync(async db => await db.Customers
                .AsNoTracking()
                .Where(c => c.Id == invoice.CustomerId)
                .Select(c => c.MemberKey)
                .FirstOrDefaultAsync(cancellationToken));
            scope.Complete();
        }

        List<Guid> groupKeys = [];
        List<string> groupNames = [];
        if (memberKey.HasValue && memberService?.GetById(memberKey.Value) is { } member)
        {
            groupNames = memberService.GetAllRoles(member.Id).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
            foreach (var groupName in groupNames)
            {
                if (memberGroupService != null && await memberGroupService.GetByNameAsync(groupName) is { } group)
                {
                    groupKeys.Add(group.Key);
                }
            }
        }

        return new PricingAudience(segmentIds, groupKeys, groupNames);
    }

    /// <summary>
    /// Earlier versions turned a tax exempt quote into an invoice whose lines had lost their tax rate, so the next edit
    /// would charge the buyer the tax inside the prices. Puts the quoted rates back, but only while the invoice is still
    /// exactly what the quote produced and the rates give its stored total. Any other invoice is left as it is.
    /// Call it outside any EFCoreScope.
    /// </summary>
    private async Task RestoreQuotedLineTaxAsync(Invoice invoice, string effectiveStoreCurrency, CancellationToken cancellationToken)
    {
        var allLines = (invoice.Orders ?? []).SelectMany(o => o.LineItems ?? []).ToList();
        var pricedLines = allLines.Where(LineItemTaxBasisExtensions.IsPricedLine).ToList();
        if (!invoice.PricesIncludeTax ||
            !IsInvoiceTaxExempt(invoice) ||
            pricedLines.Count == 0 ||
            pricedLines.Any(li => li.IsTaxable || li.GetOwnPricesIncludeTax().HasValue) ||
            !invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DraftOrderId, out var rawDraftId) ||
            !Guid.TryParse(rawDraftId.UnwrapJsonElement()?.ToString(), out var draftId))
        {
            return;
        }

        DraftOrder? draft = null;
        await TransientDatabaseRetry.ExecuteAsync(
            async () =>
            {
                using var scope = efCoreScopeProvider.CreateScope();
                draft = await scope.ExecuteWithContextAsync(async db => await db.DraftOrders
                    .AsNoTracking()
                    .Include(d => d.LineItems)
                    .FirstOrDefaultAsync(d => d.Id == draftId && d.ConvertedInvoiceId == invoice.Id, cancellationToken));
                scope.Complete();
            },
            logger,
            $"Reading the draft order of invoice {invoice.Id}",
            cancellationToken,
            retriesSqliteLocks: false);

        if (draft is not { TaxExempt: true } ||
            draft.LineItems.Count != pricedLines.Count ||
            draft.SubTotal != invoice.SubTotal ||
            draft.DiscountAmount != invoice.Discount ||
            draft.Total != invoice.Total)
        {
            return;
        }

        var unmatchedLines = pricedLines.ToList();
        List<(LineItem Line, decimal StoredTaxRate)> restoredLines = [];
        foreach (var quoted in draft.LineItems)
        {
            var line = unmatchedLines.FirstOrDefault(li =>
                li.ProductId == quoted.ProductId &&
                li.TaxGroupId == quoted.TaxGroupId &&
                li.LineItemType == quoted.LineItemType &&
                li.Quantity == quoted.Quantity &&
                li.Amount == quoted.UnitPrice &&
                string.Equals(li.Name, quoted.Name, StringComparison.Ordinal));
            if (line == null)
            {
                PutBackStoredTax();
                return;
            }

            unmatchedLines.Remove(line);
            restoredLines.Add((line, line.TaxRate));
            line.IsTaxable = quoted.IsTaxable;
            line.TaxRate = quoted.TaxRate;
        }

        var settings = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello
            : _settings;
        var shippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, settings);
        var homeTaxRatesByGroup = await ResolveHomeTaxRatesByGroupAsync(allLines, true, shippingPricesIncludeTax, settings, cancellationToken);
        var restored = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = allLines,
            ShippingAmount = InvoiceTaxShippingHelper.ResolveRawOrderShippingCosts(invoice.Orders!.ToList()).Sum(),
            CurrencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode,
            IsTaxExempt = true,
            RoundingMode = settings.OrderRoundingMode,
            PricesIncludeTax = true,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            HomeTaxRate = await ResolveHomeTaxRateAsync(homeTaxRatesByGroup, shippingPricesIncludeTax, settings, cancellationToken),
            HomeTaxRatesByGroup = homeTaxRatesByGroup
        });
        if (restored.Total != invoice.Total)
        {
            PutBackStoredTax();
        }

        void PutBackStoredTax()
        {
            foreach (var (line, storedTaxRate) in restoredLines)
            {
                line.IsTaxable = false;
                line.TaxRate = storedTaxRate;
            }
        }
    }

    private sealed record PricingAudience(
        IReadOnlyList<Guid>? CustomerSegmentIds,
        IReadOnlyList<Guid>? MemberGroupKeys,
        IReadOnlyList<string>? MemberGroupNames);

    private sealed record AddedProductPrice(decimal UnitPrice, bool PricesIncludeTax, bool AddonPricesIncludeTax);

    private async Task<string> GetEffectiveStoreCurrencyCodeAsync(CancellationToken cancellationToken)
    {
        var runtimeCurrency = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : null;
        return !string.IsNullOrWhiteSpace(runtimeCurrency)
            ? runtimeCurrency
            : _settings.StoreCurrencyCode;
    }

    /// <inheritdoc />
    public async Task<InvoiceForEditDto?> GetInvoiceForEditAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        var (_, storeScopeTarget) = await ResolveInvoiceStoreScopeTargetAsync(invoiceId, cancellationToken);
        using var invoiceStoreScope = storeScopeTarget.HasValue
            ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
            : null;

        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        Invoice? invoice;
        Dictionary<Guid, string> shippingOptionNames;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, shippingOptionNames) = await scope.ExecuteWithContextAsync(async db =>
            {
                var foundInvoice = await db.Invoices
                    .Include(i => i.Orders)!
                    .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                    .ThenInclude(o => o.Shipments)
                    .Include(i => i.Payments)
                    .AsNoTracking()
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

                if (foundInvoice == null)
                {
                    return ((Invoice?)null, new Dictionary<Guid, string>());
                }

                var foundOrders = foundInvoice.Orders?.ToList() ?? [];
                var shippingOptionIds = foundOrders.Select(o => o.ShippingOptionId).Distinct().ToList();
                var loadedShippingOptionNames = shippingOptionIds.Count > 0
                    ? await db.ShippingOptions
                        .AsNoTracking()
                        .Where(so => shippingOptionIds.Contains(so.Id))
                        .ToDictionaryAsync(so => so.Id, so => so.Name ?? "Unknown", cancellationToken)
                    : new Dictionary<Guid, string>();

                return (foundInvoice, loadedShippingOptionNames);
            });
            scope.Complete();
        }

        if (invoice == null)
        {
            return null;
        }

        var orders = invoice.Orders?.ToList() ?? [];
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var storeCurrencyCode = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;
        var (canEdit, cannotEditReason) = CanEditInvoice(invoice, orders, currencyCode, storeCurrencyCode);
        var isTaxExempt = IsInvoiceTaxExempt(invoice);

        // Load product thumbnail media keys for product line items (outside DB scope)
        var productIds = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();
        var productImages = productService != null && productIds.Count > 0
            ? await productService.GetProductImagesAsync(productIds, cancellationToken)
            : new Dictionary<Guid, string?>();

        // Build stock availability map for all product line items (outside DB scope)
        Dictionary<Guid, (bool IsTracked, int Available)> stockInfoMap = [];
        foreach (var order in orders)
        {
            foreach (var li in order.LineItems?.Where(l => l.ProductId.HasValue) ?? [])
            {
                if (stockInfoMap.ContainsKey(li.Id)) continue;

                var isTracked = await inventoryService.IsStockTrackedAsync(
                    li.ProductId!.Value, order.WarehouseId, cancellationToken);
                var available = await inventoryService.GetAvailableStockAsync(
                    li.ProductId!.Value, order.WarehouseId, cancellationToken);

                stockInfoMap[li.Id] = (isTracked, available);
            }
        }

        // Calculate totals using centralized calculation method including shipping tax configuration
        var allLineItems = orders.SelectMany(o => o.LineItems ?? []).ToList();
        var rawOrderShippings = InvoiceTaxShippingHelper.ResolveRawOrderShippingCosts(orders);
        var shippingTotal = currencyService.Round(rawOrderShippings.Sum(), currencyCode);
        var taxableShippingTotal = shippingTotal > 0
            ? await GetTaxableShippingTotalAsync(invoice, shippingTotal, cancellationToken)
            : 0m;

        var runtimeSettings = _storeSettingsService != null
            ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var effectiveSettings = runtimeSettings?.Merchello ?? _settings;

        var isShippingTaxable = false;
        decimal? shippingTaxRate = null;
        var editOriginAddress = effectiveSettings.TaxCalculationSource == TaxCalculationSource.Origin
            ? await ResolveOriginTaxAddressAsync(orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId ?? runtimeSettings?.DefaultWarehouseId, effectiveSettings, cancellationToken)
            : null;
        var shippingCountryCode = !string.IsNullOrWhiteSpace(editOriginAddress?.CountryCode)
            ? editOriginAddress.CountryCode
            : invoice.ShippingAddress?.CountryCode;
        var shippingRegionCode = !string.IsNullOrWhiteSpace(editOriginAddress?.CountryCode)
            ? editOriginAddress.CountyState?.RegionCode
            : invoice.ShippingAddress?.CountyState?.RegionCode;

        if (!isTaxExempt && !string.IsNullOrWhiteSpace(shippingCountryCode) && taxableShippingTotal > 0)
        {
            var shippingTaxConfiguration = await taxProviderManager.GetShippingTaxConfigurationAsync(
                shippingCountryCode,
                shippingRegionCode,
                cancellationToken) ?? ShippingTaxConfigurationResult.NotTaxed();

            isShippingTaxable = shippingTaxConfiguration.Mode != ShippingTaxMode.NotTaxed;
            shippingTaxRate = shippingTaxConfiguration.Mode == ShippingTaxMode.FixedRate
                ? shippingTaxConfiguration.Rate
                : null;
        }
        var limitedDiscountIds = allLineItems.Where(li => li.HasEnteredDiscount()).Select(li => li.Id).ToHashSet();
        invoice.AlignPricesIncludeTax(allLineItems, currencyService);
        allLineItems.CapOrderDiscounts(invoice.PricesIncludeTax, currencyService, currencyCode, limitedDiscountIds);
        var editPricesIncludeTax = invoice.PricesIncludeTax;
        var editShippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, effectiveSettings);
        var editRoundingMode = effectiveSettings.OrderRoundingMode;
        var editDynamicVat = effectiveSettings.ReplacesHomeTax(invoice.ShippingAddress?.CountryCode);
        var editPaymentFee = PaymentFeeDiscountHelper.GetStoredFeeBeforeDiscount(invoice, allLineItems, shippingTotal);
        var editHomeRates = await ResolveHomeTaxRatesByGroupAsync(
            allLineItems, editPricesIncludeTax, editShippingPricesIncludeTax, effectiveSettings, cancellationToken);
        var editHomeTaxRate = await ResolveHomeTaxRateAsync(
            editHomeRates, editShippingPricesIncludeTax, effectiveSettings, cancellationToken);
        var (editFeeTaxable, editFeeTaxRate) = ExtractPaymentFeeTaxInfo(allLineItems, isTaxExempt);

        // Use centralized calculation method - handles before-tax, after-tax, FreeShipping, gross VAT, payment fees, and shipping tax
        var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = allLineItems,
            ShippingAmount = shippingTotal,
            TaxableShippingAmount = isTaxExempt && !editShippingPricesIncludeTax ? 0m : taxableShippingTotal,
            CurrencyCode = currencyCode,
            IsShippingTaxable = !isTaxExempt && isShippingTaxable,
            ShippingTaxRate = isTaxExempt ? 0m : shippingTaxRate,
            IsTaxExempt = isTaxExempt,
            RoundingMode = editRoundingMode,
            PaymentFeeAmount = editPaymentFee,
            IsPaymentFeeTaxable = editFeeTaxable,
            PaymentFeeTaxRate = editFeeTaxRate,
            PricesIncludeTax = editPricesIncludeTax,
            ShippingPricesIncludeTax = editShippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = editDynamicVat,
            HomeTaxRate = editHomeTaxRate,
            HomeTaxRatesByGroup = editHomeRates
        });
        var subTotal = calcResult.SubTotal;
        var discountTotal = calcResult.Discount;
        var adjustedSubTotal = calcResult.AdjustedSubTotal;
        var effectiveShippingTotal = calcResult.Shipping;
        var tax = isTaxExempt ? 0m : calcResult.Tax;
        var rawEditPostTaxDelta = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService);
        var total = Math.Max(0m, currencyService.Round(calcResult.Total + rawEditPostTaxDelta, currencyCode));
        var editPostTaxDelta = currencyService.Round(total - calcResult.Total, currencyCode);

        var paymentDetails = CalculateInvoicePaymentStatus(invoice, total, currencyCode, storeCurrencyCode);

        var prices = ShownLinePrices.For(
            allLineItems,
            editPricesIncludeTax,
            isTaxExempt,
            subTotal,
            discountTotal,
            adjustedSubTotal,
            effectiveShippingTotal,
            editPricesIncludeTax && (isTaxExempt || editDynamicVat) ? editHomeRates : null,
            currencyCode,
            currencyService,
            calcResult.PaymentFeeDiscount);
        var charges = ShownInvoiceCharges.For(
            prices,
            editPricesIncludeTax,
            effectiveShippingTotal,
            calcResult.PaymentFee,
            tax,
            total - editPostTaxDelta,
            calcResult.EffectiveShippingTaxRate,
            editShippingPricesIncludeTax,
            currencyService);

        // Extract order-level discounts for display
        var productItems = allLineItems.Where(li =>
            li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Custom || li.LineItemType == LineItemType.Addon).ToList();
        var discountItems = allLineItems.Where(li => li.LineItemType == LineItemType.Discount).ToList();
        var productSkus = productItems.Select(p => p.Sku).Where(s => !string.IsNullOrEmpty(s)).ToHashSet();
        var orderLevelDiscounts = discountItems
            .Where(d => string.IsNullOrEmpty(d.DependantLineItemSku) ||
                        !productSkus.Contains(d.DependantLineItemSku))
            .Select(MapDiscountLineItem)
            .ToList();

        return new InvoiceForEditDto
        {
            Id = invoice.Id,
            InvoiceNumber = invoice.InvoiceNumber,
            FulfillmentStatus = orders.GetFulfillmentStatus(),
            FulfillmentStatusCssClass = orders.GetFulfillmentStatusCssClass(),
            CanEdit = canEdit,
            CannotEditReason = cannotEditReason,
            CurrencySymbol = invoice.CurrencySymbol,
            CurrencyCode = currencyCode,
            StoreCurrencyCode = storeCurrencyCode,
            StoreCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol,
            PricingExchangeRate = invoice.PricingExchangeRate,
            TotalInStoreCurrency = !string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                                   invoice.PricingExchangeRate is > 0m
                ? currencyService.Round(total * invoice.PricingExchangeRate.Value, storeCurrencyCode)
                : invoice.TotalInStoreCurrency,
            Orders = orders.Select(o => MapOrderForEdit(o, shippingOptionNames, stockInfoMap, productImages, prices)).ToList(),
            OrderDiscounts = orderLevelDiscounts,
            ShippingCountryCode = invoice.ShippingAddress?.CountryCode,
            ShippingRegion = invoice.ShippingAddress?.CountyState?.RegionCode,
            SubTotal = subTotal,
            DiscountTotal = discountTotal,
            AdjustedSubTotal = adjustedSubTotal,
            ShownSubTotal = prices.SubTotal,
            ShownDiscountTotal = prices.Discount,
            ShownAdjustedSubTotal = prices.SubTotal - prices.Discount,
            ShippingTotal = effectiveShippingTotal,
            ShownShippingTotal = charges.Shipping,
            ShownPaymentFee = charges.PaymentFee,
            AdjustmentsAfterTax = editPostTaxDelta,
            Tax = tax,
            Total = total,
            PaymentStatus = paymentDetails.Status.ToString(),
            PaymentStatusDisplay = paymentDetails.StatusDisplay,
            AmountPaid = paymentDetails.NetPayment,
            BalanceDue = paymentDetails.BalanceDue,
            CreditDue = paymentDetails.CreditDue,
            IsTaxExempt = isTaxExempt,
            PricesIncludeTax = invoice.PricesIncludeTax
        };
    }

    /// <inheritdoc />
    public async Task<PreviewEditResultDto?> PreviewInvoiceEditAsync(
        Guid invoiceId,
        EditInvoiceDto request,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(ValidateEditQuantityLimits(request)))
        {
            return null;
        }

        var (_, storeScopeTarget) = await ResolveInvoiceStoreScopeTargetAsync(invoiceId, cancellationToken);
        using var invoiceStoreScope = storeScopeTarget.HasValue
            ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
            : null;

        var effectiveStoreCurrency = await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        var taxGroupIds = request.CustomItems
            .Where(c => c.TaxGroupId.HasValue)
            .Select(c => c.TaxGroupId!.Value)
            .Distinct()
            .ToList();

        Invoice? invoice;
        Dictionary<Guid, decimal> taxGroups;
        HashSet<Guid> taxGroupIdsWithRegionalOverride;
        Dictionary<Guid, Product> productsToAddLookup;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (invoice, taxGroups, taxGroupIdsWithRegionalOverride, productsToAddLookup) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loadedInvoice = await db.Invoices
                    .Include(i => i.Orders)!
                    .ThenInclude(o => o.LineItems)
                    .Include(i => i.Orders)!
                    .ThenInclude(o => o.Shipments)
                    .Include(i => i.Payments)
                    .AsNoTracking()
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

                if (loadedInvoice == null)
                {
                    return (
                        (Invoice?)null,
                        new Dictionary<Guid, decimal>(),
                        new HashSet<Guid>(),
                        new Dictionary<Guid, Product>());
                }

                var loadedTaxGroups = taxGroupIds.Count > 0
                    ? await db.TaxGroups
                        .AsNoTracking()
                        .Where(tg => taxGroupIds.Contains(tg.Id))
                        .ToDictionaryAsync(tg => tg.Id, tg => tg.TaxPercentage, cancellationToken)
                    : new Dictionary<Guid, decimal>();

                var normalizedPreviewCountryInner = loadedInvoice.ShippingAddress?.CountryCode?.Trim().ToUpperInvariant();
                var loadedTaxGroupIdsWithRegionalOverride = taxGroupIds.Count > 0 && !string.IsNullOrWhiteSpace(normalizedPreviewCountryInner)
                    ? (await db.TaxGroupRates
                        .AsNoTracking()
                        .Where(r => taxGroupIds.Contains(r.TaxGroupId) && r.CountryCode == normalizedPreviewCountryInner)
                        .Select(r => r.TaxGroupId)
                        .Distinct()
                        .ToListAsync(cancellationToken))
                        .ToHashSet()
                    : [];

                Dictionary<Guid, Product> loadedProductsToAdd = [];
                if (request.ProductsToAdd.Count > 0)
                {
                    var productIdsToAdd = request.ProductsToAdd
                        .Select(p => p.ProductId)
                        .Distinct()
                        .ToList();

                    loadedProductsToAdd = await db.Products
                        .AsNoTracking()
                        .Include(p => p.ProductRoot!)
                            .ThenInclude(pr => pr.TaxGroup)
                        .Where(p => productIdsToAdd.Contains(p.Id))
                        .ToDictionaryAsync(p => p.Id, cancellationToken);
                }

                return (loadedInvoice, loadedTaxGroups, loadedTaxGroupIdsWithRegionalOverride, loadedProductsToAdd);
            });
            scope.Complete();
        }

        if (invoice == null) return null;

        await RestoreQuotedLineTaxAsync(invoice, effectiveStoreCurrency, cancellationToken);
        var discountsBefore = InvoiceDiscountSnapshot.Take(invoice, invoice.Orders?.ToList() ?? []);
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var storeCurrencyCode = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;
        var effectiveIsTaxExempt = request.ShouldRemoveTax || IsInvoiceTaxExempt(invoice);

        if (!string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
            (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m))
        {
            return null;
        }

        var orders = invoice.Orders?.ToList() ?? [];
        List<string> warnings = [];
        if (GetGiftCardEditError(orders, request) is { } giftCardError)
        {
            warnings.Add(giftCardError);
        }

        var previewRuntime = _storeSettingsService != null
            ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var previewEffectiveSettings = previewRuntime?.Merchello ?? _settings;
        var previewCustomOrigin = previewEffectiveSettings.TaxCalculationSource == TaxCalculationSource.Origin
            ? await ResolveOriginTaxAddressAsync(orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId ?? previewRuntime?.DefaultWarehouseId, previewEffectiveSettings, cancellationToken)
            : null;
        var previewCountryCode = !string.IsNullOrWhiteSpace(previewCustomOrigin?.CountryCode)
            ? previewCustomOrigin.CountryCode
            : invoice.ShippingAddress?.CountryCode;
        var previewStateCode = !string.IsNullOrWhiteSpace(previewCustomOrigin?.CountryCode)
            ? previewCustomOrigin.CountyState?.RegionCode
            : invoice.ShippingAddress?.CountyState?.RegionCode;

        var resolvedCustomTaxRates = new Dictionary<Guid, decimal>();
        foreach (var taxGroupId in taxGroupIds)
        {
            if (!taxGroups.TryGetValue(taxGroupId, out var baseRate))
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(previewCountryCode))
            {
                var applicableRate = await taxService.GetApplicableRateAsync(
                    taxGroupId,
                    previewCountryCode,
                    previewStateCode,
                    cancellationToken);

                // Honor explicit 0% regional overrides while safely falling back to base rate when
                // no geographic override row exists (protects unit tests with dummy ITaxService mocks).
                if (applicableRate == 0m && baseRate > 0m && !taxGroupIdsWithRegionalOverride.Contains(taxGroupId))
                {
                    applicableRate = baseRate;
                }

                resolvedCustomTaxRates[taxGroupId] = applicableRate;
            }
            else
            {
                resolvedCustomTaxRates[taxGroupId] = baseRate;
            }
        }

        // Build stock availability map for all product line items
        Dictionary<Guid, (bool IsTracked, int Available)> stockInfoMap = [];
        foreach (var order in orders)
        {
            foreach (var li in order.LineItems?.Where(l => l.ProductId.HasValue) ?? [])
            {
                if (stockInfoMap.ContainsKey(li.Id)) continue;

                var isTracked = await inventoryService.IsStockTrackedAsync(
                    li.ProductId!.Value, order.WarehouseId, cancellationToken);
                var available = await inventoryService.GetAvailableStockAsync(
                    li.ProductId!.Value, order.WarehouseId, cancellationToken);

                stockInfoMap[li.Id] = (isTracked, available);
            }
        }

        var productsToAdd = request.ProductsToAdd;

            // Build virtual line items representing the proposed state
            List<VirtualLineItem> virtualLineItems = [];
            Dictionary<Guid, bool> pricesIncludeTaxByLineId = [];
            var allExistingLineItems = orders
                .SelectMany(o => o.LineItems ?? [])
                .ToList();
            var allExistingDiscounts = allExistingLineItems
                .Where(li => li.LineItemType == LineItemType.Discount)
                .ToList();
            var removedLineItemIds = request.RemovedLineItems.Select(r => r.Id).ToHashSet();
            var removedParentLineItems = allExistingLineItems
                .Where(li => removedLineItemIds.Contains(li.Id))
                .ToList();
            var nonAddonParentLineItems = allExistingLineItems
                .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
                .ToList();

            // Process existing line items
            foreach (var order in orders)
            {
                foreach (var lineItem in order.LineItems ?? [])
                {
                    // Skip discount line items - we'll build proposed discounts cleanly
                    if (lineItem.LineItemType == LineItemType.Discount) continue;

                    // Check if item is being removed directly or via parent removal (for child add-ons)
                    var isRemoved = removedLineItemIds.Contains(lineItem.Id) ||
                                    (lineItem.LineItemType == LineItemType.Addon &&
                                     removedParentLineItems.Any(parent => lineItem.IsAddonLinkedToParent(parent)));
                    if (isRemoved) continue;

                    // Check for quantity/discount updates
                    var editItem = request.LineItems.FirstOrDefault(e => e.Id == lineItem.Id);
                    var quantity = editItem?.Quantity ?? lineItem.Quantity;
                    if (lineItem.LineItemType == LineItemType.Addon && editItem?.Quantity == null)
                    {
                        var parentLineItem = nonAddonParentLineItems.FirstOrDefault(p => lineItem.IsAddonLinkedToParent(p));
                        if (parentLineItem != null)
                        {
                            var parentEdit = request.LineItems.FirstOrDefault(e => e.Id == parentLineItem.Id);
                            if (parentEdit?.Quantity.HasValue == true)
                            {
                                quantity = parentEdit.Quantity.Value;
                            }
                        }
                    }
                    var shouldRemoveDiscount = editItem?.ShouldRemoveDiscount == true && editItem.Discount == null;
                    var discount = editItem?.Discount;

                    // Check if there are existing discounts linked to this line item (supports stacked linked discounts)
                    var existingDiscountsForLine = allExistingDiscounts
                        .Where(li => IsDiscountLinkedToLineItem(li, lineItem))
                        .ToList();
                    var existingDiscount = existingDiscountsForLine.FirstOrDefault();

                    // Use new discount if provided, none if removed, otherwise preserve existing
                    LineItemDiscountDto? effectiveDiscount = discount;
                    if (!shouldRemoveDiscount && effectiveDiscount == null && existingDiscount != null)
                    {
                        var discountTypeStr = existingDiscount.ExtendedData?
                            .GetValueOrDefault(Constants.ExtendedDataKeys.DiscountValueType)
                            .UnwrapJsonElement()
                            ?.ToString();
                        var discountValueRaw = existingDiscount.ExtendedData?.GetValueOrDefault(Constants.ExtendedDataKeys.DiscountValue);

                        var discountValue = discountValueRaw != null
                            ? Convert.ToDecimal(discountValueRaw.UnwrapJsonElement(), CultureInfo.InvariantCulture)
                            : Math.Abs(existingDiscount.Amount);

                        effectiveDiscount = new LineItemDiscountDto
                        {
                            Type = discountTypeStr switch
                            {
                                "Percentage" => DiscountValueType.Percentage,
                                "Free" => DiscountValueType.Free,
                                _ => DiscountValueType.FixedAmount
                            },
                            Value = discountValue,
                            DisplayName = existingDiscount.Name,
                            Reason = GetDiscountReason(existingDiscount),
                            IsVisibleToCustomer = GetDiscountVisibleToCustomer(existingDiscount)
                        };
                    }

                    // Get stock info for this line item
                    var hasStockInfo = stockInfoMap.TryGetValue(lineItem.Id, out var stockInfo);

                    virtualLineItems.Add(new VirtualLineItem
                    {
                        Id = lineItem.Id,
                        ProductId = lineItem.ProductId,
                        WarehouseId = order.WarehouseId,
                        Sku = lineItem.Sku,
                        ParentLineItemId = lineItem.GetParentLineItemId(),
                        ParentLineItemSku = lineItem.DependantLineItemSku,
                        LineItemType = lineItem.LineItemType,
                        Amount = lineItem.Amount,
                        Quantity = quantity,
                        IsTaxable = lineItem.IsTaxable,
                        TaxRate = lineItem.TaxRate,
                        TaxGroupId = lineItem.TaxGroupId,
                        Discount = effectiveDiscount,
                        ExistingDiscountLineItem = !shouldRemoveDiscount && discount == null ? existingDiscount : null,
                        ExistingDiscountLineItems = !shouldRemoveDiscount && discount == null ? existingDiscountsForLine : [],
                        ShouldRemoveDiscount = shouldRemoveDiscount,
                        // For calculating HasInsufficientStock
                        OriginalQuantity = lineItem.Quantity,
                        IsStockTracked = hasStockInfo && stockInfo.IsTracked,
                        AvailableStock = hasStockInfo ? stockInfo.Available : 0,
                        // For calculating CanAddDiscount
                        HadOriginalDiscount = existingDiscount != null
                    });
                    if (lineItem.GetOwnPricesIncludeTax() is { } linePricesIncludeTax)
                    {
                        pricesIncludeTaxByLineId[lineItem.Id] = linePricesIncludeTax;
                    }
                }
            }

            // Add new product line items (with add-ons)
            PricingAudience? previewAudience = null;
            foreach (var productDto in productsToAdd)
            {
                if (!productsToAddLookup.TryGetValue(productDto.ProductId, out var product))
                {
                    warnings.Add($"Product {productDto.ProductId} not found.");
                    continue;
                }

                var (normalizedAddons, addonValidationError) = ValidateOrderAddons(
                    product.ProductRoot?.ProductOptions ?? [],
                    productDto.Addons);
                if (!string.IsNullOrWhiteSpace(addonValidationError))
                {
                    var productName = !string.IsNullOrWhiteSpace(product.Name)
                        ? product.Name
                        : !string.IsNullOrWhiteSpace(product.ProductRoot?.RootName)
                            ? product.ProductRoot!.RootName
                            : productDto.ProductId.ToString();
                    warnings.Add($"{productName}: {addonValidationError}");
                }

                var warehouseId = productDto.WarehouseId;
                var isTracked = false;
                var available = 0;

                if (warehouseId != Guid.Empty)
                {
                    isTracked = await inventoryService.IsStockTrackedAsync(
                        productDto.ProductId, warehouseId, cancellationToken);
                    available = await inventoryService.GetAvailableStockAsync(
                        productDto.ProductId, warehouseId, cancellationToken);
                }

                previewAudience ??= await ResolvePricingAudienceAsync(invoice, cancellationToken);
                var addedPrice = await ResolveAddedProductPriceAsync(
                    invoice,
                    product.Id,
                    product.GetEffectiveSalePricing(),
                    productDto.Quantity,
                    currencyCode,
                    effectiveStoreCurrency,
                    previewEffectiveSettings.PricesIncludeTax,
                    previewAudience,
                    cancellationToken);
                var unitPrice = addedPrice.UnitPrice;

                // Determine tax info using the active tax provider
                var taxRate = 0m;
                var isTaxable = false;
                var taxGroupId = product.ProductRoot?.TaxGroupId;

                var effectiveAddProductTaxAddress = !string.IsNullOrWhiteSpace(previewCustomOrigin?.CountryCode)
                    ? previewCustomOrigin
                    : invoice.ShippingAddress;
                if (taxGroupId.HasValue && !string.IsNullOrEmpty(effectiveAddProductTaxAddress?.CountryCode))
                {
                    var addProductWarehouseOrigin = await ResolveOriginTaxAddressAsync(
                        productDto.WarehouseId != Guid.Empty
                            ? productDto.WarehouseId
                            : orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId ?? previewRuntime?.DefaultWarehouseId,
                        previewEffectiveSettings,
                        cancellationToken,
                        fallbackToDefaultCountry: false);
                    taxRate = await GetTaxRateFromProviderAsync(
                        sku: product.Sku ?? $"PROD-{product.Id:N}"[..20],
                        name: product.Name ?? product.ProductRoot?.RootName ?? "Unknown Product",
                        amount: unitPrice,
                        quantity: productDto.Quantity,
                        taxGroupId: taxGroupId.Value,
                        shippingAddress: effectiveAddProductTaxAddress,
                        currencyCode: currencyCode,
                        pricesIncludeTax: addedPrice.PricesIncludeTax,
                        isTaxExempt: IsInvoiceTaxExempt(invoice),
                        originAddress: addProductWarehouseOrigin,
                        cancellationToken: cancellationToken);
                    isTaxable = taxGroupId.HasValue;
                }

                var addonTaxRate = await GetAddedLineTaxRateAsync(
                    invoice, taxGroupId, addedPrice.AddonPricesIncludeTax, taxRate, previewEffectiveSettings, cancellationToken);
                taxRate = await GetAddedLineTaxRateAsync(
                    invoice, taxGroupId, addedPrice.PricesIncludeTax, taxRate, previewEffectiveSettings, cancellationToken);

                var parentVirtualLineItemId = Guid.NewGuid();
                pricesIncludeTaxByLineId[parentVirtualLineItemId] = addedPrice.PricesIncludeTax;
                virtualLineItems.Add(new VirtualLineItem
                {
                    Id = parentVirtualLineItemId,
                    ProductId = productDto.ProductId,
                    WarehouseId = productDto.WarehouseId,
                    Sku = product.Sku ?? $"PROD-{product.Id:N}"[..20],
                    ParentLineItemId = null,
                    ParentLineItemSku = null,
                    LineItemType = LineItemType.Product,
                    Amount = unitPrice,
                    Quantity = productDto.Quantity,
                    IsTaxable = isTaxable,
                    TaxRate = taxRate,
                    TaxGroupId = taxGroupId,
                    Discount = null,
                    OriginalQuantity = 0,
                    IsStockTracked = isTracked,
                    AvailableStock = available,
                    HadOriginalDiscount = false
                });

                foreach (var addon in normalizedAddons)
                {
                    var addonPrice = ConvertStoreToPresentmentCurrency(invoice, addon.PriceAdjustment, currencyCode, effectiveStoreCurrency);
                    var parentSku = product.Sku ?? $"PROD-{product.Id:N}"[..20];
                    var rawAddonSku = !string.IsNullOrWhiteSpace(addon.SkuSuffix)
                        ? $"{parentSku}-{addon.SkuSuffix}"
                        : $"{parentSku}-ADDON";
                    var addonSku = rawAddonSku.Length <= 200 ? rawAddonSku : rawAddonSku[..200];
                    var addonVirtualLineItemId = Guid.NewGuid();
                    pricesIncludeTaxByLineId[addonVirtualLineItemId] = addedPrice.AddonPricesIncludeTax;
                    virtualLineItems.Add(new VirtualLineItem
                    {
                        Id = addonVirtualLineItemId,
                        ProductId = productDto.ProductId,
                        WarehouseId = productDto.WarehouseId,
                        Sku = addonSku,
                        ParentLineItemId = parentVirtualLineItemId,
                        ParentLineItemSku = parentSku,
                        LineItemType = LineItemType.Addon,
                        Amount = addonPrice,
                        Quantity = productDto.Quantity,
                        IsTaxable = isTaxable,
                        TaxRate = addonTaxRate,
                        TaxGroupId = taxGroupId,
                        Discount = null,
                        OriginalQuantity = 0,
                        IsStockTracked = false,
                        AvailableStock = 0,
                        HadOriginalDiscount = false
                    });
                }
            }

            // Add custom items
            foreach (var customItem in request.CustomItems)
            {
                Guid? resolvedTaxGroupId = customItem.TaxGroupId.HasValue && taxGroups.ContainsKey(customItem.TaxGroupId.Value)
                    ? customItem.TaxGroupId.Value
                    : null;
                var taxRate = resolvedTaxGroupId.HasValue && resolvedCustomTaxRates.TryGetValue(resolvedTaxGroupId.Value, out var rate)
                    ? rate
                    : 0m;
                var isTaxable = resolvedTaxGroupId.HasValue;

                var parentVirtualLineItemId = Guid.NewGuid();
                virtualLineItems.Add(new VirtualLineItem
                {
                    Id = parentVirtualLineItemId,
                    ProductId = null,
                    WarehouseId = customItem.WarehouseId,
                    Sku = customItem.Sku,
                    ParentLineItemId = null,
                    ParentLineItemSku = null,
                    LineItemType = LineItemType.Custom,
                    Amount = customItem.Price,
                    Quantity = customItem.Quantity,
                    IsTaxable = isTaxable,
                    TaxRate = taxRate,
                    TaxGroupId = resolvedTaxGroupId,
                    Discount = null
                });

                foreach (var addon in GetValidCustomItemAddons(customItem))
                {
                    var rawAddonSku = $"{customItem.Sku ?? "CUSTOM"}-ADDON";
                    virtualLineItems.Add(new VirtualLineItem
                    {
                        Id = Guid.NewGuid(),
                        ProductId = null,
                        WarehouseId = customItem.WarehouseId,
                        Sku = rawAddonSku.Length <= 200 ? rawAddonSku : rawAddonSku[..200],
                        ParentLineItemId = parentVirtualLineItemId,
                        ParentLineItemSku = customItem.Sku,
                        LineItemType = LineItemType.Addon,
                        Amount = addon.PriceAdjustment,
                        Quantity = customItem.Quantity,
                        IsTaxable = isTaxable,
                        TaxRate = taxRate,
                        TaxGroupId = resolvedTaxGroupId,
                        Discount = null
                    });
                }
            }

            // Calculate proposed shipping total (including updated existing orders and any new order groups)
            var proposedShippingOrders = new List<(Guid ShippingOptionId, string? ProviderKey, decimal ShippingCost)>();
            var shippingTotal = 0m;
            foreach (var order in orders)
            {
                var shippingUpdate = request.OrderShippingUpdates.FirstOrDefault(u => u.OrderId == order.Id);
                var orderShipping = shippingUpdate != null
                    ? InvoiceTaxShippingHelper.ResolveRawOrderShippingCost(order, shippingUpdate.ShippingCost)
                    : InvoiceTaxShippingHelper.ResolveRawOrderShippingCost(order);
                shippingTotal += orderShipping;
                proposedShippingOrders.Add((order.ShippingOptionId, order.ShippingProviderKey, orderShipping));
            }

            if (request.ProductsToAdd.Any())
            {
                OrderGroupingResult groupingResult;
                using (var groupingScope = efCoreScopeProvider.CreateScope())
                {
                    (groupingResult, _) = await groupingScope.ExecuteWithContextAsync(async db =>
                        await BuildGroupingForNewItemsAsync(
                            db,
                            invoice,
                            request.ProductsToAdd,
                            effectiveStoreCurrency,
                            cancellationToken));
                    groupingScope.Complete();
                }

                if (groupingResult.Success)
                {
                    foreach (var group in groupingResult.Groups)
                    {
                        var warehouseId = group.WarehouseId ?? Guid.Empty;
                        var selectionKey = group.SelectedShippingOptionId ?? string.Empty;

                        Shipping.Extensions.SelectionKeyExtensions.TryParse(selectionKey, out var parsedOptionId, out var providerKey, out var serviceCode);
                        var shippingOptionId = parsedOptionId ?? Guid.Empty;

                        var existingOrder = orders.FirstOrDefault(o =>
                            IsMatchingOrderForShipping(o, warehouseId, shippingOptionId, providerKey, serviceCode));

                        if (existingOrder == null)
                        {
                            var newGroupShipping = ResolveGroupShippingCost(group, invoice, effectiveStoreCurrency);
                            shippingTotal += newGroupShipping;
                            proposedShippingOrders.Add((shippingOptionId, providerKey, newGroupShipping));
                        }
                    }
                }
                else if (groupingResult.Errors.Count > 0)
                {
                    warnings.Add($"Unable to calculate shipping for new items: {string.Join("; ", groupingResult.Errors)}");
                }
            }

            // Include shipping cost for newly created orders from physical custom items
            var physicalCustomItemsWithShipping = request.CustomItems
                .Where(c => c.IsPhysicalProduct && c.WarehouseId.HasValue && c.ShippingOptionId.HasValue && c.ShippingOptionId != Guid.Empty)
                .GroupBy(c => (c.WarehouseId!.Value, c.ShippingOptionId!.Value))
                .ToList();

            foreach (var group in physicalCustomItemsWithShipping)
            {
                var (warehouseId, shippingOptionId) = group.Key;
                var existingOrder = orders.FirstOrDefault(o =>
                    IsMatchingOrderForShipping(o, warehouseId, shippingOptionId, providerKey: null, serviceCode: null));
                var alreadyCounted = proposedShippingOrders.Any(p => p.ShippingOptionId == shippingOptionId);
                if (existingOrder == null && !alreadyCounted)
                {
                    decimal customShippingCost;
                    string? customProviderKey;
                    using (var shippingScope = efCoreScopeProvider.CreateScope())
                    {
                        (customShippingCost, customProviderKey) = await shippingScope.ExecuteWithContextAsync(async db =>
                            await ResolvePhysicalCustomItemShippingCostAsync(
                                db,
                                invoice,
                                warehouseId,
                                shippingOptionId,
                                effectiveStoreCurrency,
                                cancellationToken));
                        shippingScope.Complete();
                    }
                    shippingTotal += customShippingCost;
                    proposedShippingOrders.Add((shippingOptionId, customProviderKey, customShippingCost));
                }
            }

            shippingTotal = currencyService.Round(shippingTotal, currencyCode);

            // Build proposed real LineItem list so centralized LineItemService / ITaxOrchestrationService
            // calculates the exact same totals (after-tax discounts, shipping tax, external tax providers,
            // existing percentage order discounts) as EditInvoiceAsync.
            var proposedLineItems = new List<LineItem>();
            var proposedProductItemsById = new Dictionary<Guid, LineItem>();

            foreach (var item in virtualLineItems)
            {
                var proposedLineItem = LineItemFactory.CreateVirtualForEditPreview(
                    id: item.Id,
                    productId: item.ProductId,
                    sku: item.Sku,
                    name: item.Sku ?? item.Id.ToString("N"),
                    lineItemType: item.LineItemType,
                    amount: item.Amount,
                    quantity: item.Quantity,
                    isTaxable: item.IsTaxable,
                    taxRate: item.TaxRate,
                    taxGroupId: item.TaxGroupId,
                    dependantLineItemSku: item.ParentLineItemSku);
                if (item.ParentLineItemId.HasValue)
                {
                    proposedLineItem.SetParentLineItemId(item.ParentLineItemId.Value);
                }

                if (pricesIncludeTaxByLineId.TryGetValue(item.Id, out var itemPricesIncludeTax))
                {
                    proposedLineItem.SetPricesIncludeTax(itemPricesIncludeTax);
                }

                proposedLineItems.Add(proposedLineItem);
                proposedProductItemsById[item.Id] = proposedLineItem;
            }

            // Preserve existing order-level discounts (not removed), keeping ExtendedData so percentage
            // discounts recalculate against the new subtotal and ApplyAfterTax is honored.
            var clonedOrderDiscounts = orders
                .SelectMany(o => o.LineItems ?? [])
                .Where(li =>
                    li.LineItemType == LineItemType.Discount &&
                    string.IsNullOrEmpty(li.DependantLineItemSku) &&
                    !request.RemovedOrderDiscounts.Contains(li.Id))
                .Select(CloneExistingDiscount)
                .ToList();
            proposedLineItems.AddRange(clonedOrderDiscounts);
            invoice.AlignPricesIncludeTax(proposedLineItems, currencyService);

            // The discounts already on the invoice follow its edited lines, exactly as EditInvoiceAsync saves them.
            var normalizedOrderDiscountCodes = NormalizeDiscountCodes(request.OrderDiscountCodes);
            var editedLines = virtualLineItems
                .Where(v => LineItemTaxBasisExtensions.IsPricedLine(proposedProductItemsById[v.Id]))
                .Select(v => new EditedDiscountLine(
                    proposedProductItemsById[v.Id],
                    v.Quantity,
                    v.WarehouseId,
                    discountsBefore.Lines.FirstOrDefault(l => l.Line.Id == v.Id)?.StoreUnitPrice))
                .ToList();
            var (discountProducts, discountWarehouseSuppliers) = normalizedOrderDiscountCodes.Count > 0 || HasPromotions(orders)
                ? await LoadDiscountDataAsync(discountsBefore.Lines.Concat(editedLines).ToList(), cancellationToken)
                : ([], []);
            foreach (var item in virtualLineItems)
            {
                item.ExistingDiscountLineItems = item.ExistingDiscountLineItems.Select(CloneExistingDiscount).ToList();
            }

            var recalculatedDiscounts = await RecalculateDiscountsAsync(
                invoice,
                orders,
                discountsBefore,
                editedLines,
                clonedOrderDiscounts.Concat(virtualLineItems.SelectMany(v => v.ExistingDiscountLineItems)).ToList(),
                effectiveStoreCurrency,
                previewEffectiveSettings.DiscountSelectionMode,
                discountProducts,
                discountWarehouseSuppliers,
                cancellationToken);
            clonedOrderDiscounts.RemoveAll(recalculatedDiscounts.Removed.Contains);
            proposedLineItems.RemoveAll(recalculatedDiscounts.Removed.Contains);
            foreach (var item in virtualLineItems)
            {
                item.ExistingDiscountLineItems.RemoveAll(recalculatedDiscounts.Removed.Contains);
                item.ExistingDiscountLineItems.AddRange(recalculatedDiscounts.Added.Where(d => d.GetParentLineItemId() == item.Id));
                if (item.ExistingDiscountLineItem != null && item.ExistingDiscountLineItems.Count == 0)
                {
                    item.Discount = null;
                }
            }

            warnings.AddRange(recalculatedDiscounts.Warnings);

            // Calculate subtotal from virtual line items (before any discounts). A payment fee is not part of it.
            decimal ToInvoiceAmount(Guid lineItemId, decimal amount) => currencyService.Round(
                proposedProductItemsById[lineItemId].ToContainerAmount(amount, invoice.PricesIncludeTax), currencyCode);
            var subTotal = currencyService.Round(
                virtualLineItems
                    .Where(item => item.LineItemType != LineItemType.PaymentFee)
                    .Sum(item => ToInvoiceAmount(item.Id, item.Amount * item.Quantity)),
                currencyCode);
            var rawOrderDiscountTotal = clonedOrderDiscounts.Sum(d => EstimateProposedOrderDiscountAmount(d, subTotal, currencyCode));

            // Add new manual order-level discounts
            foreach (var newDiscount in request.OrderDiscounts)
            {
                var discountAmount = CalculateNewOrderDiscount(newDiscount, subTotal, currencyCode);

                rawOrderDiscountTotal += discountAmount;

                var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                    name: newDiscount.DisplayName ?? newDiscount.Reason ?? "Order Discount",
                    sku: $"PREVIEW-ORDERDISCOUNT-{Guid.NewGuid():N}",
                    amount: -discountAmount,
                    extendedData: new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountValueType] = newDiscount.Type.ToString(),
                        [Constants.ExtendedDataKeys.DiscountValue] = newDiscount.Value.ToString(CultureInfo.InvariantCulture),
                        [Constants.ExtendedDataKeys.VisibleToCustomer] = newDiscount.IsVisibleToCustomer
                    });
                proposedLineItems.Add(discountLineItem);
            }

            // Build line-item discounts and per-line-item previews
            var lineItemDiscountTotal = 0m;
            var lineItemDiscountAmountsById = new Dictionary<Guid, decimal>();
            var lineItemDiscountsById = virtualLineItems.ToDictionary(item => item.Id, _ => new List<LineItem>());

            foreach (var item in virtualLineItems)
            {
                var itemTotal = currencyService.Round(item.Amount * item.Quantity, currencyCode);
                var discountAmount = 0m;

                if (item.ExistingDiscountLineItems.Count > 0)
                {
                    // Keep every existing discount of this line, capped together at itemTotal
                    var remainingForLine = itemTotal;
                    foreach (var existingLinked in item.ExistingDiscountLineItems)
                    {
                        if (remainingForLine <= 0m)
                        {
                            break;
                        }

                        var rawLinked = EstimateLinkedDiscountForPreview(existingLinked, itemTotal, currencyCode);
                        var cappedLinked = Math.Min(rawLinked, remainingForLine);
                        if (cappedLinked <= 0m)
                        {
                            continue;
                        }

                        var clonedLineDiscount = LineItemFactory.CloneDiscountForPreview(
                            existingLinked,
                            amountOverride: -cappedLinked,
                            dependantLineItemSkuOverride: item.Sku);
                        clonedLineDiscount.SetParentLineItemId(item.Id);
                        if (clonedLineDiscount.Amount == existingLinked.Amount)
                        {
                            clonedLineDiscount.AmountInStoreCurrency = existingLinked.AmountInStoreCurrency;
                        }

                        proposedLineItems.Add(clonedLineDiscount);
                        lineItemDiscountsById[item.Id].Add(clonedLineDiscount);
                        discountAmount += cappedLinked;
                        remainingForLine = Math.Max(0m, remainingForLine - cappedLinked);
                    }
                }
                else if (item.Discount != null)
                {
                    if (item.Discount.Type == DiscountValueType.Percentage)
                    {
                        discountAmount = currencyService.Round(itemTotal * (item.Discount.Value / 100m), currencyCode);
                    }
                    else if (item.Discount.Type == DiscountValueType.Free)
                    {
                        discountAmount = itemTotal;
                    }
                    else
                    {
                        discountAmount = currencyService.Round(item.Discount.Value * item.Quantity, currencyCode);
                    }

                    // Cap discount at item total
                    if (discountAmount > itemTotal)
                    {
                        warnings.Add("Discount capped at item value");
                        discountAmount = itemTotal;
                    }

                    if (discountAmount > 0m)
                    {
                        var extendedData = new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                            [Constants.ExtendedDataKeys.DiscountValue] = discountAmount.ToString(CultureInfo.InvariantCulture),
                            [Constants.ExtendedDataKeys.VisibleToCustomer] = item.Discount.IsVisibleToCustomer
                        };
                        var proposedLineDiscount = lineItemFactory.CreateDiscountLineItem(
                            name: item.Discount.DisplayName ?? item.Discount.Reason ?? "Discount",
                            sku: $"PREVIEW-DISCOUNT-{item.Id:N}",
                            amount: -discountAmount,
                            dependantLineItemSku: item.Sku,
                            extendedData: extendedData);
                        proposedLineDiscount.SetParentLineItemId(item.Id);
                        proposedLineItems.Add(proposedLineDiscount);
                        lineItemDiscountsById[item.Id].Add(proposedLineDiscount);
                    }
                }

                lineItemDiscountTotal += ToInvoiceAmount(item.Id, discountAmount);
                lineItemDiscountAmountsById[item.Id] = discountAmount;
            }

            // Calculate promotional discount code amounts using checkout discount engine rules (in store currency)
            if (normalizedOrderDiscountCodes.Count > 0)
            {
                List<(Discount Discount, DiscountCalculationResult CalcResult)> appliedPromoDiscounts;
                List<string> codeWarnings;
                (appliedPromoDiscounts, codeWarnings) = await CalculatePromotionalDiscountCodesForPreviewAsync(
                    invoice,
                    orders,
                    editedLines,
                    proposedLineItems.Where(li => li.LineItemType == LineItemType.Discount).ToList(),
                    subTotal,
                    shippingTotal,
                    normalizedOrderDiscountCodes,
                    effectiveStoreCurrency,
                    previewEffectiveSettings.DiscountSelectionMode,
                    discountProducts,
                    discountWarehouseSuppliers,
                    cancellationToken);

                var virtualLineById = virtualLineItems.ToDictionary(v => v.Id);

                foreach (var (promoDiscount, calcResult) in appliedPromoDiscounts)
                {
                    var attachedItemLines = false;
                    if (calcResult.DiscountedLineItems.Count > 0 &&
                        promoDiscount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY)
                    {
                        foreach (var discountedItem in calcResult.DiscountedLineItems.Where(d => d.TotalDiscount > 0m))
                        {
                            if (!virtualLineById.TryGetValue(discountedItem.LineItemId, out var targetVirtual))
                            {
                                continue;
                            }

                            var itemAmount = ConvertStoreToPresentmentCurrency(invoice, discountedItem.TotalDiscount, currencyCode, effectiveStoreCurrency);
                            if (itemAmount <= 0m)
                            {
                                continue;
                            }

                            rawOrderDiscountTotal += itemAmount;
                            itemAmount = proposedProductItemsById[targetVirtual.Id].FromContainerAmount(
                                itemAmount, invoice.PricesIncludeTax, currencyService, currencyCode);
                            var promoItemLine = lineItemFactory.CreateDiscountLineItem(
                                name: promoDiscount.Name,
                                sku: $"PROMO-{promoDiscount.Id}-{discountedItem.LineItemId:N}",
                                amount: -itemAmount,
                                dependantLineItemSku: targetVirtual.Sku,
                                extendedData: new Dictionary<string, object>
                                {
                                    [Constants.ExtendedDataKeys.DiscountId] = promoDiscount.Id.ToString(),
                                    [Constants.ExtendedDataKeys.DiscountCode] = promoDiscount.Code ?? string.Empty,
                                    [Constants.ExtendedDataKeys.DiscountName] = promoDiscount.Name,
                                    [Constants.ExtendedDataKeys.DiscountCategory] = promoDiscount.Category.ToString(),
                                    [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                                    [Constants.ExtendedDataKeys.DiscountValue] = itemAmount.ToString(CultureInfo.InvariantCulture),
                                    ["PromotionalDiscountValueType"] = promoDiscount.ValueType.ToString(),
                                    ["PromotionalDiscountValue"] = promoDiscount.Value.ToString(CultureInfo.InvariantCulture),
                                    [Constants.ExtendedDataKeys.ApplyAfterTax] = promoDiscount.ApplyAfterTax.ToString(),
                                    [Constants.ExtendedDataKeys.VisibleToCustomer] = true
                                });
                            promoItemLine.SetParentLineItemId(targetVirtual.Id);
                            proposedLineItems.Add(promoItemLine);
                            attachedItemLines = true;
                        }
                    }

                    if (!attachedItemLines)
                    {
                        var promoAmount = ConvertStoreToPresentmentCurrency(invoice, calcResult.TotalDiscountAmount, currencyCode, effectiveStoreCurrency);
                        if (promoAmount <= 0m)
                        {
                            continue;
                        }

                        rawOrderDiscountTotal += promoAmount;
                        var promoLineItem = lineItemFactory.CreateDiscountLineItem(
                            name: promoDiscount.Name,
                            sku: $"PROMO-{promoDiscount.Id}",
                            amount: -promoAmount,
                            extendedData: new Dictionary<string, object>
                            {
                                [Constants.ExtendedDataKeys.DiscountId] = promoDiscount.Id.ToString(),
                                [Constants.ExtendedDataKeys.DiscountCode] = promoDiscount.Code ?? string.Empty,
                                [Constants.ExtendedDataKeys.DiscountName] = promoDiscount.Name,
                                [Constants.ExtendedDataKeys.DiscountCategory] = promoDiscount.Category.ToString(),
                                [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                                [Constants.ExtendedDataKeys.DiscountValue] = promoAmount.ToString(CultureInfo.InvariantCulture),
                                ["PromotionalDiscountValueType"] = promoDiscount.ValueType.ToString(),
                                ["PromotionalDiscountValue"] = promoDiscount.Value.ToString(CultureInfo.InvariantCulture),
                                [Constants.ExtendedDataKeys.ApplyAfterTax] = promoDiscount.ApplyAfterTax.ToString(),
                                [Constants.ExtendedDataKeys.VisibleToCustomer] = true
                            });
                        proposedLineItems.Add(promoLineItem);
                    }
                }

                warnings.AddRange(codeWarnings);
            }

            if (lineItemDiscountTotal + rawOrderDiscountTotal > subTotal)
            {
                warnings.Add("Total discount capped at subtotal to prevent negative total");
            }

            if (request.ShouldRemoveTax)
            {
                RemoveTaxFromLines(invoice, proposedLineItems);
            }

            proposedLineItems.CapOrderDiscounts(invoice.PricesIncludeTax, currencyService, currencyCode);

            // Compute taxable shipping total excluding tax-inclusive providers
            var taxableShippingTotal = shippingTotal > 0m
                ? await GetTaxableShippingTotalForProposedOrdersAsync(proposedShippingOrders, shippingTotal, cancellationToken)
                : 0m;

            // Authoritative calculation via ITaxOrchestrationService + LineItemService
            var previewSettings = previewRuntime?.Merchello ?? _settings;
            var previewPricesIncludeTax = invoice.PricesIncludeTax;
            var previewShippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, previewSettings);
            var previewRoundingMode = previewSettings.OrderRoundingMode;
            var previewDynamicVat = previewSettings.ReplacesHomeTax(invoice.ShippingAddress?.CountryCode);
            var previewTaxSource = previewSettings.TaxCalculationSource;
            var previewOriginAddress = await ResolveOriginTaxAddressAsync(
                orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId ?? previewRuntime?.DefaultWarehouseId,
                previewSettings,
                cancellationToken,
                fallbackToDefaultCountry: previewTaxSource == Merchello.Core.Settings.Models.TaxCalculationSource.Origin);
            var previewHomeRates = await ResolveHomeTaxRatesByGroupAsync(
                proposedLineItems, previewPricesIncludeTax, previewShippingPricesIncludeTax, previewSettings, cancellationToken);
            var previewHomeTaxRate = await ResolveHomeTaxRateAsync(
                previewHomeRates, previewShippingPricesIncludeTax, previewSettings, cancellationToken);
            var previewPaymentFee = PaymentFeeDiscountHelper.GetFeeForEdit(invoice, proposedLineItems);
            var (previewFeeTaxable, previewFeeTaxRate) = ExtractPaymentFeeTaxInfo(proposedLineItems, effectiveIsTaxExempt);
            var shippingAddress = invoice.ShippingAddress ?? new Address();
            var previewNetTaxableShipping = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
                proposedLineItems,
                shippingTotal,
                taxableShippingTotal,
                currencyService,
                currencyCode);
            var previewTaxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                proposedLineItems,
                currencyService,
                currencyCode,
                previewPricesIncludeTax,
                previewRoundingMode);
            var previewStripHomeVatForExternalProvider = (previewDynamicVat || effectiveIsTaxExempt) &&
                                                         (previewPricesIncludeTax || previewShippingPricesIncludeTax);
            var previewProviderLineItems = previewStripHomeVatForExternalProvider && previewPricesIncludeTax
                ? StripEmbeddedHomeVatFromTaxableLineItems(previewTaxableLineItems, previewHomeRates, previewHomeTaxRate, currencyCode)
                : previewTaxableLineItems;
            var previewHomeShippingRate = ResolveEffectiveHomeShippingRate(
                proposedLineItems, previewHomeRates, previewHomeTaxRate, previewPricesIncludeTax);
            var previewProviderShippingBase = effectiveIsTaxExempt && !previewShippingPricesIncludeTax
                ? 0m
                : previewNetTaxableShipping;
            var previewProviderShippingAmount = previewStripHomeVatForExternalProvider &&
                                                previewShippingPricesIncludeTax &&
                                                previewHomeShippingRate > 0m &&
                                                previewProviderShippingBase > 0m
                ? currencyService.Round(previewProviderShippingBase / (1m + (previewHomeShippingRate / 100m)), currencyCode)
                : previewProviderShippingBase;
            var previewTaxExtendedData = ExtractTaxProviderExtendedData(invoice);
            // Also for an exempt buyer, whose tax is 0 anyway: the save needs the provider's answer, because it records the sale there
            var orchestrationResult = taxOrchestrationService != null
                ? await taxOrchestrationService.CalculateAsync(
                    new TaxOrchestrationRequest
                    {
                        ShippingAddress = shippingAddress,
                        BillingAddress = invoice.BillingAddress,
                        OriginAddress = previewOriginAddress,
                        TaxCalculationSource = previewTaxSource,
                        CurrencyCode = currencyCode,
                        LineItems = previewProviderLineItems,
                        RebuildLineItems = effectiveIsTaxExempt || !proposedLineItems.HasMixedTaxBasis(previewPricesIncludeTax)
                            ? null
                            : lineResults =>
                            {
                                ApplyProviderLineResultsToLineItems(proposedLineItems, lineResults);
                                var rebuilt = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(proposedLineItems, currencyService, currencyCode, previewPricesIncludeTax, previewRoundingMode);
                                return previewStripHomeVatForExternalProvider && previewPricesIncludeTax
                                    ? StripEmbeddedHomeVatFromTaxableLineItems(rebuilt, previewHomeRates, previewHomeTaxRate, currencyCode)
                                    : rebuilt;
                            },
                        ShippingAmount = previewProviderShippingAmount,
                        CustomerId = invoice.CustomerId,
                        CustomerEmail = invoice.BillingAddress?.Email,
                        IsTaxExempt = effectiveIsTaxExempt,
                        TaxExemptionNumber = GetInvoiceTaxExemptionNumber(invoice),
                        TransactionDate = invoice.DateCreated,
                        ReferenceNumber = invoice.InvoiceNumber,
                        AllowEstimate = true,
                        PricesIncludeTax = previewPricesIncludeTax && !previewStripHomeVatForExternalProvider,
                        ShippingPricesIncludeTax = previewShippingPricesIncludeTax && !previewStripHomeVatForExternalProvider,
                        HomeTaxRate = previewHomeTaxRate,
                        HomeTaxRatesByGroup = previewHomeRates,
                        ExtendedData = previewTaxExtendedData
                    },
                    cancellationToken)
                : TaxOrchestrationResult.Centralized();

            decimal discountTotal;
            decimal adjustedSubTotal;
            decimal tax;
            decimal effectiveShippingTotal;
            decimal? effectiveShippingTaxRate = null;
            decimal paymentFeeTotal;
            decimal netShippingTotal;
            decimal total;
            decimal effectivePreviewPostTaxDelta;

            if (!effectiveIsTaxExempt &&
                orchestrationResult.Success &&
                !orchestrationResult.UseCentralizedCalculation &&
                orchestrationResult.ProviderResult != null)
            {
                ApplyProviderLineResultsToLineItems(proposedLineItems, orchestrationResult.ProviderResult.LineResults);

                var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = proposedLineItems,
                    ProviderTaxByLineItemId = ProviderLineTaxes.ByLineItemId(proposedLineItems, orchestrationResult.ProviderResult.LineResults),
                    ShippingAmount = shippingTotal,
                    TaxableShippingAmount = taxableShippingTotal,
                    CurrencyCode = currencyCode,
                    IsShippingTaxable = false,
                    ShippingTaxRate = 0m,
                    IsTaxExempt = effectiveIsTaxExempt,
                    RoundingMode = previewRoundingMode,
                    PaymentFeeAmount = previewPaymentFee,
                    IsPaymentFeeTaxable = previewFeeTaxable,
                    PaymentFeeTaxRate = previewFeeTaxRate,
                    PricesIncludeTax = previewPricesIncludeTax,
                    ShippingPricesIncludeTax = previewShippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = false,
                    HomeTaxRate = previewHomeTaxRate,
                    HomeTaxRatesByGroup = previewHomeRates
                });

                var previewFeeTax = previewFeeTaxable && baseResult.PaymentFee > 0m
                    ? currencyService.Round(baseResult.PaymentFee * (previewFeeTaxRate / 100m), currencyCode)
                    : 0m;

                subTotal = baseResult.SubTotal;
                discountTotal = baseResult.Discount;
                adjustedSubTotal = baseResult.AdjustedSubTotal;
                effectiveShippingTotal = baseResult.Shipping;
                paymentFeeTotal = baseResult.PaymentFee;
                netShippingTotal = baseResult.NetShipping;
                var providerBaseTax = currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
                var providerShippingTax = currencyService.Round(orchestrationResult.ProviderResult.ShippingTax, currencyCode);
                var providerLineTax = Math.Max(0m, currencyService.Round(providerBaseTax - providerShippingTax, currencyCode));
                decimal exclusiveTaxToAdd;

                if (previewStripHomeVatForExternalProvider)
                {
                    var strippedBaseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                    {
                        LineItems = proposedLineItems,
                        ShippingAmount = shippingTotal,
                        TaxableShippingAmount = taxableShippingTotal,
                        CurrencyCode = currencyCode,
                        IsShippingTaxable = false,
                        ShippingTaxRate = 0m,
                        IsTaxExempt = true,
                        RoundingMode = previewRoundingMode,
                        PaymentFeeAmount = previewPaymentFee,
                        IsPaymentFeeTaxable = previewFeeTaxable,
                        PaymentFeeTaxRate = previewFeeTaxRate,
                        PricesIncludeTax = previewPricesIncludeTax,
                        ShippingPricesIncludeTax = previewShippingPricesIncludeTax,
                        EnableCrossBorderDynamicVat = false,
                        HomeTaxRate = previewHomeTaxRate,
                        HomeTaxRatesByGroup = previewHomeRates
                    });

                    if (previewPricesIncludeTax)
                    {
                        adjustedSubTotal = currencyService.Round(strippedBaseResult.AdjustedSubTotal + providerLineTax, currencyCode);
                    }

                    if (previewShippingPricesIncludeTax)
                    {
                        netShippingTotal = currencyService.Round(Math.Max(0m, strippedBaseResult.NetShipping + providerShippingTax), currencyCode);
                    }

                    exclusiveTaxToAdd =
                        (previewPricesIncludeTax ? 0m : providerLineTax) +
                        (previewShippingPricesIncludeTax ? 0m : providerShippingTax);
                }
                else
                {
                    exclusiveTaxToAdd = previewPricesIncludeTax
                        ? (previewShippingPricesIncludeTax ? 0m : providerShippingTax)
                        : (previewShippingPricesIncludeTax ? providerLineTax : providerBaseTax);
                }

                var previewPostTaxDeltaExternal = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService);
                tax = currencyService.Round(providerBaseTax + previewFeeTax, currencyCode);
                var previewPreAdjustmentExternal = currencyService.Round(adjustedSubTotal + exclusiveTaxToAdd + previewFeeTax + netShippingTotal + baseResult.PaymentFee, currencyCode);
                total = Math.Max(0m, currencyService.Round(previewPreAdjustmentExternal + previewPostTaxDeltaExternal, currencyCode));
                effectivePreviewPostTaxDelta = currencyService.Round(total - previewPreAdjustmentExternal, currencyCode);
            }
            else
            {
                if (!orchestrationResult.Success && !string.IsNullOrWhiteSpace(orchestrationResult.ErrorMessage))
                {
                    warnings.Add(orchestrationResult.ErrorMessage);
                }

                var effectiveTaxCountry = previewTaxSource == Merchello.Core.Settings.Models.TaxCalculationSource.Origin &&
                                          !string.IsNullOrWhiteSpace(previewOriginAddress?.CountryCode)
                    ? previewOriginAddress.CountryCode
                    : previewCountryCode;
                var effectiveTaxState = previewTaxSource == Merchello.Core.Settings.Models.TaxCalculationSource.Origin &&
                                        !string.IsNullOrWhiteSpace(previewOriginAddress?.CountryCode)
                    ? previewOriginAddress.CountyState?.RegionCode
                    : previewStateCode;

                var isShippingTaxable = false;
                decimal? shippingTaxRate = null;

                if (!effectiveIsTaxExempt &&
                    !string.IsNullOrWhiteSpace(effectiveTaxCountry) &&
                    taxableShippingTotal > 0m)
                {
                    var shippingTaxConfiguration = await taxProviderManager.GetShippingTaxConfigurationAsync(
                        effectiveTaxCountry,
                        effectiveTaxState,
                        cancellationToken) ?? ShippingTaxConfigurationResult.NotTaxed();

                    isShippingTaxable = shippingTaxConfiguration.Mode != ShippingTaxMode.NotTaxed;
                    shippingTaxRate = shippingTaxConfiguration.Mode == ShippingTaxMode.FixedRate
                        ? shippingTaxConfiguration.Rate
                        : null;
                }

                var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = proposedLineItems,
                    ShippingAmount = shippingTotal,
                    TaxableShippingAmount = effectiveIsTaxExempt && !previewShippingPricesIncludeTax ? 0m : taxableShippingTotal,
                    CurrencyCode = currencyCode,
                    IsShippingTaxable = !effectiveIsTaxExempt && isShippingTaxable,
                    ShippingTaxRate = effectiveIsTaxExempt ? 0m : shippingTaxRate,
                    IsTaxExempt = effectiveIsTaxExempt,
                    RoundingMode = previewRoundingMode,
                    PaymentFeeAmount = previewPaymentFee,
                    IsPaymentFeeTaxable = previewFeeTaxable,
                    PaymentFeeTaxRate = previewFeeTaxRate,
                    PricesIncludeTax = previewPricesIncludeTax,
                    ShippingPricesIncludeTax = previewShippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = previewDynamicVat,
                    HomeTaxRate = previewHomeTaxRate,
                    HomeTaxRatesByGroup = previewHomeRates
                });

                var previewPostTaxDelta = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService);
                subTotal = calcResult.SubTotal;
                discountTotal = calcResult.Discount;
                adjustedSubTotal = calcResult.AdjustedSubTotal;
                effectiveShippingTotal = calcResult.Shipping;
                paymentFeeTotal = calcResult.PaymentFee;
                effectiveShippingTaxRate = calcResult.EffectiveShippingTaxRate;
                netShippingTotal = calcResult.NetShipping;
                tax = effectiveIsTaxExempt ? 0m : calcResult.Tax;
                total = Math.Max(0m, currencyService.Round(calcResult.Total + previewPostTaxDelta, currencyCode));
                effectivePreviewPostTaxDelta = currencyService.Round(total - calcResult.Total, currencyCode);
            }

            // Build per-line-item preview DTOs using updated tax rates (including any external provider line rates)
            List<LineItemPreviewDto> lineItemPreviews = [];
            var effectiveOrderDiscount = Math.Max(0m, discountTotal - lineItemDiscountTotal);
            var prices = ShownLinePrices.For(
                proposedLineItems,
                previewPricesIncludeTax,
                effectiveIsTaxExempt,
                currencyService.Round(subTotal, currencyCode),
                currencyService.Round(discountTotal, currencyCode),
                adjustedSubTotal,
                effectiveShippingTotal,
                previewPricesIncludeTax && (effectiveIsTaxExempt || previewDynamicVat) ? previewHomeRates : null,
                currencyCode,
                currencyService);
            var adjustmentsAfterTax = effectivePreviewPostTaxDelta;
            var charges = ShownInvoiceCharges.For(
                prices,
                previewPricesIncludeTax,
                effectiveShippingTotal,
                paymentFeeTotal,
                tax,
                total - adjustmentsAfterTax,
                effectiveShippingTaxRate,
                previewShippingPricesIncludeTax,
                currencyService);

            foreach (var item in virtualLineItems)
            {
                var itemTotal = currencyService.Round(item.Amount * item.Quantity, currencyCode);
                var discountAmount = lineItemDiscountAmountsById.GetValueOrDefault(item.Id);
                var proposedItem = proposedProductItemsById[item.Id];

                var taxableAmount = Math.Max(0m, itemTotal - discountAmount);
                if (effectiveOrderDiscount > 0m && subTotal > 0m && proposedItem.IsTaxable)
                {
                    var proportion = ToInvoiceAmount(item.Id, itemTotal) / subTotal;
                    var proRatedOrderDiscount = proposedItem.FromContainerAmount(
                        currencyService.Round(effectiveOrderDiscount * proportion, currencyCode),
                        previewPricesIncludeTax,
                        currencyService,
                        currencyCode);
                    taxableAmount = Math.Max(0m, taxableAmount - proRatedOrderDiscount);
                }

                var taxAmount = 0m;
                if (proposedItem.IsTaxable && !effectiveIsTaxExempt && proposedItem.TaxRate > 0m)
                {
                    if (proposedItem.GetPricesIncludeTax(previewPricesIncludeTax))
                    {
                        var netAmount = currencyService.Round(taxableAmount / (1m + (proposedItem.TaxRate / 100m)), currencyCode);
                        taxAmount = currencyService.Round(taxableAmount - netAmount, currencyCode);
                    }
                    else
                    {
                        taxAmount = currencyService.Round(taxableAmount * (proposedItem.TaxRate / 100m), currencyCode);
                    }
                }

                var discountedUnitPrice = item.Amount;
                if (item.Quantity > 0 && discountAmount > 0m)
                {
                    discountedUnitPrice = Math.Max(0m, currencyService.Round((itemTotal - discountAmount) / item.Quantity, currencyCode));
                }

                var qtyIncrease = item.Quantity - item.OriginalQuantity;
                var hasInsufficientStock = qtyIncrease > 0 &&
                    item.IsStockTracked &&
                    qtyIncrease > item.AvailableStock;

                var canAddDiscount = true;
                var shownTotal = prices.LineTotal(proposedItem) -
                    lineItemDiscountsById[item.Id].Sum(d => Math.Abs(prices.DiscountAmount(d, d.Amount)));
                var shownUnitPrice = prices.UnitPrice(proposedItem);

                lineItemPreviews.Add(new LineItemPreviewDto
                {
                    Id = item.Id,
                    CalculatedTotal = currencyService.Round(itemTotal - discountAmount, currencyCode),
                    DiscountedUnitPrice = discountedUnitPrice,
                    ShownUnitPrice = shownUnitPrice,
                    ShownTotal = currencyService.Round(shownTotal, currencyCode),
                    ShownDiscountedUnitPrice = item.Quantity > 0 && discountAmount > 0m
                        ? Math.Max(0m, currencyService.Round(shownTotal / item.Quantity, currencyCode))
                        : shownUnitPrice,
                    DiscountAmount = discountAmount,
                    TaxAmount = taxAmount,
                    HasInsufficientStock = hasInsufficientStock,
                    CanAddDiscount = canAddDiscount
                });
            }

            var projectedPaymentDetails = CalculateInvoicePaymentStatus(invoice, total, currencyCode, storeCurrencyCode);

            return new PreviewEditResultDto
            {
                CurrencyCode = currencyCode,
                CurrencySymbol = invoice.CurrencySymbol,
                StoreCurrencyCode = storeCurrencyCode,
                StoreCurrencySymbol = currencyService.GetCurrency(storeCurrencyCode).Symbol,
                PricingExchangeRate = invoice.PricingExchangeRate,
                SubTotal = currencyService.Round(subTotal, currencyCode),
                DiscountTotal = currencyService.Round(discountTotal, currencyCode),
                AdjustedSubTotal = adjustedSubTotal,
                ShownSubTotal = prices.SubTotal,
                ShownDiscountTotal = prices.Discount,
                ShownAdjustedSubTotal = prices.SubTotal - prices.Discount,
                ShippingTotal = effectiveShippingTotal,
                ShownShippingTotal = charges.Shipping,
                ShownPaymentFee = charges.PaymentFee,
                AdjustmentsAfterTax = adjustmentsAfterTax,
                Tax = tax,
                // Without an address the save works tax out in the same way, so that is no estimate
                IsTaxEstimated = orchestrationResult is { UseCentralizedCalculation: true, IsEstimated: true, EstimationReason: "ProviderUnavailable" },
                PricesIncludeTax = invoice.PricesIncludeTax,
                Total = total,
                TotalInStoreCurrency = !string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                                       invoice.PricingExchangeRate is > 0m
                    ? currencyService.Round(total * invoice.PricingExchangeRate.Value, storeCurrencyCode)
                    : null,
                AmountPaid = projectedPaymentDetails.NetPayment,
                BalanceDue = projectedPaymentDetails.BalanceDue,
                CreditDue = projectedPaymentDetails.CreditDue,
                LineItems = lineItemPreviews,
                Discounts = PreviewDiscounts(
                    orders,
                    clonedOrderDiscounts.Concat(virtualLineItems.SelectMany(v => v.ExistingDiscountLineItems)).ToList(),
                    prices),
                Warnings = warnings
            };
    }

    /// <inheritdoc />
    public async Task<PreviewDiscountResultDto> PreviewDiscountAsync(
        PreviewDiscountRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var currencyCode = !string.IsNullOrWhiteSpace(request.CurrencyCode)
            ? request.CurrencyCode
            : await GetEffectiveStoreCurrencyCodeAsync(cancellationToken);

        var lineTotal = Math.Max(0m, request.LineItemPrice * Math.Max(0, request.Quantity));
        var safeDiscountValue = Math.Max(0m, request.DiscountValue);
        var discountAmount = request.DiscountType switch
        {
            DiscountValueType.FixedAmount => Math.Min(safeDiscountValue * Math.Max(0, request.Quantity), lineTotal),
            DiscountValueType.Percentage => Math.Min(lineTotal * (Math.Min(100m, safeDiscountValue) / 100m), lineTotal),
            DiscountValueType.Free => lineTotal,
            _ => 0m
        };

        var roundedLineTotal = currencyService.Round(lineTotal, currencyCode);
        var roundedDiscount = Math.Min(roundedLineTotal, currencyService.Round(discountAmount, currencyCode));

        return new PreviewDiscountResultDto
        {
            LineTotal = roundedLineTotal,
            DiscountAmount = roundedDiscount,
            DiscountedTotal = currencyService.Round(roundedLineTotal - roundedDiscount, currencyCode)
        };
    }

    /// <inheritdoc />
    public async Task<OperationResult<EditInvoiceResultDto>> EditInvoiceAsync(
        EditInvoiceParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var invoiceId = parameters.InvoiceId;
        var request = parameters.Request;
        var authorId = parameters.AuthorId;
        var authorName = parameters.AuthorName;

        var validationError = ValidateEditInvoiceRequest(request);
        if (!string.IsNullOrWhiteSpace(validationError))
        {
            return OperationResult<EditInvoiceResultDto>.Fail(validationError);
        }

        // Deduplicate removal entries by line item ID upfront so duplicate IDs in a single request
        // cannot double-count stock releases during planning or write execution.
        var deduplicatedRemovedLineItems = request.RemovedLineItems
            .DistinctBy(r => r.Id)
            .ToList();

        var (invoiceStoreId, storeScopeTarget) = await ResolveInvoiceStoreScopeTargetAsync(invoiceId, cancellationToken);
        using var invoiceStoreScope = storeScopeTarget.HasValue
            ? storeContext?.BeginResolvedStoreScope(storeScopeTarget)
            : null;

        var effectiveStoreId = invoiceStoreId
            ?? (storeContext?.CurrentStoreId is { } activeStoreId && activeStoreId != Guid.Empty ? activeStoreId : null);

        Invoice? updatedInvoiceForNotification = null;
        List<Guid> addedLineItemIds = [];
        var canBePaidByEdit = false;
        List<(Order Order, OrderStatus OldStatus, OrderStatus NewStatus)> orderStatusTransitions = [];

        // Serialize edits, cancellations, expirations, and payments per invoice so concurrent requests
        // observe committed line items and settled stock reservations before planning their own deltas.
        var editResult = await InvoicePaymentLocks.ExecuteLockedAsync(invoiceId, async () =>
        {
            var editRuntimeSettings = _storeSettingsService != null
                ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
                : null;
            var effectiveStoreCurrency = !string.IsNullOrWhiteSpace(editRuntimeSettings?.Merchello.StoreCurrencyCode)
                ? editRuntimeSettings.Merchello.StoreCurrencyCode
                : _settings.StoreCurrencyCode;

            List<string> changes = [];
            List<string> warnings = [];
            List<AppliedDiscountUsage> appliedDiscountUsages = [];
            List<Guid> removedDiscountUsageIds = [];

            var plannedStockDeltas = new Dictionary<(Guid ProductId, Guid WarehouseId), (int Delta, string ProductName)>();
            var actualStockDeltas = new Dictionary<(Guid ProductId, Guid WarehouseId), (int Delta, string ProductName)>();
            Invoice? planInvoice = null;
            Dictionary<string, object> extendedDataBefore = [];
            Dictionary<Guid, Dictionary<string, object>> orderExtendedDataBefore = [];
            List<Order> planOrders = [];
            string? planStateSignature = null;
            HashSet<Guid> initialOrderIds = [];
            HashSet<Guid> initialLineItemIds = [];
            HashSet<Guid>? precomputedDigitalProductIds = null;
            OrderGroupingResult? precomputedGroupingResult = null;
            Dictionary<Guid, AddProductToOrderDto>? precomputedProductLineItemMap = null;
            Dictionary<Guid, Product> preloadedProductsById = [];
            Dictionary<Guid, List<BundlePart>> addedBundles = [];
            Dictionary<Guid, TaxGroup> preloadedTaxGroupsById = [];
            Dictionary<(Guid WarehouseId, Guid ShippingOptionId), ShippingOption> preloadedShippingOptionsByKey = [];
            Guid fallbackDigitalWarehouseId = Guid.Empty;
            Warehouse? fallbackNonPhysicalWarehouse = null;
            Address? preloadedOriginAddress = null;
            Dictionary<Guid, Product> preloadedDiscountProducts = [];
            Dictionary<Guid, Guid?> preloadedWarehouseSuppliers = [];
            var plannedProductsForPricing = new List<(Guid ProductId, EffectiveSalePricing SalePricing, int Quantity)>();
            Dictionary<(Guid ProductId, int Quantity), AddedProductPrice> addedProductPrices = [];

            static void AccumulateStockDelta(
                Dictionary<(Guid ProductId, Guid WarehouseId), (int Delta, string ProductName)> target,
                Guid productId,
                Guid warehouseId,
                int delta,
                string productName)
            {
                if (delta == 0)
                {
                    return;
                }

                var key = (productId, warehouseId);
                if (target.TryGetValue(key, out var existing))
                {
                    target[key] = (existing.Delta + delta, existing.ProductName);
                }
                else
                {
                    target[key] = (delta, productName);
                }
            }

            // A bundle counts as the parts that this order gets of it
            void AddPlannedStockDelta(Dictionary<Guid, List<BundlePart>> bundles, Guid productId, Guid warehouseId, int delta, string productName)
            {
                foreach (var (partId, perUnit) in OrderBundles.GetParts(bundles, productId))
                {
                    AccumulateStockDelta(plannedStockDeltas, partId, warehouseId, delta * perUnit, productName);
                }
            }

            void AddActualStockDelta(Dictionary<Guid, List<BundlePart>> bundles, Guid productId, Guid warehouseId, int delta, string productName)
            {
                foreach (var (partId, perUnit) in OrderBundles.GetParts(bundles, productId))
                {
                    AccumulateStockDelta(actualStockDeltas, partId, warehouseId, delta * perUnit, productName);
                }
            }

            // Phase 1: Short read-only scope to load the invoice graph, products, tax groups, store-scoped
            // fallback warehouses, and discount metadata so Phase 2 (external tax HTTP I/O, discount engine,
            // price resolution) executes completely outside any write EFCoreScope.
            string? planningFailure;
            using (var planScope = efCoreScopeProvider.CreateScope())
            {
                planningFailure = await planScope.ExecuteWithContextAsync(async db =>
                {
                    var loadedInvoice = await db.Invoices
                        .Include(i => i.Orders)!
                        .ThenInclude(o => o.LineItems)
                        .Include(i => i.Orders)!
                        .ThenInclude(o => o.Shipments)
                        .AsNoTracking()
                        .AsSplitQuery()
                        .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

                    if (loadedInvoice == null)
                    {
                        return "Invoice not found";
                    }

                    var planCurrencyCode = string.IsNullOrWhiteSpace(loadedInvoice.CurrencyCode) ? effectiveStoreCurrency : loadedInvoice.CurrencyCode;
                    var planStoreCurrencyCode = string.IsNullOrWhiteSpace(loadedInvoice.StoreCurrencyCode) ? effectiveStoreCurrency : loadedInvoice.StoreCurrencyCode;
                    var loadedOrders = loadedInvoice.Orders?.ToList() ?? [];
                    var (canEdit, cannotEditReason) = CanEditInvoice(loadedInvoice, loadedOrders, planCurrencyCode, planStoreCurrencyCode);
                    if (!canEdit)
                    {
                        return cannotEditReason ?? "Invoice cannot be edited";
                    }

                    var shipmentEditError = ValidatePartialShipmentEdits(loadedOrders, request, deduplicatedRemovedLineItems, planCurrencyCode, currencyService);
                    if (shipmentEditError != null)
                    {
                        return shipmentEditError;
                    }

                    planInvoice = loadedInvoice;
                    extendedDataBefore = new Dictionary<string, object>(loadedInvoice.ExtendedData);
                    orderExtendedDataBefore = loadedOrders.ToDictionary(o => o.Id, o => new Dictionary<string, object>(o.ExtendedData));
                    planOrders = loadedOrders;
                    planStateSignature = BuildInvoiceLineStateSignature(loadedInvoice, loadedOrders);
                    initialOrderIds = loadedOrders.Select(o => o.Id).ToHashSet();
                    initialLineItemIds = loadedOrders.SelectMany(o => o.LineItems ?? []).Select(li => li.Id).ToHashSet();

                    var plannedQuantities = loadedOrders
                        .SelectMany(o => o.LineItems ?? [])
                        .ToDictionary(li => li.Id, li => li.Quantity);

                    foreach (var editItem in request.LineItems)
                    {
                        var lineItem = loadedOrders
                            .SelectMany(o => o.LineItems ?? [])
                            .FirstOrDefault(li => li.Id == editItem.Id);
                        if (lineItem == null)
                        {
                            continue;
                        }

                        if (editItem.Quantity.HasValue && editItem.Quantity.Value != plannedQuantities[lineItem.Id])
                        {
                            var oldQty = plannedQuantities[lineItem.Id];
                            var newQty = editItem.Quantity.Value;
                            var qtyDiff = newQty - oldQty;

                            if (lineItem.ProductId.HasValue && OrderGoods.HoldsStock(lineItem))
                            {
                                var order = loadedOrders.First(o => o.LineItems?.Contains(lineItem) == true);
                                var reservedDiff = qtyDiff > 0 ? qtyDiff : -UnreservedStock.Take(order, lineItem.Id, -qtyDiff);
                                if (reservedDiff > 0 || editItem.ShouldReturnToStock)
                                {
                                    AddPlannedStockDelta(
                                        OrderBundles.Read(order.ExtendedData), lineItem.ProductId.Value, order.WarehouseId, reservedDiff, lineItem.Name ?? "Product");
                                }
                            }

                            plannedQuantities[lineItem.Id] = newQty;
                        }
                    }

                    foreach (var removal in deduplicatedRemovedLineItems)
                    {
                        var lineItem = loadedOrders
                            .SelectMany(o => o.LineItems ?? [])
                            .FirstOrDefault(li => li.Id == removal.Id);
                        if (lineItem == null || !plannedQuantities.TryGetValue(lineItem.Id, out var removeQty))
                        {
                            continue;
                        }

                        plannedQuantities.Remove(lineItem.Id);

                        if (lineItem.ProductId.HasValue && OrderGoods.HoldsStock(lineItem))
                        {
                            var order = loadedOrders.First(o => o.LineItems?.Contains(lineItem) == true);
                            var reservedQty = UnreservedStock.Take(order, lineItem.Id, removeQty);
                            if (removal.ShouldReturnToStock)
                            {
                                AddPlannedStockDelta(
                                    OrderBundles.Read(order.ExtendedData), lineItem.ProductId.Value, order.WarehouseId, -reservedQty, lineItem.Name ?? "Product");
                            }
                        }
                    }

                    var removedLineIds = deduplicatedRemovedLineItems.Select(removal => removal.Id).ToHashSet();
                    foreach (var order in loadedOrders)
                    {
                        OrderBundles.Forget(order, removedLineIds);
                    }

                    if (request.ProductsToAdd.Any())
                    {
                        var requestedProductIds = request.ProductsToAdd.Select(p => p.ProductId).Distinct().ToList();
                        addedBundles = await OrderBundles.LoadCurrentAsync(db, requestedProductIds, cancellationToken);
                        foreach (var (productId, parts) in loadedOrders.SelectMany(order => OrderBundles.Read(order.ExtendedData)))
                        {
                            // The order has this bundle already, with these parts
                            addedBundles[productId] = parts;
                        }

                        preloadedProductsById = await db.Products
                            .AsNoTracking()
                            .Include(p => p.ProductRoot!)
                            .ThenInclude(pr => pr.TaxGroup)
                            .Where(p => requestedProductIds.Contains(p.Id))
                            .ToDictionaryAsync(p => p.Id, cancellationToken);

                        foreach (var addDto in request.ProductsToAdd)
                        {
                            if (preloadedProductsById.TryGetValue(addDto.ProductId, out var prodInfo))
                            {
                                plannedProductsForPricing.Add((addDto.ProductId, prodInfo.GetEffectiveSalePricing(), addDto.Quantity));
                            }
                        }

                        precomputedDigitalProductIds = preloadedProductsById.Values
                            .Where(p => p.ProductRoot != null && p.ProductRoot.IsDigitalProduct)
                            .Select(p => p.Id)
                            .ToHashSet();

                        var physicalProductsToAdd = request.ProductsToAdd
                            .Where(p => !precomputedDigitalProductIds.Contains(p.ProductId))
                            .ToList();
                        var digitalProductsToAdd = request.ProductsToAdd
                            .Where(p => precomputedDigitalProductIds.Contains(p.ProductId))
                            .ToList();

                        Guid? firstPhysicalWarehouseId = null;
                        if (physicalProductsToAdd.Count > 0)
                        {
                            (precomputedGroupingResult, precomputedProductLineItemMap) = await BuildGroupingForNewItemsAsync(
                                db,
                                loadedInvoice,
                                physicalProductsToAdd,
                                effectiveStoreCurrency,
                                cancellationToken);

                            if (!precomputedGroupingResult.Success)
                            {
                                return string.Join("; ", precomputedGroupingResult.Errors.ToArray());
                            }

                            foreach (var group in precomputedGroupingResult.Groups)
                            {
                                var warehouseId = group.WarehouseId ?? Guid.Empty;
                                firstPhysicalWarehouseId ??= warehouseId != Guid.Empty ? warehouseId : null;

                                foreach (var groupLineItem in group.LineItems)
                                {
                                    if (!precomputedProductLineItemMap.TryGetValue(groupLineItem.LineItemId, out var productDto))
                                    {
                                        productDto = physicalProductsToAdd.FirstOrDefault(p => p.ProductId == groupLineItem.LineItemId);
                                    }

                                    if (productDto != null && preloadedProductsById.TryGetValue(productDto.ProductId, out var prodInfo))
                                    {
                                        var allocatedWarehouseId = warehouseId != Guid.Empty ? warehouseId : productDto.WarehouseId;
                                        var allocatedQuantity = groupLineItem.Quantity > 0 ? groupLineItem.Quantity : productDto.Quantity;
                                        var prodName = prodInfo.Name ?? prodInfo.ProductRoot?.RootName ?? "Product";
                                        AddPlannedStockDelta(addedBundles, productDto.ProductId, allocatedWarehouseId, allocatedQuantity, prodName);
                                    }
                                }
                            }
                        }

                        if (digitalProductsToAdd.Count > 0)
                        {
                            var targetDigitalOrder = loadedOrders.FirstOrDefault(o =>
                                    string.Equals(o.ShippingProviderKey, "digital", StringComparison.OrdinalIgnoreCase))
                                ?? loadedOrders.FirstOrDefault();

                            var digitalWarehouseId = targetDigitalOrder?.WarehouseId ?? firstPhysicalWarehouseId ?? Guid.Empty;
                            if (digitalWarehouseId == Guid.Empty)
                            {
                                digitalWarehouseId = await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseIdAsync(
                                    db,
                                    effectiveStoreId,
                                    editRuntimeSettings?.DefaultWarehouseId,
                                    requireShippingOptions: false,
                                    cancellationToken);

                                if (digitalWarehouseId == Guid.Empty)
                                {
                                    return "No warehouse available for digital order creation.";
                                }
                            }

                            fallbackDigitalWarehouseId = digitalWarehouseId;
                        }
                    }

                    if (request.CustomItems.Any())
                    {
                        var customTaxGroupIds = request.CustomItems
                            .Where(c => c.TaxGroupId.HasValue)
                            .Select(c => c.TaxGroupId!.Value)
                            .Distinct()
                            .ToList();
                        if (customTaxGroupIds.Count > 0)
                        {
                            preloadedTaxGroupsById = await db.TaxGroups
                                .AsNoTracking()
                                .Where(tg => customTaxGroupIds.Contains(tg.Id))
                                .ToDictionaryAsync(tg => tg.Id, cancellationToken);
                        }

                        var physicalCustomOptionIds = request.CustomItems
                            .Where(c => c.IsPhysicalProduct && c.WarehouseId.HasValue && c.ShippingOptionId.HasValue && c.ShippingOptionId.Value != Guid.Empty)
                            .Select(c => c.ShippingOptionId!.Value)
                            .Distinct()
                            .ToList();
                        if (physicalCustomOptionIds.Count > 0)
                        {
                            var loadedOptions = await db.ShippingOptions
                                .AsNoTracking()
                                .Where(so => physicalCustomOptionIds.Contains(so.Id))
                                .ToListAsync(cancellationToken);
                            foreach (var opt in loadedOptions)
                            {
                                preloadedShippingOptionsByKey[(opt.WarehouseId, opt.Id)] = opt;
                            }
                        }

                        var hasNonPhysicalCustomItems = request.CustomItems.Any(c => !c.IsPhysicalProduct || !c.WarehouseId.HasValue);
                        if (hasNonPhysicalCustomItems && loadedOrders.Count == 0)
                        {
                            fallbackNonPhysicalWarehouse = await StoreWarehouseFallbackHelper.ResolveFallbackWarehouseAsync(
                                db,
                                effectiveStoreId,
                                editRuntimeSettings?.DefaultWarehouseId,
                                requireShippingOptions: true,
                                cancellationToken);
                        }
                    }

                    var originWarehouseId = loadedOrders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId
                        ?? editRuntimeSettings?.DefaultWarehouseId;
                    if (originWarehouseId.HasValue && originWarehouseId.Value != Guid.Empty)
                    {
                        var originWh = await db.Warehouses
                            .AsNoTracking()
                            .FirstOrDefaultAsync(w => w.Id == originWarehouseId.Value, cancellationToken);
                        preloadedOriginAddress = originWh?.Address;
                    }

                    var normalizedOrderCodesForPlan = NormalizeDiscountCodes(request.OrderDiscountCodes);
                    if (normalizedOrderCodesForPlan.Count > 0 || HasPromotions(loadedOrders))
                    {
                        var discountProductIds = loadedOrders
                            .SelectMany(o => o.LineItems ?? [])
                            .Where(li => li.ProductId.HasValue)
                            .Select(li => li.ProductId!.Value)
                            .Concat(request.ProductsToAdd.Select(p => p.ProductId))
                            .Distinct()
                            .ToList();
                        preloadedDiscountProducts = await LoadDiscountContextProductsAsync(db, discountProductIds, cancellationToken);

                        var discountWarehouseIds = loadedOrders
                            .Select(o => o.WarehouseId)
                            .Concat(request.ProductsToAdd.Select(p => p.WarehouseId))
                            .Concat(request.CustomItems.Where(c => c.WarehouseId.HasValue).Select(c => c.WarehouseId!.Value))
                            .Append(fallbackDigitalWarehouseId)
                            .Append(fallbackNonPhysicalWarehouse?.Id ?? Guid.Empty)
                            .Where(id => id != Guid.Empty)
                            .Distinct()
                            .ToList();
                        preloadedWarehouseSuppliers = await LoadWarehouseSuppliersAsync(db, discountWarehouseIds, cancellationToken);
                    }

                    return (string?)null;
                });

                planScope.Complete();
            }

            if (!string.IsNullOrWhiteSpace(planningFailure) || planInvoice == null)
            {
                return OperationResult<EditInvoiceResultDto>.Fail(planningFailure ?? "Invoice not found");
            }

            // Phase 2: Execute price resolution, detached edit mutations, external tax HTTP calls, and discount
            // validation/calculation COMPLETELY OUTSIDE any open EFCoreScope so SQLite write locks are never held across I/O.
            await RestoreQuotedLineTaxAsync(planInvoice, effectiveStoreCurrency, cancellationToken);
            var discountsBefore = InvoiceDiscountSnapshot.Take(planInvoice, planOrders);
            var plannedEditCurrency = string.IsNullOrWhiteSpace(planInvoice.CurrencyCode)
                ? effectiveStoreCurrency
                : planInvoice.CurrencyCode;
            if (plannedProductsForPricing.Count > 0)
            {
                var audience = await ResolvePricingAudienceAsync(planInvoice, cancellationToken);
                // A tier price is for the quantity of the line, as in checkout, so two lines of one product can cost different prices
                foreach (var (productId, salePricing, quantity) in plannedProductsForPricing.DistinctBy(p => (p.ProductId, p.Quantity)))
                {
                    addedProductPrices[(productId, quantity)] = await ResolveAddedProductPriceAsync(
                        planInvoice,
                        productId,
                        salePricing,
                        quantity,
                        plannedEditCurrency,
                        effectiveStoreCurrency,
                        editRuntimeSettings?.Merchello.PricesIncludeTax ?? _settings.PricesIncludeTax,
                        audience,
                        cancellationToken);
                }
            }

            var editReturnToStockById = new Dictionary<Guid, bool>();
            foreach (var editItem in request.LineItems)
            {
                if (editItem.Quantity.HasValue)
                {
                    editReturnToStockById[editItem.Id] = editItem.ShouldReturnToStock;
                }
            }

            var removeReturnToStockById = deduplicatedRemovedLineItems
                .ToDictionary(r => r.Id, r => r.ShouldReturnToStock);

            // 2a. Apply line item updates (quantity changes, discounts) to detached plan graph
            foreach (var editItem in request.LineItems)
            {
                var lineItem = planOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .FirstOrDefault(li => li.Id == editItem.Id);

                if (lineItem == null)
                {
                    logger.LogWarning("Line item {LineItemId} not found for edit", editItem.Id);
                    continue;
                }

                if (editItem.Quantity.HasValue && editItem.Quantity.Value != lineItem.Quantity)
                {
                    var oldQty = lineItem.Quantity;
                    var newQty = editItem.Quantity.Value;
                    lineItem.Quantity = newQty;
                    lineItem.DateUpdated = DateTime.UtcNow;
                    changes.Add($"Changed quantity of {lineItem.Name} from {oldQty} to {newQty}");

                    var addonChildren = planOrders
                        .SelectMany(o => o.LineItems ?? [])
                        .Where(li => li.IsAddonLinkedToParent(lineItem))
                        .ToList();

                    foreach (var addonChild in addonChildren)
                    {
                        addonChild.Quantity = newQty;
                        addonChild.DateUpdated = DateTime.UtcNow;
                    }
                }

                if (editItem.ShouldRemoveDiscount && editItem.Discount == null)
                {
                    var existingDiscounts = planOrders
                        .SelectMany(o => o.LineItems ?? [])
                        .Where(li => li.LineItemType == LineItemType.Discount && IsDiscountLinkedToLineItem(li, lineItem))
                        .ToList();

                    foreach (var existingDiscount in existingDiscounts)
                    {
                        var removedPromoId = TryGetLineItemDiscountId(existingDiscount);
                        if (removedPromoId.HasValue)
                        {
                            removedDiscountUsageIds.Add(removedPromoId.Value);
                        }

                        var discountOrder = planOrders.First(o => o.LineItems?.Contains(existingDiscount) == true);
                        discountOrder.LineItems?.Remove(existingDiscount);
                        changes.Add($"Removed discount from {lineItem.Name}");
                    }
                }

                if (editItem.Discount != null)
                {
                    var itemTotal = currencyService.Round(lineItem.Amount * lineItem.Quantity, plannedEditCurrency);
                    var rawDiscountAmount = CalculateDiscountAmount(editItem.Discount, lineItem.Amount, lineItem.Quantity, plannedEditCurrency, capAtItemTotal: false);
                    var discountAmount = Math.Min(Math.Max(0m, rawDiscountAmount), itemTotal);
                    if (rawDiscountAmount > itemTotal)
                    {
                        warnings.Add("Discount capped at item value");
                    }
                    if (discountAmount > 0)
                    {
                        var existingDiscounts = planOrders
                            .SelectMany(o => o.LineItems ?? [])
                            .Where(li => li.LineItemType == LineItemType.Discount && IsDiscountLinkedToLineItem(li, lineItem))
                            .ToList();

                        foreach (var existingDiscount in existingDiscounts)
                        {
                            var removedPromoId = TryGetLineItemDiscountId(existingDiscount);
                            if (removedPromoId.HasValue)
                            {
                                removedDiscountUsageIds.Add(removedPromoId.Value);
                            }

                            var discountOrder = planOrders.First(o => o.LineItems?.Contains(existingDiscount) == true);
                            discountOrder.LineItems?.Remove(existingDiscount);
                        }

                        var order2 = planOrders.First(o => o.LineItems?.Contains(lineItem) == true);
                        var discountDisplayName = string.IsNullOrWhiteSpace(editItem.Discount.DisplayName)
                            ? editItem.Discount.Reason?.Trim()
                            : editItem.Discount.DisplayName.Trim();

                        var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                            name: discountDisplayName ?? "Discount",
                            sku: $"DISCOUNT-{lineItem.Sku}",
                            amount: -discountAmount,
                            dependantLineItemSku: lineItem.Sku,
                            orderId: order2.Id,
                            extendedData: new Dictionary<string, object>
                            {
                                [Constants.ExtendedDataKeys.DiscountValueType] = editItem.Discount.Type.ToString(),
                                [Constants.ExtendedDataKeys.DiscountValue] = editItem.Discount.Value,
                                [Constants.ExtendedDataKeys.VisibleToCustomer] = editItem.Discount.IsVisibleToCustomer
                            });
                        discountLineItem.SetParentLineItemId(lineItem.Id);

                        if (!string.IsNullOrWhiteSpace(editItem.Discount.Reason))
                        {
                            discountLineItem.ExtendedData[Constants.ExtendedDataKeys.Reason] = editItem.Discount.Reason.Trim();
                        }

                        order2.LineItems ??= [];
                        order2.LineItems.Add(discountLineItem);

                        var discountDisplay = editItem.Discount.Type == DiscountValueType.Percentage
                            ? $"{editItem.Discount.Value}%"
                            : currencyService.FormatAmount(editItem.Discount.Value, plannedEditCurrency);
                        changes.Add($"Applied {discountDisplay} discount to {lineItem.Name}");
                    }
                }
            }

            // 2b. Process removed line items on detached plan graph
            foreach (var removal in deduplicatedRemovedLineItems)
            {
                var lineItem = planOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .FirstOrDefault(li => li.Id == removal.Id);

                if (lineItem == null)
                {
                    continue;
                }

                if (!removal.ShouldReturnToStock && lineItem.ProductId.HasValue)
                {
                    changes.Add($"Removed {lineItem.Name} (stock not returned - marked as damaged/faulty)");
                }

                var dependentItems = planOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .Where(li =>
                        (li.LineItemType == LineItemType.Discount && IsDiscountLinkedToLineItem(li, lineItem))
                        || li.IsAddonLinkedToParent(lineItem))
                    .ToList();

                foreach (var dependentItem in dependentItems)
                {
                    if (dependentItem.LineItemType == LineItemType.Discount)
                    {
                        var removedPromoId = TryGetLineItemDiscountId(dependentItem);
                        if (removedPromoId.HasValue)
                        {
                            removedDiscountUsageIds.Add(removedPromoId.Value);
                        }
                    }

                    var dependentOrder = planOrders.First(o => o.LineItems?.Contains(dependentItem) == true);
                    dependentOrder.LineItems?.Remove(dependentItem);
                    if (dependentItem.LineItemType == LineItemType.Addon)
                    {
                        changes.Add($"  - Removed add-on: {dependentItem.Name}");
                    }
                }

                var itemOrder = planOrders.First(o => o.LineItems?.Contains(lineItem) == true);
                itemOrder.LineItems?.Remove(lineItem);
                changes.Add($"Removed {lineItem.Name}");
            }

            // 2c. Remove order-level discounts (coupons, etc.)
            foreach (var discountId in request.RemovedOrderDiscounts)
            {
                var discount = planOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .FirstOrDefault(li => li.Id == discountId && li.LineItemType == LineItemType.Discount);

                if (discount != null)
                {
                    var removedDiscountId = TryGetLineItemDiscountId(discount);
                    var discountOrder = planOrders.First(o => o.LineItems?.Contains(discount) == true);
                    discountOrder.LineItems?.Remove(discount);
                    changes.Add($"Removed order discount: {discount.Name}");
                    if (removedDiscountId.HasValue)
                    {
                        removedDiscountUsageIds.Add(removedDiscountId.Value);
                    }
                }
            }

            // 2d. Add products (tax provider calls happen here, OUTSIDE any EFCoreScope)
            if (request.ProductsToAdd.Any())
            {
                var digitalProductIds = precomputedDigitalProductIds ?? [];
                var digitalProductsToAdd = request.ProductsToAdd
                    .Where(p => digitalProductIds.Contains(p.ProductId))
                    .ToList();
                var physicalProductsToAdd = request.ProductsToAdd
                    .Where(p => !digitalProductIds.Contains(p.ProductId))
                    .ToList();

                if (physicalProductsToAdd.Count > 0)
                {
                    var groupingResult = precomputedGroupingResult ?? new OrderGroupingResult { Groups = [] };
                    var productLineItemMap = precomputedProductLineItemMap ?? [];

                    foreach (var group in groupingResult.Groups)
                    {
                        var warehouseId = group.WarehouseId ?? Guid.Empty;
                        var selectionKey = group.SelectedShippingOptionId ?? string.Empty;

                        Shipping.Extensions.SelectionKeyExtensions.TryParse(selectionKey, out var parsedOptionId, out var providerKey, out var serviceCode);
                        var shippingOptionId = parsedOptionId ?? Guid.Empty;

                        var targetOrder = planOrders.FirstOrDefault(o =>
                            IsMatchingOrderForShipping(o, warehouseId, shippingOptionId, providerKey, serviceCode));
                        var groupShippingCost = ResolveGroupShippingCost(group, planInvoice, effectiveStoreCurrency);
                        var createdNewOrder = false;

                        if (targetOrder == null)
                        {
                            var selectedOptionInfo = group.AvailableShippingOptions
                                .FirstOrDefault(so => so.SelectionKey == selectionKey);
                            var shippingOptionName = selectedOptionInfo?.ServiceName ?? selectedOptionInfo?.Name ?? "shipping";

                            targetOrder = orderFactory.Create(planInvoice.Id, warehouseId, shippingOptionId, shippingCost: groupShippingCost);
                            targetOrder.ShippingProviderKey = providerKey;
                            targetOrder.ShippingServiceCode = serviceCode;
                            if (shippingOptionId == Guid.Empty && selectedOptionInfo != null)
                            {
                                targetOrder.ShippingServiceName = selectedOptionInfo.ServiceName ?? selectedOptionInfo.Name;
                            }
                            targetOrder.LineItems = [];
                            planOrders.Add(targetOrder);
                            changes.Add($"Created new order for products with {shippingOptionName}");
                            createdNewOrder = true;
                        }

                        if (createdNewOrder && groupShippingCost > 0)
                        {
                            changes.Add($"  + Shipping added: {currencyService.FormatAmount(groupShippingCost, plannedEditCurrency)}");
                        }

                        targetOrder.LineItems ??= [];

                        foreach (var groupLineItem in group.LineItems)
                        {
                            if (!productLineItemMap.TryGetValue(groupLineItem.LineItemId, out var productDto))
                            {
                                productDto = physicalProductsToAdd.FirstOrDefault(p => p.ProductId == groupLineItem.LineItemId);
                            }

                            if (productDto != null)
                            {
                                var allocatedQuantity = groupLineItem.Quantity > 0 ? groupLineItem.Quantity : productDto.Quantity;
                                preloadedProductsById.TryGetValue(productDto.ProductId, out var preloadedProduct);
                                var addProductResult = await AddProductLineItemAsync(
                                    db: null,
                                    planInvoice,
                                    targetOrder,
                                    productDto,
                                    allocatedQuantity,
                                    planInvoice.ShippingAddress,
                                    plannedEditCurrency,
                                    effectiveStoreCurrency,
                                    changes,
                                    addedProductPrices,
                                    cancellationToken,
                                    preloadedProduct: preloadedProduct,
                                    preloadedOriginAddress: preloadedOriginAddress);
                                if (!addProductResult.Success)
                                {
                                    return OperationResult<EditInvoiceResultDto>.Fail(addProductResult.ErrorMessage!);
                                }
                            }
                        }
                    }
                }

                if (digitalProductsToAdd.Count > 0)
                {
                    var targetDigitalOrder = planOrders.FirstOrDefault(o =>
                            CanEditOrder(o) &&
                            string.Equals(o.ShippingProviderKey, "digital", StringComparison.OrdinalIgnoreCase))
                        ?? planOrders.FirstOrDefault(CanEditOrder);

                    if (targetDigitalOrder == null)
                    {
                        if (fallbackDigitalWarehouseId == Guid.Empty)
                        {
                            return OperationResult<EditInvoiceResultDto>.Fail("No warehouse available for digital order creation.");
                        }

                        targetDigitalOrder = orderFactory.Create(planInvoice.Id, fallbackDigitalWarehouseId, Guid.Empty, shippingCost: 0m);
                        targetDigitalOrder.ShippingProviderKey = "digital";
                        targetDigitalOrder.ShippingServiceCode = "digital";
                        targetDigitalOrder.ShippingServiceName = "Digital delivery";
                        targetDigitalOrder.LineItems = [];
                        planOrders.Add(targetDigitalOrder);
                        changes.Add("Created digital delivery order");
                    }

                    targetDigitalOrder.LineItems ??= [];
                    foreach (var digitalProductDto in digitalProductsToAdd)
                    {
                        preloadedProductsById.TryGetValue(digitalProductDto.ProductId, out var preloadedDigitalProduct);
                        var addDigitalResult = await AddProductLineItemAsync(
                            db: null,
                            planInvoice,
                            targetDigitalOrder,
                            digitalProductDto,
                            digitalProductDto.Quantity,
                            planInvoice.ShippingAddress,
                            plannedEditCurrency,
                            effectiveStoreCurrency,
                            changes,
                            addedProductPrices,
                            cancellationToken,
                            preloadedProduct: preloadedDigitalProduct,
                            preloadedOriginAddress: preloadedOriginAddress);
                        if (!addDigitalResult.Success)
                        {
                            return OperationResult<EditInvoiceResultDto>.Fail(addDigitalResult.ErrorMessage!);
                        }
                    }
                }
            }

            // 2e. Add custom items (geographic tax lookups happen here, OUTSIDE any EFCoreScope)
            if (request.CustomItems.Any())
            {
                var physicalItems = request.CustomItems
                    .Where(c => c.IsPhysicalProduct && c.WarehouseId.HasValue)
                    .ToList();
                var nonPhysicalItems = request.CustomItems
                    .Where(c => !c.IsPhysicalProduct || !c.WarehouseId.HasValue)
                    .ToList();

                var physicalItemGroups = physicalItems.GroupBy(c => (c.WarehouseId!.Value, c.ShippingOptionId ?? Guid.Empty));
                foreach (var group in physicalItemGroups)
                {
                    var warehouseId = group.Key.Item1;
                    var shippingOptionId = group.Key.Item2;

                    var targetOrder = planOrders.FirstOrDefault(o =>
                        IsMatchingOrderForShipping(o, warehouseId, shippingOptionId, providerKey: null, serviceCode: null));

                    if (targetOrder == null)
                    {
                        decimal resolvedShippingCost = 0m;
                        string? resolvedProviderKey = null;
                        string? resolvedServiceName = null;

                        if (shippingOptionId != Guid.Empty)
                        {
                            if (!preloadedShippingOptionsByKey.TryGetValue((warehouseId, shippingOptionId), out var shippingOption))
                            {
                                return OperationResult<EditInvoiceResultDto>.Fail("Shipping option not found for warehouse");
                            }

                            resolvedProviderKey = shippingOption.ProviderKey;
                            resolvedServiceName = shippingOption.Name;
                            (resolvedShippingCost, _) = await ResolvePhysicalCustomItemShippingCostAsync(
                                db: null!,
                                planInvoice,
                                warehouseId,
                                shippingOptionId,
                                effectiveStoreCurrency,
                                cancellationToken,
                                shippingOption);
                        }

                        targetOrder = orderFactory.Create(planInvoice.Id, warehouseId, shippingOptionId, shippingCost: resolvedShippingCost);
                        targetOrder.ShippingProviderKey = resolvedProviderKey;
                        targetOrder.ShippingServiceName = resolvedServiceName;
                        targetOrder.LineItems = [];
                        planOrders.Add(targetOrder);

                        if (shippingOptionId == Guid.Empty)
                        {
                            changes.Add("Created new order for custom items with no shipping");
                        }
                        else
                        {
                            changes.Add($"Created new order for custom items with {resolvedServiceName} shipping");
                        }
                    }

                    targetOrder.LineItems ??= [];

                    foreach (var customItem in group)
                    {
                        TaxGroup? preloadedTaxGroup = customItem.TaxGroupId.HasValue &&
                            preloadedTaxGroupsById.TryGetValue(customItem.TaxGroupId.Value, out var tg)
                            ? tg
                            : null;
                        var lineItem = await CreateCustomLineItemAsync(
                            db: null,
                            targetOrder.Id,
                            customItem,
                            planInvoice.ShippingAddress,
                            cancellationToken,
                            preloadedTaxGroup: preloadedTaxGroup,
                            preloadedOriginAddress: preloadedOriginAddress);
                        targetOrder.LineItems.Add(lineItem);
                        changes.Add($"Added custom item: {customItem.Name}");

                        var addonLineItems = CreateCustomAddonLineItems(
                            targetOrder.Id,
                            lineItem.Sku ?? string.Empty,
                            lineItem.Id,
                            customItem,
                            lineItem.IsTaxable,
                            lineItem.TaxRate,
                            lineItem.TaxGroupId);
                        foreach (var addonLineItem in addonLineItems)
                        {
                            targetOrder.LineItems.Add(addonLineItem);
                            changes.Add($"  + Add-on: {addonLineItem.Name}");
                        }
                    }
                }

                if (nonPhysicalItems.Any())
                {
                    var targetOrder = planOrders.FirstOrDefault(CanEditOrder) ?? planOrders.FirstOrDefault();

                    if (targetOrder == null)
                    {
                        if (fallbackNonPhysicalWarehouse == null || !fallbackNonPhysicalWarehouse.ShippingOptions.Any())
                        {
                            return OperationResult<EditInvoiceResultDto>.Fail("No warehouse or shipping option configured");
                        }

                        var fallbackOpt = fallbackNonPhysicalWarehouse.ShippingOptions.OrderBy(so => so.Id).First();
                        targetOrder = orderFactory.Create(
                            planInvoice.Id, fallbackNonPhysicalWarehouse.Id, fallbackOpt.Id, shippingCost: 0);
                        targetOrder.LineItems = [];
                        planOrders.Add(targetOrder);
                        changes.Add("Created new order for non-physical custom items");
                    }

                    targetOrder.LineItems ??= [];

                    foreach (var customItem in nonPhysicalItems)
                    {
                        TaxGroup? preloadedTaxGroup = customItem.TaxGroupId.HasValue &&
                            preloadedTaxGroupsById.TryGetValue(customItem.TaxGroupId.Value, out var tg)
                            ? tg
                            : null;
                        var lineItem = await CreateCustomLineItemAsync(
                            db: null,
                            targetOrder.Id,
                            customItem,
                            planInvoice.ShippingAddress,
                            cancellationToken,
                            preloadedTaxGroup: preloadedTaxGroup,
                            preloadedOriginAddress: preloadedOriginAddress);
                        targetOrder.LineItems.Add(lineItem);
                        changes.Add($"Added custom item: {customItem.Name}");

                        var addonLineItems = CreateCustomAddonLineItems(
                            targetOrder.Id,
                            lineItem.Sku ?? string.Empty,
                            lineItem.Id,
                            customItem,
                            lineItem.IsTaxable,
                            lineItem.TaxRate,
                            lineItem.TaxGroupId);
                        foreach (var addonLineItem in addonLineItems)
                        {
                            targetOrder.LineItems.Add(addonLineItem);
                            changes.Add($"  + Add-on: {addonLineItem.Name}");
                        }
                    }
                }
            }

            // The invoice's own tax basis follows its lines, before new discounts are worked out in it.
            planInvoice.AlignPricesIncludeTax(planOrders.SelectMany(o => o.LineItems ?? []).ToList(), currencyService);

            // The discounts already on the invoice follow its edited lines.
            var recalculatedDiscounts = await RecalculateDiscountsAsync(
                planInvoice,
                planOrders,
                discountsBefore,
                GetEditedDiscountLines(planOrders, discountsBefore),
                planOrders.SelectMany(o => o.LineItems ?? []).Where(li => li.LineItemType == LineItemType.Discount).ToList(),
                effectiveStoreCurrency,
                editRuntimeSettings?.Merchello.DiscountSelectionMode ?? _settings.DiscountSelectionMode,
                preloadedDiscountProducts,
                preloadedWarehouseSuppliers,
                cancellationToken);
            foreach (var removedDiscount in recalculatedDiscounts.Removed)
            {
                planOrders.First(o => o.LineItems?.Contains(removedDiscount) == true).LineItems!.Remove(removedDiscount);
                if (TryGetLineItemDiscountId(removedDiscount) is { } removedDiscountId)
                {
                    removedDiscountUsageIds.Add(removedDiscountId);
                }
            }

            foreach (var addedDiscount in recalculatedDiscounts.Added)
            {
                planOrders.First(o => o.LineItems?.Any(li => li.Id == addedDiscount.GetParentLineItemId()) == true).LineItems!.Add(addedDiscount);
            }

            warnings.AddRange(recalculatedDiscounts.Warnings);
            changes.AddRange(recalculatedDiscounts.Changes);

            // 2f. Add new order-level discounts
            if (request.OrderDiscounts.Any())
            {
                var targetOrder = planOrders.FirstOrDefault(CanEditOrder) ?? planOrders.FirstOrDefault();
                if (targetOrder == null)
                {
                    return OperationResult<EditInvoiceResultDto>.Fail("No order found to attach discount to");
                }

                var currentSubTotal = SumOrder(discountsBefore, GetEditedDiscountLines(planOrders, discountsBefore), planInvoice.PricesIncludeTax, plannedEditCurrency);

                foreach (var orderDiscount in request.OrderDiscounts)
                {
                    var discountAmount = CalculateNewOrderDiscount(orderDiscount, currentSubTotal, plannedEditCurrency);

                    var discountDisplayName = string.IsNullOrWhiteSpace(orderDiscount.DisplayName)
                        ? orderDiscount.Reason?.Trim()
                        : orderDiscount.DisplayName.Trim();

                    var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                        name: discountDisplayName ?? "Order Discount",
                        sku: $"ORDERDISCOUNT-{DateTime.UtcNow.Ticks}",
                        amount: -discountAmount,
                        orderId: targetOrder.Id,
                        extendedData: new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.DiscountValueType] = orderDiscount.Type.ToString(),
                            [Constants.ExtendedDataKeys.DiscountValue] = orderDiscount.Value,
                            [Constants.ExtendedDataKeys.VisibleToCustomer] = orderDiscount.IsVisibleToCustomer
                        });

                    if (!string.IsNullOrWhiteSpace(orderDiscount.Reason))
                    {
                        discountLineItem.ExtendedData[Constants.ExtendedDataKeys.Reason] = orderDiscount.Reason.Trim();
                    }

                    targetOrder.LineItems ??= [];
                    targetOrder.LineItems.Add(discountLineItem);

                    var discountDisplay = orderDiscount.Type == DiscountValueType.Percentage
                        ? $"{orderDiscount.Value}%"
                        : currencyService.FormatAmount(discountAmount, plannedEditCurrency);
                    changes.Add($"Added order discount: {(discountDisplayName ?? "Order Discount")} ({discountDisplay} off)");
                }
            }

            // 2g. Update per-order shipping costs
            foreach (var shippingUpdate in request.OrderShippingUpdates)
            {
                var order = planOrders.FirstOrDefault(o => o.Id == shippingUpdate.OrderId);
                var roundedShippingCost = currencyService.Round(shippingUpdate.ShippingCost, plannedEditCurrency);
                if (order != null && order.ShippingCost != roundedShippingCost)
                {
                    var oldCost = order.ShippingCost;
                    order.ShippingCost = roundedShippingCost;
                    changes.Add($"Changed shipping for order from {currencyService.FormatAmount(oldCost, plannedEditCurrency)} to {currencyService.FormatAmount(roundedShippingCost, plannedEditCurrency)}");
                }
            }

            // 2h. Apply promotional discount codes OUTSIDE write scope (runs discountEngine/discountService cleanly)
            var normalizedOrderDiscountCodes = NormalizeDiscountCodes(request.OrderDiscountCodes);
            if (normalizedOrderDiscountCodes.Count > 0)
            {
                var (success, errorMessage) = await ApplyPromotionalDiscountCodesAsync(
                    planInvoice,
                    planOrders,
                    GetEditedDiscountLines(planOrders, discountsBefore),
                    normalizedOrderDiscountCodes,
                    effectiveStoreCurrency,
                    editRuntimeSettings?.Merchello.DiscountSelectionMode ?? _settings.DiscountSelectionMode,
                    changes,
                    appliedDiscountUsages,
                    cancellationToken,
                    preloadedDiscountProducts,
                    preloadedWarehouseSuppliers);

                if (!success)
                {
                    return OperationResult<EditInvoiceResultDto>.Fail(errorMessage ?? "Failed to apply discount code.");
                }
            }

            // 2i. Handle tax removal (VAT exemption)
            var effectiveIsTaxExempt = request.ShouldRemoveTax || IsInvoiceTaxExempt(planInvoice);
            if (request.ShouldRemoveTax)
            {
                RemoveTaxFromLines(planInvoice, planOrders.SelectMany(o => o.LineItems ?? []).ToList());
                planInvoice.ExtendedData[Constants.ExtendedDataKeys.IsTaxExempt] = true;
                changes.Add("Removed tax (VAT exemption)");
            }

            // 2j. Authoritatively recalculate totals & external taxes OUTSIDE any EFCoreScope
            var recalcError = await RecalculateInvoiceTotalsAsync(
                planInvoice,
                planOrders,
                effectiveStoreCurrency,
                cancellationToken,
                isTaxExempt: effectiveIsTaxExempt,
                preloadedOriginAddress: preloadedOriginAddress);
            if (!string.IsNullOrWhiteSpace(recalcError))
            {
                return OperationResult<EditInvoiceResultDto>.Fail(recalcError);
            }

            if (parameters.ExpectedTotal is { } expectedTotal && planInvoice.Total != expectedTotal)
            {
                return OperationResult<EditInvoiceResultDto>.Fail(
                    $"The order would come to {currencyService.FormatAmount(planInvoice.Total, plannedEditCurrency)} " +
                    $"instead of {currencyService.FormatAmount(expectedTotal, plannedEditCurrency)}.");
            }

            ApplyPricingRateToStoreAmounts(planInvoice, planOrders);

            // Only remove DiscountUsage for discounts that no longer have ANY remaining line items on this invoice
            if (removedDiscountUsageIds.Count > 0)
            {
                var remainingDiscountIdsOnInvoice = planOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .Where(li => li.LineItemType == LineItemType.Discount)
                    .Select(TryGetLineItemDiscountId)
                    .Where(id => id.HasValue)
                    .Select(id => id!.Value)
                    .ToHashSet();

                removedDiscountUsageIds.RemoveAll(id => remainingDiscountIdsOnInvoice.Contains(id));
            }

            // Phase 3: Reserve net stock increases OUTSIDE any EFCoreScope so inventory mutations never nest inside a write scope.
            HashSet<(Guid ProductId, Guid WarehouseId)> trackedStockKeys = [];
            List<(Guid ProductId, Guid WarehouseId, int Quantity)> reservedBeforeScope = [];
            Dictionary<(Guid ProductId, Guid WarehouseId), int> preReservedByKey = [];

            async Task CompensatePreScopeReservationsAsync()
            {
                foreach (var reserved in reservedBeforeScope)
                {
                    try
                    {
                        await inventoryService.ReleaseReservationAsync(
                            reserved.ProductId,
                            reserved.WarehouseId,
                            reserved.Quantity,
                            CancellationToken.None);
                    }
                    catch (Exception compEx)
                    {
                        logger.LogError(
                            compEx,
                            "Failed to compensate pre-scope stock reservation for product {ProductId} at warehouse {WarehouseId} (qty {Quantity}) during invoice {InvoiceId} edit",
                            reserved.ProductId,
                            reserved.WarehouseId,
                            reserved.Quantity,
                            invoiceId);
                    }
                }
            }

            var editCommitted = false;
            OperationResult<EditInvoiceResultDto> result;

            try
            {
                foreach (var ((productId, warehouseId), (delta, productName)) in plannedStockDeltas)
                {
                    var isTracked = await inventoryService.IsStockTrackedAsync(productId, warehouseId, cancellationToken);
                    if (!isTracked)
                    {
                        continue;
                    }

                    trackedStockKeys.Add((productId, warehouseId));

                    if (delta > 0)
                    {
                        var availableStock = await inventoryService.GetAvailableStockAsync(productId, warehouseId, cancellationToken);
                        if (availableStock < delta)
                        {
                            await CompensatePreScopeReservationsAsync();
                            return OperationResult<EditInvoiceResultDto>.Fail(
                                $"Insufficient stock for '{productName}'. Available: {availableStock}, Additional needed: {delta}");
                        }

                        var reserveResult = await inventoryService.ReserveStockAsync(productId, warehouseId, delta, cancellationToken);
                        if (!reserveResult.ResultObject)
                        {
                            await CompensatePreScopeReservationsAsync();
                            var error = reserveResult.Messages.FirstOrDefault()?.Message ?? "Failed to reserve stock";
                            return OperationResult<EditInvoiceResultDto>.Fail(error);
                        }

                        reservedBeforeScope.Add((productId, warehouseId, delta));
                        preReservedByKey[(productId, warehouseId)] = preReservedByKey.GetValueOrDefault((productId, warehouseId)) + delta;
                    }
                }

                // Phase 4: Short write EFCoreScope (ZERO external HTTP calls, ZERO nested EFCoreScopes).
                // Hold DiscountUsageLocks (strictly after InvoicePaymentLocks) across usage limit checks and commit.
                var appliedDiscountIds = appliedDiscountUsages
                    .Select(u => u.DiscountId)
                    .Distinct()
                    .OrderBy(id => id)
                    .ToList();

                using var discountUsageLockLease = appliedDiscountIds.Count > 0
                    ? await DiscountUsageLocks.AcquireLocksAsync(appliedDiscountIds, cancellationToken)
                    : null;

                var finalPlanOrdersById = planOrders.ToDictionary(o => o.Id);
                var finalPlanLinesById = planOrders
                    .SelectMany(o => o.LineItems ?? [])
                    .ToDictionary(li => li.Id);

                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    result = await scope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var invoice = await db.Invoices
                            .Include(i => i.Orders)!
                            .ThenInclude(o => o.LineItems)
                            .Include(i => i.Orders)!
                            .ThenInclude(o => o.Shipments)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

                        if (invoice == null)
                        {
                            return OperationResult<EditInvoiceResultDto>.Fail("Invoice not found");
                        }

                        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
                        var storeCurrencyCode = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;
                        var orders = invoice.Orders?.ToList() ?? [];
                        var (canEdit, cannotEditReason) = CanEditInvoice(invoice, orders, currencyCode, storeCurrencyCode);

                        if (!canEdit)
                        {
                            return OperationResult<EditInvoiceResultDto>.Fail(cannotEditReason ?? "Invoice cannot be edited");
                        }

                        var currentSignature = BuildInvoiceLineStateSignature(invoice, orders);
                        if (!string.Equals(currentSignature, planStateSignature, StringComparison.Ordinal))
                        {
                            return OperationResult<EditInvoiceResultDto>.Fail(
                                "Invoice was modified concurrently. Please reload and try again.");
                        }

                        try
                        {
                            var trackedOrdersById = orders.ToDictionary(o => o.Id);
                            var trackedLineIds = orders.SelectMany(o => o.LineItems ?? []).Select(li => li.Id).ToHashSet();

                            // 4a. Update existing tracked orders and line items; remove deleted line items
                            foreach (var trackedOrder in orders)
                            {
                                var unreservedBefore = UnreservedStock.Get(trackedOrder);
                                var bundles = OrderBundles.Read(trackedOrder.ExtendedData);
                                bool IsTracked(Guid productId) => OrderBundles.GetParts(bundles, productId)
                                    .Any(part => trackedStockKeys.Contains((part.ProductId, trackedOrder.WarehouseId)));
                                if (finalPlanOrdersById.TryGetValue(trackedOrder.Id, out var planOrder))
                                {
                                    trackedOrder.ShippingCost = planOrder.ShippingCost;
                                    trackedOrder.ShippingCostInStoreCurrency = planOrder.ShippingCostInStoreCurrency;
                                    // The order can have changed since the plan was made, for example by its fulfilment provider
                                    trackedOrder.ExtendedData = ExtendedDataMerger.Merge(
                                        trackedOrder.ExtendedData,
                                        orderExtendedDataBefore.GetValueOrDefault(trackedOrder.Id, []),
                                        planOrder.ExtendedData);
                                }

                                var unreservedAfter = UnreservedStock.Get(trackedOrder);
                                var existingLines = (trackedOrder.LineItems ?? []).ToList();
                                foreach (var trackedLine in existingLines)
                                {
                                    var reservedQty = trackedLine.Quantity - unreservedBefore.GetValueOrDefault(trackedLine.Id);
                                    if (!finalPlanLinesById.TryGetValue(trackedLine.Id, out var planLine))
                                    {
                                        if (trackedLine.ProductId.HasValue &&
                                            OrderGoods.HoldsStock(trackedLine) &&
                                            reservedQty > 0 &&
                                            removeReturnToStockById.GetValueOrDefault(trackedLine.Id, false))
                                        {
                                            AddActualStockDelta(bundles, trackedLine.ProductId.Value, trackedOrder.WarehouseId, -reservedQty, trackedLine.Name ?? "Product");
                                            if (IsTracked(trackedLine.ProductId.Value))
                                            {
                                                changes.Add($"Returned {reservedQty} units of {trackedLine.Name} to available stock");
                                            }
                                        }

                                        trackedOrder.LineItems?.Remove(trackedLine);
                                        db.LineItems.Remove(trackedLine);
                                        continue;
                                    }

                                    if (planLine.Quantity != trackedLine.Quantity)
                                    {
                                        var qtyDiff = planLine.Quantity - unreservedAfter.GetValueOrDefault(trackedLine.Id) - reservedQty;
                                        if (trackedLine.ProductId.HasValue && OrderGoods.HoldsStock(trackedLine))
                                        {
                                            if (qtyDiff > 0)
                                            {
                                                AddActualStockDelta(bundles, trackedLine.ProductId.Value, trackedOrder.WarehouseId, qtyDiff, trackedLine.Name ?? "Product");
                                                if (IsTracked(trackedLine.ProductId.Value))
                                                {
                                                    changes.Add($"Reserved {qtyDiff} additional units of {trackedLine.Name}");
                                                }
                                            }
                                            else if (qtyDiff < 0 && editReturnToStockById.GetValueOrDefault(trackedLine.Id, false))
                                            {
                                                AddActualStockDelta(bundles, trackedLine.ProductId.Value, trackedOrder.WarehouseId, qtyDiff, trackedLine.Name ?? "Product");
                                                if (IsTracked(trackedLine.ProductId.Value))
                                                {
                                                    changes.Add($"Returned {Math.Abs(qtyDiff)} units of {trackedLine.Name} to available stock");
                                                }
                                            }
                                        }

                                        trackedLine.Quantity = planLine.Quantity;
                                        trackedLine.DateUpdated = DateTime.UtcNow;
                                    }

                                    trackedLine.IsTaxable = planLine.IsTaxable;
                                    trackedLine.TaxRate = planLine.TaxRate;
                                    trackedLine.AmountInStoreCurrency = planLine.AmountInStoreCurrency;
                                    trackedLine.CostInStoreCurrency = planLine.CostInStoreCurrency;
                                    trackedLine.CopyPricesIncludeTaxFrom(planLine);
                                    if (trackedLine.LineItemType == LineItemType.Discount)
                                    {
                                        if (trackedLine.Amount != planLine.Amount &&
                                            planLine.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var discountValue))
                                        {
                                            trackedLine.ExtendedData[Constants.ExtendedDataKeys.DiscountValue] = discountValue;
                                        }

                                        trackedLine.CopyRestatedDiscountFrom(planLine);
                                    }
                                }
                            }

                            // 4b. Attach newly created orders and line items from Phase 2
                            foreach (var planOrder in planOrders)
                            {
                                if (!initialOrderIds.Contains(planOrder.Id))
                                {
                                    planOrder.InvoiceId = invoice.Id;
                                    planOrder.Invoice = invoice;
                                    planOrder.StoreId ??= invoice.StoreId;
                                    var newOrderLines = (planOrder.LineItems ?? []).ToList();
                                    foreach (var newLine in newOrderLines)
                                    {
                                        newLine.OrderId = planOrder.Id;
                                        newLine.Order = planOrder;
                                        if (newLine.LineItemType == LineItemType.Product &&
                                            newLine.ProductId.HasValue &&
                                            !IsDigitalLineItem(newLine))
                                        {
                                            AddActualStockDelta(
                                                addedBundles, newLine.ProductId.Value, planOrder.WarehouseId, newLine.Quantity, newLine.Name ?? "Product");
                                        }
                                    }

                                    OrderBundles.Add(planOrder, addedBundles);

                                    db.Orders.Add(planOrder);
                                    orders.Add(planOrder);
                                    invoice.Orders ??= [];
                                    invoice.Orders.Add(planOrder);
                                    foreach (var newLine in newOrderLines)
                                    {
                                        db.LineItems.Add(newLine);
                                    }
                                    continue;
                                }

                                if (!trackedOrdersById.TryGetValue(planOrder.Id, out var trackedOrder))
                                {
                                    continue;
                                }

                                trackedOrder.LineItems ??= [];
                                foreach (var planLine in planOrder.LineItems ?? [])
                                {
                                    if (initialLineItemIds.Contains(planLine.Id) || trackedLineIds.Contains(planLine.Id))
                                    {
                                        continue;
                                    }

                                    planLine.OrderId = trackedOrder.Id;
                                    planLine.Order = trackedOrder;
                                    trackedOrder.LineItems.Add(planLine);
                                    db.LineItems.Add(planLine);

                                    if (planLine.LineItemType == LineItemType.Product &&
                                        planLine.ProductId.HasValue &&
                                        !IsDigitalLineItem(planLine))
                                    {
                                        AddActualStockDelta(
                                            addedBundles, planLine.ProductId.Value, trackedOrder.WarehouseId, planLine.Quantity, planLine.Name ?? "Product");
                                    }
                                }

                                OrderBundles.Add(trackedOrder, addedBundles);
                            }

                            // Guard against concurrent modifications requiring more stock than was pre-reserved
                            foreach (var (key, (actualDelta, _)) in actualStockDeltas)
                            {
                                if (actualDelta <= 0)
                                {
                                    continue;
                                }

                                var wasTracked = trackedStockKeys.Contains(key);
                                var wasPlanned = plannedStockDeltas.ContainsKey(key);
                                if ((wasTracked && actualDelta > preReservedByKey.GetValueOrDefault(key, 0)) ||
                                    (!wasTracked && !wasPlanned))
                                {
                                    return OperationResult<EditInvoiceResultDto>.Fail(
                                        "Invoice was modified concurrently. Please reload and try again.");
                                }
                            }

                            // 4c. Copy authoritative precomputed invoice totals and tax lifecycle metadata
                            invoice.PricesIncludeTax = planInvoice.PricesIncludeTax;
                            invoice.SubTotal = planInvoice.SubTotal;
                            invoice.Discount = planInvoice.Discount;
                            invoice.AdjustedSubTotal = planInvoice.AdjustedSubTotal;
                            invoice.PaymentFee = planInvoice.PaymentFee;
                            invoice.Tax = planInvoice.Tax;
                            var totalBefore = invoice.Total;
                            invoice.Total = planInvoice.Total;
                            invoice.SubTotalInStoreCurrency = planInvoice.SubTotalInStoreCurrency;
                            invoice.DiscountInStoreCurrency = planInvoice.DiscountInStoreCurrency;
                            invoice.TaxInStoreCurrency = planInvoice.TaxInStoreCurrency;
                            invoice.PaymentFeeInStoreCurrency = planInvoice.PaymentFeeInStoreCurrency;
                            invoice.TotalInStoreCurrency = planInvoice.TotalInStoreCurrency;
                            // A payment can have started since the plan was made
                            invoice.ExtendedData = ExtendedDataMerger.Merge(invoice.ExtendedData, extendedDataBefore, planInvoice.ExtendedData);

                            var noteText = BuildEditNote(changes, request.EditReason);
                            invoice.Notes.Add(new InvoiceNote
                            {
                                DateCreated = DateTime.UtcNow,
                                AuthorId = authorId,
                                Author = authorName,
                                Description = noteText,
                                VisibleToCustomer = false
                            });

                            invoice.DateUpdated = DateTime.UtcNow;

                            // Reconcile PartiallyShipped orders that now have all remaining shippable units fulfilled
                            foreach (var trackedOrder in orders.Where(o => o.Status == OrderStatus.PartiallyShipped))
                            {
                                var shippedByLine = GetShippedQuantitiesByLineItem(trackedOrder);
                                var shippableLines = (trackedOrder.LineItems ?? [])
                                    .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom && !IsDigitalLineItem(li))
                                    .ToList();

                                if (shippableLines.Count > 0 &&
                                    shippableLines.Any(li => shippedByLine.GetValueOrDefault(li.Id, 0) > 0) &&
                                    shippableLines.All(li => shippedByLine.GetValueOrDefault(li.Id, 0) >= li.Quantity))
                                {
                                    var activeShipments = (trackedOrder.Shipments ?? [])
                                        .Where(s => s.Status != ShipmentStatus.Cancelled)
                                        .ToList();
                                    var allDelivered = activeShipments.Count > 0 &&
                                                       activeShipments.All(s => s.Status is ShipmentStatus.Delivered or ShipmentStatus.PickedUp);
                                    var nowUtc = DateTime.UtcNow;
                                    var oldStatus = trackedOrder.Status;
                                    var newStatus = allDelivered ? OrderStatus.Completed : OrderStatus.Shipped;
                                    trackedOrder.Status = newStatus;
                                    trackedOrder.ShippedDate ??= nowUtc;
                                    if (allDelivered)
                                    {
                                        trackedOrder.CompletedDate ??= nowUtc;
                                    }
                                    trackedOrder.DateUpdated = nowUtc;
                                    orderStatusTransitions.Add((trackedOrder, oldStatus, newStatus));
                                }
                            }

                            // 4d. Atomically remove deleted promotional discount usages AND decrement any linked bulk coupon redemptions
                            foreach (var removedDiscountId in removedDiscountUsageIds.Distinct())
                            {
                                await DiscountService.RemoveUsageAndReleaseBulkCouponInDbContextAsync(
                                    db,
                                    removedDiscountId,
                                    invoice.Id,
                                    logger,
                                    cancellationToken);
                            }

                            foreach (var (changedDiscountId, worth) in recalculatedDiscounts.UsageAmounts)
                            {
                                var usage = await db.DiscountUsages.FirstOrDefaultAsync(
                                    u => u.DiscountId == changedDiscountId && u.InvoiceId == invoice.Id, cancellationToken);
                                if (usage != null && !removedDiscountUsageIds.Contains(changedDiscountId))
                                {
                                    usage.Amount = worth;
                                }
                            }

                            // 4e. Atomically redeem bulk pool coupon codes (skipping master Discount.Code) AND enforce/stage
                            // DiscountUsage limits with DiscountCouponCodeId BEFORE SaveChangesAsync; any limit or coupon
                            // failure rolls back the entire edit transaction cleanly.
                            foreach (var usage in appliedDiscountUsages.OrderBy(u => u.DiscountId))
                            {
                                Guid? redeemedCouponCodeId = null;
                                if (usage.RequiresPoolCodeRedemption && !string.IsNullOrWhiteSpace(usage.Code))
                                {
                                    var normalizedBulkCode = usage.Code.Trim().ToUpperInvariant();
                                    var nowUtc = DateTime.UtcNow;

                                    redeemedCouponCodeId = await db.DiscountCouponCodes
                                        .AsNoTracking()
                                        .Where(c =>
                                            c.DiscountId == usage.DiscountId &&
                                            c.Code == normalizedBulkCode &&
                                            !c.IsRevoked &&
                                            c.RedemptionCount < c.MaxRedemptions &&
                                            (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= nowUtc))
                                        .Select(c => (Guid?)c.Id)
                                        .FirstOrDefaultAsync(cancellationToken);

                                    if (!redeemedCouponCodeId.HasValue)
                                    {
                                        return OperationResult<EditInvoiceResultDto>.Fail(
                                            $"Discount code '{usage.Code}' is no longer available (already redeemed, revoked, or expired).");
                                    }

                                    var redeemedCount = await db.DiscountCouponCodes
                                        .Where(c =>
                                            c.Id == redeemedCouponCodeId.Value &&
                                            !c.IsRevoked &&
                                            c.RedemptionCount < c.MaxRedemptions &&
                                            (c.ExpiresAtUtc == null || c.ExpiresAtUtc >= nowUtc))
                                        .ExecuteUpdateAsync(setters => setters
                                            .SetProperty(c => c.RedemptionCount, c => c.RedemptionCount + 1)
                                            .SetProperty(c => c.RedeemedByCustomerId, invoice.CustomerId != Guid.Empty ? (Guid?)invoice.CustomerId : null)
                                            .SetProperty(c => c.RedeemedInvoiceId, invoice.Id)
                                            .SetProperty(c => c.RedeemedAtUtc, nowUtc), cancellationToken);

                                    if (redeemedCount != 1)
                                    {
                                        return OperationResult<EditInvoiceResultDto>.Fail(
                                            $"Discount code '{usage.Code}' is no longer available (already redeemed, revoked, or expired).");
                                    }
                                }

                                var discountFirstOrderOnly = await db.Discounts
                                    .AsNoTracking()
                                    .Where(d => d.Id == usage.DiscountId)
                                    .Select(d => d.FirstOrderOnly)
                                    .FirstOrDefaultAsync(cancellationToken);

                                var staged = await DiscountService.TryStageUsageInDbContextAsync(
                                    db,
                                    usage.DiscountId,
                                    invoice.Id,
                                    invoice.CustomerId,
                                    invoice.BillingAddress?.Email,
                                    usage.Amount,
                                    usage.TotalUsageLimit,
                                    usage.PerCustomerUsageLimit,
                                    excludedInvoiceIds: null,
                                    logger,
                                    cancellationToken,
                                    discountCouponCodeId: redeemedCouponCodeId,
                                    firstOrderOnly: discountFirstOrderOnly,
                                    storeId: invoice.StoreId,
                                    basketId: invoice.BasketId,
                                    isDefaultStore: storeContext?.IsDefaultStore ?? true,
                                    shippingEmail: invoice.ShippingAddress?.Email);

                                if (!staged)
                                {
                                    var label = !string.IsNullOrWhiteSpace(usage.Code)
                                        ? usage.Code
                                        : (usage.DiscountName ?? usage.DiscountId.ToString());
                                    return OperationResult<EditInvoiceResultDto>.Fail(
                                        $"Discount '{label}' has reached its usage limit or has already been applied to this invoice.");
                                }
                            }

                            canBePaidByEdit = await PaidByEdit.CheckAsync(db, invoice, totalBefore, paymentService, cancellationToken);
                            await db.SaveChangesAsync(cancellationToken);
                            updatedInvoiceForNotification = invoice;
                            addedLineItemIds = orders
                                .SelectMany(o => o.LineItems ?? [])
                                .Select(li => li.Id)
                                .Where(id => !initialLineItemIds.Contains(id))
                                .ToList();

                            logger.LogInformation("Invoice {InvoiceId} edited: {Changes}", invoiceId, string.Join("; ", changes));

                            return OperationResult<EditInvoiceResultDto>.Ok(new EditInvoiceResultDto
                            {
                                IsSuccessful = true,
                                Warnings = warnings
                            });
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Failed to edit invoice {InvoiceId}", invoiceId);
                            return OperationResult<EditInvoiceResultDto>.Fail($"Failed to edit invoice: {ex.Message}");
                        }
                    });

                    // ONLY complete the ambient scope transaction when the edit succeeded.
                    if (result.Success && result.Data?.IsSuccessful == true)
                    {
                        scope.Complete();
                        editCommitted = true;
                    }
                }

                if (!editCommitted)
                {
                    await CompensatePreScopeReservationsAsync();
                    return result;
                }
            }
            catch
            {
                if (!editCommitted)
                {
                    await CompensatePreScopeReservationsAsync();
                }

                throw;
            }

            // Phase 5: Reconcile actual committed stock deltas against pre-scope reservations AFTER write scope commit.
            // Releases actual reductions AND refunds any unused pre-scope reservations if concurrent edits
            // meant writeScope consumed fewer units than planned (preventing double release & reservation leaks).
            var reconciledReleases = new List<(Guid ProductId, Guid WarehouseId, int Quantity, string ProductName)>();
            foreach (var key in trackedStockKeys)
            {
                var preReserved = preReservedByKey.GetValueOrDefault(key, 0);
                var hasActual = actualStockDeltas.TryGetValue(key, out var actualEntry);
                var actualDelta = hasActual ? actualEntry.Delta : 0;
                var releaseQty = preReserved - actualDelta;
                if (releaseQty > 0)
                {
                    var productName = hasActual
                        ? actualEntry.ProductName
                        : (plannedStockDeltas.TryGetValue(key, out var plannedEntry) ? plannedEntry.ProductName : "Product");
                    reconciledReleases.Add((key.ProductId, key.WarehouseId, releaseQty, productName));
                }
            }

            foreach (var (key, (actualDelta, productName)) in actualStockDeltas)
            {
                if (actualDelta >= 0 || trackedStockKeys.Contains(key) || plannedStockDeltas.ContainsKey(key))
                {
                    continue;
                }

                if (await inventoryService.IsStockTrackedAsync(key.ProductId, key.WarehouseId, cancellationToken))
                {
                    reconciledReleases.Add((key.ProductId, key.WarehouseId, Math.Abs(actualDelta), productName));
                }
            }

            foreach (var release in reconciledReleases)
            {
                try
                {
                    var releaseResult = await inventoryService.ReleaseReservationAsync(
                        release.ProductId,
                        release.WarehouseId,
                        release.Quantity,
                        CancellationToken.None);

                    if (!releaseResult.ResultObject)
                    {
                        warnings.Add($"Could not release stock reservation for {release.ProductName}");
                    }
                }
                catch (Exception releaseEx)
                {
                    logger.LogWarning(
                        releaseEx,
                        "Failed to release stock reservation for product {ProductId} at warehouse {WarehouseId} after invoice {InvoiceId} edit",
                        release.ProductId,
                        release.WarehouseId,
                        invoiceId);
                    warnings.Add($"Could not release stock reservation for {release.ProductName}");
                }
            }

            return result;
        }, cancellationToken);

        if (editResult.Success && editResult.Data?.IsSuccessful == true &&
            notificationPublisher != null && updatedInvoiceForNotification != null)
        {
            foreach (var (transitionOrder, oldStatus, newStatus) in orderStatusTransitions)
            {
                await notificationPublisher.PublishAsync(
                    new OrderStatusChangedNotification(transitionOrder, oldStatus, newStatus),
                    CancellationToken.None);
            }

            await notificationPublisher.PublishAsync(
                new InvoiceAggregateChangedNotification(
                    updatedInvoiceForNotification,
                    AggregateChangeType.Updated,
                    AggregateChangeSource.Invoice,
                    updatedInvoiceForNotification)
                {
                    AddedLineItemIds = addedLineItemIds
                },
                cancellationToken);

            if (canBePaidByEdit)
            {
                await PaidByEdit.PublishIfPaidAsync(efCoreScopeProvider, paymentService, notificationPublisher, invoiceId, logger);
            }
        }

        return editResult;
    }

    private static string BuildInvoiceLineStateSignature(Invoice invoice, IReadOnlyCollection<Order> orders)
    {
        var orderParts = orders
            .OrderBy(o => o.Id)
            .Select(o =>
            {
                var unreserved = UnreservedStock.Get(o);
                var lineParts = (o.LineItems ?? [])
                    .OrderBy(li => li.Id)
                    .Select(li => FormattableString.Invariant($"{li.Id:N}:{li.LineItemType}:{li.Quantity}:{li.Amount:F4}:{li.TaxRate:F4}") +
                                  (unreserved.TryGetValue(li.Id, out var units) ? FormattableString.Invariant($":U{units}") : string.Empty));
                var shipmentParts = (o.Shipments ?? [])
                    .OrderBy(s => s.Id)
                    .Select(s =>
                    {
                        var shipLines = (s.LineItems ?? [])
                            .OrderBy(li => li.Id)
                            .Select(li => FormattableString.Invariant($"{li.Id:N}:{li.Quantity}"));
                        return FormattableString.Invariant($"{s.Id:N}:{s.Status}:[{string.Join(",", shipLines)}]");
                    });
                return FormattableString.Invariant($"{o.Id:N}:{o.Status}:{o.ShippingCost:F4}:[{string.Join(",", lineParts)}]:S[{string.Join(",", shipmentParts)}]");
            });

        return FormattableString.Invariant($"{invoice.Total:F4}|{invoice.Tax:F4}|{string.Join("|", orderParts)}");
    }

    // ============================================
    // Private Helpers
    // ============================================

    /// <summary>
    /// Clears the tax rates of an invoice whose prices do not include tax. Prices with tax keep their rate, which tells
    /// how much tax an exempt buyer does not pay. Order discounts keep the amount they had with those rates.
    /// </summary>
    private static void RemoveTaxFromLines(Invoice invoice, IReadOnlyCollection<LineItem> lineItems)
    {
        if (invoice.PricesIncludeTax)
        {
            return;
        }

        foreach (var lineItem in lineItems.Where(li => li.LineItemType != LineItemType.Discount && li.IsTaxable))
        {
            lineItem.IsTaxable = false;
            lineItem.TaxRate = 0m;
        }

        foreach (var discount in lineItems.Where(li => li.LineItemType == LineItemType.Discount))
        {
            discount.SettleRestatedDiscount();
        }
    }

    private static bool CanEditOrder(Order order) =>
        order.Status is not (OrderStatus.Shipped or OrderStatus.Completed or OrderStatus.Cancelled);

    private static Dictionary<Guid, int> GetShippedQuantitiesByLineItem(Order order)
    {
        var result = new Dictionary<Guid, int>();
        var orderLineItems = order.LineItems ?? [];
        if (order.Status is OrderStatus.Shipped or OrderStatus.Completed)
        {
            foreach (var li in orderLineItems)
            {
                if (li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
                {
                    result[li.Id] = li.Quantity;
                }
            }

            return result;
        }

        foreach (var shipment in (order.Shipments ?? []).Where(s =>
                     s.Status is ShipmentStatus.Shipped or ShipmentStatus.Delivered or ShipmentStatus.PickedUp))
        {
            foreach (var sli in shipment.LineItems ?? [])
            {
                result[sli.Id] = result.GetValueOrDefault(sli.Id, 0) + sli.Quantity;
            }
        }

        // Goods that left with a "shipped" status of the provider, without a parcel, are gone as well.
        if (order.ExtendedData.ContainsKey(FulfilmentService.StatusAllocatedQuantitiesExtendedDataKey))
        {
            var goods = OrderGoods.Create(order, OrderBundles.Read(order.ExtendedData));
            foreach (var line in goods.All.Values.GroupBy(good => good.LineId))
            {
                var units = line.Max(good => (good.Taken + good.PerUnit - 1) / good.PerUnit);
                result[line.Key] = Math.Max(result.GetValueOrDefault(line.Key), units);
            }
        }

        // Propagate parent shipped quantities to linked add-on line items so add-ons cannot be independently
        // removed, reduced, or discounted after units of their parent product have shipped/been collected.
        var parentLines = orderLineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom)
            .ToList();
        foreach (var addon in orderLineItems.Where(li => li.LineItemType == LineItemType.Addon))
        {
            var parent = parentLines.FirstOrDefault(p => addon.IsAddonLinkedToParent(p));
            if (parent != null && result.TryGetValue(parent.Id, out var parentShippedQty) && parentShippedQty > 0)
            {
                result[addon.Id] = Math.Min(addon.Quantity, Math.Max(result.GetValueOrDefault(addon.Id, 0), parentShippedQty));
            }
        }

        return result;
    }

    /// <summary>
    /// The buyer of a gift card can have its code already, so the line of a card stays as it was bought.
    /// </summary>
    private static string? GetGiftCardEditError(List<Order> orders, EditInvoiceDto request)
    {
        var changed = orders
            .SelectMany(o => o.LineItems ?? [])
            .FirstOrDefault(li => li.LineItemType == LineItemType.GiftCard &&
                (request.RemovedLineItems.Any(r => r.Id == li.Id) ||
                 request.LineItems.Any(e => e.Id == li.Id &&
                     ((e.Quantity.HasValue && e.Quantity.Value != li.Quantity) || e.Discount != null || e.ShouldRemoveDiscount))));
        return changed == null
            ? null
            : $"Cannot change or remove '{changed.Name}' because it is a gift card, and its code may have been sent already. Refund it, or cancel the order, to take the card back.";
    }

    private static string? ValidatePartialShipmentEdits(
        List<Order> orders,
        EditInvoiceDto request,
        List<RemoveLineItemDto> removedLineItems,
        string currencyCode,
        ICurrencyService currencyService)
    {
        if (GetGiftCardEditError(orders, request) is { } giftCardError)
        {
            return giftCardError;
        }

        if (request.ShouldRemoveTax &&
            orders.Any(o => !CanEditOrder(o) || o.Status == OrderStatus.PartiallyShipped))
        {
            return "Cannot remove tax from an invoice once any order has partially or fully shipped.";
        }

        var orderByLineId = new Dictionary<Guid, (Order Order, LineItem LineItem, int ShippedQty)>();
        foreach (var order in orders)
        {
            var shippedMap = GetShippedQuantitiesByLineItem(order);
            foreach (var li in order.LineItems ?? [])
            {
                orderByLineId[li.Id] = (order, li, shippedMap.GetValueOrDefault(li.Id, 0));
            }
        }

        if (request.RemovedOrderDiscounts is { Count: > 0 })
        {
            foreach (var removedDiscountId in request.RemovedOrderDiscounts)
            {
                if (orderByLineId.TryGetValue(removedDiscountId, out var discountEntry) &&
                    !CanEditOrder(discountEntry.Order))
                {
                    return $"Cannot remove order discount '{discountEntry.LineItem.Name}' because its order has already been {discountEntry.Order.Status.ToString().ToLowerInvariant()}.";
                }
            }
        }

        foreach (var editItem in request.LineItems)
        {
            if (!orderByLineId.TryGetValue(editItem.Id, out var entry))
            {
                continue;
            }

            if (!CanEditOrder(entry.Order))
            {
                return $"Cannot edit '{entry.LineItem.Name}' because its order has already been {entry.Order.Status.ToString().ToLowerInvariant()}.";
            }

            if (editItem.Quantity.HasValue && editItem.Quantity.Value < entry.ShippedQty)
            {
                return $"Cannot reduce quantity of '{entry.LineItem.Name}' below shipped quantity ({entry.ShippedQty}).";
            }

            if (entry.ShippedQty > 0 && (editItem.Discount != null || editItem.ShouldRemoveDiscount))
            {
                return $"Cannot modify discounts on '{entry.LineItem.Name}' because {entry.ShippedQty} unit(s) have already shipped.";
            }
        }

        foreach (var removal in removedLineItems)
        {
            if (!orderByLineId.TryGetValue(removal.Id, out var entry))
            {
                continue;
            }

            if (!CanEditOrder(entry.Order))
            {
                return $"Cannot remove '{entry.LineItem.Name}' because its order has already been {entry.Order.Status.ToString().ToLowerInvariant()}.";
            }

            if (entry.ShippedQty > 0)
            {
                return $"Cannot remove '{entry.LineItem.Name}' because {entry.ShippedQty} unit(s) have already shipped. Reduce quantity to {entry.ShippedQty} instead.";
            }
        }

        foreach (var shippingUpdate in request.OrderShippingUpdates)
        {
            var order = orders.FirstOrDefault(o => o.Id == shippingUpdate.OrderId);
            if (order == null)
            {
                continue;
            }

            var rounded = currencyService.Round(shippingUpdate.ShippingCost, currencyCode);
            if (order.ShippingCost != rounded && !CanEditOrder(order))
            {
                return $"Cannot edit shipping cost on an order that has already been {order.Status.ToString().ToLowerInvariant()}.";
            }
        }

        return null;
    }

    private static (bool canEdit, string? reason) CanEditInvoice(
        Invoice invoice,
        List<Order> orders,
        string currencyCode,
        string storeCurrencyCode)
    {
        if (invoice.IsCancelled || orders.Any(o => o.Status == OrderStatus.Cancelled))
        {
            return (false, "Cannot edit a cancelled invoice.");
        }

        if (!string.IsNullOrWhiteSpace(currencyCode) &&
            !string.IsNullOrWhiteSpace(storeCurrencyCode) &&
            !string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
            (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m))
        {
            return (false, "Cannot edit a multi-currency invoice without a locked pricing exchange rate. This is required for auditability.");
        }

        if (!orders.Any())
        {
            return (true, null);
        }

        var allFulfilled = orders.All(o =>
            o.Status == OrderStatus.Shipped ||
            o.Status == OrderStatus.Completed);

        if (allFulfilled)
        {
            return (false, "Cannot edit a fulfilled invoice. All orders have been shipped or completed.");
        }

        var anyActivePreparingShipments = orders.Any(o =>
            o.Shipments?.Any(s => s.Status is ShipmentStatus.Preparing or ShipmentStatus.ReadyForPickup) == true);

        if (anyActivePreparingShipments)
        {
            return (false, "Cannot edit an invoice while shipments are in preparation or ready for pickup. Cancel or delete active staged shipments first.");
        }

        return (true, null);
    }

    private static string? ValidateEditQuantityLimits(EditInvoiceDto request)
    {
        foreach (var editItem in request.LineItems)
        {
            if (editItem.Quantity.HasValue)
            {
                if (editItem.Quantity.Value <= 0)
                {
                    return "Line item quantity must be at least 1.";
                }

                if (editItem.Quantity.Value > Constants.Basket.MaxLineItemQuantity)
                {
                    return $"Line item quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.";
                }
            }
        }

        foreach (var product in request.ProductsToAdd)
        {
            if (product.Quantity <= 0)
            {
                return "Product quantity must be at least 1.";
            }

            if (product.Quantity > Constants.Basket.MaxLineItemQuantity)
            {
                return $"Product quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.";
            }
        }

        foreach (var customItem in request.CustomItems)
        {
            if (customItem.Quantity <= 0)
            {
                return "Custom item quantity must be at least 1.";
            }

            if (customItem.Quantity > Constants.Basket.MaxLineItemQuantity)
            {
                return $"Custom item quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.";
            }
        }

        return null;
    }

    private static string? ValidateEditInvoiceRequest(EditInvoiceDto request)
    {
        foreach (var editItem in request.LineItems)
        {
            if (editItem.Quantity.HasValue)
            {
                if (editItem.Quantity.Value <= 0)
                {
                    return "Line item quantity must be at least 1.";
                }

                if (editItem.Quantity.Value > Constants.Basket.MaxLineItemQuantity)
                {
                    return $"Line item quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.";
                }
            }

            if (editItem.Discount != null)
            {
                if (editItem.Discount.Value < 0m)
                {
                    return "Discount value cannot be negative.";
                }

                if (editItem.Discount.Type == DiscountValueType.Percentage && editItem.Discount.Value > 100m)
                {
                    return "Percentage discount cannot exceed 100%.";
                }
            }
        }

        foreach (var product in request.ProductsToAdd)
        {
            if (product.Quantity <= 0)
            {
                return "Product quantity must be at least 1.";
            }

            if (product.Quantity > Constants.Basket.MaxLineItemQuantity)
            {
                return $"Product quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.";
            }
        }

        foreach (var customItem in request.CustomItems)
        {
            if (string.IsNullOrWhiteSpace(customItem.Name))
            {
                return "Custom item name is required.";
            }

            if (customItem.Quantity <= 0)
            {
                return "Custom item quantity must be at least 1.";
            }

            if (customItem.Quantity > Constants.Basket.MaxLineItemQuantity)
            {
                return $"Custom item quantity cannot exceed {Constants.Basket.MaxLineItemQuantity}.";
            }

            if (customItem.Price < 0m)
            {
                return "Custom item price cannot be negative.";
            }

            if (customItem.Cost < 0m)
            {
                return "Custom item cost cannot be negative.";
            }
        }

        foreach (var orderDiscount in request.OrderDiscounts)
        {
            if (orderDiscount.Type != DiscountValueType.Free && orderDiscount.Value <= 0m)
            {
                return "Order discount value must be greater than zero.";
            }

            if (orderDiscount.Type == DiscountValueType.Percentage && orderDiscount.Value > 100m)
            {
                return "Percentage discount cannot exceed 100%.";
            }
        }

        foreach (var shippingUpdate in request.OrderShippingUpdates)
        {
            if (shippingUpdate.ShippingCost < 0m)
            {
                return "Shipping cost cannot be negative.";
            }
        }

        return null;
    }

    private static bool IsInvoiceTaxExempt(Invoice invoice)
    {
        if (invoice.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var raw) != true)
        {
            return false;
        }

        try
        {
            return Convert.ToBoolean(raw.UnwrapJsonElement(), CultureInfo.InvariantCulture);
        }
        catch
        {
            return false;
        }
    }

    private static string? GetInvoiceTaxExemptionNumber(Invoice invoice)
    {
        if (invoice.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.TaxExemptionNumber, out var raw) != true)
        {
            return null;
        }

        var value = raw.UnwrapJsonElement()?.ToString()?.Trim();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private PaymentStatusDetails CalculateInvoicePaymentStatus(
        Invoice invoice,
        decimal invoiceTotal,
        string currencyCode,
        string storeCurrencyCode)
    {
        var payments = invoice.Payments?.ToList() ?? [];
        if (paymentService != null)
        {
            return paymentService.CalculatePaymentStatus(new CalculatePaymentStatusParameters
            {
                Payments = payments,
                InvoiceTotal = invoiceTotal,
                InvoiceTotalBefore = invoice.Total,
                CurrencyCode = currencyCode,
                InvoiceTotalInStoreCurrency = invoice.TotalInStoreCurrency,
                StoreCurrencyCode = storeCurrencyCode
            });
        }

        var successfulPayments = payments.Where(p => p.PaymentSuccess).ToList();
        var totalPaid = currencyService.Round(
            successfulPayments.Where(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Captured).Sum(p => p.Amount),
            currencyCode);
        var totalAuthorized = currencyService.Round(
            successfulPayments.Where(p => p.PaymentType == PaymentType.Payment && p.CaptureStatus == PaymentCaptureStatus.Authorized).Sum(p => p.Amount),
            currencyCode);
        var totalRefunded = currencyService.Round(
            successfulPayments.Where(p => p.PaymentType is PaymentType.Refund or PaymentType.PartialRefund).Sum(p => Math.Abs(p.Amount)),
            currencyCode);
        var totalChargedBack = currencyService.Round(
            successfulPayments.Where(p => p.PaymentType == PaymentType.Chargeback).Sum(p => Math.Abs(p.Amount)),
            currencyCode);
        var netPayment = currencyService.Round(totalPaid - totalRefunded - totalChargedBack, currencyCode);
        var balanceDue = Math.Max(0m, currencyService.Round(invoiceTotal - netPayment, currencyCode));
        var creditDue = Math.Max(0m, currencyService.Round(netPayment - invoiceTotal, currencyCode));
        var status = totalChargedBack > 0m
            ? InvoicePaymentStatus.ChargedBack
            : netPayment <= 0m && totalRefunded > 0m
                ? InvoicePaymentStatus.Refunded
                : totalRefunded > 0m && netPayment < totalPaid
                    ? InvoicePaymentStatus.PartiallyRefunded
                    : netPayment >= invoiceTotal && invoiceTotal > 0m
                        ? InvoicePaymentStatus.Paid
                        : netPayment > 0m
                            ? InvoicePaymentStatus.PartiallyPaid
                            : totalAuthorized > 0m
                                ? InvoicePaymentStatus.Authorized
                                : InvoicePaymentStatus.Unpaid;

        return new PaymentStatusDetails
        {
            Status = status,
            StatusDisplay = PaymentStatusDetails.GetStatusDisplay(status),
            TotalPaid = totalPaid,
            TotalAuthorized = totalAuthorized,
            TotalRefunded = totalRefunded,
            TotalChargedBack = totalChargedBack,
            NetPayment = netPayment,
            BalanceDue = balanceDue,
            CreditDue = creditDue,
            HasActiveDispute = payments.Any(p => p.IsDisputed)
        };
    }

    private async Task<(decimal ShippingCost, string? ProviderKey)> ResolvePhysicalCustomItemShippingCostAsync(
        MerchelloDbContext db,
        Invoice invoice,
        Guid warehouseId,
        Guid shippingOptionId,
        string effectiveStoreCurrency,
        CancellationToken cancellationToken,
        ShippingOption? loadedOption = null)
    {
        var shippingOption = loadedOption ?? await db.ShippingOptions
            .AsNoTracking()
            .FirstOrDefaultAsync(so => so.Id == shippingOptionId && so.WarehouseId == warehouseId, cancellationToken);

        if (shippingOption == null)
        {
            return (0m, null);
        }

        var countryCode = invoice.ShippingAddress?.CountryCode ?? string.Empty;
        var regionCode = invoice.ShippingAddress?.CountyState?.RegionCode;

        decimal storeBaseCost;
        if (shippingCostResolver != null && !string.IsNullOrWhiteSpace(countryCode))
        {
            storeBaseCost = shippingCostResolver.ResolveBaseCost(
                shippingOption.ShippingCosts,
                countryCode,
                regionCode,
                shippingOption.FixedCost) ?? shippingOption.FixedCost ?? 0m;
        }
        else
        {
            storeBaseCost = shippingOption.FixedCost ?? 0m;
        }

        var presentmentCost = ConvertStoreToPresentmentCurrency(invoice, Math.Max(0m, storeBaseCost), invoice.CurrencyCode, effectiveStoreCurrency);
        return (presentmentCost, shippingOption.ProviderKey);
    }

    private static List<string> NormalizeDiscountCodes(IEnumerable<string>? codes)
    {
        return codes?
            .Where(code => !string.IsNullOrWhiteSpace(code))
            .Select(code => code.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [];
    }

    private static Guid? TryGetLineItemDiscountId(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.DiscountId, out var discountIdObj) || discountIdObj == null)
        {
            return null;
        }

        var unwrapped = discountIdObj.UnwrapJsonElement();
        return unwrapped switch
        {
            Guid guid => guid,
            string value when Guid.TryParse(value, out var parsed) => parsed,
            _ => null
        };
    }

    private static bool IsDiscountLinkedToLineItem(LineItem discount, LineItem lineItem)
    {
        var parentLineItemId = discount.GetParentLineItemId();
        if (parentLineItemId.HasValue)
        {
            return parentLineItemId.Value == lineItem.Id;
        }

        if (discount.OrderId.HasValue && lineItem.OrderId.HasValue && discount.OrderId.Value != lineItem.OrderId.Value)
        {
            return false;
        }

        return !string.IsNullOrEmpty(discount.DependantLineItemSku) &&
               !string.IsNullOrEmpty(lineItem.Sku) &&
               string.Equals(discount.DependantLineItemSku, lineItem.Sku, StringComparison.OrdinalIgnoreCase);
    }

    private decimal EstimateProposedOrderDiscountAmount(LineItem discountLineItem, decimal subTotal, string currencyCode)
    {
        var typeStr = discountLineItem.ExtendedData?
            .GetValueOrDefault(Constants.ExtendedDataKeys.DiscountValueType)
            .UnwrapJsonElement()
            ?.ToString();

        if (string.Equals(typeStr, nameof(DiscountValueType.Percentage), StringComparison.OrdinalIgnoreCase) &&
            discountLineItem.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj) == true)
        {
            try
            {
                var pct = Convert.ToDecimal(valueObj.UnwrapJsonElement(), CultureInfo.InvariantCulture);
                return currencyService.Round(subTotal * (pct / 100m), currencyCode);
            }
            catch
            {
                // Fall back to stored amount
            }
        }
        else if (string.Equals(typeStr, nameof(DiscountValueType.Free), StringComparison.OrdinalIgnoreCase))
        {
            return subTotal;
        }

        return Math.Abs(discountLineItem.Amount);
    }

    private decimal EstimateLinkedDiscountForPreview(LineItem discountLineItem, decimal itemTotal, string currencyCode)
    {
        var typeStr = discountLineItem.ExtendedData?
            .GetValueOrDefault(Constants.ExtendedDataKeys.DiscountValueType)
            .UnwrapJsonElement()
            ?.ToString();

        if (string.Equals(typeStr, nameof(DiscountValueType.Percentage), StringComparison.OrdinalIgnoreCase) &&
            discountLineItem.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj) == true)
        {
            try
            {
                var pct = Convert.ToDecimal(valueObj.UnwrapJsonElement(), CultureInfo.InvariantCulture);
                return currencyService.Round(itemTotal * (pct / 100m), currencyCode);
            }
            catch
            {
                // Fall back to stored amount
            }
        }
        else if (string.Equals(typeStr, nameof(DiscountValueType.Free), StringComparison.OrdinalIgnoreCase))
        {
            return itemTotal;
        }

        return Math.Abs(discountLineItem.Amount);
    }

    private async Task<(List<(Discount Discount, DiscountCalculationResult Calculation)> AppliedDiscounts, List<string> Warnings)> CalculatePromotionalDiscountCodesForPreviewAsync(
        Invoice invoice,
        List<Order> orders,
        List<EditedDiscountLine> lines,
        List<LineItem> existingDiscounts,
        decimal subTotal,
        decimal shippingTotal,
        List<string> orderDiscountCodes,
        string effectiveStoreCurrency,
        DiscountSelectionMode selectionMode,
        Dictionary<Guid, Product> products,
        Dictionary<Guid, Guid?> warehouseSuppliers,
        CancellationToken cancellationToken)
    {
        List<(Discount Discount, DiscountCalculationResult Calculation)> appliedDiscounts = [];
        List<string> warnings = [];
        if (discountEngine == null)
        {
            warnings.Add("Discount engine is not configured.");
            return (appliedDiscounts, warnings);
        }

        var appliedDiscountIds = existingDiscounts
            .Select(TryGetLineItemDiscountId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        var existingPromos = discountService != null && appliedDiscountIds.Count > 0
            ? await discountService.GetByIdsAsync(appliedDiscountIds, cancellationToken)
            : [];
        var activePromos = new List<Discount>(existingPromos);

        var baseContext = BuildDiscountContext(
            invoice,
            orders,
            lines,
            invoice.PricesIncludeTax,
            subTotal,
            shippingTotal,
            appliedDiscountIds,
            effectiveStoreCurrency,
            selectionMode,
            products,
            warehouseSuppliers);

        var storeCurrency = baseContext.CurrencyCode;
        var remainingLineTotals = baseContext.LineItems.ToDictionary(li => li.LineItemId, li => Math.Max(0m, li.LineTotal));
        var runningSubTotal = Math.Max(0m, baseContext.SubTotal);
        var remainingShipping = Math.Max(0m, baseContext.ShippingTotal);

        DeductExistingOrderDiscountsFromRemaining(
            invoice,
            storeCurrency,
            existingDiscounts,
            lines.ToDictionary(l => l.Line.Id, l => l.Line),
            remainingLineTotals,
            ref runningSubTotal,
            ref remainingShipping);

        foreach (var code in orderDiscountCodes)
        {
            var validationResult = await discountEngine.ValidateCodeAsync(code, baseContext, cancellationToken);
            if (!validationResult.IsValid || validationResult.Discount == null)
            {
                var reason = validationResult.ErrorMessage ?? "Discount code is not valid for this order.";
                warnings.Add($"Discount code '{code}' was not applied: {reason}");
                continue;
            }

            var discount = validationResult.Discount;
            var conflict = activePromos.FirstOrDefault(existing => !discountEngine.CanCombine(existing, discount));
            if (conflict != null)
            {
                warnings.Add($"Discount code '{code}' was not applied: cannot be combined with '{conflict.Name}'.");
                continue;
            }

            var workingContext = BuildWorkingDiscountContext(
                baseContext,
                runningSubTotal,
                remainingShipping,
                remainingLineTotals,
                discount.Category,
                storeCurrency);

            var calculationResult = await discountEngine.CalculateAsync(discount, workingContext, cancellationToken);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
            {
                var reason = calculationResult.ErrorMessage ?? "Discount code does not apply to this order.";
                warnings.Add($"Discount code '{code}' was not applied: {reason}");
                continue;
            }

            var capped = CapCalculationToRemaining(
                discount,
                calculationResult,
                remainingLineTotals,
                ref runningSubTotal,
                ref remainingShipping,
                storeCurrency);

            if (capped == null || capped.TotalDiscountAmount <= 0m)
            {
                warnings.Add($"Discount code '{code}' was not applied: no remaining balance to discount.");
                continue;
            }

            appliedDiscounts.Add((discount, capped));
            activePromos.Add(discount);

            baseContext.AppliedDiscountIds ??= [];
            baseContext.AppliedDiscountIds.Add(discount.Id);
        }

        return (appliedDiscounts, warnings);
    }

    private async Task<(bool Success, string? ErrorMessage)> ApplyPromotionalDiscountCodesAsync(
        Invoice invoice,
        List<Order> orders,
        List<EditedDiscountLine> lines,
        List<string> orderDiscountCodes,
        string effectiveStoreCurrency,
        DiscountSelectionMode selectionMode,
        List<string> changes,
        List<AppliedDiscountUsage> appliedDiscountUsages,
        CancellationToken cancellationToken,
        Dictionary<Guid, Product> products,
        Dictionary<Guid, Guid?> warehouseSuppliers)
    {
        if (discountEngine == null)
        {
            return (false, "Discount engine is not configured.");
        }

        var targetOrder = orders.FirstOrDefault();
        if (targetOrder == null)
        {
            return (false, "No order found to attach discount to");
        }

        var existingDiscounts = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount)
            .ToList();

        var appliedDiscountIds = existingDiscounts
            .Select(TryGetLineItemDiscountId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        var existingPromos = discountService != null && appliedDiscountIds.Count > 0
            ? await discountService.GetByIdsAsync(appliedDiscountIds, cancellationToken)
            : [];
        var activePromos = new List<Discount>(existingPromos);

        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;
        var subTotal = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon or LineItemType.GiftCard)
            .Sum(li => currencyService.Round(li.ToContainerAmount(li.Amount * li.Quantity, invoice.PricesIncludeTax), currencyCode));
        var shippingTotal = orders.Sum(o => o.ShippingCost);

        var baseContext = BuildDiscountContext(
            invoice,
            orders,
            lines,
            invoice.PricesIncludeTax,
            subTotal,
            shippingTotal,
            appliedDiscountIds,
            effectiveStoreCurrency,
            selectionMode,
            products,
            warehouseSuppliers);

        var remainingLineTotals = baseContext.LineItems.ToDictionary(li => li.LineItemId, li => Math.Max(0m, li.LineTotal));
        var runningSubTotal = Math.Max(0m, baseContext.SubTotal);
        var remainingShipping = Math.Max(0m, baseContext.ShippingTotal);

        var productEntriesById = orders
            .SelectMany(o => (o.LineItems ?? []).Select(li => (Order: o, LineItem: li)))
            .Where(x => x.LineItem.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToDictionary(x => x.LineItem.Id);

        DeductExistingOrderDiscountsFromRemaining(
            invoice,
            storeCurrency,
            existingDiscounts,
            lines.ToDictionary(l => l.Line.Id, l => l.Line),
            remainingLineTotals,
            ref runningSubTotal,
            ref remainingShipping);

        foreach (var code in orderDiscountCodes)
        {
            var validationResult = await discountEngine.ValidateCodeAsync(code, baseContext, cancellationToken);
            if (!validationResult.IsValid || validationResult.Discount == null)
            {
                return (false, validationResult.ErrorMessage ?? $"Discount code '{code}' is not valid.");
            }

            var discount = validationResult.Discount;
            var existingDiscountSku = $"PROMO-{discount.Id}";
            var alreadyApplied = orders
                .SelectMany(o => o.LineItems ?? [])
                .Any(li => li.LineItemType == LineItemType.Discount &&
                           (TryGetLineItemDiscountId(li) == discount.Id ||
                            string.Equals(li.Sku, existingDiscountSku, StringComparison.OrdinalIgnoreCase)));
            if (alreadyApplied)
            {
                return (false, $"Discount '{discount.Name}' has already been applied to this invoice");
            }

            var conflict = activePromos.FirstOrDefault(existing => !discountEngine.CanCombine(existing, discount));
            if (conflict != null)
            {
                return (false, $"Discount '{discount.Name}' cannot be combined with '{conflict.Name}'.");
            }

            var workingContext = BuildWorkingDiscountContext(
                baseContext,
                runningSubTotal,
                remainingShipping,
                remainingLineTotals,
                discount.Category,
                storeCurrency);

            var calculationResult = await discountEngine.CalculateAsync(discount, workingContext, cancellationToken);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
            {
                var reason = calculationResult.ErrorMessage ?? "Discount code does not apply to this order.";
                return (false, reason);
            }

            var capped = CapCalculationToRemaining(
                discount,
                calculationResult,
                remainingLineTotals,
                ref runningSubTotal,
                ref remainingShipping,
                storeCurrency);

            if (capped == null || capped.TotalDiscountAmount <= 0m)
            {
                return (false, $"Discount code '{code}' has no remaining balance to discount.");
            }

            var totalStoreDiscountAmount = 0m;
            var attachedItemLines = false;

            if (capped.DiscountedLineItems.Count > 0 &&
                discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY)
            {
                var lineIndex = 0;
                foreach (var discountedItem in capped.DiscountedLineItems.Where(d => d.TotalDiscount > 0m))
                {
                    if (!productEntriesById.TryGetValue(discountedItem.LineItemId, out var matched))
                    {
                        continue;
                    }

                    var itemStoreAmount = currencyService.Round(discountedItem.TotalDiscount, storeCurrency);
                    var itemPresentmentAmount = matched.LineItem.FromContainerAmount(
                        ConvertStoreToPresentmentCurrency(invoice, itemStoreAmount, currencyCode, effectiveStoreCurrency),
                        invoice.PricesIncludeTax,
                        currencyService,
                        currencyCode);
                    if (itemPresentmentAmount <= 0m)
                    {
                        continue;
                    }

                    var lineSku = lineIndex == 0 ? existingDiscountSku : $"{existingDiscountSku}-{lineIndex}";
                    lineIndex++;

                    var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                        name: discount.Name,
                        sku: lineSku,
                        amount: -itemPresentmentAmount,
                        dependantLineItemSku: matched.LineItem.Sku,
                        orderId: matched.Order.Id,
                        extendedData: new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.DiscountId] = discount.Id.ToString(),
                            [Constants.ExtendedDataKeys.DiscountCode] = discount.IsBulkCodePool ? code : (discount.Code ?? code),
                            [Constants.ExtendedDataKeys.DiscountName] = discount.Name,
                            [Constants.ExtendedDataKeys.DiscountCategory] = discount.Category.ToString(),
                            [Constants.ExtendedDataKeys.ApplyAfterTax] = discount.ApplyAfterTax.ToString(),
                            [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                            [Constants.ExtendedDataKeys.DiscountValue] = itemPresentmentAmount.ToString(CultureInfo.InvariantCulture),
                            ["PromotionalDiscountValueType"] = discount.ValueType.ToString(),
                            ["PromotionalDiscountValue"] = discount.Value.ToString(CultureInfo.InvariantCulture),
                            [Constants.ExtendedDataKeys.VisibleToCustomer] = true
                        });
                    discountLineItem.SetParentLineItemId(matched.LineItem.Id);
                    matched.Order.LineItems ??= [];
                    matched.Order.LineItems.Add(discountLineItem);
                    totalStoreDiscountAmount += itemStoreAmount;
                    attachedItemLines = true;
                }
            }

            if (!attachedItemLines)
            {
                // Convert engine result (store currency) back to invoice presentment currency
                var storeDiscountAmount = currencyService.Round(capped.TotalDiscountAmount, storeCurrency);
                var discountAmount = ConvertStoreToPresentmentCurrency(invoice, storeDiscountAmount, currencyCode, effectiveStoreCurrency);

                var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                    name: discount.Name,
                    sku: existingDiscountSku,
                    amount: -discountAmount,
                    orderId: targetOrder.Id,
                    extendedData: new Dictionary<string, object>
                    {
                        [Constants.ExtendedDataKeys.DiscountId] = discount.Id.ToString(),
                        [Constants.ExtendedDataKeys.DiscountCode] = discount.IsBulkCodePool ? code : (discount.Code ?? code),
                        [Constants.ExtendedDataKeys.DiscountName] = discount.Name,
                        [Constants.ExtendedDataKeys.DiscountCategory] = discount.Category.ToString(),
                        [Constants.ExtendedDataKeys.ApplyAfterTax] = discount.ApplyAfterTax.ToString(),
                        [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                        [Constants.ExtendedDataKeys.DiscountValue] = discountAmount.ToString(CultureInfo.InvariantCulture),
                        ["PromotionalDiscountValueType"] = discount.ValueType.ToString(),
                        ["PromotionalDiscountValue"] = discount.Value.ToString(CultureInfo.InvariantCulture),
                        [Constants.ExtendedDataKeys.VisibleToCustomer] = true
                    });

                targetOrder.LineItems ??= [];
                targetOrder.LineItems.Add(discountLineItem);
                totalStoreDiscountAmount = storeDiscountAmount;
            }

            var isMasterCode = !string.IsNullOrWhiteSpace(discount.Code) &&
                string.Equals(code, discount.Code.Trim(), StringComparison.OrdinalIgnoreCase);
            var requiresPoolCodeRedemption = discount.IsBulkCodePool && !isMasterCode;
            var recordedCode = requiresPoolCodeRedemption ? code : (discount.Code ?? code);

            changes.Add($"Applied discount code: {recordedCode} ({discount.Name})");

            appliedDiscountUsages.Add(new AppliedDiscountUsage(
                discount.Id,
                currencyService.Round(totalStoreDiscountAmount, storeCurrency),
                discount.TotalUsageLimit,
                discount.PerCustomerUsageLimit,
                recordedCode,
                discount.IsBulkCodePool,
                requiresPoolCodeRedemption,
                discount.Name));

            activePromos.Add(discount);
            baseContext.AppliedDiscountIds ??= [];
            baseContext.AppliedDiscountIds.Add(discount.Id);
        }

        return (true, null);
    }

    private List<DiscountContextShippingOption> BuildDiscountContextShippingOptions(
        Invoice invoice,
        List<Order> activeOrders,
        string storeCurrency) =>
        activeOrders
            .Select(o =>
            {
                Guid? optionId = o.ShippingOptionId != Guid.Empty ? o.ShippingOptionId : null;
                string? selectionKey = optionId.HasValue
                    ? Shipping.Extensions.SelectionKeyExtensions.ForShippingOption(optionId.Value)
                    : (!string.IsNullOrWhiteSpace(o.ShippingProviderKey) && !string.IsNullOrWhiteSpace(o.ShippingServiceCode)
                        ? Shipping.Extensions.SelectionKeyExtensions.ForDynamicProvider(o.ShippingProviderKey, o.ShippingServiceCode)
                        : null);
                var storeCost = o.ShippingCostInStoreCurrency ?? ConvertPresentmentToStoreCurrency(invoice, o.ShippingCost, storeCurrency);
                return new DiscountContextShippingOption
                {
                    GroupId = o.Id,
                    ShippingOptionId = optionId,
                    SelectionKey = selectionKey,
                    Cost = Math.Max(0m, storeCost)
                };
            })
            .ToList();

    private void DeductExistingOrderDiscountsFromRemaining(
        Invoice invoice,
        string storeCurrency,
        List<LineItem> existingDiscounts,
        Dictionary<Guid, LineItem> linesById,
        Dictionary<Guid, decimal> remainingLineTotals,
        ref decimal runningSubTotal,
        ref decimal remainingShipping)
    {
        foreach (var existing in existingDiscounts)
        {
            var amountStore = Math.Abs(existing.AmountInStoreCurrency ?? ConvertPresentmentToStoreCurrency(invoice, existing.Amount, storeCurrency));
            if (existing.IsShippingDiscount())
            {
                remainingShipping = Math.Max(0m, remainingShipping - amountStore);
                continue;
            }

            var parentId = existing.GetParentLineItemId();
            var isLinked = parentId.HasValue || !string.IsNullOrEmpty(existing.DependantLineItemSku);
            if (isLinked)
            {
                Guid? matchedId = null;
                if (parentId.HasValue && remainingLineTotals.ContainsKey(parentId.Value))
                {
                    matchedId = parentId.Value;
                }
                else if (!string.IsNullOrEmpty(existing.DependantLineItemSku))
                {
                    matchedId = linesById.Values.FirstOrDefault(line => IsDiscountLinkedToLineItem(existing, line))?.Id;
                }

                if (matchedId.HasValue && remainingLineTotals.TryGetValue(matchedId.Value, out var remaining))
                {
                    var discountStore = linesById[matchedId.Value].ToContainerAmount(amountStore, invoice.PricesIncludeTax);
                    var capped = Math.Min(discountStore, remaining);
                    remainingLineTotals[matchedId.Value] = Math.Max(0m, remaining - capped);
                    runningSubTotal = Math.Max(0m, runningSubTotal - capped);
                }
            }
            else
            {
                runningSubTotal = Math.Max(0m, runningSubTotal - Math.Min(amountStore, runningSubTotal));
            }
        }
    }

    private DiscountContext BuildWorkingDiscountContext(
        DiscountContext source,
        decimal runningSubTotal,
        decimal remainingShipping,
        Dictionary<Guid, decimal> remainingLineTotals,
        DiscountCategory category,
        string storeCurrency)
    {
        var remainingLineSum = remainingLineTotals.Values.Sum();
        var orderScale = category == DiscountCategory.AmountOffOrder &&
                         remainingLineSum > 0m &&
                         runningSubTotal < remainingLineSum
            ? runningSubTotal / remainingLineSum
            : 1m;

        var workingItems = source.LineItems.Select(li =>
        {
            var baseRemaining = remainingLineTotals.GetValueOrDefault(li.LineItemId, Math.Max(0m, li.LineTotal));
            var effectiveLineTotal = orderScale < 1m
                ? currencyService.Round(baseRemaining * orderScale, storeCurrency)
                : baseRemaining;
            var effectiveUnitPrice = li.Quantity > 0
                ? effectiveLineTotal / li.Quantity
                : 0m;

            return new DiscountContextLineItem
            {
                LineItemId = li.LineItemId,
                ProductId = li.ProductId,
                ProductRootId = li.ProductRootId,
                CollectionIds = li.CollectionIds,
                ProductFilterIds = li.ProductFilterIds,
                ProductTypeId = li.ProductTypeId,
                SupplierId = li.SupplierId,
                WarehouseId = li.WarehouseId,
                Sku = li.Sku,
                Quantity = li.Quantity,
                UnitPrice = effectiveUnitPrice,
                LineTotal = effectiveLineTotal,
                IsTaxable = li.IsTaxable,
                TaxRate = li.TaxRate,
                IsAddon = li.IsAddon,
                ParentLineItemId = li.ParentLineItemId
            };
        }).ToList();

        var workingShippingOptions = ScaleRemainingShippingOptions(
            source.ShippingOptions,
            remainingShipping,
            storeCurrency);

        return new DiscountContext
        {
            CustomerId = source.CustomerId,
            CustomerEmail = source.CustomerEmail,
            BasketId = source.BasketId,
            ExcludeInvoiceId = source.ExcludeInvoiceId,
            SubTotal = runningSubTotal,
            ShippingTotal = remainingShipping,
            CurrencyCode = source.CurrencyCode,
            PresentmentCurrencyCode = source.PresentmentCurrencyCode,
            PresentmentToStoreRate = source.PresentmentToStoreRate,
            PricesIncludeTax = source.PricesIncludeTax,
            IsTaxExempt = source.IsTaxExempt,
            ShippingAddress = source.ShippingAddress,
            BillingAddress = source.BillingAddress,
            Channel = source.Channel,
            MarketId = source.MarketId,
            SelectionMode = source.SelectionMode,
            SelectedShippingOptionId = source.SelectedShippingOptionId,
            SelectedShippingOptionIds = source.SelectedShippingOptionIds,
            ShippingOptions = workingShippingOptions,
            CustomerSegmentIds = source.CustomerSegmentIds,
            AppliedDiscountIds = source.AppliedDiscountIds,
            LineItems = workingItems
        };
    }

    private List<DiscountContextShippingOption> ScaleRemainingShippingOptions(
        List<DiscountContextShippingOption> sourceOptions,
        decimal remainingShipping,
        string currencyCode)
    {
        if (sourceOptions.Count == 0)
        {
            return [];
        }

        if (remainingShipping <= 0m)
        {
            return sourceOptions
                .Select(o => new DiscountContextShippingOption
                {
                    GroupId = o.GroupId,
                    ShippingOptionId = o.ShippingOptionId,
                    SelectionKey = o.SelectionKey,
                    Cost = 0m
                })
                .ToList();
        }

        var sourceSum = sourceOptions.Sum(o => Math.Max(0m, o.Cost));
        if (sourceSum <= 0m || remainingShipping >= sourceSum)
        {
            return sourceOptions
                .Select(o => new DiscountContextShippingOption
                {
                    GroupId = o.GroupId,
                    ShippingOptionId = o.ShippingOptionId,
                    SelectionKey = o.SelectionKey,
                    Cost = Math.Max(0m, o.Cost)
                })
                .ToList();
        }

        var totalToDeduct = Math.Min(sourceSum, Math.Max(0m, sourceSum - remainingShipping));
        var remainingDeduction = totalToDeduct;
        var scaled = new List<DiscountContextShippingOption>(sourceOptions.Count);
        var positiveIndices = sourceOptions
            .Select((opt, idx) => (opt, idx))
            .Where(x => x.opt.Cost > 0m)
            .Select(x => x.idx)
            .ToList();
        var lastPositiveIdx = positiveIndices.Count > 0 ? positiveIndices[^1] : -1;

        for (var i = 0; i < sourceOptions.Count; i++)
        {
            var opt = sourceOptions[i];
            var baseCost = Math.Max(0m, opt.Cost);
            decimal newCost;
            if (baseCost <= 0m || remainingDeduction <= 0m)
            {
                newCost = baseCost;
            }
            else if (i == lastPositiveIdx)
            {
                var deduction = Math.Min(baseCost, remainingDeduction);
                newCost = Math.Max(0m, currencyService.Round(baseCost - deduction, currencyCode));
                remainingDeduction = Math.Max(0m, currencyService.Round(remainingDeduction - deduction, currencyCode));
            }
            else
            {
                var deduction = Math.Min(baseCost, currencyService.Round(totalToDeduct * (baseCost / sourceSum), currencyCode));
                newCost = Math.Max(0m, currencyService.Round(baseCost - deduction, currencyCode));
                remainingDeduction = Math.Max(0m, currencyService.Round(remainingDeduction - deduction, currencyCode));
            }

            scaled.Add(new DiscountContextShippingOption
            {
                GroupId = opt.GroupId,
                ShippingOptionId = opt.ShippingOptionId,
                SelectionKey = opt.SelectionKey,
                Cost = newCost
            });
        }

        return scaled;
    }

    private DiscountCalculationResult? CapCalculationToRemaining(
        Discount discount,
        DiscountCalculationResult calculationResult,
        Dictionary<Guid, decimal> remainingLineTotals,
        ref decimal runningSubTotal,
        ref decimal remainingShipping,
        string storeCurrency)
    {
        if (discount.Category is DiscountCategory.AmountOffProducts or DiscountCategory.BuyXGetY)
        {
            var cappedItems = new List<DiscountedLineItem>();
            var appliedTotal = 0m;

            foreach (var item in calculationResult.DiscountedLineItems)
            {
                var remaining = remainingLineTotals.GetValueOrDefault(item.LineItemId, 0m);
                if (remaining <= 0m)
                {
                    continue;
                }

                var capped = currencyService.Round(Math.Min(Math.Max(0m, item.TotalDiscount), remaining), storeCurrency);
                if (capped <= 0m)
                {
                    continue;
                }

                remainingLineTotals[item.LineItemId] = Math.Max(0m, remaining - capped);
                appliedTotal += capped;

                var qty = Math.Max(1, item.DiscountedQuantity);
                var perUnit = currencyService.Round(capped / qty, storeCurrency);
                cappedItems.Add(new DiscountedLineItem
                {
                    LineItemId = item.LineItemId,
                    ProductId = item.ProductId,
                    DiscountedQuantity = qty,
                    DiscountPerUnit = perUnit,
                    TotalDiscount = capped,
                    OriginalUnitPrice = item.OriginalUnitPrice,
                    DiscountedUnitPrice = Math.Max(0m, item.OriginalUnitPrice - perUnit)
                });
            }

            appliedTotal = currencyService.Round(appliedTotal, storeCurrency);
            if (appliedTotal <= 0m)
            {
                return null;
            }

            runningSubTotal = Math.Max(0m, runningSubTotal - appliedTotal);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                DiscountedLineItems = cappedItems,
                ProductDiscountAmount = appliedTotal,
                TotalDiscountAmount = appliedTotal
            };
        }

        if (discount.Category == DiscountCategory.AmountOffOrder)
        {
            var capped = currencyService.Round(Math.Min(Math.Max(0m, calculationResult.OrderDiscountAmount), runningSubTotal), storeCurrency);
            if (capped <= 0m)
            {
                return null;
            }

            runningSubTotal = Math.Max(0m, runningSubTotal - capped);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                OrderDiscountAmount = capped,
                TotalDiscountAmount = capped
            };
        }

        if (discount.Category == DiscountCategory.FreeShipping)
        {
            var capped = currencyService.Round(Math.Min(Math.Max(0m, calculationResult.ShippingDiscountAmount), remainingShipping), storeCurrency);
            if (capped <= 0m)
            {
                return null;
            }

            remainingShipping = Math.Max(0m, remainingShipping - capped);
            return new DiscountCalculationResult
            {
                Success = true,
                Discount = discount,
                ShippingDiscountAmount = capped,
                TotalDiscountAmount = capped
            };
        }

        return calculationResult;
    }

    private static async Task<Dictionary<Guid, Product>> LoadDiscountContextProductsAsync(
        MerchelloDbContext db,
        List<Guid> productIds,
        CancellationToken cancellationToken)
    {
        if (productIds.Count == 0)
        {
            return [];
        }

        return await db.Products
            .AsNoTracking()
            .AsSplitQuery()
            .Include(p => p.ProductRoot!)
                .ThenInclude(pr => pr.Collections)
            .Include(p => p.Filters)
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
    }

    private static OrderForEditDto MapOrderForEdit(
        Order order,
        Dictionary<Guid, string> shippingOptionNames,
        Dictionary<Guid, (bool IsTracked, int Available)> stockInfoMap,
        Dictionary<Guid, string?> productImages,
        ShownLinePrices prices)
    {
        var lineItems = order.LineItems?.ToList() ?? [];
        var productLineItems = lineItems.Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.GiftCard).ToList();
        var discountLineItems = lineItems.Where(li => li.LineItemType == LineItemType.Discount).ToList();
        var addonLineItems = lineItems.Where(li => li.LineItemType == LineItemType.Addon).ToList();
        var canEditOrder = CanEditOrder(order);
        var hasShipments = order.Shipments?.Any(s => s.Status != ShipmentStatus.Cancelled) == true;
        var shippedByLine = GetShippedQuantitiesByLineItem(order);

        return new OrderForEditDto
        {
            Id = order.Id,
            Status = order.Status.ToString(),
            CanEdit = canEditOrder,
            HasShipments = hasShipments,
            CannotEditReason = canEditOrder
                ? null
                : $"Order is already {order.Status.ToString().ToLowerInvariant()} and cannot be edited.",
            ShippingCost = order.ShippingCost,
            ShippingMethodName = !string.IsNullOrWhiteSpace(order.ShippingServiceName)
                ? order.ShippingServiceName
                : order.ShippingOptionId == Guid.Empty
                    ? "No Shipping"
                    : shippingOptionNames.GetValueOrDefault(order.ShippingOptionId),
            LineItems = productLineItems.Select(li =>
                MapLineItemForEdit(
                    li,
                    discountLineItems,
                    addonLineItems,
                    stockInfoMap,
                    productImages,
                    // A gift card cannot be changed or taken off here: its code can be out already
                    canEditOrder && li.LineItemType != LineItemType.GiftCard,
                    shippedByLine.GetValueOrDefault(li.Id, 0),
                    prices)).ToList()
        };
    }

    private static LineItemForEditDto MapLineItemForEdit(
        LineItem lineItem,
        List<LineItem> allDiscounts,
        List<LineItem> allAddons,
        Dictionary<Guid, (bool IsTracked, int Available)> stockInfoMap,
        Dictionary<Guid, string?> productImages,
        bool canEditOrder,
        int shippedQuantity,
        ShownLinePrices prices)
    {
        var discounts = allDiscounts
            .Where(d => IsDiscountLinkedToLineItem(d, lineItem))
            .Select(d =>
            {
                // Read discount type and value from ExtendedData
                var discountValueType = DiscountValueType.FixedAmount;
                var discountValue = Math.Abs(d.Amount);

                if (d.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj) == true)
                {
                    var typeStr = typeObj.UnwrapJsonElement()?.ToString();
                    if (typeStr != null && Enum.TryParse<DiscountValueType>(typeStr, out var parsedType))
                    {
                        discountValueType = parsedType;
                    }
                }

                if (d.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj) == true)
                {
                    try { discountValue = Convert.ToDecimal(valueObj.UnwrapJsonElement(), CultureInfo.InvariantCulture); }
                    catch { /* keep default */ }
                }

                return new DiscountLineItemDto
                {
                    Id = d.Id,
                    Name = d.Name,
                    Amount = Math.Abs(d.Amount),
                    Type = discountValueType,
                    Value = discountValue,
                    Reason = GetDiscountReason(d),
                    IsVisibleToCustomer = GetDiscountVisibleToCustomer(d)
                };
            })
            .ToList();

        // Get stock info if available
        var hasStockInfo = stockInfoMap.TryGetValue(lineItem.Id, out var stockInfo);

        // Get child add-on items linked to this parent
        var childAddons = allAddons
            .Where(a => a.IsAddonLinkedToParent(lineItem))
            .Select(a => new LineItemForEditDto
            {
                Id = a.Id,
                OrderId = a.OrderId ?? Guid.Empty,
                Sku = a.Sku,
                Name = a.Name,
                ProductRootName = a.Name ?? "", // Add-ons use their name directly
                SelectedOptions = [], // Add-ons don't have variant options
                ProductId = null,
                Quantity = a.Quantity,
                Amount = a.Amount,
                ShownAmount = prices.UnitPrice(a),
                OriginalAmount = a.OriginalAmount,
                IsTaxable = a.IsTaxable,
                TaxRate = a.TaxRate,
                LineItemType = a.LineItemType.ToString(),
                IsStockTracked = false,
                AvailableStock = null,
                Discounts = [],
                ChildLineItems = [],
                ParentLineItemSku = lineItem.Sku,
                IsAddon = true
            })
            .ToList();

        return new LineItemForEditDto
        {
            Id = lineItem.Id,
            OrderId = lineItem.OrderId ?? Guid.Empty,
            Sku = lineItem.Sku,
            Name = lineItem.Name,
            ProductRootName = lineItem.GetProductRootName(),
            SelectedOptions = lineItem.GetSelectedOptions()
                .Select(o => new SelectedOptionDto
                {
                    OptionName = o.OptionName,
                    ValueName = o.ValueName
                }).ToList(),
            ProductId = lineItem.ProductId,
            ImageUrl = lineItem.ProductId.HasValue
                ? productImages.GetValueOrDefault(lineItem.ProductId.Value)
                : null,
            Quantity = lineItem.Quantity,
            Amount = lineItem.Amount,
            ShownAmount = prices.UnitPrice(lineItem),
            OriginalAmount = lineItem.OriginalAmount,
            IsTaxable = lineItem.IsTaxable,
            TaxRate = lineItem.TaxRate,
            LineItemType = lineItem.LineItemType.ToString(),
            IsStockTracked = hasStockInfo && stockInfo.IsTracked,
            AvailableStock = hasStockInfo ? stockInfo.Available : null,
            Discounts = discounts,
            ChildLineItems = childAddons,
            ParentLineItemSku = null,
            IsAddon = false,
            ShippedQuantity = Math.Clamp(shippedQuantity, 0, lineItem.Quantity),
            UnfulfilledQuantity = Math.Max(0, lineItem.Quantity - shippedQuantity),
            MinQuantity = shippedQuantity > 0 ? Math.Min(shippedQuantity, lineItem.Quantity) : 1,
            CanEdit = canEditOrder,
            CanRemove = canEditOrder && shippedQuantity == 0,
            CanEditDiscount = canEditOrder && shippedQuantity == 0
        };
    }

    /// <summary>
    /// Maps a discount LineItem to DiscountLineItemDto, extracting type/value from ExtendedData
    /// </summary>
    private static DiscountLineItemDto MapDiscountLineItem(LineItem d)
    {
        var discountValueType = DiscountValueType.FixedAmount;
        var discountValue = Math.Abs(d.Amount);

        if (d.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.DiscountValueType, out var typeObj) == true)
        {
            var typeStr = typeObj.UnwrapJsonElement()?.ToString();
            if (typeStr != null && Enum.TryParse<DiscountValueType>(typeStr, out var parsedType))
            {
                discountValueType = parsedType;
            }
        }

        if (d.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.DiscountValue, out var valueObj) == true)
        {
            try { discountValue = Convert.ToDecimal(valueObj.UnwrapJsonElement(), CultureInfo.InvariantCulture); }
            catch { /* keep default */ }
        }

        return new DiscountLineItemDto
        {
            Id = d.Id,
            Name = d.Name,
            Amount = Math.Abs(d.Amount),
            Type = discountValueType,
            Value = discountValue,
            Reason = GetDiscountReason(d),
            IsVisibleToCustomer = GetDiscountVisibleToCustomer(d)
        };
    }

    private static string? GetDiscountReason(LineItem discountLineItem)
    {
        if (discountLineItem.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.Reason, out var reasonObj) == true)
        {
            var reason = reasonObj.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(reason))
            {
                return reason;
            }
        }

        // Backward compatibility for historical discounts where reason was stored in Name.
        return discountLineItem.Name;
    }

    private static bool GetDiscountVisibleToCustomer(LineItem discountLineItem)
    {
        if (discountLineItem.ExtendedData?.TryGetValue(Constants.ExtendedDataKeys.VisibleToCustomer, out var visibleObj) != true)
        {
            return false;
        }

        try
        {
            return Convert.ToBoolean(visibleObj.UnwrapJsonElement());
        }
        catch
        {
            return false;
        }
    }

    private decimal CalculateDiscountAmount(
        LineItemDiscountDto discount,
        decimal unitPrice,
        int quantity,
        string currencyCode,
        bool capAtItemTotal = true)
    {
        var safeValue = Math.Max(0m, discount.Value);
        var itemTotal = Math.Max(0m, unitPrice * Math.Max(0, quantity));
        var raw = discount.Type switch
        {
            DiscountValueType.FixedAmount => safeValue * Math.Max(0, quantity),
            DiscountValueType.Percentage => itemTotal * (Math.Min(100m, safeValue) / 100m),
            DiscountValueType.Free => itemTotal, // 100% off
            _ => 0
        };
        var rounded = currencyService.Round(raw, currencyCode);
        return capAtItemTotal
            ? Math.Min(rounded, currencyService.Round(itemTotal, currencyCode))
            : rounded;
    }

    private async Task<string?> RecalculateInvoiceTotalsAsync(
        Invoice invoice,
        List<Order> orders,
        string effectiveStoreCurrency,
        CancellationToken ct,
        bool isTaxExempt = false,
        Address? preloadedOriginAddress = null)
    {
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var allLineItems = orders.SelectMany(o => o.LineItems ?? []).ToList();
        var runtimeSettings = _storeSettingsService != null
            ? await _storeSettingsService.GetRuntimeSettingsAsync(ct)
            : null;
        var effectiveSettings = runtimeSettings?.Merchello ?? _settings;
        invoice.AlignPricesIncludeTax(allLineItems, currencyService);
        allLineItems.CapOrderDiscounts(invoice.PricesIncludeTax, currencyService, currencyCode);
        var pricesIncludeTax = invoice.PricesIncludeTax;
        var shippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, effectiveSettings);
        var roundingMode = effectiveSettings.OrderRoundingMode;
        var enableCrossBorderDynamicVat = effectiveSettings.ReplacesHomeTax(invoice.ShippingAddress?.CountryCode);
        var rawOrderShippings = InvoiceTaxShippingHelper.ResolveRawOrderShippingCosts(orders);
        var shippingTotal = currencyService.Round(rawOrderShippings.Sum(), currencyCode);
        var taxableShippingTotal = (!isTaxExempt || shippingPricesIncludeTax) && shippingTotal > 0
            ? await GetTaxableShippingTotalAsync(invoice, shippingTotal, ct)
            : 0m;
        var taxSource = effectiveSettings.TaxCalculationSource;
        var originAddress = !string.IsNullOrWhiteSpace(preloadedOriginAddress?.CountryCode)
            ? preloadedOriginAddress
            : await ResolveOriginTaxAddressAsync(
                orders.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId ?? runtimeSettings?.DefaultWarehouseId,
                effectiveSettings,
                ct,
                fallbackToDefaultCountry: taxSource == Merchello.Core.Settings.Models.TaxCalculationSource.Origin);
        var homeTaxRatesByGroup = await ResolveHomeTaxRatesByGroupAsync(
            allLineItems, pricesIncludeTax, shippingPricesIncludeTax, effectiveSettings, ct);
        var homeTaxRate = await ResolveHomeTaxRateAsync(
            homeTaxRatesByGroup, shippingPricesIncludeTax, effectiveSettings, ct);
        InvoiceHomeTaxRates.Save(invoice, homeTaxRatesByGroup, pricesIncludeTax && (isTaxExempt || enableCrossBorderDynamicVat));
        var existingPaymentFee = PaymentFeeDiscountHelper.GetFeeForEdit(invoice, allLineItems);
        var (feeTaxable, feeTaxRate) = ExtractPaymentFeeTaxInfo(allLineItems, isTaxExempt);

        var shippingAddress = invoice.ShippingAddress ?? new Address();
        var countryCode = taxSource == Merchello.Core.Settings.Models.TaxCalculationSource.Origin &&
                          !string.IsNullOrWhiteSpace(originAddress?.CountryCode)
            ? originAddress.CountryCode
            : shippingAddress.CountryCode;
        var stateCode = taxSource == Merchello.Core.Settings.Models.TaxCalculationSource.Origin &&
                        !string.IsNullOrWhiteSpace(originAddress?.CountryCode)
            ? originAddress.CountyState?.RegionCode
            : shippingAddress.CountyState?.RegionCode;
        var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            allLineItems,
            currencyService,
            currencyCode,
            pricesIncludeTax,
            roundingMode);
        var rawNetTaxableShipping = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
            allLineItems,
            shippingTotal,
            taxableShippingTotal,
            currencyService,
            currencyCode);
        var stripHomeVatForExternalProvider = (enableCrossBorderDynamicVat || isTaxExempt) &&
                                              (pricesIncludeTax || shippingPricesIncludeTax);
        var providerLineItems = stripHomeVatForExternalProvider && pricesIncludeTax
            ? StripEmbeddedHomeVatFromTaxableLineItems(taxableLineItems, homeTaxRatesByGroup, homeTaxRate, currencyCode)
            : taxableLineItems;
        var effectiveHomeShippingRate = ResolveEffectiveHomeShippingRate(
            allLineItems, homeTaxRatesByGroup, homeTaxRate, pricesIncludeTax);
        var providerShippingBase = isTaxExempt && !shippingPricesIncludeTax
            ? 0m
            : rawNetTaxableShipping;
        var netTaxableShippingForProvider = stripHomeVatForExternalProvider &&
                                            shippingPricesIncludeTax &&
                                            effectiveHomeShippingRate > 0m &&
                                            providerShippingBase > 0m
            ? currencyService.Round(providerShippingBase / (1m + (effectiveHomeShippingRate / 100m)), currencyCode)
            : providerShippingBase;
        var editTaxExtendedData = ExtractTaxProviderExtendedData(invoice);

        var orchestrationResult = taxOrchestrationService != null
            ? await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = shippingAddress,
                    BillingAddress = invoice.BillingAddress,
                    OriginAddress = originAddress,
                    TaxCalculationSource = taxSource,
                    CurrencyCode = currencyCode,
                    LineItems = providerLineItems,
                    RebuildLineItems = isTaxExempt || !allLineItems.HasMixedTaxBasis(pricesIncludeTax)
                        ? null
                        : lineResults =>
                        {
                            ApplyProviderLineResultsToLineItems(allLineItems, lineResults);
                            var rebuilt = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(allLineItems, currencyService, currencyCode, pricesIncludeTax, roundingMode);
                            return stripHomeVatForExternalProvider && pricesIncludeTax
                                ? StripEmbeddedHomeVatFromTaxableLineItems(rebuilt, homeTaxRatesByGroup, homeTaxRate, currencyCode)
                                : rebuilt;
                        },
                    ShippingAmount = netTaxableShippingForProvider,
                    CustomerId = invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress.Email,
                    IsTaxExempt = isTaxExempt,
                    TaxExemptionNumber = GetInvoiceTaxExemptionNumber(invoice),
                    // The provider picks the rates and the period of its tax return by the date of the sale, not of the edit
                    TransactionDate = invoice.DateCreated,
                    ReferenceNumber = invoice.InvoiceNumber,
                    AllowEstimate = false,
                    PricesIncludeTax = pricesIncludeTax && !stripHomeVatForExternalProvider,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax && !stripHomeVatForExternalProvider,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup,
                    ExtendedData = editTaxExtendedData
                },
                ct)
            : TaxOrchestrationResult.Centralized();

        if (!orchestrationResult.Success)
        {
            return orchestrationResult.ErrorMessage ?? "Authoritative tax calculation failed.";
        }

        if (!orchestrationResult.UseCentralizedCalculation && orchestrationResult.ProviderResult != null)
        {
            // An exempt buyer's lines keep our own rates: prices with and without tax are compared with them.
            if (!isTaxExempt || !allLineItems.HasMixedTaxBasis(pricesIncludeTax))
            {
                ApplyProviderLineResultsToLineItems(allLineItems, orchestrationResult.ProviderResult.LineResults);
            }

            allLineItems.RecordReplacedHomeTaxRates(enableCrossBorderDynamicVat && !isTaxExempt, pricesIncludeTax, homeTaxRatesByGroup);
            var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = allLineItems,
                ProviderTaxByLineItemId = isTaxExempt
                    ? null
                    : ProviderLineTaxes.ByLineItemId(allLineItems, orchestrationResult.ProviderResult.LineResults),
                ShippingAmount = shippingTotal,
                TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : taxableShippingTotal,
                CurrencyCode = currencyCode,
                IsShippingTaxable = false,
                ShippingTaxRate = 0m,
                IsTaxExempt = isTaxExempt,
                RoundingMode = roundingMode,
                PaymentFeeAmount = existingPaymentFee,
                IsPaymentFeeTaxable = feeTaxable,
                PaymentFeeTaxRate = feeTaxRate,
                PricesIncludeTax = pricesIncludeTax,
                ShippingPricesIncludeTax = shippingPricesIncludeTax,
                EnableCrossBorderDynamicVat = false,
                HomeTaxRate = homeTaxRate,
                HomeTaxRatesByGroup = homeTaxRatesByGroup
            });

            var providerTotalTax = isTaxExempt
                ? 0m
                : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
            var providerShippingTax = isTaxExempt
                ? 0m
                : currencyService.Round(orchestrationResult.ProviderResult.ShippingTax, currencyCode);
            var providerLineTax = Math.Max(0m, currencyService.Round(providerTotalTax - providerShippingTax, currencyCode));

            var effectiveAdjustedSubTotal = baseResult.AdjustedSubTotal;
            var effectiveNetShipping = baseResult.NetShipping;
            decimal providerExclusiveTaxToAdd;

            if (!isTaxExempt && stripHomeVatForExternalProvider)
            {
                var strippedBaseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = allLineItems,
                    ShippingAmount = shippingTotal,
                    TaxableShippingAmount = taxableShippingTotal,
                    CurrencyCode = currencyCode,
                    IsShippingTaxable = false,
                    ShippingTaxRate = 0m,
                    IsTaxExempt = true,
                    RoundingMode = roundingMode,
                    PaymentFeeAmount = existingPaymentFee,
                    IsPaymentFeeTaxable = feeTaxable,
                    PaymentFeeTaxRate = feeTaxRate,
                    PricesIncludeTax = pricesIncludeTax,
                    ShippingPricesIncludeTax = shippingPricesIncludeTax,
                    EnableCrossBorderDynamicVat = false,
                    HomeTaxRate = homeTaxRate,
                    HomeTaxRatesByGroup = homeTaxRatesByGroup
                });

                if (pricesIncludeTax)
                {
                    effectiveAdjustedSubTotal = currencyService.Round(strippedBaseResult.AdjustedSubTotal + providerLineTax, currencyCode);
                }

                if (shippingPricesIncludeTax)
                {
                    effectiveNetShipping = currencyService.Round(Math.Max(0m, strippedBaseResult.NetShipping + providerShippingTax), currencyCode);
                }

                providerExclusiveTaxToAdd =
                    (pricesIncludeTax ? 0m : providerLineTax) +
                    (shippingPricesIncludeTax ? 0m : providerShippingTax);
            }
            else
            {
                providerExclusiveTaxToAdd = pricesIncludeTax
                    ? (shippingPricesIncludeTax ? 0m : providerShippingTax)
                    : (shippingPricesIncludeTax ? providerLineTax : providerTotalTax);
            }

            var paymentFeeTax = feeTaxable && baseResult.PaymentFee > 0m
                ? currencyService.Round(baseResult.PaymentFee * (feeTaxRate / 100m), currencyCode)
                : 0m;

            var recalcPostTaxDeltaExternal = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService);
            invoice.SubTotal = baseResult.SubTotal;
            invoice.Discount = baseResult.Discount;
            invoice.AdjustedSubTotal = effectiveAdjustedSubTotal;
            invoice.PaymentFee = baseResult.PaymentFee > 0m ? baseResult.PaymentFee : null;
            invoice.Tax = currencyService.Round(providerTotalTax + paymentFeeTax, currencyCode);
            invoice.Total = Math.Max(0m, currencyService.Round(
                invoice.AdjustedSubTotal + providerExclusiveTaxToAdd + paymentFeeTax + effectiveNetShipping + baseResult.PaymentFee + recalcPostTaxDeltaExternal,
                currencyCode));

            var externalShippingDiscount = Math.Max(0m, currencyService.Round(baseResult.Shipping - baseResult.NetShipping, currencyCode));
            var reconciledExternalShipping = !isTaxExempt && stripHomeVatForExternalProvider && shippingPricesIncludeTax
                ? currencyService.Round(Math.Max(0m, effectiveNetShipping + externalShippingDiscount), currencyCode)
                : baseResult.Shipping;
            InvoiceTaxShippingHelper.ReconcileOrderShippingCosts(
                orders,
                rawOrderShippings,
                reconciledExternalShipping,
                currencyCode,
                currencyService);

            var shippingRateDenominator = shippingPricesIncludeTax && !stripHomeVatForExternalProvider
                ? netTaxableShippingForProvider - orchestrationResult.ProviderResult.ShippingTax
                : netTaxableShippingForProvider;
            decimal? effectiveShippingTaxRate = !isTaxExempt && shippingRateDenominator > 0m
                ? Math.Round((orchestrationResult.ProviderResult.ShippingTax / shippingRateDenominator) * 100m, 4)
                : null;
            SetEffectiveShippingTaxRate(invoice, effectiveShippingTaxRate);
            SetInvoiceTaxMetadata(
                invoice,
                orchestrationResult.ProviderAlias,
                orchestrationResult.ProviderResult.TransactionId,
                orchestrationResult.ProviderResult.IsEstimated,
                orchestrationResult.ProviderResult.EstimationReason);
            var giftCardTotal = currencyService.Round(
                allLineItems
                    .Where(li => li.LineItemType == LineItemType.GiftCard)
                    .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity))),
                currencyCode);
            var providerNetShipping = stripHomeVatForExternalProvider && shippingPricesIncludeTax
                ? netTaxableShippingForProvider
                : (shippingPricesIncludeTax
                    ? Math.Max(0m, currencyService.Round(netTaxableShippingForProvider - providerShippingTax, currencyCode))
                    : netTaxableShippingForProvider);
            var providerNetSubTotal = pricesIncludeTax
                ? Math.Max(0m, currencyService.Round(invoice.AdjustedSubTotal - giftCardTotal - providerLineTax, currencyCode))
                : Math.Max(0m, currencyService.Round(invoice.AdjustedSubTotal - giftCardTotal, currencyCode));
            var providerCoveredTotal = currencyService.Round(providerNetSubTotal + providerNetShipping + providerTotalTax, currencyCode);
            SetInvoiceTaxLifecycleMetadata(
                invoice,
                shippingPricesIncludeTax,
                providerTotalTax,
                providerShippingTax,
                providerNetShipping,
                providerCoveredTotal);
            return null;
        }

        var isShippingTaxable = false;
        decimal? shippingTaxRate = null;

        if (!isTaxExempt && !string.IsNullOrWhiteSpace(countryCode) && taxableShippingTotal > 0)
        {
            var shippingTaxConfiguration = await taxProviderManager.GetShippingTaxConfigurationAsync(
                countryCode,
                stateCode,
                ct) ?? ShippingTaxConfigurationResult.NotTaxed();

            isShippingTaxable = shippingTaxConfiguration.Mode != ShippingTaxMode.NotTaxed;
            shippingTaxRate = shippingTaxConfiguration.Mode == ShippingTaxMode.FixedRate
                ? shippingTaxConfiguration.Rate
                : null;
        }

        allLineItems.RecordReplacedHomeTaxRates(enableCrossBorderDynamicVat && !isTaxExempt, pricesIncludeTax, homeTaxRatesByGroup);
        var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = allLineItems,
            ShippingAmount = shippingTotal,
            TaxableShippingAmount = isTaxExempt && !shippingPricesIncludeTax ? 0m : taxableShippingTotal,
            CurrencyCode = currencyCode,
            IsShippingTaxable = !isTaxExempt && isShippingTaxable,
            ShippingTaxRate = isTaxExempt ? 0m : shippingTaxRate,
            IsTaxExempt = isTaxExempt,
            RoundingMode = roundingMode,
            PaymentFeeAmount = existingPaymentFee,
            IsPaymentFeeTaxable = feeTaxable,
            PaymentFeeTaxRate = feeTaxRate,
            PricesIncludeTax = pricesIncludeTax,
            ShippingPricesIncludeTax = shippingPricesIncludeTax,
            EnableCrossBorderDynamicVat = enableCrossBorderDynamicVat,
            HomeTaxRate = homeTaxRate,
            HomeTaxRatesByGroup = homeTaxRatesByGroup
        });

        var recalcPostTaxDelta = InvoicePostTaxAdjustmentHelper.GetPostTaxAdjustmentsDelta(invoice, currencyService);
        invoice.SubTotal = calcResult.SubTotal;
        invoice.Discount = calcResult.Discount;
        invoice.AdjustedSubTotal = calcResult.AdjustedSubTotal;
        invoice.PaymentFee = calcResult.PaymentFee > 0m ? calcResult.PaymentFee : null;
        invoice.Tax = isTaxExempt ? 0m : calcResult.Tax;
        invoice.Total = Math.Max(0m, currencyService.Round(calcResult.Total + recalcPostTaxDelta, currencyCode));

        InvoiceTaxShippingHelper.ReconcileOrderShippingCosts(
            orders,
            rawOrderShippings,
            calcResult.Shipping,
            currencyCode,
            currencyService);

        SetEffectiveShippingTaxRate(invoice, isTaxExempt ? null : calcResult.EffectiveShippingTaxRate);
        SetInvoiceTaxMetadata(
            invoice,
            orchestrationResult.ProviderAlias,
            transactionId: null,
            isEstimated: orchestrationResult.IsEstimated,
            estimationReason: orchestrationResult.EstimationReason);
        SetInvoiceTaxLifecycleMetadata(invoice, shippingPricesIncludeTax);

        return null;
    }

    private async Task<Dictionary<Guid, decimal>?> ResolveHomeTaxRatesByGroupAsync(
        IEnumerable<LineItem> lineItems,
        bool pricesIncludeTax,
        bool shippingPricesIncludeTax,
        MerchelloSettings effectiveSettings,
        CancellationToken ct)
    {
        if (!pricesIncludeTax && !shippingPricesIncludeTax)
        {
            return null;
        }

        var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
            ? effectiveSettings.HomeTaxCountryCode
            : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);

        var homeRates = new Dictionary<Guid, decimal>();
        foreach (var groupId in lineItems
                     .Where(li => li.TaxGroupId.HasValue && li.TaxGroupId.Value != Guid.Empty)
                     .Select(li => li.TaxGroupId!.Value)
                     .Distinct())
        {
            homeRates[groupId] = await taxService.GetApplicableRateAsync(groupId, homeCountry, null, ct);
        }

        return homeRates;
    }

    private async Task<decimal?> ResolveHomeTaxRateAsync(
        Dictionary<Guid, decimal>? homeTaxRatesByGroup,
        bool shippingPricesIncludeTax,
        MerchelloSettings effectiveSettings,
        CancellationToken ct)
    {
        if (shippingPricesIncludeTax)
        {
            var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
                ? effectiveSettings.HomeTaxCountryCode
                : (effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode);
            var homeShipConfig = await taxProviderManager.GetShippingTaxConfigurationAsync(homeCountry, null, ct);
            // Proportional mode: null so TaxCalculationService computes the net-weighted home shipping rate
            return HomeShippingTaxRateHelper.ResolveHomeShippingTaxRate(homeShipConfig);
        }

        return null;
    }

    private static (bool IsTaxable, decimal TaxRate) ExtractPaymentFeeTaxInfo(
        IEnumerable<LineItem> lineItems,
        bool isTaxExempt)
    {
        if (isTaxExempt)
        {
            return (false, 0m);
        }

        var feeLines = lineItems
            .Where(li => li.LineItemType == LineItemType.PaymentFee)
            .ToList();
        if (feeLines.Count == 0)
        {
            return (false, 0m);
        }

        var grossFee = feeLines.Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)));
        if (grossFee <= 0m)
        {
            return (false, 0m);
        }

        var weightedRate = feeLines
            .Where(li => li.IsTaxable && li.TaxRate > 0m)
            .Sum(li => Math.Max(0m, li.Amount * Math.Max(1, li.Quantity)) * li.TaxRate) / grossFee;
        return weightedRate > 0m ? (true, weightedRate) : (false, 0m);
    }

    private async Task<Address?> ResolveOriginTaxAddressAsync(
        Guid? originWarehouseId,
        MerchelloSettings effectiveSettings,
        CancellationToken ct,
        bool fallbackToDefaultCountry = true)
    {
        if (warehouseService != null)
        {
            if (originWarehouseId.HasValue && originWarehouseId.Value != Guid.Empty)
            {
                var wh = await warehouseService.GetWarehouseByIdAsync(originWarehouseId.Value, ct);
                if (!string.IsNullOrWhiteSpace(wh?.Address?.CountryCode))
                {
                    return wh.Address;
                }
            }

            var warehouses = await warehouseService.GetWarehouses(ct);
            var firstWithCountry = warehouses.FirstOrDefault(w => !string.IsNullOrWhiteSpace(w.Address?.CountryCode));
            if (firstWithCountry != null)
            {
                return firstWithCountry.Address;
            }
        }

        return fallbackToDefaultCountry && !string.IsNullOrWhiteSpace(effectiveSettings.DefaultShippingCountry)
            ? new Address { CountryCode = effectiveSettings.DefaultShippingCountry }
            : null;
    }

    private List<TaxableLineItem> StripEmbeddedHomeVatFromTaxableLineItems(
        List<TaxableLineItem> items,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        string currencyCode)
    {
        var stripped = new List<TaxableLineItem>(items.Count);
        foreach (var item in items)
        {
            var unitAmount = item.Amount;
            if (item.IsTaxable && item.PricesIncludeTax != false && unitAmount > 0m)
            {
                decimal? rate = null;
                if (item.TaxGroupId.HasValue &&
                    homeTaxRatesByGroup != null &&
                    homeTaxRatesByGroup.TryGetValue(item.TaxGroupId.Value, out var groupRate))
                {
                    rate = groupRate;
                }
                else if (homeTaxRate is > 0m)
                {
                    rate = homeTaxRate.Value;
                }

                if (rate is > 0m)
                {
                    unitAmount = currencyService.Round(unitAmount / (1m + (rate.Value / 100m)), currencyCode);
                }
            }

            stripped.Add(new TaxableLineItem
            {
                LineItemId = item.LineItemId,
                Sku = item.Sku,
                Name = item.Name,
                Amount = unitAmount,
                Quantity = item.Quantity,
                TaxGroupId = item.TaxGroupId,
                TaxCode = item.TaxCode,
                IsTaxable = item.IsTaxable,
                PricesIncludeTax = false
            });
        }

        return stripped;
    }

    private static decimal ResolveEffectiveHomeShippingRate(
        List<LineItem> lineItems,
        IReadOnlyDictionary<Guid, decimal>? homeTaxRatesByGroup,
        decimal? homeTaxRate,
        bool pricesIncludeTax)
    {
        if (homeTaxRate.HasValue)
        {
            return Math.Max(0m, homeTaxRate.Value);
        }

        if (homeTaxRatesByGroup == null || homeTaxRatesByGroup.Count == 0)
        {
            return 0m;
        }

        var sellable = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();
        var totalWeight = 0m;
        var weightedRateSum = 0m;
        foreach (var li in sellable)
        {
            var lineTotal = Math.Max(0m, li.Amount * li.Quantity);
            var rate = li.IsTaxable && li.TaxGroupId.HasValue && homeTaxRatesByGroup.TryGetValue(li.TaxGroupId.Value, out var groupRate)
                ? Math.Max(0m, groupRate)
                : 0m;
            var weight = li.GetPricesIncludeTax(pricesIncludeTax) && rate > 0m
                ? lineTotal / (1m + (rate / 100m))
                : lineTotal;
            totalWeight += weight;
            weightedRateSum += weight * rate;
        }

        return totalWeight > 0m ? weightedRateSum / totalWeight : 0m;
    }

    private static Dictionary<string, string>? ExtractTaxProviderExtendedData(Invoice invoice)
    {
        if (invoice.ExtendedData == null ||
            !invoice.ExtendedData.TryGetValue(TaxLifecycleExtendedDataKeys.TaxJarExemptionType, out var raw))
        {
            return null;
        }

        var value = raw?.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [TaxLifecycleExtendedDataKeys.TaxJarExemptionType] = value.Trim()
        };
    }

    private static void SetInvoiceTaxLifecycleMetadata(
        Invoice invoice,
        bool shippingPricesIncludeTax,
        decimal? providerTotalTax = null,
        decimal? providerShippingTax = null,
        decimal? providerNetShipping = null,
        decimal? providerCoveredTotal = null)
    {
        invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ShippingPricesIncludeTax] = shippingPricesIncludeTax;

        if (providerTotalTax.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderTotalTax] = providerTotalTax.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderTotalTax);
        }

        if (providerShippingTax.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderShippingTax] = providerShippingTax.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderShippingTax);
        }

        if (providerNetShipping.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderNetShipping] = providerNetShipping.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderNetShipping);
        }

        if (providerCoveredTotal.HasValue)
        {
            invoice.ExtendedData[TaxLifecycleExtendedDataKeys.ProviderCoveredTotal] = providerCoveredTotal.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(TaxLifecycleExtendedDataKeys.ProviderCoveredTotal);
        }
    }

    private static void ApplyProviderLineResultsToLineItems(
        IReadOnlyCollection<LineItem> lineItems,
        IReadOnlyCollection<LineTaxResult> lineResults)
    {
        if (lineResults.Count == 0)
        {
            return;
        }

        var taxableLineItems = lineItems
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .ToList();

        var byId = taxableLineItems.ToDictionary(li => li.Id);
        var bySku = taxableLineItems
            .Where(li => !string.IsNullOrWhiteSpace(li.Sku))
            .GroupBy(li => li.Sku!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => new Queue<LineItem>(g), StringComparer.OrdinalIgnoreCase);

        foreach (var lineResult in lineResults)
        {
            LineItem? lineItem = null;

            if (lineResult.LineItemId.HasValue && byId.TryGetValue(lineResult.LineItemId.Value, out var idMatch))
            {
                lineItem = idMatch;
            }
            else if (!string.IsNullOrWhiteSpace(lineResult.Sku)
                     && bySku.TryGetValue(lineResult.Sku, out var skuMatches)
                     && skuMatches.Count > 0)
            {
                lineItem = skuMatches.Dequeue();
            }

            if (lineItem == null)
            {
                continue;
            }

            lineItem.TaxRate = lineResult.TaxRate;
            lineItem.IsTaxable = lineResult.IsTaxable;
        }
    }

    private static void SetEffectiveShippingTaxRate(Invoice invoice, decimal? effectiveShippingTaxRate)
    {
        if (effectiveShippingTaxRate.HasValue)
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.EffectiveShippingTaxRate] = effectiveShippingTaxRate.Value;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.EffectiveShippingTaxRate);
        }
    }

    private static void SetInvoiceTaxMetadata(
        Invoice invoice,
        string? providerAlias,
        string? transactionId,
        bool isEstimated,
        string? estimationReason)
    {
        if (!string.IsNullOrWhiteSpace(providerAlias))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderAlias] = providerAlias;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.TaxProviderAlias);
        }

        if (!string.IsNullOrWhiteSpace(transactionId))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxProviderTransactionId] = transactionId;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.TaxProviderTransactionId);
        }

        invoice.ExtendedData[Constants.ExtendedDataKeys.TaxIsEstimated] = isEstimated;

        if (!string.IsNullOrWhiteSpace(estimationReason))
        {
            invoice.ExtendedData[Constants.ExtendedDataKeys.TaxEstimationReason] = estimationReason;
        }
        else
        {
            invoice.ExtendedData.Remove(Constants.ExtendedDataKeys.TaxEstimationReason);
        }
    }

    /// <summary>
    /// Gets the portion of shipping that should be taxed, excluding shipping from providers
    /// where rates already include tax (RatesIncludeTax = true).
    /// Handles both flat-rate/option-backed orders and dynamic carrier orders (ShippingOptionId == Guid.Empty).
    /// <paramref name="shippingTotal"/> is made of the costs from before a VAT adjustment, so those are subtracted too.
    /// </summary>
    private async Task<decimal> GetTaxableShippingTotalAsync(
        Invoice invoice,
        decimal shippingTotal,
        CancellationToken ct)
    {
        if (invoice.Orders == null || !invoice.Orders.Any() || shippingTotal <= 0)
        {
            return shippingTotal;
        }

        var proposedOrders = invoice.Orders
            .Select(o => (o.ShippingOptionId, o.ShippingProviderKey, InvoiceTaxShippingHelper.ResolveRawOrderShippingCost(o)))
            .ToList();

        return await GetTaxableShippingTotalForProposedOrdersAsync(proposedOrders, shippingTotal, ct);
    }

    private async Task<decimal> GetTaxableShippingTotalForProposedOrdersAsync(
        IReadOnlyCollection<(Guid ShippingOptionId, string? ProviderKey, decimal ShippingCost)> proposedOrders,
        decimal shippingTotal,
        CancellationToken ct)
    {
        if (proposedOrders.Count == 0 || shippingTotal <= 0)
        {
            return shippingTotal;
        }

        var taxInclusiveShipping = 0m;
        var providerRatesIncludeTaxCache = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        async Task<bool> DoesProviderIncludeTaxAsync(string providerKey)
        {
            if (providerRatesIncludeTaxCache.TryGetValue(providerKey, out var cached))
            {
                return cached;
            }

            var provider = await shippingProviderManager.GetProviderAsync(providerKey, requireEnabled: false, ct);
            var includesTax = provider?.Metadata.RatesIncludeTax == true;
            providerRatesIncludeTaxCache[providerKey] = includesTax;
            return includesTax;
        }

        var shippingOptionIds = proposedOrders
            .Where(o => o.ShippingOptionId != Guid.Empty)
            .Select(o => o.ShippingOptionId)
            .Distinct()
            .ToList();

        foreach (var shippingOptionId in shippingOptionIds)
        {
            var shippingOption = await shippingService.GetShippingOptionByIdAsync(shippingOptionId, ct);
            var providerKey = shippingOption?.ProviderKey;
            if (string.IsNullOrWhiteSpace(providerKey))
            {
                providerKey = proposedOrders
                    .FirstOrDefault(o => o.ShippingOptionId == shippingOptionId && !string.IsNullOrWhiteSpace(o.ProviderKey))
                    .ProviderKey;
            }

            if (string.IsNullOrWhiteSpace(providerKey))
            {
                continue;
            }

            if (await DoesProviderIncludeTaxAsync(providerKey))
            {
                taxInclusiveShipping += proposedOrders
                    .Where(o => o.ShippingOptionId == shippingOptionId)
                    .Sum(o => o.ShippingCost);
            }
        }

        var dynamicProviderKeys = proposedOrders
            .Where(o => o.ShippingOptionId == Guid.Empty && !string.IsNullOrWhiteSpace(o.ProviderKey))
            .Select(o => o.ProviderKey!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var providerKey in dynamicProviderKeys)
        {
            if (await DoesProviderIncludeTaxAsync(providerKey))
            {
                taxInclusiveShipping += proposedOrders
                    .Where(o => o.ShippingOptionId == Guid.Empty &&
                                string.Equals(o.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase))
                    .Sum(o => o.ShippingCost);
            }
        }

        return Math.Max(0, shippingTotal - taxInclusiveShipping);
    }

    private decimal ResolveGroupShippingCost(OrderGroup group, Invoice invoice, string effectiveStoreCurrency)
    {
        if (group.AvailableShippingOptions == null || group.AvailableShippingOptions.Count == 0)
        {
            return 0m;
        }

        var selectionKey = group.SelectedShippingOptionId;
        var selectedOption = !string.IsNullOrWhiteSpace(selectionKey)
            ? group.AvailableShippingOptions.FirstOrDefault(o => o.SelectionKey == selectionKey)
            : null;

        var option = selectedOption ?? group.AvailableShippingOptions.OrderBy(o => o.Cost).FirstOrDefault();
        if (option == null)
        {
            return 0m;
        }

        return ConvertStoreToPresentmentCurrency(invoice, option.Cost, invoice.CurrencyCode, effectiveStoreCurrency);
    }

    private static bool IsMatchingOrderForShipping(
        Order order,
        Guid warehouseId,
        Guid shippingOptionId,
        string? providerKey,
        string? serviceCode)
    {
        if (!CanEditOrder(order))
        {
            return false;
        }

        if (order.WarehouseId != warehouseId)
        {
            return false;
        }

        if (shippingOptionId != Guid.Empty)
        {
            return order.ShippingOptionId == shippingOptionId;
        }

        if (!string.IsNullOrWhiteSpace(providerKey) && !string.IsNullOrWhiteSpace(serviceCode))
        {
            return order.ShippingOptionId == Guid.Empty &&
                   string.Equals(order.ShippingProviderKey, providerKey, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(order.ShippingServiceCode, serviceCode, StringComparison.OrdinalIgnoreCase);
        }

        // Explicit no-shipping order (not a dynamic provider order).
        return order.ShippingOptionId == Guid.Empty &&
               string.IsNullOrWhiteSpace(order.ShippingProviderKey) &&
               string.IsNullOrWhiteSpace(order.ShippingServiceCode);
    }

    private decimal ConvertPresentmentToStoreCurrency(Invoice invoice, decimal presentmentAmount, string effectiveStoreCurrency)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? effectiveStoreCurrency
            : invoice.StoreCurrencyCode;

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.Equals(invoice.CurrencyCode, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(presentmentAmount, storeCurrency);
        }

        if (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m)
        {
            return currencyService.Round(presentmentAmount, storeCurrency);
        }

        return currencyService.Round(presentmentAmount * invoice.PricingExchangeRate.Value, storeCurrency);
    }

    private decimal ConvertStoreToPresentmentCurrency(Invoice invoice, decimal storeAmount, string? currencyCode, string effectiveStoreCurrency)
    {
        var presentmentCurrency = string.IsNullOrWhiteSpace(currencyCode)
            ? effectiveStoreCurrency
            : currencyCode;

        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) ||
            string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode))
        {
            return currencyService.Round(storeAmount, presentmentCurrency);
        }

        if (string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return currencyService.Round(storeAmount, presentmentCurrency);
        }

        if (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m)
        {
            return currencyService.Round(storeAmount, presentmentCurrency);
        }

        return currencyService.ConvertToPresentmentCurrency(
            storeAmount,
            invoice.PricingExchangeRate.Value,
            presentmentCurrency);
    }

    private void ApplyPricingRateToStoreAmounts(Invoice invoice, IReadOnlyCollection<Order> orders)
    {
        if (string.IsNullOrWhiteSpace(invoice.CurrencyCode) || string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode))
        {
            return;
        }

        if (string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            invoice.SubTotalInStoreCurrency = null;
            invoice.DiscountInStoreCurrency = null;
            invoice.TaxInStoreCurrency = null;
            invoice.TotalInStoreCurrency = null;
            invoice.PaymentFeeInStoreCurrency = null;

            foreach (var order in orders)
            {
                order.ShippingCostInStoreCurrency = null;
                order.DeliveryDateSurchargeInStoreCurrency = null;

                foreach (var lineItem in order.LineItems ?? [])
                {
                    lineItem.AmountInStoreCurrency = null;
                    lineItem.CostInStoreCurrency = null;
                    lineItem.OriginalAmountInStoreCurrency = null;
                }
            }

            return;
        }

        if (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m)
        {
            return;
        }

        var rate = invoice.PricingExchangeRate.Value;
        var storeCurrency = invoice.StoreCurrencyCode;

        foreach (var order in orders)
        {
            order.ShippingCostInStoreCurrency = currencyService.Round(order.ShippingCost * rate, storeCurrency);
            if (order.DeliveryDateSurcharge.HasValue)
            {
                order.DeliveryDateSurchargeInStoreCurrency = currencyService.Round(order.DeliveryDateSurcharge.Value * rate, storeCurrency);
            }

            foreach (var lineItem in order.LineItems ?? [])
            {
                lineItem.AmountInStoreCurrency = currencyService.Round(lineItem.Amount * rate, storeCurrency);

                if (lineItem.Cost > 0)
                {
                    lineItem.CostInStoreCurrency = currencyService.Round(lineItem.Cost * rate, storeCurrency);
                }
                else
                {
                    lineItem.CostInStoreCurrency = null;
                }

                if (lineItem.OriginalAmount.HasValue)
                {
                    lineItem.OriginalAmountInStoreCurrency = currencyService.Round(lineItem.OriginalAmount.Value * rate, storeCurrency);
                }
            }
        }

        invoice.SubTotalInStoreCurrency = currencyService.Round(invoice.SubTotal * rate, storeCurrency);
        invoice.DiscountInStoreCurrency = currencyService.Round(invoice.Discount * rate, storeCurrency);
        invoice.TaxInStoreCurrency = currencyService.Round(invoice.Tax * rate, storeCurrency);
        invoice.TotalInStoreCurrency = currencyService.Round(invoice.Total * rate, storeCurrency);
        invoice.PaymentFeeInStoreCurrency = invoice.PaymentFee.HasValue
            ? currencyService.Round(invoice.PaymentFee.Value * rate, storeCurrency)
            : null;
    }

    private static string BuildEditNote(List<string> changes, string? editReason)
    {
        var note = "**Invoice Edited**\n\n";

        if (changes.Any())
        {
            note += "Changes:\n";
            foreach (var change in changes)
            {
                note += $"- {change}\n";
            }
        }

        if (!string.IsNullOrWhiteSpace(editReason))
        {
            note += $"\nReason: {editReason}";
        }

        return note;
    }

    /// <summary>
    /// Creates a custom line item from the DTO, looking up tax group info if needed.
    /// Uses centralized geographic tax rate lookup when shipping address is available.
    /// </summary>
    private async Task<LineItem> CreateCustomLineItemAsync(
        MerchelloDbContext? db,
        Guid orderId,
        AddCustomItemDto customItem,
        Address? shippingAddress,
        CancellationToken cancellationToken,
        TaxGroup? preloadedTaxGroup = null,
        Address? preloadedOriginAddress = null)
    {
        decimal taxRate = 0;
        bool isTaxable = customItem.TaxGroupId.HasValue;
        string? taxGroupName = null;

        if (customItem.TaxGroupId.HasValue)
        {
            var taxGroup = preloadedTaxGroup
                ?? (db != null
                    ? await db.TaxGroups
                        .AsNoTracking()
                        .FirstOrDefaultAsync(tg => tg.Id == customItem.TaxGroupId.Value, cancellationToken)
                    : null);

            if (taxGroup != null)
            {
                taxGroupName = taxGroup.Name;

                var customRuntime = _storeSettingsService != null
                    ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
                    : null;
                var customEffectiveSettings = customRuntime?.Merchello ?? _settings;
                var customTaxAddress = shippingAddress;
                if (customEffectiveSettings.TaxCalculationSource == TaxCalculationSource.Origin)
                {
                    var originAddress = !string.IsNullOrWhiteSpace(preloadedOriginAddress?.CountryCode)
                        ? preloadedOriginAddress
                        : await ResolveOriginTaxAddressAsync(customRuntime?.DefaultWarehouseId, customEffectiveSettings, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(originAddress?.CountryCode))
                    {
                        customTaxAddress = originAddress;
                    }
                }

                // Use centralized geographic lookup if address available
                if (!string.IsNullOrWhiteSpace(customTaxAddress?.CountryCode))
                {
                    taxRate = await taxService.GetApplicableRateAsync(
                        customItem.TaxGroupId.Value,
                        customTaxAddress.CountryCode,
                        customTaxAddress.CountyState?.RegionCode,
                        cancellationToken);
                }
                else
                {
                    // Fallback to base rate if no address
                    taxRate = taxGroup.TaxPercentage;
                }
            }
            else
            {
                logger.LogWarning("Tax group {TaxGroupId} not found for custom item", customItem.TaxGroupId);
                isTaxable = false;
            }
        }

        var resolvedTaxGroupId = isTaxable ? customItem.TaxGroupId : null;
        return LineItemFactory.CreateCustomLineItem(
            orderId: orderId,
            name: customItem.Name,
            sku: string.IsNullOrWhiteSpace(customItem.Sku) ? $"CUSTOM-{DateTime.UtcNow.Ticks}" : customItem.Sku,
            amount: customItem.Price,
            cost: customItem.Cost,
            quantity: customItem.Quantity,
            isTaxable: isTaxable,
            taxRate: taxRate,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.IsPhysicalProduct] = customItem.IsPhysicalProduct,
                ["TaxGroupId"] = resolvedTaxGroupId?.ToString() ?? string.Empty,
                ["TaxGroupName"] = taxGroupName ?? string.Empty
            },
            taxGroupId: resolvedTaxGroupId);
    }

    private static List<CustomItemAddonDto> GetValidCustomItemAddons(AddCustomItemDto customItem)
    {
        return (customItem.Addons ?? [])
            .Where(addon =>
                !string.IsNullOrWhiteSpace(addon.Key) &&
                !string.IsNullOrWhiteSpace(addon.Value))
            .ToList();
    }

    private static List<LineItem> CreateCustomAddonLineItems(
        Guid orderId,
        string parentSku,
        Guid parentLineItemId,
        AddCustomItemDto customItem,
        bool isTaxable,
        decimal taxRate,
        Guid? taxGroupId = null)
    {
        var safeParentSku = string.IsNullOrWhiteSpace(parentSku)
            ? $"CUSTOM-{Guid.NewGuid():N}"[..20]
            : parentSku.Trim();
        var addons = GetValidCustomItemAddons(customItem);
        if (!addons.Any())
        {
            return [];
        }

        List<LineItem> lineItems = [];
        for (var i = 0; i < addons.Count; i++)
        {
            var addon = addons[i];
            var addonName = $"{addon.Key.Trim()}: {addon.Value.Trim()}";
            var addonSku = BuildCustomAddonSku(safeParentSku, addon, i);

            var addonLineItem = LineItemFactory.CreateAddonForOrderEdit(
                orderId: orderId,
                parentSku: safeParentSku,
                parentLineItemId: parentLineItemId,
                name: addonName,
                sku: addonSku,
                priceAdjustment: addon.PriceAdjustment,
                quantity: customItem.Quantity,
                isTaxable: isTaxable,
                taxRate: taxRate,
                extendedData: new Dictionary<string, object>
                {
                    ["CustomAddonKey"] = addon.Key.Trim(),
                    ["CustomAddonValue"] = addon.Value.Trim(),
                    ["CostAdjustment"] = addon.CostAdjustment,
                    ["SkuSuffix"] = addon.SkuSuffix?.Trim() ?? string.Empty,
                    ["IsAddon"] = true
                },
                taxGroupId: taxGroupId);
            addonLineItem.Cost = addon.CostAdjustment;

            lineItems.Add(addonLineItem);
        }

        return lineItems;
    }

    private static string BuildCustomAddonSku(string parentSku, CustomItemAddonDto addon, int index)
    {
        var suffix = addon.SkuSuffix?.Trim();
        var raw = !string.IsNullOrWhiteSpace(suffix)
            ? $"{parentSku}-{suffix}"
            : $"{parentSku}-ADDON-{index + 1}";
        return raw.Length <= 200 ? raw : raw[..200];
    }

    /// <summary>
    /// Builds a grouping context for new products being added and calls the strategy.
    /// Assigns unique virtual line item IDs so duplicate products (e.g., different add-ons or warehouses)
    /// and multi-warehouse splits map back cleanly without collisions.
    /// </summary>
    private async Task<(OrderGroupingResult GroupingResult, Dictionary<Guid, AddProductToOrderDto> LineItemMap)> BuildGroupingForNewItemsAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<AddProductToOrderDto> productsToAdd,
        string effectiveStoreCurrency,
        CancellationToken cancellationToken)
    {
        var lineItemMap = new Dictionary<Guid, AddProductToOrderDto>();
        if (!productsToAdd.Any())
        {
            return (new OrderGroupingResult { Groups = [] }, lineItemMap);
        }

        // Load products with necessary relationships
        var productIds = productsToAdd.Select(p => p.ProductId).Distinct().ToList();
        var products = productIds.Any()
            ? await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot!)
                    .ThenInclude(pr => pr!.ProductRootWarehouses.OrderBy(prw => prw.PriorityOrder))
                        .ThenInclude(prw => prw.Warehouse)
                            
                .Include(p => p.ProductRoot!)
                    .ThenInclude(pr => pr!.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                            .ThenInclude(w => w!.ShippingOptions)
                                
                .Include(p => p.ProductWarehouses)
                    .ThenInclude(pw => pw.Warehouse)
                .Include(p => p.ShippingOptions)
                .Include(p => p.AllowedShippingOptions)
                .Include(p => p.ExcludedShippingOptions)
                .Where(p => productIds.Contains(p.Id))
                .AsSplitQuery()
                .ToDictionaryAsync(p => p.Id, cancellationToken)
            : new Dictionary<Guid, Product>();

        // Load warehouses
        var warehouseIds = productsToAdd.Select(p => p.WarehouseId)
            .Distinct()
            .ToList();

        var warehouses = await db.Warehouses
            .AsNoTracking()
            .Include(w => w.ShippingOptions)
                
            
            .Where(w => warehouseIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, cancellationToken);

        // Build virtual basket with unique line item IDs for each product entry being added
        List<LineItem> virtualLineItems = [];
        var lineItemShippingSelections = new Dictionary<Guid, (Guid WarehouseId, string SelectionKey)>();

        foreach (var productDto in productsToAdd)
        {
            if (!products.TryGetValue(productDto.ProductId, out var product))
            {
                continue;
            }

            // Digital products do not require warehouse/shipping grouping
            if (product.ProductRoot?.IsDigitalProduct == true)
            {
                continue;
            }

            var effectiveProductPrice = product.GetEffectiveSalePricing().EffectivePrice;
            var virtualLineItemId = Guid.NewGuid();
            var virtualItem = LineItemFactory.CreateVirtualForPreview(
                productId: productDto.ProductId,
                name: product.Name ?? "Product",
                sku: product.Sku ?? string.Empty,
                quantity: productDto.Quantity,
                unitPrice: effectiveProductPrice);
            virtualItem.Id = virtualLineItemId;
            virtualItem.Amount = effectiveProductPrice;
            virtualLineItems.Add(virtualItem);
            lineItemMap[virtualLineItemId] = productDto;

            // Record the explicit shipping selection (convert Guid to SelectionKey format)
            var selectionKey = !string.IsNullOrWhiteSpace(productDto.SelectionKey)
                ? productDto.SelectionKey
                : productDto.ShippingOptionId != Guid.Empty
                    ? Shipping.Extensions.SelectionKeyExtensions.ForShippingOption(productDto.ShippingOptionId)
                    : string.Empty;

            if (productDto.WarehouseId != Guid.Empty && !string.IsNullOrWhiteSpace(selectionKey))
            {
                lineItemShippingSelections[virtualLineItemId] = (productDto.WarehouseId, selectionKey);
            }
        }

        if (virtualLineItems.Count == 0)
        {
            return (new OrderGroupingResult { Groups = [] }, lineItemMap);
        }

        // Build the virtual basket
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? effectiveStoreCurrency
            : invoice.StoreCurrencyCode;

        var currencySymbol = currencyService.GetCurrency(storeCurrency).Symbol;
        var virtualBasket = basketFactory.Create(invoice.CustomerId, storeCurrency, currencySymbol);
        virtualBasket.LineItems = virtualLineItems;
        virtualBasket.BillingAddress = invoice.BillingAddress;
        virtualBasket.ShippingAddress = invoice.ShippingAddress;

        // Build the grouping context
        var context = new OrderGroupingContext
        {
            Basket = virtualBasket,
            BillingAddress = invoice.BillingAddress,
            ShippingAddress = invoice.ShippingAddress,
            CustomerId = invoice.CustomerId,
            CustomerEmail = invoice.BillingAddress?.Email,
            Products = products,
            Warehouses = warehouses,
            LineItemShippingSelections = lineItemShippingSelections
        };

        // Get the strategy and execute grouping
        var strategy = strategyResolver.GetStrategy();
        logger.LogDebug("Using order grouping strategy: {StrategyKey} for order edit", strategy.Metadata.Key);

        var groupingResult = await strategy.GroupItemsAsync(context, cancellationToken);

        return (groupingResult, lineItemMap);
    }

    /// <summary>
    /// Adds a product line item to an order using the allocated quantity, including add-on validation.
    /// Stock validation and reservation are handled outside the write scope prior to calling this method.
    /// </summary>
    private async Task<(bool Success, bool Added, bool IsDigital, string? ProductName, string? ErrorMessage)> AddProductLineItemAsync(
        MerchelloDbContext? db,
        Invoice invoice,
        Order targetOrder,
        AddProductToOrderDto productDto,
        int allocatedQuantity,
        Address? shippingAddress,
        string currencyCode,
        string effectiveStoreCurrency,
        List<string> changes,
        IReadOnlyDictionary<(Guid ProductId, int Quantity), AddedProductPrice> addedProductPrices,
        CancellationToken cancellationToken,
        Product? preloadedProduct = null,
        Address? preloadedOriginAddress = null)
    {
        var product = preloadedProduct
            ?? (db != null
                ? await db.Products
                    .Include(p => p.ProductRoot!)
                    .ThenInclude(pr => pr.TaxGroup)
                    .FirstOrDefaultAsync(p => p.Id == productDto.ProductId, cancellationToken)
                : null);

        if (product == null)
        {
            logger.LogWarning("Product {ProductId} not found when adding to order", productDto.ProductId);
            return (true, false, false, null, null); // Skip missing products, don't fail the whole operation
        }

        var (normalizedAddons, addonValidationError) = ValidateOrderAddons(
            product.ProductRoot?.ProductOptions ?? [],
            productDto.Addons);
        if (!string.IsNullOrWhiteSpace(addonValidationError))
        {
            return (false, false, false, null, addonValidationError);
        }

        var quantity = allocatedQuantity;

        // Determine tax info using the active tax provider
        var taxRate = 0m;
        var isTaxable = false;
        var taxGroupId = product.ProductRoot?.TaxGroupId;

        var addedPrice = addedProductPrices.TryGetValue((product.Id, productDto.Quantity), out var resolvedPrice)
            ? resolvedPrice
            : new AddedProductPrice(
                ConvertStoreToPresentmentCurrency(invoice, product.GetEffectiveSalePricing().EffectivePrice, currencyCode, effectiveStoreCurrency),
                invoice.PricesIncludeTax,
                invoice.PricesIncludeTax);
        var unitPrice = addedPrice.UnitPrice;

        var addProductRuntime = _storeSettingsService != null
            ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var addProductSettings = addProductRuntime?.Merchello ?? _settings;
        var addProductOriginAddress = !string.IsNullOrWhiteSpace(preloadedOriginAddress?.CountryCode)
            ? preloadedOriginAddress
            : await ResolveOriginTaxAddressAsync(
                invoice.Orders?.FirstOrDefault(o => o.WarehouseId != Guid.Empty)?.WarehouseId ?? addProductRuntime?.DefaultWarehouseId,
                addProductSettings,
                cancellationToken,
                fallbackToDefaultCountry: addProductSettings.TaxCalculationSource == TaxCalculationSource.Origin);
        var effectiveProductTaxAddress = addProductSettings.TaxCalculationSource == TaxCalculationSource.Origin &&
                                         !string.IsNullOrWhiteSpace(addProductOriginAddress?.CountryCode)
            ? addProductOriginAddress
            : shippingAddress;

        if (taxGroupId.HasValue && !string.IsNullOrEmpty(effectiveProductTaxAddress?.CountryCode))
        {
            taxRate = await GetTaxRateFromProviderAsync(
                sku: product.Sku ?? $"PROD-{product.Id:N}"[..20],
                name: product.Name ?? product.ProductRoot?.RootName ?? "Unknown Product",
                amount: unitPrice,
                quantity: quantity,
                taxGroupId: taxGroupId.Value,
                shippingAddress: effectiveProductTaxAddress,
                currencyCode: currencyCode,
                pricesIncludeTax: addedPrice.PricesIncludeTax,
                isTaxExempt: IsInvoiceTaxExempt(invoice),
                originAddress: addProductOriginAddress,
                cancellationToken: cancellationToken);
            isTaxable = taxGroupId.HasValue;
        }

        var addonTaxRate = await GetAddedLineTaxRateAsync(
            invoice, taxGroupId, addedPrice.AddonPricesIncludeTax, taxRate, addProductSettings, cancellationToken);
        taxRate = await GetAddedLineTaxRateAsync(
            invoice, taxGroupId, addedPrice.PricesIncludeTax, taxRate, addProductSettings, cancellationToken);

        // Get product image (use first available from variant or root)
        var imageUrl = product.Images.FirstOrDefault()
            ?? product.ProductRoot?.RootImages.FirstOrDefault();

        // Create parent product line item with cost converted to presentment currency
        var parentSku = product.Sku ?? $"PROD-{product.Id:N}"[..20];
        var isDigital = product.ProductRoot?.IsDigitalProduct ?? false;
        var parentExtendedData = new Dictionary<string, object>
        {
            [Constants.ExtendedDataKeys.IsPhysicalProduct] = !isDigital,
            ["ImageUrl"] = imageUrl ?? string.Empty
        };
        if (isDigital)
        {
            parentExtendedData[Constants.ExtendedDataKeys.IsDigital] = true;
        }

        var parentLineItem = LineItemFactory.CreateProductForOrderEdit(
            orderId: targetOrder.Id,
            product: product,
            quantity: quantity,
            isTaxable: isTaxable,
            taxRate: taxRate,
            extendedData: parentExtendedData,
            unitPriceOverride: unitPrice,
            originalAmountOverride: unitPrice);
        await BundleDigitalParts.MarkAsync(efCoreScopeProvider, [parentLineItem], cancellationToken);
        parentLineItem.SetPricesIncludeTax(addedPrice.PricesIncludeTax);
        parentLineItem.Cost = ConvertStoreToPresentmentCurrency(invoice, product.CostOfGoods, currencyCode, effectiveStoreCurrency);

        targetOrder.LineItems!.Add(parentLineItem);
        db?.LineItems.Add(parentLineItem);
        changes.Add($"Added {quantity}x {parentLineItem.Name}");

        // Create child add-on line items preserving TaxGroupId and presentment-currency Cost
        var addonTaxGroupId = isTaxable ? taxGroupId : null;
        foreach (var addon in normalizedAddons)
        {
            var rawAddonSku = $"{parentSku}{addon.SkuSuffix ?? $"-ADDON-{addon.OptionValueId:N}"[..15]}";
            var addonSku = rawAddonSku.Length <= 200 ? rawAddonSku : rawAddonSku[..200];
            var addonPrice = ConvertStoreToPresentmentCurrency(invoice, addon.PriceAdjustment, currencyCode, effectiveStoreCurrency);
            var addonLineItem = LineItemFactory.CreateAddonForOrderEdit(
                orderId: targetOrder.Id,
                parentSku: parentSku,
                parentLineItemId: parentLineItem.Id,
                name: addon.Name,
                sku: addonSku,
                priceAdjustment: addonPrice,
                quantity: quantity,
                isTaxable: isTaxable,
                taxRate: addonTaxRate,
                extendedData: new Dictionary<string, object>
                {
                    ["OptionId"] = addon.OptionId.ToString(),
                    ["OptionValueId"] = addon.OptionValueId.ToString(),
                    ["CostAdjustment"] = addon.CostAdjustment,
                    ["IsAddon"] = true,
                    ["WeightKg"] = addon.WeightKg ?? 0m,
                    ["LengthCm"] = addon.LengthCm ?? 0m,
                    ["WidthCm"] = addon.WidthCm ?? 0m,
                    ["HeightCm"] = addon.HeightCm ?? 0m
                },
                taxGroupId: addonTaxGroupId);
            addonLineItem.SetPricesIncludeTax(addedPrice.AddonPricesIncludeTax);
            addonLineItem.Cost = ConvertStoreToPresentmentCurrency(invoice, addon.CostAdjustment, currencyCode, effectiveStoreCurrency);

            targetOrder.LineItems.Add(addonLineItem);
            db?.LineItems.Add(addonLineItem);
            changes.Add($"  + Add-on: {addon.Name}");
        }

        return (true, true, isDigital, parentLineItem.Name, null);
    }

    private static (List<OrderAddonDto> NormalizedAddons, string? ErrorMessage) ValidateOrderAddons(
        IReadOnlyCollection<ProductOption> productOptions,
        IReadOnlyList<OrderAddonDto> selectedAddons)
    {
        var addonOptions = productOptions
            .Where(o => !o.IsVariant)
            .ToList();

        var normalizedAddons = selectedAddons
            .GroupBy(a => new { a.OptionId, a.OptionValueId })
            .Select(g => g.First())
            .ToList();

        if (normalizedAddons.Count == 0)
        {
            var missingRequiredWithoutSelections = addonOptions
                .Where(o => o.IsRequired)
                .Select(o => string.IsNullOrWhiteSpace(o.Name) ? "Required add-on" : o.Name!.Trim())
                .ToList();

            if (missingRequiredWithoutSelections.Count > 0)
            {
                return ([], $"Please select required add-on(s): {string.Join(", ", missingRequiredWithoutSelections)}.");
            }

            return ([], null);
        }

        if (addonOptions.Count == 0)
        {
            return ([], "This product does not support add-ons.");
        }

        var optionLookup = addonOptions.ToDictionary(o => o.Id);
        var selectedByOption = normalizedAddons
            .GroupBy(a => a.OptionId)
            .ToDictionary(g => g.Key, g => g.ToList());

        var missingRequiredOptions = addonOptions
            .Where(o => o.IsRequired && !selectedByOption.ContainsKey(o.Id))
            .Select(o => string.IsNullOrWhiteSpace(o.Name) ? "Required add-on" : o.Name!.Trim())
            .ToList();

        if (missingRequiredOptions.Count > 0)
        {
            return ([], $"Please select required add-on(s): {string.Join(", ", missingRequiredOptions)}.");
        }

        foreach (var (optionId, addonsForOption) in selectedByOption)
        {
            if (!optionLookup.TryGetValue(optionId, out var option))
            {
                return ([], "One or more selected add-ons are invalid for this product.");
            }

            if (!option.IsMultiSelect && addonsForOption.Count > 1)
            {
                var optionName = string.IsNullOrWhiteSpace(option.Name) ? "This add-on option" : option.Name;
                return ([], $"{optionName} only allows one selection.");
            }

            var validValueIds = option.ProductOptionValues
                .Select(v => v.Id)
                .ToHashSet();

            if (addonsForOption.Any(addon => !validValueIds.Contains(addon.OptionValueId)))
            {
                var optionName = string.IsNullOrWhiteSpace(option.Name) ? "An add-on option" : option.Name;
                return ([], $"One or more selected values are invalid for {optionName}.");
            }
        }

        var addonsWithCanonicalNames = normalizedAddons
            .Select(addon =>
            {
                if (!optionLookup.TryGetValue(addon.OptionId, out var option))
                {
                    return addon;
                }

                var optionValue = option.ProductOptionValues
                    .FirstOrDefault(v => v.Id == addon.OptionValueId);

                if (optionValue == null)
                {
                    return addon;
                }

                return new OrderAddonDto
                {
                    OptionId = addon.OptionId,
                    OptionValueId = addon.OptionValueId,
                    Name = BuildAddonDisplayName(option.Name, optionValue.Name, addon.Name),
                    PriceAdjustment = optionValue.PriceAdjustment,
                    CostAdjustment = optionValue.CostAdjustment,
                    SkuSuffix = optionValue.SkuSuffix,
                    WeightKg = optionValue.WeightKg,
                    LengthCm = addon.LengthCm,
                    WidthCm = addon.WidthCm,
                    HeightCm = addon.HeightCm
                };
            })
            .ToList();

        return (addonsWithCanonicalNames, null);
    }

    private static string BuildAddonDisplayName(string? optionName, string? optionValueName, string? fallbackName)
    {
        var trimmedOptionName = optionName?.Trim();
        var trimmedOptionValueName = optionValueName?.Trim();
        var trimmedFallbackName = fallbackName?.Trim();

        if (!string.IsNullOrWhiteSpace(trimmedOptionName) && !string.IsNullOrWhiteSpace(trimmedOptionValueName))
        {
            return $"{trimmedOptionName}: {trimmedOptionValueName}";
        }

        if (!string.IsNullOrWhiteSpace(trimmedOptionValueName))
        {
            return trimmedOptionValueName;
        }

        if (!string.IsNullOrWhiteSpace(trimmedOptionName))
        {
            return trimmedOptionName;
        }

        return string.IsNullOrWhiteSpace(trimmedFallbackName) ? "Add-on" : trimmedFallbackName;
    }

    /// <summary>
    /// The rate to keep on a line that is added to a tax exempt invoice. A price with tax holds the tax of the shop's own
    /// country, which the customer does not pay. As on the lines from checkout the rate stays on the line, so the order
    /// pages and emails can show the price without it. Every other line keeps <paramref name="taxRate"/>.
    /// </summary>
    private async Task<decimal> GetAddedLineTaxRateAsync(
        Invoice invoice,
        Guid? taxGroupId,
        bool pricesIncludeTax,
        decimal taxRate,
        MerchelloSettings effectiveSettings,
        CancellationToken cancellationToken)
    {
        if (!taxGroupId.HasValue || !pricesIncludeTax || !IsInvoiceTaxExempt(invoice))
        {
            return taxRate;
        }

        var homeCountry = !string.IsNullOrWhiteSpace(effectiveSettings.HomeTaxCountryCode)
            ? effectiveSettings.HomeTaxCountryCode
            : effectiveSettings.DefaultShippingCountry ?? Constants.FallbackCountryCode;
        return await taxService.GetApplicableRateAsync(taxGroupId.Value, homeCountry, null, cancellationToken);
    }

    /// <summary>
    /// Gets the tax rate for a line item using the active tax provider.
    /// </summary>
    private async Task<decimal> GetTaxRateFromProviderAsync(
        string sku,
        string name,
        decimal amount,
        int quantity,
        Guid taxGroupId,
        Address shippingAddress,
        string currencyCode,
        CancellationToken cancellationToken,
        bool pricesIncludeTax = false,
        bool isTaxExempt = false,
        Address? originAddress = null)
    {
        if (isTaxExempt)
        {
            return 0m;
        }

        var activeProvider = await taxProviderManager.GetActiveProviderAsync(cancellationToken);
        if (activeProvider == null)
        {
            logger.LogWarning("No active tax provider found, falling back to direct tax service");
            return await taxService.GetApplicableRateAsync(
                taxGroupId,
                shippingAddress.CountryCode ?? string.Empty,
                shippingAddress.CountyState?.RegionCode,
                cancellationToken);
        }

        var request = new TaxCalculationRequest
        {
            ShippingAddress = shippingAddress,
            BillingAddress = null,
            OriginAddress = originAddress,
            CurrencyCode = currencyCode,
            PricesIncludeTax = pricesIncludeTax,
            IsTaxExempt = isTaxExempt,
            LineItems =
            [
                new TaxableLineItem
                {
                    Sku = sku,
                    Name = name,
                    Amount = amount,
                    Quantity = quantity,
                    TaxGroupId = taxGroupId
                }
            ]
        };

        var result = await activeProvider.Provider.CalculateOrderTaxAsync(request, cancellationToken);
        if (!result.Success)
        {
            logger.LogWarning("Tax provider calculation failed: {ErrorMessage}", result.ErrorMessage);
            return 0m;
        }

        return result.LineResults.FirstOrDefault()?.TaxRate ?? 0m;
    }

    private static bool IsDigitalLineItem(LineItem lineItem)
    {
        if (!lineItem.ExtendedData.TryGetValue("IsDigital", out var value))
        {
            return false;
        }

        var unwrapped = value.UnwrapJsonElement();
        return unwrapped switch
        {
            bool b => b,
            string s => bool.TryParse(s, out var parsed) && parsed,
            _ => false
        };
    }
}
