using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Merchello.Core.Checkout.Strategies;

/// <summary>
/// Default order grouping strategy that groups items by warehouse.
/// Items from the same warehouse with identical shipping options are grouped together.
/// Items that need multi-warehouse fulfillment are split proportionally.
/// </summary>
public class DefaultOrderGroupingStrategy(
    IWarehouseService warehouseService,
    IShippingOptionEligibilityService shippingOptionEligibilityService,
    IShippingCostResolver shippingCostResolver,
    IShippingQuoteService shippingQuoteService,
    IShippingProviderManager shippingProviderManager,
    IWarehouseProviderConfigService warehouseProviderConfigService,
    IOptions<MerchelloSettings> settings,
    ILogger<DefaultOrderGroupingStrategy> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    ICurrencyService? currencyService = null,
    IProductBundleService? productBundleService = null) : IOrderGroupingStrategy
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly ICurrencyService? _currencyService = currencyService;

    /// <inheritdoc />
    public OrderGroupingStrategyMetadata Metadata => new(
        Key: "default-warehouse",
        DisplayName: "Warehouse Grouping",
        Description: "Groups order items by warehouse based on stock availability and shipping region.");

    /// <inheritdoc />
    public async Task<OrderGroupingResult> GroupItemsAsync(
        OrderGroupingContext context,
        CancellationToken cancellationToken = default)
    {
        var availablePickupLocations = await BuildAvailablePickupLocationsAsync(context, cancellationToken);

        var requestedFulfillmentMode = context.ExtendedData.TryGetValue(Constants.Shipping.FulfillmentModeContextKey, out var modeObj)
            ? modeObj?.ToString()
            : null;
        var selectedPickupKeyFromOptions = context.SelectedShippingOptions.Values
            .FirstOrDefault(SelectionKeyExtensions.IsLocalPickup);
        var isPickupMode = string.Equals(requestedFulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrEmpty(selectedPickupKeyFromOptions);

        if (isPickupMode)
        {
            return BuildPickupGroupingResult(
                context,
                availablePickupLocations,
                selectedPickupKeyFromOptions);
        }

        if (string.IsNullOrWhiteSpace(context.ShippingAddress.CountryCode))
        {
            logger.LogWarning("Shipping address must have a valid country code");
            var failResult = OrderGroupingResult.Fail("Shipping address must have a valid country code");
            failResult.AvailablePickupLocations = availablePickupLocations;
            return failResult;
        }

        var runtimeSettings = _storeSettingsService != null
            ? await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)
            : null;
        var isSimpleMode = runtimeSettings?.IsSimpleMode ?? false;
        var storeCurrencyCode = runtimeSettings?.Merchello.StoreCurrencyCode ?? _settings.StoreCurrencyCode;

        // Get enabled provider keys and live-rate provider keys for filtering shipping options
        var enabledProviders = await shippingProviderManager.GetEnabledProvidersAsync(cancellationToken) ?? [];
        var enabledProviderKeys = enabledProviders
            .Select(p => p.Provider.Metadata.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var enabledLiveRateProviderKeys = enabledProviders
            .Where(p => p.Provider.Metadata.ConfigCapabilities?.UsesLiveRates == true)
            .Select(p => p.Provider.Metadata.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var providerRatesIncludeTax = enabledProviders
            .ToDictionary(
                p => p.Provider.Metadata.Key,
                p => p.Provider.Metadata.RatesIncludeTax,
                StringComparer.OrdinalIgnoreCase);

        // Pre-load WarehouseProviderConfig for candidate warehouses so we can evaluate warehouse shippability
        // during warehouse selection and reuse the configs for flat-rate markup/exclusions and dynamic quotes.
        var candidateWarehouseIds = context.Warehouses.Keys
            .Concat(context.Products.Values
                .SelectMany(p => p.ProductRoot?.ProductRootWarehouses ?? [])
                .Select(prw => prw.WarehouseId))
            .Distinct()
            .ToList();
        var warehouseConfigsByWarehouse = await LoadWarehouseProviderConfigsAsync(candidateWarehouseIds, context, cancellationToken);

        List<OrderGroup> orderGroups = [];
        List<string> errors = [];
        List<string> stockErrors = [];
        Dictionary<(Guid ProductId, Guid WarehouseId), int> consumedStock = [];

        foreach (var lineItem in context.Basket.LineItems.Where(li => li.ProductId.HasValue))
        {
            if (!context.Products.TryGetValue(lineItem.ProductId!.Value, out var product))
            {
                errors.Add($"Product {lineItem.Name} not found");
                continue;
            }

            // Digital products do not require shipping groups.
            if (product.ProductRoot?.IsDigitalProduct == true)
            {
                continue;
            }

            var hasPackagesForCarrier = GetEffectivePackages(product).Count > 0 ||
                context.Basket.LineItems
                    .Where(li => li.IsAddonLinkedToParent(lineItem))
                    .Any(addon => GetDecimalFromExtendedData(addon.ExtendedData, "WeightKg") > 0m);

            // Use WarehouseService to select best warehouse based on priority, region, shipping eligibility, and remaining stock
            var selectionResult = await warehouseService.SelectWarehouseForProduct(new SelectWarehouseForProductParameters
            {
                Product = product,
                ShippingAddress = context.ShippingAddress,
                Quantity = lineItem.Quantity,
                ReleasableReservations = context.ReleasableReservations,
                AlreadyAllocatedStock = consumedStock,
                CanWarehouseShipToDestination = warehouse => CanWarehouseShipProductToDestination(
                    product,
                    warehouse,
                    context,
                    enabledProviderKeys,
                    enabledLiveRateProviderKeys,
                    warehouseConfigsByWarehouse,
                    hasPackagesForCarrier)
            }, cancellationToken);

            if (!selectionResult.Success)
            {
                logger.LogWarning(
                    "Failed to select warehouse for product {ProductId} ({ProductName}): {Reason}",
                    product.Id,
                    product.Name,
                    selectionResult.FailureReason);

                var productRootName = lineItem.GetProductRootName();
                var selectedOptions = lineItem.GetSelectedOptions();
                var displayName = selectedOptions.Count > 0
                    ? $"{productRootName} ({selectedOptions.FormatOptionsCommaSeparated()})"
                    : productRootName;
                var errorMessage = $"{displayName}: {selectionResult.FailureReason}";
                errors.Add(errorMessage);

                if (selectionResult.IsStockFailure)
                {
                    stockErrors.Add(errorMessage);
                }

                continue;
            }

            // Handle single warehouse fulfillment
            if (selectionResult.Warehouse != null)
            {
                await RecordConsumedStockForProductAsync(
                    consumedStock,
                    product,
                    selectionResult.Warehouse.Id,
                    lineItem.Quantity,
                    cancellationToken);

                AddLineItemToGroup(
                    orderGroups,
                    context,
                    product,
                    selectionResult.Warehouse.Id,
                    selectionResult.Warehouse.Name ?? "Warehouse",
                    selectionResult.Warehouse.ShippingOptions.ToList(),
                    lineItem.Id,
                    lineItem.Name ?? string.Empty,
                    lineItem.Sku,
                    lineItem.GetProductRootName(),
                    lineItem.GetSelectedOptions(),
                    lineItem.Quantity,
                    lineItem.Amount,
                    enabledProviderKeys,
                    providerRatesIncludeTax,
                    isSimpleMode);
            }
            // Handle multi-warehouse fulfillment (split across multiple warehouses)
            else if (selectionResult.WarehouseAllocations.Any())
            {
                logger.LogInformation(
                    "Splitting line item {LineItemId} ({ProductName}) across {WarehouseCount} warehouses",
                    lineItem.Id,
                    lineItem.Name,
                    selectionResult.WarehouseAllocations.Count);

                // Extract display fields once for all allocations
                var productRootName = lineItem.GetProductRootName();
                var selectedOptions = lineItem.GetSelectedOptions();

                foreach (var allocation in selectionResult.WarehouseAllocations)
                {
                    var warehouse = allocation.Warehouse;
                    var allocatedQuantity = allocation.AllocatedQuantity;

                    await RecordConsumedStockForProductAsync(
                        consumedStock,
                        product,
                        warehouse.Id,
                        allocatedQuantity,
                        cancellationToken);

                    // ShippingLineItem.Amount is always unit price (multiplied by Quantity downstream).
                    AddLineItemToGroup(
                        orderGroups,
                        context,
                        product,
                        warehouse.Id,
                        warehouse.Name ?? "Warehouse",
                        warehouse.ShippingOptions.ToList(),
                        lineItem.Id,
                        lineItem.Name ?? string.Empty,
                        lineItem.Sku,
                        productRootName,
                        selectedOptions,
                        allocatedQuantity,
                        lineItem.Amount,
                        enabledProviderKeys,
                        providerRatesIncludeTax,
                        isSimpleMode);
                }
            }
        }

        if (errors.Count > 0)
        {
            logger.LogWarning(
                "Order grouping errors for basket {BasketId}: {Errors}",
                context.Basket.Id,
                string.Join("; ", errors));
        }

        // Recompute flat-rate option costs using grouped package weight and postcode rules.
        // This ensures weight tiers and postcode surcharges are applied from the final per-group package set.
        ApplyFlatRateWeightPricing(orderGroups, context, storeCurrencyCode);

        // Apply per-warehouse flat-rate exclusions and markup overrides consistently with ShippingQuoteService.
        await ApplyFlatRateWarehouseConfigAsync(orderGroups, storeCurrencyCode, warehouseConfigsByWarehouse, cancellationToken);

        // Populate dynamic provider rates for each group
        await PopulateDynamicProviderRatesAsync(orderGroups, context, storeCurrencyCode, warehouseConfigsByWarehouse, cancellationToken);

        var result = new OrderGroupingResult
        {
            Groups = orderGroups,
            AvailablePickupLocations = availablePickupLocations,
            Errors = errors,
            StockErrors = stockErrors,
            SubTotal = context.Basket.SubTotal,
            Tax = context.Basket.Tax,
            Total = context.Basket.Total
        };

        return result;
    }

    private async Task<List<ShippingOptionInfo>> BuildAvailablePickupLocationsAsync(
        OrderGroupingContext context,
        CancellationToken cancellationToken)
    {
        var physicalLineItems = context.Basket.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => (LineItem: li, Product: context.Products.GetValueOrDefault(li.ProductId!.Value)))
            .Where(x => x.Product != null && x.Product.ProductRoot?.IsDigitalProduct != true)
            .ToList();

        if (physicalLineItems.Count == 0)
        {
            return [];
        }

        // Physical recurring subscriptions require parcel shipping addresses for automated renewals;
        // suppress Local Pickup when any physical line item is a subscription or selling-plan item.
        if (physicalLineItems.Any(x =>
                x.Product?.ProductRoot?.IsSubscriptionProduct == true ||
                Subscriptions.Extensions.SubscriptionLineItemExtensions.IsSubscriptionLine(x.LineItem)))
        {
            return [];
        }

        IReadOnlySet<Guid>? allowedWarehouseIds = null;
        if (context.ExtendedData.TryGetValue(Constants.Shipping.AllowedWarehouseIdsContextKey, out var allowedObj) &&
            allowedObj is IReadOnlySet<Guid> allowedSet)
        {
            allowedWarehouseIds = allowedSet;
        }

        var pickupWarehouses = context.Warehouses.Values
            .Where(w => w.AllowLocalPickup && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(w.Id)))
            .OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(w => w.Id)
            .ToList();

        if (pickupWarehouses.Count == 0)
        {
            return [];
        }

        var locations = new List<ShippingOptionInfo>(pickupWarehouses.Count);

        foreach (var warehouse in pickupWarehouses)
        {
            var (canFulfillAll, hasBackorderedItems) = await CanWarehouseFulfillAllItemsForPickupAsync(
                warehouse,
                physicalLineItems,
                context.ReleasableReservations,
                cancellationToken);

            var displayName = string.IsNullOrWhiteSpace(warehouse.Name)
                ? "Local Pickup"
                : warehouse.Name;

            locations.Add(new ShippingOptionInfo
            {
                ShippingOptionId = Guid.Empty,
                Name = displayName,
                Cost = 0m,
                ProviderKey = Constants.Shipping.LocalPickupProviderKey,
                ServiceCode = warehouse.Id.ToString("N"),
                ServiceName = $"Local Pickup — {displayName}",
                IsLocalPickup = true,
                PickupWarehouseId = warehouse.Id,
                PickupAddressSummary = FormatWarehouseAddressSummary(warehouse.Address),
                PickupInstructions = warehouse.PickupInstructions,
                ExpectedReadyTimeLabel = hasBackorderedItems ? null : warehouse.ExpectedReadyTimeLabel,
                PickupOperatingHours = warehouse.PickupOperatingHours,
                IsAvailable = canFulfillAll,
                UnavailableReason = canFulfillAll ? null : "Out of stock for one or more items",
                HasBackorderedItems = canFulfillAll && hasBackorderedItems
            });
        }

        return locations;
    }

    private async Task<(bool CanFulfill, bool HasBackorderedItems)> CanWarehouseFulfillAllItemsForPickupAsync(
        Warehouse warehouse,
        List<(LineItem LineItem, Product? Product)> physicalLineItems,
        IReadOnlyDictionary<(Guid ProductId, Guid WarehouseId), int>? releasableReservations,
        CancellationToken cancellationToken)
    {
        var consumedAtWarehouse = new Dictionary<(Guid ProductId, Guid WarehouseId), int>();
        var usedBackorder = false;

        foreach (var (lineItem, product) in physicalLineItems)
        {
            if (product == null)
            {
                return (false, false);
            }

            var quantity = Math.Max(0, lineItem.Quantity);
            if (quantity == 0)
            {
                continue;
            }

            // Product root must be assigned to this warehouse
            var isAssignedToWarehouse = product.ProductRoot?.ProductRootWarehouses
                .Any(prw => prw.WarehouseId == warehouse.Id) == true;
            if (!isAssignedToWarehouse)
            {
                return (false, false);
            }

            var isExplodedBundle = product.IsBundle &&
                product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
                productBundleService != null;

            if (isExplodedBundle)
            {
                var bundleCapacity = await productBundleService!.CalculateBundleStockCapacityAsync(
                    product.Id,
                    warehouse.Id,
                    consumedAtWarehouse,
                    releasableReservations,
                    cancellationToken);

                var bundleAlreadyAllocated = consumedAtWarehouse.GetValueOrDefault((product.Id, warehouse.Id), 0);
                var immediateAvailable = bundleCapacity.ImmediateAvailable == int.MaxValue
                    ? int.MaxValue
                    : Math.Max(0, bundleCapacity.ImmediateAvailable - bundleAlreadyAllocated);

                var hasImmediateBundle = immediateAvailable >= quantity;
                var canFulfillBundle = hasImmediateBundle ||
                    (bundleCapacity.AllowsBackorder &&
                     (!bundleCapacity.MaxOrderableQuantity.HasValue ||
                      (bundleCapacity.MaxOrderableQuantity.Value - bundleAlreadyAllocated) >= quantity));

                if (!canFulfillBundle)
                {
                    return (false, false);
                }

                if (!hasImmediateBundle)
                {
                    usedBackorder = true;
                }

                await RecordConsumedStockForProductAsync(consumedAtWarehouse, product, warehouse.Id, quantity, cancellationToken);
                continue;
            }

            var productWarehouse = product.ProductWarehouses?
                .FirstOrDefault(pw => pw.WarehouseId == warehouse.Id);
            if (productWarehouse == null)
            {
                return (false, false);
            }

            if (productWarehouse.TrackStock)
            {
                var releasableOffset = releasableReservations != null &&
                    releasableReservations.TryGetValue((product.Id, warehouse.Id), out var offset)
                    ? Math.Max(0, offset)
                    : 0;
                var effectiveReserved = Math.Max(0, productWarehouse.ReservedStock - releasableOffset);
                var alreadyAllocated = consumedAtWarehouse.GetValueOrDefault((product.Id, warehouse.Id), 0);
                var availableStock = Math.Max(0, productWarehouse.Stock - effectiveReserved - alreadyAllocated);

                var hasImmediateStock = availableStock >= quantity;
                var hasBackorderCapacity = !hasImmediateStock &&
                    productWarehouse.AllowBackorder &&
                    (!productWarehouse.BackorderLimit.HasValue ||
                     ((long)productWarehouse.Stock + productWarehouse.BackorderLimit.Value - effectiveReserved - alreadyAllocated) >= quantity);

                if (!hasImmediateStock && !hasBackorderCapacity)
                {
                    return (false, false);
                }

                if (!hasImmediateStock)
                {
                    usedBackorder = true;
                }
            }

            RecordConsumedStock(consumedAtWarehouse, product.Id, warehouse.Id, quantity);
        }

        return (true, usedBackorder);
    }

    private static OrderGroupingResult BuildPickupGroupingResult(
        OrderGroupingContext context,
        List<ShippingOptionInfo> availablePickupLocations,
        string? selectedPickupKeyFromOptions)
    {
        List<string> errors = [];
        List<string> stockErrors = [];

        var physicalItems = new List<LineItem>();
        foreach (var lineItem in context.Basket.LineItems.Where(li => li.ProductId.HasValue))
        {
            if (!context.Products.TryGetValue(lineItem.ProductId!.Value, out var product))
            {
                errors.Add($"Product {lineItem.Name} not found");
                continue;
            }

            if (product.ProductRoot?.IsDigitalProduct == true)
            {
                continue;
            }

            physicalItems.Add(lineItem);
        }

        if (physicalItems.Count == 0)
        {
            return new OrderGroupingResult
            {
                Groups = [],
                AvailablePickupLocations = availablePickupLocations,
                Errors = errors,
                StockErrors = stockErrors,
                SubTotal = context.Basket.SubTotal,
                Tax = context.Basket.Tax,
                Total = context.Basket.Total
            };
        }

        Guid? requestedWarehouseId = null;
        if (context.ExtendedData.TryGetValue(Constants.Shipping.SelectedPickupWarehouseIdContextKey, out var whObj))
        {
            if (whObj is Guid guid && guid != Guid.Empty)
            {
                requestedWarehouseId = guid;
            }
            else if (whObj != null && Guid.TryParse(whObj.ToString(), out var parsedGuid) && parsedGuid != Guid.Empty)
            {
                requestedWarehouseId = parsedGuid;
            }
        }

        if (!requestedWarehouseId.HasValue &&
            SelectionKeyExtensions.TryParseLocalPickup(selectedPickupKeyFromOptions, out var keyWhId))
        {
            requestedWarehouseId = keyWhId;
        }

        var eligibleLocations = availablePickupLocations
            .Where(l => l.IsAvailable && l.PickupWarehouseId.HasValue)
            .ToList();

        ShippingOptionInfo? selectedLocation = null;
        if (requestedWarehouseId.HasValue)
        {
            var matched = availablePickupLocations.FirstOrDefault(l => l.PickupWarehouseId == requestedWarehouseId.Value);
            if (matched == null)
            {
                errors.Add("Selected pickup location is no longer available.");
            }
            else if (!matched.IsAvailable)
            {
                var reason = matched.UnavailableReason ?? "Out of stock for one or more items";
                errors.Add($"{matched.Name}: {reason}");
                stockErrors.Add($"{matched.Name}: {reason}");
            }
            else
            {
                selectedLocation = matched;
            }
        }
        else
        {
            selectedLocation = eligibleLocations.FirstOrDefault();
            if (selectedLocation == null)
            {
                var message = availablePickupLocations.Count > 0
                    ? "No pickup locations currently have all items in stock."
                    : "Local pickup is not available for this store.";
                errors.Add(message);
                if (availablePickupLocations.Count > 0)
                {
                    stockErrors.Add(message);
                }
            }
        }

        if (selectedLocation == null || errors.Count > 0)
        {
            return new OrderGroupingResult
            {
                Groups = [],
                AvailablePickupLocations = availablePickupLocations,
                Errors = errors,
                StockErrors = stockErrors,
                SubTotal = context.Basket.SubTotal,
                Tax = context.Basket.Tax,
                Total = context.Basket.Total
            };
        }

        var pickupWarehouseId = selectedLocation.PickupWarehouseId!.Value;
        var group = new OrderGroup
        {
            GroupId = GenerateDeterministicPickupGroupId(pickupWarehouseId),
            GroupName = $"Local Pickup — {selectedLocation.Name}",
            WarehouseId = pickupWarehouseId,
            SelectedShippingOptionId = selectedLocation.SelectionKey,
            AvailableShippingOptions = eligibleLocations,
            LineItems = physicalItems.Select(li => new ShippingLineItem
            {
                LineItemId = li.Id,
                Name = li.Name ?? string.Empty,
                ProductRootName = li.GetProductRootName(),
                SelectedOptions = li.GetSelectedOptions(),
                Sku = li.Sku,
                Quantity = li.Quantity,
                Amount = li.Amount
            }).ToList()
        };

        return new OrderGroupingResult
        {
            Groups = [group],
            AvailablePickupLocations = availablePickupLocations,
            Errors = errors,
            StockErrors = stockErrors,
            SubTotal = context.Basket.SubTotal,
            Tax = context.Basket.Tax,
            Total = context.Basket.Total
        };
    }

    private static Guid GenerateDeterministicPickupGroupId(Guid warehouseId)
    {
        var combinedString = $"pickup|{warehouseId}";
        using var md5 = System.Security.Cryptography.MD5.Create();
        var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(combinedString));
        return new Guid(hash);
    }

    private static string FormatWarehouseAddressSummary(Locality.Models.Address? address)
    {
        if (address == null)
        {
            return string.Empty;
        }

        var parts = new[]
        {
            address.AddressOne,
            address.AddressTwo,
            address.TownCity,
            address.CountyState?.Name ?? address.CountyState?.RegionCode,
            address.PostalCode,
            address.Country ?? address.CountryCode
        }
        .Where(p => !string.IsNullOrWhiteSpace(p))
        .Select(p => p!.Trim());

        return string.Join(", ", parts);
    }

    private void AddLineItemToGroup(
        List<OrderGroup> orderGroups,
        OrderGroupingContext context,
        Product product,
        Guid warehouseId,
        string warehouseName,
        List<ShippingOption> warehouseShippingOptions,
        Guid lineItemId,
        string lineItemName,
        string? lineItemSku,
        string productRootName,
        List<SelectedOption> selectedOptions,
        int quantity,
        decimal amount,
        HashSet<string> enabledProviderKeys,
        IReadOnlyDictionary<string, bool> providerRatesIncludeTax,
        bool isSimpleMode)
    {
        var groupDisplayName = isSimpleMode ? "Shipping" : $"Shipment from {warehouseName}";
        var allowExternalCarrier = product.ProductRoot?.AllowExternalCarrierShipping ?? true;
        // Get allowed shipping options for this product scoped to the selected warehouse
        var productWarehouseOptions = product.ShippingOptions
            .Where(so => so.WarehouseId == Guid.Empty || so.WarehouseId == warehouseId)
            .ToList();
        var baseShippingOptions = productWarehouseOptions.Count > 0
            ? productWarehouseOptions
            : warehouseShippingOptions;

        var allowedShippingOptions = product.GetAllowedShippingOptions(baseShippingOptions).ToList();
        var resolvedAllowedShippingOptions = ResolveShippingOptions(
            allowedShippingOptions,
            context,
            enabledProviderKeys,
            providerRatesIncludeTax);
        var resolvedAllowedShippingOptionIds = resolvedAllowedShippingOptions
            .Select(so => so.ShippingOptionId)
            .OrderBy(id => id)
            .ToList();

        // Check if this line item has a specific shipping selection (from order edit flow)
        // If so, group by that specific shipping option to ensure items with different
        // selected shipping methods end up in different orders
        string? lineItemSelectionKey = null;
        Guid? lineItemShippingOptionId = null;
        if (context.LineItemShippingSelections.TryGetValue(lineItemId, out var selection) &&
            selection.WarehouseId == warehouseId)
        {
            lineItemSelectionKey = selection.SelectionKey;
            // Parse to get the ShippingOptionId if it's a flat-rate selection
            if (SelectionKeyExtensions.TryParse(lineItemSelectionKey, out var optionId, out _, out _) && optionId.HasValue)
            {
                lineItemShippingOptionId = optionId;
            }
        }

        OrderGroup? group;

        if (!string.IsNullOrEmpty(lineItemSelectionKey))
        {
            // Group by warehouse + selected shipping option (for order edit flow)
            group = orderGroups.FirstOrDefault(g =>
                g.WarehouseId == warehouseId &&
                g.SelectedShippingOptionId == lineItemSelectionKey);

            if (group == null)
            {
                // Find the selected shipping option details (only for flat-rate selections)
                var selectedOption = lineItemShippingOptionId.HasValue
                    ? resolvedAllowedShippingOptions.FirstOrDefault(so => so.ShippingOptionId == lineItemShippingOptionId.Value)
                    : null;

                var shippingOptionsForGroup = selectedOption != null
                    ? [selectedOption]
                    : resolvedAllowedShippingOptions;

                var optionIds = shippingOptionsForGroup.Select(so => so.ShippingOptionId).OrderBy(id => id).ToList();
                group = new OrderGroup
                {
                    GroupId = GenerateDeterministicGroupId(warehouseId, optionIds, allowExternalCarrier),
                    GroupName = groupDisplayName,
                    WarehouseId = warehouseId,
                    SelectedShippingOptionId = lineItemSelectionKey,
                    AvailableShippingOptions = shippingOptionsForGroup
                };

                orderGroups.Add(group);
            }
        }
        else
        {
            // Check if there's a selected shipping option for this warehouse that this product supports
            // The frontend sends selections keyed by groupId (not warehouseId), so we need to:
            // 1. Generate the expected groupId for this warehouse's available options + external-carrier eligibility
            // 2. Look up the selection using that groupId
            var expectedGroupId = GenerateDeterministicGroupId(warehouseId, resolvedAllowedShippingOptionIds, allowExternalCarrier);
            var groupSelectionKey = context.SelectedShippingOptions.GetValueOrDefault(expectedGroupId);

            // Fallback: try looking up by WarehouseId (handles key mismatch when GroupId changes between PRE/POST selection)
            if (string.IsNullOrEmpty(groupSelectionKey))
            {
                groupSelectionKey = context.SelectedShippingOptions.GetValueOrDefault(warehouseId);
            }

            // Parse the selection key to check if product supports it
            Guid? selectedOptionId = null;
            if (!string.IsNullOrEmpty(groupSelectionKey) &&
                SelectionKeyExtensions.TryParse(groupSelectionKey, out var optionId, out _, out _))
            {
                selectedOptionId = optionId;
            }

            var productSupportsSelected = !string.IsNullOrEmpty(groupSelectionKey) &&
                (selectedOptionId.HasValue
                    ? resolvedAllowedShippingOptions.Any(so => so.ShippingOptionId == selectedOptionId.Value) // Flat-rate: check available options for destination
                    : SelectionKeyExtensions.IsDynamicProvider(groupSelectionKey) &&
                      allowExternalCarrier); // Dynamic: only supported if product allows external carriers

            if (productSupportsSelected)
            {
                // Selection exists: Group by warehouse + GroupId (same options & external-carrier capability)
                group = orderGroups.FirstOrDefault(g =>
                    g.WarehouseId == warehouseId &&
                    g.GroupId == expectedGroupId);

                if (group == null)
                {
                    group = new OrderGroup
                    {
                        GroupId = expectedGroupId,
                        GroupName = groupDisplayName,
                        WarehouseId = warehouseId,
                        SelectedShippingOptionId = groupSelectionKey,
                        AvailableShippingOptions = resolvedAllowedShippingOptions
                    };
                    orderGroups.Add(group);
                }
                else if (string.IsNullOrEmpty(group.SelectedShippingOptionId))
                {
                    // Group exists but doesn't have selection marked yet - update it
                    group.SelectedShippingOptionId = groupSelectionKey;
                }
            }
            else
            {
                // PRE-SELECTION: Group by warehouse + GroupId (same options & external-carrier capability)
                group = orderGroups.FirstOrDefault(g =>
                    g.WarehouseId == warehouseId &&
                    g.GroupId == expectedGroupId &&
                    string.IsNullOrEmpty(g.SelectedShippingOptionId));

                if (group == null)
                {
                    group = new OrderGroup
                    {
                        GroupId = expectedGroupId,
                        GroupName = groupDisplayName,
                        WarehouseId = warehouseId,
                        AvailableShippingOptions = resolvedAllowedShippingOptions
                    };
                    orderGroups.Add(group);
                }
            }
        }

        // Add line item to this group
        var shippingLineItem = new ShippingLineItem
        {
            LineItemId = lineItemId,
            Name = lineItemName,
            ProductRootName = productRootName,
            SelectedOptions = selectedOptions,
            Sku = lineItemSku,
            Quantity = quantity,
            Amount = amount
        };

        if (!group.LineItems.Any(li => li.LineItemId == lineItemId && li.Quantity == quantity))
        {
            group.LineItems.Add(shippingLineItem);
        }
    }

    /// <summary>
    /// Generates a deterministic GroupId based on warehouse, available shipping options,
    /// and external-carrier eligibility so mixed products never collide on the same GroupId (H23).
    /// </summary>
    private static Guid GenerateDeterministicGroupId(
        Guid warehouseId,
        List<Guid> shippingOptionIds,
        bool allowExternalCarrier = true)
    {
        var combinedString = allowExternalCarrier
            ? $"{warehouseId}|{string.Join(",", shippingOptionIds)}"
            : $"{warehouseId}|{string.Join(",", shippingOptionIds)}|no-ext";

        using var md5 = System.Security.Cryptography.MD5.Create();
        var hash = md5.ComputeHash(System.Text.Encoding.UTF8.GetBytes(combinedString));
        return new Guid(hash);
    }

    private void ApplyFlatRateWeightPricing(
        List<OrderGroup> orderGroups,
        OrderGroupingContext context,
        string storeCurrencyCode)
    {
        if (orderGroups.Count == 0 || string.IsNullOrWhiteSpace(context.ShippingAddress.CountryCode))
        {
            return;
        }

        var countryCode = context.ShippingAddress.CountryCode!;
        var regionCode = context.ShippingAddress.CountyState?.RegionCode;
        var postalCode = context.ShippingAddress.PostalCode;
        var optionsById = BuildShippingOptionLookup(context);

        foreach (var group in orderGroups)
        {
            if (group.AvailableShippingOptions.Count == 0)
            {
                continue;
            }

            var totalWeightKg = BuildPackagesForGroup(group, context).Sum(p => p.WeightKg);
            var isTaxExemptBasket = context.Basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var exemptVal) &&
                                    bool.TryParse(exemptVal, out var parsedExempt) && parsedExempt;
            decimal groupSubTotal = 0m;
            decimal groupTax = 0m;
            foreach (var li in group.LineItems)
            {
                var lineAmount = li.Amount * li.Quantity;
                groupSubTotal += lineAmount;
                var basketItem = context.Basket.LineItems.FirstOrDefault(b => b.Id == li.LineItemId);
                if (!context.Basket.PricesIncludeTax && !isTaxExemptBasket && basketItem is { IsTaxable: true, TaxRate: > 0m })
                {
                    groupTax += lineAmount * (basketItem.TaxRate / 100m);
                }

                // Include linked add-ons in group subtotal & tax for price-tier evaluation (M8)
                if (basketItem != null)
                {
                    var splitRatio = basketItem.Quantity > 0
                        ? (decimal)li.Quantity / basketItem.Quantity
                        : 1m;
                    foreach (var addon in context.Basket.LineItems.Where(a => a.IsAddonLinkedToParent(basketItem)))
                    {
                        var addonAmount = addon.Amount * addon.Quantity * splitRatio;
                        groupSubTotal += addonAmount;
                        if (!context.Basket.PricesIncludeTax && !isTaxExemptBasket && addon is { IsTaxable: true, TaxRate: > 0m })
                        {
                            groupTax += addonAmount * (addon.TaxRate / 100m);
                        }
                    }
                }
            }
            var groupQuantity = group.LineItems.Sum(li => Math.Max(0, li.Quantity));

            for (var i = group.AvailableShippingOptions.Count - 1; i >= 0; i--)
            {
                var optionInfo = group.AvailableShippingOptions[i];
                if (!string.Equals(optionInfo.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (optionInfo.ShippingOptionId == Guid.Empty ||
                    !optionsById.TryGetValue(optionInfo.ShippingOptionId, out var shippingOption))
                {
                    continue;
                }

                var hasOrderTiers = shippingOption.PriceTiers.Count > 0 || shippingOption.QuantityTiers.Count > 0;
                var resolved = hasOrderTiers
                    ? shippingCostResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
                    {
                        ShippingOption = shippingOption,
                        CountryCode = countryCode,
                        RegionCode = regionCode,
                        WeightKg = totalWeightKg,
                        PostalCode = postalCode,
                        OrderSubTotal = groupSubTotal,
                        OrderTax = groupTax,
                        ItemQuantity = groupQuantity,
                        // Group subtotal/tax are store-currency amounts (Basket.Currency is only the shopper's
                        // display currency), so percentage tiers must round with the store currency's decimals.
                        CurrencyCode = storeCurrencyCode
                    })
                    : shippingCostResolver.GetTotalShippingCost(
                        shippingOption,
                        countryCode,
                        regionCode,
                        totalWeightKg,
                        postalCode);

                if (resolved.HasValue)
                {
                    optionInfo.Cost = Math.Max(0m, resolved.Value);
                }
                else
                {
                    group.AvailableShippingOptions.RemoveAt(i);
                }
            }

            if (!string.IsNullOrEmpty(group.SelectedShippingOptionId) &&
                !SelectionKeyExtensions.IsDynamicProvider(group.SelectedShippingOptionId) &&
                !group.AvailableShippingOptions.Any(o => o.SelectionKey == group.SelectedShippingOptionId))
            {
                group.SelectedShippingOptionId = null;
            }
        }
    }

    private async Task ApplyFlatRateWarehouseConfigAsync(
        List<OrderGroup> orderGroups,
        string storeCurrencyCode,
        Dictionary<Guid, List<WarehouseProviderConfig>> warehouseConfigsByWarehouse,
        CancellationToken cancellationToken)
    {
        var warehouseIds = orderGroups
            .Where(g => g.WarehouseId.HasValue)
            .Select(g => g.WarehouseId!.Value)
            .Distinct()
            .ToList();

        if (warehouseIds.Count == 0)
        {
            return;
        }

        var flatRateConfigsByWarehouse = new Dictionary<Guid, WarehouseProviderConfig>();
        foreach (var warehouseId in warehouseIds)
        {
            var configs = await GetOrLoadWarehouseConfigsAsync(warehouseId, warehouseConfigsByWarehouse, cancellationToken);
            var flatRateConfig = configs.FirstOrDefault(c =>
                string.Equals(c.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase));
            if (flatRateConfig != null)
            {
                flatRateConfigsByWarehouse[warehouseId] = flatRateConfig;
            }
        }

        if (flatRateConfigsByWarehouse.Count == 0)
        {
            return;
        }

        foreach (var group in orderGroups)
        {
            if (!group.WarehouseId.HasValue ||
                !flatRateConfigsByWarehouse.TryGetValue(group.WarehouseId.Value, out var config))
            {
                continue;
            }

            if (!config.IsEnabled)
            {
                group.AvailableShippingOptions.RemoveAll(o =>
                    string.Equals(o.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                for (var i = group.AvailableShippingOptions.Count - 1; i >= 0; i--)
                {
                    var option = group.AvailableShippingOptions[i];
                    if (!string.Equals(option.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    var serviceCode = $"flat-{option.ShippingOptionId}";
                    if (config.IsServiceExcluded(serviceCode))
                    {
                        group.AvailableShippingOptions.RemoveAt(i);
                        continue;
                    }

                    var markup = config.GetMarkupForService(serviceCode);
                    if (markup != 0m)
                    {
                        var markedUpCost = Math.Max(0m, option.Cost * (1m + (markup / 100m)));
                        option.Cost = _currencyService != null
                            ? _currencyService.Round(markedUpCost, storeCurrencyCode)
                            : Math.Round(markedUpCost, 2, MidpointRounding.AwayFromZero);
                    }
                }
            }

            if (!string.IsNullOrEmpty(group.SelectedShippingOptionId) &&
                !SelectionKeyExtensions.IsDynamicProvider(group.SelectedShippingOptionId) &&
                !group.AvailableShippingOptions.Any(o => o.SelectionKey == group.SelectedShippingOptionId))
            {
                group.SelectedShippingOptionId = null;
            }
        }
    }

    /// <summary>
    /// Populates dynamic provider rates (FedEx, UPS, etc.) for each order group.
    /// This is the key integration between ShippingQuoteService and order grouping.
    /// Groups are fetched sequentially because Umbraco's EFCoreScope uses AsyncLocal
    /// ambient state that does not support concurrent access.
    /// </summary>
    private async Task PopulateDynamicProviderRatesAsync(
        List<OrderGroup> orderGroups,
        OrderGroupingContext context,
        string storeCurrencyCode,
        Dictionary<Guid, List<WarehouseProviderConfig>> warehouseConfigsByWarehouse,
        CancellationToken cancellationToken)
    {
        foreach (var group in orderGroups.Where(g => g.WarehouseId.HasValue))
        {
            await FetchDynamicRatesForGroupAsync(group, context, storeCurrencyCode, warehouseConfigsByWarehouse, cancellationToken);

            // Clear stale/unavailable SelectedShippingOptionId (including dynamic keys whose live rates vanished) (H23)
            if (!string.IsNullOrEmpty(group.SelectedShippingOptionId) &&
                !group.AvailableShippingOptions.Any(o =>
                    string.Equals(o.SelectionKey, group.SelectedShippingOptionId, StringComparison.OrdinalIgnoreCase)))
            {
                group.SelectedShippingOptionId = null;
            }
        }
    }

    /// <summary>
    /// Fetches dynamic carrier rates for a single order group's warehouse.
    /// Each group owns its own AvailableShippingOptions list, so concurrent execution is safe.
    /// </summary>
    private async Task FetchDynamicRatesForGroupAsync(
        OrderGroup group,
        OrderGroupingContext context,
        string storeCurrencyCode,
        Dictionary<Guid, List<WarehouseProviderConfig>> warehouseConfigsByWarehouse,
        CancellationToken cancellationToken)
    {
        // Check if all products in this group allow external carrier shipping
        var allAllowCarrier = group.LineItems.All(li =>
        {
            if (li.LineItemId == Guid.Empty)
            {
                return true;
            }

            // Find the basket line item to get ProductId
            var basketItem = context.Basket.LineItems
                .FirstOrDefault(b => b.Id == li.LineItemId);

            if (basketItem?.ProductId == null)
            {
                return true;
            }

            if (!context.Products.TryGetValue(basketItem.ProductId.Value, out var product))
            {
                return true; // Allow if product not found (shouldn't happen)
            }

            return product.ProductRoot?.AllowExternalCarrierShipping ?? true;
        });

        if (!allAllowCarrier)
        {
            return; // Skip dynamic rates for this group
        }

        var warehouseId = group.WarehouseId!.Value;

        // Get warehouse from context
        if (!context.Warehouses.TryGetValue(warehouseId, out var warehouse))
        {
            logger.LogWarning(
                "Warehouse {WarehouseId} not found in context for group {GroupId}",
                warehouseId, group.GroupId);
            return;
        }

        // Fetch per-warehouse provider configs for days override
        var warehouseConfigs = await GetOrLoadWarehouseConfigsAsync(warehouseId, warehouseConfigsByWarehouse, cancellationToken);
        var configByProvider = warehouseConfigs.ToDictionary(c => c.ProviderKey, StringComparer.OrdinalIgnoreCase);

        // Build packages from line items in this group
        var packages = BuildPackagesForGroup(group, context, cancellationToken);
        if (packages.Count == 0)
        {
            return;
        }

        try
        {
            // Compute group subtotal for carrier declared/customs value on international lanes
            var groupSubtotal = group.LineItems.Sum(li => li.Amount * li.Quantity);

            // Fetch quotes from dynamic providers (FedEx, UPS, etc.)
            var quotes = await shippingQuoteService.GetQuotesForWarehouseAsync(
                new GetWarehouseQuotesParameters
                {
                    WarehouseId = warehouseId,
                    WarehouseAddress = warehouse.Address,
                    Packages = packages,
                    DestinationCountry = context.ShippingAddress.CountryCode!,
                    DestinationState = context.ShippingAddress.CountyState?.RegionCode,
                    DestinationPostal = context.ShippingAddress.PostalCode,
                    DestinationCity = context.ShippingAddress.TownCity,
                    DestinationAddress = context.ShippingAddress,
                    Currency = storeCurrencyCode,
                    ItemsSubtotal = groupSubtotal
                },
                cancellationToken);

            // Convert quotes to ShippingOptionInfo and add to group
            foreach (var quote in quotes)
            {
                // Only process live-rate providers (skip flat-rate which is already handled)
                if (quote.Metadata?.ConfigCapabilities?.UsesLiveRates != true)
                {
                    continue;
                }

                foreach (var serviceLevel in quote.ServiceLevels)
                {
                    // Check if this service already exists (from a ShippingOption record)
                    var existing = group.AvailableShippingOptions.FirstOrDefault(o =>
                        o.ProviderKey == quote.ProviderKey && o.ServiceCode == serviceLevel.ServiceCode);

                    if (existing != null)
                    {
                        // Update the cost from the live rate
                        existing.Cost = serviceLevel.TotalCost;
                        existing.EstimatedDeliveryDate = serviceLevel.EstimatedDeliveryDate;
                        existing.IsFallbackRate = quote.IsFallbackRate;
                        existing.FallbackReason = quote.FallbackReason;
                        existing.RatesIncludeTax = quote.Metadata?.RatesIncludeTax == true;

                        // Update transit days from carrier API if not already set
                        // (enables InferServiceCategory for fulfilment routing)
                        if (existing.DaysFrom <= 0 && serviceLevel.TransitTime.HasValue)
                        {
                            var providerConfig = configByProvider.GetValueOrDefault(quote.ProviderKey);
                            existing.DaysFrom = providerConfig?.DefaultDaysFromOverride
                                ?? (int)Math.Ceiling(serviceLevel.TransitTime.Value.TotalDays);
                            existing.DaysTo = providerConfig?.DefaultDaysToOverride
                                ?? (int)Math.Ceiling(serviceLevel.TransitTime.Value.TotalDays) + 1;
                            existing.IsNextDay = existing.DaysFrom <= 1 && existing.DaysFrom > 0;
                        }
                    }
                    else
                    {
                        // Apply warehouse config days override if configured
                        var providerConfig = configByProvider.GetValueOrDefault(quote.ProviderKey);
                        var daysFrom = providerConfig?.DefaultDaysFromOverride
                            ?? (serviceLevel.TransitTime.HasValue
                                ? (int)Math.Ceiling(serviceLevel.TransitTime.Value.TotalDays)
                                : 0);
                        var daysTo = providerConfig?.DefaultDaysToOverride
                            ?? (serviceLevel.TransitTime.HasValue
                                ? (int)Math.Ceiling(serviceLevel.TransitTime.Value.TotalDays) + 1
                                : 0);

                        // Add as a new dynamic option
                        var dynamicOption = new ShippingOptionInfo
                        {
                            ShippingOptionId = Guid.Empty, // No ShippingOption record
                            Name = serviceLevel.ServiceName,
                            ServiceCode = serviceLevel.ServiceCode,
                            ServiceName = serviceLevel.ServiceName,
                            Cost = serviceLevel.TotalCost,
                            ProviderKey = quote.ProviderKey,
                            EstimatedDeliveryDate = serviceLevel.EstimatedDeliveryDate,
                            IsFallbackRate = quote.IsFallbackRate,
                            FallbackReason = quote.FallbackReason,
                            DaysFrom = daysFrom,
                            DaysTo = daysTo,
                            IsNextDay = daysFrom <= 1 && daysFrom > 0,
                            RatesIncludeTax = quote.Metadata?.RatesIncludeTax == true
                        };
                        group.AvailableShippingOptions.Add(dynamicOption);
                    }
                }
            }

            // Log any errors from providers
            foreach (var quote in quotes.Where(q => q.Errors.Count > 0))
            {
                logger.LogWarning(
                    "Shipping provider {ProviderKey} returned errors for warehouse {WarehouseId}: {Errors}",
                    quote.ProviderKey, warehouseId, string.Join("; ", quote.Errors));
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "Failed to fetch dynamic provider rates for warehouse {WarehouseId} in group {GroupId}",
                warehouseId, group.GroupId);
        }
    }

    /// <summary>
    /// Builds ShipmentPackage objects from line items in a group for carrier API calls.
    /// </summary>
    private List<ShipmentPackage> BuildPackagesForGroup(
        OrderGroup group,
        OrderGroupingContext context,
        CancellationToken cancellationToken = default)
    {
        var packages = new List<ShipmentPackage>();

        foreach (var lineItem in group.LineItems)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // Find the product for this line item
            var basketLineItem = context.Basket.LineItems.FirstOrDefault(li => li.Id == lineItem.LineItemId);
            if (basketLineItem?.ProductId == null)
            {
                continue;
            }

            if (!context.Products.TryGetValue(basketLineItem.ProductId.Value, out var product))
            {
                continue;
            }

            // Get package configurations (variant override or root default)
            var productPackages = GetEffectivePackages(product);

            var dependentAddons = context.Basket.LineItems
                .Where(li => li.IsAddonLinkedToParent(basketLineItem))
                .ToList();
            var addonWeightPerUnit = dependentAddons
                .Select(addon => GetDecimalFromExtendedData(addon.ExtendedData, Constants.ExtendedDataKeys.WeightKg))
                .Where(weight => weight > 0m)
                .Sum();
            var quantity = Math.Max(lineItem.Quantity, 1);

            // Merge add-on weight into the first package per unit so carriers receive real package counts.
            AddPackagesForLineItem(packages, productPackages, quantity, addonWeightPerUnit, cancellationToken);
        }

        return packages;
    }

    internal static void AddPackagesForLineItem(
        List<ShipmentPackage> packages,
        List<ProductPackage> productPackages,
        int quantity,
        decimal addonWeightPerUnit,
        CancellationToken cancellationToken = default)
    {
        ShippingQuoteService.AddPackagesForLineItem(
            packages,
            productPackages,
            quantity,
            addonWeightPerUnit,
            cancellationToken);
    }

    /// <summary>
    /// Gets the effective package configurations for a product.
    /// Returns variant's packages if defined, otherwise falls back to root's default packages.
    /// </summary>
    private static List<ProductPackage> GetEffectivePackages(Product product)
    {
        // Use variant packages if defined, otherwise inherit from root
        if (product.PackageConfigurations.Count > 0)
        {
            return product.PackageConfigurations;
        }

        return product.ProductRoot?.DefaultPackageConfigurations ?? [];
    }

    private static Dictionary<Guid, ShippingOption> BuildShippingOptionLookup(OrderGroupingContext context)
    {
        return context.Products.Values
            .SelectMany(product => product.GetAllowedShippingOptions())
            .Concat(context.Warehouses.Values.SelectMany(warehouse => warehouse.ShippingOptions))
            .Where(option => option.Id != Guid.Empty)
            .GroupBy(option => option.Id)
            .ToDictionary(group => group.Key, group => group.First());
    }

    private static decimal GetDecimalFromExtendedData(Dictionary<string, object> extendedData, string key)
    {
        if (!extendedData.TryGetValue(key, out var value))
        {
            return 0m;
        }

        try
        {
            return Convert.ToDecimal(value.UnwrapJsonElement(), CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0m;
        }
    }

    private static void RecordConsumedStock(
        Dictionary<(Guid ProductId, Guid WarehouseId), int> consumedStock,
        Guid productId,
        Guid warehouseId,
        int quantity)
    {
        if (quantity <= 0)
        {
            return;
        }

        var key = (productId, warehouseId);
        consumedStock[key] = consumedStock.GetValueOrDefault(key) + quantity;
    }

    private async Task<Dictionary<Guid, List<WarehouseProviderConfig>>> LoadWarehouseProviderConfigsAsync(
        IReadOnlyCollection<Guid> warehouseIds,
        OrderGroupingContext context,
        CancellationToken cancellationToken)
    {
        var configsByWarehouse = new Dictionary<Guid, List<WarehouseProviderConfig>>();
        foreach (var warehouseId in warehouseIds)
        {
            if (context.Warehouses.TryGetValue(warehouseId, out var warehouse) &&
                warehouse.ProviderConfigs is { Count: > 0 })
            {
                configsByWarehouse[warehouseId] = warehouse.ProviderConfigs.ToList();
                continue;
            }

            var configs = await warehouseProviderConfigService.GetByWarehouseAsync(warehouseId, cancellationToken);
            configsByWarehouse[warehouseId] = configs?.ToList() ?? [];
        }

        return configsByWarehouse;
    }

    private async Task<List<WarehouseProviderConfig>> GetOrLoadWarehouseConfigsAsync(
        Guid warehouseId,
        Dictionary<Guid, List<WarehouseProviderConfig>> cache,
        CancellationToken cancellationToken)
    {
        if (cache.TryGetValue(warehouseId, out var existing))
        {
            return existing;
        }

        var loaded = (await warehouseProviderConfigService.GetByWarehouseAsync(warehouseId, cancellationToken))?.ToList() ?? [];
        cache[warehouseId] = loaded;
        return loaded;
    }

    /// <summary>
    /// Determines whether a warehouse can ship the specified product to the destination address
    /// via at least one eligible flat-rate shipping option (after exclusions, postcode rules, and
    /// warehouse flat-rate config) or an enabled live-rate dynamic carrier.
    /// </summary>
    private bool CanWarehouseShipProductToDestination(
        Product product,
        Warehouse warehouse,
        OrderGroupingContext context,
        HashSet<string> enabledProviderKeys,
        HashSet<string> enabledLiveRateProviderKeys,
        Dictionary<Guid, List<WarehouseProviderConfig>> warehouseConfigsByWarehouse,
        bool hasPackagesForCarrier)
    {
        warehouseConfigsByWarehouse.TryGetValue(warehouse.Id, out var warehouseConfigs);
        warehouseConfigs ??= [];

        var flatRateConfig = warehouseConfigs.FirstOrDefault(c =>
            string.Equals(c.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase));

        // 1. Check flat-rate / non-live shipping options if flat-rate is not disabled for this warehouse
        if (flatRateConfig == null || flatRateConfig.IsEnabled)
        {
            var productWarehouseOptions = product.ShippingOptions
                .Where(so => so.WarehouseId == Guid.Empty || so.WarehouseId == warehouse.Id)
                .ToList();
            var baseShippingOptions = productWarehouseOptions.Count > 0
                ? productWarehouseOptions
                : warehouse.ShippingOptions.ToList();

            var allowedShippingOptions = product.GetAllowedShippingOptions(baseShippingOptions).ToList();
            var resolvedOptions = ResolveShippingOptions(allowedShippingOptions, context, enabledProviderKeys);

            if (flatRateConfig != null)
            {
                resolvedOptions = resolvedOptions
                    .Where(o =>
                        !string.Equals(o.ProviderKey, "flat-rate", StringComparison.OrdinalIgnoreCase) ||
                        !flatRateConfig.IsServiceExcluded($"flat-{o.ShippingOptionId}"))
                    .ToList();
            }

            if (resolvedOptions.Count > 0)
            {
                return true;
            }
        }

        // 2. Check dynamic live-rate carriers (FedEx, UPS, etc.) if product allows external carriers and has packages
        if ((product.ProductRoot?.AllowExternalCarrierShipping ?? true) &&
            hasPackagesForCarrier &&
            enabledLiveRateProviderKeys.Count > 0)
        {
            foreach (var providerKey in enabledLiveRateProviderKeys)
            {
                var providerConfig = warehouseConfigs.FirstOrDefault(c =>
                    string.Equals(c.ProviderKey, providerKey, StringComparison.OrdinalIgnoreCase));
                // Matches ShippingQuoteService behavior: absent WarehouseProviderConfig defaults to enabled
                if (providerConfig == null || providerConfig.IsEnabled)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Resolves shipping options to ShippingOptionInfo, filtering out options
    /// that have no cost configured for the destination country/region or whose provider is not enabled.
    /// </summary>
    private async Task RecordConsumedStockForProductAsync(
        Dictionary<(Guid ProductId, Guid WarehouseId), int> consumedStock,
        Product product,
        Guid warehouseId,
        int quantity,
        CancellationToken cancellationToken)
    {
        if (product.IsBundle &&
            product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null)
        {
            var exploded = await productBundleService.ExplodeBundleAsync(product.Id, quantity, cancellationToken);
            if (exploded.Count > 0)
            {
                foreach (var comp in exploded)
                {
                    RecordConsumedStock(consumedStock, comp.ComponentProductId, warehouseId, comp.TotalQuantity);
                }

                return;
            }
        }

        RecordConsumedStock(consumedStock, product.Id, warehouseId, quantity);
    }

    private List<ShippingOptionInfo> ResolveShippingOptions(
        IEnumerable<ShippingOption> shippingOptions,
        OrderGroupingContext context,
        HashSet<string> enabledProviderKeys,
        IReadOnlyDictionary<string, bool>? providerRatesIncludeTax = null)
    {
        var countryCode = context.ShippingAddress.CountryCode!;
        var regionCode = context.ShippingAddress.CountyState?.RegionCode;
        var postalCode = context.ShippingAddress.PostalCode;
        var utcNow = DateTime.UtcNow;

        var eligibleOptions = shippingOptionEligibilityService.GetEligibleOptions(
            shippingOptions,
            countryCode,
            regionCode,
            enabledProviderKeys,
            postalCode: postalCode);

        return eligibleOptions
            .Where(x => x.Cost.HasValue)
            .Select(x =>
            {
                var info = new ShippingOptionInfo
                {
                    ShippingOptionId = x.Option.Id,
                    Name = x.Option.Name ?? string.Empty,
                    DaysFrom = x.Option.DaysFrom,
                    DaysTo = x.Option.DaysTo,
                    IsNextDay = x.Option.IsNextDay,
                    Cost = x.Cost!.Value,
                    ProviderKey = x.Option.ProviderKey,
                    AllowsDeliveryDateSelection = x.Option.AllowsDeliveryDateSelection,
                    MinDeliveryDays = x.Option.MinDeliveryDays,
                    MaxDeliveryDays = x.Option.MaxDeliveryDays,
                    NextDayCutOffTime = x.Option.NextDayCutOffTime,
                    AllowedDaysOfWeek = x.Option.AllowedDaysOfWeek,
                    IsDeliveryDateGuaranteed = x.Option.IsDeliveryDateGuaranteed,
                    RatesIncludeTax = providerRatesIncludeTax != null &&
                                      providerRatesIncludeTax.TryGetValue(x.Option.ProviderKey, out var incTax) &&
                                      incTax
                };

                if (info.AllowsDeliveryDateSelection)
                {
                    var (minDate, maxDate) = ShippingOptionInfo.ComputeDeliveryDateBoundsUtc(info, utcNow);
                    info.MinDeliveryDate = minDate;
                    info.MaxDeliveryDate = maxDate;
                }

                return info;
            })
            .ToList();
    }
}
