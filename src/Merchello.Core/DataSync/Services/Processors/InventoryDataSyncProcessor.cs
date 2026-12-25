using System.Globalization;
using System.Runtime.CompilerServices;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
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
    IMerchelloMultiStoreService? multiStoreService = null) : IDataSyncEntityProcessor, IDataSyncImportPlanner
{
    public DataSyncEntityType EntityType => DataSyncEntityType.Inventory;

    /// <summary>
    /// The stock figure at the time of the export. An unedited figure is recognised by it, however much was sold since.
    /// </summary>
    internal const string ExportedOnHandHeader = "Merchello On Hand At Export";
    internal const string VariantIdHeader = "Merchello Variant ID";
    internal const string WarehouseIdHeader = "Merchello Warehouse ID";

    private const string StockRecordKind = "InventoryStock";
    private const string FiguresDisagreeCode = "inventory_figures_disagree";
    private const string FigureOutOfRangeCode = "inventory_figure_out_of_range";
    private const string UnknownWarehouseCode = "inventory_warehouse_not_identified";
    private const int MaxStockWriteAttempts = 5;

    public async Task<DataSyncImportPlan> PlanImportAsync(
        PlanDataSyncImportParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var plan = new DataSyncImportPlan { UpdateMode = parameters.Options.UpdateMode, WillUpdateCount = 0, WillSkipCount = 0 };
        var catalog = await LoadCatalogAsync(cancellationToken);
        if (catalog == null)
        {
            return plan;
        }

        var ambiguous = 0;
        var warehouseProblems = new List<InventoryRowProblem>();
        var figureProblems = new List<InventoryRowProblem>();
        var rows = FindVariants(parameters.Document.Rows.Select(r => new DataSyncMappedRow(r, parameters.TargetToSourceMap)), catalog);
        await LoadEarlierImportsAsync(rows, cancellationToken);
        foreach (var row in rows)
        {
            var change = ReadRow(row, catalog, parameters.Options, plan);
            if (change.Problem == null && change.HasContent)
            {
                plan.WillUpdateCount++;
            }
            else
            {
                plan.WillSkipCount++;
            }

            ambiguous += change.Problem is { Code: "inventory_sku_ambiguous" or "inventory_location_ambiguous" } ? 1 : 0;
            if (change.Problem is { Code: FiguresDisagreeCode or FigureOutOfRangeCode or "inventory_rows_disagree" } problem)
            {
                figureProblems.Add(problem);
            }
            else if (change.Problem is { Code: UnknownWarehouseCode } warehouseProblem)
            {
                warehouseProblems.Add(warehouseProblem);
            }
        }

        if (warehouseProblems.Count > 0)
        {
            plan.AddWarning($"{warehouseProblems.Count} row(s) do not say which warehouse they are for and will be skipped. {warehouseProblems[0].Message}");
        }

        if (ambiguous > 0)
        {
            plan.AddWarning($"{ambiguous} row(s) fit more than one variant or warehouse and will be skipped. Use the \"{VariantIdHeader}\" and \"{WarehouseIdHeader}\" columns of a new export to tell them apart.");
        }

        const int shown = 5;
        foreach (var problem in figureProblems.Take(shown))
        {
            plan.AddWarning(problem.Message);
        }

        if (figureProblems.Count > shown)
        {
            plan.AddWarning($"{figureProblems.Count - shown} more row(s) have stock figures that cannot be used.");
        }

        return plan;
    }

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var plan = context.Plan;

        var catalog = await LoadCatalogAsync(ct);
        if (catalog == null)
        {
            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                "no_warehouse_configured", "No warehouse is configured in Merchello. Create a warehouse before importing inventory."));
            return result;
        }

        var mappedRows = FindVariants(context.Document.Rows.Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap)), catalog);
        await LoadEarlierImportsAsync(mappedRows, ct);
        for (var i = 0; i < mappedRows.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var row = mappedRows[i].Row;
            var change = ReadRow(mappedRows[i], catalog, context.Options, plan);
            var label = row.Get("Sku") ?? change.Variant?.ProductId.ToString() ?? $"row {row.RowNumber}";

            if (change.Problem is { } problem)
            {
                result.ItemsSkipped++;
                result.Issues.Add(issueFactory.Create(context.Run.Id, problem.IsError ? DataSyncIssueSeverity.Error : DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                    problem.Code, problem.Message, row.RowNumber, label, field: problem.Field, rawValue: row.Get(problem.Field)));
            }
            else if (!change.HasContent)
            {
                result.ItemsSkipped++;
            }
            else
            {
                try
                {
                    if (await ApplyChangeAsync(change, context, result, row.RowNumber, label, ct))
                    {
                        result.ItemsUpdated++;
                    }
                    else
                    {
                        result.ItemsSkipped++;
                    }
                }
                catch (Exception ex) when (DatabaseCancellation.IsCausedBy(ex, ct))
                {
                    throw;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Inventory import failed for '{Sku}'", label);
                    result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                        "inventory_import_exception", $"Failed to import inventory for SKU '{label}': {ex.Message}", row.RowNumber, label));
                }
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

    /// <summary>
    /// Writes one row. Returns false when nothing could be saved.
    /// </summary>
    private async Task<bool> ApplyChangeAsync(
        InventoryRowChange change,
        DataSyncProcessingContext context,
        DataSyncProcessingResult result,
        int rowNumber,
        string label,
        CancellationToken ct)
    {
        var variant = change.Variant!;
        var known = variant.Stocks.GetValueOrDefault(change.WarehouseId);
        var writesStockRow = change.NewOnHand.HasValue || change.TrackStock.HasValue;

        if (writesStockRow && variant.LinkedWarehouseIds.Add(change.WarehouseId))
        {
            await warehouseService.AddWarehouseToProductRoot(new AddWarehouseToProductRootParameters
            {
                ProductRootId = variant.ProductRootId,
                WarehouseId = change.WarehouseId,
                PriorityOrder = 1
            }, ct);
        }

        var stockBefore = known?.Stock ?? 0;
        var stockAfter = change.NewOnHand is { } figure
            ? change.ExportedOnHand.HasValue || known == null ? figure : DataSyncHelpers.AddStockDifference(known.Stock, known.ImportedStock, figure)
            : stockBefore;
        var expected = change.ExportedOnHand ?? known?.Stock;
        var wasStockMoved = false;

        if (writesStockRow || change.HasProductChange)
        {
            // Strictly via IProductService.UpdateVariant, which logs the movement and never touches reserved stock,
            // reorder settings or anything else that is left out here
            for (var attempt = 1; ; attempt++)
            {
                var updateRes = await productService.UpdateVariant(variant.ProductRootId, variant.ProductId, new UpdateVariantDto
                {
                    HsCode = change.HsCode,
                    PackageConfigurations = change.Packages,
                    WarehouseStock = writesStockRow
                        ?
                        [
                            new UpdateWarehouseStockDto
                            {
                                WarehouseId = change.WarehouseId,
                                Stock = change.NewOnHand.HasValue ? stockAfter : null,
                                ExpectedStock = change.NewOnHand.HasValue ? expected : null,
                                TrackStock = change.TrackStock
                            }
                        ]
                        : null
                }, ct);

                if (updateRes.Success)
                {
                    break;
                }

                if (updateRes.Messages.OfType<StockConflictMessage>().FirstOrDefault()?.Conflict is not { } conflict ||
                    attempt >= MaxStockWriteAttempts)
                {
                    context.Plan.SetNotSaved(variant.ProductId);
                    result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                        "inventory_update_failed",
                        $"Failed updating inventory for SKU '{label}': {string.Join("; ", updateRes.Messages.Select(m => m.Message))}",
                        rowNumber, label));
                    return false;
                }

                if (change.ExportedOnHand.HasValue)
                {
                    wasStockMoved = true;
                    result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                        "inventory_stock_moved",
                        $"Stock for SKU '{label}' changed from {change.ExportedOnHand} to {conflict.LiveStock} since the file was exported, so {change.NewOnHand} was not saved. " +
                        $"Export again. To set the figure anyway, clear the \"{ExportedOnHandHeader}\" cell" +
                        (change.UneditedFigure == null ? "." : $" and the \"{change.UneditedFigure}\" cell, which you did not change."),
                        rowNumber, label));
                    if (!change.TrackStock.HasValue && !change.HasProductChange)
                    {
                        return false;
                    }

                    change = change with { NewOnHand = null };
                    stockBefore = stockAfter = conflict.LiveStock;
                    writesStockRow = change.TrackStock.HasValue;
                    continue;
                }

                // Units sold or received while the import runs stay counted: apply the same difference to the live figure
                stockBefore = conflict.LiveStock;
                stockAfter = DataSyncHelpers.AddStockDifference(conflict.LiveStock, known?.ImportedStock ?? 0, change.NewOnHand!.Value);
                expected = conflict.LiveStock;
            }
        }

        if (change.NewOnHand.HasValue || change.TrackStock.HasValue)
        {
            variant.Stocks[change.WarehouseId] = new InventoryStockSnapshot(
                stockAfter, change.NewOnHand ?? known?.ImportedStock ?? 0, known?.ReservedStock ?? 0,
                change.TrackStock ?? known?.TrackStock ?? true, known?.ReorderPoint, known?.ReorderQuantity);
        }

        if (change.TrackStock.HasValue || (change.HasQuantity && !wasStockMoved))
        {
            // The trailing segments are the level and the tracking after this run: a revert only restores the before-image
            // while the row still holds them (see DataSyncService.RevertRunAsync).
            var wasTracked = known?.TrackStock ?? true;
            var record = recordFactory.Create(
                context.Run.Id,
                StockRecordKind,
                variant.ProductId,
                DataSyncRecordAction.Updated,
                $"stock:{variant.ProductRootId:N}:{change.WarehouseId:N}:{stockBefore}:{(wasTracked ? 1 : 0)}:{known?.ReorderPoint?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}:{known?.ReorderQuantity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}:{stockAfter.ToString(CultureInfo.InvariantCulture)}:{(change.TrackStock ?? wasTracked ? 1 : 0)}");
            result.Records.Add(record);
            context.SharedRecords.Add(record);
        }

        return true;
    }

    /// <summary>
    /// Finds the variant of each row. The ID of our own export decides, unless the row has the SKU of another variant.
    /// </summary>
    private static List<InventoryRow> FindVariants(IEnumerable<DataSyncMappedRow> rows, InventoryCatalog catalog)
    {
        var found = rows.Select(r => FindVariant(r, catalog)).ToList();
        var rowsByVariant = found.Where(r => r.Variant != null)
            .GroupBy(r => r.Variant!.ProductId)
            .ToDictionary(g => g.Key, g => g.Select(r => r.Row).ToList());
        return found.Select(r => r.Variant == null ? r : r with { RowsOfVariant = rowsByVariant[r.Variant.ProductId] }).ToList();
    }

    private static InventoryRow FindVariant(DataSyncMappedRow row, InventoryCatalog catalog)
    {
        var sku = row.Get("Sku");
        if (Guid.TryParse(row.Get("VariantId") ?? row.GetFromColumn(VariantIdHeader), out var variantId) &&
            catalog.VariantsById.TryGetValue(variantId, out var exported) &&
            (sku == null || DataSyncCellComparer.SameText(sku, exported.Sku)))
        {
            return new InventoryRow(row, exported, IsExportedVariant: true);
        }

        if (sku == null)
        {
            var hasFigures = row.Get("Available") != null || row.Get("OnHand") != null;
            return new InventoryRow(row, Problem: hasFigures
                ? new InventoryRowProblem("inventory_sku_missing", "Sku", $"Row {row.RowNumber} has no SKU and no \"{VariantIdHeader}\" that exists, so it was skipped.")
                : null);
        }

        var candidates = catalog.VariantsBySku.GetValueOrDefault(sku) ?? [];
        if (candidates.Count > 1)
        {
            var handle = row.Get("Handle");
            candidates = candidates.Where(c => DataSyncCellComparer.SameText(handle, c.Handle)).ToList() is { Count: 1 } byHandle
                ? byHandle
                : candidates;
        }

        return candidates.Count switch
        {
            0 => new InventoryRow(row, Problem: new InventoryRowProblem("inventory_sku_not_found", "Sku",
                $"SKU '{sku}' was not found in the Merchello catalog and was skipped.")),
            1 => new InventoryRow(row, candidates[0]),
            _ => new InventoryRow(row, Problem: new InventoryRowProblem("inventory_sku_ambiguous", "Sku",
                $"{candidates.Count} variants have SKU '{sku}', so the row was skipped. Export the inventory again and use the \"{VariantIdHeader}\" column."))
        };
    }

    /// <summary>
    /// Finds the warehouse of a row. A row that does not say it is an error: stock must not end up in another warehouse.
    /// </summary>
    private static (Guid WarehouseId, bool IsExportedWarehouse, InventoryRowProblem? Problem) FindWarehouse(
        DataSyncMappedRow row,
        InventoryCatalog catalog,
        DataSyncImportOptionsDto options)
    {
        var location = row.Get("Location");
        var exportedId = Guid.TryParse(row.Get("WarehouseId") ?? row.GetFromColumn(WarehouseIdHeader), out var parsedId) && catalog.WarehouseNames.ContainsKey(parsedId)
            ? parsedId
            : (Guid?)null;
        if (location != null && options.LocationWarehouseMap.TryGetValue(location, out var mappedId) && catalog.WarehouseNames.ContainsKey(mappedId))
        {
            return (mappedId, mappedId == exportedId, null);
        }

        var matches = location == null
            ? []
            : catalog.WarehouseNames.Where(w => DataSyncCellComparer.SameText(location, w.Value) || string.Equals(w.Value?.Trim(), location, StringComparison.OrdinalIgnoreCase))
                .Select(w => w.Key)
                .ToList();
        if (exportedId is { } id)
        {
            // No other warehouse has the name, so the location is blank or the warehouse was renamed after the export
            return matches.Count == 0 || matches.Contains(id)
                ? (id, true, null)
                : (default, false, new InventoryRowProblem(UnknownWarehouseCode, "Location",
                    $"Row {row.RowNumber}: the location is '{location}', but \"{WarehouseIdHeader}\" is the ID of '{catalog.WarehouseNames[id]}', so the row was skipped. Correct one of the two, or clear the ID.",
                    IsError: true));
        }

        if (matches.Count == 1)
        {
            return (matches[0], false, null);
        }

        if (matches.Count > 1)
        {
            return (default, false, new InventoryRowProblem("inventory_location_ambiguous", "Location",
                $"{matches.Count} warehouses are named '{location}', so the row was skipped. Match the location to a warehouse in the import options."));
        }

        var hasWarehouseColumn = row.HasColumn("Location") || row.HasColumn("WarehouseId") || row.HasRawColumn(WarehouseIdHeader);
        var defaultId = options.DefaultWarehouseId is { } chosen && catalog.WarehouseNames.ContainsKey(chosen)
            ? chosen
            : !hasWarehouseColumn && catalog.WarehouseNames.Count == 1 ? catalog.WarehouseNames.Keys.Single() : (Guid?)null;
        return defaultId.HasValue
            ? (defaultId.Value, false, null)
            : (default, false, new InventoryRowProblem(UnknownWarehouseCode, "Location",
                $"Row {row.RowNumber}: " +
                (location == null ? "the row does not say which warehouse the stock is in" : $"there is no warehouse named '{location}'") +
                ", so it was skipped. Fill in the location, match it to a warehouse, or choose a default warehouse in the import options.",
                IsError: true));
    }

    /// <summary>
    /// Works out what one row changes. The preview and the import both use this.
    /// </summary>
    private static InventoryRowChange ReadRow(
        InventoryRow inventoryRow,
        InventoryCatalog catalog,
        DataSyncImportOptionsDto options,
        DataSyncImportPlan plan)
    {
        var row = inventoryRow.Row;
        if (inventoryRow.Variant is not { } variant)
        {
            return new InventoryRowChange { Problem = inventoryRow.Problem };
        }

        // A variant has a row for each warehouse, and all of them repeat its HS code and sizes
        var changes = new DataSyncRowChanges(row, plan, variant.ProductId, inventoryRow.RowsOfVariant);
        var hasQuantity = row.GetInt("Available").HasValue || row.GetInt("OnHand").HasValue;
        var (warehouseId, isExportedWarehouse, warehouseProblem) = FindWarehouse(row, catalog, options);
        if (warehouseProblem != null && (hasQuantity || row.GetBool("Tracked").HasValue))
        {
            return new InventoryRowChange { Variant = variant, Problem = warehouseProblem };
        }

        // Two rows for the same stock cannot both be right. Our exports have one row, so one of them was edited. In a file of
        // another system, the last one is the newest. A row without a figure says nothing about the stock.
        var rowsOfStock = inventoryRow.RowsOfVariant
            .Where(r => FindWarehouse(r, catalog, options) is { Problem: null } other && other.WarehouseId == warehouseId)
            .ToList();
        var contradiction = rowsOfStock.LastOrDefault(r => r != row && HasOtherFigure(r));
        if (contradiction != null && IsOwnExport(row))
        {
            return new InventoryRowChange
            {
                Variant = variant,
                Problem = new InventoryRowProblem("inventory_rows_disagree", "Sku",
                    $"Rows {Math.Min(row.RowNumber, contradiction.RowNumber)} and {Math.Max(row.RowNumber, contradiction.RowNumber)} are about the same stock, but have different figures, so both were skipped. Remove one of them or make them the same.",
                    IsError: true)
            };
        }

        var stock = variant.Stocks.GetValueOrDefault(warehouseId);
        var exportedOnHand = inventoryRow.IsExportedVariant && isExportedWarehouse ? ReadExportedOnHand(row) : null;

        // Rows that repeat the figures are one change. Only the first can be compared with the stock as it was, best of all
        // the one that has the stock at export; the others would be read against the new stock. A row without a figure repeats
        // nothing, and may not even have a warehouse. A figure that only another of the rows has counts as well.
        var isRepeated = hasQuantity && IsOwnExport(row) && rowsOfStock
            .Where(r => r.GetInt("OnHand").HasValue || r.GetInt("Available").HasValue)
            .OrderByDescending(HasExportedStock)
            .ThenBy(r => r.RowNumber)
            .First() != row;
        var isReplaced = contradiction?.RowNumber > row.RowNumber;
        if (isReplaced)
        {
            plan.AddWarning($"Rows {row.RowNumber} and {contradiction!.RowNumber} are about the same stock, but have different figures. The figures of the last row are used.");
        }

        var (newOnHand, uneditedFigure, figureProblem) = isReplaced || isRepeated
            ? default
            : ReadOnHand(row, Figure("OnHand"), Figure("Available"), stock, exportedOnHand, options.InventoryStockSource, variant.EarlierImports.GetValueOrDefault(warehouseId));
        if (newOnHand == stock?.Stock && newOnHand == stock?.ImportedStock)
        {
            // An earlier import of the file already stored the figure
            newOnHand = null;
        }

        if (figureProblem != null)
        {
            return new InventoryRowChange { Variant = variant, Problem = figureProblem };
        }

        // Each warehouse has its own setting, so the rows of the others say nothing about it. The last filled cell counts.
        var trackStock = rowsOfStock.Select(r => r.GetBool("Tracked")).LastOrDefault(t => t.HasValue);
        if (trackStock == stock?.TrackStock)
        {
            trackStock = null;
        }

        if (isReplaced || (stock == null && !hasQuantity))
        {
            // A new stock row needs a figure. "Tracked" alone must not create one with stock 0.
            trackStock = null;
        }

        var hsCode = changes.Text("HsCode", variant.HsCode, 10);
        var packages = ReadPackages(row, changes, variant);
        variant.HsCode = hsCode.Or(variant.HsCode);
        variant.Packages = packages ?? variant.Packages;

        return new InventoryRowChange
        {
            Variant = variant,
            WarehouseId = warehouseId,
            HasQuantity = hasQuantity && !isReplaced,
            NewOnHand = newOnHand,
            ExportedOnHand = newOnHand.HasValue ? exportedOnHand : null,
            TrackStock = trackStock,
            HsCode = hsCode.IsClear ? string.Empty : hsCode.Value,
            Packages = packages,
            UneditedFigure = uneditedFigure
        };

        int? Figure(string field) =>
            row.GetInt(field) ??
            (hasQuantity && IsOwnExport(row) && rowsOfStock.Select(r => r.GetInt(field)).OfType<int>().Distinct().ToList() is [var only] ? only : null);

        bool HasExportedStock(DataSyncMappedRow other) =>
            Guid.TryParse(other.Get("VariantId") ?? other.GetFromColumn(VariantIdHeader), out var variantId) && variantId == variant.ProductId &&
            FindWarehouse(other, catalog, options).IsExportedWarehouse && ReadExportedOnHand(other).HasValue;

        static int? ReadExportedOnHand(DataSyncMappedRow other) =>
            other.GetInt("ExportedOnHand") ?? DataSyncMappedRow.ToInt(other.GetFromColumn(ExportedOnHandHeader));

        bool HasOtherFigure(DataSyncMappedRow other)
        {
            var (onHand, available) = (row.GetInt("OnHand"), row.GetInt("Available"));
            var (otherOnHand, otherAvailable) = (other.GetInt("OnHand"), other.GetInt("Available"));
            if ((onHand ?? available) == null || (otherOnHand ?? otherAvailable) == null)
            {
                return false;
            }

            return (onHand.HasValue && otherOnHand.HasValue) || (available.HasValue && otherAvailable.HasValue)
                ? Differ(onHand, otherOnHand) || Differ(available, otherAvailable) || Differ(row.GetBool("Tracked"), other.GetBool("Tracked"))
                : true; // "On hand" in one row and "Available" in the other cannot be compared
        }

        static bool Differ<T>(T? left, T? right) where T : struct => left.HasValue && right.HasValue && !left.Equals(right);
    }

    /// <summary>
    /// "On hand" is the physical stock. "Available" is on hand minus reserved, so the reserved units are added back.
    /// A row that has both figures changes the one that was edited. NewOnHand is null when the row does not change the stock.
    /// </summary>
    private static (int? NewOnHand, string? UneditedFigure, InventoryRowProblem? Problem) ReadOnHand(
        DataSyncMappedRow row,
        int? onHand,
        int? available,
        InventoryStockSnapshot? stock,
        int? exportedOnHand,
        DataSyncInventoryStockSource source,
        (int Before, int After)? earlierImport)
    {
        var committed = row.GetInt("Committed");
        var current = stock?.ImportedStock ?? 0;
        var reserved = stock?.ReservedStock ?? 0;
        var isOnHandChosen = source == DataSyncInventoryStockSource.OnHand;

        if (exportedOnHand is { } exported)
        {
            committed ??= reserved;
            var isOnHandEdited = onHand.HasValue && onHand != exported;
            var isAvailableEdited = available.HasValue && available != Free(exported, committed.Value);
            if (isOnHandEdited && isAvailableEdited)
            {
                return isOnHandChosen || available == Free(onHand!.Value, committed.Value) ? UseOnHand() : Disagree();
            }

            return isOnHandEdited ? UseOnHand() : isAvailableEdited ? UseAvailable(committed.Value) : default;
        }

        if (onHand == null || available == null)
        {
            return onHand.HasValue ? UseOnHand() : available.HasValue ? UseAvailable(reserved) : default;
        }

        // Only compared with the other figure when nothing else is held back, as Shopify's "Unavailable" does
        if (committed.HasValue && !row.RawRow.Values.Keys.Any(h => h.Contains("Unavailable", StringComparison.OrdinalIgnoreCase)))
        {
            var isCurrentOnHand = stock != null && onHand == current;
            if (available == Free(onHand.Value, committed.Value))
            {
                if (isCurrentOnHand || row.HasRawColumn(VariantIdHeader))
                {
                    return UseOnHand();
                }
            }
            else
            {
                // The figure that the shop does not have is the edited one, unless an import already saved the edited one. Then
                // it is the old one, and it would undo that import.
                var isCurrentAvailable = stock != null && available == Free(current, reserved);
                if (earlierImport is { } earlier && earlier.After == current &&
                    ((isCurrentAvailable && onHand == earlier.Before) || (isCurrentOnHand && available == Free(earlier.Before, reserved))))
                {
                    return Disagree();
                }

                return isCurrentAvailable || (isOnHandChosen && !isCurrentOnHand)
                    ? UseOnHand()
                    : isCurrentOnHand ? UseAvailable(reserved) : Disagree();
            }
        }

        return isOnHandChosen ? UseOnHand() : UseAvailable(reserved);

        static long Free(int onHand, int reserved) => Math.Max(0, (long)onHand - reserved);

        (int?, string?, InventoryRowProblem?) UseOnHand() =>
            (exportedOnHand == null && stock != null && onHand == current ? null : Math.Max(0, onHand!.Value), available.HasValue ? "Available" : null, null);

        (int?, string?, InventoryRowProblem?) UseAvailable(int reservedUnits)
        {
            if (exportedOnHand == null && stock != null && available == Free(current, reserved))
            {
                return default;
            }

            var total = Math.Max(0L, available!.Value) + Math.Max(0, reservedUnits);
            return total > int.MaxValue
                ? (null, null, new InventoryRowProblem(FigureOutOfRangeCode, "Available",
                    $"Row {row.RowNumber}: \"Available\" is {available} and {reservedUnits} are reserved, which is more stock than can be stored. The row was skipped."))
                : ((int)total, onHand.HasValue ? "On hand" : null, null);
        }

        (int?, string?, InventoryRowProblem?) Disagree() =>
            (null, null, new InventoryRowProblem(FiguresDisagreeCode, "OnHand",
                $"Row {row.RowNumber}: \"On hand\" is {onHand}, but \"Available\" is {available} with {committed} reserved. It is not clear which figure is right, so the row was skipped. " +
                "Clear the wrong cell, or choose On Hand as the stock source."));
    }

    /// <summary>
    /// True for a file that this release or an earlier one exported. Shopify's file also has the "Unavailable" column.
    /// </summary>
    private static bool IsOwnExport(DataSyncMappedRow row) =>
        row.HasRawColumn(ExportedOnHandHeader) || row.HasRawColumn(VariantIdHeader) || row.HasRawColumn(WarehouseIdHeader) ||
        (row.HasColumn("Committed") && row.HasColumn("Available") && row.HasColumn("OnHand") && row.HasColumn("Handle") &&
         !row.RawRow.Values.Keys.Any(h => h.Contains("Unavailable", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Reads what the last import did to the stock of rows whose figures do not agree. Files without the stock at export do
    /// not tell the edited figure from the old one after they were imported.
    /// </summary>
    private async Task LoadEarlierImportsAsync(IReadOnlyList<InventoryRow> rows, CancellationToken ct)
    {
        var variants = rows
            .Where(r => r.Variant != null && r.Row.GetInt("OnHand") is { } onHand && r.Row.GetInt("Available") is { } available &&
                        r.Row.GetInt("Committed") is { } committed && available != Math.Max(0L, (long)onHand - committed))
            .Select(r => r.Variant!)
            .DistinctBy(v => v.ProductId)
            .ToList();
        foreach (var batch in variants.Chunk(500))
        {
            var ids = batch.Select(v => v.ProductId).ToList();
            using var scope = efCoreScopeProvider.CreateScope();
            var records = await scope.ExecuteWithContextAsync(async db => await db.DataSyncRunRecords.AsNoTracking()
                .Where(r => r.EntityKind == StockRecordKind && ids.Contains(r.EntityId))
                .Select(r => new { r.EntityId, r.ExternalKey, r.DateCreatedUtc })
                .ToListAsync(ct));
            scope.Complete();
            foreach (var record in records.OrderBy(r => r.DateCreatedUtc))
            {
                // Written by ApplyChangeAsync: stock, product, warehouse, before, tracked, reorder point, reorder quantity, after, tracked
                var parts = record.ExternalKey?.Split(':') ?? [];
                if (parts.Length >= 8 && Guid.TryParse(parts[2], out var warehouseId) && int.TryParse(parts[3], CultureInfo.InvariantCulture, out var before) &&
                    int.TryParse(parts[7], CultureInfo.InvariantCulture, out var after) && before != after)
                {
                    batch.First(v => v.ProductId == record.EntityId).EarlierImports[warehouseId] = (before, after);
                }
            }
        }
    }

    private static List<ProductPackageDto>? ReadPackages(DataSyncMappedRow row, DataSyncRowChanges changes, InventoryVariantSnapshot variant)
    {
        var unit = row.Get("PackedDimensionUnit");
        var current = DataSyncPackageChanges.Effective(variant.Packages, variant.RootPackages);
        return DataSyncPackageChanges.Apply(
            variant.Packages,
            variant.RootPackages,
            default,
            Dimension("PackedLength", current?.LengthCm),
            Dimension("PackedWidth", current?.WidthCm),
            Dimension("PackedHeight", current?.HeightCm));

        DataSyncCellChange<decimal?> Dimension(string field, decimal? currentCm)
        {
            var change = changes.Number(field, currentCm, 2, cm => DataSyncHelpers.ConvertDimensionToCm(cm, unit) ?? 0m);
            // Zero is not a size
            return change is { IsSet: true, Value: not > 0m } ? default : change;
        }
    }

    private async Task<InventoryCatalog?> LoadCatalogAsync(CancellationToken ct)
    {
        var warehouses = await warehouseService.GetWarehouses(ct);
        if (warehouses.Count == 0)
        {
            return null;
        }

        var warehouseNames = warehouses.ToDictionary(w => w.Id, w => w.Name);
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(ct);
        using var scope = efCoreScopeProvider.CreateScope();
        var variants = await scope.ExecuteWithContextAsync(async db =>
        {
            var query = db.Products.AsNoTracking();
            if (allowedProductRootIds != null)
            {
                query = allowedProductRootIds.Count == 0
                    ? query.Where(_ => false)
                    : query.Where(p => allowedProductRootIds.Contains(p.ProductRootId));
            }

            var products = await query
                .AsSplitQuery()
                .OrderBy(p => p.Id)
                .Select(p => new
                {
                    p.Id,
                    p.ProductRootId,
                    p.Sku,
                    p.HsCode,
                    Handle = p.ProductRoot.RootUrl ?? p.ProductRoot.RootName,
                    VariantPackages = p.PackageConfigurations,
                    RootDefaultPackages = p.ProductRoot.DefaultPackageConfigurations,
                    LinkedWarehouseIds = p.ProductRoot.ProductRootWarehouses.Select(l => l.WarehouseId).ToList(),
                    Stocks = p.ProductWarehouses.Select(pw => new
                    {
                        pw.WarehouseId,
                        pw.Stock,
                        pw.ReservedStock,
                        pw.TrackStock,
                        pw.ReorderPoint,
                        pw.ReorderQuantity
                    }).ToList()
                })
                .ToListAsync(ct);

            var linkedWarehousesByRoot = new Dictionary<Guid, HashSet<Guid>>();
            return products.Select(p =>
            {
                if (!linkedWarehousesByRoot.TryGetValue(p.ProductRootId, out var linked))
                {
                    linked = linkedWarehousesByRoot[p.ProductRootId] = [.. p.LinkedWarehouseIds];
                }

                return new InventoryVariantSnapshot
                {
                    ProductId = p.Id,
                    ProductRootId = p.ProductRootId,
                    Sku = p.Sku,
                    Handle = p.Handle,
                    HsCode = p.HsCode,
                    LinkedWarehouseIds = linked,
                    Stocks = p.Stocks.ToDictionary(
                        s => s.WarehouseId,
                        s => new InventoryStockSnapshot(s.Stock, s.Stock, s.ReservedStock, s.TrackStock, s.ReorderPoint, s.ReorderQuantity)),
                    Packages = p.VariantPackages?.Select(ClonePackageDto).ToList() ?? [],
                    RootPackages = p.RootDefaultPackages?.Select(ClonePackageDto).ToList() ?? []
                };
            }).ToList();
        });
        scope.Complete();

        return new InventoryCatalog(
            variants.ToDictionary(v => v.ProductId),
            variants.Where(v => !string.IsNullOrWhiteSpace(v.Sku))
                .GroupBy(v => v.Sku!.Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.ToList(), StringComparer.OrdinalIgnoreCase),
            warehouseNames);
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
        [
            "Handle", "Title", "SKU", "HS Code", "Location", "Available", "On hand", "Committed", "Tracked",
            ExportedOnHandHeader, VariantIdHeader, WarehouseIdHeader
        ];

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
                            pw.ReservedStock,
                            pw.TrackStock))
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
                    ["Committed"] = item.ReservedStock.ToString(CultureInfo.InvariantCulture),
                    ["Tracked"] = item.TrackStock ? "TRUE" : "FALSE",
                    [ExportedOnHandHeader] = item.Stock.ToString(CultureInfo.InvariantCulture),
                    [VariantIdHeader] = item.ProductId.ToString(),
                    [WarehouseIdHeader] = item.WarehouseId.ToString()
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
        int ReservedStock,
        bool TrackStock);

    private static ProductPackageDto ClonePackageDto(ProductPackage package) =>
        new()
        {
            Weight = package.Weight,
            LengthCm = package.LengthCm,
            WidthCm = package.WidthCm,
            HeightCm = package.HeightCm
        };

    private sealed record InventoryCatalog(
        Dictionary<Guid, InventoryVariantSnapshot> VariantsById,
        Dictionary<string, List<InventoryVariantSnapshot>> VariantsBySku,
        Dictionary<Guid, string?> WarehouseNames);

    /// <param name="Variant">Null when the row does not belong to a variant.</param>
    private sealed record InventoryRow(
        DataSyncMappedRow Row,
        InventoryVariantSnapshot? Variant = null,
        bool IsExportedVariant = false,
        InventoryRowProblem? Problem = null)
    {
        /// <summary>
        /// All rows of the file for the same variant.
        /// </summary>
        public IReadOnlyList<DataSyncMappedRow> RowsOfVariant { get; init; } = [];
    }

    /// <param name="Stock">The figure in the database when this run last read or wrote it.</param>
    /// <param name="ImportedStock">The same figure as the file sees it, without sales made while the run was busy.</param>
    private sealed record InventoryStockSnapshot(
        int Stock,
        int ImportedStock,
        int ReservedStock,
        bool TrackStock,
        int? ReorderPoint,
        int? ReorderQuantity);

    private sealed class InventoryVariantSnapshot
    {
        public required Guid ProductId { get; init; }
        public required Guid ProductRootId { get; init; }
        public required string? Sku { get; init; }
        public required string? Handle { get; init; }
        public required string? HsCode { get; set; }
        public required HashSet<Guid> LinkedWarehouseIds { get; init; }
        public required Dictionary<Guid, InventoryStockSnapshot> Stocks { get; init; }
        public required List<ProductPackageDto> Packages { get; set; }
        public required List<ProductPackageDto> RootPackages { get; init; }

        /// <summary>
        /// The stock before and after the last import that changed it, by warehouse. Only read for rows that need it.
        /// </summary>
        public Dictionary<Guid, (int Before, int After)?> EarlierImports { get; } = [];
    }

    private sealed record InventoryRowProblem(string Code, string Field, string Message, bool IsError = false);

    private sealed record InventoryRowChange
    {
        public InventoryRowProblem? Problem { get; init; }
        public InventoryVariantSnapshot? Variant { get; init; }
        public Guid WarehouseId { get; init; }
        public bool HasQuantity { get; init; }
        public int? NewOnHand { get; init; }
        public int? ExportedOnHand { get; init; }
        public bool? TrackStock { get; init; }
        public string? HsCode { get; init; }
        public List<ProductPackageDto>? Packages { get; init; }

        /// <summary>
        /// The column of the other stock figure in the row, when only one of them was edited.
        /// </summary>
        public string? UneditedFigure { get; init; }

        public bool HasProductChange => HsCode != null || Packages != null;
        public bool HasContent => HasQuantity || TrackStock.HasValue || HasProductChange;
    }

    private Task<HashSet<Guid>?> ResolveAllowedProductRootIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

    private Task<HashSet<Guid>?> ResolveAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
}
