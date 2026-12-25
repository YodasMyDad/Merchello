using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Fulfilment.Services;

/// <summary>
/// Service for syncing products and inventory with fulfilment providers.
/// </summary>
public class FulfilmentSyncService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IFulfilmentProviderManager providerManager,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<FulfilmentSettings> settings,
    ILogger<FulfilmentSyncService> logger,
    InventoryMovementFactory? inventoryMovementFactory = null,
    IStoreContext? storeContext = null,
    IProviderSettingsProtector? providerSettingsProtector = null) : IFulfilmentSyncService
{
    private const int MaxInventoryRetryAttempts = 5;
    private readonly FulfilmentSettings _settings = settings.Value;
    private readonly InventoryMovementFactory _movementFactory = inventoryMovementFactory ?? new InventoryMovementFactory();
    private readonly IProviderSettingsProtector _settingsProtector = providerSettingsProtector ?? new PassthroughProviderSettingsProtector();

    /// <inheritdoc />
    public async Task<FulfilmentSyncLog> SyncProductsAsync(Guid providerConfigId, CancellationToken cancellationToken = default)
    {
        var syncLog = new FulfilmentSyncLog
        {
            ProviderConfigurationId = providerConfigId,
            SyncType = FulfilmentSyncType.ProductsOut,
            Status = FulfilmentSyncStatus.Running,
            StartedAt = DateTime.UtcNow
        };

        // Create initial log entry
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.FulfilmentSyncLogs.Add(syncLog);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        try
        {
            // Get the provider configuration
            var registeredProvider = await providerManager.GetConfiguredProviderAsync(providerConfigId, cancellationToken);
            if (registeredProvider == null)
            {
                syncLog.Status = FulfilmentSyncStatus.Failed;
                syncLog.ErrorMessage = $"Provider configuration {providerConfigId} not found.";
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            if (!registeredProvider.IsEnabled)
            {
                syncLog.Status = FulfilmentSyncStatus.Failed;
                syncLog.ErrorMessage = $"Provider '{registeredProvider.Metadata.Key}' is disabled.";
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            if (!registeredProvider.Metadata.SupportsProductSync)
            {
                syncLog.Status = FulfilmentSyncStatus.Failed;
                syncLog.ErrorMessage = $"Provider '{registeredProvider.Metadata.Key}' does not support product sync.";
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            // Get all products that should be synced (scoped to active store catalog & linked/allowed warehouses)
            var products = await GetProductsForSyncAsync(providerConfigId, registeredProvider.Configuration, cancellationToken);
            syncLog.ItemsProcessed = products.Count;

            if (products.Count == 0)
            {
                syncLog.Status = FulfilmentSyncStatus.Completed;
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            // Map to fulfilment products
            var fulfilmentProducts = products.Select(MapToFulfilmentProduct).ToList();

            // Sync to provider
            logger.LogInformation("Syncing {Count} products to provider {ProviderKey}",
                fulfilmentProducts.Count, registeredProvider.Metadata.Key);

            var result = await registeredProvider.Provider.SyncProductsAsync(fulfilmentProducts, cancellationToken);

            syncLog.ItemsSucceeded = result.ItemsSucceeded;
            syncLog.ItemsFailed = result.ItemsFailed;
            syncLog.Status = result.Success ? FulfilmentSyncStatus.Completed : FulfilmentSyncStatus.Failed;

            if (result.Errors.Count > 0)
            {
                syncLog.ErrorMessage = string.Join(Environment.NewLine, result.Errors);
            }

            syncLog.CompletedAt = DateTime.UtcNow;
            await SaveSyncLogAsync(syncLog, cancellationToken);

            logger.LogInformation("Product sync completed for provider {ProviderKey}. Processed: {Processed}, Succeeded: {Succeeded}, Failed: {Failed}",
                registeredProvider.Metadata.Key, syncLog.ItemsProcessed, syncLog.ItemsSucceeded, syncLog.ItemsFailed);

            // Publish notification
            var config = registeredProvider.Configuration;
            if (config == null)
            {
                using var scope = efCoreScopeProvider.CreateScope();
                config = await scope.ExecuteWithContextAsync(async db =>
                    await db.ProviderConfigurations
                        .OfType<FulfilmentProviderConfiguration>()
                        .FirstOrDefaultAsync(c => c.Id == providerConfigId, cancellationToken));
                scope.Complete();
            }

            if (config != null)
            {
                await notificationPublisher.PublishAsync(
                    new FulfilmentProductSyncedNotification(config, syncLog),
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception during product sync for provider configuration {ConfigId}", providerConfigId);

            syncLog.Status = FulfilmentSyncStatus.Failed;
            syncLog.ErrorMessage = ex.Message;
            syncLog.CompletedAt = DateTime.UtcNow;
            await SaveSyncLogAsync(syncLog, cancellationToken);
        }

        return syncLog;
    }

    /// <inheritdoc />
    public async Task<FulfilmentSyncLog> SyncInventoryAsync(Guid providerConfigId, CancellationToken cancellationToken = default)
    {
        var syncLog = new FulfilmentSyncLog
        {
            ProviderConfigurationId = providerConfigId,
            SyncType = FulfilmentSyncType.InventoryIn,
            Status = FulfilmentSyncStatus.Running,
            StartedAt = DateTime.UtcNow
        };

        // Create initial log entry
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                db.FulfilmentSyncLogs.Add(syncLog);
                await db.SaveChangesAsync(cancellationToken);
                return true;
            });
            scope.Complete();
        }

        try
        {
            // Get the provider configuration
            var registeredProvider = await providerManager.GetConfiguredProviderAsync(providerConfigId, cancellationToken);
            if (registeredProvider == null)
            {
                syncLog.Status = FulfilmentSyncStatus.Failed;
                syncLog.ErrorMessage = $"Provider configuration {providerConfigId} not found.";
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            if (!registeredProvider.IsEnabled)
            {
                syncLog.Status = FulfilmentSyncStatus.Failed;
                syncLog.ErrorMessage = $"Provider '{registeredProvider.Metadata.Key}' is disabled.";
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            if (!registeredProvider.Metadata.SupportsInventorySync)
            {
                syncLog.Status = FulfilmentSyncStatus.Failed;
                syncLog.ErrorMessage = $"Provider '{registeredProvider.Metadata.Key}' does not support inventory sync.";
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            // Which orders the provider certainly knows is only clear before its list is read.
            var providerReservations = await StartReservationsAsync(providerConfigId, registeredProvider, cancellationToken);

            // Get inventory levels from provider
            logger.LogInformation("Fetching inventory levels from provider {ProviderKey}", registeredProvider.Metadata.Key);

            var inventoryLevels = await registeredProvider.Provider.GetInventoryLevelsAsync(cancellationToken);
            syncLog.ItemsProcessed = inventoryLevels.Count;

            if (inventoryLevels.Count == 0)
            {
                syncLog.Status = FulfilmentSyncStatus.Completed;
                syncLog.CompletedAt = DateTime.UtcNow;
                await SaveSyncLogAsync(syncLog, cancellationToken);
                return syncLog;
            }

            // Get provider configuration for sync mode
            var config = registeredProvider.Configuration;
            if (config == null)
            {
                using var configScope = efCoreScopeProvider.CreateScope();
                config = await configScope.ExecuteWithContextAsync(async db =>
                    await db.ProviderConfigurations
                        .OfType<FulfilmentProviderConfiguration>()
                        .FirstOrDefaultAsync(c => c.Id == providerConfigId, cancellationToken));
                configScope.Complete();
            }

            var syncMode = config?.InventorySyncMode ?? InventorySyncMode.Full;

            // Resolve SKU -> linked warehouse targets in a short read-only scope before taking per-row stock locks
            var succeeded = 0;
            var failed = 0;
            var errors = new List<string>();
            var providerKey = config?.ProviderKey ?? "FulfilmentSync";

            Dictionary<string, Guid> productsBySku = new(StringComparer.OrdinalIgnoreCase);
            Dictionary<Guid, List<(Guid WarehouseId, string? WarehouseCode)>> productWarehousesByProductId = [];
            var hasLinkedWarehouses = false;

            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                await readScope.ExecuteWithContextAsync<bool>(async db =>
                {
                    // When syncing a secondary-store override, shared/inherited warehouses still reference the Global
                    // FulfilmentProviderConfiguration.Id for the same ProviderKey. Include both IDs and intersect
                    // with the store's warehouse allow-list when scoped to a store.
                    var matchingConfigIds = new List<Guid> { providerConfigId };
                    if (config?.StoreId.HasValue == true && !string.IsNullOrWhiteSpace(config.ProviderKey))
                    {
                        var globalConfigIds = await db.ProviderConfigurations
                            .OfType<FulfilmentProviderConfiguration>()
                            .AsNoTracking()
                            .Where(c => c.StoreId == null && c.ProviderKey == config.ProviderKey)
                            .Select(c => c.Id)
                            .ToListAsync(cancellationToken);

                        foreach (var globalId in globalConfigIds)
                        {
                            if (!matchingConfigIds.Contains(globalId))
                            {
                                matchingConfigIds.Add(globalId);
                            }
                        }
                    }

                    var linkedWarehouseQuery = db.Warehouses
                        .AsNoTracking()
                        .Where(w => (w.FulfilmentProviderConfigurationId.HasValue &&
                                     matchingConfigIds.Contains(w.FulfilmentProviderConfigurationId.Value)) ||
                                    (w.FulfilmentProviderConfigurationId == null &&
                                     w.Supplier != null &&
                                     w.Supplier.DefaultFulfilmentProviderConfigurationId.HasValue &&
                                     matchingConfigIds.Contains(w.Supplier.DefaultFulfilmentProviderConfigurationId.Value)));

                    Guid? scopedStoreId = config?.StoreId;
                    if (!scopedStoreId.HasValue &&
                        storeContext != null &&
                        !storeContext.IsAllStoresScope &&
                        storeContext.CurrentStoreId != Guid.Empty)
                    {
                        scopedStoreId = storeContext.CurrentStoreId;
                    }

                    if (scopedStoreId.HasValue)
                    {
                        var restrictWarehouses = await db.MerchelloStores
                            .AsNoTracking()
                            .Where(s => s.Id == scopedStoreId.Value)
                            .Select(s => s.RestrictWarehousesToAssigned)
                            .FirstOrDefaultAsync(cancellationToken);

                        if (restrictWarehouses)
                        {
                            var allowedIds = await db.MerchelloStoreWarehouses
                                .AsNoTracking()
                                .Where(sw => sw.StoreId == scopedStoreId.Value)
                                .Select(sw => sw.WarehouseId)
                                .ToListAsync(cancellationToken);
                            linkedWarehouseQuery = linkedWarehouseQuery.Where(w => allowedIds.Contains(w.Id));
                        }
                    }

                    var linkedWarehouseIds = await linkedWarehouseQuery
                        .Select(w => w.Id)
                        .ToListAsync(cancellationToken);

                    if (linkedWarehouseIds.Count == 0)
                    {
                        logger.LogWarning(
                            "No warehouses are linked to fulfilment provider configuration {ConfigId}; skipping inventory updates.",
                            providerConfigId);
                        return true;
                    }

                    hasLinkedWarehouses = true;

                    var normalizedSkus = inventoryLevels
                        .Select(l => l.Sku?.Trim())
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    if (normalizedSkus.Count > 0)
                    {
                        foreach (var skuBatch in normalizedSkus.Chunk(500))
                        {
                            var batchList = skuBatch.ToList();
                            var products = await db.Products
                                .Where(p => p.Sku != null && batchList.Contains(p.Sku))
                                .Select(p => new { p.Id, p.Sku })
                                .AsNoTracking()
                                .ToListAsync(cancellationToken);

                            foreach (var p in products)
                            {
                                if (!string.IsNullOrWhiteSpace(p.Sku))
                                {
                                    productsBySku.TryAdd(p.Sku.Trim(), p.Id);
                                }
                            }
                        }

                        var productIds = productsBySku.Values.Distinct().ToList();
                        foreach (var productIdBatch in productIds.Chunk(500))
                        {
                            var batchIds = productIdBatch.ToList();
                            var productWarehouses = await db.ProductWarehouses
                                .AsNoTracking()
                                .Where(pw => batchIds.Contains(pw.ProductId) &&
                                             linkedWarehouseIds.Contains(pw.WarehouseId))
                                .Select(pw => new { pw.ProductId, pw.WarehouseId, WarehouseCode = pw.Warehouse != null ? pw.Warehouse.Code : null })
                                .ToListAsync(cancellationToken);

                            foreach (var pw in productWarehouses)
                            {
                                if (!productWarehousesByProductId.TryGetValue(pw.ProductId, out var list))
                                {
                                    list = [];
                                    productWarehousesByProductId[pw.ProductId] = list;
                                }

                                list.Add((pw.WarehouseId, pw.WarehouseCode));
                            }
                        }
                    }

                    return true;
                });

                readScope.Complete();
            }

            // Apply each SKU update under InventoryService's striped StockLock with per-row optimistic concurrency retry
            if (hasLinkedWarehouses)
            {
                var reservedStock = await LoadReservedStockAsync(
                    providerReservations, productWarehousesByProductId.Keys, onlyProductId: null, cancellationToken);
                foreach (var level in inventoryLevels)
                {
                    try
                    {
                        var target = ResolveInventoryTarget(level, productsBySku, productWarehousesByProductId);
                        if (!target.HasValue)
                        {
                            logger.LogDebug(
                                "SKU {Sku} not matched to a warehouse linked to provider {ConfigId}, skipping inventory update",
                                level.Sku,
                                providerConfigId);
                            continue;
                        }

                        var (productId, warehouseId) = target.Value;
                        var updated = await ApplySingleInventoryLevelWithRetryAsync(
                            productId,
                            warehouseId,
                            level,
                            syncMode,
                            syncLog.Id,
                            providerReservations,
                            reservedStock,
                            providerKey,
                            cancellationToken);

                        if (updated)
                        {
                            succeeded++;
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        var errorMsg = $"Failed to update inventory for SKU {level.Sku}: {ex.Message}";
                        errors.Add(errorMsg);
                        logger.LogWarning(ex, "Failed to update inventory for SKU {Sku}", level.Sku);
                    }
                }
            }

            syncLog.ItemsSucceeded = succeeded;
            syncLog.ItemsFailed = failed;
            syncLog.Status = failed == 0 ? FulfilmentSyncStatus.Completed : FulfilmentSyncStatus.Failed;

            if (errors.Count > 0)
            {
                syncLog.ErrorMessage = string.Join(Environment.NewLine, errors.Take(10));
                if (errors.Count > 10)
                {
                    syncLog.ErrorMessage += $"{Environment.NewLine}... and {errors.Count - 10} more errors.";
                }
            }

            syncLog.CompletedAt = DateTime.UtcNow;
            await SaveSyncLogAsync(syncLog, cancellationToken);

            logger.LogInformation("Inventory sync completed for provider {ProviderKey}. Processed: {Processed}, Succeeded: {Succeeded}, Failed: {Failed}",
                registeredProvider.Metadata.Key, syncLog.ItemsProcessed, syncLog.ItemsSucceeded, syncLog.ItemsFailed);

            // Publish notification
            if (config != null)
            {
                await notificationPublisher.PublishAsync(
                    new FulfilmentInventoryUpdatedNotification(config, syncLog, inventoryLevels),
                    cancellationToken);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Exception during inventory sync for provider configuration {ConfigId}", providerConfigId);

            syncLog.Status = FulfilmentSyncStatus.Failed;
            syncLog.ErrorMessage = ex.Message;
            syncLog.CompletedAt = DateTime.UtcNow;
            await SaveSyncLogAsync(syncLog, cancellationToken);
        }

        return syncLog;
    }

    /// <inheritdoc />
    public async Task<PaginatedList<FulfilmentSyncLog>> GetSyncHistoryAsync(
        FulfilmentSyncLogQueryParameters parameters,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.FulfilmentSyncLogs
                .Include(l => l.ProviderConfiguration)
                .ApplyStoreScope(storeContext, l => l.ProviderConfiguration != null ? l.ProviderConfiguration.StoreId : null)
                .AsQueryable();

            // Apply filters
            if (parameters.ProviderConfigurationId.HasValue)
            {
                query = query.Where(l => l.ProviderConfigurationId == parameters.ProviderConfigurationId.Value);
            }

            if (parameters.SyncType.HasValue)
            {
                query = query.Where(l => l.SyncType == parameters.SyncType.Value);
            }

            if (parameters.Status.HasValue)
            {
                query = query.Where(l => l.Status == parameters.Status.Value);
            }

            if (parameters.FromDate.HasValue)
            {
                query = query.Where(l => l.StartedAt >= parameters.FromDate.Value);
            }

            if (parameters.ToDate.HasValue)
            {
                query = query.Where(l => l.StartedAt <= parameters.ToDate.Value);
            }

            // Clamp pagination parameters
            var page = Math.Max(1, parameters.Page);
            var pageSize = Math.Clamp(parameters.PageSize, 1, 200);

            // Get total count
            var totalCount = await query.CountAsync(cancellationToken);

            // Apply ordering and pagination
            var items = await query
                .OrderByDescending(l => l.StartedAt)
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            return new PaginatedList<FulfilmentSyncLog>(items, totalCount, page, pageSize);
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<FulfilmentSyncLog?> GetSyncLogByIdAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.FulfilmentSyncLogs
                .Include(l => l.ProviderConfiguration)
                .ApplyStoreScope(storeContext, l => l.ProviderConfiguration != null ? l.ProviderConfiguration.StoreId : null)
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == id, cancellationToken));
        scope.Complete();
        return result;
    }

    private async Task SaveSyncLogAsync(FulfilmentSyncLog syncLog, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            var existing = await db.FulfilmentSyncLogs.FirstOrDefaultAsync(x => x.Id == syncLog.Id, cancellationToken);
            if (existing == null)
            {
                db.FulfilmentSyncLogs.Add(syncLog);
            }
            else
            {
                existing.ProviderConfigurationId = syncLog.ProviderConfigurationId;
                existing.SyncType = syncLog.SyncType;
                existing.Status = syncLog.Status;
                existing.ItemsProcessed = syncLog.ItemsProcessed;
                existing.ItemsSucceeded = syncLog.ItemsSucceeded;
                existing.ItemsFailed = syncLog.ItemsFailed;
                existing.ErrorMessage = syncLog.ErrorMessage;
                existing.StartedAt = syncLog.StartedAt;
                existing.CompletedAt = syncLog.CompletedAt;
            }

            await db.SaveChangesAsync(cancellationToken);
            return true;
        });
        scope.Complete();
    }

    /// <summary>
    /// Gets products that should be synced to the target fulfilment provider,
    /// enforcing active store catalog/warehouse restrictions and provider-linked warehouses.
    /// </summary>
    private async Task<List<Product>> GetProductsForSyncAsync(
        Guid providerConfigId,
        FulfilmentProviderConfiguration? config,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var products = await scope.ExecuteWithContextAsync(async db =>
        {
            var effectiveConfig = config ?? await db.ProviderConfigurations
                .OfType<FulfilmentProviderConfiguration>()
                .AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == providerConfigId, cancellationToken);

            // Determine effective store scope(s) to enforce catalog & warehouse allow-lists
            List<Guid>? scopedStoreIds = null;
            if (effectiveConfig?.StoreId.HasValue == true)
            {
                scopedStoreIds = [effectiveConfig.StoreId.Value];
            }
            else if (storeContext != null)
            {
                var filter = storeContext.GetScopeFilter();
                if (!filter.IsAllStores && filter.StoreId != Guid.Empty)
                {
                    scopedStoreIds = [filter.StoreId];
                }
                else if (filter.IsAllStores && filter.AllowedStoreIds != null)
                {
                    scopedStoreIds = filter.AllowedStoreIds.ToList();
                }
            }

            HashSet<Guid>? allowedProductRootIds = null;
            HashSet<Guid>? allowedWarehouseIds = null;
            if (scopedStoreIds != null)
            {
                if (scopedStoreIds.Count == 0)
                {
                    return new List<Product>();
                }

                var stores = await db.MerchelloStores
                    .AsNoTracking()
                    .Where(s => scopedStoreIds.Contains(s.Id))
                    .Select(s => new { s.Id, s.RestrictCatalogToAssignedProducts, s.RestrictWarehousesToAssigned })
                    .ToListAsync(cancellationToken);

                if (stores.Count > 0 && stores.All(s => s.RestrictCatalogToAssignedProducts))
                {
                    var ids = await db.MerchelloStoreProducts
                        .AsNoTracking()
                        .Where(sp => scopedStoreIds.Contains(sp.StoreId))
                        .Select(sp => sp.ProductRootId)
                        .Distinct()
                        .ToListAsync(cancellationToken);
                    allowedProductRootIds = ids.ToHashSet();
                    if (allowedProductRootIds.Count == 0)
                    {
                        return new List<Product>();
                    }
                }

                if (stores.Count > 0 && stores.All(s => s.RestrictWarehousesToAssigned))
                {
                    var whIds = await db.MerchelloStoreWarehouses
                        .AsNoTracking()
                        .Where(sw => scopedStoreIds.Contains(sw.StoreId))
                        .Select(sw => sw.WarehouseId)
                        .Distinct()
                        .ToListAsync(cancellationToken);
                    allowedWarehouseIds = whIds.ToHashSet();
                    if (allowedWarehouseIds.Count == 0)
                    {
                        return new List<Product>();
                    }
                }
            }

            // Resolve warehouses linked to this provider (including Global config for the same ProviderKey on store overrides)
            var matchingConfigIds = new List<Guid> { providerConfigId };
            if (effectiveConfig?.StoreId.HasValue == true && !string.IsNullOrWhiteSpace(effectiveConfig.ProviderKey))
            {
                var globalConfigIds = await db.ProviderConfigurations
                    .OfType<FulfilmentProviderConfiguration>()
                    .AsNoTracking()
                    .Where(c => c.StoreId == null && c.ProviderKey == effectiveConfig.ProviderKey)
                    .Select(c => c.Id)
                    .ToListAsync(cancellationToken);

                foreach (var globalId in globalConfigIds)
                {
                    if (!matchingConfigIds.Contains(globalId))
                    {
                        matchingConfigIds.Add(globalId);
                    }
                }
            }

            var linkedWarehouseIds = await db.Warehouses
                .AsNoTracking()
                .Where(w => (w.FulfilmentProviderConfigurationId.HasValue &&
                             matchingConfigIds.Contains(w.FulfilmentProviderConfigurationId.Value)) ||
                            (w.FulfilmentProviderConfigurationId == null &&
                             w.Supplier != null &&
                             w.Supplier.DefaultFulfilmentProviderConfigurationId.HasValue &&
                             matchingConfigIds.Contains(w.Supplier.DefaultFulfilmentProviderConfigurationId.Value)))
                .Select(w => w.Id)
                .ToListAsync(cancellationToken);

            HashSet<Guid>? targetWarehouseIds = null;
            if (linkedWarehouseIds.Count > 0)
            {
                targetWarehouseIds = allowedWarehouseIds != null
                    ? linkedWarehouseIds.Where(id => allowedWarehouseIds.Contains(id)).ToHashSet()
                    : linkedWarehouseIds.ToHashSet();

                if (targetWarehouseIds.Count == 0)
                {
                    return new List<Product>();
                }
            }
            else if (allowedWarehouseIds != null)
            {
                targetWarehouseIds = allowedWarehouseIds;
            }

            var query = db.Products
                .Include(p => p.ProductRoot)
                .Include(p => p.ProductWarehouses)
                .Where(p => !string.IsNullOrEmpty(p.Sku))
                .Where(p => !p.ProductRoot.IsDigitalProduct)
                .Where(p => p.CanPurchase)
                .AsNoTracking();

            if (allowedProductRootIds != null)
            {
                query = query.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
            }

            if (targetWarehouseIds != null)
            {
                query = query.Where(p =>
                    p.ProductWarehouses.Any(pw => targetWarehouseIds.Contains(pw.WarehouseId)) ||
                    p.ProductRoot.ProductRootWarehouses.Any(prw => targetWarehouseIds.Contains(prw.WarehouseId)));
            }

            return await query.ToListAsync(cancellationToken);
        });
        scope.Complete();
        return products;
    }

    /// <summary>
    /// Maps a Product to a FulfilmentProduct for syncing.
    /// </summary>
    private static FulfilmentProduct MapToFulfilmentProduct(Product product)
    {
        // Get first package configuration for dimensions if available
        var package = product.PackageConfigurations.FirstOrDefault()
            ?? product.ProductRoot?.DefaultPackageConfigurations?.FirstOrDefault();

        return new FulfilmentProduct
        {
            ProductId = product.Id,
            Sku = product.Sku!,
            Name = product.Name ?? product.ProductRoot?.RootName ?? "",
            Barcode = product.Gtin,
            Weight = package?.Weight,
            Length = package?.LengthCm,
            Width = package?.WidthCm,
            Height = package?.HeightCm,
            Cost = product.CostOfGoods,
            HsCode = product.HsCode,
            ExtendedData = []
        };
    }

    private (Guid ProductId, Guid WarehouseId)? ResolveInventoryTarget(
        FulfilmentInventoryLevel level,
        Dictionary<string, Guid> productsBySku,
        Dictionary<Guid, List<(Guid WarehouseId, string? WarehouseCode)>> productWarehousesByProductId)
    {
        if (string.IsNullOrWhiteSpace(level.Sku))
        {
            return null;
        }

        if (level.AvailableQuantity < 0)
        {
            logger.LogWarning("Received negative inventory quantity {Qty} for SKU {Sku}, skipping",
                level.AvailableQuantity, level.Sku);
            return null;
        }

        if (!productsBySku.TryGetValue(level.Sku.Trim(), out var productId) ||
            !productWarehousesByProductId.TryGetValue(productId, out var linkedWarehouses) ||
            linkedWarehouses.Count == 0)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(level.WarehouseCode))
        {
            var matched = linkedWarehouses.FirstOrDefault(pw =>
                string.Equals(pw.WarehouseCode, level.WarehouseCode.Trim(), StringComparison.OrdinalIgnoreCase));
            return matched.WarehouseId == Guid.Empty ? null : (productId, matched.WarehouseId);
        }

        if (linkedWarehouses.Count == 1)
        {
            return (productId, linkedWarehouses[0].WarehouseId);
        }

        logger.LogWarning(
            "Ambiguous warehouse match for SKU {Sku}: {Count} warehouses are linked to provider and no WarehouseCode was supplied. Skipping.",
            level.Sku,
            linkedWarehouses.Count);
        return null;
    }

    private async Task<ProviderReservations> StartReservationsAsync(
        Guid providerConfigId,
        RegisteredFulfilmentProvider registeredProvider,
        CancellationToken cancellationToken)
    {
        var provider = registeredProvider.Provider;
        var providerKey = registeredProvider.Configuration?.ProviderKey ?? registeredProvider.Metadata.Key;
        var rowWriter = await ProviderRowWriter.CreateAsync(
            Guid.Empty,
            () => Task.FromResult<IEnumerable<(string, bool, Func<CancellationToken, ValueTask<IEnumerable<ProviderConfigurationField>>>)>>(
                [(providerKey, ProviderCredentialResolver.IsBuiltIn(provider), provider.GetConfigurationFieldsAsync)]),
            _settingsProtector.Protect,
            json => _settingsProtector.IsProtected(json) ? _settingsProtector.Unprotect(json) : json,
            cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var reservations = await scope.ExecuteWithContextAsync(async db =>
            await ProviderReservations.StartAsync(
                db,
                await ProviderReservations.GetConfigurationIdsAsync(db, providerConfigId, providerKey, rowWriter, cancellationToken),
                cancellationToken));
        scope.Complete();
        return reservations;
    }

    private async Task<ProviderReservedStock> LoadReservedStockAsync(
        ProviderReservations providerReservations,
        IReadOnlyCollection<Guid> productIds,
        Guid? onlyProductId,
        CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var reservedStock = await scope.ExecuteWithContextAsync(db =>
            providerReservations.LoadAsync(db, productIds, onlyProductId, cancellationToken));
        scope.Complete();
        return reservedStock;
    }

    private async Task<bool> ApplySingleInventoryLevelWithRetryAsync(
        Guid productId,
        Guid warehouseId,
        FulfilmentInventoryLevel level,
        InventorySyncMode syncMode,
        Guid syncLogId,
        ProviderReservations providerReservations,
        ProviderReservedStock reservedStock,
        string providerKey,
        CancellationToken cancellationToken)
    {
        var stockAdjusted = false;
        var stockBeforeAdjustment = 0;
        var stockAfterAdjustment = 0;
        var handled = false;

        var stockLock = InventoryService.GetStockLock(productId, warehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
            var succeededAttempt = false;
            for (var attempt = 1; attempt <= MaxInventoryRetryAttempts; attempt++)
            {
                stockAdjusted = false;
                var mayReadAgain = attempt < MaxInventoryRetryAttempts;
                if (attempt > 1)
                {
                    reservedStock = await LoadReservedStockAsync(providerReservations, [productId], productId, cancellationToken);
                }

                try
                {
                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        handled = await scope.ExecuteWriteWithContextAsync(async db =>
                        {
                            var productWarehouse = await db.ProductWarehouses
                                .FirstOrDefaultAsync(
                                    pw => pw.ProductId == productId && pw.WarehouseId == warehouseId,
                                    cancellationToken);

                            if (productWarehouse == null)
                            {
                                return false;
                            }

                            if (!productWarehouse.TrackStock)
                            {
                                logger.LogDebug("Stock tracking disabled for product {ProductId} at warehouse {WarehouseId}, skipping update",
                                    productId, productWarehouse.WarehouseId);
                                return true;
                            }

                            if (mayReadAgain && !reservedStock.IsCurrent(productWarehouse))
                            {
                                throw new DbUpdateConcurrencyException("The stock changed after the reservations were read.");
                            }

                            // Apply update based on sync mode.
                            // The provider reports what is available after the orders it knows. Only what those have reserved
                            // is added back, and only as far as it is really there: an order that waits for stock, or that the
                            // provider never got, is not in its number.
                            var stockBefore = productWarehouse.Stock;
                            var reportedAvailable = Math.Max(0, level.AvailableQuantity);
                            var physicalInFlightReserved = reservedStock.GetLeftOut(productWarehouse, reportedAvailable);

                            switch (syncMode)
                            {
                                case InventorySyncMode.Full:
                                    productWarehouse.Stock = Math.Max(0, reportedAvailable + physicalInFlightReserved);
                                    logger.LogDebug(
                                        "Full sync: Set stock for SKU {Sku} to {Stock} (available {Available}, reserved at the provider {PhysicalReserved}, totalReserved {Reserved})",
                                        level.Sku, productWarehouse.Stock, reportedAvailable, physicalInFlightReserved, productWarehouse.ReservedStock);
                                    break;

                                case InventorySyncMode.Delta:
                                    var currentAvailable = Math.Max(0, stockBefore - physicalInFlightReserved);
                                    var adjustment = reportedAvailable - currentAvailable;

                                    if (adjustment != 0)
                                    {
                                        productWarehouse.Stock = Math.Max(0, stockBefore + adjustment);
                                        logger.LogDebug("Delta sync: Adjusted stock for SKU {Sku} by {Adjustment} to {Stock}",
                                            level.Sku, adjustment, productWarehouse.Stock);
                                    }
                                    break;
                            }

                            if (productWarehouse.Stock != stockBefore)
                            {
                                stockAdjusted = true;
                                stockBeforeAdjustment = stockBefore;
                                stockAfterAdjustment = productWarehouse.Stock;

                                db.InventoryMovements.Add(_movementFactory.Create(
                                    productWarehouse.ProductId,
                                    productWarehouse.WarehouseId,
                                    InventoryMovementType.FulfilmentSync,
                                    stockBefore: stockBefore,
                                    stockAfter: productWarehouse.Stock,
                                    reservedBefore: productWarehouse.ReservedStock,
                                    reservedAfter: productWarehouse.ReservedStock,
                                    reason: $"Fulfilment {syncMode} inventory sync ({providerKey})",
                                    referenceId: syncLogId,
                                    referenceType: "FulfilmentSync",
                                    actorName: providerKey));

                                await db.SaveChangesAsync(cancellationToken);
                            }

                            return true;
                        });

                        scope.Complete();
                    }

                    succeededAttempt = true;
                    break;
                }
                catch (DbUpdateConcurrencyException ex) when (attempt < MaxInventoryRetryAttempts)
                {
                    logger.LogWarning(
                        ex,
                        "Concurrency conflict syncing inventory for SKU {Sku} (product {ProductId}, warehouse {WarehouseId}), attempt {Attempt}/{MaxAttempts}",
                        level.Sku,
                        productId,
                        warehouseId,
                        attempt,
                        MaxInventoryRetryAttempts);
                }
            }

            if (!succeededAttempt)
            {
                throw new DbUpdateConcurrencyException(
                    $"Failed to sync inventory for SKU {level.Sku} after {MaxInventoryRetryAttempts} attempts due to concurrent modifications.");
            }
        }
        finally
        {
            stockLock.Release();
        }

        if (handled && stockAdjusted)
        {
            try
            {
                await notificationPublisher.PublishAsync(
                    new StockAdjustedNotification(
                        productId,
                        warehouseId,
                        stockBeforeAdjustment,
                        stockAfterAdjustment,
                        $"Fulfilment {syncMode} inventory sync ({providerKey})"),
                    CancellationToken.None);
            }
            catch (Exception ex)
            {
                // The stock is saved, so the sync must not count it as failed
                logger.LogError(ex, "The stock of product {ProductId} was synchronized, but announcing it failed.", productId);
            }
        }

        return handled;
    }
}
