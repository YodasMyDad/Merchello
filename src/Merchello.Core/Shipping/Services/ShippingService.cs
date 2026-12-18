using System.Globalization;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Checkout.Strategies.Models;
using Merchello.Core.Data;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.OrderGrouping;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Dtos;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Warehouses.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Shipping.Services;

public class ShippingService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IOrderGroupingStrategyResolver strategyResolver,
    IMerchelloNotificationPublisher notificationPublisher,
    IShippingOptionEligibilityService shippingOptionEligibilityService,
    IShippingProviderManager providerManager,
    IOptions<MerchelloSettings> settings,
    ILogger<ShippingService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IShippingCostResolver? shippingCostResolver = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null,
    IWarehouseProviderConfigService? warehouseProviderConfigService = null) : IShippingService
{
    private readonly MerchelloSettings _settings = settings.Value;
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly IShippingCostResolver _shippingCostResolver = shippingCostResolver ?? new ShippingCostResolver();

    private Task<HashSet<Guid>?> GetActiveStoreAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

    /// <summary>
    /// Calculates the aggregate stock status based on available stock, track stock setting, and threshold.
    /// </summary>
    private static StockStatus CalculateAggregateStockStatus(
        int totalAvailableStock,
        bool hasAnyTrackingWarehouse,
        bool hasAnyUntrackedWarehouse,
        int lowStockThreshold)
    {
        if (hasAnyUntrackedWarehouse)
        {
            return hasAnyTrackingWarehouse ? StockStatus.InStock : StockStatus.Untracked;
        }

        if (!hasAnyTrackingWarehouse)
        {
            return StockStatus.OutOfStock;
        }

        if (totalAvailableStock <= 0)
        {
            return StockStatus.OutOfStock;
        }

        if (totalAvailableStock <= lowStockThreshold)
        {
            return StockStatus.LowStock;
        }

        return StockStatus.InStock;
    }

    /// <summary>
    /// Calculates warehouse stock information for a product.
    /// When a destination country/region is provided, only warehouses capable of serving
    /// that destination contribute to available stock and fulfillment eligibility.
    /// </summary>
    /// <param name="product">The product with loaded warehouse associations</param>
    /// <param name="destinationCountryCode">Optional destination country for region serviceability check</param>
    /// <param name="destinationStateCode">Optional destination state for region serviceability check</param>
    /// <returns>Stock calculation result with fulfilling warehouse if found</returns>
    private static WarehouseStockResult CalculateWarehouseStock(
        Products.Models.Product product,
        string? destinationCountryCode = null,
        string? destinationStateCode = null,
        HashSet<Guid>? allowedWarehouseIds = null,
        Dictionary<Guid, (bool TrackStock, int AvailableStock)>? explodedBundleWarehouseStock = null)
    {
        // Get warehouse stock info for this product (or derived component floor stock for ExplodeComponents bundles)
        var warehouseStock = explodedBundleWarehouseStock != null
            ? explodedBundleWarehouseStock
                .Where(kvp => allowedWarehouseIds == null || allowedWarehouseIds.Contains(kvp.Key))
                .ToDictionary(
                    kvp => kvp.Key,
                    kvp => new
                    {
                        Stock = kvp.Value.AvailableStock,
                        ReservedStock = 0,
                        kvp.Value.TrackStock,
                        kvp.Value.AvailableStock
                    })
            : product.ProductWarehouses?
                .Where(pw => pw.Warehouse != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(pw.WarehouseId)))
                .ToDictionary(
                    pw => pw.WarehouseId,
                    pw => new
                    {
                        pw.Stock,
                        pw.ReservedStock,
                        pw.TrackStock,
                        AvailableStock = pw.Stock - pw.ReservedStock
                    }) ?? [];

        // Get warehouses from ProductRoot in priority order
        var productRootWarehouses = product.ProductRoot?.ProductRootWarehouses?
            .OrderBy(prw => prw.PriorityOrder)
            .Where(prw => prw.Warehouse != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(prw.WarehouseId)))
            .ToList() ?? [];

        // Calculate total available stock across destination-eligible warehouses
        var totalAvailableStock = 0;
        var hasAnyStock = false;
        var hasAnyTrackingWarehouse = false;
        var hasAnyUntrackedWarehouse = false;
        FulfillmentWarehouseDto? fulfillingWarehouse = null;
        var checkDestination = !string.IsNullOrEmpty(destinationCountryCode);
        var anyWarehouseCanServeDestination = !checkDestination;

        foreach (var prw in productRootWarehouses)
        {
            var warehouse = prw.Warehouse!;

            // Filter by destination region BEFORE accumulating stock so stock in warehouses
            // that cannot ship to the destination is never counted as available for that destination.
            if (checkDestination && !warehouse.CanServeRegion(destinationCountryCode!, destinationStateCode))
            {
                continue;
            }

            anyWarehouseCanServeDestination = true;

            // Get stock info for this warehouse
            var stockInfo = warehouseStock.GetValueOrDefault(warehouse.Id);
            if (stockInfo == null)
            {
                // No ProductWarehouse row means this variant is not stocked at this warehouse.
                // Treat as unavailable to stay consistent with WarehouseService selection logic.
                continue;
            }

            var trackStock = stockInfo.TrackStock;
            var availableStock = stockInfo.AvailableStock;

            // Accumulate total available stock from destination-eligible warehouses
            if (trackStock)
            {
                hasAnyTrackingWarehouse = true;
                totalAvailableStock += Math.Max(0, availableStock);
                if (availableStock > 0)
                {
                    hasAnyStock = true;
                }
            }
            else
            {
                // Non-tracked stock is always available
                hasAnyUntrackedWarehouse = true;
                hasAnyStock = true;
            }

            // Skip if we already found a fulfilling warehouse
            if (fulfillingWarehouse != null)
            {
                continue;
            }

            // Check stock availability (if tracking)
            if (trackStock && availableStock <= 0)
            {
                continue;
            }

            // This warehouse can fulfill the order
            fulfillingWarehouse = new FulfillmentWarehouseDto
            {
                Id = warehouse.Id,
                Name = warehouse.Name ?? string.Empty,
                AvailableStock = trackStock ? availableStock : int.MaxValue
            };
        }

        return new WarehouseStockResult(
            totalAvailableStock,
            hasAnyStock,
            hasAnyTrackingWarehouse,
            fulfillingWarehouse,
            hasAnyUntrackedWarehouse,
            anyWarehouseCanServeDestination);
    }

    private async Task<(Products.Models.Product? Product, WarehouseStockResult StockResult, StockStatus AggregateStockStatus)>
        GetProductStockContextAsync(
            Guid productId,
            string? destinationCountryCode,
            string? destinationStateCode,
            CancellationToken cancellationToken)
    {
        Products.Models.Product? product;
        Dictionary<Guid, (bool TrackStock, int AvailableStock)>? explodedBundleWarehouseStock = null;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (product, explodedBundleWarehouseStock) = await scope.ExecuteWithContextAsync(async db =>
            {
                var found = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses.OrderBy(prw => prw.PriorityOrder))
                            .ThenInclude(prw => prw.Warehouse)
                    .Include(p => p.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

                if (found is not { IsBundle: true, BundleFulfilmentMode: BundleFulfilmentMode.ExplodeComponents })
                {
                    return (found, (Dictionary<Guid, (bool TrackStock, int AvailableStock)>?)null);
                }

                var leafComponents = await InventoryService.ResolveExplodedBundleComponentsInDbAsync(db, productId, cancellationToken);
                if (leafComponents.Count == 0)
                {
                    return (found, (Dictionary<Guid, (bool TrackStock, int AvailableStock)>?)null);
                }

                var warehouseIds = found.ProductRoot?.ProductRootWarehouses?
                    .Select(prw => prw.WarehouseId)
                    .Distinct()
                    .ToList() ?? [];
                if (warehouseIds.Count == 0)
                {
                    return (found, new Dictionary<Guid, (bool TrackStock, int AvailableStock)>());
                }

                var compIds = leafComponents.Select(c => c.ComponentProductId).Distinct().ToList();
                var compStockRows = await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => warehouseIds.Contains(pw.WarehouseId) && compIds.Contains(pw.ProductId))
                    .Select(pw => new { pw.WarehouseId, pw.ProductId, pw.TrackStock, Available = pw.Stock - pw.ReservedStock })
                    .ToListAsync(cancellationToken);

                var stockByWhAndComp = compStockRows.ToDictionary(r => (r.WarehouseId, r.ProductId));
                var derived = new Dictionary<Guid, (bool TrackStock, int AvailableStock)>();

                foreach (var whId in warehouseIds)
                {
                    var anyTracked = false;
                    var allAvailable = true;
                    var minBundles = int.MaxValue;

                    foreach (var comp in leafComponents)
                    {
                        var requiredPerBundle = Math.Max(1, comp.Quantity);
                        if (!stockByWhAndComp.TryGetValue((whId, comp.ComponentProductId), out var row))
                        {
                            // Component not stocked at this warehouse -> 0 bundles fulfillable here
                            anyTracked = true;
                            allAvailable = false;
                            minBundles = 0;
                            break;
                        }

                        if (!row.TrackStock)
                        {
                            continue;
                        }

                        anyTracked = true;
                        var availableUnits = Math.Max(0, row.Available);
                        var possibleBundles = availableUnits / requiredPerBundle;
                        if (possibleBundles < minBundles)
                        {
                            minBundles = possibleBundles;
                        }
                    }

                    if (!anyTracked && allAvailable)
                    {
                        derived[whId] = (TrackStock: false, AvailableStock: int.MaxValue);
                    }
                    else
                    {
                        derived[whId] = (TrackStock: true, AvailableStock: minBundles == int.MaxValue ? 0 : minBundles);
                    }
                }

                return (found, derived);
            });

            scope.Complete();
        }

        if (product == null)
        {
            return (null, new WarehouseStockResult(0, false, false, null), StockStatus.OutOfStock);
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        var stockResult = CalculateWarehouseStock(
            product,
            destinationCountryCode,
            destinationStateCode,
            allowedWarehouseIds,
            explodedBundleWarehouseStock);
        var lowStockThreshold = await GetLowStockThresholdAsync(cancellationToken);

        var aggregateStockStatus = CalculateAggregateStockStatus(
            stockResult.TotalAvailableStock,
            stockResult.HasAnyTrackingWarehouse,
            stockResult.HasAnyUntrackedWarehouse,
            lowStockThreshold);

        return (product, stockResult, aggregateStockStatus);
    }

    private static ProductFulfillmentOptionsDto CreateMissingProductFulfillmentOptions()
    {
        var missingStatus = StockStatus.OutOfStock;
        return new ProductFulfillmentOptionsDto
        {
            CanAddToOrder = false,
            BlockedReason = "Product not found",
            AggregateStockStatus = missingStatus,
            AggregateStockStatusLabel = missingStatus.ToLabel(),
            AggregateStockStatusCssClass = missingStatus.ToCssClass()
        };
    }

    private async Task<int> GetLowStockThresholdAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return _settings.LowStockThreshold;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello.LowStockThreshold;
    }

    /// <summary>
    /// Gets shipping options for a basket, grouping products by warehouse and shipping option availability.
    /// Delegates to the configured order grouping strategy for custom grouping logic.
    /// </summary>
    public async Task<ShippingSelectionResult> GetShippingOptionsForBasket(
        GetShippingOptionsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var basket = parameters.Basket;
        var shippingAddress = parameters.ShippingAddress;
        var selectedShippingOptions = parameters.SelectedShippingOptions ?? [];
        var isPickupMode = string.Equals(parameters.FulfillmentMode, "pickup", StringComparison.OrdinalIgnoreCase) ||
            selectedShippingOptions.Values.Any(SelectionKeyExtensions.IsLocalPickup);

        if (!isPickupMode && string.IsNullOrWhiteSpace(shippingAddress.CountryCode))
        {
            logger.LogWarning("Shipping address must have a valid country code");
            return new ShippingSelectionResult
            {
                WarehouseGroups = [],
                Errors = ["Shipping address must have a valid country code"],
                SubTotal = basket.SubTotal,
                Tax = basket.Tax,
                Total = basket.Total
            };
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);

        var productIds = basket.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        var strategy = strategyResolver.GetStrategy();
        var useAllWarehouses = !string.Equals(
            strategy.Metadata.Key,
            "default-warehouse",
            StringComparison.OrdinalIgnoreCase);

        // Load products with necessary relationships for warehouse selection
        Dictionary<Guid, Products.Models.Product> products;
        Dictionary<Guid, Warehouse> warehouses;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (products, warehouses) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loadedProducts = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses.OrderBy(prw => prw.PriorityOrder))
                            .ThenInclude(prw => prw.Warehouse)

                    .Include(p => p.ProductRoot)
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
                    .ToDictionaryAsync(p => p.Id, cancellationToken);

                Dictionary<Guid, Warehouse> loadedWarehouses;
                if (useAllWarehouses)
                {
                    // Custom strategies may rely on full warehouse context.
                    loadedWarehouses = await db.Warehouses
                        .AsNoTracking()
                        .Include(w => w.ShippingOptions)
                        .ToDictionaryAsync(w => w.Id, cancellationToken);
                }
                else
                {
                    // Default strategy needs warehouses referenced by products in the basket plus store-allowed local pickup warehouses.
                    var warehouseIds = loadedProducts.Values
                        .SelectMany(p => p.ProductRoot?.ProductRootWarehouses ?? [])
                        .Select(prw => prw.WarehouseId)
                        .Concat(loadedProducts.Values.SelectMany(p => p.ProductWarehouses ?? []).Select(pw => pw.WarehouseId))
                        .Distinct()
                        .ToList();

                    var warehouseQuery = db.Warehouses
                        .AsNoTracking()
                        .Include(w => w.ShippingOptions)
                        .AsQueryable();

                    if (allowedWarehouseIds != null)
                    {
                        var allowedPickupIds = allowedWarehouseIds;
                        loadedWarehouses = await warehouseQuery
                            .Where(w => warehouseIds.Contains(w.Id) || (w.AllowLocalPickup && allowedPickupIds.Contains(w.Id)))
                            .ToDictionaryAsync(w => w.Id, cancellationToken);
                    }
                    else
                    {
                        loadedWarehouses = await warehouseQuery
                            .Where(w => warehouseIds.Contains(w.Id) || w.AllowLocalPickup)
                            .ToDictionaryAsync(w => w.Id, cancellationToken);
                    }
                }

                return (loadedProducts, loadedWarehouses);
            });
            scope.Complete();
        }

        // Build the grouping context
        var extendedData = new Dictionary<string, object>();
        if (!string.IsNullOrWhiteSpace(parameters.FulfillmentMode))
        {
            extendedData[Constants.Shipping.FulfillmentModeContextKey] = parameters.FulfillmentMode;
        }
        if (parameters.SelectedPickupWarehouseId.HasValue)
        {
            extendedData[Constants.Shipping.SelectedPickupWarehouseIdContextKey] = parameters.SelectedPickupWarehouseId.Value;
        }
        if (allowedWarehouseIds != null)
        {
            extendedData[Constants.Shipping.AllowedWarehouseIdsContextKey] = allowedWarehouseIds;
        }

        var context = new OrderGroupingContext
        {
            Basket = basket,
            BillingAddress = basket.BillingAddress,
            ShippingAddress = shippingAddress,
            CustomerId = basket.CustomerId,
            CustomerEmail = basket.BillingAddress?.Email,
            Products = products,
            Warehouses = warehouses,
            SelectedShippingOptions = selectedShippingOptions,
            ReleasableReservations = parameters.ReleasableReservations,
            ExtendedData = extendedData
        };

        // Get the configured strategy and execute grouping
        logger.LogDebug("Using order grouping strategy: {StrategyKey}", strategy.Metadata.Key);

        var groupingResult = await strategy.GroupItemsAsync(context, cancellationToken);

        if (!groupingResult.Success)
        {
            logger.LogWarning(
                "Order grouping failed for basket {BasketId}: {Errors}",
                basket.Id,
                string.Join("; ", groupingResult.Errors));
        }

        // Apply localized flat-rate shipping option display names for the basket/request culture
        await ApplyShippingOptionTranslationsAsync(groupingResult, basket.Culture, cancellationToken);

        // Publish modifying notification - handlers can modify the result
        var modifyingNotification = new OrderGroupingModifyingNotification(context, groupingResult, strategy.Metadata.Key);
        if (await notificationPublisher.PublishCancelableAsync(modifyingNotification, cancellationToken))
        {
            logger.LogWarning(
                "Order grouping cancelled for basket {BasketId}: {Reason}",
                basket.Id,
                modifyingNotification.CancelReason);

            return new ShippingSelectionResult
            {
                WarehouseGroups = [],
                Errors = [modifyingNotification.CancelReason ?? "Order grouping cancelled"],
                SubTotal = basket.SubTotal,
                Tax = basket.Tax,
                Total = basket.Total
            };
        }

        // Publish completed notification for observation
        await notificationPublisher.PublishAsync(
            new OrderGroupingNotification(context, groupingResult, strategy.Metadata.Key),
            cancellationToken);

        // Map OrderGroup to WarehouseShippingGroup for backward compatibility
        var warehouseGroups = groupingResult.Groups
            .Select(g => new WarehouseShippingGroup
            {
                GroupId = g.GroupId,
                WarehouseId = g.WarehouseId ?? Guid.Empty,
                LineItems = g.LineItems,
                AvailableShippingOptions = g.AvailableShippingOptions,
                SelectedShippingOptionId = g.SelectedShippingOptionId
            })
            .ToList();

        return new ShippingSelectionResult
        {
            WarehouseGroups = warehouseGroups,
            AvailablePickupLocations = groupingResult.AvailablePickupLocations,
            Errors = groupingResult.Errors,
            StockErrors = groupingResult.StockErrors,
            SubTotal = groupingResult.SubTotal,
            Tax = groupingResult.Tax,
            Total = groupingResult.Total
        };
    }

    private async Task ApplyShippingOptionTranslationsAsync(
        OrderGroupingResult groupingResult,
        string? basketCulture,
        CancellationToken cancellationToken)
    {
        var effectiveCulture = !string.IsNullOrWhiteSpace(basketCulture)
            ? basketCulture.Trim()
            : CultureInfo.CurrentUICulture.Name;
        if (string.IsNullOrWhiteSpace(effectiveCulture))
        {
            return;
        }

        var flatRateOptionIds = groupingResult.Groups
            .SelectMany(g => g.AvailableShippingOptions)
            .Where(o => o.ShippingOptionId != Guid.Empty)
            .Select(o => o.ShippingOptionId)
            .Distinct()
            .ToList();

        if (flatRateOptionIds.Count == 0)
        {
            return;
        }

        var neutralCulture = effectiveCulture.Split('-')[0];
        var neutralPrefix = neutralCulture + "-";

        using var scope = efCoreScopeProvider.CreateScope();
        var translations = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingOptionTranslations
                .AsNoTracking()
                .Where(t => flatRateOptionIds.Contains(t.ShippingOptionId) &&
                            (t.Culture == effectiveCulture ||
                             t.Culture == neutralCulture ||
                             t.Culture.StartsWith(neutralPrefix)))
                .ToListAsync(cancellationToken));
        scope.Complete();

        if (translations.Count == 0)
        {
            return;
        }

        var localizedNames = new Dictionary<Guid, string>();
        foreach (var group in translations.GroupBy(t => t.ShippingOptionId))
        {
            var winner = group.FirstOrDefault(t =>
                    string.Equals(t.Culture, effectiveCulture, StringComparison.OrdinalIgnoreCase))
                ?? group.First();
            if (!string.IsNullOrWhiteSpace(winner.Name))
            {
                localizedNames[group.Key] = winner.Name;
            }
        }

        if (localizedNames.Count == 0)
        {
            return;
        }

        foreach (var group in groupingResult.Groups)
        {
            foreach (var option in group.AvailableShippingOptions)
            {
                if (option.ShippingOptionId != Guid.Empty &&
                    localizedNames.TryGetValue(option.ShippingOptionId, out var translatedName))
                {
                    option.Name = translatedName;
                }
            }
        }
    }

    public async Task<OrderShippingSummary> GetShippingSummaryForReview(
        Basket basket,
        Address shippingAddress,
        Dictionary<Guid, string> selectedShippingOptions,
        CancellationToken cancellationToken = default)
    {
        // Get warehouse assignments using the same logic as GetShippingOptionsForBasket
        var shippingResult = await GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = shippingAddress,
            SelectedShippingOptions = selectedShippingOptions
        }, cancellationToken);

        // Parse SelectionKeys to extract flat-rate ShippingOptionIds
        var shippingOptionIds = new List<Guid>();
        foreach (var selKey in selectedShippingOptions.Values)
        {
            if (Extensions.SelectionKeyExtensions.TryParse(selKey, out var optionId, out _, out _) && optionId.HasValue)
            {
                shippingOptionIds.Add(optionId.Value);
            }
        }

        // Load flat-rate shipping options and product package weights from database for fallback tier calculation
        Dictionary<Guid, ShippingOption> shippingOptions = [];
        Dictionary<Guid, Products.Models.Product> productsById = [];
        var basketProductIds = basket.LineItems
            .Where(li => li.ProductId.HasValue)
            .Select(li => li.ProductId!.Value)
            .Distinct()
            .ToList();

        if (shippingOptionIds.Count > 0 || basketProductIds.Count > 0)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            (shippingOptions, productsById) = await scope.ExecuteWithContextAsync(async db =>
            {
                var loadedOptions = shippingOptionIds.Count > 0
                    ? await db.ShippingOptions
                        .AsNoTracking()
                        .Where(so => shippingOptionIds.Contains(so.Id))
                        .ToDictionaryAsync(so => so.Id, cancellationToken)
                    : [];

                var loadedProducts = basketProductIds.Count > 0
                    ? await db.Products
                        .AsNoTracking()
                        .Include(p => p.ProductRoot)
                        .Include(p => p.AllowedShippingOptions)
                        .Include(p => p.ExcludedShippingOptions)
                        .AsSplitQuery()
                        .Where(p => basketProductIds.Contains(p.Id))
                        .ToDictionaryAsync(p => p.Id, cancellationToken)
                    : [];

                return (loadedOptions, loadedProducts);
            });
            scope.Complete();
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        var storeCurrencyCode = _storeSettingsService != null
            ? (await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken)).Merchello.StoreCurrencyCode
            : _settings.StoreCurrencyCode;
        var flatRateWarehouseConfigs = warehouseProviderConfigService != null
            ? (await warehouseProviderConfigService.GetByProviderAsync("flat-rate", cancellationToken) ?? [])
                .ToDictionary(c => c.WarehouseId)
            : [];

        var basketLineItemsById = basket.LineItems.ToDictionary(li => li.Id);

        List<ShipmentSummary> shipmentSummaries = [];

        foreach (var warehouseGroup in shippingResult.WarehouseGroups)
        {
            // Try to get selection by GroupId first, then fall back to WarehouseId for backward compatibility
            var selectionKey = selectedShippingOptions.GetValueOrDefault(warehouseGroup.GroupId);
            if (string.IsNullOrEmpty(selectionKey))
            {
                selectionKey = selectedShippingOptions.GetValueOrDefault(warehouseGroup.WarehouseId);
            }

            if (string.IsNullOrEmpty(selectionKey))
            {
                continue;
            }

            // Handle Click & Collect local pickup selection keys ("pickup:{warehouseId}")
            if (Extensions.SelectionKeyExtensions.TryParseLocalPickup(selectionKey, out var pickupWarehouseId))
            {
                var matchedPickup = warehouseGroup.AvailableShippingOptions.FirstOrDefault(o =>
                    o.IsLocalPickup &&
                    (o.PickupWarehouseId == pickupWarehouseId ||
                     string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase)))
                    ?? shippingResult.AvailablePickupLocations.FirstOrDefault(o =>
                        o.PickupWarehouseId == pickupWarehouseId ||
                        string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));

                var pickupLabel = !string.IsNullOrWhiteSpace(matchedPickup?.ServiceName)
                    ? matchedPickup.ServiceName
                    : (!string.IsNullOrWhiteSpace(matchedPickup?.Name)
                        ? $"Local Pickup — {matchedPickup.Name}"
                        : "Local Pickup");

                shipmentSummaries.Add(new ShipmentSummary
                {
                    ShippingMethodName = pickupLabel,
                    DeliveryTimeDescription = matchedPickup?.ExpectedReadyTimeLabel ?? string.Empty,
                    ShippingCost = 0m,
                    LineItems = warehouseGroup.LineItems.Select(li => new ShipmentLineItemSummary
                    {
                        Name = li.Name,
                        Sku = li.Sku,
                        Quantity = li.Quantity,
                        Amount = li.Amount
                    }).ToList()
                });
                continue;
            }

            // Parse the SelectionKey
            if (!Extensions.SelectionKeyExtensions.TryParse(selectionKey, out var optionId, out var providerKey, out var serviceCode))
            {
                continue;
            }

            ShipmentSummary? summary = null;

            if (optionId.HasValue && shippingOptions.TryGetValue(optionId.Value, out var shippingOption))
            {
                // Prefer the calculated option from AvailableShippingOptions (includes destination costs, weight tiers, postcode rules, warehouse markup)
                var matchedOption = warehouseGroup.AvailableShippingOptions
                    .FirstOrDefault(o =>
                        string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase) ||
                        o.ShippingOptionId == optionId.Value);

                decimal? resolvedCost = matchedOption?.Cost;
                if (!resolvedCost.HasValue)
                {
                    if (!shippingOption.IsEnabled ||
                        (allowedWarehouseIds != null && shippingOption.WarehouseId != Guid.Empty && !allowedWarehouseIds.Contains(shippingOption.WarehouseId)) ||
                        (shippingOption.WarehouseId != Guid.Empty &&
                         warehouseGroup.WarehouseId != Guid.Empty &&
                         shippingOption.WarehouseId != warehouseGroup.WarehouseId))
                    {
                        continue;
                    }

                    // Verify product allow/exclude shipping option restrictions for every product in this group
                    var groupProducts = warehouseGroup.LineItems
                        .Select(gl => basketLineItemsById.TryGetValue(gl.LineItemId, out var bli) && bli.ProductId.HasValue && productsById.TryGetValue(bli.ProductId.Value, out var prod) ? prod : null)
                        .Where(p => p != null)
                        .Cast<Products.Models.Product>()
                        .ToList();

                    var optionAllowedForAllProducts = groupProducts.All(p =>
                        (p.AllowedShippingOptions.Count == 0 || p.AllowedShippingOptions.Any(o => o.Id == shippingOption.Id)) &&
                        !p.ExcludedShippingOptions.Any(o => o.Id == shippingOption.Id));
                    if (!optionAllowedForAllProducts)
                    {
                        continue;
                    }

                    // Enforce WarehouseProviderConfig disable/exclusion/markup on fallback flat-rate evaluation
                    var serviceCodeForConfig = $"flat-{shippingOption.Id}";
                    decimal markupPercent = 0m;
                    if (shippingOption.WarehouseId != Guid.Empty &&
                        flatRateWarehouseConfigs.TryGetValue(shippingOption.WarehouseId, out var whConfig))
                    {
                        if (!whConfig.IsEnabled || whConfig.IsServiceExcluded(serviceCodeForConfig))
                        {
                            continue;
                        }

                        markupPercent = whConfig.GetMarkupForService(serviceCodeForConfig);
                    }

                    var (groupWeightKg, groupSubTotal, groupTax, groupQuantity) = ComputeGroupMetricsForFallback(
                        warehouseGroup,
                        basket,
                        basketLineItemsById,
                        productsById);

                    var hasOrderTiers = shippingOption.PriceTiers.Count > 0 || shippingOption.QuantityTiers.Count > 0;
                    resolvedCost = hasOrderTiers
                        ? _shippingCostResolver.GetTotalShippingCost(new ShippingCostCalculationParameters
                        {
                            ShippingOption = shippingOption,
                            CountryCode = shippingAddress.CountryCode ?? string.Empty,
                            RegionCode = shippingAddress.CountyState?.RegionCode,
                            WeightKg = groupWeightKg,
                            PostalCode = shippingAddress.PostalCode,
                            OrderSubTotal = groupSubTotal,
                            OrderTax = groupTax,
                            ItemQuantity = groupQuantity,
                            CurrencyCode = storeCurrencyCode
                        })
                        : _shippingCostResolver.GetTotalShippingCost(
                            shippingOption,
                            shippingAddress.CountryCode ?? string.Empty,
                            shippingAddress.CountyState?.RegionCode,
                            weightKg: groupWeightKg,
                            postalCode: shippingAddress.PostalCode);

                    if (!resolvedCost.HasValue)
                    {
                        // Option is destination-excluded, postcode-blocked, or has no cost for this destination
                        continue;
                    }

                    if (markupPercent != 0m)
                    {
                        resolvedCost = Math.Max(0m, Math.Round(resolvedCost.Value * (1m + (markupPercent / 100m)), 2, MidpointRounding.AwayFromZero));
                    }
                }

                summary = new ShipmentSummary
                {
                    ShippingMethodName = matchedOption?.Name ?? shippingOption.Name ?? string.Empty,
                    DeliveryTimeDescription = matchedOption?.DeliveryTimeDescription
                        ?? ShippingOptionInfo.FormatDeliveryTime(shippingOption.DaysFrom, shippingOption.DaysTo, shippingOption.IsNextDay),
                    ShippingCost = Math.Max(0m, resolvedCost.Value),
                    LineItems = warehouseGroup.LineItems.Select(li => new ShipmentLineItemSummary
                    {
                        Name = li.Name,
                        Sku = li.Sku,
                        Quantity = li.Quantity,
                        Amount = li.Amount
                    }).ToList()
                };
            }
            else if (!string.IsNullOrEmpty(providerKey))
            {
                // Dynamic provider option - find in AvailableShippingOptions
                var dynamicOption = warehouseGroup.AvailableShippingOptions
                    .FirstOrDefault(o => string.Equals(o.SelectionKey, selectionKey, StringComparison.OrdinalIgnoreCase));

                if (dynamicOption != null)
                {
                    summary = new ShipmentSummary
                    {
                        ShippingMethodName = dynamicOption.Name,
                        DeliveryTimeDescription = dynamicOption.DeliveryTimeDescription,
                        ShippingCost = dynamicOption.Cost,
                        LineItems = warehouseGroup.LineItems.Select(li => new ShipmentLineItemSummary
                        {
                            Name = li.Name,
                            Sku = li.Sku,
                            Quantity = li.Quantity,
                            Amount = li.Amount
                        }).ToList()
                    };
                }
            }

            if (summary != null)
            {
                shipmentSummaries.Add(summary);
            }
        }

        return new OrderShippingSummary
        {
            Shipments = shipmentSummaries,
            TotalShippingCost = shipmentSummaries.Sum(s => s.ShippingCost)
        };
    }

    public async Task<List<Guid>> GetRequiredWarehouses(
        Basket basket,
        Address shippingAddress,
        CancellationToken cancellationToken = default)
    {
        // Get warehouse assignments using the warehouse selection logic
        var shippingResult = await GetShippingOptionsForBasket(new GetShippingOptionsParameters
        {
            Basket = basket,
            ShippingAddress = shippingAddress
        }, cancellationToken);

        return shippingResult.WarehouseGroups
            .Select(g => g.WarehouseId)
            .Distinct()
            .ToList();
    }

    public async Task<List<ShippingOption>> GetAllShippingOptions(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingOptions
                .AsNoTracking()
                .OrderBy(so => so.Name)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<ProductShippingOptionsResultDto> GetShippingOptionsForProductAsync(
        Guid productId,
        string countryCode,
        string? regionCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(countryCode))
        {
            return new ProductShippingOptionsResultDto
            {
                CanShipToLocation = false,
                Message = "Country code is required"
            };
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);

        // Build enabled provider and live-rate capability lookups.
        var providers = await providerManager.GetEnabledProvidersAsync(cancellationToken) ?? [];
        var enabledProviderKeys = providers
            .Select(p => p.Provider.Metadata.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usesLiveRatesLookup = providers.ToDictionary(
            p => p.Provider.Metadata.Key,
            p => p.Provider.Metadata.ConfigCapabilities?.UsesLiveRates == true,
            StringComparer.OrdinalIgnoreCase);

        using var scope = efCoreScopeProvider.CreateScope();

        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Load the product with shipping options
            var product = await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                            .ThenInclude(w => w!.ShippingOptions)
                .Include(p => p.ProductWarehouses)
                    .ThenInclude(pw => pw.Warehouse)
                        .ThenInclude(w => w!.ShippingOptions)
                .Include(p => p.ShippingOptions)
                    .ThenInclude(so => so.Warehouse)
                .Include(p => p.AllowedShippingOptions)
                    .ThenInclude(so => so.Warehouse)
                .Include(p => p.ExcludedShippingOptions)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

            if (product == null)
            {
                return new ProductShippingOptionsResultDto
                {
                    CanShipToLocation = false,
                    Message = "Product not found"
                };
            }

            // Get all associated warehouses (variant + root) restricted to the active store's allow-list
            var allAssociatedWarehouses = product.ProductWarehouses
                .Where(pw => pw.Warehouse != null)
                .Select(pw => pw.Warehouse!)
                .Concat(
                    product.ProductRoot?.ProductRootWarehouses?
                        .Where(prw => prw.Warehouse != null)
                        .Select(prw => prw.Warehouse!)
                    ?? [])
                .DistinctBy(w => w.Id)
                .ToList();

            var associatedWarehouses = allowedWarehouseIds != null
                ? allAssociatedWarehouses.Where(w => allowedWarehouseIds.Contains(w.Id)).ToList()
                : allAssociatedWarehouses;

            if ((allAssociatedWarehouses.Count > 0 && associatedWarehouses.Count == 0) ||
                (associatedWarehouses.Count > 0 && associatedWarehouses.All(w => !w.CanServeRegion(countryCode, regionCode))))
            {
                return new ProductShippingOptionsResultDto
                {
                    CanShipToLocation = false,
                    Message = "This product cannot be shipped to your location"
                };
            }

            // Resolve allowed options (respecting product allow/exclude configuration and store warehouse allow-list).
            var allowedOptions = product.GetAllowedShippingOptions()
                .Where(so => so.IsEnabled &&
                             (allowedWarehouseIds == null ||
                              so.WarehouseId == Guid.Empty ||
                              allowedWarehouseIds.Contains(so.WarehouseId)))
                .ToList();

            var eligibleOptions = shippingOptionEligibilityService.GetEligibleOptions(
                allowedOptions,
                countryCode,
                regionCode,
                enabledProviderKeys,
                usesLiveRatesLookup);

            var methods = eligibleOptions
                .Select((eligible, index) =>
                {
                    var option = eligible.Option;
                    var deliveryTime = ShippingOptionInfo.FormatDeliveryTime(option.DaysFrom, option.DaysTo, option.IsNextDay);
                    return new ProductShippingMethodDto
                    {
                        Name = option.Name ?? "Standard Shipping",
                        DeliveryTimeDescription = deliveryTime,
                        EstimatedCost = eligible.UsesLiveRates ? null : eligible.Cost,
                        IsEstimate = true,
                        ServiceLevel = option.IsNextDay ? "express" : "standard",
                        SortOrder = index
                    };
                })
                .ToList();

            // Remove duplicates (same name) keeping lowest cost
            var uniqueMethods = methods
                .GroupBy(m => m.Name)
                .Select(g => g.OrderBy(m => m.EstimatedCost ?? decimal.MaxValue).First())
                .OrderBy(m => m.SortOrder)
                .ToList();

            return new ProductShippingOptionsResultDto
            {
                CanShipToLocation = uniqueMethods.Count > 0,
                AvailableMethods = uniqueMethods,
                RequiresCheckoutForRates = eligibleOptions.Any(o => o.UsesLiveRates),
                Message = uniqueMethods.Count == 0 ? "No shipping options available for your location" : null
            };
        });

        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a shipping option by its ID
    /// </summary>
    public async Task<ShippingOption?> GetShippingOptionByIdAsync(
        Guid shippingOptionId,
        CancellationToken cancellationToken = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.ShippingOptions
                .AsNoTracking()
                .Include(so => so.Warehouse)
                .FirstOrDefaultAsync(so => so.Id == shippingOptionId, cancellationToken));
        scope.Complete();

        if (result != null && allowedWarehouseIds != null && !allowedWarehouseIds.Contains(result.WarehouseId))
        {
            return null;
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<WarehouseShippingOptionsResultDto> GetShippingOptionsForWarehouseAsync(
        Guid warehouseId,
        string destinationCountryCode,
        string? destinationStateCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationCountryCode))
        {
            return new WarehouseShippingOptionsResultDto
            {
                CanShipToDestination = false,
                Message = "Destination country code is required"
            };
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(warehouseId))
        {
            return new WarehouseShippingOptionsResultDto
            {
                CanShipToDestination = false,
                Message = "Warehouse not found"
            };
        }

        // Build set of enabled provider keys and lookup for live rates capability
        var providers = await providerManager.GetEnabledProvidersAsync(cancellationToken) ?? [];
        var enabledProviderKeys = providers
            .Select(p => p.Provider.Metadata.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usesLiveRatesLookup = providers.ToDictionary(
            p => p.Provider.Metadata.Key,
            p => p.Provider.Metadata.ConfigCapabilities?.UsesLiveRates == true,
            StringComparer.OrdinalIgnoreCase);

        using var scope = efCoreScopeProvider.CreateScope();

        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Load warehouse with shipping options and service regions
            var warehouse = await db.Warehouses
                .AsNoTracking()
                .Include(w => w.ShippingOptions.Where(so => so.IsEnabled))
                    
                
                .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

            if (warehouse == null)
            {
                return new WarehouseShippingOptionsResultDto
                {
                    CanShipToDestination = false,
                    Message = "Warehouse not found"
                };
            }

            // Check if warehouse can serve this region
            if (!warehouse.CanServeRegion(destinationCountryCode, destinationStateCode))
            {
                return new WarehouseShippingOptionsResultDto
                {
                    CanShipToDestination = false,
                    Message = "This warehouse cannot ship to the selected destination"
                };
            }

            var eligibleOptions = shippingOptionEligibilityService.GetEligibleOptions(
                warehouse.ShippingOptions,
                destinationCountryCode,
                destinationStateCode,
                enabledProviderKeys,
                usesLiveRatesLookup);

            var availableOptions = eligibleOptions
                .Select(eligible =>
                {
                    var option = eligible.Option;
                    var deliveryTime = ShippingOptionInfo.FormatDeliveryTime(option.DaysFrom, option.DaysTo, option.IsNextDay);

                    return new WarehouseShippingOptionDto
                    {
                        Id = option.Id,
                        Name = option.Name ?? "Standard Shipping",
                        ProviderKey = option.ProviderKey,
                        ServiceType = option.ServiceType,
                        DaysFrom = option.DaysFrom,
                        DaysTo = option.DaysTo,
                        IsNextDay = option.IsNextDay,
                        EstimatedCost = eligible.UsesLiveRates ? null : eligible.Cost,
                        IsEstimate = eligible.UsesLiveRates,
                        DeliveryTimeDescription = deliveryTime
                    };
                })
                .ToList();

            return new WarehouseShippingOptionsResultDto
            {
                CanShipToDestination = availableOptions.Count > 0,
                AvailableOptions = availableOptions,
                Message = availableOptions.Count == 0 ? "No shipping options available for this destination" : null
            };
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<ProductFulfillmentOptionsDto> GetFulfillmentOptionsForProductAsync(
        Guid productId,
        string destinationCountryCode,
        string? destinationStateCode = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationCountryCode))
        {
            return new ProductFulfillmentOptionsDto
            {
                CanAddToOrder = false,
                BlockedReason = "Destination country code is required"
            };
        }

        var (product, stockResult, aggregateStockStatus) =
            await GetProductStockContextAsync(productId, destinationCountryCode, destinationStateCode, cancellationToken);

        if (product == null)
        {
            return CreateMissingProductFulfillmentOptions();
        }

        // Check product availability (backend-controlled flag)
        var isAvailableForPurchase = product.AvailableForPurchase;

        // Determine blocked reason (priority order)
        string? blockedReason = null;
        if (!isAvailableForPurchase)
        {
            blockedReason = "Not available for purchase";
        }
        else if (!stockResult.AnyWarehouseCanServeDestination)
        {
            blockedReason = $"Cannot ship to {destinationCountryCode}";
        }
        else if (!stockResult.HasAnyStock)
        {
            blockedReason = "Out of stock";
        }
        else if (stockResult.FulfillingWarehouse == null)
        {
            blockedReason = $"Cannot ship to {destinationCountryCode}";
        }

        // CanAddToOrder is the consolidated backend decision
        var canAddToOrder = isAvailableForPurchase && stockResult.HasAnyStock && stockResult.FulfillingWarehouse != null;

        return new ProductFulfillmentOptionsDto
        {
            CanAddToOrder = canAddToOrder,
            FulfillingWarehouse = stockResult.FulfillingWarehouse,
            BlockedReason = blockedReason,
            HasAvailableStock = stockResult.HasAnyStock,
            AvailableStock = stockResult.TotalAvailableStock,
            AggregateStockStatus = aggregateStockStatus,
            AggregateStockStatusLabel = aggregateStockStatus.ToLabel(),
            AggregateStockStatusCssClass = aggregateStockStatus.ToCssClass()
        };
    }

    /// <inheritdoc />
    public async Task<ProductFulfillmentOptionsDto> GetDefaultFulfillingWarehouseAsync(
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        var (product, stockResult, aggregateStockStatus) =
            await GetProductStockContextAsync(productId, null, null, cancellationToken);

        if (product == null)
        {
            return CreateMissingProductFulfillmentOptions();
        }

        // Determine fulfilling warehouse - use result or fallback to first store-allowed warehouse for display
        var fulfillingWarehouse = stockResult.FulfillingWarehouse;
        if (fulfillingWarehouse == null)
        {
            var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
            var productRootWarehouses = product.ProductRoot?.ProductRootWarehouses?
                .OrderBy(prw => prw.PriorityOrder)
                .Where(prw => prw.Warehouse != null && (allowedWarehouseIds == null || allowedWarehouseIds.Contains(prw.WarehouseId)))
                .ToList() ?? [];

            if (productRootWarehouses.Count > 0)
            {
                var firstWarehouse = productRootWarehouses[0].Warehouse!;
                fulfillingWarehouse = new FulfillmentWarehouseDto
                {
                    Id = firstWarehouse.Id,
                    Name = firstWarehouse.Name ?? string.Empty,
                    AvailableStock = 0
                };
            }
        }

        // Check product availability (backend-controlled flag)
        var isAvailableForPurchase = product.AvailableForPurchase;

        // Determine blocked reason (no region check in this method - used when no destination)
        string? blockedReason = null;
        if (!isAvailableForPurchase)
        {
            blockedReason = "Not available for purchase";
        }
        else if (!stockResult.HasAnyStock)
        {
            blockedReason = "Out of stock";
        }

        // CanAddToOrder: available for purchase AND has stock
        // (no region check since this is used when destination is unknown)
        var canAddToOrder = isAvailableForPurchase && stockResult.HasAnyStock;

        return new ProductFulfillmentOptionsDto
        {
            CanAddToOrder = canAddToOrder,
            FulfillingWarehouse = fulfillingWarehouse,
            BlockedReason = blockedReason,
            HasAvailableStock = stockResult.HasAnyStock,
            AvailableStock = stockResult.TotalAvailableStock,
            AggregateStockStatus = aggregateStockStatus,
            AggregateStockStatusLabel = aggregateStockStatus.ToLabel(),
            AggregateStockStatusCssClass = aggregateStockStatus.ToCssClass()
        };
    }

    private static (decimal WeightKg, decimal SubTotal, decimal Tax, int Quantity) ComputeGroupMetricsForFallback(
        WarehouseShippingGroup warehouseGroup,
        Basket basket,
        Dictionary<Guid, Accounting.Models.LineItem> basketLineItemsById,
        Dictionary<Guid, Products.Models.Product> productsById)
    {
        var isTaxExemptBasket = basket.GetProtectedExtendedData().TryGetValue(Constants.ExtendedDataKeys.IsTaxExempt, out var exemptVal) &&
                                bool.TryParse(exemptVal, out var parsedExempt) && parsedExempt;

        decimal totalWeightKg = 0m;
        decimal subTotal = 0m;
        decimal tax = 0m;
        var quantity = 0;

        foreach (var groupLine in warehouseGroup.LineItems)
        {
            var qty = Math.Max(0, groupLine.Quantity);
            quantity += qty;
            var lineTotal = groupLine.Amount * qty;
            subTotal += lineTotal;

            if (!basketLineItemsById.TryGetValue(groupLine.LineItemId, out var basketLine))
            {
                continue;
            }

            if (!basket.PricesIncludeTax && !isTaxExemptBasket && basketLine.IsTaxable && basketLine.TaxRate > 0m)
            {
                tax += Math.Round(lineTotal * (basketLine.TaxRate / 100m), 2, MidpointRounding.AwayFromZero);
            }

            if (basketLine.ProductId.HasValue && productsById.TryGetValue(basketLine.ProductId.Value, out var product))
            {
                var packages = product.PackageConfigurations.Count > 0
                    ? product.PackageConfigurations
                    : product.ProductRoot?.DefaultPackageConfigurations ?? [];
                var unitWeight = packages.Sum(p => p.Weight);
                totalWeightKg += unitWeight * qty;
            }

            var splitRatio = basketLine.Quantity > 0
                ? (decimal)qty / basketLine.Quantity
                : 1m;

            foreach (var addon in basket.LineItems.Where(li => li.IsAddonLinkedToParent(basketLine)))
            {
                var effectiveAddonQty = addon.Quantity * splitRatio;
                var addonTotal = addon.Amount * effectiveAddonQty;
                subTotal += addonTotal;
                if (!basket.PricesIncludeTax && !isTaxExemptBasket && addon.IsTaxable && addon.TaxRate > 0m)
                {
                    tax += Math.Round(addonTotal * (addon.TaxRate / 100m), 2, MidpointRounding.AwayFromZero);
                }

                if (addon.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.WeightKg, out var weightObj))
                {
                    var unwrapped = weightObj.UnwrapJsonElement();
                    if (unwrapped is decimal d && d > 0m)
                    {
                        totalWeightKg += d * effectiveAddonQty;
                    }
                    else if (unwrapped != null &&
                             decimal.TryParse(unwrapped.ToString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsedWeight) &&
                             parsedWeight > 0m)
                    {
                        totalWeightKg += parsedWeight * effectiveAddonQty;
                    }
                }
            }
        }

        return (totalWeightKg, subTotal, tax, quantity);
    }
}


