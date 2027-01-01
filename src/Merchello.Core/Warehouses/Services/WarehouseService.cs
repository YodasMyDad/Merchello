using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Locality.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Warehouse;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Factories;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Warehouses.Dtos;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Core.Warehouses.Factories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Warehouses.Services;

public class WarehouseService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    WarehouseFactory warehouseFactory,
    ShippingOptionFactory shippingOptionFactory,
    IProductService productService,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<WarehouseService> logger,
    ICacheService? cacheService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    InventoryMovementFactory? inventoryMovementFactory = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null,
    IProductBundleService? productBundleService = null) : IWarehouseService
{
    private const int MaxConcurrencyRetries = 3;
    private const int MaxInClauseBatchSize = 500;
    private readonly InventoryMovementFactory _movementFactory = inventoryMovementFactory ?? new InventoryMovementFactory();

    private Task<HashSet<Guid>?> GetActiveStoreAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

    private Task<HashSet<Guid>?> GetActiveStoreAllowedProductRootIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

    private async Task<bool> IsWarehouseAllowedInActiveStoreAsync(Guid warehouseId, CancellationToken ct)
    {
        var allowed = await GetActiveStoreAllowedWarehouseIdsAsync(ct);
        return allowed == null || allowed.Contains(warehouseId);
    }

    private async Task<bool> IsProductRootAllowedInActiveStoreAsync(Guid productRootId, CancellationToken ct)
    {
        var allowed = await GetActiveStoreAllowedProductRootIdsAsync(ct);
        return allowed == null || allowed.Contains(productRootId);
    }
    /// <summary>
    /// Selects the best warehouse for a product based on priority, region serviceability, and stock availability.
    /// If no single warehouse can fulfill the full quantity, attempts multi-warehouse allocation.
    /// </summary>
    public async Task<WarehouseSelectionResult> SelectWarehouseForProduct(
        SelectWarehouseForProductParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var product = parameters.Product;
        var shippingAddress = parameters.ShippingAddress;
        var quantity = parameters.Quantity;

        if (string.IsNullOrWhiteSpace(shippingAddress.CountryCode))
        {
            return new WarehouseSelectionResult
            {
                FailureReason = "Shipping address must have a valid country code"
            };
        }

        // Load product with necessary relationships if not already loaded
        if (product.ProductRoot == null)
        {
            using var scope = efCoreScopeProvider.CreateScope();
            var loadedProduct = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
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
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(p => p.Id == product.Id, cancellationToken));
            scope.Complete();

            if (loadedProduct != null)
            {
                product = loadedProduct;
            }
        }

        // Get warehouses ordered by priority
        var eligibleWarehouses = product.ProductRoot?.ProductRootWarehouses
            .OrderBy(prw => prw.PriorityOrder)
            .Select(prw => prw.Warehouse)
            .Where(w => w != null)
            .ToList() ?? [];

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null)
        {
            eligibleWarehouses = eligibleWarehouses
                .Where(w => w != null && allowedWarehouseIds.Contains(w.Id))
                .ToList();
        }

        if (eligibleWarehouses.Count == 0)
        {
            logger.LogWarning(
                "No warehouses configured for product {ProductId} ({ProductName})",
                product.Id,
                product.Name);

            return new WarehouseSelectionResult
            {
                FailureReason = "No warehouses configured for this product"
            };
        }

        // Filter to warehouses that can serve the destination region (in priority order)
        var regionEligibleWarehouses = eligibleWarehouses
            .Where(w => w != null)
            .Select(w => w!)
            .Where(warehouse =>
            {
                if (warehouse.CanServeRegion(shippingAddress.CountryCode, shippingAddress.CountyState?.RegionCode))
                {
                    return true;
                }

                logger.LogDebug(
                    "Warehouse {WarehouseId} ({WarehouseName}) cannot serve region {Country}/{State}",
                    warehouse.Id,
                    warehouse.Name,
                    shippingAddress.CountryCode,
                    shippingAddress.CountyState?.RegionCode);
                return false;
            })
            .ToList();

        if (regionEligibleWarehouses.Count == 0)
        {
            var countryDisplayNone = !string.IsNullOrEmpty(shippingAddress.Country)
                ? shippingAddress.Country
                : shippingAddress.CountryCode;
            return new WarehouseSelectionResult
            {
                IsStockFailure = false,
                FailureReason = $"Not available for shipping to {countryDisplayNone}"
            };
        }

        // When a shipping-method eligibility predicate is provided (e.g., postcode blocks, excluded regions,
        // disabled flat-rate/carrier configs), prefer warehouses that can actually ship to the destination.
        // Only fall back to blocked/unshippable region warehouses when ZERO warehouses can ship (preserves
        // single-warehouse checkout UX where the group is returned with empty AvailableShippingOptions).
        List<Warehouse> candidateWarehouses;
        if (parameters.CanWarehouseShipToDestination != null)
        {
            var shippableWarehouses = regionEligibleWarehouses
                .Where(w =>
                {
                    if (parameters.CanWarehouseShipToDestination(w))
                    {
                        return true;
                    }

                    logger.LogDebug(
                        "Warehouse {WarehouseId} ({WarehouseName}) has no eligible shipping methods for {Country}/{State} ({PostalCode})",
                        w.Id,
                        w.Name,
                        shippingAddress.CountryCode,
                        shippingAddress.CountyState?.RegionCode,
                        shippingAddress.PostalCode);
                    return false;
                })
                .ToList();

            candidateWarehouses = shippableWarehouses.Count > 0
                ? shippableWarehouses
                : regionEligibleWarehouses;
        }
        else
        {
            candidateWarehouses = regionEligibleWarehouses;
        }

        // Collect eligible warehouses with stock info for potential multi-warehouse allocation or backorder fallback
        List<(Warehouse warehouse, int availableStock, bool trackStock)> warehousesWithStock = [];
        List<Warehouse> backorderCapableWarehouses = [];

        var isExplodedBundle = product.IsBundle &&
            product.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null;

        // PHASE 1: Try to find a single warehouse that can fulfill the full quantity
        foreach (var warehouse in candidateWarehouses)
        {
            if (isExplodedBundle)
            {
                var bundleCapacity = await productBundleService!.CalculateBundleStockCapacityAsync(
                    product.Id,
                    warehouse.Id,
                    parameters.AlreadyAllocatedStock,
                    parameters.ReleasableReservations,
                    cancellationToken);
                var bundleFloorStock = bundleCapacity.ImmediateAvailable;

                if (bundleFloorStock == int.MaxValue)
                {
                    return new WarehouseSelectionResult
                    {
                        Warehouse = warehouse,
                        AvailableStock = int.MaxValue
                    };
                }

                var bundleAlreadyAllocated = parameters.AlreadyAllocatedStock != null &&
                    parameters.AlreadyAllocatedStock.TryGetValue((product.Id, warehouse.Id), out var bAlloc)
                    ? Math.Max(0, bAlloc)
                    : 0;
                var effectiveBundleAvail = Math.Max(0, bundleFloorStock - bundleAlreadyAllocated);

                if (effectiveBundleAvail > 0)
                {
                    warehousesWithStock.Add((warehouse, effectiveBundleAvail, true));
                }

                if (effectiveBundleAvail >= quantity)
                {
                    return new WarehouseSelectionResult
                    {
                        Warehouse = warehouse,
                        AvailableStock = effectiveBundleAvail
                    };
                }

                // Track backorder-capable warehouses for exploded bundles when all required tracked
                // components permit backordering within remaining backorder capacity.
                if (bundleCapacity.AllowsBackorder &&
                    (!bundleCapacity.MaxOrderableQuantity.HasValue ||
                     (bundleCapacity.MaxOrderableQuantity.Value - bundleAlreadyAllocated) >= quantity))
                {
                    backorderCapableWarehouses.Add(warehouse);
                }

                continue;
            }

            // Check stock availability
            var productWarehouse = product.ProductWarehouses?
                .FirstOrDefault(pw => pw.WarehouseId == warehouse.Id);

            if (productWarehouse == null)
            {
                logger.LogDebug(
                    "Product {ProductId} has no stock record at warehouse {WarehouseId} ({WarehouseName})",
                    product.Id,
                    warehouse.Id,
                    warehouse.Name);
                continue;
            }

            // If stock tracking is disabled for this product-warehouse, always pass stock check
            if (!productWarehouse.TrackStock)
            {
                logger.LogDebug(
                    "Selected warehouse {WarehouseId} ({WarehouseName}) for product {ProductId} - Stock tracking disabled",
                    warehouse.Id,
                    warehouse.Name,
                    product.Id);

                return new WarehouseSelectionResult
                {
                    Warehouse = warehouse,
                    AvailableStock = int.MaxValue // Unlimited availability for untracked items
                };
            }

            // For tracked items, check available stock (Stock - effective ReservedStock - already allocated in this basket).
            // ReleasableReservations offsets reservations held by this basket's own prior unpaid checkout invoice.
            var releasableOffset = parameters.ReleasableReservations != null &&
                parameters.ReleasableReservations.TryGetValue((product.Id, warehouse.Id), out var offset)
                ? Math.Max(0, offset)
                : 0;
            var effectiveReservedStock = Math.Max(0, productWarehouse.ReservedStock - releasableOffset);
            var alreadyAllocated = parameters.AlreadyAllocatedStock != null &&
                parameters.AlreadyAllocatedStock.TryGetValue((product.Id, warehouse.Id), out var allocated)
                ? Math.Max(0, allocated)
                : 0;
            var availableStock = Math.Max(0, productWarehouse.Stock - effectiveReservedStock - alreadyAllocated);

            // Track this warehouse for potential multi-warehouse allocation
            if (availableStock > 0)
            {
                warehousesWithStock.Add((warehouse, availableStock, productWarehouse.TrackStock));
            }

            // If this warehouse has enough stock for full quantity, select it immediately
            if (availableStock >= quantity)
            {
                logger.LogDebug(
                    "Selected warehouse {WarehouseId} ({WarehouseName}) for product {ProductId} - Available stock: {Available} (Stock: {Stock}, Reserved: {Reserved}, AlreadyAllocated: {AlreadyAllocated})",
                    warehouse.Id,
                    warehouse.Name,
                    product.Id,
                    availableStock,
                    productWarehouse.Stock,
                    productWarehouse.ReservedStock,
                    alreadyAllocated);

                return new WarehouseSelectionResult
                {
                    Warehouse = warehouse,
                    AvailableStock = availableStock
                };
            }

            // Track backorder-capable warehouses for Phase 3 fallback (in priority order)
            if (productWarehouse.AllowBackorder)
            {
                var backorderCapacityOk = !productWarehouse.BackorderLimit.HasValue ||
                    ((long)productWarehouse.Stock + productWarehouse.BackorderLimit.Value - effectiveReservedStock - alreadyAllocated) >= quantity;
                if (backorderCapacityOk)
                {
                    backorderCapableWarehouses.Add(warehouse);
                }
            }

            logger.LogDebug(
                "Warehouse {WarehouseId} ({WarehouseName}) has insufficient available stock: {Available} < {Required} (Stock: {Stock}, Reserved: {Reserved}, AlreadyAllocated: {AlreadyAllocated})",
                warehouse.Id,
                warehouse.Name,
                availableStock,
                quantity,
                productWarehouse.Stock,
                productWarehouse.ReservedStock,
                alreadyAllocated);
        }

        // PHASE 2: No single warehouse can fulfill - try multi-warehouse allocation
        if (warehousesWithStock.Any())
        {
            var totalAvailable = warehousesWithStock.Sum(w => w.availableStock);

            if (totalAvailable >= quantity)
            {
                // We can fulfill across multiple warehouses!
                List<WarehouseAllocation> allocations = [];
                var remainingQuantity = quantity;

                foreach (var (warehouse, availableStock, _) in warehousesWithStock)
                {
                    if (remainingQuantity <= 0)
                        break;

                    var allocatedQuantity = Math.Min(remainingQuantity, availableStock);

                    allocations.Add(new WarehouseAllocation
                    {
                        Warehouse = warehouse,
                        AllocatedQuantity = allocatedQuantity,
                        AvailableStock = availableStock
                    });

                    remainingQuantity -= allocatedQuantity;

                    logger.LogInformation(
                        "Allocated {AllocatedQty} units from warehouse {WarehouseId} ({WarehouseName}) for product {ProductId}",
                        allocatedQuantity,
                        warehouse.Id,
                        warehouse.Name,
                        product.Id);
                }

                logger.LogInformation(
                    "Multi-warehouse fulfillment for product {ProductId}: {Quantity} units allocated across {WarehouseCount} warehouses",
                    product.Id,
                    quantity,
                    allocations.Count);

                return new WarehouseSelectionResult
                {
                    WarehouseAllocations = allocations
                };
            }
        }

        // PHASE 3: Backorder fallback — select the highest-priority eligible warehouse that permits backorders
        // and has remaining backorder capacity for the requested quantity.
        if (backorderCapableWarehouses.Count > 0)
        {
            var selectedBackorderWarehouse = backorderCapableWarehouses[0];
            logger.LogInformation(
                "Selected warehouse {WarehouseId} ({WarehouseName}) for backorder of product {ProductId} (quantity: {Quantity})",
                selectedBackorderWarehouse.Id,
                selectedBackorderWarehouse.Name,
                product.Id,
                quantity);

            return new WarehouseSelectionResult
            {
                Warehouse = selectedBackorderWarehouse,
                AvailableStock = 0,
                IsBackorder = true
            };
        }

        // No suitable warehouse found (single, multi, or backorder)
        var countryDisplay = !string.IsNullOrEmpty(shippingAddress.Country)
            ? shippingAddress.Country
            : shippingAddress.CountryCode;
        var failureReason = $"Insufficient stock ({quantity} required, {warehousesWithStock.Sum(w => w.availableStock)} available) for shipping to {countryDisplay}";

        return new WarehouseSelectionResult
        {
            IsStockFailure = true,
            FailureReason = failureReason,
            FailureReasonWithoutStockCount = $"Not enough in stock ({quantity} required) for shipping to {countryDisplay}"
        };
    }

    #region Warehouse CRUD Operations

    /// <summary>
    /// Creates a new warehouse with optional service regions and shipping options
    /// </summary>
    public async Task<CrudResult<Warehouse>> CreateWarehouse(
        CreateWarehouseParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Warehouse>();

        if (!ValidatePickupOperatingHours(parameters.PickupOperatingHours, result))
        {
            return result;
        }

        var warehouse = warehouseFactory.Create(parameters.Name, parameters.Address);
        warehouse.Code = parameters.Code;
        warehouse.SupplierId = parameters.SupplierId;
        warehouse.AutomationMethod = parameters.AutomationMethod;
        warehouse.ExtendedData = parameters.ExtendedData ?? [];
        warehouse.FulfilmentProviderConfigurationId = parameters.FulfilmentProviderConfigurationId;
        warehouse.AllowLocalPickup = parameters.AllowLocalPickup;
        warehouse.PickupInstructions = NormalizeOptionalPickupText(parameters.PickupInstructions, 2000);
        warehouse.ExpectedReadyTimeLabel = NormalizeOptionalPickupText(parameters.ExpectedReadyTimeLabel, 200);
        warehouse.SetPickupOperatingHours(NormalizePickupOperatingHours(parameters.PickupOperatingHours));

        // Build service regions list before publishing creating notification so handlers can inspect/modify them
        List<WarehouseServiceRegion> serviceRegions = [];
        if (parameters.ServiceRegions != null)
        {
            foreach (var (countryCode, regionCode, isExcluded) in parameters.ServiceRegions)
            {
                serviceRegions.Add(new WarehouseServiceRegion
                {
                    CountryCode = countryCode.Trim().ToUpperInvariant(),
                    RegionCode = string.IsNullOrWhiteSpace(regionCode) ? null : regionCode.Trim().ToUpperInvariant(),
                    IsExcluded = isExcluded
                });
            }
        }
        warehouse.SetServiceRegions(serviceRegions);

        // Publish creating notification (cancelable)
        var creatingNotification = new WarehouseCreatingNotification(warehouse);
        if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
        {
            result.AddErrorMessage(creatingNotification.CancelReason ?? "Warehouse creation was cancelled by a notification handler");
            return result;
        }

        // Build shipping options and costs lists
        List<ShippingOption> shippingOptions = [];
        if (parameters.ShippingOptions != null)
        {
            foreach (var shippingConfig in parameters.ShippingOptions)
            {
                var shippingOption = shippingOptionFactory.Create(
                    shippingConfig.Name,
                    warehouse.Id,
                    shippingConfig.ProviderKey,
                    shippingConfig.ServiceType,
                    shippingConfig.ProviderSettings,
                    shippingConfig.IsEnabled,
                    shippingConfig.Cost,
                    shippingConfig.DaysFrom,
                    shippingConfig.DaysTo,
                    shippingConfig.IsNextDay,
                    shippingConfig.NextDayCutOffTime);
                // Build country-specific cost overrides (JSON-stored on ShippingOption)
                if (shippingConfig.CountrySpecificCosts != null)
                {
                    var costs = shippingConfig.CountrySpecificCosts
                        .Select(sc => new ShippingCost
                        {
                            ShippingOptionId = shippingOption.Id,
                            CountryCode = sc.Key,
                            Cost = sc.Value
                        })
                        .ToList();
                    shippingOption.SetShippingCosts(costs);
                }

                shippingOption.SetExcludedRegions(NormalizeExcludedRegions(shippingConfig.ExcludedRegions));
                shippingOptions.Add(shippingOption);
            }
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                warehouse.FulfilmentProviderConfigurationId = await FulfilmentProviderLink.GetSharedIdAsync(
                    db, warehouse.FulfilmentProviderConfigurationId, cancellationToken);

                // Explicitly add all entities - don't rely on cascade
                db.Warehouses.Add(warehouse);
                if (shippingOptions.Count > 0)
                    db.ShippingOptions.AddRange(shippingOptions);

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                return result.Success;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        // If created while scoped to a warehouse-restricted store, auto-assign it so immediate follow-up reads succeed
        if (multiStoreService != null &&
            storeContext != null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            var allowed = await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, cancellationToken);
            if (allowed != null && !allowed.Contains(warehouse.Id))
            {
                await multiStoreService.ChangeStoreWarehousesAsync(
                    new ChangeStoreWarehousesParameters
                    {
                        StoreId = storeContext.CurrentStoreId,
                        AddWarehouseIds = [warehouse.Id]
                    },
                    cancellationToken);
            }
        }

        await InvalidateLocationCachesAsync(cancellationToken);

        // Publish created notification
        await notificationPublisher.PublishAsync(new WarehouseCreatedNotification(warehouse), cancellationToken);

        result.ResultObject = warehouse;
        return result;
    }

    /// <summary>
    /// Updates an existing warehouse
    /// </summary>
    public async Task<CrudResult<Warehouse>> UpdateWarehouse(
        UpdateWarehouseParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<Warehouse>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(parameters.WarehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (!ValidatePickupOperatingHours(parameters.PickupOperatingHours, result))
        {
            return result;
        }

        // Phase 1 (short read scope): Load detached warehouse and apply proposed mutations
        Warehouse? candidateWarehouse = null;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            candidateWarehouse = await readScope.ExecuteWithContextAsync(async db =>
                await db.Warehouses
                    .AsNoTracking()
                    .FirstOrDefaultAsync(w => w.Id == parameters.WarehouseId, cancellationToken));
            readScope.Complete();
        }

        if (candidateWarehouse == null)
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        ApplyWarehouseUpdateFields(candidateWarehouse, parameters);

        // Phase 2 (OUTSIDE any EFCoreScope): Publish cancelable WarehouseSavingNotification
        var savingNotification = new WarehouseSavingNotification(candidateWarehouse);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Warehouse update was cancelled by a notification handler");
            return result;
        }

        // Phase 3 (short write scope): Re-load tracked warehouse, apply final properties (including handler edits), save
        Warehouse? warehouse = null;
        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == parameters.WarehouseId, cancellationToken);

                if (warehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                warehouse.Name = candidateWarehouse.Name;
                warehouse.Code = candidateWarehouse.Code;
                warehouse.SupplierId = candidateWarehouse.SupplierId;
                warehouse.Address = candidateWarehouse.Address;
                warehouse.AutomationMethod = candidateWarehouse.AutomationMethod;
                warehouse.ExtendedData = candidateWarehouse.ExtendedData;
                warehouse.FulfilmentProviderConfigurationId = await FulfilmentProviderLink.GetSharedIdAsync(
                    db, candidateWarehouse.FulfilmentProviderConfigurationId, cancellationToken);
                warehouse.AllowLocalPickup = candidateWarehouse.AllowLocalPickup;
                warehouse.PickupInstructions = candidateWarehouse.PickupInstructions;
                warehouse.ExpectedReadyTimeLabel = candidateWarehouse.ExpectedReadyTimeLabel;
                warehouse.PickupOperatingHoursJson = candidateWarehouse.PickupOperatingHoursJson;
                warehouse.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                return result.Success;
            });

            if (saved && result.Success && warehouse != null)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success || warehouse == null)
        {
            return result;
        }

        result.ResultObject = warehouse;

        await InvalidateLocationCachesAsync(cancellationToken);

        // Publish saved notification
        await notificationPublisher.PublishAsync(new WarehouseSavedNotification(warehouse), cancellationToken);

        return result;
    }

    private static void ApplyWarehouseUpdateFields(Warehouse warehouse, UpdateWarehouseParameters parameters)
    {
        if (parameters.Name != null)
            warehouse.Name = parameters.Name;

        if (parameters.Code != null)
            warehouse.Code = parameters.Code;

        if (parameters.ShouldClearSupplierId)
            warehouse.SupplierId = null;
        else if (parameters.SupplierId.HasValue)
            warehouse.SupplierId = parameters.SupplierId;

        if (parameters.Address != null)
            warehouse.Address = parameters.Address;

        if (parameters.AutomationMethod != null)
            warehouse.AutomationMethod = parameters.AutomationMethod;

        if (parameters.ExtendedData != null)
            warehouse.ExtendedData = parameters.ExtendedData;

        if (parameters.ShouldClearFulfilmentProviderId)
            warehouse.FulfilmentProviderConfigurationId = null;
        else if (parameters.FulfilmentProviderConfigurationId.HasValue)
            warehouse.FulfilmentProviderConfigurationId = parameters.FulfilmentProviderConfigurationId;

        if (parameters.AllowLocalPickup.HasValue)
            warehouse.AllowLocalPickup = parameters.AllowLocalPickup.Value;

        if (parameters.PickupInstructions != null)
            warehouse.PickupInstructions = NormalizeOptionalPickupText(parameters.PickupInstructions, 2000);

        if (parameters.ExpectedReadyTimeLabel != null)
            warehouse.ExpectedReadyTimeLabel = NormalizeOptionalPickupText(parameters.ExpectedReadyTimeLabel, 200);

        if (parameters.PickupOperatingHours != null)
            warehouse.SetPickupOperatingHours(NormalizePickupOperatingHours(parameters.PickupOperatingHours));

        warehouse.DateUpdated = DateTime.UtcNow;
    }

    private static string? NormalizeOptionalPickupText(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength] : trimmed;
    }

    private static bool ValidatePickupOperatingHours(
        List<WarehousePickupHoursEntry>? entries,
        CrudResult<Warehouse> result)
    {
        if (entries == null || entries.Count == 0)
        {
            return true;
        }

        foreach (var entry in entries)
        {
            if (!Enum.IsDefined(typeof(DayOfWeek), entry.DayOfWeek))
            {
                result.AddErrorMessage($"Invalid pickup operating hours day of week: {(int)entry.DayOfWeek}.");
                return false;
            }

            if (!entry.IsOpen)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(entry.OpenTime) || string.IsNullOrWhiteSpace(entry.CloseTime))
            {
                result.AddErrorMessage($"Pickup open and close times are required for {entry.DayOfWeek}.");
                return false;
            }

            if (!TimeOnly.TryParseExact(
                    entry.OpenTime.Trim(),
                    "HH:mm",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var openTime) ||
                !TimeOnly.TryParseExact(
                    entry.CloseTime.Trim(),
                    "HH:mm",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None,
                    out var closeTime))
            {
                result.AddErrorMessage($"Pickup hours for {entry.DayOfWeek} must use HH:mm format (e.g. 09:00 to 17:00).");
                return false;
            }

            if (openTime >= closeTime)
            {
                result.AddErrorMessage($"Pickup opening time must be earlier than closing time for {entry.DayOfWeek}.");
                return false;
            }
        }

        return true;
    }

    private static List<WarehousePickupHoursEntry>? NormalizePickupOperatingHours(List<WarehousePickupHoursEntry>? entries)
    {
        if (entries == null || entries.Count == 0)
        {
            return null;
        }

        return entries
            .GroupBy(e => e.DayOfWeek)
            .Select(g => g.First())
            .OrderBy(e => e.DayOfWeek)
            .Select(e => new WarehousePickupHoursEntry
            {
                DayOfWeek = e.DayOfWeek,
                IsOpen = e.IsOpen,
                OpenTime = e.IsOpen && !string.IsNullOrWhiteSpace(e.OpenTime) ? e.OpenTime.Trim() : null,
                CloseTime = e.IsOpen && !string.IsNullOrWhiteSpace(e.CloseTime) ? e.CloseTime.Trim() : null
            })
            .ToList();
    }

    /// <summary>
    /// Deletes a warehouse with validation
    /// </summary>
    public async Task<CrudResult<bool>> DeleteWarehouse(
        Guid warehouseId,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        // Phase 1 (short read scope): Load detached snapshot and validate pre-conditions before cancelable notification
        Warehouse? candidateWarehouse = null;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var canProceed = await readScope.ExecuteWithContextAsync<bool>(async db =>
            {
                candidateWarehouse = await db.Warehouses
                    .AsNoTracking()
                    .Include(w => w.ProductRootWarehouses)
                    .Include(w => w.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

                if (candidateWarehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                // Preserve historical shipment records: never delete a warehouse referenced by shipments
                var shipmentCount = await db.Shipments
                    .AsNoTracking()
                    .CountAsync(s => s.WarehouseId == warehouseId, cancellationToken);

                if (shipmentCount > 0)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = $"Cannot delete warehouse: it is referenced by {shipmentCount} historical shipment(s).",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                // Never orphan active orders referencing this warehouse
                var activeOrderCount = await db.Orders
                    .AsNoTracking()
                    .CountAsync(
                        o => o.WarehouseId == warehouseId &&
                             o.Status != OrderStatus.Cancelled &&
                             o.Status != OrderStatus.Completed &&
                             (o.Invoice == null || (!o.Invoice.IsCancelled && !o.Invoice.IsDeleted)),
                        cancellationToken);

                if (activeOrderCount > 0)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = $"Cannot delete warehouse: it is referenced by {activeOrderCount} active order(s).",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var reservedStockRecords = candidateWarehouse.ProductWarehouses
                    .Where(pw => pw.ReservedStock > 0)
                    .ToList();
                if (reservedStockRecords.Count > 0)
                {
                    var totalReserved = reservedStockRecords.Sum(pw => pw.ReservedStock);
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = $"Cannot delete warehouse: {reservedStockRecords.Count} stock record(s) have active reserved stock ({totalReserved} reserved unit(s)).",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var hasProductRootReferences = candidateWarehouse.ProductRootWarehouses.Any();
                var hasStockRecords = candidateWarehouse.ProductWarehouses.Any();

                if (!force && (hasProductRootReferences || hasStockRecords))
                {
                    if (hasProductRootReferences)
                    {
                        result.Messages.Add(new Shared.Models.ResultMessage
                        {
                            Message = $"Warehouse is assigned to {candidateWarehouse.ProductRootWarehouses.Count} product(s). Use force=true to delete anyway.",
                            ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                        });
                    }

                    if (hasStockRecords)
                    {
                        result.Messages.Add(new Shared.Models.ResultMessage
                        {
                            Message = $"Warehouse has {candidateWarehouse.ProductWarehouses.Count} stock record(s). Use force=true to delete anyway.",
                            ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                        });
                    }

                    return false;
                }

                return true;
            });
            readScope.Complete();

            if (!canProceed || candidateWarehouse == null)
            {
                return result;
            }
        }

        // Phase 2 (OUTSIDE any EFCoreScope): Publish cancelable WarehouseDeletingNotification
        var deletingNotification = new WarehouseDeletingNotification(candidateWarehouse);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Warehouse deletion was cancelled by a notification handler");
            return result;
        }

        // Phase 3 (short write scope): Re-verify & delete warehouse
        string? warehouseName = null;

        bool deleted;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouse = await db.Warehouses
                    .Include(w => w.ProductRootWarehouses)
                    .Include(w => w.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

                if (warehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                // Preserve historical shipment records: never delete a warehouse referenced by shipments
                var shipmentCount = await db.Shipments
                    .AsNoTracking()
                    .CountAsync(s => s.WarehouseId == warehouseId, cancellationToken);

                if (shipmentCount > 0)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = $"Cannot delete warehouse: it is referenced by {shipmentCount} historical shipment(s).",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                // Never orphan active orders referencing this warehouse
                var activeOrderCount = await db.Orders
                    .AsNoTracking()
                    .CountAsync(
                        o => o.WarehouseId == warehouseId &&
                             o.Status != OrderStatus.Cancelled &&
                             o.Status != OrderStatus.Completed &&
                             (o.Invoice == null || (!o.Invoice.IsCancelled && !o.Invoice.IsDeleted)),
                        cancellationToken);

                if (activeOrderCount > 0)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = $"Cannot delete warehouse: it is referenced by {activeOrderCount} active order(s).",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var reservedStockRecords = warehouse.ProductWarehouses
                    .Where(pw => pw.ReservedStock > 0)
                    .ToList();
                if (reservedStockRecords.Count > 0)
                {
                    var totalReserved = reservedStockRecords.Sum(pw => pw.ReservedStock);
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = $"Cannot delete warehouse: {reservedStockRecords.Count} stock record(s) have active reserved stock ({totalReserved} reserved unit(s)).",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                // Check for dependencies
                var hasProductRootReferences = warehouse.ProductRootWarehouses.Any();
                var hasStockRecords = warehouse.ProductWarehouses.Any();

                if (!force && (hasProductRootReferences || hasStockRecords))
                {
                    if (hasProductRootReferences)
                    {
                        result.Messages.Add(new Shared.Models.ResultMessage
                        {
                            Message = $"Warehouse is assigned to {warehouse.ProductRootWarehouses.Count} product(s). Use force=true to delete anyway.",
                            ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                        });
                    }

                    if (hasStockRecords)
                    {
                        result.Messages.Add(new Shared.Models.ResultMessage
                        {
                            Message = $"Warehouse has {warehouse.ProductWarehouses.Count} stock record(s). Use force=true to delete anyway.",
                            ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                        });
                    }

                    return false;
                }

                // Capture name for deleted notification (before entity is removed)
                warehouseName = warehouse.Name;

                // Force delete - cleanup dependencies
                if (force)
                {
                    if (hasStockRecords)
                    {
                        db.ProductWarehouses.RemoveRange(warehouse.ProductWarehouses);
                        logger.LogWarning(
                            "Force deleting warehouse {WarehouseId} - removed {Count} stock records",
                            warehouseId,
                            warehouse.ProductWarehouses.Count);
                    }

                    if (hasProductRootReferences)
                    {
                        db.ProductRootWarehouses.RemoveRange(warehouse.ProductRootWarehouses);
                        logger.LogWarning(
                            "Force deleting warehouse {WarehouseId} - removed {Count} product root references",
                            warehouseId,
                            warehouse.ProductRootWarehouses.Count);
                    }
                }

                db.Warehouses.Remove(warehouse);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                return result.Success;
            });

            if (deleted && result.Success)
            {
                scope.Complete();
            }
        }

        if (!deleted || !result.Success)
        {
            return result;
        }

        result.ResultObject = true;

        await InvalidateLocationCachesAsync(cancellationToken);

        // Publish deleted notification
        await notificationPublisher.PublishAsync(new WarehouseDeletedNotification(warehouseId, warehouseName), cancellationToken);

        return result;
    }

    #endregion

    #region ProductRootWarehouse Management

    /// <summary>
    /// Adds a warehouse to a product root with priority
    /// </summary>
    public async Task<CrudResult<bool>> AddWarehouseToProductRoot(
        AddWarehouseToProductRootParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var productRootId = parameters.ProductRootId;
        var warehouseId = parameters.WarehouseId;
        var priorityOrder = parameters.PriorityOrder;

        var result = new CrudResult<bool>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Product root not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            // Validate product root exists
            var productRootExists = await db.RootProducts
                .AnyAsync(pr => pr.Id == productRootId, cancellationToken);

            if (!productRootExists)
            {
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    Message = "Product root not found",
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                });
                return false;
            }

            // Validate warehouse exists
            var warehouseExists = await db.Warehouses
                .AnyAsync(w => w.Id == warehouseId, cancellationToken);

            if (!warehouseExists)
            {
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    Message = "Warehouse not found",
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                });
                return false;
            }

            // Check if already exists
            var exists = await db.ProductRootWarehouses
                .AnyAsync(prw => prw.ProductRootId == productRootId && prw.WarehouseId == warehouseId, cancellationToken);

            if (exists)
            {
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    Message = "Warehouse is already assigned to this product root",
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                });
                return false;
            }

            var productRootWarehouse = new ProductRootWarehouse
            {
                ProductRootId = productRootId,
                WarehouseId = warehouseId,
                PriorityOrder = priorityOrder
            };

            db.ProductRootWarehouses.Add(productRootWarehouse);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

            result.ResultObject = true;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Removes a warehouse from a product root and cleans up all variant stock records
    /// </summary>
    public async Task<CrudResult<bool>> RemoveWarehouseFromProductRoot(
        Guid productRootId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Product root not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var productRootWarehouse = await db.ProductRootWarehouses
                .FirstOrDefaultAsync(
                    prw => prw.ProductRootId == productRootId && prw.WarehouseId == warehouseId,
                    cancellationToken);

            if (productRootWarehouse == null)
            {
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    Message = "Warehouse is not assigned to this product root",
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                });
                return false;
            }

            // Get all products (variants) for this product root
            var productIds = await db.Products
                .Where(p => p.ProductRootId == productRootId)
                .Select(p => p.Id)
                .ToListAsync(cancellationToken);

            // Delete all ProductWarehouse records for these variants at this warehouse
            var stockRecords = await db.ProductWarehouses
                .Where(pw => productIds.Contains(pw.ProductId) && pw.WarehouseId == warehouseId)
                .ToListAsync(cancellationToken);

            var reservedRecords = stockRecords.Where(pw => pw.ReservedStock > 0).ToList();
            if (reservedRecords.Count > 0)
            {
                var totalReserved = reservedRecords.Sum(pw => pw.ReservedStock);
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    Message = $"Cannot remove warehouse from product: {reservedRecords.Count} variant(s) have active reserved stock ({totalReserved} reserved unit(s)).",
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                });
                return false;
            }

            if (stockRecords.Any())
            {
                foreach (var pw in stockRecords.Where(s => s.Stock > 0))
                {
                    db.InventoryMovements.Add(_movementFactory.Create(
                        pw.ProductId,
                        warehouseId,
                        InventoryMovementType.ManualAdjustment,
                        stockBefore: pw.Stock,
                        stockAfter: 0,
                        reservedBefore: pw.ReservedStock,
                        reservedAfter: 0,
                        reason: "Product removed from warehouse",
                        actorName: "System"));
                }

                db.ProductWarehouses.RemoveRange(stockRecords);
                logger.LogInformation(
                    "Removing warehouse {WarehouseId} from product root {ProductRootId} - deleted {Count} stock records",
                    warehouseId,
                    productRootId,
                    stockRecords.Count);
            }

            // Delete the ProductRootWarehouse record
            db.ProductRootWarehouses.Remove(productRootWarehouse);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

            result.ResultObject = true;
            return true;
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Updates the priority order of a warehouse for a product root
    /// </summary>
    public async Task<CrudResult<bool>> UpdateWarehousePriority(
        UpdateWarehousePriorityParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(parameters.WarehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (!await IsProductRootAllowedInActiveStoreAsync(parameters.ProductRootId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Product root not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var productRootWarehouse = await db.ProductRootWarehouses
                .FirstOrDefaultAsync(
                    prw => prw.ProductRootId == parameters.ProductRootId && prw.WarehouseId == parameters.WarehouseId,
                    cancellationToken);

            if (productRootWarehouse == null)
            {
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    Message = "Warehouse is not assigned to this product root",
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                });
                return false;
            }

            productRootWarehouse.PriorityOrder = parameters.NewPriorityOrder;
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

            result.ResultObject = true;
            return true;
        });
        scope.Complete();

        return result;
    }

    #endregion

    #region Warehouse Products Management

    /// <summary>
    /// Adds multiple products to a warehouse in bulk.
    /// </summary>
    public async Task<CrudResult<int>> AddProductsToWarehouseAsync(
        Guid warehouseId,
        List<Guid> productRootIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<int>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.AddErrorMessage("Warehouse not found");
            return result;
        }

        var addedCount = 0;

        var uniqueProductRootIds = productRootIds.Distinct().ToList();
        if (uniqueProductRootIds.Count == 0)
        {
            result.ResultObject = 0;
            return result;
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds != null && uniqueProductRootIds.Any(id => !allowedProductRootIds.Contains(id)))
        {
            result.AddErrorMessage("One or more products are not available in the active store.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            // Validate warehouse exists
            var warehouseExists = await db.Warehouses
                .AnyAsync(w => w.Id == warehouseId, cancellationToken);

            if (!warehouseExists)
            {
                result.AddErrorMessage("Warehouse not found");
                return false;
            }

            // Get existing associations to avoid duplicates (chunked for SQLite parameter limit safety)
            var existingProductRootIds = new HashSet<Guid>();
            var existingPrioritiesByProductRoot = new Dictionary<Guid, int>();

            foreach (var chunk in uniqueProductRootIds.Chunk(MaxInClauseBatchSize))
            {
                var chunkIds = chunk.ToList();

                var existingChunk = await db.ProductRootWarehouses
                    .AsNoTracking()
                    .Where(prw => prw.WarehouseId == warehouseId && chunkIds.Contains(prw.ProductRootId))
                    .Select(prw => prw.ProductRootId)
                    .ToListAsync(cancellationToken);

                foreach (var id in existingChunk)
                {
                    existingProductRootIds.Add(id);
                }

                // Get max priority order per ProductRoot (SQLite-safe: project minimal columns, aggregate in memory)
                var priorityRows = await db.ProductRootWarehouses
                    .AsNoTracking()
                    .Where(prw => chunkIds.Contains(prw.ProductRootId))
                    .Select(prw => new { prw.ProductRootId, prw.PriorityOrder })
                    .ToListAsync(cancellationToken);

                foreach (var row in priorityRows)
                {
                    if (!existingPrioritiesByProductRoot.TryGetValue(row.ProductRootId, out var currentMax) ||
                        row.PriorityOrder > currentMax)
                    {
                        existingPrioritiesByProductRoot[row.ProductRootId] = row.PriorityOrder;
                    }
                }
            }

            foreach (var productRootId in uniqueProductRootIds)
            {
                if (existingProductRootIds.Contains(productRootId))
                    continue;

                var nextPriority = existingPrioritiesByProductRoot.GetValueOrDefault(productRootId, 0) + 1;
                existingPrioritiesByProductRoot[productRootId] = nextPriority;

                db.ProductRootWarehouses.Add(new ProductRootWarehouse
                {
                    ProductRootId = productRootId,
                    WarehouseId = warehouseId,
                    PriorityOrder = nextPriority
                });
                addedCount++;
            }

            if (addedCount > 0)
            {
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            }

            return result.Success;
        });

        if (!saved || !result.Success)
        {
            return result;
        }

        scope.Complete();
        result.ResultObject = addedCount;
        return result;
    }

    /// <summary>
    /// Removes multiple products from a warehouse in bulk.
    /// Also removes variant-level stock records.
    /// </summary>
    public async Task<CrudResult<int>> RemoveProductsFromWarehouseAsync(
        Guid warehouseId,
        List<Guid> productRootIds,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<int>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.AddErrorMessage("Warehouse not found");
            return result;
        }

        if (productRootIds.Count == 0)
        {
            result.ResultObject = 0;
            return result;
        }

        var uniqueProductRootIds = productRootIds.Distinct().ToList();
        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds != null && uniqueProductRootIds.Any(id => !allowedProductRootIds.Contains(id)))
        {
            result.AddErrorMessage("One or more products are not available in the active store.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            // Get ProductRootWarehouse records to remove (chunked for SQLite parameter limit safety)
            List<ProductRootWarehouse> toRemove = [];
            List<Guid> productIds = [];

            foreach (var chunk in uniqueProductRootIds.Chunk(MaxInClauseBatchSize))
            {
                var chunkIds = chunk.ToList();
                toRemove.AddRange(await db.ProductRootWarehouses
                    .Where(prw => prw.WarehouseId == warehouseId && chunkIds.Contains(prw.ProductRootId))
                    .ToListAsync(cancellationToken));
            }

            if (toRemove.Count == 0)
            {
                result.ResultObject = 0;
                return true;
            }

            // Get all variant product IDs for these product roots
            foreach (var chunk in uniqueProductRootIds.Chunk(MaxInClauseBatchSize))
            {
                var chunkIds = chunk.ToList();
                productIds.AddRange(await db.Products
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.ProductRootId))
                    .Select(p => p.Id)
                    .ToListAsync(cancellationToken));
            }

            // Remove variant-level stock records at this warehouse
            if (productIds.Count > 0)
            {
                List<ProductWarehouse> stockRecords = [];
                foreach (var chunk in productIds.Distinct().Chunk(MaxInClauseBatchSize))
                {
                    var chunkIds = chunk.ToList();
                    stockRecords.AddRange(await db.ProductWarehouses
                        .Where(pw => pw.WarehouseId == warehouseId && chunkIds.Contains(pw.ProductId))
                        .ToListAsync(cancellationToken));
                }

                var reservedRecords = stockRecords.Where(pw => pw.ReservedStock > 0).ToList();
                if (reservedRecords.Count > 0)
                {
                    var totalReserved = reservedRecords.Sum(pw => pw.ReservedStock);
                    result.AddErrorMessage(
                        $"Cannot remove products from warehouse: {reservedRecords.Count} stock record(s) have active reserved stock ({totalReserved} reserved unit(s)).");
                    return false;
                }

                if (stockRecords.Count > 0)
                {
                    foreach (var pw in stockRecords.Where(s => s.Stock > 0))
                    {
                        db.InventoryMovements.Add(_movementFactory.Create(
                            pw.ProductId,
                            warehouseId,
                            InventoryMovementType.ManualAdjustment,
                            stockBefore: pw.Stock,
                            stockAfter: 0,
                            reservedBefore: pw.ReservedStock,
                            reservedAfter: 0,
                            reason: "Product removed from warehouse",
                            actorName: "System"));
                    }

                    db.ProductWarehouses.RemoveRange(stockRecords);
                    logger.LogInformation(
                        "Removing {ProductCount} products from warehouse {WarehouseId} - deleted {StockCount} stock records",
                        toRemove.Count,
                        warehouseId,
                        stockRecords.Count);
                }
            }

            // Remove ProductRootWarehouse records
            db.ProductRootWarehouses.RemoveRange(toRemove);
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

            result.ResultObject = toRemove.Count;
            return true;
        });
        scope.Complete();

        return result;
    }

    #endregion

    #region Stock Management

    /// <summary>
    /// Sets or updates stock for a product at a warehouse.
    /// If stock changes affect availability (goes to 0 or becomes available from 0),
    /// triggers automatic reassignment to ensure the default variant is available.
    /// </summary>
    public async Task<CrudResult<bool>> SetProductStock(
        SetProductStockParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var productId = parameters.ProductId;
        var warehouseId = parameters.WarehouseId;
        var stock = parameters.Stock;
        var reorderPoint = parameters.ReorderPoint;
        var reorderQuantity = parameters.ReorderQuantity;

        var result = new CrudResult<bool>();

        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (stock < 0)
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Stock cannot be negative",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);

        var shouldCheckDefaultReassignment = false;
        Guid? productRootId = null;
        var previousStock = 0;
        var stockChanged = false;
        var isTracked = false;
        int? effectiveReorderPoint = null;
        string? productName = null;

        var appliedBefore = false;
        var stockLock = InventoryService.GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
        for (var attempt = 1; attempt <= MaxConcurrencyRetries; attempt++)
        {
            result = new CrudResult<bool>();
            shouldCheckDefaultReassignment = false;
            productRootId = null;
            previousStock = 0;
            stockChanged = false;
            isTracked = false;
            effectiveReorderPoint = null;
            productName = null;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        if (await IsMovementRecordedAsync(db, parameters.MovementId, cancellationToken))
                        {
                            appliedBefore = true;
                            return false;
                        }

                        // Validate product exists and get default status
                        var product = await db.Products
                            .FirstOrDefaultAsync(p => p.Id == productId, cancellationToken);

                        if (product == null ||
                            (allowedProductRootIds != null && !allowedProductRootIds.Contains(product.ProductRootId)))
                        {
                            result.Messages.Add(new Shared.Models.ResultMessage
                            {
                                Message = "Product not found",
                                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                            });
                            return false;
                        }

                        // Validate warehouse exists
                        var warehouseExists = await db.Warehouses
                            .AnyAsync(w => w.Id == warehouseId, cancellationToken);

                        if (!warehouseExists)
                        {
                            result.Messages.Add(new Shared.Models.ResultMessage
                            {
                                Message = "Warehouse not found",
                                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                            });
                            return false;
                        }

                        // Get or create ProductWarehouse record
                        var productWarehouse = await db.ProductWarehouses
                            .FirstOrDefaultAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId, cancellationToken);

                        productName = product.Name;

                        if (productWarehouse == null)
                        {
                            productWarehouse = new ProductWarehouse
                            {
                                ProductId = productId,
                                WarehouseId = warehouseId,
                                Stock = stock,
                                ReorderPoint = reorderPoint,
                                ReorderQuantity = reorderQuantity
                            };
                            db.ProductWarehouses.Add(productWarehouse);

                            await EnsureProductRootWarehouseAssociationAsync(
                                db,
                                product.ProductRootId,
                                warehouseId,
                                cancellationToken);

                            previousStock = 0;
                            stockChanged = true;
                            isTracked = productWarehouse.TrackStock;
                            effectiveReorderPoint = productWarehouse.ReorderPoint;

                            db.InventoryMovements.Add(_movementFactory.Create(
                                parameters.MovementId ?? GuidExtensions.NewSequentialGuid,
                                productId,
                                warehouseId,
                                InventoryMovementType.ManualSet,
                                stockBefore: 0,
                                stockAfter: stock,
                                reservedBefore: 0,
                                reservedAfter: 0,
                                reason: parameters.Reason ?? "Stock initialized",
                                actorName: parameters.ActorName));

                            // New record with tracking
                            if (productWarehouse.TrackStock)
                            {
                                // Check if this is setting a default variant to 0 stock
                                if (product.Default && stock == 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                    productRootId = product.ProductRootId;
                                }
                                // Check if a non-default variant is becoming available (new record with stock > 0)
                                else if (!product.Default && stock > 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                    productRootId = product.ProductRootId;
                                }
                            }
                        }
                        else
                        {
                            var oldStock = productWarehouse.Stock;
                            var oldAvailable = oldStock - productWarehouse.ReservedStock;
                            previousStock = oldStock;

                            productWarehouse.Stock = stock;
                            if (reorderPoint.HasValue)
                                productWarehouse.ReorderPoint = reorderPoint;
                            if (reorderQuantity.HasValue)
                                productWarehouse.ReorderQuantity = reorderQuantity;

                            isTracked = productWarehouse.TrackStock;
                            effectiveReorderPoint = productWarehouse.ReorderPoint;

                            // A request with its own ID is recorded even when it changes nothing: a repeat of it, after a
                            // sale, would otherwise set the stock again.
                            stockChanged = oldStock != stock;
                            if (stockChanged || parameters.MovementId.HasValue)
                            {
                                db.InventoryMovements.Add(_movementFactory.Create(
                                    parameters.MovementId ?? GuidExtensions.NewSequentialGuid,
                                    productId,
                                    warehouseId,
                                    InventoryMovementType.ManualSet,
                                    stockBefore: oldStock,
                                    stockAfter: stock,
                                    reservedBefore: productWarehouse.ReservedStock,
                                    reservedAfter: productWarehouse.ReservedStock,
                                    reason: parameters.Reason ?? "Stock set manually",
                                    actorName: parameters.ActorName));
                            }

                            if (productWarehouse.TrackStock)
                            {
                                var newAvailable = stock - productWarehouse.ReservedStock;

                                // Check if default variant becoming unavailable (stock going to 0)
                                if (product.Default && newAvailable <= 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                    productRootId = product.ProductRootId;
                                }
                                // Check if non-default variant becoming available (was 0, now > 0)
                                else if (!product.Default && oldAvailable <= 0 && newAvailable > 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                    productRootId = product.ProductRootId;
                                }
                            }
                        }

                        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                        result.ResultObject = true;
                        return true;
                    });
                    scope.Complete();
                }

                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                logger.LogWarning(
                    "Concurrency conflict setting stock for product {ProductId} at warehouse {WarehouseId}, retry {Attempt}/{MaxRetries}",
                    productId,
                    warehouseId,
                    attempt,
                    MaxConcurrencyRetries);
                await Task.Delay(attempt * 50, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogError(
                    ex,
                    "Concurrency conflict setting stock for product {ProductId} at warehouse {WarehouseId} after {MaxRetries} retries",
                    productId,
                    warehouseId,
                    MaxConcurrencyRetries);
                result = new CrudResult<bool>();
                result.AddErrorMessage("Stock was modified concurrently. Please try again.");
                return result;
            }
        }
        }
        finally
        {
            stockLock.Release();
        }

        if (appliedBefore)
        {
            result.ResultObject = true;
            result.AddWarningMessage("The stock was already changed by an earlier attempt.");
            return result;
        }

        if (result.Success && stockChanged)
        {
            await PublishStockAdjustedAsync(
                new StockAdjustedNotification(productId, warehouseId, previousStock, stock, parameters.Reason ?? "Stock set manually"));

            if (isTracked && stock < previousStock)
            {
                await PublishLowStockIfThresholdMetAsync(productId, warehouseId, productName, stock, effectiveReorderPoint);
            }
        }

        // After scope completes, check if we need to reassign default
        if (shouldCheckDefaultReassignment && productRootId.HasValue)
        {
            await ChooseAvailableDefaultVariantAsync(productRootId.Value);
        }

        return result;
    }

    private static Task<bool> IsMovementRecordedAsync(MerchelloDbContext db, Guid? movementId, CancellationToken cancellationToken) =>
        movementId is { } id
            ? db.InventoryMovements.AnyAsync(m => m.Id == id, cancellationToken)
            : Task.FromResult(false);

    /// <summary>
    /// Adjusts stock level by a positive or negative amount.
    /// If adjustment affects availability (goes to 0 or becomes available from 0),
    /// triggers automatic reassignment to ensure the default variant is available.
    /// </summary>
    public async Task<CrudResult<bool>> AdjustStock(
        StockAdjustmentParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();

        if (!await IsWarehouseAllowedInActiveStoreAsync(parameters.WarehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (parameters.Adjustment == 0)
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Adjustment quantity cannot be zero",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);

        var shouldCheckDefaultReassignment = false;
        Guid? productRootId = null;
        var previousStock = 0;
        var updatedStock = 0;
        var isTracked = false;
        int? effectiveReorderPoint = null;
        string? productName = null;

        var appliedBefore = false;
        var adjustStockLock = InventoryService.GetStockLock(parameters.ProductId, parameters.WarehouseId);
        await adjustStockLock.WaitAsync(cancellationToken);
        try
        {
        for (var attempt = 1; attempt <= MaxConcurrencyRetries; attempt++)
        {
            result = new CrudResult<bool>();
            shouldCheckDefaultReassignment = false;
            productRootId = null;
            previousStock = 0;
            updatedStock = 0;
            isTracked = false;
            effectiveReorderPoint = null;
            productName = null;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        if (await IsMovementRecordedAsync(db, parameters.MovementId, cancellationToken))
                        {
                            appliedBefore = true;
                            return false;
                        }

                        var productWarehouse = await db.ProductWarehouses
                            .Include(pw => pw.Product)
                            .FirstOrDefaultAsync(
                                pw => pw.ProductId == parameters.ProductId && pw.WarehouseId == parameters.WarehouseId,
                                cancellationToken);

                        if (productWarehouse == null ||
                            (allowedProductRootIds != null &&
                             (productWarehouse.Product == null || !allowedProductRootIds.Contains(productWarehouse.Product.ProductRootId))))
                        {
                            result.Messages.Add(new Shared.Models.ResultMessage
                            {
                                Message = "Product stock record not found at this warehouse",
                                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                            });
                            return false;
                        }

                        var oldStock = productWarehouse.Stock;
                        var oldAvailable = oldStock - productWarehouse.ReservedStock;
                        var newStock = oldStock + parameters.Adjustment;

                        if (newStock < 0)
                        {
                            result.Messages.Add(new Shared.Models.ResultMessage
                            {
                                Message = $"Cannot adjust stock: would result in negative stock ({newStock})",
                                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                            });
                            return false;
                        }

                        productWarehouse.Stock = newStock;
                        previousStock = oldStock;
                        updatedStock = newStock;
                        isTracked = productWarehouse.TrackStock;
                        effectiveReorderPoint = productWarehouse.ReorderPoint;
                        productName = productWarehouse.Product?.Name;

                        db.InventoryMovements.Add(_movementFactory.Create(
                            parameters.MovementId ?? GuidExtensions.NewSequentialGuid,
                            parameters.ProductId,
                            parameters.WarehouseId,
                            InventoryMovementType.ManualAdjustment,
                            stockBefore: oldStock,
                            stockAfter: newStock,
                            reservedBefore: productWarehouse.ReservedStock,
                            reservedAfter: productWarehouse.ReservedStock,
                            reason: parameters.Reason,
                            actorName: parameters.ActorName));

                        if (productWarehouse.TrackStock && productWarehouse.Product != null)
                        {
                            var newAvailable = newStock - productWarehouse.ReservedStock;

                            // Check if default variant becoming unavailable (stock going to 0)
                            if (productWarehouse.Product.Default && newAvailable <= 0)
                            {
                                shouldCheckDefaultReassignment = true;
                                productRootId = productWarehouse.Product.ProductRootId;
                            }
                            // Check if non-default variant becoming available (was 0, now > 0)
                            else if (!productWarehouse.Product.Default && oldAvailable <= 0 && newAvailable > 0)
                            {
                                shouldCheckDefaultReassignment = true;
                                productRootId = productWarehouse.Product.ProductRootId;
                            }
                        }

                        logger.LogInformation(
                            "Stock adjusted for product {ProductId} at warehouse {WarehouseId}: {OldStock} -> {NewStock} (adjustment: {Adjustment}, reason: {Reason})",
                            parameters.ProductId,
                            parameters.WarehouseId,
                            oldStock,
                            newStock,
                            parameters.Adjustment,
                            parameters.Reason ?? "Not specified");

                        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                        result.ResultObject = true;
                        return true;
                    });
                    scope.Complete();
                }

                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                logger.LogWarning(
                    "Concurrency conflict adjusting stock for product {ProductId} at warehouse {WarehouseId}, retry {Attempt}/{MaxRetries}",
                    parameters.ProductId,
                    parameters.WarehouseId,
                    attempt,
                    MaxConcurrencyRetries);
                await Task.Delay(attempt * 50, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogError(
                    ex,
                    "Concurrency conflict adjusting stock for product {ProductId} at warehouse {WarehouseId} after {MaxRetries} retries",
                    parameters.ProductId,
                    parameters.WarehouseId,
                    MaxConcurrencyRetries);
                result = new CrudResult<bool>();
                result.AddErrorMessage("Stock was modified concurrently. Please try again.");
                return result;
            }
        }
        }
        finally
        {
            adjustStockLock.Release();
        }

        if (appliedBefore)
        {
            result.ResultObject = true;
            result.AddWarningMessage("The stock was already changed by an earlier attempt.");
            return result;
        }

        if (result.Success && result.ResultObject)
        {
            await PublishStockAdjustedAsync(new StockAdjustedNotification(
                parameters.ProductId,
                parameters.WarehouseId,
                previousStock,
                updatedStock,
                parameters.Reason ?? "Manual stock adjustment"));

            if (isTracked && updatedStock < previousStock)
            {
                await PublishLowStockIfThresholdMetAsync(
                    parameters.ProductId,
                    parameters.WarehouseId,
                    productName,
                    updatedStock,
                    effectiveReorderPoint);
            }
        }

        // After scope completes, check if we need to reassign default
        if (shouldCheckDefaultReassignment && productRootId.HasValue)
        {
            await ChooseAvailableDefaultVariantAsync(productRootId.Value);
        }

        return result;
    }

    /// <summary>
    /// Transfers stock from one warehouse to another
    /// </summary>
    public async Task<CrudResult<bool>> TransferStock(
        TransferStockParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var productId = parameters.ProductId;
        var fromWarehouseId = parameters.FromWarehouseId;
        var toWarehouseId = parameters.ToWarehouseId;
        var quantity = parameters.Quantity;

        var result = new CrudResult<bool>();

        var allowedWarehouses = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouses != null &&
            (!allowedWarehouses.Contains(fromWarehouseId) || !allowedWarehouses.Contains(toWarehouseId)))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (quantity <= 0)
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Quantity must be positive",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (fromWarehouseId == toWarehouseId)
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Cannot transfer to the same warehouse",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);

        var fromStockBefore = 0;
        var fromStockAfter = 0;
        var toStockBefore = 0;
        var toStockAfter = 0;
        var fromTracked = false;
        int? fromReorderPoint = null;
        string? productName = null;

        var transferStockLocks = InventoryService.GetSortedStockLocks(
            [(productId, fromWarehouseId), (productId, toWarehouseId)]);
        var acquiredTransferLocks = 0;
        try
        {
        foreach (var sem in transferStockLocks)
        {
            await sem.WaitAsync(cancellationToken);
            acquiredTransferLocks++;
        }

        for (var attempt = 1; attempt <= MaxConcurrencyRetries; attempt++)
        {
            result = new CrudResult<bool>();
            fromStockBefore = 0;
            fromStockAfter = 0;
            toStockBefore = 0;
            toStockAfter = 0;
            fromTracked = false;
            fromReorderPoint = null;
            productName = null;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        // Get source warehouse stock (include Product so we can ensure destination ProductRootWarehouse exists)
                        var fromStock = await db.ProductWarehouses
                            .Include(pw => pw.Product)
                            .FirstOrDefaultAsync(
                                pw => pw.ProductId == productId && pw.WarehouseId == fromWarehouseId,
                                cancellationToken);

                        if (fromStock == null ||
                            (allowedProductRootIds != null &&
                             (fromStock.Product == null || !allowedProductRootIds.Contains(fromStock.Product.ProductRootId))))
                        {
                            result.Messages.Add(new Shared.Models.ResultMessage
                            {
                                Message = "Source warehouse does not have this product",
                                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                            });
                            return false;
                        }

                        // Check available stock (Stock - ReservedStock) if tracking is enabled
                        var availableStock = fromStock.TrackStock
                            ? fromStock.Stock - fromStock.ReservedStock
                            : fromStock.Stock;

                        if (availableStock < quantity)
                        {
                            result.Messages.Add(new Shared.Models.ResultMessage
                            {
                                Message = fromStock.TrackStock
                                    ? $"Insufficient available stock in source warehouse: {availableStock} available ({fromStock.Stock} total - {fromStock.ReservedStock} reserved)"
                                    : $"Insufficient stock in source warehouse: {fromStock.Stock} < {quantity}",
                                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                            });
                            return false;
                        }

                        // Get or create destination warehouse stock
                        var toStock = await db.ProductWarehouses
                            .FirstOrDefaultAsync(
                                pw => pw.ProductId == productId && pw.WarehouseId == toWarehouseId,
                                cancellationToken);

                        if (toStock == null)
                        {
                            // Validate destination warehouse exists
                            var warehouseExists = await db.Warehouses
                                .AnyAsync(w => w.Id == toWarehouseId, cancellationToken);

                            if (!warehouseExists)
                            {
                                result.Messages.Add(new Shared.Models.ResultMessage
                                {
                                    Message = "Destination warehouse not found",
                                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                                });
                                return false;
                            }

                            toStock = new ProductWarehouse
                            {
                                ProductId = productId,
                                WarehouseId = toWarehouseId,
                                Stock = 0,
                                TrackStock = fromStock.TrackStock
                            };
                            db.ProductWarehouses.Add(toStock);

                            if (fromStock.Product != null)
                            {
                                await EnsureProductRootWarehouseAssociationAsync(
                                    db,
                                    fromStock.Product.ProductRootId,
                                    toWarehouseId,
                                    cancellationToken);
                            }
                        }

                        fromStockBefore = fromStock.Stock;
                        toStockBefore = toStock.Stock;
                        fromTracked = fromStock.TrackStock;
                        fromReorderPoint = fromStock.ReorderPoint;
                        productName = fromStock.Product?.Name;

                        // Perform transfer
                        fromStock.Stock -= quantity;
                        toStock.Stock += quantity;
                        fromStockAfter = fromStock.Stock;
                        toStockAfter = toStock.Stock;

                        var transferId = GuidExtensions.NewSequentialGuid;
                        var transferReason = string.IsNullOrWhiteSpace(parameters.Reason)
                            ? "Warehouse stock transfer"
                            : parameters.Reason.Trim();

                        db.InventoryMovements.Add(_movementFactory.Create(
                            productId,
                            fromWarehouseId,
                            InventoryMovementType.TransferOut,
                            stockBefore: fromStockBefore,
                            stockAfter: fromStockAfter,
                            reservedBefore: fromStock.ReservedStock,
                            reservedAfter: fromStock.ReservedStock,
                            reason: transferReason,
                            referenceId: transferId,
                            referenceType: "Transfer",
                            actorName: parameters.ActorName));

                        db.InventoryMovements.Add(_movementFactory.Create(
                            productId,
                            toWarehouseId,
                            InventoryMovementType.TransferIn,
                            stockBefore: toStockBefore,
                            stockAfter: toStockAfter,
                            reservedBefore: toStock.ReservedStock,
                            reservedAfter: toStock.ReservedStock,
                            reason: transferReason,
                            referenceId: transferId,
                            referenceType: "Transfer",
                            actorName: parameters.ActorName));

                        logger.LogInformation(
                            "Transferred {Quantity} units of product {ProductId} from warehouse {FromWarehouse} to {ToWarehouse}",
                            quantity,
                            productId,
                            fromWarehouseId,
                            toWarehouseId);

                        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

                        result.ResultObject = true;
                        return true;
                    });
                    scope.Complete();
                }

                break;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxConcurrencyRetries)
            {
                logger.LogWarning(
                    "Concurrency conflict transferring stock for product {ProductId} from {FromWarehouse} to {ToWarehouse}, retry {Attempt}/{MaxRetries}",
                    productId,
                    fromWarehouseId,
                    toWarehouseId,
                    attempt,
                    MaxConcurrencyRetries);
                await Task.Delay(attempt * 50, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogError(
                    ex,
                    "Concurrency conflict transferring stock for product {ProductId} from {FromWarehouse} to {ToWarehouse} after {MaxRetries} retries",
                    productId,
                    fromWarehouseId,
                    toWarehouseId,
                    MaxConcurrencyRetries);
                result = new CrudResult<bool>();
                result.AddErrorMessage("Stock was modified concurrently. Please try again.");
                return result;
            }
        }
        }
        finally
        {
            for (var i = acquiredTransferLocks - 1; i >= 0; i--)
            {
                transferStockLocks[i].Release();
            }
        }

        if (result.Success && result.ResultObject)
        {
            var reason = string.IsNullOrWhiteSpace(parameters.Reason) ? "Warehouse stock transfer" : parameters.Reason.Trim();
            await PublishStockAdjustedAsync(
                new StockAdjustedNotification(productId, fromWarehouseId, fromStockBefore, fromStockAfter, reason));
            await PublishStockAdjustedAsync(
                new StockAdjustedNotification(productId, toWarehouseId, toStockBefore, toStockAfter, reason));

            if (fromTracked)
            {
                await PublishLowStockIfThresholdMetAsync(
                    productId,
                    fromWarehouseId,
                    productName,
                    fromStockAfter,
                    fromReorderPoint);
            }
        }

        return result;
    }

    private static async Task EnsureProductRootWarehouseAssociationAsync(
        MerchelloDbContext db,
        Guid productRootId,
        Guid warehouseId,
        CancellationToken cancellationToken)
    {
        var exists = await db.ProductRootWarehouses
            .AnyAsync(prw => prw.ProductRootId == productRootId && prw.WarehouseId == warehouseId, cancellationToken);
        if (exists)
        {
            return;
        }

        var existingPriorities = await db.ProductRootWarehouses
            .Where(prw => prw.ProductRootId == productRootId)
            .Select(prw => prw.PriorityOrder)
            .ToListAsync(cancellationToken);

        var nextPriority = existingPriorities.Count > 0 ? existingPriorities.Max() + 1 : 1;

        db.ProductRootWarehouses.Add(new ProductRootWarehouse
        {
            ProductRootId = productRootId,
            WarehouseId = warehouseId,
            PriorityOrder = nextPriority
        });
    }

    /// <summary>
    /// Gets all warehouses
    /// </summary>
    public async Task<List<Warehouse>> GetWarehouses(CancellationToken cancellationToken = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Warehouses.AsNoTracking().AsQueryable();
            if (allowedWarehouseIds != null)
            {
                query = query.Where(w => allowedWarehouseIds.Contains(w.Id));
            }

            return await query.OrderBy(w => w.Name).ToListAsync(cancellationToken);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all warehouse stock levels for a product
    /// </summary>
    public async Task<List<ProductStockLevel>> GetProductStockLevels(
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds is { Count: 0 })
        {
            return [];
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ProductWarehouses
                .AsNoTracking()
                .Where(pw => pw.ProductId == productId);

            if (allowedWarehouseIds != null)
            {
                query = query.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId));
            }

            if (allowedProductRootIds != null)
            {
                query = query.Where(pw => pw.Product != null && allowedProductRootIds.Contains(pw.Product.ProductRootId));
            }

            return await query
                .Include(pw => pw.Warehouse)
                .Select(pw => new ProductStockLevel
                {
                    WarehouseId = pw.WarehouseId,
                    WarehouseName = pw.Warehouse.Name,
                    WarehouseCode = pw.Warehouse.Code,
                    Stock = pw.Stock,
                    ReservedStock = pw.ReservedStock,
                    TrackStock = pw.TrackStock,
                    ReorderPoint = pw.ReorderPoint,
                    ReorderQuantity = pw.ReorderQuantity
                })
                .ToListAsync(cancellationToken);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all products in a warehouse, optionally filtered to low stock only
    /// </summary>
    public async Task<List<WarehouseInventoryItem>> GetWarehouseInventory(
        Guid warehouseId,
        bool lowStockOnly = false,
        CancellationToken cancellationToken = default)
    {
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            return [];
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        var fallbackLowStockThreshold = await ResolveFallbackLowStockThresholdAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await QueryWarehouseInventoryAsync(db, warehouseId, allowedWarehouseIds: null, allowedProductRootIds, lowStockOnly, fallbackLowStockThreshold, cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all products below their reorder point across all or specific warehouse(s)
    /// </summary>
    public async Task<List<WarehouseInventoryItem>> GetLowStockProducts(
        Guid? warehouseId = null,
        CancellationToken cancellationToken = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null)
        {
            if (allowedWarehouseIds.Count == 0 || (warehouseId.HasValue && !allowedWarehouseIds.Contains(warehouseId.Value)))
            {
                return [];
            }
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        var fallbackLowStockThreshold = await ResolveFallbackLowStockThresholdAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await QueryWarehouseInventoryAsync(db, warehouseId, allowedWarehouseIds, allowedProductRootIds, lowStockOnly: true, fallbackLowStockThreshold, cancellationToken));
        scope.Complete();
        return result;
    }

    private async Task<int?> ResolveFallbackLowStockThresholdAsync(CancellationToken cancellationToken)
    {
        if (storeSettingsService == null)
        {
            return null;
        }

        var storeThreshold = (await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken))
            .Merchello.LowStockThreshold;
        return storeThreshold > 0 ? storeThreshold : null;
    }

    private static async Task<List<WarehouseInventoryItem>> QueryWarehouseInventoryAsync(
        MerchelloDbContext db,
        Guid? warehouseId,
        HashSet<Guid>? allowedWarehouseIds,
        HashSet<Guid>? allowedProductRootIds,
        bool lowStockOnly,
        int? fallbackLowStockThreshold,
        CancellationToken cancellationToken)
    {
        IQueryable<ProductWarehouse> query = db.ProductWarehouses
            .AsNoTracking();

        if (warehouseId.HasValue)
        {
            query = query.Where(pw => pw.WarehouseId == warehouseId.Value);
        }
        else if (allowedWarehouseIds != null)
        {
            query = query.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId));
        }

        if (allowedProductRootIds != null)
        {
            query = query.Where(pw => pw.Product != null && allowedProductRootIds.Contains(pw.Product.ProductRootId));
        }

        if (lowStockOnly)
        {
            if (fallbackLowStockThreshold is > 0)
            {
                var threshold = fallbackLowStockThreshold.Value;
                query = query.Where(pw =>
                    (pw.ReorderPoint.HasValue &&
                        (pw.TrackStock
                            ? (pw.Stock - pw.ReservedStock) <= pw.ReorderPoint.Value
                            : pw.Stock <= pw.ReorderPoint.Value)) ||
                    (!pw.ReorderPoint.HasValue &&
                        pw.TrackStock &&
                        (pw.Stock - pw.ReservedStock) <= threshold));
            }
            else
            {
                // Check available stock (Stock - ReservedStock) for tracked items, total Stock for untracked
                query = query.Where(pw => pw.ReorderPoint.HasValue &&
                    (pw.TrackStock
                        ? (pw.Stock - pw.ReservedStock) <= pw.ReorderPoint.Value
                        : pw.Stock <= pw.ReorderPoint.Value));
            }
        }

        var records = await query
            .Include(pw => pw.Product)
            .Select(pw => new
            {
                pw.WarehouseId,
                Item = new WarehouseInventoryItem
                {
                    ProductId = pw.ProductId,
                    ProductName = pw.Product.Name,
                    Sku = pw.Product.Sku,
                    Stock = pw.Stock,
                    ReservedStock = pw.ReservedStock,
                    TrackStock = pw.TrackStock,
                    ReorderPoint = pw.ReorderPoint ?? (pw.TrackStock ? fallbackLowStockThreshold : null),
                    ReorderQuantity = pw.ReorderQuantity
                }
            })
            .ToListAsync(cancellationToken);
        if (lowStockOnly && records.Count > 0)
        {
            var watched = await LowStockRule.LoadWatchedAsync(db, query, cancellationToken);
            records.RemoveAll(r => !watched.Contains((r.Item.ProductId, r.WarehouseId)));
        }

        return records.ConvertAll(r => r.Item);
    }

    #endregion

    #region Warehouse List and Detail DTOs

    /// <summary>
    /// Gets all warehouses as list DTOs with summary data
    /// </summary>
    public async Task<List<WarehouseListDto>> GetWarehouseListAsync(CancellationToken cancellationToken = default)
    {
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Warehouses
                .AsNoTracking()
                .Include(w => w.Supplier)
                .Include(w => w.FulfilmentProviderConfiguration)
                .Include(w => w.ShippingOptions)
                .AsSplitQuery()
                .AsQueryable();

            if (allowedWarehouseIds != null)
            {
                query = query.Where(w => allowedWarehouseIds.Contains(w.Id));
            }

            return await query
                .OrderBy(w => w.Name)
                .Select(w => new WarehouseListDto
                {
                    Id = w.Id,
                    Name = w.Name,
                    Code = w.Code,
                    SupplierId = w.SupplierId,
                    SupplierName = w.Supplier != null ? w.Supplier.Name : null,
                    ServiceRegionCount = w.ServiceRegions.Count,
                    ShippingOptionCount = w.ShippingOptions.Count,
                    AllowLocalPickup = w.AllowLocalPickup,
                    AddressSummary = BuildAddressSummary(w.Address),
                    DateUpdated = w.DateUpdated
                })
                .ToListAsync(cancellationToken);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a warehouse by ID as detail DTO with nested service regions
    /// </summary>
    public async Task<WarehouseDetailDto?> GetWarehouseDetailAsync(Guid warehouseId, CancellationToken cancellationToken = default)
    {
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var warehouse = await db.Warehouses
                .AsNoTracking()
                .Include(w => w.Supplier)
                .Include(w => w.FulfilmentProviderConfiguration)
                
                .Include(w => w.ShippingOptions)
                .AsSplitQuery()
                .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

            if (warehouse == null)
                return null;

            var fulfilmentProvider = await FulfilmentProviderLink.GetSharedAsync(
                db, warehouse.FulfilmentProviderConfiguration, cancellationToken);
            return new WarehouseDetailDto
            {
                Id = warehouse.Id,
                Name = warehouse.Name,
                Code = warehouse.Code,
                SupplierId = warehouse.SupplierId,
                SupplierName = warehouse.Supplier?.Name,
                FulfilmentProviderConfigurationId = fulfilmentProvider?.Id,
                FulfilmentProviderName = fulfilmentProvider?.DisplayName,
                Address = MapAddress(warehouse.Address),
                ServiceRegions = warehouse.ServiceRegions
                    .OrderBy(r => r.CountryCode)
                    .ThenBy(r => r.RegionCode)
                    .Select(r => new ServiceRegionDto
                    {
                        Id = r.Id,
                        CountryCode = r.CountryCode,
                        RegionCode = r.RegionCode,
                        IsExcluded = r.IsExcluded,
                        RegionDisplay = BuildRegionDisplay(r.CountryCode, r.RegionCode)
                    })
                    .ToList(),
                ShippingOptionCount = warehouse.ShippingOptions.Count,
                AllowLocalPickup = warehouse.AllowLocalPickup,
                PickupInstructions = warehouse.PickupInstructions,
                ExpectedReadyTimeLabel = warehouse.ExpectedReadyTimeLabel,
                PickupOperatingHours = warehouse.PickupOperatingHours,
                DateCreated = warehouse.DateCreated,
                DateUpdated = warehouse.DateUpdated
            };
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a warehouse by ID
    /// </summary>
    public async Task<Warehouse?> GetWarehouseByIdAsync(Guid warehouseId, CancellationToken cancellationToken = default)
    {
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Warehouses
                .AsNoTracking()
                .Include(w => w.Supplier)
                
                .AsSplitQuery()
                .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken));
        scope.Complete();
        return result;
    }

    private static string? BuildAddressSummary(Address? address)
    {
        if (address == null)
            return null;

        List<string> parts = [];
        if (!string.IsNullOrWhiteSpace(address.TownCity))
            parts.Add(address.TownCity);
        if (!string.IsNullOrWhiteSpace(address.Country))
            parts.Add(address.Country);
        else if (!string.IsNullOrWhiteSpace(address.CountryCode))
            parts.Add(address.CountryCode);

        return parts.Count > 0 ? string.Join(", ", parts) : null;
    }

    private static List<ShippingOptionExcludedRegion> NormalizeExcludedRegions(
        IReadOnlyCollection<(string CountryCode, string? RegionCode)>? exclusions)
    {
        if (exclusions is not { Count: > 0 })
        {
            return [];
        }

        return exclusions
            .Where(x => !string.IsNullOrWhiteSpace(x.CountryCode))
            .Select(x => new ShippingOptionExcludedRegion
            {
                CountryCode = x.CountryCode.Trim().ToUpperInvariant(),
                RegionCode = string.IsNullOrWhiteSpace(x.RegionCode)
                    ? null
                    : x.RegionCode.Trim().ToUpperInvariant()
            })
            .GroupBy(x => $"{x.CountryCode}:{x.RegionCode ?? string.Empty}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
    }

    private static AddressDto MapAddress(Address address)
    {
        return new AddressDto
        {
            Name = address.Name,
            Company = address.Company,
            AddressOne = address.AddressOne,
            AddressTwo = address.AddressTwo,
            TownCity = address.TownCity,
            CountyState = string.IsNullOrWhiteSpace(address.CountyState?.Name)
                ? address.CountyState?.RegionCode
                : address.CountyState?.Name,
            RegionCode = address.CountyState?.RegionCode,
            PostalCode = address.PostalCode,
            Country = address.Country,
            CountryCode = address.CountryCode,
            Email = address.Email,
            Phone = address.Phone
        };
    }

    private static string BuildRegionDisplay(string countryCode, string? regionCode)
    {
        // Returns ISO 3166-2 format (e.g., "US-CA", "GB-ENG")
        if (string.IsNullOrWhiteSpace(regionCode))
            return countryCode;
        return $"{countryCode}-{regionCode}";
    }

    #endregion

    #region Service Region Management

    /// <summary>
    /// Adds a service region to a warehouse
    /// </summary>
    public async Task<CrudResult<WarehouseServiceRegion>> AddServiceRegionAsync(
        Guid warehouseId,
        CreateServiceRegionDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<WarehouseServiceRegion>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Country code is required",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                // Validate warehouse exists
                var warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

                if (warehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                // Check for duplicate
                var normalizedCountry = dto.CountryCode.Trim().ToUpperInvariant();
                var normalizedState = normalizedCountry == "*" || string.IsNullOrWhiteSpace(dto.RegionCode)
                    ? null
                    : dto.RegionCode.Trim().ToUpperInvariant();

                var regions = warehouse.ServiceRegions;
                var exists = regions.Any(r =>
                    string.Equals(r.CountryCode?.Trim(), normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(string.IsNullOrWhiteSpace(r.RegionCode) ? null : r.RegionCode.Trim(), normalizedState, StringComparison.OrdinalIgnoreCase));

                if (exists)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "A service region with this country and state/province already exists",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var region = new WarehouseServiceRegion
                {
                    CountryCode = normalizedCountry,
                    RegionCode = normalizedState,
                    IsExcluded = dto.IsExcluded
                };

                regions.Add(region);
                warehouse.SetServiceRegions(regions);
                warehouse.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = region;
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        await InvalidateLocationCachesAsync(cancellationToken);

        return result;
    }

    /// <summary>
    /// Updates a service region
    /// </summary>
    public async Task<CrudResult<WarehouseServiceRegion>> UpdateServiceRegionAsync(
        Guid warehouseId,
        Guid regionId,
        CreateServiceRegionDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<WarehouseServiceRegion>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        if (string.IsNullOrWhiteSpace(dto.CountryCode))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Country code is required",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

                if (warehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var regions = warehouse.ServiceRegions;
                var region = regions.FirstOrDefault(r => r.Id == regionId);
                if (region == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Service region not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var normalizedCountry = dto.CountryCode.Trim().ToUpperInvariant();
                var normalizedState = normalizedCountry == "*" || string.IsNullOrWhiteSpace(dto.RegionCode)
                    ? null
                    : dto.RegionCode.Trim().ToUpperInvariant();

                // Check for duplicate (excluding current region)
                var duplicate = regions.Any(r =>
                    r.Id != regionId &&
                    string.Equals(r.CountryCode?.Trim(), normalizedCountry, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(string.IsNullOrWhiteSpace(r.RegionCode) ? null : r.RegionCode.Trim(), normalizedState, StringComparison.OrdinalIgnoreCase));

                if (duplicate)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "A service region with this country and state/province already exists",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                region.CountryCode = normalizedCountry;
                region.RegionCode = normalizedState;
                region.IsExcluded = dto.IsExcluded;

                warehouse.SetServiceRegions(regions);
                warehouse.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = region;
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        await InvalidateLocationCachesAsync(cancellationToken);

        return result;
    }

    /// <summary>
    /// Deletes a service region
    /// </summary>
    public async Task<CrudResult<bool>> DeleteServiceRegionAsync(
        Guid warehouseId,
        Guid regionId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

                if (warehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var regions = warehouse.ServiceRegions;
                var removed = regions.RemoveAll(r => r.Id == regionId);
                if (removed == 0)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Service region not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                warehouse.SetServiceRegions(regions);
                warehouse.DateUpdated = DateTime.UtcNow;

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = true;
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        await InvalidateLocationCachesAsync(cancellationToken);

        return result;
    }

    public async Task<CrudResult<ServiceRegionsBatchResultDto>> AddServiceRegionsBatchAsync(
        Guid warehouseId,
        CreateServiceRegionsBatchDto dto,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ServiceRegionsBatchResultDto>();
        if (!await IsWarehouseAllowedInActiveStoreAsync(warehouseId, cancellationToken))
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "Warehouse not found",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        var normalizedCountries = (dto.CountryCodes ?? [])
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c.Trim().ToUpperInvariant())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (normalizedCountries.Count == 0)
        {
            result.Messages.Add(new Shared.Models.ResultMessage
            {
                Message = "At least one country code is required",
                ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
            });
            return result;
        }

        // Only apply RegionCode when targeting a single non-wildcard country
        var normalizedRegion = normalizedCountries.Count == 1 && normalizedCountries[0] != "*" && !string.IsNullOrWhiteSpace(dto.RegionCode)
            ? dto.RegionCode.Trim().ToUpperInvariant()
            : null;

        bool saved;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var warehouse = await db.Warehouses
                    .FirstOrDefaultAsync(w => w.Id == warehouseId, cancellationToken);

                if (warehouse == null)
                {
                    result.Messages.Add(new Shared.Models.ResultMessage
                    {
                        Message = "Warehouse not found",
                        ResultMessageType = Shared.Models.Enums.ResultMessageType.Error
                    });
                    return false;
                }

                var regions = warehouse.ServiceRegions;
                var createdCount = 0;
                var updatedCount = 0;
                var skippedCount = 0;
                var affectedRegions = new List<WarehouseServiceRegion>();

                foreach (var countryCode in normalizedCountries)
                {
                    var stateCode = countryCode == "*" ? null : normalizedRegion;
                    var existing = regions.FirstOrDefault(r =>
                        string.Equals(r.CountryCode?.Trim(), countryCode, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(string.IsNullOrWhiteSpace(r.RegionCode) ? null : r.RegionCode.Trim(), stateCode, StringComparison.OrdinalIgnoreCase));

                    if (existing != null)
                    {
                        if (dto.UpdateExisting && existing.IsExcluded != dto.IsExcluded)
                        {
                            existing.IsExcluded = dto.IsExcluded;
                            updatedCount++;
                            affectedRegions.Add(existing);
                        }
                        else
                        {
                            skippedCount++;
                        }

                        continue;
                    }

                    var created = new WarehouseServiceRegion
                    {
                        CountryCode = countryCode,
                        RegionCode = stateCode,
                        IsExcluded = dto.IsExcluded
                    };
                    regions.Add(created);
                    createdCount++;
                    affectedRegions.Add(created);
                }

                if (createdCount > 0 || updatedCount > 0)
                {
                    warehouse.SetServiceRegions(regions);
                    warehouse.DateUpdated = DateTime.UtcNow;
                    await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                    if (!result.Success)
                    {
                        return false;
                    }
                }

                result.ResultObject = new ServiceRegionsBatchResultDto
                {
                    CreatedCount = createdCount,
                    UpdatedCount = updatedCount,
                    SkippedCount = skippedCount,
                    Regions = affectedRegions
                        .OrderBy(r => r.CountryCode)
                        .ThenBy(r => r.RegionCode)
                        .Select(r => new ServiceRegionDto
                        {
                            Id = r.Id,
                            CountryCode = r.CountryCode,
                            RegionCode = r.RegionCode,
                            IsExcluded = r.IsExcluded,
                            RegionDisplay = BuildRegionDisplay(r.CountryCode, r.RegionCode)
                        })
                        .ToList()
                };
                return true;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }

        if (saved && result.Success && (result.ResultObject?.CreatedCount > 0 || result.ResultObject?.UpdatedCount > 0))
        {
            await InvalidateLocationCachesAsync(cancellationToken);
        }

        return result;
    }

    private async Task InvalidateLocationCachesAsync(CancellationToken cancellationToken)
    {
        if (cacheService != null)
        {
            await cacheService.RemoveByTagAsync(Constants.CacheTags.Locations, cancellationToken);
            await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, cancellationToken);
        }
    }

    /// <inheritdoc />
    public async Task<WarehouseInventoryPageDto> GetWarehouseInventoryPagedAsync(
        WarehouseInventoryQueryParameters parameters,
        CancellationToken cancellationToken = default) =>
        await GetCrossLocationInventoryPagedAsync(
            new CrossLocationInventoryQueryParameters
            {
                WarehouseId = parameters.WarehouseId,
                Search = parameters.Search,
                LowStockOnly = parameters.LowStockOnly,
                Page = parameters.Page,
                PageSize = parameters.PageSize
            },
            cancellationToken);

    public async Task<WarehouseInventoryPageDto> GetCrossLocationInventoryPagedAsync(
        CrossLocationInventoryQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null &&
            (allowedWarehouseIds.Count == 0 ||
             (parameters.WarehouseId.HasValue && !allowedWarehouseIds.Contains(parameters.WarehouseId.Value))))
        {
            return new WarehouseInventoryPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0
            };
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new WarehouseInventoryPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0
            };
        }

        var fallbackThreshold = await ResolveFallbackLowStockThresholdAsync(cancellationToken);
        var effectiveFallback = fallbackThreshold ?? 5;

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.ProductWarehouses
                .AsNoTracking()
                .Include(pw => pw.Product)
                    .ThenInclude(p => p.ProductRoot)
                .Include(pw => pw.Warehouse)
                .Where(pw => pw.Product != null && pw.Product.ProductRoot != null && !pw.Product.ProductRoot.IsDigitalProduct);

            if (parameters.WarehouseId.HasValue)
            {
                var whId = parameters.WarehouseId.Value;
                query = query.Where(pw => pw.WarehouseId == whId);
            }
            else if (allowedWarehouseIds != null)
            {
                query = query.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId));
            }

            if (allowedProductRootIds != null)
            {
                query = query.Where(pw => allowedProductRootIds.Contains(pw.Product.ProductRootId));
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLower();
                query = query.Where(pw =>
                    (pw.Product.Name != null && pw.Product.Name.ToLower().Contains(term)) ||
                    (pw.Product.ProductRoot.RootName != null && pw.Product.ProductRoot.RootName.ToLower().Contains(term)) ||
                    (pw.Product.Sku != null && pw.Product.Sku.ToLower().Contains(term)) ||
                    (pw.Product.ProductRoot.Vendor != null && pw.Product.ProductRoot.Vendor.ToLower().Contains(term)) ||
                    (pw.Warehouse != null && pw.Warehouse.Name != null && pw.Warehouse.Name.ToLower().Contains(term)));
            }

            var statusFilter = parameters.StockStatus?.Trim().ToLowerInvariant();
            if (parameters.LowStockOnly)
            {
                query = query.Where(pw =>
                    pw.TrackStock &&
                    ((pw.ReorderPoint.HasValue && (pw.Stock - pw.ReservedStock) <= pw.ReorderPoint.Value) ||
                     (!pw.ReorderPoint.HasValue && fallbackThreshold.HasValue && (pw.Stock - pw.ReservedStock) <= fallbackThreshold.Value)));
            }
            else if (statusFilter == "low-stock")
            {
                query = query.Where(pw =>
                    pw.TrackStock &&
                    (pw.Stock - pw.ReservedStock) > 0 &&
                    ((pw.ReorderPoint.HasValue && (pw.Stock - pw.ReservedStock) <= pw.ReorderPoint.Value) ||
                     (!pw.ReorderPoint.HasValue && (pw.Stock - pw.ReservedStock) <= effectiveFallback)));
            }
            else if (statusFilter == "out-of-stock")
            {
                query = query.Where(pw =>
                    pw.TrackStock &&
                    !pw.AllowBackorder &&
                    pw.ReservedStock <= pw.Stock &&
                    (pw.Stock - pw.ReservedStock) <= 0);
            }
            else if (statusFilter == "backordered")
            {
                query = query.Where(pw => pw.TrackStock && pw.ReservedStock > pw.Stock);
            }
            else if (statusFilter == "backorder-open")
            {
                query = query.Where(pw =>
                    pw.TrackStock &&
                    pw.AllowBackorder &&
                    pw.ReservedStock <= pw.Stock &&
                    (pw.Stock - pw.ReservedStock) <= 0);
            }
            else if (statusFilter == "in-stock")
            {
                query = query.Where(pw =>
                    pw.TrackStock &&
                    ((pw.ReorderPoint.HasValue && (pw.Stock - pw.ReservedStock) > pw.ReorderPoint.Value) ||
                     (!pw.ReorderPoint.HasValue && (pw.Stock - pw.ReservedStock) > effectiveFallback)));
            }
            else if (statusFilter == "untracked")
            {
                query = query.Where(pw => !pw.TrackStock);
            }

            var totalItems = await query.CountAsync(cancellationToken);
            var totalPages = totalItems == 0 ? 0 : (int)Math.Ceiling(totalItems / (double)pageSize);

            var rows = await query
                .OrderBy(pw => pw.Product.ProductRoot.RootName ?? string.Empty)
                .ThenBy(pw => pw.Product.Name ?? string.Empty)
                .ThenBy(pw => pw.Product.Sku ?? string.Empty)
                .ThenBy(pw => pw.Warehouse != null && pw.Warehouse.Name != null ? pw.Warehouse.Name : string.Empty)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(pw => new
                {
                    pw.ProductId,
                    ProductRootId = pw.Product.ProductRootId,
                    pw.WarehouseId,
                    WarehouseName = pw.Warehouse != null ? pw.Warehouse.Name : null,
                    ProductRootName = pw.Product.ProductRoot.RootName,
                    ProductName = pw.Product.Name,
                    Sku = pw.Product.Sku,
                    pw.Stock,
                    pw.ReservedStock,
                    pw.TrackStock,
                    pw.ReorderPoint,
                    pw.ReorderQuantity,
                    pw.AllowBackorder,
                    pw.BackorderLimit,
                    IsPreOrder = pw.Product.IsPreOrder,
                    ExpectedReleaseDateUtc = pw.Product.ExpectedReleaseDateUtc
                })
                .ToListAsync(cancellationToken);

            var items = rows.Select(r =>
            {
                var available = r.TrackStock ? Math.Max(0, r.Stock - r.ReservedStock) : 0;
                var backorderedQty = r.TrackStock ? Math.Max(0, r.ReservedStock - r.Stock) : 0;
                var effectiveThreshold = r.ReorderPoint ?? effectiveFallback;
                var isLowStock = r.TrackStock && available > 0 && available <= effectiveThreshold;
                var isOutOfStock = r.TrackStock && available <= 0;
                var displayName = ProductDisplayName.Combine(r.ProductRootName, r.ProductName);

                string stockStatus;
                string stockStatusLabel;
                string stockStatusCssClass;
                if (!r.TrackStock)
                {
                    stockStatus = "Untracked";
                    stockStatusLabel = "Untracked";
                    stockStatusCssClass = "default";
                }
                else if (backorderedQty > 0)
                {
                    stockStatus = "Backordered";
                    stockStatusLabel = "Backordered";
                    stockStatusCssClass = "warning";
                }
                else if (isOutOfStock)
                {
                    stockStatus = r.AllowBackorder ? "BackorderOpen" : "OutOfStock";
                    stockStatusLabel = r.AllowBackorder ? "Backorder Open" : "Out of Stock";
                    stockStatusCssClass = r.AllowBackorder ? "warning" : "danger";
                }
                else if (isLowStock)
                {
                    stockStatus = "LowStock";
                    stockStatusLabel = "Low Stock";
                    stockStatusCssClass = "warning";
                }
                else
                {
                    stockStatus = "InStock";
                    stockStatusLabel = "In Stock";
                    stockStatusCssClass = "positive";
                }

                return new WarehouseInventoryItemDto
                {
                    ProductId = r.ProductId,
                    ProductRootId = r.ProductRootId,
                    WarehouseId = r.WarehouseId,
                    WarehouseName = r.WarehouseName,
                    ProductName = displayName,
                    Sku = r.Sku,
                    Stock = r.Stock,
                    ReservedStock = r.ReservedStock,
                    AvailableStock = available,
                    TrackStock = r.TrackStock,
                    ReorderPoint = r.ReorderPoint,
                    ReorderQuantity = r.ReorderQuantity,
                    IsLowStock = isLowStock,
                    AllowBackorder = r.AllowBackorder,
                    BackorderLimit = r.BackorderLimit,
                    BackorderedQuantity = backorderedQty,
                    IsPreOrder = r.IsPreOrder,
                    ExpectedReleaseDateUtc = r.ExpectedReleaseDateUtc,
                    StockStatus = stockStatus,
                    StockStatusLabel = stockStatusLabel,
                    StockStatusCssClass = stockStatusCssClass
                };
            }).ToList();

            return new WarehouseInventoryPageDto
            {
                Items = items,
                Page = page,
                PageSize = pageSize,
                TotalItems = totalItems,
                TotalPages = totalPages
            };
        });
        scope.Complete();

        return result;
    }

    /// <inheritdoc />
    public async Task<InventoryMovementPageDto> GetInventoryMovementsAsync(
        InventoryMovementQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 200);
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null &&
            (allowedWarehouseIds.Count == 0 ||
             (parameters.WarehouseId.HasValue && !allowedWarehouseIds.Contains(parameters.WarehouseId.Value))))
        {
            return new InventoryMovementPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0
            };
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return new InventoryMovementPageDto
            {
                Items = [],
                Page = page,
                PageSize = pageSize,
                TotalItems = 0,
                TotalPages = 0
            };
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.InventoryMovements
                .AsNoTracking()
                .Include(m => m.Product)
                .Include(m => m.Warehouse)
                .AsQueryable();

            if (allowedProductRootIds != null)
            {
                query = query.Where(m => m.Product != null && allowedProductRootIds.Contains(m.Product.ProductRootId));
            }

            if (parameters.WarehouseId.HasValue)
            {
                query = query.Where(m => m.WarehouseId == parameters.WarehouseId.Value);
            }
            else if (allowedWarehouseIds != null)
            {
                query = query.Where(m => allowedWarehouseIds.Contains(m.WarehouseId));
            }

            if (parameters.ProductId.HasValue)
            {
                query = query.Where(m => m.ProductId == parameters.ProductId.Value);
            }

            if (parameters.MovementType.HasValue)
            {
                query = query.Where(m => m.MovementType == parameters.MovementType.Value);
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLower();
                query = query.Where(m =>
                    (m.Product != null && m.Product.Name != null && m.Product.Name.ToLower().Contains(term)) ||
                    (m.Product != null && m.Product.ProductRoot.RootName != null && m.Product.ProductRoot.RootName.ToLower().Contains(term)) ||
                    (m.Product != null && m.Product.Sku != null && m.Product.Sku.ToLower().Contains(term)) ||
                    (m.Reason != null && m.Reason.ToLower().Contains(term)) ||
                    (m.ActorName != null && m.ActorName.ToLower().Contains(term)));
            }

            var totalItems = await query.CountAsync(cancellationToken);
            var totalPages = totalItems == 0 ? 0 : (int)Math.Ceiling(totalItems / (double)pageSize);

            var rows = await query
                .OrderByDescending(m => m.DateCreatedUtc)
                .ThenByDescending(m => m.Id)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .Select(m => new
                {
                    RootName = m.Product != null ? m.Product.ProductRoot.RootName : null,
                    Movement = new InventoryMovementDto
                    {
                        Id = m.Id,
                        ProductId = m.ProductId,
                        ProductRootId = m.Product != null ? m.Product.ProductRootId : (Guid?)null,
                        ProductName = m.Product != null ? m.Product.Name : null,
                        Sku = m.Product != null ? m.Product.Sku : null,
                        WarehouseId = m.WarehouseId,
                        WarehouseName = m.Warehouse != null ? m.Warehouse.Name : null,
                        MovementType = m.MovementType,
                        QuantityDelta = m.QuantityDelta,
                        ReservedDelta = m.ReservedDelta,
                        StockBefore = m.StockBefore,
                        StockAfter = m.StockAfter,
                        ReservedBefore = m.ReservedBefore,
                        ReservedAfter = m.ReservedAfter,
                        Reason = m.Reason,
                        ReferenceId = m.ReferenceId,
                        ReferenceType = m.ReferenceType,
                        ActorName = m.ActorName,
                        DateCreatedUtc = m.DateCreatedUtc
                    }
                })
                .ToListAsync(cancellationToken);

            foreach (var row in rows)
            {
                row.Movement.ProductName = ProductDisplayName.Combine(row.RootName, row.Movement.ProductName);
                row.Movement.MovementTypeLabel = GetMovementTypeLabel(row.Movement.MovementType);
            }

            return new InventoryMovementPageDto
            {
                Items = rows.ConvertAll(row => row.Movement),
                Page = page,
                PageSize = pageSize,
                TotalItems = totalItems,
                TotalPages = totalPages
            };
        });
        scope.Complete();

        return result;
    }

    /// <summary>
    /// Tells the handlers about a saved change. A failure must not reach the caller, who would take the change for not made.
    /// </summary>
    private async Task PublishStockAdjustedAsync(StockAdjustedNotification notification)
    {
        try
        {
            await notificationPublisher.PublishAsync(notification, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The stock of product {ProductId} was saved, but announcing it failed.", notification.ProductId);
        }
    }

    /// <summary>
    /// Runs after the stock is saved, so a failure must not reach the caller.
    /// </summary>
    private async Task ChooseAvailableDefaultVariantAsync(Guid productRootId)
    {
        try
        {
            await productService.EnsureDefaultVariantIsAvailableAsync(productRootId, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError(
                ex, "The stock was saved, but choosing an available default variant of product {ProductRootId} failed.", productRootId);
        }
    }

    /// <summary>
    /// Warns when little is left. The change is already saved, so a failure must not reach the caller: it would take the
    /// change for not made, and the work that follows would be skipped.
    /// </summary>
    private async Task PublishLowStockIfThresholdMetAsync(
        Guid productId,
        Guid warehouseId,
        string? productName,
        int currentStock,
        int? reorderPoint)
    {
        try
        {
            var effectiveThreshold = reorderPoint ?? await ResolveFallbackLowStockThresholdAsync(CancellationToken.None);
            if (effectiveThreshold.HasValue &&
                currentStock <= effectiveThreshold.Value &&
                await IsWatchedForLowStockAsync(productId, warehouseId))
            {
                await notificationPublisher.PublishAsync(
                    new LowStockNotification(productId, warehouseId, productName, currentStock, effectiveThreshold.Value),
                    CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The stock of product {ProductId} was saved, but the low stock warning failed.", productId);
        }
    }

    private async Task<bool> IsWatchedForLowStockAsync(Guid productId, Guid warehouseId)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var isWatched = await scope.ExecuteWithContextAsync(db =>
            LowStockRule.IsWatchedAsync(db, productId, warehouseId, CancellationToken.None));
        scope.Complete();
        return isWatched;
    }

    private static string GetMovementTypeLabel(InventoryMovementType movementType) => movementType switch
    {
        InventoryMovementType.ManualSet => "Manual Set",
        InventoryMovementType.ManualAdjustment => "Manual Adjustment",
        InventoryMovementType.Reserved => "Reserved",
        InventoryMovementType.ReservationReleased => "Reservation Released",
        InventoryMovementType.Allocated => "Allocated (Shipped)",
        InventoryMovementType.AllocationReversed => "Allocation Reversed",
        InventoryMovementType.AllocationRestoredToReservation => "Restored to Reservation",
        InventoryMovementType.TransferOut => "Transfer Out",
        InventoryMovementType.TransferIn => "Transfer In",
        InventoryMovementType.FulfilmentSync => "Fulfilment Sync",
        _ => movementType.ToString()
    };

    #endregion
}


