using System.Linq.Expressions;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DigitalProducts.Extensions;
using Merchello.Core.DigitalProducts.Models;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Seo.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Shipping.Models;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Razor.Compilation;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public partial class ProductService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductRootFactory productRootFactory,
    ProductFactory productFactory,
    ProductOptionFactory productOptionFactory,
    SlugHelper slugHelper,
    IContentTypeService contentTypeService,
    ApplicationPartManager partManager,
    IWebHostEnvironment webHostEnvironment,
    IMerchelloNotificationPublisher notificationPublisher,
    IOptions<MerchelloSettings> settings,
    ILogger<ProductService> logger,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    InventoryMovementFactory? inventoryMovementFactory = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IStoreContext? storeContext = null,
    ProductTagFactory? productTagFactory = null,
    ProductCollectionFactory? productCollectionFactory = null,
    ICacheService? cacheService = null) : IProductService
{
    private const int MaxVariantsPerProduct = 500;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };
    private readonly IMerchelloStoreSettingsService? _storeSettingsService = storeSettingsService;
    private readonly InventoryMovementFactory _movementFactory = inventoryMovementFactory ?? new InventoryMovementFactory();
    private readonly ProductTagFactory _tagFactory = productTagFactory ?? new ProductTagFactory();
    private readonly ProductCollectionFactory _collectionFactory = productCollectionFactory ?? new ProductCollectionFactory();

    /// <summary>
    /// Updates stock levels for a variant at a specific warehouse.
    /// If stock changes affect availability (goes to 0 or becomes available from 0),
    /// triggers automatic reassignment to ensure the default variant is available.
    /// </summary>
    public async Task<CrudResult<bool>> UpdateVariantStock(
        UpdateVariantStockParameters parameters,
        CancellationToken cancellationToken = default)
    {
        const int maxRetryAttempts = 3;
        var result = new CrudResult<bool>();
        var shouldCheckDefaultReassignment = false;
        Guid? productRootId = null;
        var stockAdjusted = false;
        var stockBeforeAdjustment = 0;
        var stockAfterAdjustment = 0;
        var disabledTrackStock = false;
        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(parameters.WarehouseId))
        {
            result.AddErrorMessage("Warehouse not found");
            return result;
        }
        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);

        if (parameters.BackorderLimit is < 0)
        {
            result.AddErrorMessage("Backorder limit cannot be negative.");
            return result;
        }

        var stockLock = InventoryService.GetStockLock(parameters.VariantId, parameters.WarehouseId);
        await stockLock.WaitAsync(cancellationToken);
        try
        {
        for (var attempt = 1; attempt <= maxRetryAttempts; attempt++)
        {
            result = new CrudResult<bool>();
            shouldCheckDefaultReassignment = false;
            productRootId = null;
            stockAdjusted = false;
            stockBeforeAdjustment = 0;
            stockAfterAdjustment = 0;
            disabledTrackStock = false;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    var saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        var productWarehouse = await db.ProductWarehouses
                            .Include(pw => pw.Product)
                            .FirstOrDefaultAsync(pw => pw.ProductId == parameters.VariantId && pw.WarehouseId == parameters.WarehouseId, cancellationToken);

                        if (productWarehouse == null)
                        {
                            // Need to check the product separately for new warehouse assignments
                            var product = await db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == parameters.VariantId, cancellationToken);
                            productRootId = product?.ProductRootId;
                            if (allowedProductRootIds != null &&
                                (!productRootId.HasValue || !allowedProductRootIds.Contains(productRootId.Value)))
                            {
                                result.AddErrorMessage("Variant not found");
                                return false;
                            }

                            productWarehouse = new ProductWarehouse
                            {
                                ProductId = parameters.VariantId,
                                WarehouseId = parameters.WarehouseId,
                                Stock = parameters.Stock,
                                ReorderPoint = parameters.ReorderPoint,
                                TrackStock = parameters.TrackStock,
                                AllowBackorder = parameters.AllowBackorder ?? false,
                                BackorderLimit = parameters.ClearBackorderLimit ? null : parameters.BackorderLimit
                            };
                            db.ProductWarehouses.Add(productWarehouse);

                            if (parameters.TrackStock && parameters.Stock > 0)
                            {
                                stockAdjusted = true;
                                stockBeforeAdjustment = 0;
                                stockAfterAdjustment = parameters.Stock;
                                db.InventoryMovements.Add(_movementFactory.Create(
                                    parameters.VariantId,
                                    parameters.WarehouseId,
                                    InventoryMovementType.ManualSet,
                                    stockBefore: 0,
                                    stockAfter: parameters.Stock,
                                    reservedBefore: 0,
                                    reservedAfter: 0,
                                    reason: "Variant stock initialized",
                                    referenceType: "VariantUpdate"));
                            }

                            if (product != null && parameters.TrackStock)
                            {
                                // Check if this is setting a default variant to 0 stock
                                if (product.Default && parameters.Stock == 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                }
                                // Check if a non-default variant is becoming available (new record with stock > 0)
                                else if (!product.Default && parameters.Stock > 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                }
                            }
                        }
                        else
                        {
                            productRootId = productWarehouse.Product?.ProductRootId;
                            if (allowedProductRootIds != null &&
                                (!productRootId.HasValue || !allowedProductRootIds.Contains(productRootId.Value)))
                            {
                                result.AddErrorMessage("Variant not found");
                                return false;
                            }

                            var oldStock = productWarehouse.Stock;
                            var oldTrackStock = productWarehouse.TrackStock;
                            var oldAvailable = oldStock - productWarehouse.ReservedStock;

                            productWarehouse.Stock = parameters.Stock;
                            productWarehouse.ReorderPoint = parameters.ReorderPoint;
                            productWarehouse.TrackStock = parameters.TrackStock;
                            if (oldTrackStock && !parameters.TrackStock)
                            {
                                disabledTrackStock = true;
                            }
                            if (parameters.AllowBackorder.HasValue)
                            {
                                productWarehouse.AllowBackorder = parameters.AllowBackorder.Value;
                            }
                            if (parameters.ClearBackorderLimit)
                            {
                                productWarehouse.BackorderLimit = null;
                            }
                            else if (parameters.BackorderLimit.HasValue)
                            {
                                productWarehouse.BackorderLimit = parameters.BackorderLimit.Value;
                            }

                            if (parameters.TrackStock && oldStock != parameters.Stock)
                            {
                                stockAdjusted = true;
                                stockBeforeAdjustment = oldStock;
                                stockAfterAdjustment = parameters.Stock;
                                db.InventoryMovements.Add(_movementFactory.Create(
                                    parameters.VariantId,
                                    parameters.WarehouseId,
                                    InventoryMovementType.ManualSet,
                                    stockBefore: oldStock,
                                    stockAfter: parameters.Stock,
                                    reservedBefore: productWarehouse.ReservedStock,
                                    reservedAfter: productWarehouse.ReservedStock,
                                    reason: "Variant stock updated",
                                    referenceType: "VariantUpdate"));
                            }

                            if (parameters.TrackStock && productWarehouse.Product != null)
                            {
                                var newAvailable = parameters.Stock - productWarehouse.ReservedStock;

                                // Check if default variant becoming unavailable (stock going to 0)
                                if (productWarehouse.Product.Default && newAvailable <= 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                }
                                // Check if non-default variant becoming available (was 0, now > 0)
                                else if (!productWarehouse.Product.Default && oldAvailable <= 0 && newAvailable > 0)
                                {
                                    shouldCheckDefaultReassignment = true;
                                }
                            }
                        }

                        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                        if (!result.Success)
                        {
                            return false;
                        }

                        logger.LogDebug(
                            "UpdateVariantStock: Variant {VariantId}, Warehouse {WarehouseId}, Stock {Stock}, TrackStock {TrackStock}",
                            parameters.VariantId, parameters.WarehouseId, parameters.Stock, parameters.TrackStock);

                        result.ResultObject = true;
                        return true;
                    });

                    if (saved && result.Success)
                    {
                        scope.Complete();
                    }
                }

                break;
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < maxRetryAttempts)
            {
                logger.LogWarning(
                    ex,
                    "Concurrency conflict while updating stock for variant {VariantId} in warehouse {WarehouseId}. Attempt {Attempt}/{MaxAttempts}. Retrying.",
                    parameters.VariantId,
                    parameters.WarehouseId,
                    attempt,
                    maxRetryAttempts);

                await Task.Delay(10 * attempt, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogError(
                    ex,
                    "Concurrency conflict persisted while updating stock for variant {VariantId} in warehouse {WarehouseId} after {MaxAttempts} attempts.",
                    parameters.VariantId,
                    parameters.WarehouseId,
                    maxRetryAttempts);

                result.Messages.Clear();
                result.AddErrorMessage("Stock update failed due to concurrent updates. Please try again.");
                return result;
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex) && attempt < maxRetryAttempts)
            {
                var delay = GetSqliteLockRetryDelay(attempt);
                logger.LogWarning(
                    ex,
                    "Transient SQLite lock while updating stock for variant {VariantId} in warehouse {WarehouseId}. Attempt {Attempt}/{MaxAttempts}. Retrying in {DelayMs}ms.",
                    parameters.VariantId,
                    parameters.WarehouseId,
                    attempt,
                    maxRetryAttempts,
                    (int)delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex))
            {
                logger.LogError(
                    ex,
                    "SQLite lock persisted while updating stock for variant {VariantId} in warehouse {WarehouseId} after {MaxAttempts} attempts.",
                    parameters.VariantId,
                    parameters.WarehouseId,
                    maxRetryAttempts);

                result.Messages.Clear();
                result.AddErrorMessage("The database is busy. Please try updating stock again.");
                return result;
            }
        }
        }
        finally
        {
            stockLock.Release();
        }

        if (result.Success && (stockAdjusted || disabledTrackStock))
        {
            await AfterStockSavedAsync(() => notificationPublisher.PublishAsync(
                new StockAdjustedNotification(
                    parameters.VariantId,
                    parameters.WarehouseId,
                    stockBeforeAdjustment,
                    stockAfterAdjustment,
                    stockAdjusted ? "Variant stock updated" : "Stock tracking disabled")
                {
                    TrackStockDisabled = disabledTrackStock
                },
                CancellationToken.None));
        }

        // After scope disposes, check if we need to reassign default
        if (result.Success && shouldCheckDefaultReassignment && productRootId.HasValue)
        {
            await AfterStockSavedAsync(() => EnsureDefaultVariantIsAvailableAsync(productRootId.Value, CancellationToken.None));
        }

        if (result.Success && productRootId.HasValue)
        {
            await AfterStockSavedAsync(() => PublishProductSavedNotificationByIdAsync(productRootId.Value, CancellationToken.None));
        }

        return result;
    }

    /// <summary>
    /// Runs what follows a stock change that is already saved. A failure must not reach the caller, who would take the
    /// change for not made.
    /// </summary>
    private async Task AfterStockSavedAsync(Func<Task> followUp)
    {
        try
        {
            await followUp();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The stock change was saved, but the work that follows it failed.");
        }
    }

    /// <summary>
    /// Gives a product the variants that its changed options ask for. Existing variants go on where they can, with all
    /// their data; only the missing combinations are created.
    /// </summary>
    /// <param name="assignments">Combinations for which the caller decided which variant goes on.</param>
    /// <param name="removableVariantIds">The variants that may be deleted, or null for any.</param>
    /// <returns>Why nothing may be saved, or null.</returns>
    private async Task<string?> ApplyVariantOptionsAsync(
        MerchelloDbContext db,
        ProductRoot productRoot,
        VariantOptionSnapshot optionsBefore,
        IReadOnlyList<(HashSet<Guid> ValueIds, Guid? VariantId)> assignments,
        IReadOnlyCollection<Guid>? removableVariantIds,
        CancellationToken cancellationToken)
    {
        var variantOptions = productRoot.ProductOptions
            .Where(o => o.IsVariant)
            .OrderBy(o => o.SortOrder)
            .ThenBy(o => o.Id)
            .ToList();
        var combinations = variantOptions
            .Select(option => option.ProductOptionValues
                .OrderBy(v => v.SortOrder)
                .ThenBy(v => v.Id))
            .CartesianObjects()
            .Select(values => values.ToList())
            .ToList();
        var plan = VariantCombinationPlanner.Plan(
            productRoot.Products.ToList(), optionsBefore, variantOptions, combinations, slugHelper.GenerateSlug, assignments);

        var keptIds = plan.Where(c => c.Existing != null).Select(c => c.Existing!.Id).ToHashSet();
        var removed = productRoot.Products.Where(p => !keptIds.Contains(p.Id)).ToList();
        if (removableVariantIds != null && removed.Where(p => !removableVariantIds.Contains(p.Id)).ToList() is { Count: > 0 } unexpected)
        {
            return $"The product has changed. Saving these options would delete {string.Join(", ", unexpected.Select(p => p.Sku ?? p.Name))}.";
        }

        foreach (var variant in removed)
        {
            productRoot.Products.Remove(variant);
            db.Products.Remove(variant);
        }

        // Existing variants first, so that a new variant gets a free SKU and URL beside theirs
        foreach (var combination in plan.Where(c => c.Existing != null))
        {
            var variant = combination.Existing!;
            var (key, name) = combination.Values.GenerateVariantKeyName();
            var isFirstWithOptions = string.IsNullOrEmpty(variant.VariantOptionsKey);
            if (isFirstWithOptions && string.Equals(variant.Url, slugHelper.GenerateSlug(variant.Name), StringComparison.OrdinalIgnoreCase))
            {
                variant.Url = slugHelper.GenerateSlug(name);
            }

            if (isFirstWithOptions || optionsBefore.HasGeneratedName(variant))
            {
                variant.Name = name;
            }

            variant.VariantOptionsKey = key;
        }

        var usedSkus = productRoot.Products.Select(p => p.Sku ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedUrls = productRoot.Products.Select(p => p.Url ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<string> newSkus = [];
        foreach (var combination in plan.Where(c => c.Existing == null))
        {
            var (key, name) = combination.Values.GenerateVariantKeyName();
            var sku = ReserveUniqueText(GenerateVariantSku($"{productRoot.RootName} - {name}", ""), usedSkus);
            newSkus.Add(sku);

            var variant = productFactory.Create(
                productRoot, name, combination.Template?.Price ?? 0, combination.Template?.CostOfGoods ?? 0, "", sku, isDefault: false, key);
            variant.Url = ReserveUniqueText(variant.Url ?? string.Empty, usedUrls);
            if (combination.Template is { } template)
            {
                variant.AvailableForPurchase = template.AvailableForPurchase;
                variant.CanPurchase = template.CanPurchase;
                AddEmptyStockRows(db, variant, template.ProductWarehouses);
            }

            db.Products.Add(variant);
        }

        if (!productRoot.Products.Any(p => p.Default))
        {
            var firstKey = combinations[0].GenerateVariantKeyName().Key;
            productRoot.Products.First(p => p.VariantOptionsKey == firstKey).Default = true;
        }

        var duplicateSkus = await FindSkusOfOtherProductsAsync(db, productRoot.Id, newSkus, cancellationToken);
        return duplicateSkus.Count > 0 ? $"Duplicate SKUs found: {string.Join(", ", duplicateSkus)}" : null;
    }

    private static Task<List<string>> FindSkusOfOtherProductsAsync(
        MerchelloDbContext db, Guid productRootId, List<string> skus, CancellationToken cancellationToken) =>
        db.Products
            .Where(p => p.ProductRootId != productRootId && p.Sku != null && skus.Contains(p.Sku))
            .Select(p => p.Sku!)
            .ToListAsync(cancellationToken);

    /// <summary>
    /// Returns the text, or the text with the first free number behind it when it is in use, and marks it as used.
    /// </summary>
    private static string ReserveUniqueText(string text, HashSet<string> used)
    {
        var candidate = text;
        for (var number = 2; !used.Add(candidate); number++)
        {
            candidate = $"{text}-{number}";
        }

        return candidate;
    }

    /// <summary>
    /// Lists a new variant at the same warehouses as another one, with the same stock settings and no stock.
    /// </summary>
    private static void AddEmptyStockRows(MerchelloDbContext db, Product variant, IEnumerable<ProductWarehouse> templateRows)
    {
        foreach (var templateRow in templateRows)
        {
            db.ProductWarehouses.Add(new ProductWarehouse
            {
                ProductId = variant.Id,
                WarehouseId = templateRow.WarehouseId,
                Stock = 0,
                ReorderPoint = templateRow.ReorderPoint,
                ReorderQuantity = templateRow.ReorderQuantity,
                TrackStock = templateRow.TrackStock,
                AllowBackorder = templateRow.AllowBackorder,
                BackorderLimit = templateRow.BackorderLimit
            });
        }
    }

    /// <summary>
    /// Generates a unique SKU for a variant based on variant name.
    /// Uses SlugHelper to create a URL-safe, hyphenated format.
    /// SKUs are guaranteed to be unique since variant names are unique.
    /// </summary>
    private string GenerateVariantSku(string variantName, string baseSku)
    {
        // Generate SKU from variant name using SlugHelper for consistent formatting
        var generatedSku = slugHelper.GenerateSlug(variantName).ToUpperInvariant();

        // If a base SKU was provided, prepend it
        if (!string.IsNullOrEmpty(baseSku))
        {
            return $"{baseSku}-{generatedSku}";
        }

        return generatedSku;
    }

    /// <summary>
    /// Gets a product root with optional related data
    /// </summary>
    public async Task<ProductRoot?> GetProductRoot(
        Guid productRootId,
        bool includeProducts = false,
        bool includeWarehouses = false,
        CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = BuildProductRootQuery(db, includeProducts, includeWarehouses);
            return await query.FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets multiple product roots by their IDs in a single batch query.
    /// </summary>
    public async Task<List<ProductRoot>> GetProductRootsByIds(IEnumerable<Guid> productRootIds, CancellationToken cancellationToken = default)
    {
        var ids = productRootIds.Distinct().ToList();
        if (ids.Count == 0) return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            if (ids.Count <= 500)
            {
                return await db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.TaxGroup)
                    .Where(pr => ids.Contains(pr.Id))
                    .ToListAsync(cancellationToken);
            }

            List<ProductRoot> loaded = [];
            foreach (var chunk in ids.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.TaxGroup)
                    .Where(pr => chunkIds.Contains(pr.Id))
                    .ToListAsync(cancellationToken);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Updates variant shipping restrictions to exclude specific shipping options.
    /// Sets ShippingRestrictionMode to ExcludeList when exclusions provided, otherwise resets to None.
    /// </summary>
    public Task<CrudResult<bool>> UpdateVariantExcludedShippingOptions(
        Guid variantId,
        List<Guid> excludedShippingOptionIds,
        CancellationToken cancellationToken = default)
        => SaveShippingExclusionsAsync(
            p => p.Id == variantId,
            excludedShippingOptionIds,
            (_, requested) => requested,
            "Variant not found",
            cancellationToken);

    /// <inheritdoc />
    public async Task<List<ShippingOptionExclusionDto>?> GetAvailableShippingOptionsAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default)
    {
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();

        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var productRoot = await db.RootProducts
                .Include(pr => pr.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                        .ThenInclude(w => w!.ShippingOptions)
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.ExcludedShippingOptions)
                .AsNoTracking()
                .AsSplitQuery()
                .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);

            if (productRoot == null) return null;

            // Get all shipping options from assigned warehouses
            var warehouseOptions = productRoot.ProductRootWarehouses
                .SelectMany(prw => prw.Warehouse?.ShippingOptions ?? [])
                .DistinctBy(so => so.Id)
                .ToList();

            // Calculate exclusion counts across ALL variants
            var totalVariants = productRoot.Products.Count;
            var exclusionCounts = productRoot.Products
                .SelectMany(p => p.ExcludedShippingOptions.Select(eso => eso.Id))
                .GroupBy(id => id)
                .ToDictionary(g => g.Key, g => g.Count());

            return warehouseOptions.Select(so =>
            {
                var excludedCount = exclusionCounts.GetValueOrDefault(so.Id, 0);
                return new ShippingOptionExclusionDto
                {
                    Id = so.Id,
                    Name = so.Name,
                    WarehouseName = so.Warehouse?.Name,
                    ProviderKey = so.ProviderKey,
                    DaysFrom = so.DaysFrom,
                    DaysTo = so.DaysTo,
                    IsNextDay = so.IsNextDay,
                    FixedCost = so.FixedCost,
                    DestinationSummary = Shipping.Services.ShippingOptionService.BuildDestinationSummary(so),
                    IsEnabled = so.IsEnabled,
                    IsExcluded = excludedCount == totalVariants,
                    IsPartiallyExcluded = excludedCount > 0 && excludedCount < totalVariants,
                    ExcludedVariantCount = excludedCount,
                    TotalVariantCount = totalVariants
                };
            }).ToList();
        });

        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public Task<CrudResult<bool>> UpdateProductRootExcludedShippingOptionsAsync(
        Guid productRootId,
        List<Guid> excludedShippingOptionIds,
        CancellationToken cancellationToken = default)
        => SaveShippingExclusionsAsync(
            p => p.ProductRootId == productRootId,
            excludedShippingOptionIds,
            (_, requested) => requested,
            "Product not found",
            cancellationToken);

    private static IQueryable<ProductRoot> BuildProductRootQuery(
        MerchelloDbContext db,
        bool includeProducts = false,
        bool includeWarehouses = false,
        bool includeDetailIncludes = false)
    {
        IQueryable<ProductRoot> query = db.RootProducts
            .AsNoTracking()
            .Include(pr => pr.Collections)
            .Include(pr => pr.ProductRootTags)
                .ThenInclude(prt => prt.ProductTag)
            .Include(pr => pr.ProductType)
            .Include(pr => pr.TaxGroup)
            .AsSplitQuery();

        if (includeProducts && includeDetailIncludes)
        {
            query = query
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.ExcludedShippingOptions);
        }
        else if (includeProducts)
        {
            query = query.Include(pr => pr.Products);
        }

        if (includeWarehouses && includeDetailIncludes)
        {
            query = query
                .Include(pr => pr.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                        .ThenInclude(w => w!.ShippingOptions);
        }
        else if (includeWarehouses)
        {
            query = query
                .Include(pr => pr.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse);
        }

        if (includeProducts || includeWarehouses || includeDetailIncludes)
        {
            query = query.AsSplitQuery();
        }

        return query;
    }

    /// <inheritdoc />
    public Task<CrudResult<bool>> ChangeShippingExclusionsAsync(
        ChangeShippingExclusionsParameters parameters,
        CancellationToken cancellationToken = default)
        => SaveShippingExclusionsAsync(
            p => p.ProductRootId == parameters.ProductRootId &&
                 (parameters.VariantId == null || p.Id == parameters.VariantId),
            parameters.AllowShippingOptionIds == null ? null : parameters.ExcludeShippingOptionIds,
            (current, requested) => current
                .Where(so => !parameters.AllowShippingOptionIds!.Contains(so.Id))
                .UnionBy(requested, so => so.Id)
                .ToList(),
            parameters.VariantId.HasValue ? "Variant not found" : "Product not found",
            cancellationToken);

    /// <summary>
    /// Saves the shipping exclusions of the matching variants. <paramref name="getExclusions"/> receives a variant's
    /// current exclusions and the requested options, and returns the exclusions the variant should have.
    /// </summary>
    private async Task<CrudResult<bool>> SaveShippingExclusionsAsync(
        Expression<Func<Product, bool>> variantFilter,
        IReadOnlyCollection<Guid>? requestedOptionIds,
        Func<ICollection<ShippingOption>, List<ShippingOption>, List<ShippingOption>> getExclusions,
        string notFoundMessage,
        CancellationToken cancellationToken)
    {
        var result = new CrudResult<bool>();
        if (requestedOptionIds == null)
        {
            result.AddErrorMessage("A list of shipping option IDs is required. Send an empty list for none.");
            return result;
        }

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        HashSet<Guid> changedProductRootIds = [];
        await TransientDatabaseRetry.ExecuteAsync(SaveOnceAsync, logger, "Saving shipping exclusions", cancellationToken);

        result.ResultObject = result.Success;
        if (result.Success && changedProductRootIds.Count > 0)
        {
            // Cached quotes can still offer an option that is now excluded
            if (cacheService != null)
            {
                await cacheService.RemoveByTagAsync(Constants.CacheTags.ShippingQuotes, CancellationToken.None);
            }

            foreach (var productRootId in changedProductRootIds)
            {
                await PublishProductSavedNotificationByIdAsync(productRootId, CancellationToken.None);
            }
        }

        return result;

        async Task SaveOnceAsync()
        {
            result.Messages.Clear();
            changedProductRootIds.Clear();
            using var scope = efCoreScopeProvider.CreateScope();
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var requestedOptions = await db.ShippingOptions
                    .Where(so => requestedOptionIds.Contains(so.Id))
                    .ToListAsync(cancellationToken);

                var keys = await db.Products
                    .Where(variantFilter)
                    .Select(p => new { p.Id, p.ProductRootId })
                    .ToListAsync(cancellationToken);

                // Writing to a row before reading it locks it until the transaction ends (SQLite already holds its write
                // lock). Otherwise two saves at once could each read the old list and leave exclusions with the mode None.
                // One row at a time in .NET Guid order, because SaveChanges updates rows in that order: a single UPDATE
                // locks them in SQL Server's own order and deadlocks with other writers.
                var variantIds = keys
                    .Where(k => allowedProductRootIds == null || allowedProductRootIds.Contains(k.ProductRootId))
                    .Select(k => k.Id)
                    .Order()
                    .ToList();
                foreach (var variantId in variantIds)
                {
                    await db.Products.Where(p => p.Id == variantId).ExecuteUpdateAsync(
                        setters => setters.SetProperty(p => p.ShippingRestrictionMode, p => p.ShippingRestrictionMode),
                        cancellationToken);
                }

                var variants = await db.Products
                    .Include(p => p.ExcludedShippingOptions)
                    .Where(p => variantIds.Contains(p.Id))
                    .ToListAsync(cancellationToken);
                if (variants.Count == 0)
                {
                    result.AddErrorMessage(notFoundMessage);
                    return false;
                }

                foreach (var variant in variants)
                {
                    if (ApplyShippingExclusions(variant, getExclusions(variant.ExcludedShippingOptions, requestedOptions)))
                    {
                        changedProductRootIds.Add(variant.ProductRootId);
                    }
                }

                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                return result.Success;
            });

            if (result.Success)
            {
                scope.Complete();
            }
        }
    }

    /// <summary>
    /// Returns true when the variant's exclusions, or a restriction mode that did not match them, changed.
    /// </summary>
    private static bool ApplyShippingExclusions(Product variant, List<ShippingOption> excluded)
    {
        var isSameList = excluded.Select(so => so.Id).ToHashSet().SetEquals(variant.ExcludedShippingOptions.Select(so => so.Id));
        var restrictionMode = excluded.Count > 0 ? ShippingRestrictionMode.ExcludeList : ShippingRestrictionMode.None;
        if (isSameList &&
            (variant.ShippingRestrictionMode == restrictionMode ||
             (excluded.Count == 0 && variant.ShippingRestrictionMode == ShippingRestrictionMode.AllowList)))
        {
            return false;
        }

        variant.ShippingRestrictionMode = restrictionMode;
        variant.ExcludedShippingOptions.Clear();
        foreach (var option in excluded)
        {
            variant.ExcludedShippingOptions.Add(option);
        }

        return true;
    }

    /// <summary>
    /// Sets the default variant for a product root, ensuring only one default is set.
    /// Validates that the target variant is available before setting as default.
    /// </summary>
    public async Task<CrudResult<bool>> SetDefaultVariant(
        Guid variantId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        using var scope = efCoreScopeProvider.CreateScope();

        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            // Find the variant with warehouse stock data for availability check
            var targetVariant = await db.Products
                .Include(p => p.ProductWarehouses)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductRootWarehouses)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.Id == variantId, cancellationToken);

            if (targetVariant == null ||
                (allowedProductRootIds != null && !allowedProductRootIds.Contains(targetVariant.ProductRootId)))
            {
                result.AddErrorMessage("Variant not found");
                return false;
            }

            // Validate the variant is available before setting as default
            if (!IsVariantAvailable(targetVariant, targetVariant.ProductRoot.ProductRootWarehouses))
            {
                result.AddErrorMessage("Cannot set an unavailable variant as the default. The variant must be available for purchase and have stock (if tracked).");
                return false;
            }

            // Fetch all variants for that product root
            var siblings = await db.Products
                .Where(p => p.ProductRootId == targetVariant.ProductRootId)
                .ToListAsync(cancellationToken);

            // Update default flags
            foreach (var variant in siblings)
            {
                variant.Default = variant.Id == variantId;
            }

            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            result.ResultObject = true;
            return true;
        });

        scope.Complete();
        return result;
    }

    /// <summary>
    /// Checks if the current default variant is available. If not, reassigns to the
    /// cheapest available variant. Called automatically when stock or availability changes.
    /// </summary>
    public async Task<CrudResult<bool>> EnsureDefaultVariantIsAvailableAsync(
        Guid productRootId,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        using var scope = efCoreScopeProvider.CreateScope();

        await scope.ExecuteWriteWithContextAsync<bool>(async db =>
        {
            // Get all variants with their warehouse stock
            var variants = await db.Products
                .Include(p => p.ProductWarehouses)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr.ProductRootWarehouses)
                .AsSplitQuery()
                .Where(p => p.ProductRootId == productRootId)
                .ToListAsync(cancellationToken);

            if (variants.Count <= 1)
            {
                // Single product or no variants - nothing to reassign
                result.ResultObject = true;
                return false;
            }

            var currentDefault = variants.FirstOrDefault(v => v.Default);
            if (currentDefault == null)
            {
                result.ResultObject = true;
                return false;
            }

            // Check if current default is available
            var warehouseIds = currentDefault.ProductRoot.ProductRootWarehouses.Select(w => w.WarehouseId).ToHashSet();
            var nowUtc = DateTime.UtcNow;
            var candidates = variants.Select(v => DefaultVariantCandidate.From(v, nowUtc)).ToList();
            if (candidates.First(c => c.Id == currentDefault.Id).CanBeBought(warehouseIds))
            {
                result.ResultObject = true;
                return false;
            }

            var replacement = DefaultVariantCandidate.FindReplacement(candidates, warehouseIds);
            var newDefault = variants.FirstOrDefault(v => v.Id == replacement?.Id);
            if (newDefault == null)
            {
                // No available variants - keep current default
                logger.LogDebug(
                    "Default variant {VariantId} is unavailable but no alternatives exist for product {ProductRootId}",
                    currentDefault.Id, productRootId);
                result.ResultObject = true;
                return false;
            }

            // Reassign default
            currentDefault.Default = false;
            newDefault.Default = true;
            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);

            logger.LogInformation(
                "Reassigned default variant from {OldVariantId} to {NewVariantId} for product {ProductRootId}",
                currentDefault.Id, newDefault.Id, productRootId);

            result.ResultObject = true;
            return true;
        });

        scope.Complete();
        return result;
    }

    /// <summary>
    /// Checks if a variant can be bought (see <see cref="DefaultVariantCandidate.CanBeBought"/>).
    /// </summary>
    private static bool IsVariantAvailable(Product variant, ICollection<ProductRootWarehouse> rootWarehouses) =>
        DefaultVariantCandidate.From(variant, DateTime.UtcNow).CanBeBought(rootWarehouses.Select(w => w.WarehouseId).ToHashSet());

    /// <summary>
    /// Digital products need no stock, and a bundle that is exploded into its components sells from their stock.
    /// Keep in line with the stock filter in <see cref="BuildBaseProductQuery"/>.
    /// </summary>
    internal static bool SellsWithoutOwnStock(Product variant) =>
        variant.ProductRoot?.IsDigitalProduct == true ||
        (variant.IsBundle && variant.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents);

    /// <summary>
    /// Applies ordering to product query based on OrderBy parameter.
    /// Note: Popularity ordering is handled separately in QueryProducts.
    /// </summary>
    private static IQueryable<Product> ApplyOrdering(
        IQueryable<Product> query,
        ProductOrderBy orderBy,
        bool isSqlite,
        DateTime nowUtc)
    {
        var ordered = orderBy switch
        {
            // Order by active effective sale price (cast decimal to double on SQLite for provider compatibility)
            ProductOrderBy.PriceAsc => isSqlite
                ? query.OrderBy(p =>
                    (p.OnSale && p.PreviousPrice != null && (double)p.PreviousPrice.Value > (double)p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc.Value > nowUtc) ||
                      (p.SaleEndUtc != null && p.SaleEndUtc.Value < nowUtc)))
                        ? (double)p.PreviousPrice.Value
                        : (double)p.Price)
                : query.OrderBy(p =>
                    (p.OnSale && p.PreviousPrice != null && p.PreviousPrice.Value > p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc.Value > nowUtc) ||
                      (p.SaleEndUtc != null && p.SaleEndUtc.Value < nowUtc)))
                        ? p.PreviousPrice.Value
                        : p.Price),
            ProductOrderBy.PriceDesc => isSqlite
                ? query.OrderByDescending(p =>
                    (p.OnSale && p.PreviousPrice != null && (double)p.PreviousPrice.Value > (double)p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc.Value > nowUtc) ||
                      (p.SaleEndUtc != null && p.SaleEndUtc.Value < nowUtc)))
                        ? (double)p.PreviousPrice.Value
                        : (double)p.Price)
                : query.OrderByDescending(p =>
                    (p.OnSale && p.PreviousPrice != null && p.PreviousPrice.Value > p.Price &&
                     ((p.SaleStartUtc != null && p.SaleStartUtc.Value > nowUtc) ||
                      (p.SaleEndUtc != null && p.SaleEndUtc.Value < nowUtc)))
                        ? p.PreviousPrice.Value
                        : p.Price),
            ProductOrderBy.DateCreated => query.OrderByDescending(p => p.DateCreated),
            ProductOrderBy.DateUpdated => query.OrderByDescending(p => p.DateUpdated),
            ProductOrderBy.ProductRoot => query.OrderBy(p => p.ProductRoot.RootName),
            ProductOrderBy.ProductRootDesc => query.OrderByDescending(p => p.ProductRoot.RootName),
            // Popularity is handled in QueryProducts, fallback to DateCreated for non-popularity paths
            ProductOrderBy.Popularity => query.OrderByDescending(p => p.DateCreated),
            // WarehousePriority is handled in QueryProductsSummary, fallback to ProductRoot for other paths
            ProductOrderBy.WarehousePriority => query.OrderBy(p => p.ProductRoot.RootName),
            // Featured is handled when a single collection ID is provided, fallback to ProductRoot
            ProductOrderBy.Featured => query.OrderBy(p => p.ProductRoot.RootName),
            _ => query.OrderBy(p => p.Name)
        };

        // The database returns equal rows in any order, so without a fixed order a product can be on two pages or on none
        return ordered.ThenBy(p => p.Id);
    }

    private static IQueryable<LineItem> BuildCompletedProductSalesQuery(
        MerchelloDbContext db,
        IStoreContext? storeContext,
        DateTime? fromDate,
        DateTime? toDate)
    {
        var query = db.LineItems
            .AsNoTracking()
            .Where(li => li.LineItemType == LineItemType.Product)
            .Where(li => li.ProductId != null)
            .Where(li => li.Order != null &&
                         li.Order.Status == OrderStatus.Completed &&
                         li.Order.Invoice != null &&
                         !li.Order.Invoice.IsDeleted &&
                         !li.Order.Invoice.IsCancelled)
            .ApplyStoreScope(storeContext, li => li.Order!.StoreId);

        // Apply date range filter on order creation date (when sale was made)
        // Using DateCreated rather than CompletedDate as it's always set and represents when the sale occurred
        if (fromDate.HasValue)
        {
            query = query.Where(li => li.Order!.DateCreated >= fromDate.Value);
        }

        if (toDate.HasValue)
        {
            query = query.Where(li => li.Order!.DateCreated <= toDate.Value);
        }

        return query;
    }

    /// <summary>
    /// Gets product IDs ordered by popularity (total quantity sold) for a given date range.
    /// </summary>
    /// <param name="db">Database context</param>
    /// <param name="storeContext">Active store context for multi-store sales isolation</param>
    /// <param name="validProductIds">Query of valid product IDs to filter by</param>
    /// <param name="fromDate">Start date for sales aggregation (inclusive)</param>
    /// <param name="toDate">End date for sales aggregation (inclusive)</param>
    /// <param name="skip">Number of items to skip for pagination</param>
    /// <param name="take">Number of items to take for pagination</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>List of product IDs ordered by popularity (most sold first)</returns>
    private static async Task<List<Guid>> GetProductIdsByPopularityAsync(
        MerchelloDbContext db,
        IStoreContext? storeContext,
        IQueryable<Guid> validProductIds,
        DateTime? fromDate,
        DateTime? toDate,
        int skip,
        int take,
        CancellationToken cancellationToken)
    {
        var lineItemsQuery = BuildCompletedProductSalesQuery(db, storeContext, fromDate, toDate)
            .Where(li => validProductIds.Contains(li.ProductId!.Value));

        // Aggregate sales by ProductId and order by total quantity descending with deterministic tie-breaker
        var popularProductIds = await lineItemsQuery
            .GroupBy(li => li.ProductId!.Value)
            .Select(g => new { ProductId = g.Key, TotalQuantity = g.Sum(li => li.Quantity) })
            .OrderByDescending(x => x.TotalQuantity)
            .ThenBy(x => x.ProductId)
            .Skip(skip)
            .Take(take)
            .Select(x => x.ProductId)
            .ToListAsync(cancellationToken);

        return popularProductIds;
    }

    /// <summary>
    /// Gets the total count of products that have sales data.
    /// </summary>
    private static async Task<int> GetPopularProductsCountAsync(
        MerchelloDbContext db,
        IStoreContext? storeContext,
        IQueryable<Guid> validProductIds,
        DateTime? fromDate,
        DateTime? toDate,
        CancellationToken cancellationToken)
    {
        var lineItemsQuery = BuildCompletedProductSalesQuery(db, storeContext, fromDate, toDate)
            .Where(li => validProductIds.Contains(li.ProductId!.Value));

        return await lineItemsQuery
            .Select(li => li.ProductId)
            .Distinct()
            .CountAsync(cancellationToken);
    }

    /// <summary>
    /// Updates, adds and removes the collections on the product root
    /// </summary>
    /// <param name="db">Database context</param>
    /// <param name="updatedProductRoot">Updated product root with new collections</param>
    /// <param name="productRootDb">Existing product root from database</param>
    private void UpdateCollections(MerchelloDbContext db, ProductRoot updatedProductRoot, ProductRoot productRootDb)
    {
        var desiredManualIds = updatedProductRoot.Collections
            .Where(c => c.CollectionType == CollectionType.Manual)
            .Select(c => c.Id)
            .ToHashSet();

        // Only remove Manual collections that were unselected; preserve Automated memberships and unchanged Manual SortOrder
        var itemsToRemove = productRootDb.Collections
            .Where(c => c.CollectionType == CollectionType.Manual && !desiredManualIds.Contains(c.Id))
            .ToList();
        foreach (var productCollection in itemsToRemove)
        {
            productRootDb.Collections.Remove(productCollection);
        }

        var existingIds = productRootDb.Collections.Select(c => c.Id).ToHashSet();
        var idsToAdd = desiredManualIds.Where(id => !existingIds.Contains(id)).ToList();
        if (idsToAdd.Count > 0)
        {
            var dbCollections = db.ProductCollections
                .Where(c => idsToAdd.Contains(c.Id) && c.CollectionType == CollectionType.Manual)
                .ToList();
            if (dbCollections.Count > 0)
            {
                var targetIds = dbCollections.Select(c => c.Id).ToList();
                var existingSortRows = db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => targetIds.Contains(prc.CollectionId))
                    .Select(prc => new { prc.CollectionId, prc.SortOrder })
                    .ToList();
                var nextSortByCol = existingSortRows
                    .GroupBy(x => x.CollectionId)
                    .ToDictionary(g => g.Key, g => g.Max(x => x.SortOrder) + 1);

                foreach (var dbCol in dbCollections)
                {
                    var nextSort = nextSortByCol.GetValueOrDefault(dbCol.Id, 0);
                    nextSortByCol[dbCol.Id] = nextSort + 1;
                    var link = _collectionFactory.CreateMembership(dbCol.Id, productRootDb.Id, sortOrder: nextSort, isAutomatic: false);
                    link.Collection = dbCol;
                    link.ProductRoot = productRootDb;
                    db.ProductRootCollections.Add(link);
                }
            }
        }
    }



    /// <summary>
    /// Gets the min and max price for products in a collection using SQL aggregation.
    /// More efficient than loading all products into memory.
    /// </summary>
    public async Task<(decimal MinPrice, decimal MaxPrice)> GetPriceRangeForCollection(Guid collectionId, CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return (0m, 1000m);
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var nowUtc = DateTime.UtcNow;
            var query = db.Products
                .AsNoTracking()
                .Where(p => p.ProductRoot.Collections.Any(c => c.Id == collectionId))
                .Where(p => p.ProductRoot.Status == ProductStatus.Active &&
                            (p.ProductRoot.PublishAtUtc == null || p.ProductRoot.PublishAtUtc <= nowUtc) &&
                            (p.ProductRoot.UnpublishAtUtc == null || p.ProductRoot.UnpublishAtUtc > nowUtc))
                .Where(p => p.AvailableForPurchase && p.CanPurchase)
                .Where(p => p.Default); // Only default variants for consistency

            if (allowedProductRootIds != null)
            {
                var allowedList = allowedProductRootIds.ToList();
                query = query.Where(p => allowedList.Contains(p.ProductRootId));
            }

            // Load minimal pricing fields and compute active effective sale prices + min/max in memory (SQLite-safe)
            var priceRows = await query
                .Select(p => new
                {
                    p.Price,
                    p.OnSale,
                    p.PreviousPrice,
                    p.SaleStartUtc,
                    p.SaleEndUtc
                })
                .ToListAsync(cancellationToken);

            if (priceRows.Count == 0)
            {
                return (0m, 1000m); // Default range if no products
            }

            var effectivePrices = priceRows
                .Select(p => ProductSalePricingExtensions.GetEffectiveSalePricing(
                    p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc, nowUtc).EffectivePrice)
                .ToList();

            return (effectivePrices.Min(), effectivePrices.Max());
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Get a single product by ID with configurable includes
    /// </summary>
    public async Task<Product?> GetProduct(GetProductParameters parameters, CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<Product> query = db.Products;

            if (parameters.IncludeProductRoot)
            {
                query = query.Include(p => p.ProductRoot);
            }

            if (parameters.IncludeVariants && parameters.IncludeProductRoot)
            {
                query = query.Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.Products);

                if (parameters.IncludeProductFilters)
                {
                    query = query.Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.Products)
                        .ThenInclude(p => p.Filters);
                }

                // If including variants and warehouses, need to include for all variants
                if (parameters.IncludeProductWarehouses)
                {
                    query = query.Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.Products)
                            .ThenInclude(p => p.ProductWarehouses)
                                .ThenInclude(pw => pw.Warehouse)
                                    ;

                    query = query.Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.Products)
                            .ThenInclude(p => p.ProductWarehouses)
                                .ThenInclude(pw => pw.Warehouse)
                                    .ThenInclude(w => w.ShippingOptions)
                                        ;
                }
            }

            if (parameters.IncludeTaxGroup && parameters.IncludeProductRoot)
            {
                query = query.Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.TaxGroup);
            }

            if (parameters.IncludeCollections && parameters.IncludeProductRoot)
            {
                query = query.Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.Collections);
            }

            // Note: ProductOptions is a JSON column on ProductRoot, automatically loaded when ProductRoot is included

            if (parameters.IncludeProductFilters)
            {
                query = query.Include(p => p.Filters);
            }

            if (parameters.IncludeProductWarehouses)
            {
                query = query
                    .Include(p => p.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                            ;

                query = query
                    .Include(p => p.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                            .ThenInclude(w => w.ShippingOptions)
                                ;
            }

            if (parameters.IncludeShippingRestrictions)
            {
                query = query
                    .Include(p => p.AllowedShippingOptions)
                    .Include(p => p.ExcludedShippingOptions);
            }

            if (parameters.IncludeProductRootWarehouses && parameters.IncludeProductRoot)
            {
                query = query.Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                    ;

                query = query.Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                    .ThenInclude(w => w!.ShippingOptions)
                    ;
            }

            // Note: Cannot use NoTracking with circular references (ProductRoot->Products creates a cycle)
            // Only apply NoTracking if we're not including variants
            if (parameters.NoTracking && !parameters.IncludeVariants)
            {
                query = query.AsNoTracking();
            }

            // Use split query when including multiple collection navigations to avoid Cartesian explosion
            if (parameters.IncludeProductWarehouses ||
                parameters.IncludeProductRootWarehouses ||
                parameters.IncludeShippingRestrictions ||
                parameters.IncludeProductFilters ||
                parameters.IncludeCollections)
            {
                query = query.AsSplitQuery();
            }

            var product = await query.FirstOrDefaultAsync(p => p.Id == parameters.ProductId, cancellationToken);

            // Explicitly populate warehouse shipping data to work around EF Core NoTracking issue
            // where multiple ThenInclude branches from the same entity don't merge properly.
            // This mirrors the pattern used in GetByRootUrlAsync for consistency.
            if (product != null && (parameters.IncludeProductWarehouses || parameters.IncludeProductRootWarehouses))
            {
                var warehouseIds = new HashSet<Guid>();

                if (parameters.IncludeProductWarehouses && product.ProductWarehouses != null)
                {
                    foreach (var pw in product.ProductWarehouses.Where(pw => pw.Warehouse != null))
                    {
                        warehouseIds.Add(pw.Warehouse!.Id);
                    }
                }

                if (parameters.IncludeProductRootWarehouses && product.ProductRoot?.ProductRootWarehouses != null)
                {
                    foreach (var prw in product.ProductRoot.ProductRootWarehouses.Where(prw => prw.Warehouse != null))
                    {
                        warehouseIds.Add(prw.Warehouse!.Id);
                    }
                }

                if (warehouseIds.Count > 0)
                {
                    var warehousesWithData = await db.Warehouses
                        
                        .Include(w => w.ShippingOptions)
                            
                        .Where(w => warehouseIds.Contains(w.Id))
                        .AsNoTracking()
                        .ToDictionaryAsync(w => w.Id, cancellationToken);

                    // Populate on ProductWarehouses
                    if (parameters.IncludeProductWarehouses && product.ProductWarehouses != null)
                    {
                        foreach (var pw in product.ProductWarehouses.Where(pw => pw.Warehouse != null))
                        {
                            if (warehousesWithData.TryGetValue(pw.Warehouse!.Id, out var fullWarehouse))
                            {
                                pw.Warehouse.SetServiceRegions(fullWarehouse.ServiceRegions);
                                pw.Warehouse.ShippingOptions = fullWarehouse.ShippingOptions;
                            }
                        }
                    }

                    // Populate on ProductRootWarehouses
                    if (parameters.IncludeProductRootWarehouses && product.ProductRoot?.ProductRootWarehouses != null)
                    {
                        foreach (var prw in product.ProductRoot.ProductRootWarehouses.Where(prw => prw.Warehouse != null))
                        {
                            if (warehousesWithData.TryGetValue(prw.Warehouse!.Id, out var fullWarehouse))
                            {
                                prw.Warehouse.SetServiceRegions(fullWarehouse.ServiceRegions);
                                prw.Warehouse.ShippingOptions = fullWarehouse.ShippingOptions;
                            }
                        }
                    }
                }
            }

            return product;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Query products with filtering, pagination and sorting
    /// </summary>
    /// <param name="parameters"></param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    private static IQueryable<Product> BuildBaseProductQuery(
        MerchelloDbContext db,
        ProductQueryParameters parameters,
        int effectiveLowStockThreshold)
    {
        IQueryable<Product> baseQuery = db.Products;

        var productTypeKeys = new HashSet<Guid>();
        if (parameters.ProductTypeKey.HasValue)
            productTypeKeys.Add(parameters.ProductTypeKey.Value);
        if (parameters.ProductTypeKeys?.Any() == true)
            productTypeKeys.UnionWith(parameters.ProductTypeKeys);

        if (productTypeKeys.Count > 0)
        {
            baseQuery = baseQuery.Where(x => productTypeKeys.Contains(x.ProductRoot.ProductTypeId));
        }

        if (!string.IsNullOrWhiteSpace(parameters.ProductTypeAlias))
        {
            var aliasLower = parameters.ProductTypeAlias.Trim().ToLower();
            baseQuery = baseQuery.Where(x =>
                x.ProductRoot.ProductType != null &&
                x.ProductRoot.ProductType.Alias != null &&
                x.ProductRoot.ProductType.Alias.ToLower() == aliasLower);
        }

        var productRootKeys = new HashSet<Guid>();
        if (parameters.ProductRootKey.HasValue)
            productRootKeys.Add(parameters.ProductRootKey.Value);
        if (parameters.ProductRootKeys?.Any() == true)
            productRootKeys.UnionWith(parameters.ProductRootKeys);

        if (parameters.ProductIds?.Any() == true && productRootKeys.Count > 0)
        {
            baseQuery = baseQuery.Where(x =>
                parameters.ProductIds.Contains(x.Id) || productRootKeys.Contains(x.ProductRootId));
        }
        else if (parameters.ProductIds?.Any() == true)
        {
            baseQuery = baseQuery.Where(x => parameters.ProductIds.Contains(x.Id));
        }
        else if (productRootKeys.Count > 0)
        {
            baseQuery = baseQuery.Where(x => productRootKeys.Contains(x.ProductRootId));
        }

        if (parameters.CollectionIds?.Any() == true)
        {
            baseQuery = baseQuery.Where(x => x.ProductRoot.Collections.Any(pc => parameters.CollectionIds.Contains(pc.Id)));
        }

        if (parameters.FilterKeys?.Any() == true)
        {
            baseQuery = baseQuery.Where(x => x.Filters.Any(pc => parameters.FilterKeys.Contains(pc.Id)));
        }

        if (parameters.FilterKeyGroups?.Any() == true)
        {
            foreach (var groupFilterIds in parameters.FilterKeyGroups.Where(g => g.Count > 0))
            {
                var ids = groupFilterIds;
                baseQuery = baseQuery.Where(x => x.Filters.Any(pc => ids.Contains(pc.Id)));
            }
        }

        if (parameters.SupplierIds?.Any() == true)
        {
            baseQuery = baseQuery.Where(x =>
                x.ProductRoot.ProductRootWarehouses.Any(prw =>
                    prw.Warehouse != null &&
                    prw.Warehouse.SupplierId.HasValue &&
                    parameters.SupplierIds.Contains(prw.Warehouse.SupplierId.Value)) ||
                x.ProductWarehouses.Any(pw =>
                    pw.Warehouse != null &&
                    pw.Warehouse.SupplierId.HasValue &&
                    parameters.SupplierIds.Contains(pw.Warehouse.SupplierId.Value)));
        }

        if (!string.IsNullOrWhiteSpace(parameters.Search))
        {
            var searchLower = parameters.Search.ToLower();
            baseQuery = baseQuery.Where(x =>
                (x.ProductRoot.RootName != null && x.ProductRoot.RootName.ToLower().Contains(searchLower)) ||
                (x.Sku != null && x.Sku.ToLower().Contains(searchLower)) ||
                (x.ProductRoot.Vendor != null && x.ProductRoot.Vendor.ToLower().Contains(searchLower)));
        }

        if (!string.IsNullOrWhiteSpace(parameters.Vendor))
        {
            var vendorLower = parameters.Vendor.Trim().ToLower();
            baseQuery = baseQuery.Where(x =>
                x.ProductRoot.Vendor != null &&
                x.ProductRoot.Vendor.ToLower() == vendorLower);
        }

        if (!string.IsNullOrWhiteSpace(parameters.Tag))
        {
            var normalizedTag = ProductTagFactory.NormalizeTagName(parameters.Tag);
            baseQuery = baseQuery.Where(x =>
                x.ProductRoot.ProductRootTags.Any(prt => prt.ProductTag.NormalizedName == normalizedTag));
        }

        if (parameters.AvailabilityFilter == ProductAvailabilityFilter.Available)
        {
            baseQuery = baseQuery.Where(x => x.AvailableForPurchase && x.CanPurchase);
        }
        else if (parameters.AvailabilityFilter == ProductAvailabilityFilter.Unavailable)
        {
            baseQuery = baseQuery.Where(x => !x.AvailableForPurchase || !x.CanPurchase);
        }

        if (parameters.StockStatusFilter != ProductStockStatusFilter.All)
        {
            // Same rules as MapToProductVariantDto, so the list and the product page agree. Only stock at the product's
            // own warehouses counts (as in SellableStockRule), Untracked is listed with In Stock, and a variant without a
            // stock record there with Out of Stock, because checkout cannot sell it.
            var threshold = effectiveLowStockThreshold;
            var stockQuery = baseQuery.Select(x => new
            {
                Product = x,
                IsUntracked =
                    x.ProductRoot.IsDigitalProduct ||
                    (x.IsBundle && x.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents) ||
                    x.ProductWarehouses.Any(pw =>
                        !pw.TrackStock &&
                        x.ProductRoot.ProductRootWarehouses.Any(rw => rw.WarehouseId == pw.WarehouseId)),
                HasStock = x.ProductWarehouses.Any(pw =>
                    pw.Stock > pw.ReservedStock &&
                    x.ProductRoot.ProductRootWarehouses.Any(rw => rw.WarehouseId == pw.WarehouseId)),
                HasLowStock = x.ProductWarehouses.Any(pw =>
                    pw.Stock > pw.ReservedStock &&
                    pw.Stock - pw.ReservedStock <= threshold &&
                    x.ProductRoot.ProductRootWarehouses.Any(rw => rw.WarehouseId == pw.WarehouseId))
            });
            baseQuery = (parameters.StockStatusFilter switch
            {
                ProductStockStatusFilter.InStock => stockQuery.Where(s => s.IsUntracked || (s.HasStock && !s.HasLowStock)),
                ProductStockStatusFilter.LowStock => stockQuery.Where(s => !s.IsUntracked && s.HasLowStock),
                ProductStockStatusFilter.OutOfStock => stockQuery.Where(s => !s.IsUntracked && !s.HasStock),
                _ => stockQuery
            }).Select(s => s.Product);
        }

        if (parameters.MinPrice.HasValue)
        {
            var saleNow = DateTime.UtcNow;
            // SQLite decimal comparisons can translate to ef_compare, which is unavailable
            // in some SQLite runtime setups. Cast to double for a provider-safe comparison.
            if (db.Database.IsSqlite())
            {
                var minPrice = (double)parameters.MinPrice.Value;
                baseQuery = baseQuery.Where(x =>
                    ((x.OnSale && x.PreviousPrice != null && (double)x.PreviousPrice.Value > (double)x.Price &&
                      ((x.SaleStartUtc != null && x.SaleStartUtc.Value > saleNow) ||
                       (x.SaleEndUtc != null && x.SaleEndUtc.Value < saleNow)))
                        ? (double)x.PreviousPrice.Value
                        : (double)x.Price) >= minPrice);
            }
            else
            {
                var minPrice = parameters.MinPrice.Value;
                baseQuery = baseQuery.Where(x =>
                    ((x.OnSale && x.PreviousPrice != null && x.PreviousPrice.Value > x.Price &&
                      ((x.SaleStartUtc != null && x.SaleStartUtc.Value > saleNow) ||
                       (x.SaleEndUtc != null && x.SaleEndUtc.Value < saleNow)))
                        ? x.PreviousPrice.Value
                        : x.Price) >= minPrice);
            }
        }

        if (parameters.MaxPrice.HasValue)
        {
            var saleNow = DateTime.UtcNow;
            // SQLite decimal comparisons can translate to ef_compare, which is unavailable
            // in some SQLite runtime setups. Cast to double for a provider-safe comparison.
            if (db.Database.IsSqlite())
            {
                var maxPrice = (double)parameters.MaxPrice.Value;
                baseQuery = baseQuery.Where(x =>
                    ((x.OnSale && x.PreviousPrice != null && (double)x.PreviousPrice.Value > (double)x.Price &&
                      ((x.SaleStartUtc != null && x.SaleStartUtc.Value > saleNow) ||
                       (x.SaleEndUtc != null && x.SaleEndUtc.Value < saleNow)))
                        ? (double)x.PreviousPrice.Value
                        : (double)x.Price) <= maxPrice);
            }
            else
            {
                var maxPrice = parameters.MaxPrice.Value;
                baseQuery = baseQuery.Where(x =>
                    ((x.OnSale && x.PreviousPrice != null && x.PreviousPrice.Value > x.Price &&
                      ((x.SaleStartUtc != null && x.SaleStartUtc.Value > saleNow) ||
                       (x.SaleEndUtc != null && x.SaleEndUtc.Value < saleNow)))
                        ? x.PreviousPrice.Value
                        : x.Price) <= maxPrice);
            }
        }

        if (parameters.WarehouseId.HasValue)
        {
            baseQuery = baseQuery.Where(x =>
                x.ProductRoot.ProductRootWarehouses.Any(prw => prw.WarehouseId == parameters.WarehouseId.Value));
        }

        if (parameters.Status.HasValue)
        {
            var status = parameters.Status.Value;
            baseQuery = baseQuery.Where(x => x.ProductRoot.Status == status);
        }

        if (parameters.PublishedOnly)
        {
            var nowUtc = DateTime.UtcNow;
            baseQuery = baseQuery.Where(x =>
                x.ProductRoot.Status == ProductStatus.Active &&
                (x.ProductRoot.PublishAtUtc == null || x.ProductRoot.PublishAtUtc <= nowUtc) &&
                (x.ProductRoot.UnpublishAtUtc == null || x.ProductRoot.UnpublishAtUtc > nowUtc));
        }

        return baseQuery;
    }

    /// <summary>A field that was cleared in the Backoffice arrives as an empty text and is stored as "no value".</summary>
    private static string? NullIfWhiteSpace(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private static bool HasFilterSelection(ProductQueryParameters parameters) =>
        parameters.FilterKeys?.Any() == true ||
        parameters.FilterKeyGroups?.Any(g => g.Count > 0) == true;

    /// <summary>
    /// Builds a query without Includes: one row per product that belongs in the result.
    /// </summary>
    private IQueryable<Product> BuildProductResultQuery(
        MerchelloDbContext db,
        ProductQueryParameters parameters,
        int effectiveLowStockThreshold,
        HashSet<Guid>? allowedProductRootIds)
    {
        var baseQuery = BuildBaseProductQuery(db, parameters, effectiveLowStockThreshold);
        if (allowedProductRootIds != null)
        {
            baseQuery = baseQuery.Where(x => allowedProductRootIds.Contains(x.ProductRootId));
        }

        if (HasFilterSelection(parameters))
        {
            // Collapse to one matching variant per root using a correlated subquery
            var rootIdsQuery = baseQuery.Select(p => p.ProductRootId).Distinct();

            return rootIdsQuery
                .Select(rootId => baseQuery
                    .Where(p => p.ProductRootId == rootId)
                    .OrderByDescending(p => p.Default)
                    .ThenBy(p => p.Id)
                    .FirstOrDefault()!)!; // one product per root
        }

        // If no filters are applied, return only default variant unless explicitly asking for all variants
        return parameters.AllVariants ? baseQuery : baseQuery.Where(x => x.Default);
    }

    /// <summary>
    /// True when the query selects on values that differ between the variants of a product.
    /// </summary>
    private static bool HasVariantSelection(ProductQueryParameters parameters) =>
        HasFilterSelection(parameters) ||
        !string.IsNullOrWhiteSpace(parameters.Search) ||
        parameters.StockStatusFilter != ProductStockStatusFilter.All ||
        parameters.AvailabilityFilter != ProductAvailabilityFilter.All ||
        parameters.MinPrice.HasValue ||
        parameters.MaxPrice.HasValue;

    public async Task<PaginatedList<Product>> QueryProducts(ProductQueryParameters parameters, CancellationToken cancellationToken = default)
    {
        var effectiveLowStockThreshold = parameters.HasExplicitLowStockThreshold
            ? parameters.LowStockThreshold
            : await GetLowStockThresholdAsync(cancellationToken);

        HashSet<Guid>? allowedProductRootIds = null;
        if (!parameters.IgnoreStoreCatalogFilter)
        {
            allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
            if (allowedProductRootIds is { Count: 0 })
            {
                return new PaginatedList<Product>([], 0, Math.Max(1, parameters.CurrentPage), Math.Max(1, parameters.AmountPerPage));
            }

            if (parameters.WarehouseId.HasValue)
            {
                var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
                if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(parameters.WarehouseId.Value))
                {
                    return new PaginatedList<Product>([], 0, Math.Max(1, parameters.CurrentPage), Math.Max(1, parameters.AmountPerPage));
                }
            }
        }

        var idsByShownPrice = await GetIdsByShownPriceAsync(
            parameters, effectiveLowStockThreshold, allowedProductRootIds, cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var hasFilterSelection = HasFilterSelection(parameters);
            var resultQuery = BuildProductResultQuery(db, parameters, effectiveLowStockThreshold, allowedProductRootIds);

            // Paging
            var currentPage = Math.Max(1, parameters.CurrentPage);
            var pageIndex = currentPage - 1;
            var pageSize = Math.Max(1, parameters.AmountPerPage);

            List<Guid> orderedIds;
            int totalCount;

            var isSqlite = db.Database.IsSqlite();
            var pricingNowUtc = DateTime.UtcNow;

            if (idsByShownPrice != null)
            {
                totalCount = idsByShownPrice.Count;
                orderedIds = idsByShownPrice.Skip(pageIndex * pageSize).Take(pageSize).ToList();
            }
            // Handle Popularity ordering specially - requires aggregating sales data
            else if (parameters.OrderBy == ProductOrderBy.Popularity)
            {
                var validProductIds = resultQuery.Select(x => x.Id);

                // Get count of products with sales
                var totalSoldCount = await GetPopularProductsCountAsync(
                    db,
                    storeContext,
                    validProductIds,
                    parameters.PopularityFromDate,
                    parameters.PopularityToDate,
                    cancellationToken);

                // Total matching products (including zero-sale products ranked after sold products)
                totalCount = await resultQuery.Select(x => x.Id).CountAsync(cancellationToken: cancellationToken);

                var skip = pageIndex * pageSize;

                // Fallback to standard ordering when there is zero sales data
                if (totalSoldCount == 0)
                {
                    var orderedQuery = ApplyOrdering(resultQuery, ProductOrderBy.PriceAsc, isSqlite, pricingNowUtc);
                    orderedIds = await orderedQuery
                        .Skip(skip)
                        .Take(pageSize)
                        .Select(x => x.Id)
                        .ToListAsync(cancellationToken: cancellationToken);
                }
                else
                {
                    orderedIds = [];

                    if (skip < totalSoldCount)
                    {
                        var soldIds = await GetProductIdsByPopularityAsync(
                            db,
                            storeContext,
                            validProductIds,
                            parameters.PopularityFromDate,
                            parameters.PopularityToDate,
                            skip,
                            pageSize,
                            cancellationToken);
                        orderedIds.AddRange(soldIds);
                    }

                    // Backfill remaining page slots with unsold matching products so zero-sale items are never dropped
                    var remainingTake = pageSize - orderedIds.Count;
                    if (remainingTake > 0)
                    {
                        var soldLineItemsQuery = BuildCompletedProductSalesQuery(
                            db,
                            storeContext,
                            parameters.PopularityFromDate,
                            parameters.PopularityToDate);

                        var soldProductIdQuery = soldLineItemsQuery
                            .Select(li => li.ProductId!.Value)
                            .Distinct();

                        var unsoldSkip = Math.Max(0, skip - totalSoldCount);
                        var unsoldQuery = ApplyOrdering(
                            resultQuery.Where(p => !soldProductIdQuery.Contains(p.Id)),
                            ProductOrderBy.PriceAsc,
                            isSqlite,
                            pricingNowUtc);

                        var unsoldIds = await unsoldQuery
                            .Skip(unsoldSkip)
                            .Take(remainingTake)
                            .Select(x => x.Id)
                            .ToListAsync(cancellationToken: cancellationToken);

                        orderedIds.AddRange(unsoldIds);
                    }
                }
            }
            else
            {
                // Standard ordering - count and paginate normally
                totalCount = await resultQuery.Select(x => x.Id).CountAsync(cancellationToken: cancellationToken);

                IQueryable<Product> orderedQuery;
                if (parameters.OrderBy == ProductOrderBy.Featured && parameters.CollectionIds is { Count: 1 })
                {
                    var featuredCollectionId = parameters.CollectionIds[0];
                    orderedQuery = resultQuery
                        .OrderBy(p => p.ProductRoot.ProductRootCollections
                            .Where(prc => prc.CollectionId == featuredCollectionId)
                            .Select(prc => prc.SortOrder)
                            .FirstOrDefault())
                        .ThenBy(p => p.ProductRoot.RootName)
                        .ThenBy(p => p.Id);
                }
                else
                {
                    orderedQuery = ApplyOrdering(resultQuery, parameters.OrderBy, isSqlite, pricingNowUtc);
                }
                orderedIds = await orderedQuery
                    .Skip(pageIndex * pageSize)
                    .Take(pageSize)
                    .Select(x => x.Id)
                    .ToListAsync(cancellationToken: cancellationToken);
            }

            // If no results, return empty
            if (orderedIds.Count == 0)
            {
                return new PaginatedList<Product>([], totalCount, currentPage, pageSize);
            }

            // Materialize items with requested Includes
            IQueryable<Product> itemsQuery = db.Products
                .Where(p => orderedIds.Contains(p.Id));
            itemsQuery = itemsQuery
                .Include(x => x.ProductRoot)
                .ThenInclude(x => x.Collections);
            itemsQuery = itemsQuery
                .Include(x => x.ProductRoot)
                .ThenInclude(x => x.ProductType);

            if (parameters.IncludeProductFilters || hasFilterSelection)
            {
                itemsQuery = itemsQuery.Include(x => x.Filters);
            }

            if (parameters.IncludeProductWarehouses)
            {
                itemsQuery = itemsQuery
                    .Include(x => x.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                            ;

                itemsQuery = itemsQuery
                    .Include(x => x.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                            .ThenInclude(w => w.ShippingOptions)
                                ;
            }

            if (parameters.IncludeSiblingVariants)
            {
                itemsQuery = itemsQuery.Include(x => x.ProductRoot)
                    .ThenInclude(x => x.Products)
                        .ThenInclude(v => v.ProductWarehouses)
                            .ThenInclude(pw => pw.Warehouse);
            }

            if (parameters.IncludeProductRootWarehouses)
            {
                itemsQuery = itemsQuery.Include(x => x.ProductRoot)
                    .ThenInclude(x => x.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                    ;

                itemsQuery = itemsQuery.Include(x => x.ProductRoot)
                    .ThenInclude(x => x.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                    .ThenInclude(w => w!.ShippingOptions)
                    ;
            }

            var hasMultipleCollectionIncludes =
                parameters.IncludeProductFilters ||
                hasFilterSelection ||
                parameters.IncludeProductWarehouses ||
                parameters.IncludeSiblingVariants ||
                parameters.IncludeProductRootWarehouses;

            if (hasMultipleCollectionIncludes)
            {
                itemsQuery = itemsQuery.AsSplitQuery();
            }

            // Use identity resolution when NoTracking + IncludeSiblingVariants so circular ProductRoot <-> Products
            // references fix up cleanly without paying full change-tracker snapshot overhead.
            if (parameters.NoTracking)
            {
                itemsQuery = parameters.IncludeSiblingVariants
                    ? itemsQuery.AsNoTrackingWithIdentityResolution()
                    : itemsQuery.AsNoTracking();
            }

            var materializedItems = await itemsQuery.ToListAsync(cancellationToken: cancellationToken);

            // Preserve the ordering from orderedIds (important for Popularity ordering)
            var items = orderedIds
                .Select(id => materializedItems.FirstOrDefault(p => p.Id == id))
                .Where(p => p != null)
                .Cast<Product>()
                .ToList();

            return new PaginatedList<Product>(items, totalCount, currentPage, pageSize);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Query products returning summary DTOs for list views.
    /// Uses database projection for better performance.
    /// </summary>
    public async Task<PaginatedList<ProductListItemDto>> QueryProductsSummary(ProductQueryParameters parameters, CancellationToken cancellationToken = default)
    {
        var effectiveLowStockThreshold = parameters.HasExplicitLowStockThreshold
            ? parameters.LowStockThreshold
            : await GetLowStockThresholdAsync(cancellationToken);

        HashSet<Guid>? allowedProductRootIds = null;
        if (!parameters.IgnoreStoreCatalogFilter)
        {
            allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
            if (allowedProductRootIds is { Count: 0 })
            {
                return new PaginatedList<ProductListItemDto>([], 0, Math.Max(1, parameters.CurrentPage), Math.Max(1, parameters.AmountPerPage));
            }

            if (parameters.WarehouseId.HasValue)
            {
                var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
                if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(parameters.WarehouseId.Value))
                {
                    return new PaginatedList<ProductListItemDto>([], 0, Math.Max(1, parameters.CurrentPage), Math.Max(1, parameters.AmountPerPage));
                }
            }
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Build filtered base query (shared with QueryProducts)
            var baseQuery = BuildBaseProductQuery(db, parameters, effectiveLowStockThreshold);
            if (allowedProductRootIds != null)
            {
                baseQuery = baseQuery.Where(x => allowedProductRootIds.Contains(x.ProductRootId));
            }

            // Only default variants for the list view; when variant-level filters are applied,
            // match product roots where ANY variant satisfies the filter and project the root's default variant
            IQueryable<Product> resultQuery;
            if (HasVariantSelection(parameters))
            {
                var matchingRootIds = baseQuery.Select(p => p.ProductRootId).Distinct();
                resultQuery = db.Products.Where(p => p.Default && matchingRootIds.Contains(p.ProductRootId));
            }
            else
            {
                resultQuery = baseQuery.Where(x => x.Default);
            }

            // Paging
            var currentPage = Math.Max(1, parameters.CurrentPage);
            var pageIndex = currentPage - 1;
            var pageSize = Math.Max(1, parameters.AmountPerPage);

            // Get total count
            var totalCount = await resultQuery.CountAsync(cancellationToken);

            if (totalCount == 0)
            {
                return new PaginatedList<ProductListItemDto>([], 0, currentPage, pageSize);
            }

            // Apply ordering - special handling for Popularity and WarehousePriority
            List<ProductListItemDto> items;
            if (parameters.OrderBy == ProductOrderBy.Popularity)
            {
                var matchingRootIdsQuery = resultQuery.Select(p => p.ProductRootId).Distinct();

                var salesQuery = BuildCompletedProductSalesQuery(
                    db,
                    storeContext,
                    parameters.PopularityFromDate,
                    parameters.PopularityToDate);

                var soldByRootQuery = salesQuery
                    .Join(
                        db.Products.AsNoTracking().Where(p => matchingRootIdsQuery.Contains(p.ProductRootId)),
                        li => li.ProductId!.Value,
                        p => p.Id,
                        (li, p) => new { p.ProductRootId, li.Quantity })
                    .GroupBy(x => x.ProductRootId)
                    .Select(g => new { ProductRootId = g.Key, TotalSold = g.Sum(x => x.Quantity) });

                var totalSoldRoots = await soldByRootQuery.CountAsync(cancellationToken);
                var skip = pageIndex * pageSize;

                List<Guid> pageRootIds = [];
                if (skip < totalSoldRoots)
                {
                    pageRootIds = await soldByRootQuery
                        .OrderByDescending(x => x.TotalSold)
                        .ThenBy(x => x.ProductRootId)
                        .Skip(skip)
                        .Take(pageSize)
                        .Select(x => x.ProductRootId)
                        .ToListAsync(cancellationToken);
                }

                var remainingTake = pageSize - pageRootIds.Count;
                if (remainingTake > 0)
                {
                    var soldRootIdsQuery = soldByRootQuery.Select(x => x.ProductRootId);
                    var unsoldSkip = Math.Max(0, skip - totalSoldRoots);
                    var unsoldRootIds = await resultQuery
                        .Where(p => !soldRootIdsQuery.Contains(p.ProductRootId))
                        .OrderBy(p => p.ProductRoot.RootName)
                        .ThenBy(p => p.ProductRootId)
                        .Skip(unsoldSkip)
                        .Take(remainingTake)
                        .Select(p => p.ProductRootId)
                        .ToListAsync(cancellationToken);
                    pageRootIds.AddRange(unsoldRootIds);
                }

                var pageItems = pageRootIds.Count == 0
                    ? []
                    : await resultQuery
                        .Where(p => pageRootIds.Contains(p.ProductRootId))
                        .Select(p => new ProductListItemDto
                        {
                            Id = p.Id,
                            ProductRootId = p.ProductRootId,
                            RootName = p.ProductRoot.RootName ?? p.Name ?? "Unknown",
                            Sku = db.Products.Count(v => v.ProductRootId == p.ProductRootId) > 1
                                ? null
                                : p.Sku,
                            Price = p.Price,
                            VariantCount = db.Products.Count(v => v.ProductRootId == p.ProductRootId),
                            MinPrice = p.Price, // Placeholder - updated below
                            MaxPrice = p.Price, // Placeholder - updated below
                            HasWarehouse = db.ProductRootWarehouses
                                .Any(prw => prw.ProductRootId == p.ProductRootId),
                            HasShippingOptions = db.ProductRootWarehouses
                                .Where(prw => prw.ProductRootId == p.ProductRootId)
                                .Any(prw => prw.Warehouse!.ShippingOptions.Any()),
                            Purchaseable = p.AvailableForPurchase && p.CanPurchase,
                            ProductTypeName = p.ProductRoot.ProductType.Name ?? "",
                            Vendor = p.ProductRoot.Vendor,
                            Tags = p.ProductRoot.ProductRootTags.Select(prt => prt.ProductTag.Name).ToList(),
                            CollectionNames = p.ProductRoot.Collections.Select(c => c.Name ?? "").ToList(),
                            ImageUrl = p.Images.FirstOrDefault() ?? p.ProductRoot.RootImages.FirstOrDefault(),
                            IsDigitalProduct = p.ProductRoot.IsDigitalProduct,
                            Status = p.ProductRoot.Status,
                            IsSubscriptionProduct = p.ProductRoot.IsSubscriptionProduct,
                            IsBundle = p.IsBundle
                        })
                        .AsNoTracking()
                        .ToListAsync(cancellationToken);

                var orderLookup = pageRootIds
                    .Select((rootId, idx) => (rootId, idx))
                    .ToDictionary(x => x.rootId, x => x.idx);
                items = pageItems
                    .OrderBy(x => orderLookup.GetValueOrDefault(x.ProductRootId, int.MaxValue))
                    .ToList();
            }
            else
            {
                IQueryable<Product> orderedQuery;
                if (parameters.OrderBy == ProductOrderBy.WarehousePriority && parameters.WarehouseId.HasValue)
                {
                    // Order by warehouse priority then by name
                    var warehouseId = parameters.WarehouseId.Value;
                    orderedQuery = resultQuery
                        .OrderBy(p => p.ProductRoot.ProductRootWarehouses
                            .Where(prw => prw.WarehouseId == warehouseId)
                            .Select(prw => prw.PriorityOrder)
                            .FirstOrDefault())
                        .ThenBy(p => p.ProductRoot.RootName)
                        .ThenBy(p => p.Id);
                }
                else if (parameters.OrderBy == ProductOrderBy.Featured && parameters.CollectionIds is { Count: 1 })
                {
                    var featuredCollectionId = parameters.CollectionIds[0];
                    orderedQuery = resultQuery
                        .OrderBy(p => p.ProductRoot.ProductRootCollections
                            .Where(prc => prc.CollectionId == featuredCollectionId)
                            .Select(prc => prc.SortOrder)
                            .FirstOrDefault())
                        .ThenBy(p => p.ProductRoot.RootName)
                        .ThenBy(p => p.Id);
                }
                else
                {
                    orderedQuery = ApplyOrdering(resultQuery, parameters.OrderBy, db.Database.IsSqlite(), DateTime.UtcNow);
                }

                // Project directly to DTO with database-level aggregations
                // Note: MinPrice/MaxPrice use placeholder - we calculate them in a separate query
                // to avoid Umbraco SQLite wrapper issues with ef_min/ef_max/EF_DECIMAL
                items = await orderedQuery
                    .Skip(pageIndex * pageSize)
                    .Take(pageSize)
                    .Select(p => new ProductListItemDto
                    {
                        Id = p.Id,
                        ProductRootId = p.ProductRootId,
                        RootName = p.ProductRoot.RootName ?? p.Name ?? "Unknown",
                        Sku = db.Products.Count(v => v.ProductRootId == p.ProductRootId) > 1
                            ? null
                            : p.Sku,
                        Price = p.Price,
                        VariantCount = db.Products.Count(v => v.ProductRootId == p.ProductRootId),
                        MinPrice = p.Price, // Placeholder - updated below
                        MaxPrice = p.Price, // Placeholder - updated below
                        HasWarehouse = db.ProductRootWarehouses
                            .Any(prw => prw.ProductRootId == p.ProductRootId),
                        HasShippingOptions = db.ProductRootWarehouses
                            .Where(prw => prw.ProductRootId == p.ProductRootId)
                            .Any(prw => prw.Warehouse!.ShippingOptions.Any()),
                        Purchaseable = p.AvailableForPurchase && p.CanPurchase,
                        ProductTypeName = p.ProductRoot.ProductType.Name ?? "",
                        Vendor = p.ProductRoot.Vendor,
                        Tags = p.ProductRoot.ProductRootTags.Select(prt => prt.ProductTag.Name).ToList(),
                        CollectionNames = p.ProductRoot.Collections.Select(c => c.Name ?? "").ToList(),
                        ImageUrl = p.Images.FirstOrDefault() ?? p.ProductRoot.RootImages.FirstOrDefault(),
                        IsDigitalProduct = p.ProductRoot.IsDigitalProduct,
                        Status = p.ProductRoot.Status,
                        IsSubscriptionProduct = p.ProductRoot.IsSubscriptionProduct,
                        IsBundle = p.IsBundle
                    })
                    .AsNoTracking()
                    .ToListAsync(cancellationToken);
            }

            // Get min/max effective prices: load minimal pricing columns and aggregate in memory
            // This avoids SQLite's ef_min/ef_max decimal function issues while honoring scheduled sales
            if (items.Count > 0)
            {
                var summaryNowUtc = DateTime.UtcNow;
                var productRootIds = items.Select(x => x.ProductRootId).Distinct().ToList();

                var priceRows = await db.Products
                    .Where(p => productRootIds.Contains(p.ProductRootId))
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        p.Price,
                        p.OnSale,
                        p.PreviousPrice,
                        p.SaleStartUtc,
                        p.SaleEndUtc
                    })
                    .AsNoTracking()
                    .ToListAsync(cancellationToken);

                var effectiveByProductId = new Dictionary<Guid, decimal>(priceRows.Count);
                var effectiveRows = priceRows
                    .Select(p =>
                    {
                        var effectivePrice = ProductSalePricingExtensions.GetEffectiveSalePricing(
                            p.Price, p.OnSale, p.PreviousPrice, p.SaleStartUtc, p.SaleEndUtc, summaryNowUtc).EffectivePrice;
                        effectiveByProductId[p.Id] = effectivePrice;
                        return (p.ProductRootId, EffectivePrice: effectivePrice);
                    })
                    .ToList();

                var priceDict = effectiveRows
                    .GroupBy(p => p.ProductRootId)
                    .ToDictionary(
                        g => g.Key,
                        g => (Min: g.Min(p => p.EffectivePrice), Max: g.Max(p => p.EffectivePrice)));

                foreach (var item in items)
                {
                    if (effectiveByProductId.TryGetValue(item.Id, out var effectiveDefaultPrice))
                    {
                        item.Price = effectiveDefaultPrice;
                    }

                    if (priceDict.TryGetValue(item.ProductRootId, out var range))
                    {
                        item.MinPrice = range.Min;
                        item.MaxPrice = range.Max;
                    }
                }

                // Load PriorityOrder when filtering by warehouse
                if (parameters.WarehouseId.HasValue)
                {
                    var priorityDict = await db.ProductRootWarehouses
                        .Where(prw => prw.WarehouseId == parameters.WarehouseId.Value &&
                                      productRootIds.Contains(prw.ProductRootId))
                        .Select(prw => new { prw.ProductRootId, prw.PriorityOrder })
                        .AsNoTracking()
                        .ToDictionaryAsync(x => x.ProductRootId, x => x.PriorityOrder, cancellationToken);

                    foreach (var item in items)
                    {
                        if (priorityDict.TryGetValue(item.ProductRootId, out var priority))
                        {
                            item.PriorityOrder = priority;
                        }
                    }
                }

                // Batch-load pending URL change flag counts (single query, zero N+1)
                var pendingUrlCounts = await db.ProductUrlHistories
                    .AsNoTracking()
                    .Where(h => productRootIds.Contains(h.ProductRootId) &&
                                h.Resolution == ProductUrlChangeResolution.Pending)
                    .GroupBy(h => h.ProductRootId)
                    .Select(g => new { ProductRootId = g.Key, Count = g.Count() })
                    .ToDictionaryAsync(x => x.ProductRootId, x => x.Count, cancellationToken);

                foreach (var item in items)
                {
                    if (pendingUrlCounts.TryGetValue(item.ProductRootId, out var pendingCount))
                    {
                        item.PendingUrlChangeCount = pendingCount;
                    }
                }
            }

            // Populate display labels from backend (source of truth)
            foreach (var item in items)
            {
                item.PurchaseStatusLabel = item.Purchaseable ? "Available" : "Unavailable";
                item.PurchaseStatusCssClass = item.Purchaseable ? "badge-positive" : "badge-danger";
                (item.StatusLabel, item.StatusCssClass) = item.Status switch
                {
                    ProductStatus.Draft => ("Draft", "badge-warning"),
                    ProductStatus.Archived => ("Archived", "badge-default"),
                    _ => ("Active", "badge-positive")
                };
            }

            return new PaginatedList<ProductListItemDto>(items, totalCount, currentPage, pageSize);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets a product root with all details including variants, options, and warehouse stock
    /// </summary>
    public async Task<ProductRootDetailDto?> GetProductRootWithDetails(Guid productRootId, CancellationToken cancellationToken = default)
    {
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            return null;
        }

        var lowStockThreshold = await GetLowStockThresholdAsync(cancellationToken);

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var productRoot = await BuildProductRootQuery(db, includeProducts: true, includeWarehouses: true, includeDetailIncludes: true)
                .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);

            if (productRoot == null)
            {
                return null;
            }

            var detailDto = MapToProductRootDetailDto(productRoot, lowStockThreshold);
            detailDto.PendingUrlChangeCount = await db.ProductUrlHistories
                .AsNoTracking()
                .CountAsync(
                    h => h.ProductRootId == productRootId &&
                         h.Resolution == ProductUrlChangeResolution.Pending,
                    cancellationToken);
            return detailDto;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Creates a new product root with a default variant
    /// </summary>
    public async Task<CrudResult<ProductRoot>> CreateProductRoot(CreateProductRootDto request, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductRoot>();
        ProductRoot? productRoot = null;
        if (!TryCheckPageSettings(request.ViewAlias, request.OpenGraphImage, result))
        {
            return result;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (!request.IsDigitalProduct &&
            allowedWarehouseIds != null &&
            request.WarehouseIds is { Count: > 0 } &&
            request.WarehouseIds.Any(id => !allowedWarehouseIds.Contains(id)))
        {
            result.AddErrorMessage("One or more selected warehouses are not accessible in the current store.");
            return result;
        }

        MerchelloStoreRuntimeSettings? runtimeSettings = null;
        if (!request.IsDigitalProduct &&
            (request.WarehouseIds == null || request.WarehouseIds.Count == 0) &&
            _storeSettingsService != null)
        {
            runtimeSettings = await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        }

        const int maxTagRetryAttempts = 3;
        bool saved = false;
        var normalizedSku = request.DefaultVariant.Sku?.Trim();
        var slug = slugHelper.GenerateSlug(request.RootName);
        for (var tagAttempt = 1; tagAttempt <= maxTagRetryAttempts; tagAttempt++)
        {
            string? rootUrl = null;
            result = new CrudResult<ProductRoot>();
            productRoot = null;
            saved = false;
            TaxGroup? taxGroup = null;
            ProductType? productType = null;
            List<ProductCollection> collections = [];
            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    await scope.ExecuteWithContextAsync<bool>(async db =>
                    {
                        taxGroup = await db.TaxGroups.FindAsync([request.TaxGroupId], cancellationToken);
            if (taxGroup == null)
            {
                result.AddErrorMessage("Tax group not found");
                return false;
            }

            productType = await db.ProductTypes.FindAsync([request.ProductTypeId], cancellationToken);
            if (productType == null)
            {
                result.AddErrorMessage("Product type not found");
                return false;
            }

            string? elementTypeAlias = null;
            if (!string.IsNullOrWhiteSpace(request.ElementTypeAlias))
            {
                elementTypeAlias = request.ElementTypeAlias.Trim();
                var elementType = await GetProductElementTypeAsync(elementTypeAlias, cancellationToken);
                if (elementType == null)
                {
                    result.AddErrorMessage($"Element Type '{elementTypeAlias}' not found or is not an Element Type");
                    return false;
                }
                elementTypeAlias = elementType.Alias;
            }
            else if (request.ElementProperties is { Count: > 0 })
            {
                result.AddErrorMessage("Element properties were provided without an Element Type selection");
                return false;
            }

            // Only assign Manual collections explicitly; Automated collections materialize on ProductCreatedNotification
            collections = request.CollectionIds?.Any() == true
                ? await db.ProductCollections
                    .Where(c => request.CollectionIds.Contains(c.Id) && c.CollectionType == CollectionType.Manual)
                    .ToListAsync(cancellationToken)
                : [];

            // Validate SKU uniqueness if one was provided
            if (await IsSkuTakenAsync(db))
            {
                return false;
            }

            (rootUrl, var urlProblem) = await ProductPageUrl.ResolveAsync(db, request.RootUrl, slug, Guid.Empty, current: null, cancellationToken);
            if (rootUrl == null)
            {
                result.AddErrorMessage(urlProblem);
                return false;
            }

            productRoot = productRootFactory.Create(
                name: request.RootName,
                rootUrl: rootUrl,
                taxGroup: taxGroup,
                productType: productType,
                collections: [],
                isDigitalProduct: request.IsDigitalProduct,
                rootImages: request.RootImages?.Select(g => g.ToString()).ToList());

            if (!string.IsNullOrWhiteSpace(request.GoogleShoppingFeedCategory))
            {
                productRoot.GoogleShoppingFeedCategory = request.GoogleShoppingFeedCategory.Trim();
            }
            if (!string.IsNullOrWhiteSpace(request.Vendor))
            {
                var trimmedVendor = request.Vendor.Trim();
                productRoot.Vendor = trimmedVendor.Length > 200 ? trimmedVendor[..200].Trim() : trimmedVendor;
            }
            if (!string.IsNullOrWhiteSpace(request.ShoppingFeedBrand))
            {
                productRoot.ShoppingFeedBrand = request.ShoppingFeedBrand.Trim();
            }
            if (request.ShoppingFeedCondition != null)
            {
                productRoot.ShoppingFeedCondition = NormalizeShoppingFeedCondition(request.ShoppingFeedCondition);
            }

            ApplyPageSettings(
                productRoot,
                request.Description,
                request.PageTitle,
                request.MetaDescription,
                request.CanonicalUrl,
                request.NoIndex,
                request.OpenGraphImage,
                request.ViewAlias);

            if (request.Status.HasValue)
            {
                productRoot.Status = request.Status.Value;
            }
            if (request.PublishAtUtc.HasValue)
            {
                productRoot.PublishAtUtc = ProductScheduleRules.ToUtc(request.PublishAtUtc);
            }
            if (request.UnpublishAtUtc.HasValue)
            {
                productRoot.UnpublishAtUtc = ProductScheduleRules.ToUtc(request.UnpublishAtUtc);
            }
            productRoot.IsSubscriptionProduct = request.IsSubscriptionProduct;
            productRoot.SubscriptionBillingInterval = request.SubscriptionBillingInterval;
            productRoot.SubscriptionBillingIntervalCount = request.SubscriptionBillingIntervalCount;
            productRoot.SubscriptionTrialDays = request.SubscriptionTrialDays;
            ApplySubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.StripePriceId, request.StripePriceId);
            ApplySubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.PayPalPlanId, request.PayPalPlanId);
            ApplySubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.BraintreePlanId, request.BraintreePlanId);

            if (!string.IsNullOrWhiteSpace(elementTypeAlias))
            {
                productRoot.ElementTypeAlias = elementTypeAlias;
            }

            if (request.ElementProperties is { Count: > 0 })
            {
                productRoot.ElementPropertyData = SerializeElementProperties(request.ElementProperties);
            }

            if (!TryApplyDigitalProductSettings(
                    productRoot,
                    request.DigitalDeliveryMethod,
                    request.DigitalFileIds,
                    request.DownloadLinkExpiryDays,
                    request.MaxDownloadsPerLink,
                    applyDefaults: true,
                    result))
            {
                return false;
            }

            return true;
                    });
                    scope.Complete();
                }

                if (!result.Success || productRoot == null || taxGroup == null || productType == null)
                {
                    return result;
                }

                // Publish "Before" notification - handlers can modify or cancel. No transaction is open.
                var creatingNotification = new ProductCreatingNotification(productRoot);
                if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
                {
                    result.AddErrorMessage(creatingNotification.CancelReason ?? "Product creation cancelled");
                    return result;
                }

                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
            if (await IsSkuTakenAsync(db))
            {
                return false;
            }

            // Again: a handler may have changed it, or somebody else may have taken it
            var (finalUrl, urlProblem) = await ProductPageUrl.ResolveAsync(
                db,
                productRoot.RootUrl == rootUrl ? request.RootUrl : productRoot.RootUrl,
                slug,
                productRoot.Id,
                current: null,
                cancellationToken);
            if (finalUrl == null)
            {
                result.AddErrorMessage(urlProblem);
                return false;
            }

            productRoot.RootUrl = finalUrl;

            // These exist already, only the product is new
            db.AttachRange([taxGroup, productType, .. collections]);
            db.RootProducts.Add(productRoot);

            if (collections.Count > 0)
            {
                var colIds = collections.Select(c => c.Id).ToList();
                var existingSorts = await db.ProductRootCollections
                    .AsNoTracking()
                    .Where(prc => colIds.Contains(prc.CollectionId))
                    .Select(prc => new { prc.CollectionId, prc.SortOrder })
                    .ToListAsync(cancellationToken);
                var nextSortByCol = existingSorts
                    .GroupBy(x => x.CollectionId)
                    .ToDictionary(g => g.Key, g => g.Max(x => x.SortOrder) + 1);

                foreach (var col in collections)
                {
                    var nextSort = nextSortByCol.GetValueOrDefault(col.Id, 0);
                    nextSortByCol[col.Id] = nextSort + 1;
                    var link = _collectionFactory.CreateMembership(col.Id, productRoot.Id, sortOrder: nextSort, isAutomatic: false);
                    link.Collection = col;
                    link.ProductRoot = productRoot;
                    db.ProductRootCollections.Add(link);
                }
            }

            if (request.Tags is { Count: > 0 })
            {
                await ApplyProductRootTagsAsync(db, productRoot, request.Tags, persistToDbContext: true, cancellationToken);
            }

            // Create default variant
            var defaultVariant = productFactory.Create(
                productRoot,
                request.DefaultVariant.Name ?? request.RootName,
                request.DefaultVariant.Price,
                request.DefaultVariant.CostOfGoods,
                request.DefaultVariant.Gtin ?? "",
                normalizedSku ?? "",
                true,
                null);

            defaultVariant.AvailableForPurchase = request.DefaultVariant.AvailableForPurchase;
            defaultVariant.CanPurchase = request.DefaultVariant.CanPurchase;

            db.Products.Add(defaultVariant);

            // Handle warehouse assignments (only for non-digital products, deduplicated preserving order).
            // In Simple Mode, automatically bind physical products to the managed default location when none are supplied.
            if (!request.IsDigitalProduct)
            {
                List<Guid> requestedWarehouseIds = request.WarehouseIds?.Distinct().ToList() ?? [];
                var autoAssignedSimpleWarehouse = false;

                if (requestedWarehouseIds.Count == 0 && runtimeSettings?.IsSimpleMode == true)
                {
                    Guid? defaultWarehouseId = runtimeSettings.DefaultWarehouseId;
                    if (defaultWarehouseId.HasValue &&
                        allowedWarehouseIds != null &&
                        !allowedWarehouseIds.Contains(defaultWarehouseId.Value))
                    {
                        defaultWarehouseId = null;
                    }

                    if (!defaultWarehouseId.HasValue)
                    {
                        IQueryable<Warehouses.Models.Warehouse> warehouseQuery = db.Warehouses.AsNoTracking();
                        if (allowedWarehouseIds != null)
                        {
                            var allowedList = allowedWarehouseIds.ToList();
                            warehouseQuery = warehouseQuery.Where(w => allowedList.Contains(w.Id));
                        }

                        defaultWarehouseId = await warehouseQuery
                            .OrderBy(w => w.DateCreated)
                            .Select(w => (Guid?)w.Id)
                            .FirstOrDefaultAsync(cancellationToken);
                    }

                    if (defaultWarehouseId.HasValue)
                    {
                        requestedWarehouseIds.Add(defaultWarehouseId.Value);
                        autoAssignedSimpleWarehouse = true;
                    }
                }

                if (requestedWarehouseIds.Count > 0)
                {
                    var validWarehouseIds = (await db.Warehouses
                        .Where(w => requestedWarehouseIds.Contains(w.Id))
                        .Select(w => w.Id)
                        .ToListAsync(cancellationToken))
                        .ToHashSet();

                    var shouldSeedInitialStockRow = autoAssignedSimpleWarehouse
                        || request.DefaultVariant.TrackStock.HasValue
                        || request.DefaultVariant.InitialStock.HasValue;
                    var initialTrackStock = request.DefaultVariant.TrackStock ?? false;
                    var initialStock = initialTrackStock
                        ? Math.Max(0, request.DefaultVariant.InitialStock ?? 0)
                        : 0;

                    var priority = 1;
                    foreach (var warehouseId in requestedWarehouseIds)
                    {
                        if (!validWarehouseIds.Contains(warehouseId))
                        {
                            continue;
                        }

                        db.ProductRootWarehouses.Add(new ProductRootWarehouse
                        {
                            ProductRootId = productRoot.Id,
                            WarehouseId = warehouseId,
                            PriorityOrder = priority++
                        });

                        if (shouldSeedInitialStockRow)
                        {
                            db.ProductWarehouses.Add(new ProductWarehouse
                            {
                                ProductId = defaultVariant.Id,
                                WarehouseId = warehouseId,
                                Stock = initialStock,
                                ReservedStock = 0,
                                TrackStock = initialTrackStock
                            });
                        }
                    }
                }
            }

            await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
            return result.Success;
            });

            if (saved && result.Success)
            {
                scope.Complete();
            }
        }
                break;
            }
            catch (DbUpdateException ex) when (tagAttempt < maxTagRetryAttempts &&
                                                ProductCatalogOpsService.IsProductTagUniqueConstraintViolation(ex))
            {
                logger.LogWarning(
                    ex,
                    "Concurrent ProductTag creation conflict while creating product root. Retry {Attempt}/{MaxAttempts}.",
                    tagAttempt,
                    maxTagRetryAttempts);
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        result.ResultObject = productRoot;

        // If created while scoped to a catalog-restricted store, atomically assign the new ProductRoot to that store
        // so concurrent product creates never overwrite each other's store product assignments.
        if (productRoot != null &&
            storeContext != null &&
            multiStoreService != null &&
            !storeContext.IsAllStoresScope &&
            storeContext.CurrentStoreId != Guid.Empty)
        {
            var assignTask = multiStoreService.AssignProductToStoreAsync(
                storeContext.CurrentStoreId,
                productRoot.Id,
                cancellationToken);
            if (assignTask != null)
            {
                await assignTask;
            }
        }

        // Publish "After" notification
        if (result.ResultObject != null)
        {
            await notificationPublisher.PublishAsync(
                new ProductCreatedNotification(result.ResultObject),
                cancellationToken);
        }

        return result;

        async Task<bool> IsSkuTakenAsync(MerchelloDbContext db)
        {
            if (string.IsNullOrEmpty(normalizedSku) ||
                !await db.Products.AnyAsync(p => p.Sku == normalizedSku, cancellationToken))
            {
                return false;
            }

            result.AddErrorMessage($"SKU '{normalizedSku}' already exists");
            return true;
        }
    }

    private static bool TryCheckPageSettings(string? viewAlias, string? openGraphImage, CrudResult<ProductRoot> result)
    {
        if (!string.IsNullOrWhiteSpace(viewAlias) && !ProductInputValidation.IsValidViewAlias(viewAlias.Trim()))
        {
            result.AddErrorMessage("View alias must be a view file name of 1-200 characters without path separators, '..', ':', a leading '~' or control characters.");
            return false;
        }

        if (openGraphImage?.Length > 255)
        {
            result.AddErrorMessage("Open Graph image value cannot exceed 255 characters.");
            return false;
        }

        return true;
    }

    /// <summary>
    /// Sets the values of the product page. A null value stays as it is, an empty text is removed.
    /// </summary>
    private static void ApplyPageSettings(
        ProductRoot productRoot,
        string? description,
        string? pageTitle,
        string? metaDescription,
        string? canonicalUrl,
        bool? noIndex,
        string? openGraphImage,
        string? viewAlias)
    {
        if (description != null) productRoot.Description = NullIfWhiteSpace(description);
        if (pageTitle != null) productRoot.PageTitle = NullIfWhiteSpace(pageTitle);
        if (metaDescription != null) productRoot.MetaDescription = NullIfWhiteSpace(metaDescription);
        if (canonicalUrl != null) productRoot.CanonicalUrl = NullIfWhiteSpace(canonicalUrl);
        if (noIndex.HasValue) productRoot.NoIndex = noIndex.Value;
        if (openGraphImage != null) productRoot.OpenGraphImage = NullIfWhiteSpace(openGraphImage);
        if (viewAlias != null) productRoot.ViewAlias = NullIfWhiteSpace(viewAlias.Trim());
    }

    internal static void ApplyWarehouseStockDelta(ProductWarehouse target, int? stock, int? reservedStock)
    {
        if (stock.HasValue)
        {
            target.Stock = stock.Value;
        }

        if (reservedStock.HasValue)
        {
            target.ReservedStock = reservedStock.Value;
        }
    }

    /// <summary>
    /// Updates an existing product root
    /// </summary>
    public async Task<CrudResult<ProductRoot>> UpdateProductRoot(Guid productRootId, UpdateProductRootDto request, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductRoot>();
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            result.AddErrorMessage("Product root not found");
            return result;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null &&
            request.WarehouseIds is { Count: > 0 } &&
            request.WarehouseIds.Any(id => !allowedWarehouseIds.Contains(id)))
        {
            result.AddErrorMessage("One or more selected warehouses are not accessible in the current store.");
            return result;
        }

        if (!TryCheckPageSettings(request.ViewAlias, request.OpenGraphImage, result))
        {
            return result;
        }

        MerchelloStoreRuntimeSettings? runtimeSettings = null;
        if (request.WarehouseIds == null && request.IsDigitalProduct == false && _storeSettingsService != null)
        {
            runtimeSettings = await _storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        }

        var nowUtc = DateTime.UtcNow;
        string? resolvedElementTypeAlias = null;
        ProductRoot? proposedRoot = null;

        // Phase 1: Load the product root in a short read scope and construct the proposed state
        // so ProductSavingNotification can run completely outside any write transaction.
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            var prepared = await readScope.ExecuteWithContextAsync<bool>(async db =>
            {
                proposedRoot = await db.RootProducts
                    .AsNoTrackingWithIdentityResolution()
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootCollections)
                        .ThenInclude(prc => prc.Collection)
                    .Include(pr => pr.ProductRootTags)
                        .ThenInclude(prt => prt.ProductTag)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);

                if (proposedRoot == null)
                {
                    result.AddErrorMessage("Product root not found");
                    return false;
                }

                if (request.CheckBeforeSave?.Invoke(proposedRoot) is { } preCheckProblem)
                {
                    result.AddErrorMessage(preCheckProblem);
                    return false;
                }

                if (request.ElementTypeAlias != null)
                {
                    var alias = request.ElementTypeAlias.Trim();
                    if (!string.IsNullOrWhiteSpace(alias))
                    {
                        var isSameAlias = string.Equals(proposedRoot.ElementTypeAlias, alias, StringComparison.OrdinalIgnoreCase);
                        if (!isSameAlias)
                        {
                            var elementType = await GetProductElementTypeAsync(alias, cancellationToken);
                            if (elementType == null)
                            {
                                result.AddErrorMessage($"Element Type '{alias}' not found or is not an Element Type");
                                return false;
                            }

                            resolvedElementTypeAlias = elementType.Alias;
                        }
                        else
                        {
                            resolvedElementTypeAlias = alias;
                        }
                    }
                }

                return await ApplyUpdateProductRootChangesAsync(
                    db,
                    proposedRoot,
                    request,
                    resolvedElementTypeAlias,
                    allowedWarehouseIds,
                    runtimeSettings,
                    nowUtc,
                    persistToDbContext: false,
                    result,
                    cancellationToken);
            });

            readScope.Complete();
            if (!prepared || proposedRoot == null)
            {
                return result;
            }
        }

        // Phase 2: Publish cancelable ProductSavingNotification outside any DB scope or write transaction.
        // Handlers may inspect/modify the full entity graph (scalars, ExtendedData, variants, collections, tags, warehouses) or cancel.
        var beforeSaving = ProductSavingGraphSync.Capture(proposedRoot);
        var savingNotification = new ProductSavingNotification(proposedRoot);
        if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
        {
            result.AddErrorMessage(savingNotification.CancelReason ?? "Product update cancelled");
            return result;
        }

        var handlerDelta = ProductSavingGraphSync.ComputeDelta(beforeSaving, proposedRoot);

        // Phase 3: Short atomic write scope — re-load tracked entity, re-run CheckBeforeSave under row lock,
        // re-apply DTO changes + replay all handler mutations, and save.
        ProductRoot? productRoot = null;
        const int maxUpdateTagRetryAttempts = 3;
        bool saved = false;
        string? previousRootUrl = null;
        for (var tagAttempt = 1; tagAttempt <= maxUpdateTagRetryAttempts; tagAttempt++)
        {
            result = new CrudResult<ProductRoot>();
            productRoot = null;
            previousRootUrl = null;
            saved = false;
            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        if (request.CheckBeforeSave != null)
                        {
                            await SqlServerRowLock.AcquireAsync<ProductRoot>(db, productRootId, cancellationToken);
                        }

                        productRoot = await db.RootProducts
                            .Include(pr => pr.Collections)
                            .Include(pr => pr.ProductRootCollections)
                                .ThenInclude(prc => prc.Collection)
                            .Include(pr => pr.ProductRootTags)
                                .ThenInclude(prt => prt.ProductTag)
                            .Include(pr => pr.ProductRootWarehouses)
                            .Include(pr => pr.Products)
                                .ThenInclude(p => p.ProductWarehouses)
                            .AsSplitQuery()
                            .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);

                        if (productRoot == null)
                        {
                            result.AddErrorMessage("Product root not found");
                            return false;
                        }

                        if (request.CheckBeforeSave?.Invoke(productRoot) is { } rootProblem)
                        {
                            result.AddErrorMessage(rootProblem);
                            return false;
                        }

                        previousRootUrl = productRoot.RootUrl;

                        if (!await ApplyUpdateProductRootChangesAsync(
                                db,
                                productRoot,
                                request,
                                resolvedElementTypeAlias,
                                allowedWarehouseIds,
                                runtimeSettings,
                                nowUtc,
                                persistToDbContext: true,
                                result,
                                cancellationToken))
                        {
                            return false;
                        }

                        var chosenUrl = productRoot.RootUrl;
                        await ProductSavingGraphSync.ApplyToTrackedAsync(
                            db,
                            productRoot,
                            handlerDelta,
                            _collectionFactory,
                            _tagFactory,
                            cancellationToken);

                        if (productRoot.RootUrl != chosenUrl &&
                            !await TrySetRootUrlAsync(db, productRoot, productRoot.RootUrl, chosenUrl, keepWhenRefused: false, result, cancellationToken))
                        {
                            return false;
                        }

                        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                        return result.Success;
                    });

                    if (saved && result.Success)
                    {
                        scope.Complete();
                    }
                }
                break;
            }
            catch (DbUpdateException ex) when (tagAttempt < maxUpdateTagRetryAttempts &&
                                                ProductCatalogOpsService.IsProductTagUniqueConstraintViolation(ex))
            {
                logger.LogWarning(
                    ex,
                    "Concurrent ProductTag creation conflict while updating product root {ProductRootId}. Retry {Attempt}/{MaxAttempts}.",
                    productRootId,
                    tagAttempt,
                    maxUpdateTagRetryAttempts);
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        result.ResultObject = productRoot;

        // Publish "After" notification
        if (result.ResultObject != null)
        {
            var savedNotification = new ProductSavedNotification(result.ResultObject);
            if (!string.IsNullOrWhiteSpace(previousRootUrl) &&
                !string.IsNullOrWhiteSpace(result.ResultObject.RootUrl) &&
                !string.Equals(previousRootUrl, result.ResultObject.RootUrl, StringComparison.OrdinalIgnoreCase))
            {
                savedNotification.State[Constants.NotificationStateKeys.PreviousRootUrl] = previousRootUrl;
            }

            await notificationPublisher.PublishAsync(
                savedNotification,
                cancellationToken);
        }

        return result;
    }

    /// <summary>
    /// Without a URL the product has no page, so a blank one is made from the name.
    /// </summary>
    private async Task<bool> TrySetRootUrlAsync(
        MerchelloDbContext db,
        ProductRoot productRoot,
        string? wanted,
        string? current,
        bool keepWhenRefused,
        CrudResult<ProductRoot> result,
        CancellationToken ct)
    {
        var (url, problem) = await ProductPageUrl.ResolveAsync(
            db, wanted, slugHelper.GenerateSlug(productRoot.RootName ?? ""), productRoot.Id, current, ct);
        if (url != null)
        {
            productRoot.RootUrl = url;
            return true;
        }

        // An earlier version saved URLs that are refused now. They must not stop a change of something else.
        if (keepWhenRefused || wanted == current)
        {
            result.AddWarningMessage($"{problem} This product keeps '{productRoot.RootUrl}'.");
            return true;
        }

        result.AddErrorMessage(problem);
        return false;
    }

    private async Task<bool> ApplyUpdateProductRootChangesAsync(
        MerchelloDbContext db,
        ProductRoot productRoot,
        UpdateProductRootDto request,
        string? resolvedElementTypeAlias,
        HashSet<Guid>? allowedWarehouseIds,
        MerchelloStoreRuntimeSettings? runtimeSettings,
        DateTime nowUtc,
        bool persistToDbContext,
        CrudResult<ProductRoot> result,
        CancellationToken cancellationToken)
    {
        // Reject flipping IsDigitalProduct = true while variant options or multiple variants exist
        if (request.IsDigitalProduct == true &&
            (productRoot.ProductOptions.Any(o => o.IsVariant) || productRoot.Products.Count > 1))
        {
            result.AddErrorMessage("Digital products cannot have variant options. Remove variant options before enabling digital product mode.");
            return false;
        }

        if (request.RootName != null)
        {
            productRoot.RootName = request.RootName;

            // For single-variant products, sync variant name with root name
            if (productRoot.Products.Count == 1)
            {
                var singleVariant = productRoot.Products.First();
                singleVariant.Name = request.RootName;
            }
        }

        if (request.RootUrl != null &&
            !await TrySetRootUrlAsync(db, productRoot, request.RootUrl, productRoot.RootUrl, request.KeepUrlWhenRefused, result, cancellationToken))
        {
            return false;
        }

        if (request.GoogleShoppingFeedCategory != null) productRoot.GoogleShoppingFeedCategory = NullIfWhiteSpace(request.GoogleShoppingFeedCategory);
        if (request.ClearVendor)
        {
            productRoot.Vendor = null;
        }
        else if (request.Vendor != null)
        {
            var trimmedVendor = request.Vendor.Trim();
            productRoot.Vendor = string.IsNullOrWhiteSpace(trimmedVendor)
                ? null
                : (trimmedVendor.Length > 200 ? trimmedVendor[..200].Trim() : trimmedVendor);
        }

        if (request.ShoppingFeedBrand != null)
        {
            var trimmedBrand = request.ShoppingFeedBrand.Trim();
            productRoot.ShoppingFeedBrand = string.IsNullOrWhiteSpace(trimmedBrand) ? null : trimmedBrand;
        }

        if (request.ShoppingFeedCondition != null)
        {
            productRoot.ShoppingFeedCondition = NormalizeShoppingFeedCondition(request.ShoppingFeedCondition);
        }

        if (request.DefaultPackageConfigurations != null)
        {
            productRoot.DefaultPackageConfigurations = request.DefaultPackageConfigurations
                .Select(p => new ProductPackage
                {
                    Weight = p.Weight,
                    LengthCm = p.LengthCm,
                    WidthCm = p.WidthCm,
                    HeightCm = p.HeightCm
                }).ToList();
        }

        if (request.IsDigitalProduct.HasValue) productRoot.IsDigitalProduct = request.IsDigitalProduct.Value;
        if (request.RootImages != null) productRoot.RootImages = request.RootImages.Select(g => g.ToString()).ToList();

        if (!TryApplyDigitalProductSettings(
                productRoot,
                request.DigitalDeliveryMethod,
                request.DigitalFileIds,
                request.DownloadLinkExpiryDays,
                request.MaxDownloadsPerLink,
                applyDefaults: false,
                result))
        {
            return false;
        }

        ApplyPageSettings(
            productRoot,
            request.Description,
            request.PageTitle,
            request.MetaDescription,
            request.CanonicalUrl,
            request.NoIndex,
            request.OpenGraphImage,
            request.ViewAlias);

        if (request.ElementTypeAlias != null)
        {
            var alias = request.ElementTypeAlias.Trim();
            if (string.IsNullOrWhiteSpace(alias))
            {
                productRoot.ElementTypeAlias = null;
                productRoot.ElementPropertyData = null;
            }
            else
            {
                var targetAlias = resolvedElementTypeAlias ?? alias;
                var isSameAlias = string.Equals(productRoot.ElementTypeAlias, targetAlias, StringComparison.OrdinalIgnoreCase);
                if (!isSameAlias)
                {
                    productRoot.ElementPropertyData = null;
                }

                productRoot.ElementTypeAlias = targetAlias;
            }
        }

        if (request.ElementProperties != null)
        {
            if (string.IsNullOrWhiteSpace(productRoot.ElementTypeAlias))
            {
                result.AddErrorMessage("Element properties were provided without an Element Type selection");
                return false;
            }

            productRoot.ElementPropertyData = SerializeElementProperties(request.ElementProperties);
        }

        var previousStatus = productRoot.Status;
        var previousPublishAtUtc = productRoot.PublishAtUtc;
        var previousUnpublishAtUtc = productRoot.UnpublishAtUtc;
        if (request.Status.HasValue) productRoot.Status = request.Status.Value;
        if (request.ClearPublishAtUtc) productRoot.PublishAtUtc = null;
        else if (request.PublishAtUtc.HasValue) productRoot.PublishAtUtc = ProductScheduleRules.ToUtc(request.PublishAtUtc);
        if (request.ClearUnpublishAtUtc) productRoot.UnpublishAtUtc = null;
        else if (request.UnpublishAtUtc.HasValue) productRoot.UnpublishAtUtc = ProductScheduleRules.ToUtc(request.UnpublishAtUtc);
        ProductScheduleRules.DiscardSpentDates(
            productRoot, previousStatus, previousPublishAtUtc, previousUnpublishAtUtc, nowUtc);
        if (request.IsSubscriptionProduct.HasValue) productRoot.IsSubscriptionProduct = request.IsSubscriptionProduct.Value;
        if (request.SubscriptionBillingInterval.HasValue) productRoot.SubscriptionBillingInterval = request.SubscriptionBillingInterval;
        if (request.SubscriptionBillingIntervalCount.HasValue) productRoot.SubscriptionBillingIntervalCount = request.SubscriptionBillingIntervalCount;
        if (request.SubscriptionTrialDays.HasValue) productRoot.SubscriptionTrialDays = request.SubscriptionTrialDays;
        if (request.StripePriceId != null) ApplySubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.StripePriceId, request.StripePriceId);
        if (request.PayPalPlanId != null) ApplySubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.PayPalPlanId, request.PayPalPlanId);
        if (request.BraintreePlanId != null) ApplySubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.BraintreePlanId, request.BraintreePlanId);

        // Update tax group
        if (request.TaxGroupId.HasValue && request.TaxGroupId.Value != productRoot.TaxGroupId)
        {
            var newTaxGroup = persistToDbContext
                ? await db.TaxGroups.FindAsync([request.TaxGroupId.Value], cancellationToken)
                : await db.TaxGroups.AsNoTracking().FirstOrDefaultAsync(t => t.Id == request.TaxGroupId.Value, cancellationToken);
            if (newTaxGroup == null)
            {
                result.AddErrorMessage("Tax group not found");
                return false;
            }

            productRoot.TaxGroup = newTaxGroup;
            productRoot.TaxGroupId = request.TaxGroupId.Value;
        }

        // Update product type
        if (request.ProductTypeId.HasValue && request.ProductTypeId.Value != productRoot.ProductTypeId)
        {
            var newProductType = persistToDbContext
                ? await db.ProductTypes.FindAsync([request.ProductTypeId.Value], cancellationToken)
                : await db.ProductTypes.AsNoTracking().FirstOrDefaultAsync(pt => pt.Id == request.ProductTypeId.Value, cancellationToken);
            if (newProductType == null)
            {
                result.AddErrorMessage("Product type not found");
                return false;
            }

            productRoot.ProductType = newProductType;
            productRoot.ProductTypeId = request.ProductTypeId.Value;
        }

        // Diff Manual collections in place so existing Featured SortOrder and Automated memberships are preserved
        if (request.CollectionIds != null)
        {
            var desiredIds = request.CollectionIds.Distinct().ToHashSet();
            var manualLinksToRemove = productRoot.ProductRootCollections
                .Where(prc => prc.Collection?.CollectionType == CollectionType.Manual && !desiredIds.Contains(prc.CollectionId))
                .ToList();
            foreach (var link in manualLinksToRemove)
            {
                productRoot.ProductRootCollections.Remove(link);
                if (link.Collection != null)
                {
                    productRoot.Collections.Remove(link.Collection);
                }

                if (persistToDbContext)
                {
                    db.ProductRootCollections.Remove(link);
                }
            }

            var manualToRemove = productRoot.Collections
                .Where(c => c.CollectionType == CollectionType.Manual && !desiredIds.Contains(c.Id))
                .ToList();
            foreach (var collection in manualToRemove)
            {
                productRoot.Collections.Remove(collection);
            }

            var existingIds = productRoot.Collections
                .Select(c => c.Id)
                .Concat(productRoot.ProductRootCollections.Select(prc => prc.CollectionId))
                .ToHashSet();
            var idsToAdd = desiredIds.Where(id => !existingIds.Contains(id)).ToList();
            if (idsToAdd.Count > 0)
            {
                var manualToAddQuery = db.ProductCollections
                    .Where(c => idsToAdd.Contains(c.Id) && c.CollectionType == CollectionType.Manual);
                var manualToAdd = persistToDbContext
                    ? await manualToAddQuery.ToListAsync(cancellationToken)
                    : await manualToAddQuery.AsNoTracking().ToListAsync(cancellationToken);
                if (manualToAdd.Count > 0)
                {
                    var addIds = manualToAdd.Select(c => c.Id).ToList();
                    var existingSorts = await db.ProductRootCollections
                        .AsNoTracking()
                        .Where(prc => addIds.Contains(prc.CollectionId))
                        .Select(prc => new { prc.CollectionId, prc.SortOrder })
                        .ToListAsync(cancellationToken);
                    var nextSortByCol = existingSorts
                        .GroupBy(x => x.CollectionId)
                        .ToDictionary(g => g.Key, g => g.Max(x => x.SortOrder) + 1);

                    foreach (var collection in manualToAdd)
                    {
                        var nextSort = nextSortByCol.GetValueOrDefault(collection.Id, 0);
                        nextSortByCol[collection.Id] = nextSort + 1;
                        var link = _collectionFactory.CreateMembership(collection.Id, productRoot.Id, sortOrder: nextSort, isAutomatic: false);
                        link.Collection = collection;
                        link.ProductRoot = productRoot;
                        productRoot.ProductRootCollections.Add(link);
                        if (!productRoot.Collections.Any(c => c.Id == collection.Id))
                        {
                            productRoot.Collections.Add(collection);
                        }

                        if (persistToDbContext)
                        {
                            db.ProductRootCollections.Add(link);
                        }
                    }
                }
            }
        }

        // Update normalized tags when provided
        if (request.Tags != null)
        {
            await ApplyProductRootTagsAsync(db, productRoot, request.Tags, persistToDbContext, cancellationToken);
        }

        // Update warehouses by diffing in place (avoids EF Core composite PK tracking conflicts)
        if (request.WarehouseIds != null)
        {
            var desiredWarehouseIds = request.WarehouseIds.Distinct().ToList();
            var validWarehouseIds = desiredWarehouseIds.Count > 0
                ? (await db.Warehouses
                    .AsNoTracking()
                    .Where(w => desiredWarehouseIds.Contains(w.Id))
                    .Select(w => w.Id)
                    .ToListAsync(cancellationToken))
                    .ToHashSet()
                : [];

            var validDesiredIds = desiredWarehouseIds
                .Where(validWarehouseIds.Contains)
                .ToList();
            var desiredSet = validDesiredIds.ToHashSet();

            var existingByWarehouseId = productRoot.ProductRootWarehouses
                .ToDictionary(prw => prw.WarehouseId);

            foreach (var existing in productRoot.ProductRootWarehouses.ToList())
            {
                if (allowedWarehouseIds != null && !allowedWarehouseIds.Contains(existing.WarehouseId))
                {
                    continue;
                }

                if (!desiredSet.Contains(existing.WarehouseId))
                {
                    productRoot.ProductRootWarehouses.Remove(existing);
                    if (persistToDbContext)
                    {
                        db.ProductRootWarehouses.Remove(existing);
                    }
                }
            }

            var priority = 1;
            foreach (var warehouseId in validDesiredIds)
            {
                if (existingByWarehouseId.TryGetValue(warehouseId, out var existing))
                {
                    existing.PriorityOrder = priority++;
                }
                else
                {
                    var added = new ProductRootWarehouse
                    {
                        ProductRootId = productRoot.Id,
                        WarehouseId = warehouseId,
                        PriorityOrder = priority++
                    };
                    productRoot.ProductRootWarehouses.Add(added);
                    if (persistToDbContext)
                    {
                        db.ProductRootWarehouses.Add(added);
                    }
                }
            }
        }
        else if (!productRoot.IsDigitalProduct &&
                 productRoot.ProductRootWarehouses.Count == 0 &&
                 runtimeSettings?.IsSimpleMode == true)
        {
            Guid? defaultWarehouseId = runtimeSettings.DefaultWarehouseId;
            if (defaultWarehouseId.HasValue &&
                allowedWarehouseIds != null &&
                !allowedWarehouseIds.Contains(defaultWarehouseId.Value))
            {
                defaultWarehouseId = null;
            }

            if (!defaultWarehouseId.HasValue)
            {
                IQueryable<Warehouses.Models.Warehouse> warehouseQuery = db.Warehouses.AsNoTracking();
                if (allowedWarehouseIds != null)
                {
                    var allowedList = allowedWarehouseIds.ToList();
                    warehouseQuery = warehouseQuery.Where(w => allowedList.Contains(w.Id));
                }

                defaultWarehouseId = await warehouseQuery
                    .OrderBy(w => w.DateCreated)
                    .Select(w => (Guid?)w.Id)
                    .FirstOrDefaultAsync(cancellationToken);
            }

            if (defaultWarehouseId.HasValue)
            {
                var added = new ProductRootWarehouse
                {
                    ProductRootId = productRoot.Id,
                    WarehouseId = defaultWarehouseId.Value,
                    PriorityOrder = 1
                };
                productRoot.ProductRootWarehouses.Add(added);
                if (persistToDbContext)
                {
                    db.ProductRootWarehouses.Add(added);
                }

                foreach (var variant in productRoot.Products)
                {
                    if (!variant.ProductWarehouses.Any(pw => pw.WarehouseId == defaultWarehouseId.Value))
                    {
                        var pw = new ProductWarehouse
                        {
                            ProductId = variant.Id,
                            WarehouseId = defaultWarehouseId.Value,
                            // A variant tracked elsewhere starts empty here, so a sold-out one stays sold out
                            TrackStock = variant.ProductWarehouses.Any(existing => existing.TrackStock)
                        };
                        variant.ProductWarehouses.Add(pw);
                        if (persistToDbContext)
                        {
                            db.ProductWarehouses.Add(pw);
                        }
                    }
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Deletes a product root and all its variants
    /// </summary>
    public async Task<CrudResult<bool>> DeleteProductRoot(Guid productRootId, CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<bool>();
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            result.AddErrorMessage("Product root not found");
            return result;
        }

        ProductRoot? productToDelete;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            productToDelete = await readScope.ExecuteWithContextAsync(LoadDeletableAsync);
            readScope.Complete();
        }

        if (productToDelete == null)
        {
            return result;
        }

        // Publish "Before" notification - handlers can cancel. No transaction is open.
        var deletingNotification = new ProductDeletingNotification(productToDelete);
        if (await notificationPublisher.PublishCancelableAsync(deletingNotification, cancellationToken))
        {
            result.AddErrorMessage(deletingNotification.CancelReason ?? "Product deletion cancelled");
            return result;
        }

        string? productName = null;
        var deleted = false;
        // What goes with a product, such as its reviews, lies next to that of other products in the database. Two deletions,
        // or a deletion and an import of reviews, can therefore lock each other on SQL Server.
        await TransientDatabaseRetry.ExecuteAsync(
            DeleteOnceAsync, logger, "Deleting a product", cancellationToken, retriesSqliteLocks: false);

        if (!deleted || !result.Success)
        {
            return result;
        }

        // Publish "After" notification
        if (result.ResultObject)
        {
            await notificationPublisher.PublishAsync(
                new ProductDeletedNotification(productRootId, productName),
                cancellationToken);
        }

        return result;

        async Task DeleteOnceAsync()
        {
            result = new CrudResult<bool>();
            using var scope = efCoreScopeProvider.CreateScope();
            deleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var productRoot = await LoadDeletableAsync(db);
                if (productRoot == null)
                {
                    return false;
                }

                // Capture name for notification before deletion
                productName = productRoot.RootName;

                // Remove all products (variants)
                foreach (var product in productRoot.Products.ToList())
                {
                    db.Products.Remove(product);
                }

                db.RootProducts.Remove(productRoot);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }

                result.ResultObject = true;
                return true;
            });

            if (deleted && result.Success)
            {
                scope.Complete();
            }
        }

        async Task<ProductRoot?> LoadDeletableAsync(MerchelloDbContext db)
        {
            var productRoot = await db.RootProducts
                .Include(pr => pr.Products)
                .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);
            if (productRoot == null)
            {
                result.AddErrorMessage("Product root not found");
                return null;
            }

            var variantIds = productRoot.Products.Select(p => p.Id).ToList();
            if (variantIds.Count > 0 &&
                await db.Subscriptions.AsNoTracking().AnyAsync(s => variantIds.Contains(s.ProductId), cancellationToken))
            {
                result.AddErrorMessage("Cannot delete this product because one or more variants are linked to existing subscriptions. Archive or hide the product instead.");
                return null;
            }

            return productRoot;
        }
    }

    /// <summary>
    /// Gets a specific variant by product root ID and variant ID
    /// </summary>
    public async Task<Product?> GetVariant(Guid productRootId, Guid variantId, CancellationToken cancellationToken = default)
    {
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            return null;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            return await db.Products
                .AsNoTracking()
                .Include(p => p.ProductWarehouses)
                    .ThenInclude(pw => pw.Warehouse)
                        .ThenInclude(w => w!.ShippingOptions)
                .Include(p => p.ExcludedShippingOptions)
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.ProductRootWarehouses)
                        .ThenInclude(prw => prw.Warehouse)
                .AsSplitQuery()
                .FirstOrDefaultAsync(p => p.ProductRootId == productRootId && p.Id == variantId, cancellationToken);
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Updates a specific variant
    /// </summary>
    public async Task<CrudResult<Product>> UpdateVariant(Guid productRootId, Guid variantId, UpdateVariantDto request, CancellationToken cancellationToken = default)
    {
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            var notFoundResult = new CrudResult<Product>();
            notFoundResult.AddErrorMessage("Variant not found");
            return notFoundResult;
        }

        var allowedWarehouseIds = await GetActiveStoreAllowedWarehouseIdsAsync(cancellationToken);
        if (allowedWarehouseIds != null &&
            request.WarehouseStock is { Count: > 0 } &&
            request.WarehouseStock.Any(ws => !allowedWarehouseIds.Contains(ws.WarehouseId)))
        {
            var forbiddenResult = new CrudResult<Product>();
            forbiddenResult.AddErrorMessage("One or more selected warehouses are not accessible in the current store.");
            return forbiddenResult;
        }

        const int maxRetryAttempts = 3;

        var variantStockLocks = request.WarehouseStock is { Count: > 0 }
            ? InventoryService.GetSortedStockLocks(
                request.WarehouseStock.Select(ws => (variantId, ws.WarehouseId)))
            : [];

        for (var attempt = 1; attempt <= maxRetryAttempts; attempt++)
        {
            var result = new CrudResult<Product>();
            Product? variant = null;
            string? previousVariantUrl = null;
            var shouldCheckDefaultReassignment = false;
            var stockAdjustments = new List<(Guid WarehouseId, int PreviousStock, int NewStock)>();
            var disabledTrackStockWarehouses = new List<Guid>();

            try
            {
                bool saveCompleted;
                var acquiredLocks = 0;
                try
                {
                    foreach (var sem in variantStockLocks)
                    {
                        await sem.WaitAsync(cancellationToken);
                        acquiredLocks++;
                    }

                    using (var scope = efCoreScopeProvider.CreateScope())
                    {
                        saveCompleted = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                        {
                            if (request.CheckBeforeSave != null)
                            {
                                if (request.CostOfGoods.HasValue)
                                {
                                    await BundleCostRollup.LockAsync(db, variantId, [], cancellationToken);
                                }
                                else
                                {
                                    await SqlServerRowLock.AcquireAsync<Product>(db, variantId, cancellationToken);
                                }
                            }

                            variant = await db.Products
                                .FirstOrDefaultAsync(p => p.ProductRootId == productRootId && p.Id == variantId, cancellationToken);

                    if (variant == null)
                    {
                        result.AddErrorMessage("Variant not found");
                        return false;
                    }

                    if (request.CheckBeforeSave?.Invoke(variant) is { } variantProblem)
                    {
                        result.AddErrorMessage(variantProblem);
                        return false;
                    }

                    // Validate SKU uniqueness if a non-blank SKU is being updated
                    string? normalizedSku = null;
                    if (request.Sku != null)
                    {
                        normalizedSku = request.Sku.Trim();
                        if (!string.IsNullOrEmpty(normalizedSku) &&
                            !string.Equals(normalizedSku, variant.Sku, StringComparison.Ordinal))
                        {
                            var skuExists = await db.Products.AnyAsync(
                                p => p.Sku == normalizedSku && p.Id != variantId,
                                cancellationToken);
                            if (skuExists)
                            {
                                result.AddErrorMessage($"SKU '{normalizedSku}' already exists");
                                return false;
                            }
                        }
                    }

                    // Validate warehouse stock levels before applying updates
                    if (request.WarehouseStock != null)
                    {
                        foreach (var stockRequest in request.WarehouseStock)
                        {
                            if (stockRequest.Stock < 0)
                            {
                                result.AddErrorMessage("Stock cannot be negative");
                                return false;
                            }

                            if (stockRequest.BackorderLimit is < 0)
                            {
                                result.AddErrorMessage("Backorder limit cannot be negative");
                                return false;
                            }
                        }
                    }

                    var isCostChanged = request.CostOfGoods.HasValue && request.CostOfGoods.Value != variant.CostOfGoods;
                    if (isCostChanged && request.CheckBeforeSave == null)
                    {
                        await BundleCostRollup.LockAsync(db, variantId, [], cancellationToken);
                    }

                    var oldAvailableForPurchase = variant.AvailableForPurchase;
                    var oldCanPurchase = variant.CanPurchase;
                    previousVariantUrl = variant.Url;

                    // Update properties if provided
                    if (request.Name != null) variant.Name = request.Name;
                    if (request.Sku != null) variant.Sku = string.IsNullOrEmpty(normalizedSku) ? null : normalizedSku;
                    if (request.Gtin != null) variant.Gtin = request.Gtin;
                    if (request.SupplierSku != null) variant.SupplierSku = request.SupplierSku;
                    if (request.Price.HasValue) variant.Price = request.Price.Value;
                    if (request.CostOfGoods.HasValue) variant.CostOfGoods = request.CostOfGoods.Value;
                    if (request.OnSale.HasValue) variant.OnSale = request.OnSale.Value;
                    if (request.ClearPreviousPrice)
                    {
                        variant.PreviousPrice = null;
                    }
                    else if (request.PreviousPrice.HasValue)
                    {
                        variant.PreviousPrice = request.PreviousPrice.Value;
                    }
                    if (request.ClearSaleStartUtc)
                    {
                        variant.SaleStartUtc = null;
                    }
                    else if (request.SaleStartUtc.HasValue)
                    {
                        variant.SaleStartUtc = request.SaleStartUtc.Value.Kind == DateTimeKind.Local
                            ? request.SaleStartUtc.Value.ToUniversalTime()
                            : DateTime.SpecifyKind(request.SaleStartUtc.Value, DateTimeKind.Utc);
                    }
                    if (request.ClearSaleEndUtc)
                    {
                        variant.SaleEndUtc = null;
                    }
                    else if (request.SaleEndUtc.HasValue)
                    {
                        variant.SaleEndUtc = request.SaleEndUtc.Value.Kind == DateTimeKind.Local
                            ? request.SaleEndUtc.Value.ToUniversalTime()
                            : DateTime.SpecifyKind(request.SaleEndUtc.Value, DateTimeKind.Utc);
                    }

                    if (!variant.OnSale && !request.SaleStartUtc.HasValue && !request.SaleEndUtc.HasValue)
                    {
                        // Turning OnSale off clears stale schedule bounds so a future re-toggle does not resurrect an expired window
                        variant.SaleStartUtc = null;
                        variant.SaleEndUtc = null;
                    }

                    if (variant.SaleStartUtc.HasValue && variant.SaleEndUtc.HasValue &&
                        variant.SaleEndUtc.Value <= variant.SaleStartUtc.Value)
                    {
                        result.AddErrorMessage("Sale end date must be after sale start date.");
                        return false;
                    }

                    if (variant.OnSale &&
                        (variant.SaleStartUtc.HasValue || variant.SaleEndUtc.HasValue) &&
                        (!variant.PreviousPrice.HasValue || variant.PreviousPrice.Value <= variant.Price))
                    {
                        result.AddErrorMessage("Scheduled sales require a regular (previous) price higher than the sale price.");
                        return false;
                    }
                    if (request.AvailableForPurchase.HasValue) variant.AvailableForPurchase = request.AvailableForPurchase.Value;
                    if (request.CanPurchase.HasValue) variant.CanPurchase = request.CanPurchase.Value;
                    if (request.IsPreOrder.HasValue) variant.IsPreOrder = request.IsPreOrder.Value;
                    if (request.ClearExpectedReleaseDateUtc)
                    {
                        variant.ExpectedReleaseDateUtc = null;
                    }
                    else if (request.ExpectedReleaseDateUtc.HasValue)
                    {
                        variant.ExpectedReleaseDateUtc = DateTime.SpecifyKind(request.ExpectedReleaseDateUtc.Value, DateTimeKind.Utc);
                    }
                    if (request.ExcludeRootProductImages.HasValue) variant.ExcludeRootProductImages = request.ExcludeRootProductImages.Value;
                    if (request.Url != null) variant.Url = request.Url;
                    if (request.Images != null) variant.Images = request.Images.Select(g => g.ToString()).ToList();

                    if (variant.AvailableForPurchase != oldAvailableForPurchase || variant.CanPurchase != oldCanPurchase)
                    {
                        shouldCheckDefaultReassignment = true;
                    }

                    // HS Code
                    if (request.HsCode != null) variant.HsCode = request.HsCode;

                    // Package configurations (overrides root if provided)
                    if (request.PackageConfigurations != null)
                    {
                        variant.PackageConfigurations = request.PackageConfigurations
                            .Select(p => new ProductPackage
                            {
                                Weight = p.Weight,
                                LengthCm = p.LengthCm,
                                WidthCm = p.WidthCm,
                                HeightCm = p.HeightCm
                            }).ToList();
                    }

                    // Shopping Feed
                    if (request.ShoppingFeedTitle != null) variant.ShoppingFeedTitle = request.ShoppingFeedTitle;
                    if (request.ShoppingFeedDescription != null) variant.ShoppingFeedDescription = request.ShoppingFeedDescription;
                    if (request.ShoppingFeedColour != null) variant.ShoppingFeedColour = request.ShoppingFeedColour;
                    if (request.ShoppingFeedMaterial != null) variant.ShoppingFeedMaterial = request.ShoppingFeedMaterial;
                    if (request.ShoppingFeedSize != null) variant.ShoppingFeedSize = request.ShoppingFeedSize;
                    if (request.ShoppingFeedBrand != null)
                    {
                        var trimmedBrand = request.ShoppingFeedBrand.Trim();
                        variant.ShoppingFeedBrand = string.IsNullOrWhiteSpace(trimmedBrand) ? null : trimmedBrand;
                    }
                    if (request.ShoppingFeedCondition != null)
                    {
                        var trimmedCondition = request.ShoppingFeedCondition.Trim();
                        variant.ShoppingFeedCondition = string.IsNullOrWhiteSpace(trimmedCondition)
                            ? null
                            : NormalizeShoppingFeedCondition(trimmedCondition);
                    }
                    if (request.ShoppingFeedWidth != null) variant.ShoppingFeedWidth = request.ShoppingFeedWidth;
                    if (request.ShoppingFeedHeight != null) variant.ShoppingFeedHeight = request.ShoppingFeedHeight;
                    if (request.RemoveFromFeed.HasValue) variant.RemoveFromFeed = request.RemoveFromFeed.Value;

                    // Batch warehouse stock updates (deduplicating repeated WarehouseIds by taking the latest entry)
                    if (request.WarehouseStock is { Count: > 0 })
                    {
                        var deduplicatedStocks = request.WarehouseStock
                            .GroupBy(ws => ws.WarehouseId)
                            .Select(g => g.Last())
                            .ToList();

                        var requestedWarehouseIds = deduplicatedStocks.Select(ws => ws.WarehouseId).ToList();
                        var existingStocks = await db.ProductWarehouses
                            .Where(pw => pw.ProductId == variantId && requestedWarehouseIds.Contains(pw.WarehouseId))
                            .ToDictionaryAsync(pw => pw.WarehouseId, cancellationToken);

                        // Refuse a stock figure typed against an out-of-date page. A figure that already matches is
                        // accepted, so a repeated request succeeds.
                        foreach (var stockRequest in deduplicatedStocks)
                        {
                            var liveStock = existingStocks.GetValueOrDefault(stockRequest.WarehouseId)?.Stock ?? 0;
                            if (stockRequest.Stock.HasValue &&
                                stockRequest.ExpectedStock.HasValue &&
                                liveStock != stockRequest.ExpectedStock.Value &&
                                liveStock != stockRequest.Stock.Value)
                            {
                                var warehouseName = await db.Warehouses
                                    .Where(w => w.Id == stockRequest.WarehouseId)
                                    .Select(w => w.Name)
                                    .FirstOrDefaultAsync(cancellationToken);
                                result.Messages.Add(new StockConflictMessage
                                {
                                    ResultMessageType = ResultMessageType.Error,
                                    Message = $"Stock at {warehouseName ?? "the warehouse"} changed from {stockRequest.ExpectedStock} to {liveStock} while you were editing, so {stockRequest.Stock} was not saved. Check the figure and save again.",
                                    Conflict = new StockConflictDto
                                    {
                                        VariantId = variantId,
                                        WarehouseId = stockRequest.WarehouseId,
                                        ExpectedStock = stockRequest.ExpectedStock.Value,
                                        LiveStock = liveStock
                                    }
                                });
                            }
                        }

                        if (!result.Success)
                        {
                            return false;
                        }

                        foreach (var stockRequest in deduplicatedStocks)
                        {
                            if (existingStocks.TryGetValue(stockRequest.WarehouseId, out var existingStock))
                            {
                                var previousStock = existingStock.Stock;
                                var previousTrackStock = existingStock.TrackStock;
                                existingStock.Stock = stockRequest.Stock ?? existingStock.Stock;
                                existingStock.TrackStock = stockRequest.TrackStock ?? existingStock.TrackStock;
                                if (stockRequest.HasReorderPoint)
                                {
                                    existingStock.ReorderPoint = stockRequest.ReorderPoint;
                                }
                                if (stockRequest.HasReorderQuantity)
                                {
                                    existingStock.ReorderQuantity = stockRequest.ReorderQuantity;
                                }
                                if (previousTrackStock && !existingStock.TrackStock)
                                {
                                    disabledTrackStockWarehouses.Add(stockRequest.WarehouseId);
                                }
                                if (stockRequest.AllowBackorder.HasValue)
                                {
                                    existingStock.AllowBackorder = stockRequest.AllowBackorder.Value;
                                }
                                if (stockRequest.ClearBackorderLimit)
                                {
                                    existingStock.BackorderLimit = null;
                                }
                                else if (stockRequest.BackorderLimit.HasValue)
                                {
                                    existingStock.BackorderLimit = stockRequest.BackorderLimit.Value;
                                }

                                if (existingStock.TrackStock && previousStock != existingStock.Stock)
                                {
                                    stockAdjustments.Add((stockRequest.WarehouseId, previousStock, existingStock.Stock));
                                    db.InventoryMovements.Add(_movementFactory.Create(
                                        variantId,
                                        stockRequest.WarehouseId,
                                        InventoryMovementType.ManualSet,
                                        stockBefore: previousStock,
                                        stockAfter: existingStock.Stock,
                                        reservedBefore: existingStock.ReservedStock,
                                        reservedAfter: existingStock.ReservedStock,
                                        reason: "Variant stock updated",
                                        referenceType: "VariantUpdate"));
                                }
                            }
                            else
                            {
                                var newStock = stockRequest.Stock ?? 0;
                                var newTrackStock = stockRequest.TrackStock ?? true;
                                db.ProductWarehouses.Add(new ProductWarehouse
                                {
                                    ProductId = variantId,
                                    WarehouseId = stockRequest.WarehouseId,
                                    Stock = newStock,
                                    ReorderPoint = stockRequest.ReorderPoint,
                                    ReorderQuantity = stockRequest.ReorderQuantity,
                                    TrackStock = newTrackStock,
                                    AllowBackorder = stockRequest.AllowBackorder ?? false,
                                    BackorderLimit = stockRequest.ClearBackorderLimit ? null : stockRequest.BackorderLimit
                                });

                                if (newTrackStock && newStock > 0)
                                {
                                    stockAdjustments.Add((stockRequest.WarehouseId, 0, newStock));
                                    db.InventoryMovements.Add(_movementFactory.Create(
                                        variantId,
                                        stockRequest.WarehouseId,
                                        InventoryMovementType.ManualSet,
                                        stockBefore: 0,
                                        stockAfter: newStock,
                                        reservedBefore: 0,
                                        reservedAfter: 0,
                                        reason: "Variant stock initialized",
                                        referenceType: "VariantUpdate"));
                                }
                            }
                        }

                        shouldCheckDefaultReassignment = true;
                    }

                    variant.DateUpdated = DateTime.UtcNow;

                    await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                    if (isCostChanged && result.Success)
                    {
                        await BundleCostRollup.RefreshAsync(db, variantId, cancellationToken);
                    }

                    return result.Success;
                    });

                    if (saveCompleted && result.Success)
                    {
                        scope.Complete();
                    }
                    }
                }
                finally
                {
                    for (var i = acquiredLocks - 1; i >= 0; i--)
                    {
                        variantStockLocks[i].Release();
                    }
                }

                if (!saveCompleted || !result.Success)
                {
                    return result;
                }

                var disabledTrackStockSet = disabledTrackStockWarehouses.ToHashSet();
                var notifiedWarehouses = new HashSet<Guid>();
                foreach (var adj in stockAdjustments)
                {
                    notifiedWarehouses.Add(adj.WarehouseId);
                    await AfterStockSavedAsync(() => notificationPublisher.PublishAsync(
                        new StockAdjustedNotification(
                            variantId,
                            adj.WarehouseId,
                            adj.PreviousStock,
                            adj.NewStock,
                            "Variant stock updated")
                        {
                            TrackStockDisabled = disabledTrackStockSet.Contains(adj.WarehouseId)
                        },
                        CancellationToken.None));
                }

                foreach (var whId in disabledTrackStockSet)
                {
                    if (!notifiedWarehouses.Add(whId))
                    {
                        continue;
                    }

                    await AfterStockSavedAsync(() => notificationPublisher.PublishAsync(
                        new StockAdjustedNotification(
                            variantId,
                            whId,
                            0,
                            0,
                            "Stock tracking disabled")
                        {
                            TrackStockDisabled = true
                        },
                        CancellationToken.None));
                }

                if (shouldCheckDefaultReassignment)
                {
                    await AfterStockSavedAsync(() => EnsureDefaultVariantIsAvailableAsync(productRootId, CancellationToken.None));
                }

                Dictionary<string, object>? notificationState = null;
                if (!string.IsNullOrWhiteSpace(previousVariantUrl) &&
                    !string.IsNullOrWhiteSpace(variant?.Url) &&
                    !string.Equals(previousVariantUrl, variant.Url, StringComparison.OrdinalIgnoreCase))
                {
                    notificationState = new Dictionary<string, object>
                    {
                        [Constants.NotificationStateKeys.ChangedVariantId] = variantId,
                        [Constants.NotificationStateKeys.PreviousVariantUrl] = previousVariantUrl,
                        [Constants.NotificationStateKeys.CurrentVariantUrl] = variant.Url
                    };
                }

                await PublishProductSavedNotificationByIdAsync(productRootId, cancellationToken, notificationState);

                result.ResultObject = variant;
                return result;
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < maxRetryAttempts)
            {
                logger.LogWarning(
                    ex,
                    "Concurrency conflict while updating variant {VariantId} for product {ProductRootId}. Attempt {Attempt}/{MaxAttempts}. Retrying.",
                    variantId,
                    productRootId,
                    attempt,
                    maxRetryAttempts);

                await Task.Delay(10 * attempt, cancellationToken);
            }
            catch (DbUpdateConcurrencyException ex)
            {
                logger.LogError(
                    ex,
                    "Concurrency conflict persisted while updating variant {VariantId} for product {ProductRootId} after {MaxAttempts} attempts.",
                    variantId,
                    productRootId,
                    maxRetryAttempts);

                result.Messages.Clear();
                result.AddErrorMessage("Variant update failed due to concurrent stock updates. Please try again.");
                return result;
            }
            catch (Exception ex) when (TransientDatabaseRetry.IsSqlServerDeadlock(ex) && attempt < maxRetryAttempts)
            {
                logger.LogWarning(
                    ex,
                    "Deadlock while updating variant {VariantId} for product {ProductRootId}. Attempt {Attempt}/{MaxAttempts}. Retrying.",
                    variantId,
                    productRootId,
                    attempt,
                    maxRetryAttempts);

                await Task.Delay(Random.Shared.Next(20, 100) * attempt, cancellationToken);
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex) && attempt < maxRetryAttempts)
            {
                var delay = GetSqliteLockRetryDelay(attempt);
                logger.LogWarning(
                    ex,
                    "Transient SQLite lock while updating variant {VariantId} for product {ProductRootId}. Attempt {Attempt}/{MaxAttempts}. Retrying in {DelayMs}ms.",
                    variantId,
                    productRootId,
                    attempt,
                    maxRetryAttempts,
                    (int)delay.TotalMilliseconds);

                await Task.Delay(delay, cancellationToken);
            }
            catch (Exception ex) when (IsTransientSqliteLockException(ex))
            {
                logger.LogError(
                    ex,
                    "SQLite lock persisted while updating variant {VariantId} for product {ProductRootId} after {MaxAttempts} attempts.",
                    variantId,
                    productRootId,
                    maxRetryAttempts);

                result.Messages.Clear();
                result.AddErrorMessage("The database is busy. Please try saving the variants again.");
                return result;
            }
        }

        var fallbackResult = new CrudResult<Product>();
        fallbackResult.AddErrorMessage("The database is busy. Please try saving the variants again.");
        return fallbackResult;
    }

    private static bool IsTransientSqliteLockException(Exception exception)
    {
        if (exception is DbUpdateException dbUpdateException &&
            dbUpdateException.InnerException is SqliteException dbUpdateSqliteException)
        {
            return dbUpdateSqliteException.SqliteErrorCode is 5 or 6 ||
                   dbUpdateSqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   dbUpdateSqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        if (exception is SqliteException sqliteException)
        {
            return sqliteException.SqliteErrorCode is 5 or 6 ||
                   sqliteException.Message.Contains("database is locked", StringComparison.OrdinalIgnoreCase) ||
                   sqliteException.Message.Contains("database table is locked", StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    private static TimeSpan GetSqliteLockRetryDelay(int attempt)
    {
        var baseDelayMs = 100 * (1 << Math.Clamp(attempt, 0, 5));
        var jitterMs = Random.Shared.Next(25, 100);
        return TimeSpan.FromMilliseconds(baseDelayMs + jitterMs);
    }

    /// <summary>
    /// Saves product options (creates new, updates existing, deletes removed)
    /// </summary>
    public Task<CrudResult<List<ProductOption>>> SaveProductOptions(Guid productRootId, List<SaveProductOptionDto> options, CancellationToken cancellationToken = default) =>
        SaveProductOptions(new SaveProductOptionsParameters { ProductRootId = productRootId, Options = options }, cancellationToken);

    /// <inheritdoc />
    public async Task<CrudResult<List<ProductOption>>> SaveProductOptions(SaveProductOptionsParameters parameters, CancellationToken cancellationToken = default)
    {
        var (productRootId, options) = (parameters.ProductRootId, parameters.Options);
        var result = new CrudResult<List<ProductOption>>();
        if (!await IsProductRootAllowedInActiveStoreAsync(productRootId, cancellationToken))
        {
            result.AddErrorMessage("Product root not found");
            return result;
        }

        List<ProductOption> savedOptions = [];
        VariantChangeDescriptor changeDescriptor = new();
        bool committed;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            committed = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var productRoot = await db.RootProducts
                    .AsSplitQuery()
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken);

            if (productRoot == null)
            {
                result.AddErrorMessage("Product root not found");
                return false;
            }

            if (productRoot.IsDigitalProduct && options.Any(o => o.IsVariant))
            {
                result.AddErrorMessage("Digital products cannot have variant options. Use add-on options (IsVariant = false) instead.");
                return false;
            }

            // Validate option and value names, aliases, and hex colors (defense-in-depth)
            foreach (var opt in options)
            {
                if (string.IsNullOrWhiteSpace(opt.Name))
                {
                    result.AddErrorMessage("Option name cannot be empty");
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(opt.Alias) && !ProductInputValidation.IsValidOptionAlias(opt.Alias))
                {
                    result.AddErrorMessage($"Option alias \"{opt.Alias}\" must contain only letters, numbers, hyphens, and underscores (1-100 characters).");
                    return false;
                }

                foreach (var val in opt.Values)
                {
                    if (string.IsNullOrWhiteSpace(val.Name))
                    {
                        result.AddErrorMessage($"Option value name cannot be empty (option: \"{opt.Name}\")");
                        return false;
                    }

                    if (!ProductInputValidation.TryNormalizeCssHexColor(val.HexValue, out _))
                    {
                        result.AddErrorMessage($"Option value hex colour \"{val.HexValue}\" must be a valid CSS hex colour (e.g. #fff or #ff0000).");
                        return false;
                    }
                }
            }

            // Capture original variant structure BEFORE modifications
            // This is used to determine if variants need to be regenerated
            var optionsBefore = VariantOptionSnapshot.Of(productRoot);

            // Get existing option IDs from request
            var requestOptionIds = options.Where(o => o.Id.HasValue).Select(o => o.Id!.Value).ToHashSet();

            // Delete options that are no longer in the request
            var optionsToRemove = productRoot.ProductOptions.Where(o => !requestOptionIds.Contains(o.Id)).ToList();
            foreach (var option in optionsToRemove)
            {
                productRoot.ProductOptions.Remove(option);
            }

            // Update or create options
            foreach (var optionRequest in options)
            {
                ProductOption option;

                if (optionRequest.Id.HasValue)
                {
                    // Update existing option
                    option = productRoot.ProductOptions.FirstOrDefault(o => o.Id == optionRequest.Id.Value)!;
                    if (option == null)
                    {
                        result.AddWarningMessage($"Option with ID {optionRequest.Id} not found, creating new");
                        option = productOptionFactory.CreateEmpty();
                        productRoot.ProductOptions.Add(option);
                    }
                }
                else
                {
                    // Create new option
                    option = productOptionFactory.CreateEmpty();
                    productRoot.ProductOptions.Add(option);
                }

                option.Name = optionRequest.Name;
                option.Alias = string.IsNullOrWhiteSpace(optionRequest.Alias) ? null : optionRequest.Alias.Trim();
                option.SortOrder = optionRequest.SortOrder;
                option.OptionTypeAlias = optionRequest.OptionTypeAlias;
                option.OptionUiAlias = optionRequest.OptionUiAlias;
                option.IsVariant = optionRequest.IsVariant;
                option.IsMultiSelect = optionRequest.IsVariant ? false : optionRequest.IsMultiSelect;
                option.IsRequired = optionRequest.IsVariant ? false : optionRequest.IsRequired;
                option.InputType = optionRequest.IsVariant ? OptionInputType.Select : optionRequest.InputType;
                option.MaxLength = optionRequest.IsVariant ? null : optionRequest.MaxLength;
                option.ValidationRegex = optionRequest.IsVariant ? null : optionRequest.ValidationRegex;
                option.AllowedFileExtensions = optionRequest.IsVariant ? null : optionRequest.AllowedFileExtensions;
                option.MaxFileSizeBytes = optionRequest.IsVariant ? null : optionRequest.MaxFileSizeBytes;

                // Handle values
                var requestValueIds = optionRequest.Values.Where(v => v.Id.HasValue).Select(v => v.Id!.Value).ToHashSet();
                var valuesToRemove = option.ProductOptionValues.Where(v => !requestValueIds.Contains(v.Id)).ToList();
                foreach (var value in valuesToRemove)
                {
                    option.ProductOptionValues.Remove(value);
                }

                foreach (var valueRequest in optionRequest.Values)
                {
                    ProductOptionValue value;

                    if (valueRequest.Id.HasValue)
                    {
                        value = option.ProductOptionValues.FirstOrDefault(v => v.Id == valueRequest.Id.Value)!;
                        if (value == null)
                        {
                            value = productOptionFactory.CreateEmptyValue();
                            option.ProductOptionValues.Add(value);
                        }
                    }
                    else
                    {
                        value = productOptionFactory.CreateEmptyValue();
                        option.ProductOptionValues.Add(value);
                    }

                    value.Name = valueRequest.Name;
                    value.FullName = valueRequest.FullName ?? $"{option.Name}: {valueRequest.Name}";
                    value.SortOrder = valueRequest.SortOrder;
                    value.HexValue = ProductInputValidation.NormalizeCssHexColor(valueRequest.HexValue);
                    value.MediaKey = valueRequest.MediaKey;
                    value.PriceAdjustment = valueRequest.PriceAdjustment;
                    value.CostAdjustment = valueRequest.CostAdjustment;
                    value.SkuSuffix = valueRequest.SkuSuffix;
                    value.WeightKg = valueRequest.WeightKg;
                }

                savedOptions.Add(option);
            }

            // Explicitly mark ProductOptions as modified to ensure EF Core saves the JSON column
            // In-place modifications to complex JSON properties may not always be detected automatically
            db.Entry(productRoot).Property(p => p.ProductOptions).IsModified = true;

            // Validate that no variant option has zero values
            var emptyVariantOption = productRoot.ProductOptions.FirstOrDefault(o => o.IsVariant && o.ProductOptionValues.Count == 0);
            if (emptyVariantOption != null)
            {
                result.AddErrorMessage($"Variant option \"{emptyVariantOption.Name}\" must have at least one value");
                return false;
            }

            // Prevent Cartesian explosion DoS before persisting options or generating variants
            if (!TryComputeVariantCombinationCount(productRoot.ProductOptions, out _))
            {
                result.AddErrorMessage($"Variant option combinations exceed the maximum allowed limit of {MaxVariantsPerProduct} variants per product.");
                return false;
            }

            optionsBefore.RenameVariants(productRoot);

            // Classify variant structure changes to determine update strategy
            var newVariantOptions = productRoot.ProductOptions
                .Where(o => o.IsVariant)
                .Select(o => new { o.Id, ValueIds = o.ProductOptionValues.Select(v => v.Id).ToHashSet() })
                .ToDictionary(o => o.Id, o => o.ValueIds);

            changeDescriptor = ClassifyVariantChanges(optionsBefore.ValueIdsByOption, newVariantOptions);

            // Sync variants inside the SAME EFCoreScope transaction BEFORE saving options so any
            // validation/SKU conflict aborts with zero partial writes persisted.
            if (changeDescriptor.HasChanges)
            {
                var variantSyncResult = new CrudResult<List<Product>>();
                bool syncOk;
                if (changeDescriptor.RequiresFullRegeneration)
                {
                    logger.LogDebug("SaveProductOptions: Variant options were added or removed for product {ProductRootId}, matching its variants",
                        productRootId);

                    syncOk = await RegenerateVariantsInContextAsync(
                        db,
                        productRoot,
                        optionsBefore,
                        FindAssignedValues(parameters.VariantAssignments, savedOptions),
                        parameters.RemovableVariantIds,
                        variantSyncResult,
                        cancellationToken);
                }
                else
                {
                    logger.LogDebug(
                        "SaveProductOptions: Surgically updating variants for product {ProductRootId} (removed: {RemovedCount} values, added: {AddedCount} values)",
                        productRootId, changeDescriptor.RemovedValueIds.Count, changeDescriptor.AddedValueIds.Count);

                    syncOk = await UpdateVariantsSurgicallyInContextAsync(
                        db,
                        productRoot,
                        changeDescriptor,
                        variantSyncResult,
                        cancellationToken);
                }

                if (!syncOk || !variantSyncResult.Success)
                {
                    var errorMessages = variantSyncResult.Messages
                        .Where(m => m.ResultMessageType == ResultMessageType.Error)
                        .Select(m => m.Message)
                        .ToList();
                    if (errorMessages.Count == 0)
                    {
                        errorMessages = variantSyncResult.Messages.Select(m => m.Message).ToList();
                    }

                    foreach (var message in errorMessages)
                    {
                        if (!string.IsNullOrWhiteSpace(message))
                        {
                            result.AddErrorMessage(message);
                        }
                    }

                    if (result.Success)
                    {
                        result.AddErrorMessage("Failed to synchronize variants for the updated product options.");
                    }

                    return false;
                }
            }
            else
            {
                logger.LogDebug("SaveProductOptions: Saved {OptionCount} options for product {ProductRootId}, no variant changes needed",
                    options.Count, productRootId);
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                if (!result.Success)
                {
                    return false;
                }
            }

            return result.Success;
            });

            if (committed && result.Success)
            {
                scope.Complete();
            }
        }

        if (!committed || !result.Success)
        {
            return result;
        }

        result.ResultObject = savedOptions;

        await PublishProductSavedNotificationByIdAsync(productRootId, cancellationToken);

        return result;
    }

    /// <summary>
    /// Turns value names into IDs. New values only have one now. A combination that does not exist is left out.
    /// </summary>
    private static List<(HashSet<Guid> ValueIds, Guid? VariantId)> FindAssignedValues(
        IReadOnlyList<ProductVariantAssignment> assignments, List<ProductOption> savedOptions)
    {
        var variantOptions = savedOptions.Where(o => o.IsVariant).ToList();
        return assignments
            .Select(a => (ValueIds: VariantCombinationPlanner.FindValueIds(variantOptions, a.ValueNames), a.VariantId))
            .Where(a => a.ValueIds != null)
            .Select(a => (a.ValueIds!, a.VariantId))
            .ToList();
    }

    private record VariantChangeDescriptor
    {
        public bool RequiresFullRegeneration { get; init; }
        public HashSet<Guid> RemovedValueIds { get; init; } = [];
        public HashSet<Guid> AddedValueIds { get; init; } = [];
        public bool HasChanges => RequiresFullRegeneration || RemovedValueIds.Count > 0 || AddedValueIds.Count > 0;
    }

    /// <summary>
    /// Classifies variant structure changes to determine whether full regeneration or surgical update is needed.
    /// </summary>
    private static VariantChangeDescriptor ClassifyVariantChanges(
        Dictionary<Guid, HashSet<Guid>> originalVariantOptions,
        Dictionary<Guid, HashSet<Guid>> newVariantOptions)
    {
        // If variant option keys differ (option added/removed/isVariant changed), require full regeneration
        if (originalVariantOptions.Count != newVariantOptions.Count)
            return new VariantChangeDescriptor { RequiresFullRegeneration = true };

        // Check if the same set of option IDs exist in both
        if (!originalVariantOptions.Keys.ToHashSet().SetEquals(newVariantOptions.Keys))
            return new VariantChangeDescriptor { RequiresFullRegeneration = true };

        // Same options exist — compute per-option value diffs
        HashSet<Guid> removedValueIds = [];
        HashSet<Guid> addedValueIds = [];

        foreach (var (optionId, newValueIds) in newVariantOptions)
        {
            var originalValueIds = originalVariantOptions[optionId];
            foreach (var id in originalValueIds.Except(newValueIds))
                removedValueIds.Add(id);
            foreach (var id in newValueIds.Except(originalValueIds))
                addedValueIds.Add(id);
        }

        return new VariantChangeDescriptor
        {
            RequiresFullRegeneration = false,
            RemovedValueIds = removedValueIds,
            AddedValueIds = addedValueIds
        };
    }

    private static bool TryComputeVariantCombinationCount(IEnumerable<ProductOption> options, out int totalCount)
    {
        totalCount = 0;
        var variantOptions = options.Where(o => o.IsVariant).ToList();
        if (variantOptions.Count == 0)
        {
            return true;
        }

        long product = 1;
        foreach (var option in variantOptions)
        {
            var count = option.ProductOptionValues.Count;
            if (count <= 0)
            {
                totalCount = 0;
                return true;
            }

            if (product > MaxVariantsPerProduct / count)
            {
                return false;
            }

            product *= count;
        }

        if (product > MaxVariantsPerProduct)
        {
            return false;
        }

        totalCount = (int)product;
        return true;
    }

    /// <summary>
    /// Surgically updates variants when option values are added or removed (without full regeneration)
    /// inside an existing <see cref="MerchelloDbContext"/> transaction.
    /// </summary>
    private async Task<bool> UpdateVariantsSurgicallyInContextAsync(
        MerchelloDbContext db,
        ProductRoot productRoot,
        VariantChangeDescriptor changeDescriptor,
        CrudResult<List<Product>> result,
        CancellationToken cancellationToken = default)
    {
        // Capture template pricing/stock BEFORE removal (in case all variants are deleted)
        var template = productRoot.Products.FirstOrDefault(p => p.Default) ?? productRoot.Products.FirstOrDefault();
        var templatePrice = template?.Price ?? 0;
        var templateCost = template?.CostOfGoods ?? 0;
        var templateStockSettings = template?.ProductWarehouses?.ToList() ?? [];

        // Step 1: Identify and remove variants in memory that contain any removed option value
        HashSet<Guid> removedVariantIds = [];
        if (changeDescriptor.RemovedValueIds.Count > 0)
        {
            removedVariantIds = RemoveVariantsForDeletedValues(db, productRoot, changeDescriptor.RemovedValueIds);
            logger.LogDebug(
                "UpdateVariantsSurgically: Marked {RemovedCount} variants containing deleted option values for removal on product {ProductRootId}",
                removedVariantIds.Count, productRoot.Id);
        }

        // Step 2: Validate and stage variants for newly added option values BEFORE any SaveChangesAsync
        if (changeDescriptor.AddedValueIds.Count > 0)
        {
            var addedCount = await CreateVariantsForAddedValues(
                db,
                productRoot,
                templatePrice,
                templateCost,
                templateStockSettings,
                removedVariantIds,
                cancellationToken);
            if (addedCount < 0)
            {
                result.AddErrorMessage("Failed to create new variants due to SKU conflicts");
                return false;
            }

            logger.LogDebug(
                "UpdateVariantsSurgically: Created {AddedCount} new variants for added option values for product {ProductRootId}",
                addedCount, productRoot.Id);
        }

        // Ensure at least one variant is the default
        var products = productRoot.Products.ToList();
        if (products.Count > 0 && !products.Any(p => p.Default))
        {
            products.First().Default = true;
        }

        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
        if (!result.Success)
        {
            return false;
        }

        var updatedVariants = await db.Products
            .Where(p => p.ProductRootId == productRoot.Id)
            .ToListAsync(cancellationToken);

        result.ResultObject = updatedVariants;
        logger.LogDebug(
            "UpdateVariantsSurgically: Product {ProductRootId} now has {VariantCount} variants",
            productRoot.Id, updatedVariants.Count);
        return true;
    }

    /// <summary>
    /// Removes variants whose VariantOptionsKey contains any of the removed value IDs.
    /// Returns the IDs of variants removed.
    /// </summary>
    private static HashSet<Guid> RemoveVariantsForDeletedValues(
        MerchelloDbContext db,
        ProductRoot productRoot,
        HashSet<Guid> removedValueIds)
    {
        HashSet<Guid> removedIds = [];
        foreach (var product in productRoot.Products.ToList())
        {
            if (string.IsNullOrEmpty(product.VariantOptionsKey)) continue;

            var variantValueIds = product.VariantOptionsKey
                .Split(',')
                .Select(id => Guid.TryParse(id.Trim(), out var guid) ? guid : Guid.Empty)
                .Where(g => g != Guid.Empty)
                .ToHashSet();

            if (variantValueIds.Overlaps(removedValueIds))
            {
                // Remove from navigation collection (triggers cascade delete via EF relationship fixup)
                // This also ensures productRoot.Products is up-to-date for subsequent operations
                productRoot.Products.Remove(product);
                db.Products.Remove(product);
                removedIds.Add(product.Id);
            }
        }

        return removedIds;
    }

    /// <summary>
    /// Creates new variants for combinations that don't already exist.
    /// Used when option values are added to existing variant options.
    /// Returns the number of variants created, or -1 if SKU conflicts prevent creation.
    /// </summary>
    private async Task<int> CreateVariantsForAddedValues(
        MerchelloDbContext db,
        ProductRoot productRoot,
        decimal defaultPrice,
        decimal defaultCost,
        List<ProductWarehouse> templateStockSettings,
        HashSet<Guid> removedVariantIds,
        CancellationToken cancellationToken)
    {
        if (!TryComputeVariantCombinationCount(productRoot.ProductOptions, out _))
        {
            return -1;
        }

        // Compute full Cartesian product of current variant option values
        var allCombinations = productRoot.ProductOptions
            .Where(o => o.IsVariant)
            .OrderBy(o => o.SortOrder)
            .ThenBy(o => o.Id)
            .Select(option => option.ProductOptionValues
                .OrderBy(v => v.SortOrder)
                .ThenBy(v => v.Id))
            .CartesianObjects()
            .ToList();

        // Get existing variant combinations. A stored key keeps the option order it was created with, so
        // combinations are compared regardless of order (options may have been reordered since).
        var existingCombinations = productRoot.Products
            .Where(p => !string.IsNullOrEmpty(p.VariantOptionsKey))
            .Select(p => NormalizeVariantKey(p.VariantOptionsKey!))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Filter to only new combinations
        var newCombinations = allCombinations
            .Where(combo => !existingCombinations.Contains(NormalizeVariantKey(combo.GenerateVariantKeyName().Key)))
            .ToList();

        if (newCombinations.Count == 0) return 0;

        // The variants that stay keep their SKUs, so a new one gets a free SKU beside theirs
        var usedSkus = productRoot.Products.Select(p => p.Sku ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var usedUrls = productRoot.Products.Select(p => p.Url ?? string.Empty).ToHashSet(StringComparer.OrdinalIgnoreCase);
        List<(string Key, string Name, string Sku)> variantData = [];
        foreach (var combo in newCombinations)
        {
            var (key, name) = combo.GenerateVariantKeyName();
            variantData.Add((key, name, ReserveUniqueText(GenerateVariantSku($"{productRoot.RootName} - {name}", ""), usedSkus)));
        }

        var duplicateSkus = await FindSkusOfOtherProductsAsync(db, productRoot.Id, variantData.Select(v => v.Sku).ToList(), cancellationToken);
        if (duplicateSkus.Count != 0) return -1;

        // Flush staged deletions first if any exist so unique SKU constraints never conflict on SaveChanges
        if (removedVariantIds.Count > 0)
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        // Create the new variants
        var isFirst = !productRoot.Products.Any();
        foreach (var (key, name, sku) in variantData)
        {
            var product = productFactory.Create(productRoot, name, defaultPrice, defaultCost, "", sku, isFirst, key);
            product.Url = ReserveUniqueText(product.Url ?? string.Empty, usedUrls);
            db.Products.Add(product);

            AddEmptyStockRows(db, product, templateStockSettings);

            isFirst = false;
        }

        return variantData.Count;
    }

    private static string NormalizeVariantKey(string variantOptionsKey) =>
        string.Join(",", variantOptionsKey
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Order(StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// Matches the variants with added or removed options inside an existing <see cref="MerchelloDbContext"/> transaction.
    /// </summary>
    private async Task<bool> RegenerateVariantsInContextAsync(
        MerchelloDbContext db,
        ProductRoot productRoot,
        VariantOptionSnapshot optionsBefore,
        IReadOnlyList<(HashSet<Guid> ValueIds, Guid? VariantId)> assignments,
        IReadOnlyCollection<Guid>? removableVariantIds,
        CrudResult<List<Product>> result,
        CancellationToken cancellationToken = default)
    {
        List<Product> generatedVariants;
        var variantOptions = productRoot.ProductOptions.Where(o => o.IsVariant).ToList();

        if (!variantOptions.Any())
        {
            // No variant options, ensure there's a single default product
            if (productRoot.Products.Count > 1)
            {
                var defaultProduct = productRoot.Products.FirstOrDefault(p => p.Default) ?? productRoot.Products.First();
                var toRemove = productRoot.Products.Where(p => p.Id != defaultProduct.Id).ToList();
                foreach (var p in toRemove)
                {
                    db.Products.Remove(p);
                }
                defaultProduct.Default = true;
                defaultProduct.VariantOptionsKey = null;
                generatedVariants = [defaultProduct];
            }
            else if (productRoot.Products.Count == 1)
            {
                var product = productRoot.Products.First();
                product.Default = true;
                product.VariantOptionsKey = null;
                generatedVariants = [product];
            }
            else
            {
                // Create a default product
                var product = productFactory.Create(productRoot, productRoot.RootName ?? "Default", 0, 0, "", "", true, null);
                db.Products.Add(product);
                generatedVariants = [product];
            }
        }
        else
        {
            if (!TryComputeVariantCombinationCount(productRoot.ProductOptions, out _))
            {
                result.AddErrorMessage($"Variant option combinations exceed the maximum allowed limit of {MaxVariantsPerProduct} variants per product.");
                return false;
            }

            var refusal = await ApplyVariantOptionsAsync(db, productRoot, optionsBefore, assignments, removableVariantIds, cancellationToken);
            if (refusal != null)
            {
                result.AddErrorMessage(refusal);
                return false;
            }

            generatedVariants = productRoot.Products.ToList();
        }

        await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
        if (!result.Success)
        {
            return false;
        }

        result.ResultObject = generatedVariants;
        logger.LogDebug("RegenerateVariants: Generated {VariantCount} variants for product {ProductRootId}",
            generatedVariants.Count, productRoot.Id);
        return true;
    }

    /// <summary>
    /// Maps a ProductRoot entity to a ProductRootDetailDto
    /// </summary>
    private ProductRootDetailDto MapToProductRootDetailDto(ProductRoot productRoot, int lowStockThreshold)
    {
        // Build variants first so we can calculate aggregate stock status
        var variants = productRoot.Products.OrderByDescending(p => p.Default).ThenBy(p => p.Name)
            .Select(p => MapToProductVariantDto(p, productRoot.ProductRootWarehouses, lowStockThreshold)).ToList();

        var aggregateStockStatus = CalculateProductRootAggregateStockStatus(productRoot.IsDigitalProduct, variants);
        var aggregateStockStatusLabel = productRoot.IsDigitalProduct ? "Digital" : aggregateStockStatus.ToLabel();
        var aggregateStockStatusCssClass = aggregateStockStatus.ToCssClass();

        return new ProductRootDetailDto
        {
            Id = productRoot.Id,
            RootName = productRoot.RootName ?? string.Empty,
            RootImages = productRoot.RootImages.Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList(),
            RootUrl = productRoot.RootUrl,
            GoogleShoppingFeedCategory = productRoot.GoogleShoppingFeedCategory,
            Vendor = productRoot.Vendor,
            Tags = productRoot.ProductRootTags
                .Where(prt => prt.ProductTag != null)
                .Select(prt => prt.ProductTag.Name)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            ShoppingFeedBrand = productRoot.ShoppingFeedBrand,
            ShoppingFeedCondition = productRoot.ShoppingFeedCondition,
            IsDigitalProduct = productRoot.IsDigitalProduct,
            DigitalDeliveryMethod = productRoot.IsDigitalProduct ? productRoot.GetDigitalDeliveryMethod().ToString() : null,
            DigitalFileIds = productRoot.IsDigitalProduct ? productRoot.GetDigitalFileIds() : null,
            DownloadLinkExpiryDays = productRoot.IsDigitalProduct ? productRoot.GetDownloadLinkExpiryDays() : null,
            MaxDownloadsPerLink = productRoot.IsDigitalProduct ? productRoot.GetMaxDownloadsPerLink() : null,
            AggregateStockStatus = aggregateStockStatus,
            AggregateStockStatusLabel = aggregateStockStatusLabel,
            AggregateStockStatusCssClass = aggregateStockStatusCssClass,
            DefaultPackageConfigurations = productRoot.DefaultPackageConfigurations.Select(p => new ProductPackageDto
            {
                Weight = p.Weight,
                LengthCm = p.LengthCm,
                WidthCm = p.WidthCm,
                HeightCm = p.HeightCm
            }).ToList(),
            Description = productRoot.Description,
            MetaDescription = productRoot.MetaDescription,
            PageTitle = productRoot.PageTitle,
            NoIndex = productRoot.NoIndex,
            OpenGraphImage = productRoot.OpenGraphImage,
            CanonicalUrl = productRoot.CanonicalUrl,
            TaxGroupId = productRoot.TaxGroupId,
            TaxGroupName = productRoot.TaxGroup?.Name,
            ProductTypeId = productRoot.ProductTypeId,
            ProductTypeName = productRoot.ProductType?.Name,
            CollectionIds = productRoot.Collections.Select(c => c.Id).ToList(),
            WarehouseIds = productRoot.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToList(),
            ProductOptions = productRoot.ProductOptions.OrderBy(o => o.SortOrder).Select(MapToProductOptionDto).ToList(),
            Variants = variants,
            AvailableShippingOptions = MapToShippingOptionExclusionDtos(productRoot),
            ElementProperties = DeserializeElementProperties(productRoot.ElementPropertyData),
            ElementTypeAlias = productRoot.ElementTypeAlias,
            ViewAlias = productRoot.ViewAlias,
            Status = productRoot.Status,
            PublishAtUtc = productRoot.PublishAtUtc,
            UnpublishAtUtc = productRoot.UnpublishAtUtc,
            IsSubscriptionProduct = productRoot.IsSubscriptionProduct,
            SubscriptionBillingInterval = productRoot.SubscriptionBillingInterval,
            SubscriptionBillingIntervalCount = productRoot.SubscriptionBillingIntervalCount,
            SubscriptionTrialDays = productRoot.SubscriptionTrialDays,
            StripePriceId = GetSubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.StripePriceId),
            PayPalPlanId = GetSubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.PayPalPlanId),
            BraintreePlanId = GetSubscriptionProviderPlanId(productRoot, Constants.ExtendedDataKeys.BraintreePlanId)
        };
    }

    private static void ApplySubscriptionProviderPlanId(ProductRoot productRoot, string key, string? value)
    {
        if (value == null)
        {
            return;
        }

        var trimmed = value.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            productRoot.ExtendedData.Remove(key);
        }
        else
        {
            productRoot.ExtendedData[key] = trimmed;
        }
    }

    private static string? GetSubscriptionProviderPlanId(ProductRoot productRoot, string key)
    {
        if (productRoot.ExtendedData == null || !productRoot.ExtendedData.TryGetValue(key, out var raw))
        {
            return null;
        }

        var str = raw.UnwrapJsonElement()?.ToString()?.Trim();
        return string.IsNullOrEmpty(str) ? null : str;
    }

    private async Task<int> GetLowStockThresholdAsync(CancellationToken ct)
    {
        if (_storeSettingsService == null)
        {
            return settings.Value.LowStockThreshold;
        }

        var runtime = await _storeSettingsService.GetRuntimeSettingsAsync(ct);
        return runtime.Merchello.LowStockThreshold;
    }

    /// <summary>
    /// Applies digital product settings from request DTOs to product extended data.
    /// </summary>
    private bool TryApplyDigitalProductSettings(
        ProductRoot productRoot,
        string? digitalDeliveryMethod,
        List<string>? digitalFileIds,
        int? downloadLinkExpiryDays,
        int? maxDownloadsPerLink,
        bool applyDefaults,
        CrudResult<ProductRoot> result)
    {
        if (!productRoot.IsDigitalProduct)
        {
            ClearDigitalProductSettings(productRoot);
            return true;
        }

        var hasDeliveryMethod = !string.IsNullOrWhiteSpace(digitalDeliveryMethod);
        if (hasDeliveryMethod || applyDefaults)
        {
            var deliveryMethodValue = hasDeliveryMethod ? digitalDeliveryMethod : DigitalDeliveryMethod.InstantDownload.ToString();
            if (!Enum.TryParse<DigitalDeliveryMethod>(deliveryMethodValue, ignoreCase: true, out var parsedDeliveryMethod))
            {
                result.AddErrorMessage($"Invalid digital delivery method '{digitalDeliveryMethod}'");
                return false;
            }

            productRoot.SetDigitalDeliveryMethod(parsedDeliveryMethod);
        }

        if (digitalFileIds != null)
        {
            var normalizedFileIds = digitalFileIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            productRoot.SetDigitalFileIds(normalizedFileIds);
        }
        else if (applyDefaults)
        {
            productRoot.SetDigitalFileIds([]);
        }

        if (downloadLinkExpiryDays.HasValue)
        {
            if (downloadLinkExpiryDays.Value < 0)
            {
                result.AddErrorMessage("Download link expiry days must be 0 or greater");
                return false;
            }

            productRoot.SetDownloadLinkExpiryDays(downloadLinkExpiryDays.Value);
        }
        else if (applyDefaults)
        {
            productRoot.SetDownloadLinkExpiryDays(settings.Value.DefaultDownloadLinkExpiryDays);
        }

        if (maxDownloadsPerLink.HasValue)
        {
            if (maxDownloadsPerLink.Value < 0)
            {
                result.AddErrorMessage("Max downloads per link must be 0 or greater");
                return false;
            }

            productRoot.SetMaxDownloadsPerLink(maxDownloadsPerLink.Value);
        }
        else if (applyDefaults)
        {
            productRoot.SetMaxDownloadsPerLink(settings.Value.DefaultMaxDownloadsPerLink);
        }

        return true;
    }

    private static void ClearDigitalProductSettings(ProductRoot productRoot)
    {
        productRoot.ExtendedData.Remove(Constants.ExtendedDataKeys.DigitalDeliveryMethod);
        productRoot.ExtendedData.Remove(Constants.ExtendedDataKeys.DigitalFileIds);
        productRoot.ExtendedData.Remove(Constants.ExtendedDataKeys.DownloadLinkExpiryDays);
        productRoot.ExtendedData.Remove(Constants.ExtendedDataKeys.MaxDownloadsPerLink);
    }

    private static string NormalizeShoppingFeedCondition(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return "new";
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is "new" or "used" or "refurbished"
            ? normalized
            : "new";
    }

    /// <summary>
    /// Maps warehouse shipping options with exclusion status for a product root
    /// </summary>
    private static List<ShippingOptionExclusionDto> MapToShippingOptionExclusionDtos(ProductRoot productRoot)
    {
        // Get all shipping options from assigned warehouses
        var warehouseOptions = productRoot.ProductRootWarehouses
            .SelectMany(prw => prw.Warehouse?.ShippingOptions ?? [])
            .DistinctBy(so => so.Id)
            .ToList();

        // Calculate exclusion counts across ALL variants
        var totalVariants = productRoot.Products.Count;
        var exclusionCounts = productRoot.Products
            .SelectMany(p => p.ExcludedShippingOptions.Select(eso => eso.Id))
            .GroupBy(id => id)
            .ToDictionary(g => g.Key, g => g.Count());

        return warehouseOptions.Select(so =>
        {
            var excludedCount = exclusionCounts.GetValueOrDefault(so.Id, 0);
            return new ShippingOptionExclusionDto
            {
                Id = so.Id,
                Name = so.Name,
                WarehouseName = so.Warehouse?.Name,
                ProviderKey = so.ProviderKey,
                DaysFrom = so.DaysFrom,
                DaysTo = so.DaysTo,
                IsNextDay = so.IsNextDay,
                FixedCost = so.FixedCost,
                DestinationSummary = Shipping.Services.ShippingOptionService.BuildDestinationSummary(so),
                IsEnabled = so.IsEnabled,
                IsExcluded = excludedCount == totalVariants,
                IsPartiallyExcluded = excludedCount > 0 && excludedCount < totalVariants,
                ExcludedVariantCount = excludedCount,
                TotalVariantCount = totalVariants
            };
        }).ToList();
    }

    /// <summary>
    /// Maps a ProductOption entity to a ProductOptionDto
    /// </summary>
    private static ProductOptionDto MapToProductOptionDto(ProductOption option)
    {
        return new ProductOptionDto
        {
            Id = option.Id,
            Name = option.Name ?? string.Empty,
            Alias = option.Alias,
            SortOrder = option.SortOrder,
            OptionTypeAlias = option.OptionTypeAlias,
            OptionUiAlias = option.OptionUiAlias,
            IsVariant = option.IsVariant,
            IsMultiSelect = option.IsMultiSelect,
            IsRequired = option.IsRequired,
            InputType = option.InputType,
            MaxLength = option.MaxLength,
            ValidationRegex = option.ValidationRegex,
            AllowedFileExtensions = option.AllowedFileExtensions,
            MaxFileSizeBytes = option.MaxFileSizeBytes,
            Values = option.ProductOptionValues.OrderBy(v => v.SortOrder).Select(MapToProductOptionValueDto).ToList()
        };
    }

    /// <summary>
    /// Maps a ProductOptionValue entity to a ProductOptionValueDto
    /// </summary>
    private static ProductOptionValueDto MapToProductOptionValueDto(ProductOptionValue value)
    {
        return new ProductOptionValueDto
        {
            Id = value.Id,
            Name = value.Name ?? string.Empty,
            FullName = value.FullName,
            SortOrder = value.SortOrder,
            HexValue = value.HexValue,
            MediaKey = value.MediaKey,
            PriceAdjustment = value.PriceAdjustment,
            CostAdjustment = value.CostAdjustment,
            SkuSuffix = value.SkuSuffix,
            WeightKg = value.WeightKg
        };
    }

    /// <summary>
    /// Calculates the stock status based on available stock, track stock setting, and threshold.
    /// This is the single source of truth for stock status calculation.
    /// </summary>
    private static StockStatus CalculateStockStatus(int availableStock, bool trackStock, int lowStockThreshold)
    {
        if (!trackStock)
            return StockStatus.Untracked;
        if (availableStock <= 0)
            return StockStatus.OutOfStock;
        if (availableStock <= lowStockThreshold)
            return StockStatus.LowStock;
        return StockStatus.InStock;
    }

    /// <summary>
    /// Calculates aggregate stock status across all warehouses, in line with what checkout can sell: one untracked
    /// warehouse is enough to sell without limit, and a variant is out of stock when every warehouse is, or when it has
    /// none.
    /// </summary>
    private static StockStatus CalculateAggregateStockStatus(List<VariantWarehouseStockDto> warehouseStock)
    {
        if (warehouseStock.Any(ws => !ws.TrackStock))
            return StockStatus.Untracked;

        if (warehouseStock.All(ws => ws.StockStatus == StockStatus.OutOfStock))
            return StockStatus.OutOfStock;
        if (warehouseStock.Any(ws => ws.StockStatus == StockStatus.LowStock))
            return StockStatus.LowStock;

        return StockStatus.InStock;
    }

    /// <summary>
    /// Calculates aggregate stock status for a product root across all its variants.
    /// Returns Untracked for digital products, otherwise aggregates from variant statuses.
    /// </summary>
    private static StockStatus CalculateProductRootAggregateStockStatus(bool isDigital, List<ProductVariantDto> variants)
    {
        if (isDigital)
            return StockStatus.Untracked;

        if (variants.Count == 0)
            return StockStatus.OutOfStock;

        // If no variant tracks stock, aggregate status is Untracked
        if (variants.All(v => v.StockStatus == StockStatus.Untracked))
            return StockStatus.Untracked;

        // Return the worst status across variants (OutOfStock > LowStock > InStock)
        if (variants.All(v => v.StockStatus == StockStatus.OutOfStock))
            return StockStatus.OutOfStock;
        if (variants.Any(v => v.StockStatus == StockStatus.LowStock))
            return StockStatus.LowStock;

        return StockStatus.InStock;
    }

    /// <summary>
    /// Maps a Product entity to a ProductVariantDto with full stock, status, and shipping exclusion data.
    /// </summary>
    public static ProductVariantDto MapToProductVariantDto(Product product, ICollection<ProductRootWarehouse> rootWarehouses, int lowStockThreshold)
    {
        var sellsWithoutOwnStock = SellsWithoutOwnStock(product);

        // Build warehouse stock from root warehouses (falling back to direct ProductWarehouses when root assignments aren't loaded)
        List<VariantWarehouseStockDto> warehouseStock;
        if (rootWarehouses.Count > 0)
        {
            warehouseStock = rootWarehouses
                .OrderBy(rw => rw.PriorityOrder)
                .Select(rw =>
                {
                    var existingStock = product.ProductWarehouses?.FirstOrDefault(pw => pw.WarehouseId == rw.WarehouseId);
                    var stock = existingStock?.Stock ?? 0;
                    var reservedStock = existingStock?.ReservedStock ?? 0;
                    var availableStock = Math.Max(0, stock - reservedStock);
                    // Checkout refuses a warehouse with no stock record, so show it as empty, not unlimited
                    var trackStock = existingStock?.TrackStock ?? !sellsWithoutOwnStock;
                    var allowBackorder = existingStock?.AllowBackorder ?? false;
                    var backorderLimit = existingStock?.BackorderLimit;
                    var backorderedQuantity = trackStock ? Math.Max(0, reservedStock - stock) : 0;
                    var stockStatus = CalculateStockStatus(availableStock, trackStock, lowStockThreshold);
                    return new VariantWarehouseStockDto
                    {
                        WarehouseId = rw.WarehouseId,
                        WarehouseName = rw.Warehouse?.Name,
                        Stock = stock,
                        ReservedStock = reservedStock,
                        AvailableStock = availableStock,
                        ReorderPoint = existingStock?.ReorderPoint,
                        ReorderQuantity = existingStock?.ReorderQuantity,
                        TrackStock = trackStock,
                        AllowBackorder = allowBackorder,
                        BackorderLimit = backorderLimit,
                        BackorderedQuantity = backorderedQuantity,
                        StockStatus = stockStatus,
                        StockStatusLabel = stockStatus.ToLabel(),
                        StockStatusCssClass = stockStatus.ToCssClass()
                    };
                }).ToList();
        }
        else
        {
            warehouseStock = (product.ProductWarehouses ?? [])
                .Select(pw =>
                {
                    var availableStock = Math.Max(0, pw.Stock - pw.ReservedStock);
                    var backorderedQuantity = pw.TrackStock ? Math.Max(0, pw.ReservedStock - pw.Stock) : 0;
                    var stockStatus = CalculateStockStatus(availableStock, pw.TrackStock, lowStockThreshold);
                    return new VariantWarehouseStockDto
                    {
                        WarehouseId = pw.WarehouseId,
                        WarehouseName = pw.Warehouse?.Name,
                        Stock = pw.Stock,
                        ReservedStock = pw.ReservedStock,
                        AvailableStock = availableStock,
                        ReorderPoint = pw.ReorderPoint,
                        ReorderQuantity = pw.ReorderQuantity,
                        TrackStock = pw.TrackStock,
                        AllowBackorder = pw.AllowBackorder,
                        BackorderLimit = pw.BackorderLimit,
                        BackorderedQuantity = backorderedQuantity,
                        StockStatus = stockStatus,
                        StockStatusLabel = stockStatus.ToLabel(),
                        StockStatusCssClass = stockStatus.ToCssClass()
                    };
                }).ToList();
        }

        // Checkout sells a product only from the warehouses it is linked to (see SellableStockRule)
        var aggregateStockStatus = sellsWithoutOwnStock ? StockStatus.Untracked
            : rootWarehouses.Count == 0 ? StockStatus.OutOfStock
            : CalculateAggregateStockStatus(warehouseStock);

        return new ProductVariantDto
        {
            Id = product.Id,
            ProductRootId = product.ProductRootId,
            Default = product.Default,
            CanBeDefault = IsVariantAvailable(product, rootWarehouses),
            Name = product.Name,
            Sku = product.Sku,
            Gtin = product.Gtin,
            SupplierSku = product.SupplierSku,
            Price = product.Price,
            CostOfGoods = product.CostOfGoods,
            OnSale = product.OnSale,
            PreviousPrice = product.PreviousPrice,
            SaleStartUtc = product.SaleStartUtc,
            SaleEndUtc = product.SaleEndUtc,
            SaleStatus = product.GetEffectiveSalePricing().Status,
            AvailableForPurchase = product.AvailableForPurchase,
            CanPurchase = product.CanPurchase,
            Images = (product.Images ?? []).Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToList(),
            ExcludeRootProductImages = product.ExcludeRootProductImages,
            Url = product.Url,
            VariantOptionsKey = product.VariantOptionsKey,
            HsCode = product.HsCode,
            PackageConfigurations = (product.PackageConfigurations ?? []).Select(p => new ProductPackageDto
            {
                Weight = p.Weight,
                LengthCm = p.LengthCm,
                WidthCm = p.WidthCm,
                HeightCm = p.HeightCm
            }).ToList(),
            ShoppingFeedTitle = product.ShoppingFeedTitle,
            ShoppingFeedDescription = product.ShoppingFeedDescription,
            ShoppingFeedColour = product.ShoppingFeedColour,
            ShoppingFeedMaterial = product.ShoppingFeedMaterial,
            ShoppingFeedSize = product.ShoppingFeedSize,
            ShoppingFeedBrand = product.ShoppingFeedBrand,
            ShoppingFeedCondition = product.ShoppingFeedCondition,
            ShoppingFeedWidth = product.ShoppingFeedWidth,
            ShoppingFeedHeight = product.ShoppingFeedHeight,
            RemoveFromFeed = product.RemoveFromFeed,
            TotalStock = warehouseStock.Sum(ws => ws.AvailableStock),
            TotalReservedStock = warehouseStock.Sum(ws => ws.ReservedStock),
            TotalBackorderedStock = warehouseStock.Sum(ws => ws.BackorderedQuantity),
            AllowsBackorder = warehouseStock.Any(ws => ws.TrackStock && ws.AllowBackorder),
            IsPreOrder = product.IsPreOrder,
            ExpectedReleaseDateUtc = product.ExpectedReleaseDateUtc,
            StockStatus = aggregateStockStatus,
            StockStatusLabel = aggregateStockStatus.ToLabel(),
            StockStatusCssClass = aggregateStockStatus.ToCssClass(),
            WarehouseStock = warehouseStock,
            ShippingRestrictionMode = product.ShippingRestrictionMode,
            ExcludedShippingOptionIds = product.ExcludedShippingOptions?.Select(eso => eso.Id).ToList() ?? []
        };
    }

    /// <summary>
    /// Gets product variants by their IDs for batch loading (used by property editors).
    /// Returns the Product entities with ProductRoot included.
    /// </summary>
    public async Task<List<Product>> GetVariantsByIds(IEnumerable<Guid> variantIds, CancellationToken cancellationToken = default)
    {
        var idList = variantIds.Distinct().ToList();
        if (idList.Count == 0) return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            List<Product> loaded = [];
            foreach (var chunk in idList.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var batch = await db.Products
                    .AsNoTracking()
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.ProductType)
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.Collections)
                    .Include(p => p.Filters)
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses.OrderBy(prw => prw.PriorityOrder))
                            .ThenInclude(prw => prw.Warehouse)
                    .Include(p => p.ProductRoot)
                        .ThenInclude(pr => pr!.ProductRootWarehouses)
                            .ThenInclude(prw => prw.Warehouse)
                                .ThenInclude(w => w!.ShippingOptions)
                    .Include(p => p.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                            .ThenInclude(w => w!.ShippingOptions)
                    .Include(p => p.ShippingOptions)
                    .Include(p => p.AllowedShippingOptions)
                    .Include(p => p.ExcludedShippingOptions)
                    .AsSplitQuery()
                    .Where(p => chunkIds.Contains(p.Id))
                    .ToListAsync(cancellationToken);
                loaded.AddRange(batch);
            }

            return loaded;
        });
        scope.Complete();
        return result;
    }

    /// <inheritdoc />
    public async Task<List<VariantLookupDto>> GetVariantLookupsAsync(IEnumerable<Guid> variantIds, CancellationToken cancellationToken = default)
    {
        var idList = variantIds.ToList();
        if (idList.Count == 0) return [];

        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        var distinctIds = idList.Distinct().ToList();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            var variantMap = new Dictionary<Guid, Product>();
            foreach (var chunk in distinctIds.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var variants = await db.Products
                    .Include(p => p.ProductRoot)
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.Id))
                    .ToListAsync(cancellationToken);

                foreach (var variant in variants)
                {
                    if (allowedProductRootIds != null && !allowedProductRootIds.Contains(variant.ProductRootId))
                    {
                        continue;
                    }

                    variantMap[variant.Id] = variant;
                }
            }

            return idList.Select(requestedId =>
            {
                if (variantMap.TryGetValue(requestedId, out var variant))
                {
                    var imageUrl = variant.Images.FirstOrDefault()
                        ?? variant.ProductRoot?.RootImages.FirstOrDefault();

                    return new VariantLookupDto
                    {
                        Id = variant.Id,
                        Found = true,
                        ProductRootId = variant.ProductRootId,
                        RootName = variant.ProductRoot?.RootName,
                        Name = variant.Name,
                        Sku = variant.Sku,
                        Price = variant.Price,
                        ImageUrl = imageUrl
                    };
                }

                return new VariantLookupDto { Id = requestedId, Found = false };
            }).ToList();
        });
        scope.Complete();
        return result;
    }

    #region Query/Count Operations

    /// <summary>
    /// Checks if any products exist in the database
    /// </summary>
    public async Task<bool> AnyProductsExistAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.RootProducts.AnyAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets the total count of products
    /// </summary>
    public async Task<int> GetProductCountAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Products.CountAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets all products with their TaxGroup loaded for invoice/basket creation
    /// </summary>
    public async Task<List<Product>> GetAllProductsWithTaxGroupAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
            await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                    .ThenInclude(pr => pr!.TaxGroup)
                .ToListAsync(cancellationToken));
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets product IDs grouped by country availability (products that have stock in warehouses serving each country)
    /// </summary>
    public async Task<Dictionary<string, HashSet<Guid>>> GetProductIdsByCountryAvailabilityAsync(CancellationToken cancellationToken = default)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // Load warehouses with available stock (Stock - ReservedStock > 0 or untracked), then evaluate service regions via Warehouse.CanServeRegion
            var productWarehouseData = await db.ProductWarehouses
                .AsNoTracking()
                .Where(pw => !pw.TrackStock || (pw.Stock - pw.ReservedStock) > 0)
                .Include(pw => pw.Warehouse)
                .Select(pw => new { pw.ProductId, pw.Warehouse })
                .ToListAsync(cancellationToken);

            var availability = new Dictionary<string, HashSet<Guid>>(StringComparer.OrdinalIgnoreCase);

            foreach (var pw in productWarehouseData)
            {
                if (pw.Warehouse == null)
                {
                    continue;
                }

                var regions = pw.Warehouse.ServiceRegions;
                if (regions.Count == 0)
                {
                    // Unrestricted warehouse (no configured service regions) serves all countries
                    if (!availability.TryGetValue("*", out var wildcardProductIds))
                    {
                        wildcardProductIds = [];
                        availability["*"] = wildcardProductIds;
                    }

                    wildcardProductIds.Add(pw.ProductId);
                    continue;
                }

                var candidateCountries = regions
                    .Where(sr => !sr.IsExcluded && !string.IsNullOrWhiteSpace(sr.CountryCode))
                    .Select(sr => sr.CountryCode.Trim().ToUpperInvariant())
                    .Distinct(StringComparer.OrdinalIgnoreCase);

                foreach (var countryCode in candidateCountries)
                {
                    var canServe = countryCode == "*"
                        ? regions.Any(sr => sr.CountryCode?.Trim() == "*" && string.IsNullOrWhiteSpace(sr.RegionCode) && !sr.IsExcluded) &&
                          !regions.Any(sr => sr.CountryCode?.Trim() == "*" && string.IsNullOrWhiteSpace(sr.RegionCode) && sr.IsExcluded)
                        : pw.Warehouse.CanServeRegion(countryCode) ||
                          regions.Any(sr =>
                              string.Equals(sr.CountryCode?.Trim(), countryCode, StringComparison.OrdinalIgnoreCase) &&
                              !string.IsNullOrWhiteSpace(sr.RegionCode) &&
                              !sr.IsExcluded &&
                              pw.Warehouse.CanServeRegion(countryCode, sr.RegionCode));

                    if (!canServe)
                    {
                        continue;
                    }

                    if (!availability.TryGetValue(countryCode, out var productIds))
                    {
                        productIds = [];
                        availability[countryCode] = productIds;
                    }

                    productIds.Add(pw.ProductId);
                }
            }

            return availability;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets the first image GUID for multiple products by their IDs.
    /// Falls back from variant images to root images.
    /// </summary>
    public async Task<Dictionary<Guid, string?>> GetProductImagesAsync(IEnumerable<Guid> productIds, CancellationToken cancellationToken = default)
    {
        var ids = productIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            Dictionary<Guid, string?> images = [];
            foreach (var chunk in ids.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var products = await db.Products
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.Images, RootImages = p.ProductRoot!.RootImages })
                    .ToListAsync(cancellationToken);

                foreach (var p in products)
                {
                    images[p.Id] = p.Images.FirstOrDefault() ?? p.RootImages.FirstOrDefault();
                }
            }

            return images;
        });
        scope.Complete();
        return result;
    }

    public async Task<Dictionary<Guid, string>> GetProductNamesByIdsAsync(IEnumerable<Guid> productIds, CancellationToken cancellationToken = default)
    {
        var ids = productIds.Distinct().ToList();
        if (ids.Count == 0)
            return [];

        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            Dictionary<Guid, string> names = [];
            foreach (var chunk in ids.Chunk(500))
            {
                var chunkIds = chunk.ToList();
                var products = await db.Products
                    .AsNoTracking()
                    .Where(p => chunkIds.Contains(p.Id))
                    .Select(p => new { p.Id, p.Sku, RootName = p.ProductRoot!.RootName })
                    .ToListAsync(cancellationToken);

                foreach (var p in products)
                {
                    names[p.Id] = p.RootName ?? p.Sku ?? "Unknown Product";
                }
            }

            return names;
        });
        scope.Complete();
        return result;
    }

    #endregion

    #region Element Type Support

    /// <summary>
    /// Gets an Element Type by alias, validating it is configured as an Element Type.
    /// </summary>
    public Task<IContentType?> GetProductElementTypeAsync(string? elementTypeAlias, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(elementTypeAlias))
            return Task.FromResult<IContentType?>(null);

        var contentType = contentTypeService.Get(elementTypeAlias);

        // Must be an Element Type
        if (contentType is null || !contentType.IsElement)
        {
            logger.LogWarning(
                "Element Type '{Alias}' is not a valid Element Type", elementTypeAlias);
            return Task.FromResult<IContentType?>(null);
        }

        return Task.FromResult<IContentType?>(contentType);
    }

    /// <summary>
    /// Serializes element property values to JSON for storage.
    /// </summary>
    private static string SerializeElementProperties(Dictionary<string, object?> properties)
        => JsonSerializer.Serialize(properties, JsonOptions);

    /// <summary>
    /// Deserializes element property values from JSON storage.
    /// </summary>
    public Dictionary<string, object?> DeserializeElementProperties(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, object?>>(json, JsonOptions) ?? [];
        }
        catch (JsonException ex)
        {
            logger.LogWarning(ex, "Failed to deserialize product element property data.");
            return [];
        }
    }

    /// <summary>
    /// Gets a ProductRoot by its RootUrl for front-end routing.
    /// </summary>
    public async Task<ProductRoot?> GetByRootUrlAsync(string rootUrl, CancellationToken ct = default)
    {
        var normalizedUrl = rootUrl.ToLowerInvariant();
        using var scope = efCoreScopeProvider.CreateScope();
        var result = await scope.ExecuteWithContextAsync<ProductRoot?>(async db =>
        {
            // Load ProductRoot with Products, Collections, ProductType, warehouse associations, and shipping restrictions
            var query = db.RootProducts
                .Include(pr => pr.Collections)
                .Include(pr => pr.ProductType)
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.ProductWarehouses)
                        .ThenInclude(pw => pw.Warehouse)
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.ShippingOptions)
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.AllowedShippingOptions)
                .Include(pr => pr.Products)
                    .ThenInclude(p => p.ExcludedShippingOptions)
                // Also include ProductRootWarehouses for fallback location checking
                .Include(pr => pr.ProductRootWarehouses)
                    .ThenInclude(prw => prw.Warehouse)
                .AsNoTracking()
                .AsSplitQuery();

            var productRoot = await query.FirstOrDefaultAsync(pr => pr.RootUrl == normalizedUrl, ct);

            // Load ServiceRegions for warehouses (needed for CanServeRegion checks)
            if (productRoot != null)
            {
                var warehouseIds = productRoot.Products
                    .SelectMany(p => p.ProductWarehouses)
                    .Where(pw => pw.Warehouse != null)
                    .Select(pw => pw.Warehouse!.Id)
                    .Concat(productRoot.ProductRootWarehouses
                        .Where(prw => prw.Warehouse != null)
                        .Select(prw => prw.Warehouse!.Id))
                    .Distinct()
                    .ToList();

                if (warehouseIds.Count > 0)
                {
                    var warehousesWithData = await db.Warehouses
                        
                        .Include(w => w.ShippingOptions)
                            
                        .Where(w => warehouseIds.Contains(w.Id))
                        .AsNoTracking()
                        .ToDictionaryAsync(w => w.Id, ct);

                    // Populate ServiceRegions and ShippingOptions on the loaded warehouses
                    foreach (var product in productRoot.Products)
                    {
                        foreach (var pw in product.ProductWarehouses.Where(pw => pw.Warehouse != null))
                        {
                            if (warehousesWithData.TryGetValue(pw.Warehouse!.Id, out var fullWarehouse))
                            {
                                pw.Warehouse.SetServiceRegions(fullWarehouse.ServiceRegions);
                                pw.Warehouse.ShippingOptions = fullWarehouse.ShippingOptions;
                            }
                        }
                    }
                    foreach (var prw in productRoot.ProductRootWarehouses.Where(prw => prw.Warehouse != null))
                    {
                        if (warehousesWithData.TryGetValue(prw.Warehouse!.Id, out var fullWarehouse))
                        {
                            prw.Warehouse.SetServiceRegions(fullWarehouse.ServiceRegions);
                            prw.Warehouse.ShippingOptions = fullWarehouse.ShippingOptions;
                        }
                    }
                }

                // Populate ProductRoot back-reference for each Product
                // Required for CanShipToLocation() to check root-level warehouse restrictions
                // (EF Core with NoTracking doesn't automatically populate back-references)
                foreach (var product in productRoot.Products)
                {
                    product.ProductRoot = productRoot;
                }
            }

            return productRoot;
        });
        scope.Complete();
        return result;
    }

    /// <summary>
    /// Gets available product views from configured view locations.
    /// Discovers both physical .cshtml files and precompiled views from RCLs.
    /// </summary>
    public IReadOnlyList<ProductViewInfo> GetAvailableViews()
    {
        List<ProductViewInfo> views = [];
        var locations = settings.Value.ProductViewLocations;

        // Scan file system for physical .cshtml files
        foreach (var location in locations)
        {
            var relativePath = location.TrimStart('~').Trim('/');
            var physicalPath = Path.Combine(webHostEnvironment.ContentRootPath, relativePath);

            if (Directory.Exists(physicalPath))
            {
                var files = Directory.GetFiles(physicalPath, "*.cshtml", SearchOption.TopDirectoryOnly);
                foreach (var file in files)
                {
                    var fileName = Path.GetFileNameWithoutExtension(file);
                    if (string.IsNullOrWhiteSpace(fileName) || fileName.StartsWith('_'))
                    {
                        continue;
                    }

                    var virtualPath = string.IsNullOrEmpty(relativePath)
                        ? $"~/{fileName}.cshtml"
                        : $"~/{relativePath}/{fileName}.cshtml";
                    views.Add(new ProductViewInfo(fileName, virtualPath));
                }
            }
        }

        // Also check precompiled views from RCLs
        var feature = new ViewsFeature();
        partManager.PopulateFeature(feature);

        foreach (var descriptor in feature.ViewDescriptors)
        {
            if (locations.Any(loc =>
                descriptor.RelativePath.StartsWith(loc.TrimStart('~'), StringComparison.OrdinalIgnoreCase)))
            {
                var alias = Path.GetFileNameWithoutExtension(descriptor.RelativePath);
                if (string.IsNullOrWhiteSpace(alias) || alias.StartsWith('_'))
                {
                    continue;
                }

                if (!views.Any(v => v.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase)))
                {
                    views.Add(new ProductViewInfo(alias, descriptor.RelativePath));
                }
            }
        }

        return views
            .DistinctBy(v => v.Alias, StringComparer.OrdinalIgnoreCase)
            .OrderBy(v => v.Alias)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<AddonPricePreviewDto?> PreviewAddonPriceAsync(
        Guid variantId,
        AddonPricePreviewRequestDto request,
        CancellationToken cancellationToken = default)
    {
        var allowedProductRootIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        using var scope = efCoreScopeProvider.CreateScope();

        var result = await scope.ExecuteWithContextAsync(async db =>
        {
            // ProductOptions are JSON-backed on ProductRoot, so only ProductRoot can be included.
            var variant = await db.Products
                .AsNoTracking()
                .Include(p => p.ProductRoot)
                .FirstOrDefaultAsync(p => p.Id == variantId, cancellationToken);

            if (variant == null ||
                (allowedProductRootIds != null && !allowedProductRootIds.Contains(variant.ProductRootId)))
            {
                return null;
            }

            var basePrice = variant.GetEffectiveSalePricing().EffectivePrice;
            var addonsTotal = 0m;

            // Calculate addon total from selected add-on values
            if (request.SelectedAddons.Count > 0)
            {
                var addonOptions = variant.ProductRoot?.ProductOptions
                    .Where(po => !po.IsVariant)
                    .ToList() ?? [];

                foreach (var selectedAddon in request.SelectedAddons)
                {
                    var option = addonOptions.FirstOrDefault(o => o.Id == selectedAddon.OptionId);
                    var value = option?.ProductOptionValues.FirstOrDefault(v => v.Id == selectedAddon.ValueId);
                    if (value != null)
                    {
                        addonsTotal += value.PriceAdjustment;
                    }
                }
            }

            return new AddonPricePreviewDto
            {
                BasePrice = basePrice,
                AddonsTotal = addonsTotal,
                TotalPrice = basePrice + addonsTotal
            };
        });

        scope.Complete();
        return result;
    }

    private async Task ApplyProductRootTagsAsync(
        MerchelloDbContext db,
        ProductRoot productRoot,
        List<string> rawTags,
        bool persistToDbContext,
        CancellationToken cancellationToken)
    {
        var desired = ProductCatalogOpsService.NormalizeDistinctTags(rawTags);
        var desiredNormalizedSet = desired
            .Select(t => t.Normalized)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Remove links no longer desired
        var linksToRemove = productRoot.ProductRootTags
            .Where(prt => prt.ProductTag == null || !desiredNormalizedSet.Contains(prt.ProductTag.NormalizedName))
            .ToList();
        foreach (var link in linksToRemove)
        {
            productRoot.ProductRootTags.Remove(link);
            if (persistToDbContext)
            {
                db.ProductRootTags.Remove(link);
            }
        }

        if (desired.Count == 0)
        {
            return;
        }

        var normalizedKeys = desired.Select(t => t.Normalized).ToList();
        var existingTagsQuery = db.ProductTags
            .Where(t => normalizedKeys.Contains(t.NormalizedName));
        var existingTags = persistToDbContext
            ? await existingTagsQuery.ToListAsync(cancellationToken)
            : await existingTagsQuery.AsNoTracking().ToListAsync(cancellationToken);

        var tagsByNormalized = existingTags.ToDictionary(t => t.NormalizedName, StringComparer.OrdinalIgnoreCase);
        var currentTagIds = productRoot.ProductRootTags.Select(prt => prt.ProductTagId).ToHashSet();

        foreach (var (display, normalized) in desired)
        {
            if (!tagsByNormalized.TryGetValue(normalized, out var tag))
            {
                tag = _tagFactory.Create(display);
                if (persistToDbContext)
                {
                    db.ProductTags.Add(tag);
                }

                tagsByNormalized[normalized] = tag;
            }

            if (currentTagIds.Add(tag.Id))
            {
                var link = _tagFactory.CreateLink(productRoot.Id, tag.Id);
                link.ProductTag = tag;
                productRoot.ProductRootTags.Add(link);
                if (persistToDbContext)
                {
                    db.ProductRootTags.Add(link);
                }
            }
        }
    }

    private Task<HashSet<Guid>?> GetActiveStoreAllowedProductRootIdsAsync(CancellationToken cancellationToken) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, cancellationToken);

    private Task<HashSet<Guid>?> GetActiveStoreAllowedWarehouseIdsAsync(CancellationToken cancellationToken) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);

    private async Task<bool> IsProductRootAllowedInActiveStoreAsync(Guid productRootId, CancellationToken cancellationToken)
    {
        var allowedIds = await GetActiveStoreAllowedProductRootIdsAsync(cancellationToken);
        return allowedIds == null || allowedIds.Contains(productRootId);
    }

    private async Task PublishProductSavedNotificationByIdAsync(
        Guid productRootId,
        CancellationToken cancellationToken,
        IDictionary<string, object>? state = null)
    {
        ProductRoot? savedRoot;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            savedRoot = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.Products)
                    .FirstOrDefaultAsync(pr => pr.Id == productRootId, cancellationToken));
            scope.Complete();
        }

        if (savedRoot != null)
        {
            var savedNotification = new ProductSavedNotification(savedRoot);
            if (state != null)
            {
                foreach (var kvp in state)
                {
                    savedNotification.State[kvp.Key] = kvp.Value;
                }
            }

            await notificationPublisher.PublishAsync(
                savedNotification,
                cancellationToken);
        }
    }

    #endregion
}

// Temporary compatibility: remove once legacy using directive is cleaned.



