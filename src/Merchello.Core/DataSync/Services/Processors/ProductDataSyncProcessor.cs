using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.DataSync.Adapters;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Factories;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.DataSync.Services.Parameters;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.DataSync.Services.Processors;

public class ProductDataSyncProcessor(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IProductService productService,
    IProductTypeService productTypeService,
    IProductCollectionService productCollectionService,
    ITaxService taxService,
    IWarehouseService warehouseService,
    ICurrencyService currencyService,
    IMerchelloStoreSettingsService storeSettingsService,
    IDataSyncCsvEngine csvEngine,
    IDataSyncMediaService mediaService,
    DataSyncIssueFactory issueFactory,
    DataSyncRunRecordFactory recordFactory,
    ILogger<ProductDataSyncProcessor> logger,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    IMarketService? marketService = null,
    IPriceListService? priceListService = null) : IDataSyncEntityProcessor, IDataSyncImportPlanner
{
    private const string NoTaxGroupName = "No Tax";
    private const string AmbiguousPriceListCode = "market_price_list_ambiguous";
    private const int MaxStockWriteAttempts = 5;
    private const int PlanBatchSize = 200;
    private const string DigitalWithVariantsCode = "digital_product_with_variants_imported_as_standard";
    private const string ShopifyHandleKey = ProductExportCells.ShopifyHandleKey;
    private const string ShopifyVendorKey = ProductExportCells.ShopifyVendorKey;
    private const string ShopifyTagsKey = ProductExportCells.ShopifyTagsKey;
    private const string ShopifyProductCategoryKey = ProductExportCells.ShopifyProductCategoryKey;
    internal const string ShopifyTypeKey = "Shopify:Type";
    internal const string ShopifyCollectionKey = "Shopify:Collection";
    private const string ShopifyRequiresShippingKey = "Shopify:RequiresShipping";
    internal const string MarketPriceHeaderPrefix = "Price / ";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public DataSyncEntityType EntityType => DataSyncEntityType.Products;

    internal int ExportBatchSize { get; set; } = 500;

    public async Task<DataSyncImportPlan> PlanImportAsync(PlanDataSyncImportParameters parameters, CancellationToken cancellationToken = default)
    {
        var options = parameters.Options;
        var plan = new DataSyncImportPlan { UpdateMode = options.UpdateMode, WillCreateCount = 0, WillUpdateCount = 0, WillSkipCount = 0 };
        var rows = parameters.Document.Rows.Select(r => new DataSyncMappedRow(r, parameters.TargetToSourceMap)).ToList();
        ProductExportCells.MarkUnusedColumns(rows);
        var index = await LoadProductIndexAsync(cancellationToken);
        var groups = ProductRowGroup.Create(rows, index);
        var matcher = new ProductRootMatcher(index, groups, await ResolveAllowedProductRootIdsAsync(cancellationToken));
        var columnResult = new DataSyncProcessingResult();
        var marketColumns = await ResolveMarketPriceColumnsAsync(parameters.Document, Guid.Empty, sharedRecords: null, columnResult, cancellationToken);
        var settings = await LoadImportSettingsAsync(options, plan, rows, marketColumns, cancellationToken);
        var reader = new ProductImportReader(settings);
        var ties = await LoadNameTiesAsync(settings.TaxGroups, cancellationToken);

        var newImages = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<ProductImportProblem> problems = [];
        List<(Guid RootId, ProductRowGroup Group)> existing = [];
        foreach (var group in groups)
        {
            var match = matcher.Match(group, DataSyncHelpers.BuildTargetProductUrl(group.Handle, options));
            if (match.Problem != null)
            {
                problems.Add(match.Problem);
                plan.WillSkipCount++;
            }
            else if (match.RootId == null && ties.Find(null, group.Rows) is { } tie)
            {
                problems.Add(tie);
                plan.WillSkipCount++;
            }
            else if (match.RootId == null)
            {
                plan.WillCreateCount++;
                newImages.UnionWith(group.Rows.SelectMany(r => new[] { r.Get("ImageSrc"), r.Get("VariantImage") }).OfType<string>());
            }
            else if (options.UpdateMode == DataSyncUpdateMode.CreateOnly)
            {
                plan.WillSkipCount++;
            }
            else
            {
                existing.Add((match.RootId.Value, group));
            }
        }

        foreach (var batch in existing.Chunk(PlanBatchSize))
        {
            var roots = await LoadRootsAsync(batch.Select(b => b.RootId).ToList(), cancellationToken);
            foreach (var (rootId, group) in batch)
            {
                if (!roots.TryGetValue(rootId, out var root))
                {
                    continue;
                }

                if (ties.Find(root, group.Rows) is { } tie)
                {
                    problems.Add(tie);
                    plan.WillSkipCount++;
                    continue;
                }

                plan.WillUpdateCount++;
                var update = reader.Read(root, group);
                problems.AddRange(update.Problems);
                newImages.UnionWith((update.Images ?? []).Concat(update.Variants.Select(v => v.FirstImage).OfType<ProductImageSource>())
                    .Select(i => i.Url)
                    .Concat(update.NewVariantRows.Select(r => r.Get("VariantImage")))
                    .OfType<string>());
            }
        }

        plan.NewImageCount = newImages.Count;
        foreach (var issue in columnResult.Issues.Where(i => i.Code == AmbiguousPriceListCode))
        {
            plan.AddWarning(issue.Message);
        }

        // The digital product warning is already on the row, from the validator
        foreach (var group in problems.Where(p => p.Code != DigitalWithVariantsCode).GroupBy(p => p.Code))
        {
            const int shown = 3;
            var messages = string.Join(" ", group.Take(shown).Select(p => p.Message));
            plan.AddWarning(group.Count() > shown ? $"{messages} (and {group.Count() - shown} more like this)" : messages);
        }

        return plan;
    }

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;

        var rows = context.Document.Rows.Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap)).ToList();
        ProductExportCells.MarkUnusedColumns(rows);
        var index = await LoadProductIndexAsync(ct);
        var groups = ProductRowGroup.Create(rows, index);

        var productTypes = (await productTypeService.GetProductTypes(ct))
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var collections = (await productCollectionService.GetProductCollections(ct))
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .GroupBy(c => c.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var warehouses = await warehouseService.GetWarehouses(ct);
        var matcher = new ProductRootMatcher(index, groups, await ResolveAllowedProductRootIdsAsync(ct));
        var marketColumns = await ResolveMarketPriceColumnsAsync(context.Document, context.Run.Id, context.SharedRecords, result, ct);
        var settings = await LoadImportSettingsAsync(opts, context.Plan, rows, marketColumns, ct);
        var taxGroups = settings.TaxGroups.ToList();
        var run = new ProductImportRun
        {
            Context = context,
            Result = result,
            Settings = settings,
            DefaultWarehouseId = warehouses.FirstOrDefault(w => w.Id == opts.DefaultWarehouseId)?.Id ?? warehouses.FirstOrDefault()?.Id,
            ProductTypes = productTypes,
            Collections = collections,
            TaxGroups = taxGroups,
            SkuOwners = index.Products.SelectMany(p => p.Skus.Select(sku => (Sku: sku, p.Id))).ToLookup(x => x.Sku, x => x.Id, StringComparer.OrdinalIgnoreCase),
            TaxGroupByName = taxGroups
                .Where(t => !string.IsNullOrWhiteSpace(t.Name))
                .GroupBy(t => t.Name!, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
        };
        var reader = new ProductImportReader(settings);
        var ties = await LoadNameTiesAsync(taxGroups, ct);
        var localizedBodyImagesTotal = 0;
        var variantsSyncedTotal = 0;

        for (var i = 0; i < groups.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var group = groups[i];
            var handle = group.Handle;

            try
            {
                var match = matcher.Match(group, DataSyncHelpers.BuildTargetProductUrl(handle, opts));
                var root = match.RootId is { } rootId && opts.UpdateMode != DataSyncUpdateMode.CreateOnly
                    ? (await LoadRootsAsync([rootId], ct)).GetValueOrDefault(rootId)
                    : null;
                var problem = match.Problem ??
                              (match.RootId == null || root != null ? ties.Find(root, group.Rows) : null);
                if (problem != null)
                {
                    result.ItemsSkipped++;
                    AddIssue(run, handle, problem);
                }
                else if (match.RootId == null && run.HasSkuOfAProduct(group.Rows))
                {
                    run.WaitingForSku.Add((handle, group.Rows[0].RowNumber, () => CreateProductAsync(run, handle, group.Rows, ct)));
                }
                else if (match.RootId == null || root != null)
                {
                    var (localizedImages, variantsSynced) = root == null
                        ? await CreateProductAsync(run, handle, group.Rows, ct)
                        : await UpdateProductAsync(run, reader.Read(root, group), ct);
                    localizedBodyImagesTotal += localizedImages;
                    variantsSyncedTotal += variantsSynced;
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
                logger.LogError(ex, "DataSync product import failed for handle '{Handle}'", handle);
                result.Issues.Add(issueFactory.Create(
                    context.Run.Id,
                    DataSyncIssueSeverity.Error,
                    DataSyncStage.Import,
                    "product_import_exception",
                    $"Failed to import product '{handle}': {ex.Message}",
                    group.Rows[0].RowNumber,
                    handle));
            }

            result.ItemsProcessed = i + 1;

            if (context.ReportProgressAsync != null)
            {
                await context.ReportProgressAsync(new DataSyncProgressUpdate
                {
                    RunId = context.Run.Id,
                    EntityType = DataSyncEntityType.Products,
                    Direction = DataSyncDirection.Import,
                    Status = DataSyncRunStatus.Running,
                    StatusLabel = DataSyncHelpers.GetRunStatusLabel(DataSyncRunStatus.Running),
                    StatusCssClass = DataSyncHelpers.GetRunStatusCssClass(DataSyncRunStatus.Running),
                    Stage = $"Importing product {i + 1}/{groups.Count}: {handle}",
                    ProcessedItems = result.ItemsProcessed,
                    TotalItems = groups.Count,
                    CreatedCount = result.ItemsCreated,
                    UpdatedCount = result.ItemsUpdated,
                    SkippedCount = result.ItemsSkipped,
                    WarningCount = result.WarningCount,
                    ErrorCount = result.ErrorCount
                }, ct);
            }
        }

        // The new products can need a SKU that a waiting variant gives up, and the other way round
        await SaveWaitingVariantsAsync(canWait: run.WaitingForSku.Count > 0);
        foreach (var (handle, rowNumber, save) in run.WaitingForSku)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var (localizedImages, variantsSynced) = await save();
                localizedBodyImagesTotal += localizedImages;
                variantsSyncedTotal += variantsSynced;
            }
            catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, ct))
            {
                logger.LogError(ex, "DataSync product import failed for handle '{Handle}'", handle);
                AddIssue(run, handle, new ProductImportProblem("product_import_exception",
                    $"Failed to import product '{handle}': {ex.Message}", rowNumber, IsError: true));
            }
        }

        await SaveWaitingVariantsAsync(canWait: false);

        var marketPriceEntriesSynced = 0;
        if (priceListService != null)
        {
            foreach (var (priceListId, entries) in run.MarketPrices)
            {
                var upsertRes = await priceListService.UpsertEntriesAsync(priceListId, entries, ct);
                if (upsertRes.Success)
                {
                    marketPriceEntriesSynced += upsertRes.ResultObject?.Count ?? entries.Count;
                }
                else
                {
                    foreach (var entry in entries)
                    {
                        context.Plan.SetNotSaved(entry.ProductId, [priceListId]);
                    }

                    result.Issues.Add(issueFactory.Create(
                        context.Run.Id,
                        DataSyncIssueSeverity.Warning,
                        DataSyncStage.Import,
                        "market_price_list_upsert_failed",
                        $"Failed saving market price entries for price list {priceListId}: {string.Join("; ", upsertRes.Messages.Select(m => m.Message))}"));
                }
            }
        }

        result.SummaryMetrics["VariantsSynced"] = variantsSyncedTotal;
        result.SummaryMetrics["BodyHtmlImagesLocalized"] = localizedBodyImagesTotal;
        result.SummaryMetrics["RedirectsGenerated"] = result.RedirectRows.Count;
        result.SummaryMetrics["MarketPriceListEntriesSynced"] = marketPriceEntriesSynced;
        return result;

        async Task SaveWaitingVariantsAsync(bool canWait)
        {
            var waiting = SkuMoveOrder.Sort(run.VariantsWaitingForSku, w => w.Update.Variant.Sku, w => w.Update.Fields?.Sku);
            run.VariantsWaitingForSku.Clear();
            foreach (var (handle, root, variant) in waiting)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    variantsSyncedTotal += await SyncVariantAsync(run, handle, root, variant, canWait, ct) ? 1 : 0;
                }
                catch (Exception ex) when (!DatabaseCancellation.IsCausedBy(ex, ct))
                {
                    logger.LogError(ex, "DataSync product import failed for a variant of '{Handle}'", handle);
                    context.Plan.SetNotSaved(variant.Variant.Id);
                    AddIssue(run, handle, new ProductImportProblem("product_import_exception",
                        $"Failed to import a variant of '{handle}': {ex.Message}", variant.Row.RowNumber, "VariantSku", IsError: true));
                }
            }
        }
    }

    /// <summary>
    /// Tells which handles of a file belong to a product that already exists.
    /// </summary>
    internal async Task<HashSet<string>> FindExistingHandlesAsync(
        IReadOnlyList<DataSyncMappedRow> rows,
        DataSyncImportOptionsDto options,
        CancellationToken ct)
    {
        var index = await LoadProductIndexAsync(ct);
        var groups = ProductRowGroup.Create(rows, index);
        var matcher = new ProductRootMatcher(index, groups, await ResolveAllowedProductRootIdsAsync(ct));
        return groups
            .Where(g => matcher.Match(g, DataSyncHelpers.BuildTargetProductUrl(g.Handle, options)).RootId.HasValue)
            .Select(g => g.Handle)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Read before the first product, so that a type or collection this import creates is not a second one with its name.
    /// </summary>
    private async Task<ProductNameTies> LoadNameTiesAsync(IReadOnlyList<TaxGroup> taxGroups, CancellationToken ct) =>
        new(
            taxGroups.Select(t => t.Name),
            (await productTypeService.GetProductTypes(ct)).Select(t => t.Name),
            (await productCollectionService.GetProductCollections(ct)).Select(c => c.Name));

    private async Task<ProductRootIndex> LoadProductIndexAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var (roots, variants) = await scope.ExecuteWithContextAsync(async db => (
            await db.RootProducts.AsNoTracking()
                .Select(r => new { r.Id, r.RootUrl, r.RootName, r.ExtendedData })
                .ToListAsync(ct),
            await db.Products.AsNoTracking()
                .Select(p => new { p.Id, p.ProductRootId, p.Sku })
                .ToListAsync(ct)));
        scope.Complete();

        var skusByRoot = variants.Where(v => !string.IsNullOrWhiteSpace(v.Sku)).ToLookup(v => v.ProductRootId, v => v.Sku!.Trim());
        return new ProductRootIndex(
            roots.Select(r => new ProductRootIndexEntry(
                r.Id,
                r.RootUrl,
                r.RootName,
                ProductExportCells.GetExtendedString(r.ExtendedData, ShopifyHandleKey),
                skusByRoot[r.Id].ToHashSet(StringComparer.OrdinalIgnoreCase))).ToList(),
            variants.ToDictionary(v => v.Id, v => v.ProductRootId));
    }

    private async Task<ProductImportSettings> LoadImportSettingsAsync(
        DataSyncImportOptionsDto options,
        DataSyncImportPlan plan,
        IReadOnlyList<DataSyncMappedRow> rows,
        IReadOnlyList<ProductMarketPriceColumn> marketColumns,
        CancellationToken ct)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var websiteUrl = storeSettings.Merchello.Store?.WebsiteUrl;
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;
        var taxGroups = await taxService.GetTaxGroups(ct);
        var collectionNames = (await productCollectionService.GetProductCollections(ct)).Select(c => c.Name).OfType<string>().ToList();
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);
        var priceListIds = marketColumns.Select(c => c.PriceListId).ToList();

        using var scope = efCoreScopeProvider.CreateScope();
        var (stock, marketPrices) = await scope.ExecuteWithContextAsync(async db => (
            await db.ProductWarehouses.AsNoTracking()
                .Select(w => new { w.ProductId, w.WarehouseId, w.Stock })
                .ToListAsync(ct),
            priceListIds.Count == 0
                ? []
                : await db.PriceListEntries.AsNoTracking()
                    .Where(e => priceListIds.Contains(e.PriceListId) && e.MinQuantity == 1)
                    .ToListAsync(ct)));
        scope.Complete();

        var currencies = marketColumns.DistinctBy(c => c.PriceListId).ToDictionary(c => c.PriceListId, c => c.CurrencyCode);
        return new ProductImportSettings
        {
            Options = options,
            Plan = plan,
            TaxGroups = taxGroups,
            CollectionNames = collectionNames,
            AllowedWarehouseIds = allowedWarehouseIds,
            OnHandAtStart = stock.ToDictionary(w => (w.ProductId, w.WarehouseId), w => w.Stock),
            MarketPriceColumns = marketColumns,
            MarketPrices = marketPrices
                .Where(e => string.Equals(e.CurrencyCode, currencies[e.PriceListId], StringComparison.OrdinalIgnoreCase))
                .DistinctBy(e => (e.PriceListId, e.ProductId))
                .ToDictionary(e => (e.PriceListId, e.ProductId)),
            ImageUrl = image => mediaService.ResolveMediaPublicUrl(image, websiteUrl),
            PriceConversion = taxRate => DataSyncHelpers.GetPriceConversion(
                options.TaxPriceMode,
                storeSettings.Merchello.PricesIncludeTax,
                taxRate,
                price => currencyService.Round(price, storeCurrency)),
            Round = (price, currency) => currencyService.Round(price, currency ?? storeCurrency),
            NormalizeOptionValue = options.NormalizeOptionValues ? csvEngine.NormalizeOptionValue : null,
            TruncatesText = options.EnabledAutoFixes?.Contains(DataSyncAutoFixCodes.TruncateMaxLength, StringComparer.OrdinalIgnoreCase) == true,
            IsOwnFile = ProductExportCells.IsOwnFile(rows),
            IsPartialFile = rows.Any(r => r.HasRawColumn(DataSyncMappedRow.NotSentHeader))
        };
    }

    private async Task<Dictionary<Guid, ProductRoot>> LoadRootsAsync(IReadOnlyCollection<Guid> rootIds, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var roots = await scope.ExecuteWithContextAsync(async db =>
            await WithExportData(db.RootProducts).Where(r => rootIds.Contains(r.Id)).ToListAsync(ct));
        scope.Complete();
        return roots.ToDictionary(r => r.Id);
    }

    /// <summary>
    /// Everything the export writes, which is also what the import compares with.
    /// </summary>
    internal static IQueryable<ProductRoot> WithExportData(IQueryable<ProductRoot> roots) =>
        roots
            .AsNoTracking()
            .Include(r => r.Products)
                .ThenInclude(p => p.ProductWarehouses)
            .Include(r => r.Products)
                .ThenInclude(p => p.BundleComponents)
            .Include(r => r.ProductType)
            .Include(r => r.Collections)
            .Include(r => r.ProductRootTags)
                .ThenInclude(prt => prt.ProductTag)
            .Include(r => r.TaxGroup)
            .AsSplitQuery();

    public async Task<(int ItemCount, IReadOnlyList<string> Headers, List<Dictionary<string, string?>> Rows)> ExportAsync(
        StartDataSyncExportDto request,
        CancellationToken cancellationToken = default)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var websiteUrl = storeSettings.Merchello.Store?.WebsiteUrl;
        var extended = string.Equals(request.SourceAdapterAlias, "merchello-extended-csv", StringComparison.OrdinalIgnoreCase);
        var headers = BuildExportHeaders(extended);
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);

        var rows = new List<Dictionary<string, string?>>();
        var itemCount = 0;
        await foreach (var root in StreamProductRootsForExportAsync(cancellationToken))
        {
            itemCount++;
            foreach (var row in MapProductRootExportRows(root, websiteUrl, extended, allowedWarehouseIds))
            {
                rows.Add(row);
            }
        }

        return (itemCount, headers, rows);
    }

    public async Task<(int ItemCount, int RowCount)> ExportStreamAsync(
        StartDataSyncExportDto request,
        Stream outputStream,
        IDataSyncCsvEngine csvEngine,
        CancellationToken cancellationToken = default)
    {
        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
        var websiteUrl = storeSettings.Merchello.Store?.WebsiteUrl;
        var extended = string.Equals(request.SourceAdapterAlias, "merchello-extended-csv", StringComparison.OrdinalIgnoreCase);
        var headers = BuildExportHeaders(extended);
        var itemCounter = new int[1];

        var rowCount = await csvEngine.WriteCsvAsync(
            outputStream,
            headers,
            StreamExportRowsAsync(websiteUrl, extended, itemCounter, cancellationToken),
            sanitizeFormulas: true,
            cancellationToken);

        return (itemCounter[0], rowCount);
    }

    private static List<string> BuildExportHeaders(bool extended)
    {
        var headers = new List<string>
        {
            "Handle", "Title", "Body (HTML)", "Vendor", "Product Category", "Type", "Collection", "Tags",
            "Published", "Status",
            "Option1 Name", "Option1 Value", "Option2 Name", "Option2 Value", "Option3 Name", "Option3 Value",
            "Variant SKU", "Variant Grams", "Variant Inventory Tracker", "Variant Inventory Qty",
            "Variant Price", "Variant Compare At Price", "Variant Requires Shipping", "Variant Taxable",
            "Variant Barcode", "Image Src", "Image Position", "Image Alt Text",
            "SEO Title", "SEO Description",
            "Google Shopping / Google Product Category", "Google Shopping / Condition",
            "Variant Image", "Variant Weight Unit", "Variant Tax Code", "Cost per item", "HS Code",
            ProductExportCells.SalePriceHeader, ProductExportCells.SaleStartHeader, ProductExportCells.SaleEndHeader,
            ProductExportCells.OnHandHeader, ProductExportCells.ProductIdHeader, ProductExportCells.VariantIdHeader
        };

        if (extended)
        {
            headers.AddRange([ProductExtendedReader.AddonOptionsHeader, ProductExtendedReader.OptionTypeMapHeader, ProductExtendedReader.ExtendedDataHeader]);
        }

        return headers;
    }

    private async IAsyncEnumerable<IReadOnlyDictionary<string, string?>> StreamExportRowsAsync(
        string? websiteUrl,
        bool extended,
        int[] itemCounter,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var allowedWarehouseIds = await storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, cancellationToken);
        await foreach (var root in StreamProductRootsForExportAsync(cancellationToken))
        {
            itemCounter[0]++;
            foreach (var row in MapProductRootExportRows(root, websiteUrl, extended, allowedWarehouseIds))
            {
                yield return row;
            }
        }
    }

    private async IAsyncEnumerable<ProductRoot> StreamProductRootsForExportAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds != null && allowedProductRootIds.Count == 0)
        {
            yield break;
        }

        var batchSize = Math.Max(1, ExportBatchSize);
        Guid? lastId = null;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();

            List<ProductRoot> batch;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                batch = await scope.ExecuteWithContextAsync(async db =>
                {
                    var query = WithExportData(db.RootProducts);

                    if (allowedProductRootIds != null)
                    {
                        query = query.Where(r => allowedProductRootIds.Contains(r.Id));
                    }

                    if (lastId.HasValue)
                    {
                        var cursor = lastId.Value;
                        query = query.Where(r => r.Id.CompareTo(cursor) > 0);
                    }

                    return await query
                        .OrderBy(r => r.Id)
                        .Take(batchSize)
                        .ToListAsync(cancellationToken);
                });
                scope.Complete();
            }

            if (batch.Count == 0)
            {
                yield break;
            }

            foreach (var root in batch)
            {
                yield return root;
            }

            lastId = batch[^1].Id;
            if (batch.Count < batchSize)
            {
                yield break;
            }
        }
    }

    private IEnumerable<Dictionary<string, string?>> MapProductRootExportRows(
        ProductRoot root,
        string? websiteUrl,
        bool extended,
        HashSet<Guid>? allowedWarehouseIds = null)
    {
        var handle = ProductExportCells.Handle(root);
        var variantOptions = ProductExportCells.OptionColumns(root);
        var variants = root.Products.OrderByDescending(p => p.Default).ThenBy(p => p.Sku).ToList();
        var rootImages = root.RootImages
            .Select(img => mediaService.ResolveMediaPublicUrl(img, websiteUrl))
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Cast<string>()
            .ToList();

        var rowCount = Math.Max(1, Math.Max(variants.Count, rootImages.Count));

        for (var i = 0; i < rowCount; i++)
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Handle"] = handle,
                [ProductExportCells.ProductIdHeader] = root.Id.ToString()
            };

            if (i == 0)
            {
                row["Title"] = root.RootName;
                row["Body (HTML)"] = ProductExportCells.DescriptionMarkup(root.Description);
                row["Vendor"] = ProductExportCells.Vendor(root);
                row["Product Category"] = ProductExportCells.GetExtendedString(root.ExtendedData, ShopifyProductCategoryKey);
                row["Type"] = root.ProductType?.Name;
                row["Collection"] = string.Join(", ", ProductExportCells.CollectionNames(root));
                row["Tags"] = ProductExportCells.Tags(root);
                row["Status"] = root.Status switch
                {
                    ProductStatus.Archived => "archived",
                    ProductStatus.Draft => "draft",
                    _ => "active"
                };
                row["Published"] = ProductExportCells.IsPublished(root) ? "true" : "false";
                row["SEO Title"] = root.PageTitle;
                row["SEO Description"] = root.MetaDescription;
                row["Google Shopping / Google Product Category"] = root.GoogleShoppingFeedCategory;
                row["Google Shopping / Condition"] = root.ShoppingFeedCondition;

                if (extended)
                {
                    var addons = root.ProductOptions.Where(o => !o.IsVariant).ToList();
                    if (addons.Count > 0)
                    {
                        row[ProductExtendedReader.AddonOptionsHeader] = JsonSerializer.Serialize(addons, JsonOptions);
                    }

                    var optionTypes = variantOptions
                        .Where(o => !string.IsNullOrWhiteSpace(o.Name) && !string.IsNullOrWhiteSpace(o.OptionTypeAlias))
                        .DistinctBy(o => o.Name!.Trim(), StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(o => o.Name!, o => o.OptionTypeAlias!);
                    if (optionTypes.Count > 0)
                    {
                        row[ProductExtendedReader.OptionTypeMapHeader] = JsonSerializer.Serialize(optionTypes, JsonOptions);
                    }

                    if (root.ExtendedData.Count > 0)
                    {
                        row[ProductExtendedReader.ExtendedDataHeader] = JsonSerializer.Serialize(root.ExtendedData, JsonOptions);
                    }
                }
            }

            if (i < variants.Count)
            {
                var v = variants[i];
                var valueIds = ProductExportCells.OptionValueIds(v);

                for (var o = 0; o < variantOptions.Count; o++)
                {
                    if (i == 0)
                    {
                        row[$"Option{o + 1} Name"] = variantOptions[o].Name;
                    }

                    row[$"Option{o + 1} Value"] = ProductExportCells.OptionValue(variantOptions[o], valueIds)?.Name;
                }

                var pkg = ProductExportCells.Package(root, v);
                var stockRows = ProductExportCells.StockRows(v, allowedWarehouseIds);
                var onHand = stockRows.Sum(pw => pw.Stock).ToString(CultureInfo.InvariantCulture);

                row["Variant SKU"] = v.Sku;
                row["Variant Grams"] = pkg is { Weight: > 0 } ? Math.Round(pkg.Weight * 1000m, 2).ToString(CultureInfo.InvariantCulture) : "0";
                row["Variant Weight Unit"] = "g";
                row["Variant Inventory Tracker"] = stockRows.Any(pw => pw.TrackStock) ? ProductExportCells.OwnInventoryTracker : string.Empty;
                row["Variant Inventory Qty"] = onHand;
                row[ProductExportCells.OnHandHeader] = onHand;
                var exportSale = v.GetEffectiveSalePricing();
                row["Variant Price"] = ProductExportCells.Price(exportSale.EffectivePrice);
                row["Variant Compare At Price"] = exportSale.IsOnSale && exportSale.CompareAtPrice.HasValue
                    ? ProductExportCells.Price(exportSale.CompareAtPrice.Value)
                    : null;
                if (ProductPrice.From(v) is { IsTimed: true, Sale: { } salePrice } timedSale)
                {
                    row[ProductExportCells.SalePriceHeader] = ProductExportCells.Price(salePrice);
                    row[ProductExportCells.SaleStartHeader] = ProductExportCells.Date(timedSale.SaleStartUtc);
                    row[ProductExportCells.SaleEndHeader] = ProductExportCells.Date(timedSale.SaleEndUtc);
                }

                row[ProductExportCells.VariantIdHeader] = v.Id.ToString();
                row["Variant Requires Shipping"] = root.IsDigitalProduct ? "false" : "true";
                row["Variant Taxable"] = (root.TaxGroup?.TaxPercentage ?? 0m) > 0m ? "true" : "false";
                row["Variant Barcode"] = v.Gtin;
                row["Variant Tax Code"] = root.TaxGroup?.Name;
                row["Cost per item"] = v.CostOfGoods > 0 ? ProductExportCells.Price(v.CostOfGoods) : null;
                row["HS Code"] = v.HsCode;
                row["Variant Image"] = v.Images.Count > 0 ? mediaService.ResolveMediaPublicUrl(v.Images[0], websiteUrl) : null;
            }

            if (i < rootImages.Count)
            {
                row["Image Src"] = rootImages[i];
                row["Image Position"] = (i + 1).ToString(CultureInfo.InvariantCulture);
            }

            yield return row;
        }
    }

    /// <summary>
    /// Writes the differences between the file and an existing product. A product the file does not change is not written.
    /// </summary>
    private async Task<(int LocalizedHtmlImages, int VariantsSynced)> UpdateProductAsync(ProductImportRun run, ProductUpdate update, CancellationToken ct)
    {
        var context = run.Context;
        var root = update.Root;
        var handle = update.Group.Handle;
        foreach (var problem in update.Problems)
        {
            AddIssue(run, handle, problem);
        }

        run.Result.ItemsUpdated++;
        var record = recordFactory.Create(context.Run.Id, "ProductRoot", root.Id, DataSyncRecordAction.Updated, handle);
        run.Result.Records.Add(record);
        context.SharedRecords.Add(record);

        var localizedCount = await UpdateRootAsync(run, update, ct);
        List<ProductOption> savedOptions = [];
        if (update.Options != null)
        {
            var saveOptRes = update.Placement == null
                ? await productService.SaveProductOptions(root.Id, update.Options, ct)
                : await productService.SaveProductOptions(new SaveProductOptionsParameters
                {
                    ProductRootId = root.Id,
                    Options = update.Options,
                    VariantAssignments = [.. update.Placement.Rows.Values],
                    RemovableVariantIds = update.Placement.RemovedVariants.Select(p => p.Id).ToHashSet()
                }, ct);
            if (!saveOptRes.Success)
            {
                AddIssue(run, handle, new ProductImportProblem("save_options_failed",
                    $"Failed to save options for '{handle}': {string.Join("; ", saveOptRes.Messages.Select(m => m.Message))}",
                    update.Group.Rows[0].RowNumber, IsError: true));
                foreach (var variant in root.Products)
                {
                    context.Plan.SetNotSaved(variant.Id);
                }

                return (localizedCount, 0);
            }

            savedOptions = saveOptRes.ResultObject?.Where(o => o.IsVariant).ToList() ?? [];
        }

        var syncedCount = 0;
        foreach (var variant in update.Variants)
        {
            syncedCount += await SyncVariantAsync(run, handle, root, variant, canWait: true, ct) ? 1 : 0;
        }

        if (update.NewVariantRows.Count > 0)
        {
            syncedCount += await SaveNewVariantsAsync();
        }

        foreach (var unlisted in update.UnlistedVariants)
        {
            var unlistedRes = await productService.UpdateVariant(root.Id, unlisted.Id, new UpdateVariantDto { AvailableForPurchase = false, CanPurchase = false }, ct);
            if (!unlistedRes.Success)
            {
                context.Plan.SetNotSaved(unlisted.Id);
                AddIssue(run, handle, new ProductImportProblem("update_variant_failed",
                    $"Variant '{unlisted.Sku ?? unlisted.Id.ToString()}' is not in the file, but could not be made unavailable: {string.Join("; ", unlistedRes.Messages.Select(m => m.Message))}",
                    update.Group.Rows[0].RowNumber, "VariantSku"));
            }
        }

        AddRedirect(run, handle, root.RootUrl ?? DataSyncHelpers.BuildTargetProductUrl(handle, context.Options));
        return (localizedCount, syncedCount);

        async Task<int> SaveNewVariantsAsync()
        {
            var existingIds = root.Products.Select(p => p.Id).ToHashSet();
            var current = (await LoadRootsAsync([root.Id], ct)).GetValueOrDefault(root.Id);
            return current == null
                ? 0
                : await WriteNewVariantsAsync(
                    run,
                    current,
                    handle,
                    update.NewVariantRows,
                    current.Products.Where(p => !existingIds.Contains(p.Id)).ToList(),
                    row => update.Placement?.Rows.GetValueOrDefault(row) is { } assignment
                        ? VariantCombinationPlanner.FindValueIds(savedOptions, assignment.ValueNames)
                        : null,
                    isNewProduct: false,
                    update.NewVariantsAreAvailable,
                    update.TaxRatePercent,
                    ct);
        }
    }

    private async Task<int> UpdateRootAsync(ProductImportRun run, ProductUpdate update, CancellationToken ct)
    {
        var context = run.Context;
        var opts = context.Options;
        var root = update.Root;
        var handle = update.Group.Handle;
        var rowNumber = update.Group.Rows[0].RowNumber;
        var localizedCount = 0;

        if (opts.AllowUrlChangeOnUpdate && !run.Settings.IsOwnFile &&
            DataSyncHelpers.BuildTargetProductUrl(handle, opts) is var targetUrl &&
            !string.Equals(targetUrl, root.RootUrl, StringComparison.OrdinalIgnoreCase))
        {
            update.Edit().RootUrl = targetUrl;
            update.Edit().KeepUrlWhenRefused = true;
        }

        if (update.TypeName != null)
        {
            var productType = await ResolveProductTypeAsync(update.TypeName, root.ProductTypeId, opts.CreateMissingProductTypes, run.ProductTypes, ct);
            if (productType != null && productType.Id != root.ProductTypeId)
            {
                update.Edit().ProductTypeId = productType.Id;
            }
        }

        if (update.CollectionNames != null)
        {
            // The collections the product is in stay, also when another one has the same name
            var kept = root.Collections.Where(c => update.CollectionNames.Contains(c.Name ?? string.Empty, StringComparer.OrdinalIgnoreCase)).ToList();
            var added = update.CollectionNames.Except(kept.Select(c => c.Name!), StringComparer.OrdinalIgnoreCase).ToList();
            update.Edit().CollectionIds =
            [
                .. kept.Select(c => c.Id),
                .. await ResolveCollectionsAsync(added, opts.CreateMissingCollections, run.Collections, ct)
            ];
        }

        if (update.UsesNoTaxGroup &&
            await ResolveTaxGroupAsync(null, anyTaxable: false, root.TaxGroupId, opts, run.TaxGroups, run.TaxGroupByName, ct) is { } noTaxGroup)
        {
            update.Edit().TaxGroupId = noTaxGroup.Id;
        }

        if (update.Images != null)
        {
            if (await SaveImagesAsync(run, handle, "ImageSrc", update.Images, root.RootImages, root.Id, ct) is { } images)
            {
                update.Edit().RootImages = images;
            }
        }

        if (update.DescriptionHtml != null)
        {
            var (html, localized) = await mediaService.SanitizeAndLocalizeHtmlAsync(new DataSyncLocalizeHtmlParameters
            {
                RunId = context.Run.Id,
                Handle = handle,
                RawHtml = update.DescriptionHtml,
                LocalizeShopifyCdnImages = opts.LocalizeBodyHtmlImages,
                ParentMediaId = opts.LocalizeBodyHtmlImages && update.DescriptionHtml.Contains("cdn.shopify.com", StringComparison.OrdinalIgnoreCase)
                    ? mediaService.EnsureProductFolder(handle, run.FolderCache)
                    : 0,
                ContinueOnFailure = opts.ContinueOnImageFailure,
                Issues = run.Result.Issues,
                SessionCache = run.MediaCache
            }, ct);
            localizedCount = localized;
            if (!DataSyncCellComparer.SameText(html, ProductExportCells.DescriptionMarkup(root.Description)))
            {
                update.Edit().Description = ReplaceTipTapMarkup(root.Description, html);
            }
        }

        if (update.Fields != null)
        {
            var updateRes = await productService.UpdateProductRoot(root.Id, update.Fields, ct);
            if (!updateRes.Success)
            {
                context.Plan.SetNotSaved(root.Id);
                AddIssue(run, handle, new ProductImportProblem("update_product_root_warning",
                    $"Warnings updating product '{handle}': {string.Join("; ", updateRes.Messages.Select(m => m.Message))}", rowNumber));
            }
            else
            {
                AddUrlWarnings(run, handle, updateRes, rowNumber);
                root.RootUrl = updateRes.ResultObject?.RootUrl;
            }
        }

        if (update.ExtendedData.Count > 0)
        {
            await SaveExtendedDataChangesAsync(root.Id, update.ExtendedData, ct);
        }

        return localizedCount;
    }

    /// <summary>
    /// Returns the pictures to save, or null when they stay as they are.
    /// </summary>
    private async Task<List<Guid>?> SaveImagesAsync(
        ProductImportRun run,
        string handle,
        string field,
        IReadOnlyList<ProductImageSource> images,
        IReadOnlyList<string> current,
        Guid recordId,
        CancellationToken ct)
    {
        List<string> references = [];
        var hasFailed = false;
        foreach (var image in images)
        {
            if (image.Reference != null)
            {
                references.Add(image.Reference);
            }
            else if (await ImportImageAsync(run, handle, field, image.Url!, image.RowNumber, image.AltText, ct) is { } key)
            {
                references.Add(key.ToString());
            }
            else
            {
                hasFailed = true;
            }
        }

        if (hasFailed)
        {
            // A download that failed must not cost the product a picture it has, or change their order
            references = [.. current, .. references.Except(current, StringComparer.OrdinalIgnoreCase)];
        }

        references = references.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var keys = references.Select(r => Guid.TryParse(r, out var key) ? key : Guid.Empty).ToList();
        var canSave = !keys.Contains(Guid.Empty);
        // The result must not claim that a picture is gone when it stays after all
        run.Settings.Plan.SetNotSaved(recordId, [.. canSave ? current.Intersect(references, StringComparer.OrdinalIgnoreCase) : current]);
        if (references.SequenceEqual(current, StringComparer.OrdinalIgnoreCase))
        {
            return null;
        }

        if (canSave)
        {
            return keys;
        }

        AddIssue(run, handle, new ProductImportProblem("product_images_not_changed",
            $"'{handle}' has a picture that is not in the media library, so its pictures were not changed. Pick the pictures again in the backoffice.",
            images.FirstOrDefault(i => i.Url != null)?.RowNumber ?? 0, field));
        return null;
    }

    private Task<Guid?> ImportImageAsync(ProductImportRun run, string handle, string field, string url, int rowNumber, string? altText, CancellationToken ct) =>
        mediaService.ImportImageAsync(new DataSyncImportImageParameters
        {
            RunId = run.Context.Run.Id,
            Handle = handle,
            RowNumber = rowNumber,
            Field = field,
            ImageUrl = url,
            AltText = altText,
            ParentMediaId = mediaService.EnsureProductFolder(handle, run.FolderCache),
            ContinueOnFailure = run.Context.Options.ContinueOnImageFailure,
            Issues = run.Result.Issues,
            SessionCache = run.MediaCache
        }, ct);

    /// <param name="canWait">Tries again after the last product when the variant gets another SKU and cannot be saved now.</param>
    private async Task<bool> SyncVariantAsync(ProductImportRun run, string handle, ProductRoot root, ProductVariantUpdate update, bool canWait, CancellationToken ct)
    {
        if (update.HasVariantChanges && !await UpdateVariantAsync(run, handle, root, update, canWait, ct))
        {
            if (!canWait || !run.VariantsWaitingForSku.Any(w => ReferenceEquals(w.Update, update)))
            {
                run.Context.Plan.SetNotSaved(update.Variant.Id);
            }

            return false;
        }

        foreach (var price in update.MarketPrices)
        {
            run.AddMarketPrice(price);
        }

        return true;
    }

    private async Task<bool> UpdateVariantAsync(ProductImportRun run, string handle, ProductRoot root, ProductVariantUpdate update, bool canWait, CancellationToken ct)
    {
        var variant = update.Variant;
        var rowNumber = update.Row.RowNumber;
        if (update.FirstImage != null || update.RemovedImages.Count > 0)
        {
            var images = variant.Images.Skip(update.FirstImage != null ? 1 : 0).Except(update.RemovedImages).Select(i => new ProductImageSource(i)).ToList();
            if (update.FirstImage != null)
            {
                images.Insert(0, update.FirstImage);
            }

            if (await SaveImagesAsync(run, handle, "VariantImage", images, variant.Images, variant.Id, ct) is { } keys)
            {
                update.Edit().Images = keys;
            }
        }

        var stock = update.Stock;
        var stockWarehouseId = stock?.WarehouseId;
        if (stock is { WarehouseId: null, Quantity: not null })
        {
            stockWarehouseId = await ChooseStockWarehouseAsync(root.Id, run.DefaultWarehouseId, ct);
        }

        if (update.Fields == null && stock == null)
        {
            return true;
        }

        var live = variant.ProductWarehouses.FirstOrDefault(w => w.WarehouseId == stockWarehouseId)?.Stock;
        var fields = update.Edit();
        for (var attempt = 1; ; attempt++)
        {
            fields.WarehouseStock = stock == null ? null : BuildStock(stock, stockWarehouseId, live);
            var updateRes = await productService.UpdateVariant(root.Id, variant.Id, fields, ct);
            if (updateRes.Success)
            {
                return true;
            }

            var conflict = updateRes.Messages.OfType<StockConflictMessage>().FirstOrDefault()?.Conflict;
            if (conflict == null && canWait && fields.Sku != null)
            {
                run.VariantsWaitingForSku.Add((handle, root, update));
                return false;
            }

            if (conflict == null || stock == null || attempt >= MaxStockWriteAttempts)
            {
                AddIssue(run, handle, new ProductImportProblem("update_variant_failed",
                    $"Variant '{update.Row.Get("VariantSku") ?? variant.Sku ?? variant.Id.ToString()}' update issue: {string.Join("; ", updateRes.Messages.Select(m => m.Message))}",
                    rowNumber, "VariantSku"));
                return false;
            }

            if (stock.ExportedOnHand.HasValue)
            {
                AddIssue(run, handle, new ProductImportProblem("product_stock_moved",
                    $"Stock of variant '{variant.Sku ?? variant.Id.ToString()}' changed from {stock.ExportedOnHand} to {conflict.LiveStock} since the file was exported, so {stock.Quantity} was not saved. " +
                    $"Export again, or clear the \"{ProductExportCells.OnHandHeader}\" cell to set the figure anyway.",
                    rowNumber, "VariantInventoryQty"));
                stock = stock.TrackStock.HasValue ? stock with { Quantity = null } : null;
                continue;
            }

            // Sold or received since the import read it: the same difference is applied to the live figure
            live = conflict.LiveStock;
        }
    }

    private static List<UpdateWarehouseStockDto> BuildStock(ProductStockUpdate stock, Guid? warehouseId, int? live)
    {
        var rows = stock.TrackedWarehouseIds.Where(_ => stock.TrackStock.HasValue)
            .Select(id => new UpdateWarehouseStockDto { WarehouseId = id, TrackStock = stock.TrackStock })
            .ToList();
        if (stock.Quantity is not { } quantity || warehouseId is not { } id)
        {
            return rows;
        }

        var row = rows.FirstOrDefault(r => r.WarehouseId == id);
        if (row == null)
        {
            row = new UpdateWarehouseStockDto { WarehouseId = id, TrackStock = stock.TrackStock };
            rows.Add(row);
        }

        row.Stock = stock.ExportedOnHand.HasValue || live == null ? quantity : DataSyncHelpers.AddStockDifference(live.Value, stock.KnownOnHand, quantity);
        row.ExpectedStock = live == null ? null : stock.ExportedOnHand ?? live;
        return rows;
    }

    /// <summary>
    /// For a variant without a stock row: the warehouse of the product, or else the default warehouse, which is then
    /// linked to the product.
    /// </summary>
    private async Task<Guid?> ChooseStockWarehouseAsync(Guid rootId, Guid? defaultWarehouseId, CancellationToken ct)
    {
        List<Guid> linked;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            linked = await scope.ExecuteWithContextAsync(async db =>
                await db.ProductRootWarehouses.AsNoTracking()
                    .Where(w => w.ProductRootId == rootId)
                    .OrderBy(w => w.PriorityOrder)
                    .Select(w => w.WarehouseId)
                    .ToListAsync(ct));
            scope.Complete();
        }

        if (linked.Count > 0)
        {
            return defaultWarehouseId.HasValue && linked.Contains(defaultWarehouseId.Value) ? defaultWarehouseId : linked[0];
        }

        if (defaultWarehouseId.HasValue)
        {
            await warehouseService.AddWarehouseToProductRoot(new AddWarehouseToProductRootParameters
            {
                ProductRootId = rootId,
                WarehouseId = defaultWarehouseId.Value,
                PriorityOrder = 1
            }, ct);
        }

        return defaultWarehouseId;
    }

    /// <summary>
    /// Rows with only the fields that were sent lack some that a new product needs. They are only filled in here, because
    /// for an existing product they would replace its own values.
    /// </summary>
    private static void FillInNewProduct(string handle, List<DataSyncMappedRow> rows)
    {
        if (rows.All(r => r.Get("Type") == null))
        {
            Fill(rows[0], "Type", "General");
        }

        if (rows.All(r => r.Get("Status") == null) && rows.Any(r => r.GetBool("Published") == false))
        {
            Fill(rows[0], "Status", "draft");
        }

        var variants = rows.Where(r => IsVariantRow(r) || r == rows[0]).ToList();
        if (rows.All(r => r.Get("Option1Name") == null) && variants.Any(r => r.Get("Option1Value") != null))
        {
            Fill(rows[0], "Option1Name", "Option");
        }

        var hasOptions = HasIncomingVariantOptions(rows);
        for (var i = 0; i < variants.Count; i++)
        {
            if (variants[i].Get("VariantSku") == null)
            {
                Fill(variants[i], "VariantSku", $"{handle.ToUpperInvariant()}-{(hasOptions ? $"{i + 1}" : $"{i + 1:00}")}");
            }
        }

        static void Fill(DataSyncMappedRow row, string field, string value)
        {
            if (row.GetSourceColumn(field) is { } column)
            {
                row.RawRow[column] = value;
            }
        }
    }

    private async Task<(int LocalizedHtmlImages, int VariantsSynced)> CreateProductAsync(
        ProductImportRun run,
        string handle,
        List<DataSyncMappedRow> rows,
        CancellationToken ct)
    {
        var context = run.Context;
        var result = run.Result;
        var opts = context.Options;
        var primary = rows[0];
        if (run.Settings.IsPartialFile)
        {
            FillInNewProduct(handle, rows);
        }

        var defaultWarehouseId = run.DefaultWarehouseId;
        var title = First("Title") ?? handle;
        var rawBodyHtml = rows.Select(r => r.GetRaw("BodyHtml")).FirstOrDefault(b => !string.IsNullOrWhiteSpace(b));
        var vendor = First("Vendor");
        var typeName = First("Type");
        var productCategory = First("ProductCategory");
        var tags = First("Tags");
        var collectionRaw = First("Collection");
        var seoTitle = First("SeoTitle");
        var seoDesc = First("SeoDescription");
        var googleCategory = First("GoogleProductCategory") ?? productCategory;
        var googleCondition = First("GoogleCondition");

        if (run.Settings.TruncatesText)
        {
            seoTitle = DataSyncHelpers.Truncate(seoTitle, 100);
            seoDesc = DataSyncHelpers.Truncate(seoDesc, 200);
            googleCategory = DataSyncHelpers.Truncate(googleCategory, 1000);
            googleCondition = DataSyncHelpers.Truncate(googleCondition, 20);
            vendor = DataSyncHelpers.Truncate(vendor, 150);
        }

        // Inherit Published & Status from row 1 onto all variants
        var status = ParseProductStatus(First("Status")) ?? ProductStatus.Active;
        var publishedDefault = rows.Select(r => r.GetBool("Published")).FirstOrDefault(b => b.HasValue) ?? true;
        var isPublishedRoot = publishedDefault && status == ProductStatus.Active;

        // Resolve ProductType, Collections, TaxGroup
        var productType = await ResolveProductTypeAsync(typeName, null, opts.CreateMissingProductTypes, run.ProductTypes, ct);
        if (productType == null)
        {
            AddIssue(run, handle, new ProductImportProblem("product_type_missing", $"Could not resolve or create ProductType for '{handle}'.", primary.RowNumber, IsError: true));
            return (0, 0);
        }

        var collectionIds = await ResolveCollectionsAsync(
            DataSyncNameList.Parse(collectionRaw, run.Collections.Keys), opts.CreateMissingCollections, run.Collections, ct);
        var variantRows = rows.Where(IsVariantRow).ToList();
        if (variantRows.Count == 0)
        {
            variantRows = [primary];
        }

        var anyTaxable = variantRows.Any(r => r.GetBool("VariantTaxable") ?? true);
        var taxCode = variantRows.Select(r => r.Get("VariantTaxCode")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var taxGroup = await ResolveTaxGroupAsync(taxCode, anyTaxable, null, opts, run.TaxGroups, run.TaxGroupByName, ct);
        if (taxGroup == null)
        {
            AddIssue(run, handle, new ProductImportProblem("tax_group_missing", $"Could not resolve TaxGroup for '{handle}'.", primary.RowNumber, IsError: true));
            return (0, 0);
        }

        var effectiveTaxRate = anyTaxable ? opts.SourceTaxRatePercent ?? taxGroup.TaxPercentage : 0m;

        // Media import (sorted by Image Position) + Body HTML CDN localization
        var rootImageEntries = rows
            .Select((r, idx) => new
            {
                Url = r.Get("ImageSrc"),
                Pos = r.GetInt("ImagePosition") ?? (10000 + idx),
                Alt = r.Get("ImageAltText"),
                RowNum = r.RowNumber
            })
            .Where(x => !string.IsNullOrWhiteSpace(x.Url))
            .OrderBy(x => x.Pos)
            .DistinctBy(x => x.Url, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var rootImageKeys = new List<Guid>();
        foreach (var entry in rootImageEntries)
        {
            if (await ImportImageAsync(run, handle, "ImageSrc", entry.Url!, entry.RowNum, entry.Alt, ct) is { } key)
            {
                rootImageKeys.Add(key);
            }
        }

        var (sanitizedHtml, localizedCount) = await mediaService.SanitizeAndLocalizeHtmlAsync(new DataSyncLocalizeHtmlParameters
        {
            RunId = context.Run.Id,
            Handle = handle,
            RawHtml = rawBodyHtml,
            LocalizeShopifyCdnImages = opts.LocalizeBodyHtmlImages,
            ParentMediaId = mediaService.EnsureProductFolder(handle, run.FolderCache),
            ContinueOnFailure = opts.ContinueOnImageFailure,
            Issues = result.Issues,
            SessionCache = run.MediaCache
        }, ct);

        // Build default package from first variant's weight/dimensions
        var firstVariantRow = variantRows[0];
        var defaultPackage = BuildPackageDto(firstVariantRow);
        var allNoShipping = variantRows.All(r => r.GetBool("VariantRequiresShipping") == false);
        var hasVariantOptions = HasIncomingVariantOptions(rows);
        var isDigitalProduct = allNoShipping && !hasVariantOptions;
        if (allNoShipping && hasVariantOptions)
        {
            AddIssue(run, handle, DigitalProductWithVariants(handle, primary.RowNumber));
        }

        var filePrice = firstVariantRow.GetDecimal("VariantPrice") ?? 0m;
        var initialPrice = run.Settings.PriceConversion(effectiveTaxRate)?.Invoke(filePrice) ?? run.Settings.Round(filePrice, null);
        var parsedTags = tags == null ? null : DataSyncNameList.Parse(tags, []);
        var createRes = await productService.CreateProductRoot(new CreateProductRootDto
        {
            RootName = DataSyncHelpers.Truncate(title, 500) ?? handle,
            ProductTypeId = productType.Id,
            TaxGroupId = taxGroup.Id,
            CollectionIds = collectionIds,
            WarehouseIds = defaultWarehouseId.HasValue ? [defaultWarehouseId.Value] : null,
            RootImages = rootImageKeys.Count > 0 ? rootImageKeys : null,
            IsDigitalProduct = isDigitalProduct,
            Status = status,
            GoogleShoppingFeedCategory = googleCategory,
            Vendor = vendor,
            Tags = parsedTags,
            ShoppingFeedBrand = vendor,
            ShoppingFeedCondition = googleCondition,
            DefaultVariant = new CreateVariantDto
            {
                Name = title,
                Sku = DataSyncHelpers.Truncate(firstVariantRow.Get("VariantSku"), 150),
                Gtin = DataSyncHelpers.Truncate(ProductImportReader.Barcode(firstVariantRow), 150),
                Price = initialPrice,
                CostOfGoods = firstVariantRow.GetDecimal("CostPerItem") ?? 0m,
                AvailableForPurchase = isPublishedRoot,
                CanPurchase = isPublishedRoot
            }
        }, ct);
        if (!createRes.Success || createRes.ResultObject == null)
        {
            AddIssue(run, handle, new ProductImportProblem("create_product_failed",
                $"Failed to create product '{handle}': {string.Join("; ", createRes.Messages.Select(m => m.Message))}", primary.RowNumber, IsError: true));
            return (localizedCount, 0);
        }

        var productRootId = createRes.ResultObject.Id;
        var rootUrl = DataSyncHelpers.BuildTargetProductUrl(handle, opts);
        result.ItemsCreated++;
        var createdRecord = recordFactory.Create(context.Run.Id, "ProductRoot", productRootId, DataSyncRecordAction.Created, handle);
        result.Records.Add(createdRecord);
        context.SharedRecords.Add(createdRecord);

        // Fields the create call does not take (URL, description, SEO, default packages)
        var updateRootRes = await productService.UpdateProductRoot(productRootId, new UpdateProductRootDto
        {
            RootUrl = rootUrl,
            KeepUrlWhenRefused = true,
            Description = ToTipTapJson(sanitizedHtml),
            DefaultPackageConfigurations = defaultPackage != null ? [defaultPackage] : null,
            PageTitle = seoTitle,
            MetaDescription = seoDesc
        }, ct);
        if (!updateRootRes.Success)
        {
            AddIssue(run, handle, new ProductImportProblem("update_product_root_warning",
                $"Warnings updating product '{handle}': {string.Join("; ", updateRootRes.Messages.Select(m => m.Message))}", primary.RowNumber));
        }
        else
        {
            AddUrlWarnings(run, handle, updateRootRes, primary.RowNumber);
            rootUrl = updateRootRes.ResultObject?.RootUrl ?? rootUrl;
        }

        // Persist Shopify ExtendedData keys (vendor, tags, handle, category, metafields)
        await SaveRootExtendedDataAsync(
            productRootId,
            handle,
            vendor,
            tags,
            typeName,
            productCategory,
            collectionRaw,
            allNoShipping ? false : null,
            primary,
            ct);
        AddRedirect(run, handle, rootUrl);

        List<ProductImportProblem> problems = [];
        var extendedData = ProductExtendedReader.ReadExtendedData(new Dictionary<string, object>(), isDigitalProduct, rows, problems);
        if (extendedData.Count > 0)
        {
            await SaveExtendedDataChangesAsync(productRootId, extendedData, ct);
        }

        var options = BuildNewOptions(rows, opts.NormalizeOptionValues);
        ProductExtendedReader.ApplyAddonOptions(options, rows, problems);
        ProductExtendedReader.ApplyOptionTypes(options, rows, problems);
        problems.ForEach(p => AddIssue(run, handle, p));
        if (options.Count > 0)
        {
            var saveOptRes = await productService.SaveProductOptions(productRootId, options, ct);
            if (!saveOptRes.Success)
            {
                AddIssue(run, handle, new ProductImportProblem("save_options_failed",
                    $"Failed to save options for '{handle}': {string.Join("; ", saveOptRes.Messages.Select(m => m.Message))}", primary.RowNumber, IsError: true));
                return (localizedCount, 0);
            }
        }

        var root = (await LoadRootsAsync([productRootId], ct)).GetValueOrDefault(productRootId);
        var variantsSynced = root == null
            ? 0
            : await WriteNewVariantsAsync(
                run, root, handle, variantRows, root.Products.ToList(), findValueIds: null, isNewProduct: true, isPublishedRoot, effectiveTaxRate, ct);
        return (localizedCount, variantsSynced);

        string? First(string field) => rows.Select(r => r.Get(field)).FirstOrDefault(v => v != null);
    }

    /// <summary>
    /// Fills in variants this import has just made. New combinations that have no row are taken off sale.
    /// </summary>
    /// <param name="findValueIds">Finds the option values of a row, or null when its option columns say it.</param>
    private async Task<int> WriteNewVariantsAsync(
        ProductImportRun run,
        ProductRoot root,
        string handle,
        List<DataSyncMappedRow> variantRows,
        List<Product> newVariants,
        Func<DataSyncMappedRow, HashSet<Guid>?>? findValueIds,
        bool isNewProduct,
        bool isPublishedRoot,
        decimal effectiveTaxRate,
        CancellationToken ct)
    {
        var opts = run.Context.Options;
        var variantOptions = ProductExportCells.OptionColumns(root);
        var matchedVariantIds = new HashSet<Guid>();
        var savedVariantIds = new HashSet<Guid>();
        var waitingCount = 0;
        var stockWarehouseId = isNewProduct ? run.DefaultWarehouseId : await ChooseStockWarehouseAsync(root.Id, run.DefaultWarehouseId, ct);
        List<(DataSyncMappedRow Row, Product Variant)> matches = [];

        foreach (var row in variantRows)
        {
            var sku = row.Get("VariantSku");
            var valueIds = findValueIds?.Invoke(row);
            var variant = (valueIds == null
                              ? MatchVariant(newVariants, variantOptions, row, sku, opts.NormalizeOptionValues, matchedVariantIds)
                              : newVariants.FirstOrDefault(p => ProductExportCells.OptionValueIds(p).SetEquals(valueIds))) ??
                          (newVariants.Count == 1 && variantOptions.Count == 0 && matchedVariantIds.Count == 0 ? newVariants[0] : null);
            if (variant == null)
            {
                AddIssue(run, handle, new ProductImportProblem("variant_not_matched",
                    $"Could not match variant row {row.RowNumber} (SKU '{sku}') on product '{handle}'.", row.RowNumber, "VariantSku"));
                continue;
            }

            matchedVariantIds.Add(variant.Id);
            matches.Add((row, variant));
        }

        // A row can ask for the SKU that was generated for the variant of another row
        foreach (var (row, variant) in SkuMoveOrder.Sort(matches, m => m.Variant.Sku, m => m.Row.Get("VariantSku")))
        {
            var sku = row.Get("VariantSku");
            var barcode = ProductImportReader.Barcode(row);
            var hsCode = row.Get("HsCode");
            if (run.Settings.TruncatesText)
            {
                sku = DataSyncHelpers.Truncate(sku, 150);
                barcode = DataSyncHelpers.Truncate(barcode, 150);
                hsCode = DataSyncHelpers.Truncate(hsCode, 10);
            }

            var image = row.Get("VariantImage") is { } imageUrl
                ? await ImportImageAsync(run, handle, "VariantImage", imageUrl, row.RowNumber, null, ct)
                : null;
            var package = BuildPackageDto(row);
            var available = isPublishedRoot && (row.GetBool("Published") ?? true);
            var updateDto = new UpdateVariantDto
            {
                Default = isNewProduct && row == variantRows[0] ? true : null,
                Sku = sku,
                Gtin = barcode,
                CostOfGoods = row.GetDecimal("CostPerItem"),
                AvailableForPurchase = available,
                CanPurchase = available,
                Images = image.HasValue ? [image.Value] : null,
                HsCode = hsCode,
                PackageConfigurations = package != null ? [package] : null,
                WarehouseStock = BuildNewStock(row, stockWarehouseId)
            };

            var price = ProductPriceReader.Read(
                // Without confirmation: the variant is new, so nothing of it can be lost
                new DataSyncRowChanges(row, new DataSyncImportPlan(), variant.Id),
                ProductPrice.From(variant),
                run.Settings.UtcNow,
                run.Settings.PriceConversion(effectiveTaxRate),
                value => run.Settings.Round(value, null),
                out var priceProblem);
            (price ?? ProductPrice.From(variant)).ApplyTo(updateDto);
            if (priceProblem != null)
            {
                AddIssue(run, handle, priceProblem);
            }

            var updateRes = await productService.UpdateVariant(root.Id, variant.Id, updateDto, ct);
            if (!updateRes.Success && sku != null && !isNewProduct)
            {
                // It is in the shop already, so only its SKU can wait until another variant gives that up
                updateDto.Sku = null;
                updateRes = await productService.UpdateVariant(root.Id, variant.Id, updateDto, ct);
                if (updateRes.Success)
                {
                    var skuUpdate = new ProductVariantUpdate(row, variant);
                    skuUpdate.Edit().Sku = sku;
                    run.VariantsWaitingForSku.Add((handle, root, skuUpdate));
                    waitingCount++;
                }
            }

            if (updateRes.Success)
            {
                savedVariantIds.Add(variant.Id);
                CollectMarketPriceListEntries(row, variant.Id, run);
            }
            else
            {
                AddIssue(run, handle, new ProductImportProblem("update_variant_failed",
                    $"Variant '{sku ?? variant.Id.ToString()}' update issue: {string.Join("; ", updateRes.Messages.Select(m => m.Message))}",
                    row.RowNumber, "VariantSku"));
            }
        }

        foreach (var extraVariant in newVariants.Where(p => !savedVariantIds.Contains(p.Id)))
        {
            await productService.UpdateVariant(root.Id, extraVariant.Id, new UpdateVariantDto
            {
                AvailableForPurchase = false,
                CanPurchase = false
            }, ct);
        }

        // A variant that waits counts when it has its SKU
        return savedVariantIds.Count - waitingCount;
    }

    /// <summary>
    /// A blank tracker means that the other system does not track the item. Without a tracker column the quantity is
    /// tracked, because it would have no effect otherwise.
    /// </summary>
    private static List<UpdateWarehouseStockDto>? BuildNewStock(DataSyncMappedRow row, Guid? warehouseId)
    {
        var quantity = row.GetInt("VariantInventoryQty");
        var tracker = ProductImportReader.ReadTracker(row);
        return warehouseId == null || (quantity == null && tracker == null)
            ? null
            :
            [
                new UpdateWarehouseStockDto
                {
                    WarehouseId = warehouseId.Value,
                    Stock = quantity.HasValue ? Math.Max(0, quantity.Value) : null,
                    TrackStock = tracker ?? !row.HasColumn("VariantInventoryTracker")
                }
            ];
    }

    private void AddIssue(ProductImportRun run, string handle, ProductImportProblem problem) =>
        run.Result.Issues.Add(issueFactory.Create(
            run.Context.Run.Id,
            problem.IsError ? DataSyncIssueSeverity.Error : DataSyncIssueSeverity.Warning,
            DataSyncStage.Import,
            problem.Code,
            problem.Message,
            problem.RowNumber,
            handle,
            field: problem.Field));

    /// <summary>
    /// Adds a 301 redirect from the Shopify URL of a product to its URL here. Our own files did not come from there.
    /// </summary>
    private void AddUrlWarnings(ProductImportRun run, string handle, CrudResult<ProductRoot> saved, int rowNumber)
    {
        foreach (var message in saved.Messages)
        {
            AddIssue(run, handle, new ProductImportProblem("product_url_kept", $"Product '{handle}': {message.Message}", rowNumber, "Handle"));
        }
    }

    private static void AddRedirect(ProductImportRun run, string handle, string rootUrl)
    {
        var sourcePath = $"/products/{handle.Trim().Trim('/')}";
        var targetPath = "/" + rootUrl.Trim('/');
        if (!run.Settings.IsOwnFile && !string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            run.Result.RedirectRows.Add(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["SourcePath"] = sourcePath,
                ["TargetPath"] = targetPath,
                ["StatusCode"] = "301",
                ["Handle"] = handle
            });
        }
    }

    internal static ProductImportProblem DigitalProductWithVariants(string handle, int rowNumber) =>
        new(DigitalWithVariantsCode,
            $"Product '{handle}' has Variant Requires Shipping = false with multiple variants. Imported with all variants preserved as a standard product (Merchello digital products support single-variant roots with add-on options).",
            rowNumber, "VariantRequiresShipping");

    private async Task SaveExtendedDataChangesAsync(Guid productRootId, IReadOnlyDictionary<string, object?> changes, CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var root = await db.RootProducts.FirstOrDefaultAsync(r => r.Id == productRootId, ct);
            if (root == null)
            {
                return false;
            }

            foreach (var (key, change) in changes)
            {
                if (change == null)
                {
                    root.ExtendedData.Remove(key);
                }
                else
                {
                    root.ExtendedData[key] = change;
                }
            }

            db.Entry(root).Property(r => r.ExtendedData).IsModified = true;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();
    }

    private Product? MatchVariant(
        List<Product> products,
        List<ProductOption> variantOptions,
        DataSyncMappedRow row,
        string? sku,
        bool normalizeOptionValues,
        HashSet<Guid> alreadyMatched)
    {
        // 1. Exact option-value key set match
        if (variantOptions.Count > 0)
        {
            var expectedValueIds = new HashSet<Guid>();
            var allResolved = true;

            for (var o = 0; o < variantOptions.Count; o++)
            {
                var rawVal = row.Get($"Option{o + 1}Value");
                if (string.IsNullOrWhiteSpace(rawVal))
                {
                    allResolved = false;
                    break;
                }

                var normalizedVal = normalizeOptionValues ? csvEngine.NormalizeOptionValue(rawVal) : rawVal.Trim();
                var optVal = variantOptions[o].ProductOptionValues.FirstOrDefault(v =>
                    string.Equals(v.Name, normalizedVal, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(v.Name, rawVal.Trim(), StringComparison.OrdinalIgnoreCase));

                if (optVal == null)
                {
                    allResolved = false;
                    break;
                }

                expectedValueIds.Add(optVal.Id);
            }

            if (allResolved && expectedValueIds.Count == variantOptions.Count)
            {
                var byOptions = products.FirstOrDefault(p =>
                {
                    if (alreadyMatched.Contains(p.Id) || string.IsNullOrWhiteSpace(p.VariantOptionsKey))
                    {
                        return false;
                    }

                    var keys = p.VariantOptionsKey
                        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                        .Where(g => g != Guid.Empty)
                        .ToHashSet();

                    return keys.SetEquals(expectedValueIds);
                });

                if (byOptions != null)
                {
                    return byOptions;
                }
            }
        }

        // 2. Fallback by SKU
        if (!string.IsNullOrWhiteSpace(sku))
        {
            var bySku = products.FirstOrDefault(p =>
                !alreadyMatched.Contains(p.Id) &&
                string.Equals(p.Sku, sku, StringComparison.OrdinalIgnoreCase));
            if (bySku != null)
            {
                return bySku;
            }
        }

        return null;
    }

    private List<SaveProductOptionDto> BuildNewOptions(List<DataSyncMappedRow> rows, bool normalizeOptionValues)
    {
        List<SaveProductOptionDto> options = [];
        for (var column = 1; column <= ProductExportCells.MaxOptions; column++)
        {
            var name = rows.Select(r => r.Get($"Option{column}Name")).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            var values = rows.Select(r => r.Get($"Option{column}Value")).OfType<string>().ToList();
            // Shopify writes the option "Title" with the value "Default Title" for a product without variants
            if (string.IsNullOrWhiteSpace(name) || values.Count == 0 || values.All(v => DataSyncHelpers.IsDefaultPlaceholderOption(name, v)))
            {
                continue;
            }

            var option = ProductOptionReader.CreateOption(name, column - 1);
            option.Values = values
                .Select(v => normalizeOptionValues ? csvEngine.NormalizeOptionValue(v) : v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Select((value, index) => new SaveOptionValueDto { Name = value, FullName = $"{name}: {value}", SortOrder = index })
                .ToList();
            options.Add(option);
        }

        return options;
    }

    internal static bool IsVariantRow(DataSyncMappedRow row) =>
        ProductExportCells.VariantId(row).HasValue ||
        row.Get("VariantInventoryQty") != null ||
        !string.IsNullOrWhiteSpace(row.Get("VariantSku")) ||
        row.GetDecimal("VariantPrice").HasValue ||
        !string.IsNullOrWhiteSpace(row.Get("Option1Value"));

    private static ProductPackageDto? BuildPackageDto(DataSyncMappedRow row)
    {
        var weightKg = DataSyncHelpers.ConvertWeightToKg(row.GetDecimal("VariantGrams"), ProductImportReader.WeightUnit(row));
        var dimUnit = row.Get("VariantPackedDimensionUnit");
        var lengthCm = DataSyncHelpers.ConvertDimensionToCm(row.GetDecimal("VariantPackedLength"), dimUnit);
        var widthCm = DataSyncHelpers.ConvertDimensionToCm(row.GetDecimal("VariantPackedWidth"), dimUnit);
        var heightCm = DataSyncHelpers.ConvertDimensionToCm(row.GetDecimal("VariantPackedHeight"), dimUnit);

        if (weightKg <= 0m && !lengthCm.HasValue && !widthCm.HasValue && !heightCm.HasValue)
        {
            return null;
        }

        return new ProductPackageDto
        {
            Weight = weightKg,
            LengthCm = lengthCm,
            WidthCm = widthCm,
            HeightCm = heightCm
        };
    }

    private Task<HashSet<Guid>?> ResolveAllowedProductRootIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

    private async Task<ProductType?> ResolveProductTypeAsync(
        string? typeName,
        Guid? existingProductTypeId,
        bool createMissing,
        Dictionary<string, ProductType> cache,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(typeName))
        {
            if (cache.TryGetValue(typeName, out var found))
            {
                return found;
            }

            if (createMissing)
            {
                var created = await productTypeService.CreateProductType(typeName, ct);
                if (created.Success && created.ResultObject != null)
                {
                    cache[typeName] = created.ResultObject;
                    return created.ResultObject;
                }
            }
        }

        if (existingProductTypeId.HasValue)
        {
            var byId = cache.Values.FirstOrDefault(t => t.Id == existingProductTypeId.Value);
            if (byId != null)
            {
                return byId;
            }
        }

        if (cache.Count > 0)
        {
            return cache.Values.First();
        }

        var fallback = await productTypeService.CreateProductType("General", ct);
        if (fallback.Success && fallback.ResultObject != null)
        {
            cache["General"] = fallback.ResultObject;
            return fallback.ResultObject;
        }

        return null;
    }

    private async Task<List<Guid>> ResolveCollectionsAsync(
        IReadOnlyList<string> names,
        bool createMissing,
        Dictionary<string, ProductCollection> cache,
        CancellationToken ct)
    {
        var ids = new List<Guid>();
        foreach (var name in names)
        {
            if (cache.TryGetValue(name, out var col))
            {
                ids.Add(col.Id);
            }
            else if (createMissing)
            {
                var created = await productCollectionService.CreateProductCollection(name, ct);
                if (created.Success && created.ResultObject != null)
                {
                    cache[name] = created.ResultObject;
                    ids.Add(created.ResultObject.Id);
                }
            }
        }

        return ids.Distinct().ToList();
    }

    private async Task<TaxGroup?> ResolveTaxGroupAsync(
        string? taxCode,
        bool anyTaxable,
        Guid? existingTaxGroupId,
        DataSyncImportOptionsDto opts,
        List<TaxGroup> allTaxGroups,
        Dictionary<string, TaxGroup> byName,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(taxCode) && byName.TryGetValue(taxCode, out var named))
        {
            return named;
        }

        if (!anyTaxable)
        {
            if (byName.TryGetValue(NoTaxGroupName, out var noTax))
            {
                return noTax;
            }

            var zeroGroup = allTaxGroups.FirstOrDefault(t => t.TaxPercentage == 0m);
            if (zeroGroup != null)
            {
                return zeroGroup;
            }

            var createdNoTax = await taxService.CreateTaxGroup(NoTaxGroupName, 0m, ct);
            if (createdNoTax.Success && createdNoTax.ResultObject != null)
            {
                allTaxGroups.Add(createdNoTax.ResultObject);
                byName[NoTaxGroupName] = createdNoTax.ResultObject;
                return createdNoTax.ResultObject;
            }
        }

        if (opts.DefaultTaxGroupId.HasValue)
        {
            var chosen = allTaxGroups.FirstOrDefault(t => t.Id == opts.DefaultTaxGroupId.Value);
            if (chosen != null)
            {
                return chosen;
            }
        }

        if (existingTaxGroupId.HasValue)
        {
            var existing = allTaxGroups.FirstOrDefault(t => t.Id == existingTaxGroupId.Value);
            if (existing != null)
            {
                return existing;
            }
        }

        if (allTaxGroups.Count > 0)
        {
            return allTaxGroups[0];
        }

        var fallback = await taxService.CreateTaxGroup(NoTaxGroupName, 0m, ct);
        if (fallback.Success && fallback.ResultObject != null)
        {
            allTaxGroups.Add(fallback.ResultObject);
            byName[NoTaxGroupName] = fallback.ResultObject;
            return fallback.ResultObject;
        }

        return null;
    }

    private async Task SaveRootExtendedDataAsync(
        Guid productRootId,
        string handle,
        string? vendor,
        string? tags,
        string? typeName,
        string? productCategory,
        string? collectionRaw,
        bool? requiresShippingOverride,
        DataSyncMappedRow primaryRow,
        CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var root = await db.RootProducts.FirstOrDefaultAsync(r => r.Id == productRootId, ct);
            if (root == null)
            {
                return false;
            }

            root.ExtendedData[ShopifyHandleKey] = handle;
            if (!string.IsNullOrWhiteSpace(vendor))
            {
                root.ExtendedData[ShopifyVendorKey] = vendor;
            }

            if (!string.IsNullOrWhiteSpace(tags))
            {
                root.ExtendedData[ShopifyTagsKey] = tags;
            }

            if (!string.IsNullOrWhiteSpace(typeName))
            {
                root.ExtendedData[ShopifyTypeKey] = typeName;
            }

            if (!string.IsNullOrWhiteSpace(productCategory))
            {
                root.ExtendedData[ShopifyProductCategoryKey] = productCategory;
            }

            if (!string.IsNullOrWhiteSpace(collectionRaw))
            {
                root.ExtendedData[ShopifyCollectionKey] = collectionRaw;
            }

            if (requiresShippingOverride.HasValue)
            {
                root.ExtendedData[ShopifyRequiresShippingKey] = requiresShippingOverride.Value;
            }

            // Preserve any Shopify metafield columns from the raw row
            foreach (var kvp in primaryRow.RawRow.Values)
            {
                if (kvp.Key.Contains("product.metafields.", StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    root.ExtendedData[$"Shopify:Metafield:{kvp.Key}"] = kvp.Value.Trim();
                }
            }

            db.Entry(root).Property(r => r.ExtendedData).IsModified = true;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();
    }

    internal static ProductStatus? ParseProductStatus(string? rawStatus) =>
        rawStatus?.Trim().ToLowerInvariant() switch
        {
            "active" => ProductStatus.Active,
            "draft" => ProductStatus.Draft,
            "archived" => ProductStatus.Archived,
            _ => null
        };

    internal static bool HasIncomingVariantOptions(IReadOnlyList<DataSyncMappedRow> rows)
    {
        for (var optIdx = 1; optIdx <= 3; optIdx++)
        {
            var optName = rows.Select(r => r.Get($"Option{optIdx}Name")).FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));
            if (string.IsNullOrWhiteSpace(optName))
            {
                continue;
            }

            var rawValues = rows
                .Select(r => r.Get($"Option{optIdx}Value"))
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Cast<string>()
                .ToList();

            if (rawValues.Count > 0 && !rawValues.All(v => DataSyncHelpers.IsDefaultPlaceholderOption(optName, v)))
            {
                return true;
            }
        }

        return false;
    }

    internal static List<(string MarketName, string PriceHeader, string? CompareAtHeader)> DetectMarketPriceColumns(
        IReadOnlyList<string> headers)
    {
        var compareAtByMarket = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            if (ShopifyProductHeaders.CompareAtPriceMarket(header) is { } marketName)
            {
                compareAtByMarket.TryAdd(marketName, header);
            }
        }

        var result = new List<(string MarketName, string PriceHeader, string? CompareAtHeader)>();
        var seenMarkets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in headers)
        {
            if (!header.StartsWith(MarketPriceHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var marketName = header[MarketPriceHeaderPrefix.Length..].Trim();
            if (string.IsNullOrWhiteSpace(marketName) || !seenMarkets.Add(marketName))
            {
                continue;
            }

            compareAtByMarket.TryGetValue(marketName, out var compareAtHeader);
            result.Add((marketName, header, compareAtHeader));
        }

        return result;
    }

    /// <param name="sharedRecords">Null for a preview, which creates no price list.</param>
    private async Task<List<ProductMarketPriceColumn>> ResolveMarketPriceColumnsAsync(
        DataSyncTableDocument document,
        Guid runId,
        List<DataSyncRunRecord>? sharedRecords,
        DataSyncProcessingResult result,
        CancellationToken ct)
    {
        var detectedColumns = DetectMarketPriceColumns(document.Headers);
        if (detectedColumns.Count == 0 || priceListService == null)
        {
            return [];
        }

        // Only resolve columns that actually contain at least one non-empty value in the CSV
        var populatedColumns = detectedColumns
            .Where(col => document.Rows.Any(r => !string.IsNullOrWhiteSpace(r[col.PriceHeader])))
            .ToList();
        if (populatedColumns.Count == 0)
        {
            return [];
        }

        var priceLists = (await priceListService.GetPriceListsAsync(includeInactive: true, ct)).ToList();
        var markets = marketService != null
            ? await marketService.GetMarketsAsync(includeInactive: true, ct)
            : [];

        var resolved = new List<ProductMarketPriceColumn>();

        foreach (var (marketName, priceHeader, compareAtHeader) in populatedColumns)
        {
            var (normalizedName, explicitCurrencyCode) = ExtractTrailingCurrencySuffix(marketName);
            var slugName = ProductInputValidation.SlugifyOptionAlias(normalizedName);

            // 1. Direct match against existing PriceList by Name or Alias
            var matchedPriceList = FindByName(priceLists, pl => (pl.Name, pl.Alias, pl.CurrencyCode), out var isAmbiguous);
            if (isAmbiguous)
            {
                AddAmbiguous("price lists");
                continue;
            }

            // 2. Match against existing Market by Name or Alias -> find or create an assigned PriceList
            if (matchedPriceList == null)
            {
                var matchedMarket = FindByName(markets, m => (m.Name, m.Alias, m.CurrencyCode), out isAmbiguous);
                if (isAmbiguous)
                {
                    AddAmbiguous("markets");
                    continue;
                }

                if (matchedMarket != null)
                {
                    matchedPriceList = priceLists
                        .Where(pl => pl.Assignments.Any(a =>
                            a.AssignmentType == PriceListAssignmentType.Market &&
                            a.MarketId == matchedMarket.Id))
                        .OrderBy(pl => pl.Priority)
                        .ThenBy(pl => pl.Name, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();

                    if (matchedPriceList == null)
                    {
                        if (!string.IsNullOrWhiteSpace(explicitCurrencyCode) &&
                            !string.Equals(explicitCurrencyCode, matchedMarket.CurrencyCode, StringComparison.OrdinalIgnoreCase))
                        {
                            result.Issues.Add(issueFactory.Create(
                                runId,
                                DataSyncIssueSeverity.Warning,
                                DataSyncStage.Import,
                                "market_price_list_currency_mismatch",
                                $"Market pricing column '{priceHeader}' specifies currency '{explicitCurrencyCode}', which does not match market '{matchedMarket.Name}' currency '{matchedMarket.CurrencyCode}'. Column skipped to prevent creating an unused price list or wrong-currency prices.",
                                field: priceHeader));
                            continue;
                        }

                        if (sharedRecords == null)
                        {
                            continue;
                        }

                        var aliasBase = string.IsNullOrWhiteSpace(matchedMarket.Alias)
                            ? ProductInputValidation.SlugifyOptionAlias(matchedMarket.Name)
                            : matchedMarket.Alias;
                        var candidateAlias = $"{aliasBase}-prices";
                        if (priceLists.Any(pl => string.Equals(pl.Alias, candidateAlias, StringComparison.OrdinalIgnoreCase)))
                        {
                            candidateAlias = $"{aliasBase}-prices-{Guid.NewGuid().ToString("N")[..6]}";
                        }

                        var createPlRes = await priceListService.CreatePriceListAsync(new CreatePriceListDto
                        {
                            Name = $"{matchedMarket.Name} Prices",
                            Alias = DataSyncHelpers.Truncate(candidateAlias, 100),
                            CurrencyCode = matchedMarket.CurrencyCode,
                            PricesIncludeTax = matchedMarket.PricesIncludeTax,
                            IsActive = true,
                            Assignments =
                            [
                                new PriceListAssignmentInputDto
                                {
                                    AssignmentType = PriceListAssignmentType.Market,
                                    MarketId = matchedMarket.Id
                                }
                            ]
                        }, ct);

                        if (createPlRes.Success && createPlRes.ResultObject != null)
                        {
                            matchedPriceList = createPlRes.ResultObject;
                            priceLists.Add(matchedPriceList);
                            var plRecord = recordFactory.Create(
                                runId,
                                "PriceList",
                                matchedPriceList.Id,
                                DataSyncRecordAction.Created,
                                matchedPriceList.Name);
                            result.Records.Add(plRecord);
                            sharedRecords.Add(plRecord);
                        }
                        else
                        {
                            result.Issues.Add(issueFactory.Create(
                                runId,
                                DataSyncIssueSeverity.Warning,
                                DataSyncStage.Import,
                                "market_price_list_create_failed",
                                $"Could not create price list for market '{matchedMarket.Name}' (column '{priceHeader}'): {string.Join("; ", createPlRes.Messages.Select(m => m.Message))}",
                                field: priceHeader));
                            continue;
                        }
                    }
                }
            }

            if (matchedPriceList == null)
            {
                result.Issues.Add(issueFactory.Create(
                    runId,
                    DataSyncIssueSeverity.Warning,
                    DataSyncStage.Import,
                    "market_price_list_not_found",
                    $"Market pricing column '{priceHeader}' was skipped because no matching Market or Price List named '{marketName}' exists in this store. Create the Market or Price List first and re-import.",
                    field: priceHeader));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(explicitCurrencyCode) &&
                !string.Equals(explicitCurrencyCode, matchedPriceList.CurrencyCode, StringComparison.OrdinalIgnoreCase))
            {
                result.Issues.Add(issueFactory.Create(
                    runId,
                    DataSyncIssueSeverity.Warning,
                    DataSyncStage.Import,
                    "market_price_list_currency_mismatch",
                    $"Market pricing column '{priceHeader}' specifies currency '{explicitCurrencyCode}', which does not match price list '{matchedPriceList.Name}' currency '{matchedPriceList.CurrencyCode}'. Column skipped to prevent wrong-currency prices.",
                    field: priceHeader));
                continue;
            }

            resolved.Add(new ProductMarketPriceColumn(
                PriceHeader: priceHeader,
                CompareAtHeader: compareAtHeader,
                PriceListId: matchedPriceList.Id,
                CurrencyCode: matchedPriceList.CurrencyCode));

            T? FindByName<T>(IEnumerable<T> items, Func<T, (string? Name, string? Alias, string? Currency)> describe, out bool hasSeveral) where T : class
            {
                var matches = items
                    .Select(i => (Item: i, Text: describe(i)))
                    .Where(i => Is(i.Text.Name, marketName) || Is(i.Text.Name, normalizedName) || Is(i.Text.Alias, marketName) || Is(i.Text.Alias, slugName))
                    .ToList();
                // The full name or the currency in the header can still say which one it is
                foreach (var isMeant in new Func<(string? Name, string? Alias, string? Currency), bool>[] { t => Is(t.Name, marketName), t => Is(t.Currency, explicitCurrencyCode) })
                {
                    if (matches.Count > 1 && matches.Where(m => isMeant(m.Text)).ToList() is { Count: > 0 } meant)
                    {
                        matches = meant;
                    }
                }

                hasSeveral = matches.Count > 1;
                return matches.Count == 1 ? matches[0].Item : null;
            }

            void AddAmbiguous(string kind) => result.Issues.Add(issueFactory.Create(
                runId,
                DataSyncIssueSeverity.Error,
                DataSyncStage.Import,
                AmbiguousPriceListCode,
                $"Several {kind} are named '{normalizedName}', so the prices in the column '{priceHeader}' were not imported. Give each of them its own name, or add its currency to the header, such as \"{MarketPriceHeaderPrefix}{normalizedName} (EUR)\".",
                field: priceHeader));

            static bool Is(string? value, string? name) => value != null && string.Equals(value.Trim(), name, StringComparison.OrdinalIgnoreCase);
        }

        return resolved;
    }

    private void CollectMarketPriceListEntries(DataSyncMappedRow row, Guid productId, ProductImportRun run)
    {
        foreach (var target in run.Settings.MarketPriceColumns)
        {
            if (DataSyncNumberParser.Parse(row.GetFromColumn(target.PriceHeader)).Value is not { } parsedPrice ||
                parsedPrice < 0m)
            {
                continue;
            }

            var price = currencyService.Round(parsedPrice, target.CurrencyCode);
            var compareAt = target.CompareAtHeader == null
                ? null
                : DataSyncNumberParser.Parse(row.GetFromColumn(target.CompareAtHeader)).Value;
            run.AddMarketPrice(new ProductMarketPriceUpdate(target.PriceListId, new UpsertPriceListEntryDto
            {
                ProductId = productId,
                CurrencyCode = target.CurrencyCode,
                Price = price,
                CompareAtPrice = compareAt > price ? currencyService.Round(compareAt.Value, target.CurrencyCode) : null,
                MinQuantity = 1
            }));
        }
    }

    private static (string Name, string? CurrencyCode) ExtractTrailingCurrencySuffix(string marketName)
    {
        var trimmed = marketName.Trim();
        if (trimmed.Length > 6 && trimmed.EndsWith(')'))
        {
            var openIdx = trimmed.LastIndexOf('(');
            if (openIdx > 0 && trimmed.Length - openIdx == 5)
            {
                var inside = trimmed[(openIdx + 1)..^1];
                if (inside.All(char.IsAsciiLetter))
                {
                    return (trimmed[..openIdx].Trim(), inside.ToUpperInvariant());
                }
            }
        }

        return (trimmed, null);
    }

    internal static string InferOptionTypeAlias(string optionName)
    {
        var lower = optionName.Trim().ToLowerInvariant();
        if (lower.Contains("color") || lower.Contains("colour") || lower.Contains("rank") || lower.Contains("belt"))
        {
            return "colour";
        }

        if (lower.Contains("size"))
        {
            return "size";
        }

        return "dropdown";
    }

    private static string ToTipTapJson(string? html) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["markup"] = html ?? string.Empty,
            ["blocks"] = null
        }, JsonOptions);

    /// <summary>
    /// Changes the HTML and keeps the blocks of the rich text editor.
    /// </summary>
    internal static string ReplaceTipTapMarkup(string? description, string html)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(description) && JsonNode.Parse(description) is JsonObject json && json.ContainsKey("markup"))
            {
                json["markup"] = html;
                return json.ToJsonString(JsonOptions);
            }
        }
        catch (JsonException)
        {
            // Plain HTML from before the rich text editor
        }

        return ToTipTapJson(html);
    }
}
