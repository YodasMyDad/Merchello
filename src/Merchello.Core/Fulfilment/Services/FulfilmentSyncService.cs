using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Notifications;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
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
    InventoryMovementFactory? inventoryMovementFactory = null) : IFulfilmentSyncService
{
    private readonly FulfilmentSettings _settings = settings.Value;
    private readonly InventoryMovementFactory _movementFactory = inventoryMovementFactory ?? new InventoryMovementFactory();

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
            await scope.ExecuteWithContextAsync<bool>(async db =>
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

            // Get all products that should be synced
            var products = await GetProductsForSyncAsync(cancellationToken);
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
            await scope.ExecuteWithContextAsync<bool>(async db =>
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

            // Apply inventory updates in batch (scoped strictly to warehouses linked to this provider config)
            var succeeded = 0;
            var failed = 0;
            var errors = new List<string>();

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                await scope.ExecuteWithContextAsync<bool>(async db =>
                {
                    var linkedWarehouseIds = await db.Warehouses
                        .Where(w => w.FulfilmentProviderConfigurationId == providerConfigId ||
                                    (w.FulfilmentProviderConfigurationId == null &&
                                     w.Supplier != null &&
                                     w.Supplier.DefaultFulfilmentProviderConfigurationId == providerConfigId))
                        .Select(w => w.Id)
                        .ToListAsync(cancellationToken);

                    if (linkedWarehouseIds.Count == 0)
                    {
                        logger.LogWarning(
                            "No warehouses are linked to fulfilment provider configuration {ConfigId}; skipping inventory updates.",
                            providerConfigId);
                        return true;
                    }

                    var normalizedSkus = inventoryLevels
                        .Select(l => l.Sku?.Trim())
                        .Where(s => !string.IsNullOrWhiteSpace(s))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    var productsBySku = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
                    var productWarehousesByProductId = new Dictionary<Guid, List<ProductWarehouse>>();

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
                                .Include(pw => pw.Warehouse)
                                .Where(pw => batchIds.Contains(pw.ProductId) &&
                                             linkedWarehouseIds.Contains(pw.WarehouseId))
                                .ToListAsync(cancellationToken);

                            foreach (var pw in productWarehouses)
                            {
                                if (!productWarehousesByProductId.TryGetValue(pw.ProductId, out var list))
                                {
                                    list = [];
                                    productWarehousesByProductId[pw.ProductId] = list;
                                }

                                list.Add(pw);
                            }
                        }
                    }

                    foreach (var level in inventoryLevels)
                    {
                        try
                        {
                            var updated = ApplyInventoryLevel(
                                db,
                                level,
                                syncMode,
                                syncLog.Id,
                                config?.ProviderKey ?? "FulfilmentSync",
                                productsBySku,
                                productWarehousesByProductId);
                            if (updated)
                            {
                                succeeded++;
                            }
                            else
                            {
                                logger.LogDebug("SKU {Sku} not matched to a warehouse linked to provider {ConfigId}, skipping inventory update",
                                    level.Sku, providerConfigId);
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

                    await db.SaveChangesAsync(cancellationToken);
                    return true;
                });

                scope.Complete();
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
                .AsNoTracking()
                .FirstOrDefaultAsync(l => l.Id == id, cancellationToken));
        scope.Complete();
        return result;
    }

    private async Task SaveSyncLogAsync(FulfilmentSyncLog syncLog, CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWithContextAsync<bool>(async db =>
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
    /// Gets all products that should be synced to fulfilment providers.
    /// </summary>
    private async Task<List<Product>> GetProductsForSyncAsync(CancellationToken cancellationToken)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var products = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .Include(p => p.ProductRoot)
                .Include(p => p.ProductWarehouses)
                .Where(p => !string.IsNullOrEmpty(p.Sku))
                .Where(p => !p.ProductRoot.IsDigitalProduct)
                .Where(p => p.CanPurchase)
                .AsNoTracking()
                .ToListAsync(cancellationToken));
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

    /// <summary>
    /// Applies an inventory level update from the fulfilment provider against preloaded provider-linked warehouses.
    /// </summary>
    /// <returns>True if the SKU was matched to a linked warehouse and handled, false otherwise.</returns>
    private bool ApplyInventoryLevel(
        MerchelloDbContext db,
        FulfilmentInventoryLevel level,
        InventorySyncMode syncMode,
        Guid syncLogId,
        string providerKey,
        Dictionary<string, Guid> productsBySku,
        Dictionary<Guid, List<ProductWarehouse>> productWarehousesByProductId)
    {
        if (string.IsNullOrWhiteSpace(level.Sku))
        {
            return false;
        }

        if (level.AvailableQuantity < 0)
        {
            logger.LogWarning("Received negative inventory quantity {Qty} for SKU {Sku}, skipping",
                level.AvailableQuantity, level.Sku);
            return false;
        }

        if (!productsBySku.TryGetValue(level.Sku.Trim(), out var productId) ||
            !productWarehousesByProductId.TryGetValue(productId, out var linkedWarehouses) ||
            linkedWarehouses.Count == 0)
        {
            return false;
        }

        ProductWarehouse? productWarehouse;
        if (!string.IsNullOrWhiteSpace(level.WarehouseCode))
        {
            productWarehouse = linkedWarehouses.FirstOrDefault(pw =>
                string.Equals(pw.Warehouse?.Code, level.WarehouseCode.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        else if (linkedWarehouses.Count == 1)
        {
            productWarehouse = linkedWarehouses[0];
        }
        else
        {
            logger.LogWarning(
                "Ambiguous warehouse match for SKU {Sku}: {Count} warehouses are linked to provider and no WarehouseCode was supplied. Skipping.",
                level.Sku,
                linkedWarehouses.Count);
            return false;
        }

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

        // Apply update based on sync mode.
        // Providers report absolute available quantities; preserve local ReservedStock invariant (Stock = Available + Reserved).
        var stockBefore = productWarehouse.Stock;
        switch (syncMode)
        {
            case InventorySyncMode.Full:
                var fullTargetStock = Math.Max(productWarehouse.ReservedStock, level.AvailableQuantity + productWarehouse.ReservedStock);
                productWarehouse.Stock = fullTargetStock;
                logger.LogDebug("Full sync: Set stock for SKU {Sku} to {Stock} (available {Available}, reserved {Reserved})",
                    level.Sku, productWarehouse.Stock, level.AvailableQuantity, productWarehouse.ReservedStock);
                break;

            case InventorySyncMode.Delta:
                var currentAvailable = productWarehouse.Stock - productWarehouse.ReservedStock;
                var adjustment = level.AvailableQuantity - currentAvailable;

                if (adjustment != 0)
                {
                    productWarehouse.Stock = Math.Max(productWarehouse.ReservedStock, productWarehouse.Stock + adjustment);
                    logger.LogDebug("Delta sync: Adjusted stock for SKU {Sku} by {Adjustment} to {Stock}",
                        level.Sku, adjustment, productWarehouse.Stock);
                }
                break;
        }

        if (productWarehouse.Stock != stockBefore)
        {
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
        }

        return true;
    }
}
