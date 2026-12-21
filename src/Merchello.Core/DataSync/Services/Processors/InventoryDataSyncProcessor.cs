using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

public class InventoryDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IProductService productService,
    IWarehouseService warehouseService,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory recordFactory,
    ILogger<InventoryDataSyncProcessor> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor
{
    public DataSyncEntityType EntityType => DataSyncEntityType.Inventory;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;

        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .ToList();

        var warehouses = await warehouseService.GetWarehouses(ct);
        var allowedWarehouseIds = warehouses.Select(w => w.Id).ToHashSet();
        var warehousesByName = warehouses
            .Where(w => !string.IsNullOrWhiteSpace(w.Name))
            .GroupBy(w => w.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Id, StringComparer.OrdinalIgnoreCase);

        var defaultWarehouseId = opts.DefaultWarehouseId.HasValue && allowedWarehouseIds.Contains(opts.DefaultWarehouseId.Value)
            ? opts.DefaultWarehouseId.Value
            : warehouses.FirstOrDefault()?.Id;
        if (!defaultWarehouseId.HasValue)
        {
            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                "no_warehouse_configured", "No warehouse is configured in Merchello. Create a warehouse before importing inventory."));
            return result;
        }

        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(ct);

        // Preload SKU -> (ProductId, ProductRootId, ExistingWarehouseStockSnapshots, ExistingPackages)
        Dictionary<string, InventorySkuSnapshot> skuLookup;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            skuLookup = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.Products.AsNoTracking()
                    .Include(p => p.ProductWarehouses)
                    .Include(p => p.ProductRoot)
                    .Where(p => p.Sku != null && p.Sku != "");

                if (allowedProductRootIds != null)
                {
                    query = allowedProductRootIds.Count == 0
                        ? query.Where(_ => false)
                        : query.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
                }

                var products = await query
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        Sku = p.Sku!,
                        VariantPackages = p.PackageConfigurations,
                        RootDefaultPackages = p.ProductRoot.DefaultPackageConfigurations,
                        Stocks = p.ProductWarehouses.Select(pw => new
                        {
                            pw.WarehouseId,
                            pw.Stock,
                            pw.TrackStock,
                            pw.ReorderPoint,
                            pw.ReorderQuantity
                        }).ToList()
                    })
                    .ToListAsync(ct);

                var dict = new Dictionary<string, InventorySkuSnapshot>(StringComparer.OrdinalIgnoreCase);
                foreach (var p in products)
                {
                    dict.TryAdd(p.Sku, new InventorySkuSnapshot(
                        p.Id,
                        p.ProductRootId,
                        p.Stocks.ToDictionary(s => s.WarehouseId, s => (s.Stock, s.TrackStock, s.ReorderPoint, s.ReorderQuantity)),
                        p.VariantPackages?.Select(ClonePackageDto).ToList() ?? [],
                        p.RootDefaultPackages?.Select(ClonePackageDto).ToList() ?? []));
                }

                return dict;
            });
            scope.Complete();
        }

        var ensuredRootWarehouses = new HashSet<(Guid RootId, Guid WarehouseId)>();

        for (var i = 0; i < mappedRows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = mappedRows[i];
            var sku = row.Get("Sku");

            if (string.IsNullOrWhiteSpace(sku))
            {
                result.ItemsSkipped++;
                result.ItemsProcessed = i + 1;
                continue;
            }

            if (!skuLookup.TryGetValue(sku, out var productInfo))
            {
                result.ItemsSkipped++;
                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                    "inventory_sku_not_found",
                    $"SKU '{sku}' was not found in the Merchello catalog and was skipped.",
                    row.RowNumber, sku, field: "Sku", rawValue: sku));
                result.ItemsProcessed = i + 1;
                continue;
            }

            var locationName = row.Get("Location");
            var warehouseId = ResolveWarehouseId(locationName, opts, warehousesByName, allowedWarehouseIds, defaultWarehouseId.Value);

            var stockQty = opts.InventoryStockSource == DataSyncInventoryStockSource.OnHand
                ? (row.GetInt("OnHand") ?? row.GetInt("Available"))
                : (row.GetInt("Available") ?? row.GetInt("OnHand"));

            if (!stockQty.HasValue)
            {
                result.ItemsSkipped++;
                result.ItemsProcessed = i + 1;
                continue;
            }

            try
            {
                if (ensuredRootWarehouses.Add((productInfo.ProductRootId, warehouseId)))
                {
                    await warehouseService.AddWarehouseToProductRoot(new AddWarehouseToProductRootParameters
                    {
                        ProductRootId = productInfo.ProductRootId,
                        WarehouseId = warehouseId,
                        PriorityOrder = 1
                    }, ct);
                }

                var hasPrev = productInfo.WarehouseStocks.TryGetValue(warehouseId, out var prevSnapshot);
                var previousStock = hasPrev ? prevSnapshot.Stock : 0;
                var previousTrackStock = hasPrev ? prevSnapshot.TrackStock : true;
                int? previousReorderPoint = hasPrev ? prevSnapshot.ReorderPoint : null;
                int? previousReorderQuantity = hasPrev ? prevSnapshot.ReorderQuantity : null;
                var clampedStock = Math.Max(0, stockQty.Value);

                var dimUnit = row.Get("PackedDimensionUnit");
                var len = DataSyncHelpers.ConvertDimensionToCm(row.GetDecimal("PackedLength"), dimUnit);
                var wid = DataSyncHelpers.ConvertDimensionToCm(row.GetDecimal("PackedWidth"), dimUnit);
                var hgt = DataSyncHelpers.ConvertDimensionToCm(row.GetDecimal("PackedHeight"), dimUnit);
                var packages = MergePackageDimensionsPreservingWeight(
                    productInfo.VariantPackages,
                    productInfo.RootDefaultPackages,
                    len,
                    wid,
                    hgt);

                var hsCode = DataSyncHelpers.Truncate(row.Get("HsCode"), 10);

                // Update stock strictly via IProductService.UpdateVariant (never direct ProductWarehouse.Stock mutation)
                // preserving existing ReorderPoint, ReorderQuantity, and existing package weights/extra packages.
                var updateRes = await productService.UpdateVariant(productInfo.ProductRootId, productInfo.ProductId, new UpdateVariantDto
                {
                    HsCode = !string.IsNullOrWhiteSpace(hsCode) ? hsCode : null,
                    PackageConfigurations = packages,
                    WarehouseStock =
                    [
                        new UpdateWarehouseStockDto
                        {
                            WarehouseId = warehouseId,
                            Stock = clampedStock,
                            TrackStock = true,
                            ReorderPoint = previousReorderPoint,
                            ReorderQuantity = previousReorderQuantity
                        }
                    ]
                }, ct);

                if (updateRes.Success)
                {
                    if (packages != null)
                    {
                        productInfo.VariantPackages = packages;
                    }
                    productInfo.WarehouseStocks[warehouseId] = (clampedStock, true, previousReorderPoint, previousReorderQuantity);
                    result.ItemsUpdated++;
                    // The trailing segment is the level this run imported: a revert only restores the before-image
                    // while the row still holds that value (see DataSyncService.RevertRunAsync).
                    var record = recordFactory.Create(
                        context.Run.Id,
                        "InventoryStock",
                        productInfo.ProductId,
                        DataSyncRecordAction.Updated,
                        $"stock:{productInfo.ProductRootId:N}:{warehouseId:N}:{previousStock}:{(previousTrackStock ? 1 : 0)}:{previousReorderPoint?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}:{previousReorderQuantity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}:{clampedStock.ToString(CultureInfo.InvariantCulture)}");
                    result.Records.Add(record);
                    context.SharedRecords.Add(record);
                }
                else
                {
                    result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                        "inventory_update_failed",
                        $"Failed updating inventory for SKU '{sku}': {string.Join("; ", updateRes.Messages.Select(m => m.Message))}",
                        row.RowNumber, sku));
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Inventory import failed for SKU '{Sku}'", sku);
                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                    "inventory_import_exception", $"Failed to import inventory for SKU '{sku}': {ex.Message}", row.RowNumber, sku));
            }

            result.ItemsProcessed = i + 1;

            if (context.ReportProgressAsync != null && (i % 20 == 0 || i == mappedRows.Count - 1))
            {
                await context.ReportProgressAsync(new DataSyncProgressUpdate
                {
                    RunId = context.Run.Id,
                    EntityType = DataSyncEntityType.Inventory,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Running,
                    StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                    StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                    Stage = $"Updating stock {i + 1}/{mappedRows.Count}",
                    ProcessedItems = result.ItemsProcessed,
                    TotalItems = mappedRows.Count,
                    CreatedCount = result.ItemsCreated,
                    UpdatedCount = result.ItemsUpdated,
                    SkippedCount = result.ItemsSkipped,
                    WarningCount = result.WarningCount,
                    ErrorCount = result.ErrorCount
                }, ct);
            }
        }

        return result;
    }

    internal int ExportBatchSize { get; set; } = 500;

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var headers = BuildExportHeaders();
        var rows = new List<Dictionary<string, string?>>();
        var itemCounter = new int[1];

        await foreach (var row in StreamExportRowsAsync(itemCounter, cancellationToken))
        {
            rows.Add((Dictionary<string, string?>)row);
        }

        return (itemCounter[0], headers, rows);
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

    private static string[] BuildExportHeaders() =>
        ["Handle", "Title", "SKU", "HS Code", "Location", "Available", "On hand", "Committed"];

    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> StreamExportRowsAsync(
        int[] itemCounter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(cancellationToken);
        var allowedWarehouseIds = await ResolveAllowedWarehouseIdsAsync(cancellationToken);
        if ((allowedProductRootIds != null && allowedProductRootIds.Count == 0) ||
            (allowedWarehouseIds != null && allowedWarehouseIds.Count == 0))
        {
            yield break;
        }

        var batchSize = Math.Max(1, ExportBatchSize);
        (Guid ProductId, Guid WarehouseId)? lastKey = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<InventoryExportBatchRow> batch;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                batch = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = db.ProductWarehouses.AsNoTracking();
                    if (allowedProductRootIds != null)
                    {
                        query = query.Where(pw => allowedProductRootIds.Contains(pw.Product.ProductRootId));
                    }

                    if (allowedWarehouseIds != null)
                    {
                        query = query.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId));
                    }

                    if (lastKey.HasValue)
                    {
                        var lastProductId = lastKey.Value.ProductId;
                        var lastWarehouseId = lastKey.Value.WarehouseId;
                        query = query.Where(pw =>
                            pw.ProductId.CompareTo(lastProductId) > 0 ||
                            (pw.ProductId == lastProductId && pw.WarehouseId.CompareTo(lastWarehouseId) > 0));
                    }

                    return await query
                        .OrderBy(pw => pw.ProductId)
                        .ThenBy(pw => pw.WarehouseId)
                        .Take(batchSize)
                        .Select(pw => new InventoryExportBatchRow(
                            pw.ProductId,
                            pw.WarehouseId,
                            pw.Product.ProductRoot.RootUrl ?? pw.Product.ProductRoot.RootName,
                            pw.Product.ProductRoot.RootName,
                            pw.Product.Sku,
                            pw.Product.HsCode,
                            pw.Warehouse.Name,
                            pw.Stock,
                            pw.ReservedStock))
                        .ToListAsync(cancellationToken);
                });
                scope.Complete();
            }

            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var item in batch)
            {
                itemCounter[0]++;
                yield return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["Handle"] = item.Handle,
                    ["Title"] = item.Title,
                    ["SKU"] = item.Sku,
                    ["HS Code"] = item.HsCode,
                    ["Location"] = item.WarehouseName,
                    ["Available"] = Math.Max(0, item.Stock - item.ReservedStock).ToString(CultureInfo.InvariantCulture),
                    ["On hand"] = item.Stock.ToString(CultureInfo.InvariantCulture),
                    ["Committed"] = item.ReservedStock.ToString(CultureInfo.InvariantCulture)
                };
            }

            var tail = batch[^1];
            lastKey = (tail.ProductId, tail.WarehouseId);
            if (batch.Count < batchSize)
            {
                yield break;
            }
        }
    }

    private sealed record InventoryExportBatchRow(
        Guid ProductId,
        Guid WarehouseId,
        string? Handle,
        string? Title,
        string? Sku,
        string? HsCode,
        string? WarehouseName,
        int Stock,
        int ReservedStock);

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

    private static ProductPackageDto ClonePackageDto(ProductPackage package) =>
        new()
        {
            Weight = package.Weight,
            LengthCm = package.LengthCm,
            WidthCm = package.WidthCm,
            HeightCm = package.HeightCm
        };

    private static List<ProductPackageDto>? MergePackageDimensionsPreservingWeight(
        List<ProductPackageDto> existingVariantPackages,
        List<ProductPackageDto> rootDefaultPackages,
        decimal? lengthCm,
        decimal? widthCm,
        decimal? heightCm)
    {
        if (!lengthCm.HasValue && !widthCm.HasValue && !heightCm.HasValue)
        {
            return null;
        }

        if (existingVariantPackages.Count > 0)
        {
            var merged = existingVariantPackages
                .Select(p => new ProductPackageDto
                {
                    Weight = p.Weight,
                    LengthCm = p.LengthCm,
                    WidthCm = p.WidthCm,
                    HeightCm = p.HeightCm
                })
                .ToList();

            var first = merged[0];
            merged[0] = new ProductPackageDto
            {
                Weight = first.Weight > 0m ? first.Weight : (rootDefaultPackages.FirstOrDefault()?.Weight ?? first.Weight),
                LengthCm = lengthCm ?? first.LengthCm,
                WidthCm = widthCm ?? first.WidthCm,
                HeightCm = heightCm ?? first.HeightCm
            };
            return merged;
        }

        if (rootDefaultPackages.Count > 0)
        {
            var merged = rootDefaultPackages
                .Select(p => new ProductPackageDto
                {
                    Weight = p.Weight,
                    LengthCm = p.LengthCm,
                    WidthCm = p.WidthCm,
                    HeightCm = p.HeightCm
                })
                .ToList();

            var firstRoot = merged[0];
            merged[0] = new ProductPackageDto
            {
                Weight = firstRoot.Weight,
                LengthCm = lengthCm ?? firstRoot.LengthCm,
                WidthCm = widthCm ?? firstRoot.WidthCm,
                HeightCm = heightCm ?? firstRoot.HeightCm
            };
            return merged;
        }

        return
        [
            new ProductPackageDto
            {
                Weight = 0m,
                LengthCm = lengthCm,
                WidthCm = widthCm,
                HeightCm = heightCm
            }
        ];
    }

    private sealed class InventorySkuSnapshot(
        Guid productId,
        Guid productRootId,
        Dictionary<Guid, (int Stock, bool TrackStock, int? ReorderPoint, int? ReorderQuantity)> warehouseStocks,
        List<ProductPackageDto> variantPackages,
        List<ProductPackageDto> rootDefaultPackages)
    {
        public Guid ProductId { get; } = productId;
        public Guid ProductRootId { get; } = productRootId;
        public Dictionary<Guid, (int Stock, bool TrackStock, int? ReorderPoint, int? ReorderQuantity)> WarehouseStocks { get; } = warehouseStocks;
        public List<ProductPackageDto> VariantPackages { get; set; } = variantPackages;
        public List<ProductPackageDto> RootDefaultPackages { get; } = rootDefaultPackages;
    }

    private Task<HashSet<Guid>?> ResolveAllowedProductRootIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

    private Task<HashSet<Guid>?> ResolveAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
}
