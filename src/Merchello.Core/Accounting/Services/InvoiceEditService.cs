using System.Globalization;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Factories;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Core.Tax.Services.Interfaces;
using Merchello.Core.Tax.Services.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Accounting.Services;

public class InvoiceEditService(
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
    IMerchelloStoreSettingsService? storeSettingsService = null) : IInvoiceEditService
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;

    private string GetEffectiveStoreCurrencyCode()
    {
        var runtimeCurrency = _storeSettingsService?.GetRuntimeSettings().Merchello.StoreCurrencyCode;
        return !string.IsNullOrWhiteSpace(runtimeCurrency)
            ? runtimeCurrency
            : _settings.StoreCurrencyCode;
    }

    /// <inheritdoc />
    public async Task<InvoiceForEditDto?> GetInvoiceForEditAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
                .Include(i => i.Orders)!
                .ThenInclude(o => o.Shipments)
                .AsNoTracking()
                .AsSplitQuery()
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

            if (invoice == null)
            {
                return null;
            }

            var orders = invoice.Orders?.ToList() ?? [];
            var (canEdit, cannotEditReason) = CanEditInvoice(orders);
            var effectiveStoreCurrency = GetEffectiveStoreCurrencyCode();
            var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
            var storeCurrencyCode = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;

            // Get shipping option names for orders
            var shippingOptionIds = orders.Select(o => o.ShippingOptionId).Distinct().ToList();
            var shippingOptionNames = await db.ShippingOptions
                .Where(so => shippingOptionIds.Contains(so.Id))
                .ToDictionaryAsync(so => so.Id, so => so.Name ?? "Unknown", cancellationToken);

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

            // Calculate totals using centralized calculation method including shipping tax configuration
            var allLineItems = orders.SelectMany(o => o.LineItems ?? []).ToList();
            var shippingTotal = currencyService.Round(orders.Sum(o => o.ShippingCost), currencyCode);
            var taxableShippingTotal = shippingTotal > 0
                ? await GetTaxableShippingTotalAsync(invoice, shippingTotal, cancellationToken)
                : 0m;

            var isShippingTaxable = false;
            decimal? shippingTaxRate = null;
            var shippingCountryCode = invoice.ShippingAddress?.CountryCode;
            var shippingRegionCode = invoice.ShippingAddress?.CountyState?.RegionCode;

            if (!string.IsNullOrWhiteSpace(shippingCountryCode) && taxableShippingTotal > 0)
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

            // Use centralized calculation method - handles before-tax, after-tax, FreeShipping, and shipping tax
            var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = allLineItems,
                ShippingAmount = shippingTotal,
                TaxableShippingAmount = taxableShippingTotal,
                CurrencyCode = currencyCode,
                IsShippingTaxable = isShippingTaxable,
                ShippingTaxRate = shippingTaxRate
            });
            var subTotal = calcResult.SubTotal;
            var discountTotal = calcResult.Discount;
            var adjustedSubTotal = calcResult.AdjustedSubTotal;
            var tax = calcResult.Tax;
            var total = calcResult.Total;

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
                Orders = orders.Select(o => MapOrderForEdit(o, shippingOptionNames, stockInfoMap)).ToList(),
                OrderDiscounts = orderLevelDiscounts,
                ShippingCountryCode = invoice.ShippingAddress?.CountryCode,
                ShippingRegion = invoice.ShippingAddress?.CountyState?.RegionCode,
                SubTotal = subTotal,
                DiscountTotal = discountTotal,
                AdjustedSubTotal = adjustedSubTotal,
                ShippingTotal = shippingTotal,
                Tax = tax,
                Total = total
            };
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<PreviewEditResultDto?> PreviewInvoiceEditAsync(
        Guid invoiceId,
        EditInvoiceDto request,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
                .AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

            if (invoice == null) return null;

            var effectiveStoreCurrency = GetEffectiveStoreCurrencyCode();
            var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
            var storeCurrencyCode = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;

            if (!string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m))
            {
                return null;
            }

            var orders = invoice.Orders?.ToList() ?? [];
            List<string> warnings = [];

            // Get tax groups (and check regional overrides) for custom items
            var taxGroupIds = request.CustomItems
                .Where(c => c.TaxGroupId.HasValue)
                .Select(c => c.TaxGroupId!.Value)
                .Distinct()
                .ToList();

            var taxGroups = taxGroupIds.Count > 0
                ? await db.TaxGroups
                    .AsNoTracking()
                    .Where(tg => taxGroupIds.Contains(tg.Id))
                    .ToDictionaryAsync(tg => tg.Id, tg => tg.TaxPercentage, cancellationToken)
                : new Dictionary<Guid, decimal>();

            var previewCountryCode = invoice.ShippingAddress?.CountryCode;
            var previewStateCode = invoice.ShippingAddress?.CountyState?.RegionCode;
            var normalizedPreviewCountry = previewCountryCode?.Trim().ToUpperInvariant();
            var taxGroupIdsWithRegionalOverride = taxGroupIds.Count > 0 && !string.IsNullOrWhiteSpace(normalizedPreviewCountry)
                ? (await db.TaxGroupRates
                    .AsNoTracking()
                    .Where(r => taxGroupIds.Contains(r.TaxGroupId) && r.CountryCode == normalizedPreviewCountry)
                    .Select(r => r.TaxGroupId)
                    .Distinct()
                    .ToListAsync(cancellationToken))
                    .ToHashSet()
                : [];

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

            // Load products for new items (if any)
            var productsToAdd = request.ProductsToAdd;
            Dictionary<Guid, Product> productsToAddLookup = [];
            if (productsToAdd.Count > 0)
            {
                var productIdsToAdd = productsToAdd
                    .Select(p => p.ProductId)
                    .Distinct()
                    .ToList();

                productsToAddLookup = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot!)
                        .ThenInclude(pr => pr.TaxGroup)
                    .Where(p => productIdsToAdd.Contains(p.Id))
                    .ToDictionaryAsync(p => p.Id, cancellationToken);
            }

            // Build virtual line items representing the proposed state
            List<VirtualLineItem> virtualLineItems = [];
            var allExistingDiscounts = orders
                .SelectMany(o => o.LineItems ?? [])
                .Where(li => li.LineItemType == LineItemType.Discount)
                .ToList();

            // Process existing line items
            foreach (var order in orders)
            {
                foreach (var lineItem in order.LineItems ?? [])
                {
                    // Skip discount line items - we'll build proposed discounts cleanly
                    if (lineItem.LineItemType == LineItemType.Discount) continue;

                    // Check if item is being removed
                    var isRemoved = request.RemovedLineItems.Any(r => r.Id == lineItem.Id);
                    if (isRemoved) continue;

                    // Check for quantity/discount updates
                    var editItem = request.LineItems.FirstOrDefault(e => e.Id == lineItem.Id);
                    var quantity = editItem?.Quantity ?? lineItem.Quantity;
                    var shouldRemoveDiscount = editItem?.ShouldRemoveDiscount == true && editItem.Discount == null;
                    var discount = editItem?.Discount;

                    // Check if there's an existing discount linked to this line item
                    var existingDiscount = allExistingDiscounts
                        .FirstOrDefault(li => IsDiscountLinkedToLineItem(li, lineItem));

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
                        ShouldRemoveDiscount = shouldRemoveDiscount,
                        // For calculating HasInsufficientStock
                        OriginalQuantity = lineItem.Quantity,
                        IsStockTracked = hasStockInfo && stockInfo.IsTracked,
                        AvailableStock = hasStockInfo ? stockInfo.Available : 0,
                        // For calculating CanAddDiscount
                        HadOriginalDiscount = existingDiscount != null
                    });
                }
            }

            // Add new product line items (with add-ons)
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

                var unitPrice = ConvertStoreToPresentmentCurrency(invoice, product.Price, currencyCode);

                // Determine tax info using the active tax provider
                var taxRate = 0m;
                var isTaxable = false;
                var taxGroupId = product.ProductRoot?.TaxGroupId;

                if (taxGroupId.HasValue && !string.IsNullOrEmpty(invoice.ShippingAddress?.CountryCode))
                {
                    taxRate = await GetTaxRateFromProviderAsync(
                        sku: product.Sku ?? $"PROD-{product.Id:N}"[..20],
                        name: product.Name ?? product.ProductRoot?.RootName ?? "Unknown Product",
                        amount: unitPrice,
                        quantity: productDto.Quantity,
                        taxGroupId: taxGroupId.Value,
                        shippingAddress: invoice.ShippingAddress,
                        currencyCode: currencyCode,
                        cancellationToken: cancellationToken);
                    isTaxable = taxGroupId.HasValue;
                }

                var parentVirtualLineItemId = Guid.NewGuid();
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
                    var addonPrice = ConvertStoreToPresentmentCurrency(invoice, addon.PriceAdjustment, currencyCode);
                    var parentSku = product.Sku ?? $"PROD-{product.Id:N}"[..20];
                    var addonSku = !string.IsNullOrWhiteSpace(addon.SkuSuffix)
                        ? $"{parentSku}-{addon.SkuSuffix}"
                        : $"{parentSku}-ADDON";
                    virtualLineItems.Add(new VirtualLineItem
                    {
                        Id = Guid.NewGuid(),
                        ProductId = productDto.ProductId,
                        WarehouseId = productDto.WarehouseId,
                        Sku = addonSku,
                        ParentLineItemId = parentVirtualLineItemId,
                        ParentLineItemSku = parentSku,
                        LineItemType = LineItemType.Addon,
                        Amount = addonPrice,
                        Quantity = productDto.Quantity,
                        IsTaxable = isTaxable,
                        TaxRate = taxRate,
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
                    virtualLineItems.Add(new VirtualLineItem
                    {
                        Id = Guid.NewGuid(),
                        ProductId = null,
                        WarehouseId = customItem.WarehouseId,
                        Sku = $"{customItem.Sku ?? "CUSTOM"}-ADDON",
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
                var orderShipping = shippingUpdate?.ShippingCost ?? order.ShippingCost;
                shippingTotal += orderShipping;
                proposedShippingOrders.Add((order.ShippingOptionId, order.ShippingProviderKey, orderShipping));
            }

            if (request.ProductsToAdd.Any())
            {
                var (groupingResult, _) = await BuildGroupingForNewItemsAsync(
                    db,
                    invoice,
                    request.ProductsToAdd,
                    cancellationToken);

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
                            var newGroupShipping = ResolveGroupShippingCost(group, invoice);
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

            shippingTotal = currencyService.Round(shippingTotal, currencyCode);

            // Calculate subtotal from virtual line items (before any discounts)
            var subTotal = currencyService.Round(
                virtualLineItems.Sum(item => currencyService.Round(item.Amount * item.Quantity, currencyCode)),
                currencyCode);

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
                    isTaxable: !request.ShouldRemoveTax && item.IsTaxable,
                    taxRate: request.ShouldRemoveTax ? 0m : item.TaxRate,
                    taxGroupId: item.TaxGroupId,
                    dependantLineItemSku: item.ParentLineItemSku);
                if (item.ParentLineItemId.HasValue)
                {
                    proposedLineItem.SetParentLineItemId(item.ParentLineItemId.Value);
                }

                proposedLineItems.Add(proposedLineItem);
                proposedProductItemsById[item.Id] = proposedLineItem;
            }

            // Preserve existing order-level discounts (not removed), keeping ExtendedData so percentage
            // discounts recalculate against the new subtotal and ApplyAfterTax is honored.
            var rawOrderDiscountTotal = 0m;
            foreach (var order in orders)
            {
                var orderDiscounts = (order.LineItems ?? [])
                    .Where(li =>
                        li.LineItemType == LineItemType.Discount &&
                        string.IsNullOrEmpty(li.DependantLineItemSku) &&
                        !request.RemovedOrderDiscounts.Contains(li.Id))
                    .ToList();

                foreach (var existingOrderDiscount in orderDiscounts)
                {
                    var clonedDiscount = LineItemFactory.CloneDiscountForPreview(existingOrderDiscount);
                    proposedLineItems.Add(clonedDiscount);
                    rawOrderDiscountTotal += EstimateProposedOrderDiscountAmount(clonedDiscount, subTotal, currencyCode);
                }
            }

            // Add new manual order-level discounts
            foreach (var newDiscount in request.OrderDiscounts)
            {
                var discountAmount = newDiscount.Type == DiscountValueType.Percentage
                    ? currencyService.Round(subTotal * (newDiscount.Value / 100m), currencyCode)
                    : newDiscount.Type == DiscountValueType.Free
                        ? subTotal
                        : currencyService.Round(newDiscount.Value, currencyCode);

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

            // Calculate promotional discount code amounts using checkout discount engine rules (in store currency)
            var normalizedOrderDiscountCodes = NormalizeDiscountCodes(request.OrderDiscountCodes);
            if (normalizedOrderDiscountCodes.Count > 0)
            {
                var (appliedPromoDiscounts, codeWarnings) = await CalculatePromotionalDiscountCodesForPreviewAsync(
                    db,
                    invoice,
                    orders,
                    virtualLineItems,
                    request.RemovedOrderDiscounts,
                    subTotal,
                    shippingTotal,
                    normalizedOrderDiscountCodes,
                    cancellationToken);

                foreach (var (promoDiscount, promoAmount) in appliedPromoDiscounts)
                {
                    rawOrderDiscountTotal += promoAmount;
                    var promoLineItem = lineItemFactory.CreateDiscountLineItem(
                        name: promoDiscount.Name,
                        sku: $"PROMO-{promoDiscount.Id}",
                        amount: -promoAmount,
                        extendedData: new Dictionary<string, object>
                        {
                            [Constants.ExtendedDataKeys.DiscountId] = promoDiscount.Id.ToString(),
                            [Constants.ExtendedDataKeys.DiscountCode] = promoDiscount.Code ?? string.Empty,
                            [Constants.ExtendedDataKeys.DiscountValueType] = nameof(DiscountValueType.FixedAmount),
                            [Constants.ExtendedDataKeys.DiscountValue] = promoAmount.ToString(CultureInfo.InvariantCulture),
                            [Constants.ExtendedDataKeys.ApplyAfterTax] = promoDiscount.ApplyAfterTax.ToString(),
                            [Constants.ExtendedDataKeys.VisibleToCustomer] = true
                        });
                    proposedLineItems.Add(promoLineItem);
                }

                warnings.AddRange(codeWarnings);
            }

            // Build line-item discounts and per-line-item previews
            var lineItemDiscountTotal = 0m;
            var lineItemDiscountAmountsById = new Dictionary<Guid, decimal>();

            foreach (var item in virtualLineItems)
            {
                var itemTotal = currencyService.Round(item.Amount * item.Quantity, currencyCode);
                var discountAmount = 0m;

                if (item.ExistingDiscountLineItem != null && TryGetLineItemDiscountId(item.ExistingDiscountLineItem).HasValue)
                {
                    // Promotional engine-calculated discount: honor exact stored fixed amount
                    discountAmount = Math.Min(Math.Abs(item.ExistingDiscountLineItem.Amount), itemTotal);
                    var clonedLineDiscount = LineItemFactory.CloneDiscountForPreview(
                        item.ExistingDiscountLineItem,
                        amountOverride: -discountAmount,
                        dependantLineItemSkuOverride: item.Sku);
                    clonedLineDiscount.SetParentLineItemId(item.Id);
                    proposedLineItems.Add(clonedLineDiscount);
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
                        if (item.ExistingDiscountLineItem != null &&
                            item.ExistingDiscountLineItem.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.ApplyAfterTax, out var applyAfterTax))
                        {
                            extendedData[Constants.ExtendedDataKeys.ApplyAfterTax] = applyAfterTax;
                        }

                        var proposedLineDiscount = lineItemFactory.CreateDiscountLineItem(
                            name: item.Discount.DisplayName ?? item.Discount.Reason ?? "Discount",
                            sku: $"PREVIEW-DISCOUNT-{item.Id:N}",
                            amount: -discountAmount,
                            dependantLineItemSku: item.Sku,
                            extendedData: extendedData);
                        proposedLineDiscount.SetParentLineItemId(item.Id);
                        proposedLineItems.Add(proposedLineDiscount);
                    }
                }

                lineItemDiscountTotal += discountAmount;
                lineItemDiscountAmountsById[item.Id] = discountAmount;
            }

            if (lineItemDiscountTotal + rawOrderDiscountTotal > subTotal)
            {
                warnings.Add("Total discount capped at subtotal to prevent negative total");
            }

            // Compute taxable shipping total excluding tax-inclusive providers
            var taxableShippingTotal = shippingTotal > 0m
                ? await GetTaxableShippingTotalForProposedOrdersAsync(proposedShippingOrders, shippingTotal, cancellationToken)
                : 0m;

            // Authoritative calculation via ITaxOrchestrationService + LineItemService
            var shippingAddress = invoice.ShippingAddress ?? new Address();
            var previewNetTaxableShipping = LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
                proposedLineItems,
                shippingTotal,
                taxableShippingTotal,
                currencyService,
                currencyCode);
            var orchestrationResult = !request.ShouldRemoveTax && taxOrchestrationService != null
                ? await taxOrchestrationService.CalculateAsync(
                    new TaxOrchestrationRequest
                    {
                        ShippingAddress = shippingAddress,
                        BillingAddress = invoice.BillingAddress,
                        CurrencyCode = currencyCode,
                        LineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
                            proposedLineItems,
                            currencyService,
                            currencyCode),
                        ShippingAmount = previewNetTaxableShipping,
                        CustomerId = invoice.CustomerId,
                        CustomerEmail = invoice.BillingAddress?.Email,
                        IsTaxExempt = false,
                        TransactionDate = DateTime.UtcNow,
                        ReferenceNumber = invoice.InvoiceNumber,
                        AllowEstimate = true
                    },
                    cancellationToken)
                : TaxOrchestrationResult.Centralized();

            decimal discountTotal;
            decimal adjustedSubTotal;
            decimal tax;
            decimal netShippingTotal;

            if (!request.ShouldRemoveTax &&
                orchestrationResult.Success &&
                !orchestrationResult.UseCentralizedCalculation &&
                orchestrationResult.ProviderResult != null)
            {
                ApplyProviderLineResultsToLineItems(proposedLineItems, orchestrationResult.ProviderResult.LineResults);

                var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
                {
                    LineItems = proposedLineItems,
                    ShippingAmount = shippingTotal,
                    TaxableShippingAmount = taxableShippingTotal,
                    CurrencyCode = currencyCode,
                    IsShippingTaxable = false,
                    ShippingTaxRate = 0m
                });

                subTotal = baseResult.SubTotal;
                discountTotal = baseResult.Discount;
                adjustedSubTotal = baseResult.AdjustedSubTotal;
                netShippingTotal = baseResult.NetShipping;
                tax = currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
            }
            else
            {
                if (!orchestrationResult.Success && !string.IsNullOrWhiteSpace(orchestrationResult.ErrorMessage))
                {
                    warnings.Add(orchestrationResult.ErrorMessage);
                }

                var isShippingTaxable = false;
                decimal? shippingTaxRate = null;

                if (!request.ShouldRemoveTax &&
                    !string.IsNullOrWhiteSpace(previewCountryCode) &&
                    taxableShippingTotal > 0m)
                {
                    var shippingTaxConfiguration = await taxProviderManager.GetShippingTaxConfigurationAsync(
                        previewCountryCode,
                        previewStateCode,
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
                    TaxableShippingAmount = taxableShippingTotal,
                    CurrencyCode = currencyCode,
                    IsShippingTaxable = isShippingTaxable,
                    ShippingTaxRate = shippingTaxRate
                });

                subTotal = calcResult.SubTotal;
                discountTotal = calcResult.Discount;
                adjustedSubTotal = calcResult.AdjustedSubTotal;
                netShippingTotal = calcResult.NetShipping;
                tax = request.ShouldRemoveTax ? 0m : calcResult.Tax;
            }

            var total = currencyService.Round(adjustedSubTotal + tax + netShippingTotal, currencyCode);

            // Build per-line-item preview DTOs using updated tax rates (including any external provider line rates)
            List<LineItemPreviewDto> lineItemPreviews = [];
            var effectiveOrderDiscount = Math.Max(0m, discountTotal - lineItemDiscountTotal);

            foreach (var item in virtualLineItems)
            {
                var itemTotal = currencyService.Round(item.Amount * item.Quantity, currencyCode);
                var discountAmount = lineItemDiscountAmountsById.GetValueOrDefault(item.Id);
                var proposedItem = proposedProductItemsById[item.Id];

                var taxableAmount = Math.Max(0m, itemTotal - discountAmount);
                if (effectiveOrderDiscount > 0m && subTotal > 0m && proposedItem.IsTaxable)
                {
                    var proportion = itemTotal / subTotal;
                    var proRatedOrderDiscount = currencyService.Round(effectiveOrderDiscount * proportion, currencyCode);
                    taxableAmount = Math.Max(0m, taxableAmount - proRatedOrderDiscount);
                }

                var taxAmount = 0m;
                if (proposedItem.IsTaxable && !request.ShouldRemoveTax)
                {
                    taxAmount = currencyService.Round(taxableAmount * (proposedItem.TaxRate / 100m), currencyCode);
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

                var hasCurrentDiscount = item.Discount != null && !item.ShouldRemoveDiscount;
                var canAddDiscount = !item.HadOriginalDiscount || hasCurrentDiscount;

                lineItemPreviews.Add(new LineItemPreviewDto
                {
                    Id = item.Id,
                    CalculatedTotal = currencyService.Round(itemTotal - discountAmount, currencyCode),
                    DiscountedUnitPrice = discountedUnitPrice,
                    DiscountAmount = discountAmount,
                    TaxAmount = taxAmount,
                    HasInsufficientStock = hasInsufficientStock,
                    CanAddDiscount = canAddDiscount
                });
            }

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
                ShippingTotal = shippingTotal,
                Tax = tax,
                Total = total,
                TotalInStoreCurrency = !string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                                       invoice.PricingExchangeRate is > 0m
                    ? currencyService.Round(total * invoice.PricingExchangeRate.Value, storeCurrencyCode)
                    : null,
                LineItems = lineItemPreviews,
                Warnings = warnings
            };
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public Task<PreviewDiscountResultDto> PreviewDiscountAsync(
        PreviewDiscountRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var currencyCode = !string.IsNullOrWhiteSpace(request.CurrencyCode)
            ? request.CurrencyCode
            : GetEffectiveStoreCurrencyCode();

        var lineTotal = request.LineItemPrice * request.Quantity;
        var discountAmount = request.DiscountType == DiscountValueType.FixedAmount
            ? Math.Min(request.DiscountValue * request.Quantity, lineTotal)
            : lineTotal * (request.DiscountValue / 100m);

        var roundedLineTotal = currencyService.Round(lineTotal, currencyCode);
        var roundedDiscount = currencyService.Round(discountAmount, currencyCode);

        return Task.FromResult(new PreviewDiscountResultDto
        {
            LineTotal = roundedLineTotal,
            DiscountAmount = roundedDiscount,
            DiscountedTotal = currencyService.Round(roundedLineTotal - roundedDiscount, currencyCode)
        });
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

        List<string> changes = [];
        List<string> warnings = [];
        List<AppliedDiscountUsage> appliedDiscountUsages = [];
        List<Guid> removedDiscountUsageIds = [];
        Guid? customerId = null;

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var invoice = await db.Invoices
                .Include(i => i.Orders)!
                .ThenInclude(o => o.LineItems)
                .FirstOrDefaultAsync(i => i.Id == invoiceId && !i.IsDeleted, cancellationToken);

            if (invoice == null)
            {
                return OperationResult<EditInvoiceResultDto>.Fail("Invoice not found");
            }

            if (!string.IsNullOrWhiteSpace(invoice.CurrencyCode) &&
                !string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
                !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                (!invoice.PricingExchangeRate.HasValue || invoice.PricingExchangeRate.Value <= 0m))
            {
                return OperationResult<EditInvoiceResultDto>.Fail(
                    "Cannot edit a multi-currency invoice without a locked pricing exchange rate. This is required for auditability.");
            }

            customerId = invoice.CustomerId;

            var orders = invoice.Orders?.ToList() ?? [];
            var (canEdit, cannotEditReason) = CanEditInvoice(orders);

            if (!canEdit)
            {
                return OperationResult<EditInvoiceResultDto>.Fail(cannotEditReason ?? "Invoice cannot be edited");
            }

            try
            {
                // Process line item updates (quantity changes, discounts)
                foreach (var editItem in request.LineItems)
                {
                    var lineItem = orders
                        .SelectMany(o => o.LineItems ?? [])
                        .FirstOrDefault(li => li.Id == editItem.Id);

                    if (lineItem == null)
                    {
                        logger.LogWarning("Line item {LineItemId} not found for edit", editItem.Id);
                        continue;
                    }

                    // Update quantity with stock validation and reservation/release
                    if (editItem.Quantity.HasValue && editItem.Quantity.Value != lineItem.Quantity)
                    {
                        var oldQty = lineItem.Quantity;
                        var newQty = editItem.Quantity.Value;
                        var qtyDiff = newQty - oldQty;

                        if (qtyDiff > 0 && lineItem.ProductId.HasValue)
                        {
                            // QUANTITY INCREASE - validate and reserve additional stock
                            var order = orders.First(o => o.LineItems?.Contains(lineItem) == true);
                            var isTracked = await inventoryService.IsStockTrackedAsync(
                                lineItem.ProductId.Value, order.WarehouseId, cancellationToken);

                            if (isTracked)
                            {
                                var availableStock = await inventoryService.GetAvailableStockAsync(
                                    lineItem.ProductId.Value, order.WarehouseId, cancellationToken);

                                if (availableStock < qtyDiff)
                                {
                                    // REJECT - insufficient stock
                                    return OperationResult<EditInvoiceResultDto>.Fail(
                                        $"Insufficient stock for '{lineItem.Name}'. Available: {availableStock}, Additional needed: {qtyDiff}");
                                }

                                // Reserve the additional stock
                                var reserveResult = await inventoryService.ReserveStockAsync(
                                    lineItem.ProductId.Value, order.WarehouseId, qtyDiff, cancellationToken);

                                if (!reserveResult.ResultObject)
                                {
                                    var error = reserveResult.Messages.FirstOrDefault()?.Message ?? "Failed to reserve stock";
                                    return OperationResult<EditInvoiceResultDto>.Fail(error);
                                }

                                changes.Add($"Reserved {qtyDiff} additional units of {lineItem.Name}");
                            }
                        }
                        else if (qtyDiff < 0 && lineItem.ProductId.HasValue && editItem.ShouldReturnToStock)
                        {
                            // QUANTITY DECREASE - release reservation if user wants to return to stock
                            var order = orders.First(o => o.LineItems?.Contains(lineItem) == true);
                            var isTracked = await inventoryService.IsStockTrackedAsync(
                                lineItem.ProductId.Value, order.WarehouseId, cancellationToken);

                            if (isTracked)
                            {
                                var releaseQty = Math.Abs(qtyDiff);
                                var releaseResult = await inventoryService.ReleaseReservationAsync(
                                    lineItem.ProductId.Value, order.WarehouseId, releaseQty, cancellationToken);

                                if (releaseResult.ResultObject)
                                {
                                    changes.Add($"Returned {releaseQty} units of {lineItem.Name} to available stock");
                                }
                                else
                                {
                                    warnings.Add($"Could not release stock reservation for {lineItem.Name}");
                                }
                            }
                        }

                        lineItem.Quantity = newQty;
                        lineItem.DateUpdated = DateTime.UtcNow;
                        changes.Add($"Changed quantity of {lineItem.Name} from {oldQty} to {newQty}");

                        // Cascade quantity change to add-on children
                        var addonChildren = orders
                            .SelectMany(o => o.LineItems ?? [])
                            .Where(li => li.IsAddonLinkedToParent(lineItem))
                            .ToList();

                        foreach (var addonChild in addonChildren)
                        {
                            addonChild.Quantity = newQty;
                            addonChild.DateUpdated = DateTime.UtcNow;
                        }
                    }

                    // Remove existing discount if explicitly requested (without replacing)
                    if (editItem.ShouldRemoveDiscount && editItem.Discount == null)
                    {
                        var existingDiscounts = orders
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

                            var discountOrder = orders.First(o => o.LineItems?.Contains(existingDiscount) == true);
                            discountOrder.LineItems?.Remove(existingDiscount);
                            db.LineItems.Remove(existingDiscount);
                            changes.Add($"Removed discount from {lineItem.Name}");
                        }
                    }

                    // Apply discount
                    if (editItem.Discount != null)
                    {
                        var discountAmount = CalculateDiscountAmount(editItem.Discount, lineItem.Amount, lineItem.Quantity, invoice.CurrencyCode);
                        if (discountAmount > 0)
                        {
                            // Remove any existing discount for this line item
                            var existingDiscounts = orders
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

                                var discountOrder = orders.First(o => o.LineItems?.Contains(existingDiscount) == true);
                                discountOrder.LineItems?.Remove(existingDiscount);
                                db.LineItems.Remove(existingDiscount);
                            }

                            // Create new discount line item
                            var order2 = orders.First(o => o.LineItems?.Contains(lineItem) == true);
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
                            db.LineItems.Add(discountLineItem);

                            var discountDisplay = editItem.Discount.Type == DiscountValueType.Percentage
                                ? $"{editItem.Discount.Value}%"
                                : currencyService.FormatAmount(editItem.Discount.Value, invoice.CurrencyCode);
                            changes.Add($"Applied {discountDisplay} discount to {lineItem.Name}");
                        }
                    }
                }

                // Process removed line items with optional stock return
                foreach (var removal in request.RemovedLineItems)
                {
                    var lineItem = orders
                        .SelectMany(o => o.LineItems ?? [])
                        .FirstOrDefault(li => li.Id == removal.Id);

                    if (lineItem == null) continue;

                    // Release stock reservation if requested and product is stock-tracked
                    if (removal.ShouldReturnToStock && lineItem.ProductId.HasValue)
                    {
                        var order = orders.First(o => o.LineItems?.Contains(lineItem) == true);
                        var isTracked = await inventoryService.IsStockTrackedAsync(
                            lineItem.ProductId.Value, order.WarehouseId, cancellationToken);

                        if (isTracked)
                        {
                            var releaseResult = await inventoryService.ReleaseReservationAsync(
                                lineItem.ProductId.Value, order.WarehouseId, lineItem.Quantity, cancellationToken);

                            if (releaseResult.ResultObject)
                            {
                                changes.Add($"Returned {lineItem.Quantity} units of {lineItem.Name} to available stock");
                            }
                            else
                            {
                                warnings.Add($"Could not release stock reservation for {lineItem.Name}");
                            }
                        }
                    }
                    else if (!removal.ShouldReturnToStock && lineItem.ProductId.HasValue)
                    {
                        changes.Add($"Removed {lineItem.Name} (stock not returned - marked as damaged/faulty)");
                    }

                    // Remove any dependent discounts and add-ons
                    var dependentItems = orders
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

                        var dependentOrder = orders.First(o => o.LineItems?.Contains(dependentItem) == true);
                        dependentOrder.LineItems?.Remove(dependentItem);
                        db.LineItems.Remove(dependentItem);
                        if (dependentItem.LineItemType == LineItemType.Addon)
                        {
                            changes.Add($"  - Removed add-on: {dependentItem.Name}");
                        }
                    }

                    var itemOrder = orders.First(o => o.LineItems?.Contains(lineItem) == true);
                    itemOrder.LineItems?.Remove(lineItem);
                    db.LineItems.Remove(lineItem);
                    changes.Add($"Removed {lineItem.Name}");
                }

                // Remove order-level discounts (coupons, etc.)
                foreach (var discountId in request.RemovedOrderDiscounts)
                {
                    var discount = orders
                        .SelectMany(o => o.LineItems ?? [])
                        .FirstOrDefault(li => li.Id == discountId && li.LineItemType == LineItemType.Discount);

                    if (discount != null)
                    {
                        var removedDiscountId = TryGetLineItemDiscountId(discount);
                        var discountOrder = orders.First(o => o.LineItems?.Contains(discount) == true);
                        discountOrder.LineItems?.Remove(discount);
                        db.LineItems.Remove(discount);
                        changes.Add($"Removed order discount: {discount.Name}");
                        if (removedDiscountId.HasValue)
                        {
                            removedDiscountUsageIds.Add(removedDiscountId.Value);
                        }
                    }
                }

                // Add products using strategy-based grouping
                // The strategy determines how products are grouped into orders
                if (request.ProductsToAdd.Any())
                {
                    // Build grouping context and call strategy to determine order groupings
                    var (groupingResult, productLineItemMap) = await BuildGroupingForNewItemsAsync(
                        db,
                        invoice,
                        request.ProductsToAdd,
                        cancellationToken);

                    if (!groupingResult.Success)
                    {
                        return OperationResult<EditInvoiceResultDto>.Fail(string.Join("; ", groupingResult.Errors.ToArray()));
                    }

                    // Process each group from the strategy
                    foreach (var group in groupingResult.Groups)
                    {
                        var warehouseId = group.WarehouseId ?? Guid.Empty;
                        var selectionKey = group.SelectedShippingOptionId ?? string.Empty;

                        // Parse SelectionKey to get ShippingOptionId (for flat-rate) or provider info (for dynamic)
                        Shipping.Extensions.SelectionKeyExtensions.TryParse(selectionKey, out var parsedOptionId, out var providerKey, out var serviceCode);
                        var shippingOptionId = parsedOptionId ?? Guid.Empty;

                        // Find existing order for this warehouse + shipping option or create new
                        var targetOrder = orders.FirstOrDefault(o =>
                            IsMatchingOrderForShipping(o, warehouseId, shippingOptionId, providerKey, serviceCode));
                        var groupShippingCost = ResolveGroupShippingCost(group, invoice);
                        var createdNewOrder = false;

                        if (targetOrder == null)
                        {
                            var selectedOptionInfo = group.AvailableShippingOptions
                                .FirstOrDefault(so => so.SelectionKey == selectionKey);
                            var shippingOptionName = selectedOptionInfo?.ServiceName ?? selectedOptionInfo?.Name ?? "shipping";

                            targetOrder = orderFactory.Create(invoice.Id, warehouseId, shippingOptionId, shippingCost: groupShippingCost);
                            targetOrder.ShippingProviderKey = providerKey;
                            targetOrder.ShippingServiceCode = serviceCode;
                            if (shippingOptionId == Guid.Empty && selectedOptionInfo != null)
                            {
                                targetOrder.ShippingServiceName = selectedOptionInfo.ServiceName ?? selectedOptionInfo.Name;
                            }
                            targetOrder.LineItems = [];
                            db.Orders.Add(targetOrder);
                            orders.Add(targetOrder);
                            changes.Add($"Created new order for products with {shippingOptionName}");
                            createdNewOrder = true;
                        }

                        if (createdNewOrder && groupShippingCost > 0)
                        {
                            changes.Add($"  + Shipping added: {currencyService.FormatAmount(groupShippingCost, invoice.CurrencyCode)}");
                        }

                        targetOrder.LineItems ??= [];

                        // Add products from this group using the allocated group quantity and unique line item mapping
                        foreach (var groupLineItem in group.LineItems)
                        {
                            if (!productLineItemMap.TryGetValue(groupLineItem.LineItemId, out var productDto))
                            {
                                productDto = request.ProductsToAdd.FirstOrDefault(p => p.ProductId == groupLineItem.LineItemId);
                            }

                            if (productDto != null)
                            {
                                var allocatedWarehouseId = warehouseId != Guid.Empty ? warehouseId : productDto.WarehouseId;
                                var allocatedQuantity = groupLineItem.Quantity > 0 ? groupLineItem.Quantity : productDto.Quantity;
                                var addProductResult = await AddProductLineItemAsync(
                                    db,
                                    invoice,
                                    targetOrder,
                                    productDto,
                                    allocatedWarehouseId,
                                    allocatedQuantity,
                                    invoice.ShippingAddress,
                                    invoice.CurrencyCode,
                                    changes,
                                    cancellationToken);
                                if (!addProductResult.Success)
                                {
                                    return OperationResult<EditInvoiceResultDto>.Fail(addProductResult.ErrorMessage!);
                                }
                            }
                        }
                    }
                }

                // Add custom items - group physical items by warehouse + shipping option directly
                // Custom items don't go through the strategy since they have explicit user selections
                if (request.CustomItems.Any())
                {
                    // Separate physical items (warehouse-based grouping) from non-physical items
                    var physicalItems = request.CustomItems
                        .Where(c => c.IsPhysicalProduct && c.WarehouseId.HasValue)
                        .ToList();
                    var nonPhysicalItems = request.CustomItems
                        .Where(c => !c.IsPhysicalProduct || !c.WarehouseId.HasValue)
                        .ToList();

                    // Process physical items - group by warehouse + shipping option (Guid.Empty = no shipping)
                    var physicalItemGroups = physicalItems.GroupBy(c => (c.WarehouseId!.Value, c.ShippingOptionId ?? Guid.Empty));
                    foreach (var group in physicalItemGroups)
                    {
                        var warehouseId = group.Key.Item1;
                        var shippingOptionId = group.Key.Item2;

                        // Find existing order for this warehouse + shipping option or create new one
                        var targetOrder = orders.FirstOrDefault(o =>
                            IsMatchingOrderForShipping(o, warehouseId, shippingOptionId, providerKey: null, serviceCode: null));

                        if (targetOrder == null)
                        {
                            targetOrder = orderFactory.Create(invoice.Id, warehouseId, shippingOptionId, shippingCost: 0);
                            targetOrder.LineItems = [];
                            db.Orders.Add(targetOrder);
                            orders.Add(targetOrder);

                            if (shippingOptionId == Guid.Empty)
                            {
                                changes.Add("Created new order for custom items with no shipping");
                            }
                            else
                            {
                                var shippingOption = await db.ShippingOptions
                                    .Where(so => so.Id == shippingOptionId && so.WarehouseId == warehouseId)
                                    .FirstOrDefaultAsync(cancellationToken);

                                if (shippingOption == null)
                                {
                                    return OperationResult<EditInvoiceResultDto>.Fail("Shipping option not found for warehouse");
                                }

                                changes.Add($"Created new order for custom items with {shippingOption.Name} shipping");
                            }
                        }

                        targetOrder.LineItems ??= [];

                        foreach (var customItem in group)
                        {
                            var lineItem = await CreateCustomLineItemAsync(db, targetOrder.Id, customItem, invoice.ShippingAddress, cancellationToken);
                            targetOrder.LineItems.Add(lineItem);
                            db.LineItems.Add(lineItem);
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
                                db.LineItems.Add(addonLineItem);
                                changes.Add($"  + Add-on: {addonLineItem.Name}");
                            }
                        }
                    }

                    // Process non-physical items - add to first available order
                    if (nonPhysicalItems.Any())
                    {
                        var targetOrder = orders.FirstOrDefault();

                        if (targetOrder == null)
                        {
                            var warehouse = await db.Warehouses
                                .Include(w => w.ShippingOptions)
                                .OrderBy(w => w.Id)
                                .FirstOrDefaultAsync(cancellationToken);

                            if (warehouse == null || !warehouse.ShippingOptions.Any())
                            {
                                return OperationResult<EditInvoiceResultDto>.Fail("No warehouse or shipping option configured");
                            }

                            targetOrder = orderFactory.Create(
                                invoice.Id, warehouse.Id, warehouse.ShippingOptions.First().Id, shippingCost: 0);
                            targetOrder.LineItems = [];
                            db.Orders.Add(targetOrder);
                            orders.Add(targetOrder);
                            changes.Add("Created new order for non-physical custom items");
                        }

                        targetOrder.LineItems ??= [];

                        foreach (var customItem in nonPhysicalItems)
                        {
                            var lineItem = await CreateCustomLineItemAsync(db, targetOrder.Id, customItem, invoice.ShippingAddress, cancellationToken);
                            targetOrder.LineItems.Add(lineItem);
                            db.LineItems.Add(lineItem);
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
                                db.LineItems.Add(addonLineItem);
                                changes.Add($"  + Add-on: {addonLineItem.Name}");
                            }
                        }
                    }
                }

                // Add new order-level discounts
                if (request.OrderDiscounts.Any())
                {
                    // Get the first order to attach discounts to (or use custom order if it exists)
                    var targetOrder = orders.FirstOrDefault();
                    if (targetOrder == null)
                    {
                        return OperationResult<EditInvoiceResultDto>.Fail("No order found to attach discount to");
                    }

                    // Calculate subtotal for percentage discounts
                    var currentSubTotal = orders
                        .SelectMany(o => o.LineItems ?? [])
                        .Where(li => li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Custom || li.LineItemType == LineItemType.Addon)
                        .Sum(li => li.Amount * li.Quantity);

                    foreach (var orderDiscount in request.OrderDiscounts)
                    {
                        // Calculate the discount amount
                        var discountAmount = orderDiscount.Type == DiscountValueType.Percentage
                            ? currencyService.Round(currentSubTotal * (orderDiscount.Value / 100m), invoice.CurrencyCode)
                            : currencyService.Round(orderDiscount.Value, invoice.CurrencyCode);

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
                        db.LineItems.Add(discountLineItem);

                        var discountDisplay = orderDiscount.Type == DiscountValueType.Percentage
                            ? $"{orderDiscount.Value}%"
                            : currencyService.FormatAmount(discountAmount, invoice.CurrencyCode);
                        changes.Add($"Added order discount: {(discountDisplayName ?? "Order Discount")} ({discountDisplay} off)");
                    }
                }

                // Update per-order shipping costs
                foreach (var shippingUpdate in request.OrderShippingUpdates)
                {
                    var order = orders.FirstOrDefault(o => o.Id == shippingUpdate.OrderId);
                    var roundedShippingCost = currencyService.Round(shippingUpdate.ShippingCost, invoice.CurrencyCode);
                    if (order != null && order.ShippingCost != roundedShippingCost)
                    {
                        var oldCost = order.ShippingCost;
                        order.ShippingCost = roundedShippingCost;
                        changes.Add($"Changed shipping for order from {currencyService.FormatAmount(oldCost, invoice.CurrencyCode)} to {currencyService.FormatAmount(roundedShippingCost, invoice.CurrencyCode)}");
                    }
                }

                // Apply promotional discount codes using checkout discount validation/calculation rules
                var normalizedOrderDiscountCodes = NormalizeDiscountCodes(request.OrderDiscountCodes);
                if (normalizedOrderDiscountCodes.Count > 0)
                {
                    var (success, errorMessage) = await ApplyPromotionalDiscountCodesAsync(
                        db,
                        invoice,
                        orders,
                        normalizedOrderDiscountCodes,
                        changes,
                        appliedDiscountUsages,
                        cancellationToken);

                    if (!success)
                    {
                        return OperationResult<EditInvoiceResultDto>.Fail(errorMessage ?? "Failed to apply discount code.");
                    }
                }

                // Handle tax removal (VAT exemption)
                if (request.ShouldRemoveTax)
                {
                    foreach (var order in orders)
                    {
                        if (order.LineItems is null) continue;
                        foreach (var lineItem in order.LineItems.Where(li => li.LineItemType != LineItemType.Discount))
                        {
                            if (lineItem.IsTaxable)
                            {
                                lineItem.IsTaxable = false;
                                lineItem.TaxRate = 0;
                            }
                        }
                    }
                    changes.Add("Removed tax (VAT exemption)");
                }

                // Recalculate totals using stored line item tax rates (including shipping tax)
                // Pass isTaxExempt when VAT exemption was requested so shipping tax and external providers also return zero tax.
                var recalcError = await RecalculateInvoiceTotalsAsync(
                    invoice,
                    orders,
                    cancellationToken,
                    isTaxExempt: request.ShouldRemoveTax);
                if (!string.IsNullOrWhiteSpace(recalcError))
                {
                    return OperationResult<EditInvoiceResultDto>.Fail(recalcError);
                }
                ApplyPricingRateToStoreAmounts(invoice, orders);

                // Add edit note to timeline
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

                await db.SaveChangesAsync(cancellationToken);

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

        // ONLY complete the ambient scope transaction when the edit succeeded so failed edits
        // or exceptions roll back any partial stock reservations/releases cleanly.
        if (result.Success && result.Data?.IsSuccessful == true)
        {
            scope.Complete();

            await SyncPromotionalDiscountUsageAsync(
                invoiceId,
                customerId,
                removedDiscountUsageIds,
                appliedDiscountUsages,
                cancellationToken);
        }

        return result;
    }

    private async Task SyncPromotionalDiscountUsageAsync(
        Guid invoiceId,
        Guid? customerId,
        List<Guid> removedDiscountUsageIds,
        List<AppliedDiscountUsage> appliedDiscountUsages,
        CancellationToken cancellationToken)
    {
        if (discountService == null)
        {
            return;
        }

        foreach (var discountId in removedDiscountUsageIds.Distinct())
        {
            try
            {
                await discountService.RemoveUsageAsync(discountId, invoiceId, cancellationToken);
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to remove discount usage for discount {DiscountId} on invoice {InvoiceId}",
                    discountId,
                    invoiceId);
            }
        }

        foreach (var usage in appliedDiscountUsages)
        {
            try
            {
                var recorded = await discountService.TryRecordUsageAsync(
                    usage.DiscountId,
                    invoiceId,
                    customerId,
                    usage.Amount,
                    usage.TotalUsageLimit,
                    usage.PerCustomerUsageLimit,
                    cancellationToken);

                if (!recorded)
                {
                    logger.LogInformation(
                        "Discount usage not recorded for discount {DiscountId} ({Code}) on invoice {InvoiceId} (duplicate or limit reached).",
                        usage.DiscountId,
                        usage.Code ?? "no-code",
                        invoiceId);
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(
                    ex,
                    "Failed to record discount usage for discount {DiscountId} on invoice {InvoiceId}",
                    usage.DiscountId,
                    invoiceId);
            }
        }
    }

    // ============================================
    // Private Helpers
    // ============================================

    private static (bool canEdit, string? reason) CanEditInvoice(List<Order> orders)
    {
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

        var anyShipped = orders.Any(o =>
            o.Status == OrderStatus.Shipped ||
            o.Status == OrderStatus.PartiallyShipped);

        if (anyShipped)
        {
            return (false, "Cannot edit an invoice with shipped orders.");
        }

        return (true, null);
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

    private async Task<(List<(Discount Discount, decimal Amount)> AppliedDiscounts, List<string> Warnings)> CalculatePromotionalDiscountCodesForPreviewAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<Order> orders,
        List<VirtualLineItem> virtualLineItems,
        List<Guid> removedOrderDiscounts,
        decimal subTotal,
        decimal shippingTotal,
        List<string> orderDiscountCodes,
        CancellationToken cancellationToken)
    {
        List<(Discount Discount, decimal Amount)> appliedDiscounts = [];
        List<string> warnings = [];
        if (discountEngine == null)
        {
            warnings.Add("Discount engine is not configured.");
            return (appliedDiscounts, warnings);
        }

        var removedDiscountSet = removedOrderDiscounts.ToHashSet();
        var appliedDiscountIds = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount && !removedDiscountSet.Contains(li.Id))
            .Select(TryGetLineItemDiscountId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        var context = await BuildDiscountContextFromVirtualLineItemsAsync(
            db,
            invoice,
            virtualLineItems,
            subTotal,
            shippingTotal,
            appliedDiscountIds,
            cancellationToken);

        var invoiceCurrency = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? GetEffectiveStoreCurrencyCode() : invoice.CurrencyCode;

        foreach (var code in orderDiscountCodes)
        {
            var validationResult = await discountEngine.ValidateCodeAsync(code, context, cancellationToken);
            if (!validationResult.IsValid || validationResult.Discount == null)
            {
                var reason = validationResult.ErrorMessage ?? "Discount code is not valid for this order.";
                warnings.Add($"Discount code '{code}' was not applied: {reason}");
                continue;
            }

            var calculationResult = await discountEngine.CalculateAsync(validationResult.Discount, context, cancellationToken);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
            {
                var reason = calculationResult.ErrorMessage ?? "Discount code does not apply to this order.";
                warnings.Add($"Discount code '{code}' was not applied: {reason}");
                continue;
            }

            var discountAmountInInvoiceCurrency = ConvertStoreToPresentmentCurrency(
                invoice,
                calculationResult.TotalDiscountAmount,
                invoiceCurrency);

            appliedDiscounts.Add((validationResult.Discount, discountAmountInInvoiceCurrency));

            context.AppliedDiscountIds ??= [];
            context.AppliedDiscountIds.Add(validationResult.Discount.Id);
        }

        return (appliedDiscounts, warnings);
    }

    private async Task<(bool Success, string? ErrorMessage)> ApplyPromotionalDiscountCodesAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<Order> orders,
        List<string> orderDiscountCodes,
        List<string> changes,
        List<AppliedDiscountUsage> appliedDiscountUsages,
        CancellationToken cancellationToken)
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

        var appliedDiscountIds = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType == LineItemType.Discount)
            .Select(TryGetLineItemDiscountId)
            .Where(id => id.HasValue)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();

        var effectiveStoreCurrency = GetEffectiveStoreCurrencyCode();
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? effectiveStoreCurrency : invoice.CurrencyCode;
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) ? effectiveStoreCurrency : invoice.StoreCurrencyCode;
        var subTotal = orders
            .SelectMany(o => o.LineItems ?? [])
            .Where(li => li.LineItemType is LineItemType.Product or LineItemType.Custom or LineItemType.Addon)
            .Sum(li => currencyService.Round(li.Amount * li.Quantity, currencyCode));
        var shippingTotal = orders.Sum(o => o.ShippingCost);

        var context = await BuildDiscountContextFromOrdersAsync(
            db,
            invoice,
            orders,
            subTotal,
            shippingTotal,
            appliedDiscountIds,
            cancellationToken);

        foreach (var code in orderDiscountCodes)
        {
            var validationResult = await discountEngine.ValidateCodeAsync(code, context, cancellationToken);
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

            var calculationResult = await discountEngine.CalculateAsync(discount, context, cancellationToken);
            if (!calculationResult.Success || calculationResult.TotalDiscountAmount <= 0)
            {
                var reason = calculationResult.ErrorMessage ?? "Discount code does not apply to this order.";
                return (false, reason);
            }

            // Convert engine result (store currency) back to invoice presentment currency
            var storeDiscountAmount = currencyService.Round(calculationResult.TotalDiscountAmount, storeCurrency);
            var discountAmount = ConvertStoreToPresentmentCurrency(invoice, storeDiscountAmount, currencyCode);

            // Store FixedAmount with calculated value so LineItemService honors the exact engine-computed
            // discount for BuyXGetY, targeted product discounts, and stacked discounts.
            var discountLineItem = lineItemFactory.CreateDiscountLineItem(
                name: discount.Name,
                sku: existingDiscountSku,
                amount: -discountAmount,
                orderId: targetOrder.Id,
                extendedData: new Dictionary<string, object>
                {
                    [Constants.ExtendedDataKeys.DiscountId] = discount.Id.ToString(),
                    [Constants.ExtendedDataKeys.DiscountCode] = discount.Code ?? code,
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
            db.LineItems.Add(discountLineItem);
            changes.Add($"Applied discount code: {discount.Code ?? code} ({discount.Name})");

            appliedDiscountUsages.Add(new AppliedDiscountUsage(
                discount.Id,
                storeDiscountAmount,
                discount.TotalUsageLimit,
                discount.PerCustomerUsageLimit,
                discount.Code ?? code));

            context.AppliedDiscountIds ??= [];
            context.AppliedDiscountIds.Add(discount.Id);
        }

        return (true, null);
    }

    private async Task<DiscountContext> BuildDiscountContextFromVirtualLineItemsAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<VirtualLineItem> virtualLineItems,
        decimal subTotal,
        decimal shippingTotal,
        List<Guid> appliedDiscountIds,
        CancellationToken cancellationToken)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? GetEffectiveStoreCurrencyCode()
            : invoice.StoreCurrencyCode;

        var productIds = virtualLineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();
        var productLookup = await LoadDiscountContextProductsAsync(db, productIds, cancellationToken);

        var productLineItems = virtualLineItems
            .Where(li => li.LineItemType == LineItemType.Product && !string.IsNullOrWhiteSpace(li.Sku))
            .ToList();
        var productLineItemsById = productLineItems.ToDictionary(li => li.Id);
        var productLineItemsByWarehouseAndSku = productLineItems
            .GroupBy(li => (li.WarehouseId, Sku: li.Sku!))
            .ToDictionary(g => g.Key, g => g.First());
        var productLineItemsBySku = productLineItems
            .GroupBy(li => li.Sku!)
            .ToDictionary(g => g.Key, g => g.First());

        var contextLineItems = new List<DiscountContextLineItem>();
        foreach (var lineItem in virtualLineItems.Where(li => li.LineItemType is LineItemType.Product or LineItemType.Addon))
        {
            var isAddon = lineItem.LineItemType == LineItemType.Addon;
            VirtualLineItem? parentLineItem = null;
            if (isAddon)
            {
                if (lineItem.ParentLineItemId.HasValue)
                {
                    productLineItemsById.TryGetValue(lineItem.ParentLineItemId.Value, out parentLineItem);
                }

                if (parentLineItem == null && !string.IsNullOrWhiteSpace(lineItem.ParentLineItemSku))
                {
                    if (!productLineItemsByWarehouseAndSku.TryGetValue((lineItem.WarehouseId, lineItem.ParentLineItemSku), out parentLineItem))
                    {
                        productLineItemsBySku.TryGetValue(lineItem.ParentLineItemSku, out parentLineItem);
                    }
                }
            }

            var effectiveProductId = lineItem.ProductId ?? parentLineItem?.ProductId;
            var unitPriceStore = ConvertPresentmentToStoreCurrency(invoice, lineItem.Amount);
            var ctxLineItem = new DiscountContextLineItem
            {
                LineItemId = lineItem.Id,
                ProductId = effectiveProductId ?? Guid.Empty,
                Sku = lineItem.Sku ?? string.Empty,
                Quantity = lineItem.Quantity,
                UnitPrice = unitPriceStore,
                LineTotal = unitPriceStore * lineItem.Quantity,
                IsTaxable = lineItem.IsTaxable,
                TaxRate = lineItem.TaxRate,
                IsAddon = isAddon,
                ParentLineItemId = parentLineItem?.Id,
                WarehouseId = lineItem.WarehouseId
            };

            if (effectiveProductId.HasValue && productLookup.TryGetValue(effectiveProductId.Value, out var product))
            {
                ctxLineItem.ProductRootId = product.ProductRootId;
                ctxLineItem.ProductTypeId = product.ProductRoot?.ProductTypeId;
                ctxLineItem.CollectionIds = product.ProductRoot?.Collections.Select(c => c.Id).ToList() ?? [];
                ctxLineItem.ProductFilterIds = product.Filters.Select(f => f.Id).ToList();
            }

            contextLineItems.Add(ctxLineItem);
        }

        return new DiscountContext
        {
            CustomerId = invoice.CustomerId,
            CustomerEmail = invoice.BillingAddress?.Email,
            SubTotal = ConvertPresentmentToStoreCurrency(invoice, subTotal),
            ShippingTotal = ConvertPresentmentToStoreCurrency(invoice, shippingTotal),
            CurrencyCode = storeCurrency,
            ShippingAddress = invoice.ShippingAddress,
            AppliedDiscountIds = appliedDiscountIds,
            LineItems = contextLineItems
        };
    }

    private async Task<DiscountContext> BuildDiscountContextFromOrdersAsync(
        MerchelloDbContext db,
        Invoice invoice,
        List<Order> orders,
        decimal subTotal,
        decimal shippingTotal,
        List<Guid> appliedDiscountIds,
        CancellationToken cancellationToken)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? GetEffectiveStoreCurrencyCode()
            : invoice.StoreCurrencyCode;

        var editableLineItems = orders
            .SelectMany(order => (order.LineItems ?? []).Select(lineItem => new { Order = order, LineItem = lineItem }))
            .Where(x => x.LineItem.LineItemType is LineItemType.Product or LineItemType.Addon)
            .ToList();

        var productIds = editableLineItems
            .Where(x => x.LineItem.ProductId.HasValue)
            .Select(x => x.LineItem.ProductId!.Value)
            .Distinct()
            .ToList();
        var productLookup = await LoadDiscountContextProductsAsync(db, productIds, cancellationToken);

        var productLineItemEntries = editableLineItems
            .Where(x => x.LineItem.LineItemType == LineItemType.Product && !string.IsNullOrWhiteSpace(x.LineItem.Sku))
            .ToList();
        var productLineItemsById = productLineItemEntries.ToDictionary(x => x.LineItem.Id, x => x.LineItem);
        var productLineItemsByOrderAndSku = productLineItemEntries
            .GroupBy(x => (x.Order.Id, Sku: x.LineItem.Sku!))
            .ToDictionary(g => g.Key, g => g.First().LineItem);
        var productLineItemsBySku = productLineItemEntries
            .GroupBy(x => x.LineItem.Sku!)
            .ToDictionary(g => g.Key, g => g.First().LineItem);

        var contextLineItems = new List<DiscountContextLineItem>();
        foreach (var entry in editableLineItems)
        {
            var lineItem = entry.LineItem;
            var isAddon = lineItem.LineItemType == LineItemType.Addon;
            LineItem? parentLineItem = null;
            if (isAddon)
            {
                var parentLineItemId = lineItem.GetParentLineItemId();
                if (parentLineItemId.HasValue)
                {
                    productLineItemsById.TryGetValue(parentLineItemId.Value, out parentLineItem);
                }

                if (parentLineItem == null && !string.IsNullOrWhiteSpace(lineItem.DependantLineItemSku))
                {
                    if (!productLineItemsByOrderAndSku.TryGetValue((entry.Order.Id, lineItem.DependantLineItemSku), out parentLineItem))
                    {
                        productLineItemsBySku.TryGetValue(lineItem.DependantLineItemSku, out parentLineItem);
                    }
                }
            }

            var effectiveProductId = lineItem.ProductId ?? parentLineItem?.ProductId;
            var unitPriceStore = lineItem.AmountInStoreCurrency ?? ConvertPresentmentToStoreCurrency(invoice, lineItem.Amount);
            var ctxLineItem = new DiscountContextLineItem
            {
                LineItemId = lineItem.Id,
                ProductId = effectiveProductId ?? Guid.Empty,
                Sku = lineItem.Sku ?? string.Empty,
                Quantity = lineItem.Quantity,
                UnitPrice = unitPriceStore,
                LineTotal = unitPriceStore * lineItem.Quantity,
                IsTaxable = lineItem.IsTaxable,
                TaxRate = lineItem.TaxRate,
                IsAddon = isAddon,
                ParentLineItemId = parentLineItem?.Id,
                WarehouseId = entry.Order.WarehouseId
            };

            if (effectiveProductId.HasValue && productLookup.TryGetValue(effectiveProductId.Value, out var product))
            {
                ctxLineItem.ProductRootId = product.ProductRootId;
                ctxLineItem.ProductTypeId = product.ProductRoot?.ProductTypeId;
                ctxLineItem.CollectionIds = product.ProductRoot?.Collections.Select(c => c.Id).ToList() ?? [];
                ctxLineItem.ProductFilterIds = product.Filters.Select(f => f.Id).ToList();
            }

            contextLineItems.Add(ctxLineItem);
        }

        return new DiscountContext
        {
            CustomerId = invoice.CustomerId,
            CustomerEmail = invoice.BillingAddress?.Email,
            SubTotal = ConvertPresentmentToStoreCurrency(invoice, subTotal),
            ShippingTotal = ConvertPresentmentToStoreCurrency(invoice, shippingTotal),
            CurrencyCode = storeCurrency,
            ShippingAddress = invoice.ShippingAddress,
            AppliedDiscountIds = appliedDiscountIds,
            LineItems = contextLineItems
        };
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
            .Include(p => p.ProductRoot!)
                .ThenInclude(pr => pr.Collections)
            .Include(p => p.Filters)
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);
    }

    private static OrderForEditDto MapOrderForEdit(
        Order order,
        Dictionary<Guid, string> shippingOptionNames,
        Dictionary<Guid, (bool IsTracked, int Available)> stockInfoMap)
    {
        var lineItems = order.LineItems?.ToList() ?? [];
        var productLineItems = lineItems.Where(li => li.LineItemType == LineItemType.Product || li.LineItemType == LineItemType.Custom).ToList();
        var discountLineItems = lineItems.Where(li => li.LineItemType == LineItemType.Discount).ToList();
        var addonLineItems = lineItems.Where(li => li.LineItemType == LineItemType.Addon).ToList();

        return new OrderForEditDto
        {
            Id = order.Id,
            Status = order.Status.ToString(),
            ShippingCost = order.ShippingCost,
            ShippingMethodName = !string.IsNullOrWhiteSpace(order.ShippingServiceName)
                ? order.ShippingServiceName
                : order.ShippingOptionId == Guid.Empty
                    ? "No Shipping"
                    : shippingOptionNames.GetValueOrDefault(order.ShippingOptionId),
            LineItems = productLineItems.Select(li => MapLineItemForEdit(li, discountLineItems, addonLineItems, stockInfoMap)).ToList()
        };
    }

    private static LineItemForEditDto MapLineItemForEdit(
        LineItem lineItem,
        List<LineItem> allDiscounts,
        List<LineItem> allAddons,
        Dictionary<Guid, (bool IsTracked, int Available)> stockInfoMap)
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
            Quantity = lineItem.Quantity,
            Amount = lineItem.Amount,
            OriginalAmount = lineItem.OriginalAmount,
            IsTaxable = lineItem.IsTaxable,
            TaxRate = lineItem.TaxRate,
            LineItemType = lineItem.LineItemType.ToString(),
            IsStockTracked = hasStockInfo && stockInfo.IsTracked,
            AvailableStock = hasStockInfo ? stockInfo.Available : null,
            Discounts = discounts,
            ChildLineItems = childAddons,
            ParentLineItemSku = null,
            IsAddon = false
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

    private decimal CalculateDiscountAmount(LineItemDiscountDto discount, decimal unitPrice, int quantity, string currencyCode)
    {
        var raw = discount.Type switch
        {
            DiscountValueType.FixedAmount => discount.Value * quantity,
            DiscountValueType.Percentage => (unitPrice * quantity) * (discount.Value / 100m),
            DiscountValueType.Free => unitPrice * quantity, // 100% off
            _ => 0
        };
        return currencyService.Round(raw, currencyCode);
    }

    private async Task<string?> RecalculateInvoiceTotalsAsync(
        Invoice invoice,
        List<Order> orders,
        CancellationToken ct,
        bool isTaxExempt = false)
    {
        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? GetEffectiveStoreCurrencyCode() : invoice.CurrencyCode;
        var allLineItems = orders.SelectMany(o => o.LineItems ?? []).ToList();
        var shippingTotal = orders.Sum(o => o.ShippingCost);
        var taxableShippingTotal = !isTaxExempt && shippingTotal > 0
            ? await GetTaxableShippingTotalAsync(invoice, shippingTotal, ct)
            : 0m;

        var shippingAddress = invoice.ShippingAddress ?? new Address();
        var countryCode = shippingAddress.CountryCode;
        var stateCode = shippingAddress.CountyState?.RegionCode;
        var taxableLineItems = LineItemTaxCalculationExtensions.BuildDiscountedTaxableLineItems(
            allLineItems,
            currencyService,
            currencyCode);
        var netTaxableShippingForProvider = !isTaxExempt
            ? LineItemTaxCalculationExtensions.CalculateNetTaxableShipping(
                allLineItems,
                shippingTotal,
                taxableShippingTotal,
                currencyService,
                currencyCode)
            : 0m;

        var orchestrationResult = taxOrchestrationService != null
            ? await taxOrchestrationService.CalculateAsync(
                new TaxOrchestrationRequest
                {
                    ShippingAddress = shippingAddress,
                    BillingAddress = invoice.BillingAddress,
                    CurrencyCode = currencyCode,
                    LineItems = taxableLineItems,
                    ShippingAmount = netTaxableShippingForProvider,
                    CustomerId = invoice.CustomerId,
                    CustomerEmail = invoice.BillingAddress.Email,
                    IsTaxExempt = isTaxExempt,
                    TransactionDate = DateTime.UtcNow,
                    ReferenceNumber = invoice.InvoiceNumber,
                    AllowEstimate = false
                },
                ct)
            : TaxOrchestrationResult.Centralized();

        if (!orchestrationResult.Success)
        {
            return orchestrationResult.ErrorMessage ?? "Authoritative tax calculation failed.";
        }

        if (!orchestrationResult.UseCentralizedCalculation && orchestrationResult.ProviderResult != null)
        {
            ApplyProviderLineResultsToLineItems(allLineItems, orchestrationResult.ProviderResult.LineResults);

            var baseResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
            {
                LineItems = allLineItems,
                ShippingAmount = shippingTotal,
                TaxableShippingAmount = taxableShippingTotal,
                CurrencyCode = currencyCode,
                IsShippingTaxable = false,
                ShippingTaxRate = 0m
            });

            invoice.SubTotal = baseResult.SubTotal;
            invoice.Discount = baseResult.Discount;
            invoice.AdjustedSubTotal = baseResult.AdjustedSubTotal;
            invoice.Tax = isTaxExempt
                ? 0m
                : currencyService.Round(orchestrationResult.ProviderResult.TotalTax, currencyCode);
            invoice.Total = currencyService.Round(
                invoice.AdjustedSubTotal + invoice.Tax + baseResult.NetShipping,
                currencyCode);

            decimal? effectiveShippingTaxRate = !isTaxExempt && netTaxableShippingForProvider > 0
                ? Math.Round((orchestrationResult.ProviderResult.ShippingTax / netTaxableShippingForProvider) * 100m, 4)
                : null;
            SetEffectiveShippingTaxRate(invoice, effectiveShippingTaxRate);
            SetInvoiceTaxMetadata(
                invoice,
                orchestrationResult.ProviderAlias,
                orchestrationResult.ProviderResult.TransactionId,
                orchestrationResult.ProviderResult.IsEstimated,
                orchestrationResult.ProviderResult.EstimationReason);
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

        var calcResult = lineItemService.CalculateFromLineItems(new CalculateLineItemsParameters
        {
            LineItems = allLineItems,
            ShippingAmount = shippingTotal,
            TaxableShippingAmount = taxableShippingTotal,
            CurrencyCode = currencyCode,
            IsShippingTaxable = isShippingTaxable,
            ShippingTaxRate = shippingTaxRate
        });

        invoice.SubTotal = calcResult.SubTotal;
        invoice.Discount = calcResult.Discount;
        invoice.AdjustedSubTotal = calcResult.AdjustedSubTotal;
        invoice.Tax = isTaxExempt ? 0m : calcResult.Tax;
        invoice.Total = isTaxExempt
            ? currencyService.Round(calcResult.AdjustedSubTotal + calcResult.NetShipping, currencyCode)
            : calcResult.Total;

        SetEffectiveShippingTaxRate(invoice, isTaxExempt ? null : calcResult.EffectiveShippingTaxRate);
        SetInvoiceTaxMetadata(
            invoice,
            orchestrationResult.ProviderAlias,
            transactionId: null,
            isEstimated: orchestrationResult.IsEstimated,
            estimationReason: orchestrationResult.EstimationReason);

        return null;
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
            .Select(o => (o.ShippingOptionId, o.ShippingProviderKey, o.ShippingCost))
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

    private decimal ResolveGroupShippingCost(OrderGroup group, Invoice invoice)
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

        return ConvertStoreToPresentmentCurrency(invoice, option.Cost, invoice.CurrencyCode);
    }

    private static bool IsMatchingOrderForShipping(
        Order order,
        Guid warehouseId,
        Guid shippingOptionId,
        string? providerKey,
        string? serviceCode)
    {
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

    private decimal ConvertPresentmentToStoreCurrency(Invoice invoice, decimal presentmentAmount)
    {
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? GetEffectiveStoreCurrencyCode()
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

    private decimal ConvertStoreToPresentmentCurrency(Invoice invoice, decimal storeAmount, string? currencyCode)
    {
        var presentmentCurrency = string.IsNullOrWhiteSpace(currencyCode)
            ? GetEffectiveStoreCurrencyCode()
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
        MerchelloDbContext db,
        Guid orderId,
        AddCustomItemDto customItem,
        Address? shippingAddress,
        CancellationToken cancellationToken)
    {
        decimal taxRate = 0;
        bool isTaxable = customItem.TaxGroupId.HasValue;
        string? taxGroupName = null;

        if (customItem.TaxGroupId.HasValue)
        {
            var taxGroup = await db.TaxGroups
                .AsNoTracking()
                .FirstOrDefaultAsync(tg => tg.Id == customItem.TaxGroupId.Value, cancellationToken);

            if (taxGroup != null)
            {
                taxGroupName = taxGroup.Name;

                // Use centralized geographic lookup if address available
                if (!string.IsNullOrWhiteSpace(shippingAddress?.CountryCode))
                {
                    taxRate = await taxService.GetApplicableRateAsync(
                        customItem.TaxGroupId.Value,
                        shippingAddress.CountryCode,
                        shippingAddress.CountyState?.RegionCode,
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
        if (!string.IsNullOrWhiteSpace(suffix))
        {
            return $"{parentSku}-{suffix}";
        }

        return $"{parentSku}-ADDON-{index + 1}";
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

            var virtualLineItemId = Guid.NewGuid();
            var virtualItem = LineItemFactory.CreateVirtualForPreview(
                productId: productDto.ProductId,
                name: product.Name ?? "Product",
                sku: product.Sku ?? string.Empty,
                quantity: productDto.Quantity,
                unitPrice: product.Price);
            virtualItem.Id = virtualLineItemId;
            virtualItem.Amount = product.Price;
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

        // Build the virtual basket
        var storeCurrency = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? GetEffectiveStoreCurrencyCode()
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
    /// Adds a product line item to an order using the allocated warehouse and quantity, including stock validation and add-ons.
    /// </summary>
    private async Task<(bool Success, string? ErrorMessage)> AddProductLineItemAsync(
        MerchelloDbContext db,
        Invoice invoice,
        Order targetOrder,
        AddProductToOrderDto productDto,
        Guid allocatedWarehouseId,
        int allocatedQuantity,
        Address? shippingAddress,
        string currencyCode,
        List<string> changes,
        CancellationToken cancellationToken)
    {
        var product = await db.Products
            .Include(p => p.ProductRoot!)
            .ThenInclude(pr => pr.TaxGroup)
            .FirstOrDefaultAsync(p => p.Id == productDto.ProductId, cancellationToken);

        if (product == null)
        {
            logger.LogWarning("Product {ProductId} not found when adding to order", productDto.ProductId);
            return (true, null); // Skip missing products, don't fail the whole operation
        }

        var (normalizedAddons, addonValidationError) = ValidateOrderAddons(
            product.ProductRoot?.ProductOptions ?? [],
            productDto.Addons);
        if (!string.IsNullOrWhiteSpace(addonValidationError))
        {
            return (false, addonValidationError);
        }

        var warehouseId = allocatedWarehouseId;
        var quantity = allocatedQuantity;

        // Validate and reserve stock
        var isTracked = await inventoryService.IsStockTrackedAsync(
            productDto.ProductId, warehouseId, cancellationToken);

        if (isTracked)
        {
            var availableStock = await inventoryService.GetAvailableStockAsync(
                productDto.ProductId, warehouseId, cancellationToken);

            if (availableStock < quantity)
            {
                return (false, $"Insufficient stock for '{product.Name}'. Available: {availableStock}, Requested: {quantity}");
            }

            var reserveResult = await inventoryService.ReserveStockAsync(
                productDto.ProductId, warehouseId, quantity, cancellationToken);

            if (!reserveResult.ResultObject)
            {
                var error = reserveResult.Messages.FirstOrDefault()?.Message ?? "Failed to reserve stock";
                return (false, error);
            }
        }

        // Determine tax info using the active tax provider
        var taxRate = 0m;
        var isTaxable = false;
        var taxGroupId = product.ProductRoot?.TaxGroupId;

        var unitPrice = ConvertStoreToPresentmentCurrency(invoice, product.Price, currencyCode);

        if (taxGroupId.HasValue && !string.IsNullOrEmpty(shippingAddress?.CountryCode))
        {
            taxRate = await GetTaxRateFromProviderAsync(
                sku: product.Sku ?? $"PROD-{product.Id:N}"[..20],
                name: product.Name ?? product.ProductRoot?.RootName ?? "Unknown Product",
                amount: unitPrice,
                quantity: quantity,
                taxGroupId: taxGroupId.Value,
                shippingAddress: shippingAddress,
                currencyCode: currencyCode,
                cancellationToken: cancellationToken);
            isTaxable = taxGroupId.HasValue;
        }

        // Get product image (use first available from variant or root)
        var imageUrl = product.Images.FirstOrDefault()
            ?? product.ProductRoot?.RootImages.FirstOrDefault();

        // Create parent product line item with cost converted to presentment currency
        var parentSku = product.Sku ?? $"PROD-{product.Id:N}"[..20];
        var isDigital = product.ProductRoot?.IsDigitalProduct ?? false;
        var parentLineItem = LineItemFactory.CreateProductForOrderEdit(
            orderId: targetOrder.Id,
            product: product,
            quantity: quantity,
            isTaxable: isTaxable,
            taxRate: taxRate,
            extendedData: new Dictionary<string, object>
            {
                [Constants.ExtendedDataKeys.IsPhysicalProduct] = !isDigital,
                ["ImageUrl"] = imageUrl ?? string.Empty
            },
            unitPriceOverride: unitPrice,
            originalAmountOverride: unitPrice);
        parentLineItem.Cost = ConvertStoreToPresentmentCurrency(invoice, product.CostOfGoods, currencyCode);

        targetOrder.LineItems!.Add(parentLineItem);
        db.LineItems.Add(parentLineItem);
        changes.Add($"Added {quantity}x {parentLineItem.Name}");

        // Create child add-on line items preserving TaxGroupId and presentment-currency Cost
        var addonTaxGroupId = isTaxable ? taxGroupId : null;
        foreach (var addon in normalizedAddons)
        {
            var addonSku = $"{parentSku}{addon.SkuSuffix ?? $"-ADDON-{addon.OptionValueId:N}"[..15]}";
            var addonPrice = ConvertStoreToPresentmentCurrency(invoice, addon.PriceAdjustment, currencyCode);
            var addonLineItem = LineItemFactory.CreateAddonForOrderEdit(
                orderId: targetOrder.Id,
                parentSku: parentSku,
                parentLineItemId: parentLineItem.Id,
                name: addon.Name,
                sku: addonSku,
                priceAdjustment: addonPrice,
                quantity: quantity,
                isTaxable: isTaxable,
                taxRate: taxRate,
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
            addonLineItem.Cost = ConvertStoreToPresentmentCurrency(invoice, addon.CostAdjustment, currencyCode);

            targetOrder.LineItems.Add(addonLineItem);
            db.LineItems.Add(addonLineItem);
            changes.Add($"  + Add-on: {addon.Name}");
        }

        return (true, null);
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
        CancellationToken cancellationToken)
    {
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
            CurrencyCode = currencyCode,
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
}
