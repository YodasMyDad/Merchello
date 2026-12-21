using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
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
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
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
    IPriceListService? priceListService = null) : IDataSyncEntityProcessor
{
    private const string NoTaxGroupName = "No Tax";
    private const string ShopifyHandleKey = "Shopify:Handle";
    private const string ShopifyVendorKey = "Shopify:Vendor";
    private const string ShopifyTagsKey = "Shopify:Tags";
    private const string ShopifyTypeKey = "Shopify:Type";
    private const string ShopifyProductCategoryKey = "Shopify:ProductCategory";
    private const string ShopifyCollectionKey = "Shopify:Collection";
    private const string ShopifyRequiresShippingKey = "Shopify:RequiresShipping";
    internal const string MarketPriceHeaderPrefix = "Price / ";
    internal const string MarketCompareAtPriceHeaderPrefix = "Compare At Price / ";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = false
    };

    public DataSyncEntityType EntityType => DataSyncEntityType.Products;

    internal int ExportBatchSize { get; set; } = 500;

    public async Task<DataSyncProcessingResult> ImportAsync(DataSyncProcessingContext context)
    {
        var result = new DataSyncProcessingResult();
        var ct = context.CancellationToken;
        var opts = context.Options;
        var enabledFixes = new HashSet<string>(opts.EnabledAutoFixes ?? [], StringComparer.OrdinalIgnoreCase);
        var truncateEnabled = enabledFixes.Contains(DataSyncAutoFixCodes.TruncateMaxLength);

        var mappedRows = context.Document.Rows
            .Select(r => new DataSyncMappedRow(r, context.TargetToSourceMap))
            .Where(r => !string.IsNullOrWhiteSpace(r.Get("Handle")))
            .ToList();

        var groups = mappedRows
            .GroupBy(r => r.Get("Handle")!, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var storeSettings = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var storeCurrency = storeSettings.Merchello.StoreCurrencyCode;

        var productTypes = (await productTypeService.GetProductTypes(ct))
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var collections = (await productCollectionService.GetProductCollections(ct))
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .GroupBy(c => c.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var taxGroups = await taxService.GetTaxGroups(ct);
        var taxGroupByName = taxGroups
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .GroupBy(t => t.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);

        var warehouses = await warehouseService.GetWarehouses(ct);
        var allowedWarehouseIds = warehouses.Select(w => w.Id).ToHashSet();
        var defaultWarehouseId = opts.DefaultWarehouseId.HasValue && allowedWarehouseIds.Contains(opts.DefaultWarehouseId.Value)
            ? opts.DefaultWarehouseId.Value
            : warehouses.FirstOrDefault()?.Id;
        var allowedProductRootIds = await ResolveAllowedProductRootIdsAsync(ct);

        var folderCache = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var mediaCache = new Dictionary<string, Guid?>(StringComparer.OrdinalIgnoreCase);
        var rootIdsByShopifyHandle = await LoadExistingRootsByShopifyHandleAsync(ct);
        var marketPriceTargets = await ResolveMarketPriceColumnsAsync(context, result, ct);
        var marketPriceEntriesByList = new Dictionary<Guid, List<UpsertPriceListEntryDto>>();
        var localizedBodyImagesTotal = 0;
        var variantsSyncedTotal = 0;

        for (var i = 0; i < groups.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var handle = groups[i].Key;
            var handleRows = groups[i].ToList();

            try
            {
                var syncOutcome = await ProcessProductHandleAsync(
                    context,
                    handle,
                    handleRows,
                    storeCurrency,
                    truncateEnabled,
                    defaultWarehouseId,
                    productTypes,
                    collections,
                    taxGroups,
                    taxGroupByName,
                    folderCache,
                    mediaCache,
                    rootIdsByShopifyHandle,
                    allowedProductRootIds,
                    marketPriceTargets,
                    marketPriceEntriesByList,
                    result,
                    ct);

                localizedBodyImagesTotal += syncOutcome.LocalizedHtmlImages;
                variantsSyncedTotal += syncOutcome.VariantsSynced;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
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
                    handleRows[0].RowNumber,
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

        var marketPriceEntriesSynced = 0;
        if (priceListService != null && marketPriceEntriesByList.Count > 0)
        {
            foreach (var (priceListId, entries) in marketPriceEntriesByList)
            {
                if (entries.Count == 0)
                {
                    continue;
                }

                var upsertRes = await priceListService.UpsertEntriesAsync(priceListId, entries, ct);
                if (upsertRes.Success)
                {
                    marketPriceEntriesSynced += upsertRes.ResultObject?.Count ?? entries.Count;
                }
                else
                {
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
    }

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
            "Variant Image", "Variant Weight Unit", "Variant Tax Code", "Cost per item", "HS Code"
        };

        if (extended)
        {
            headers.AddRange(["Merchello:AddonOptionsJson", "Merchello:OptionTypeMapJson", "Merchello:RootExtendedDataJson"]);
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
                    var query = db.RootProducts
                        .AsNoTracking()
                        .Include(r => r.Products)
                            .ThenInclude(p => p.ProductWarehouses)
                        .Include(r => r.ProductType)
                        .Include(r => r.Collections)
                        .Include(r => r.ProductRootTags)
                            .ThenInclude(prt => prt.ProductTag)
                        .Include(r => r.TaxGroup)
                        .AsSplitQuery();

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
        var handle = root.ExtendedData.TryGetValue(ShopifyHandleKey, out var hObj)
            ? hObj.UnwrapJsonElement()?.ToString()
            : null;
        if (string.IsNullOrWhiteSpace(handle))
        {
            handle = (root.RootUrl ?? root.RootName ?? string.Empty).Trim('/');
            var slash = handle.LastIndexOf('/');
            if (slash >= 0 && slash < handle.Length - 1)
            {
                handle = handle[(slash + 1)..];
            }
        }

        var variantOptions = root.ProductOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder).Take(3).ToList();
        var variants = root.Products.OrderByDescending(p => p.Default).ThenBy(p => p.Sku).ToList();
        var rootImages = root.RootImages
            .Select(img => mediaService.ResolveMediaPublicUrl(img, websiteUrl))
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Cast<string>()
            .ToList();

        var rowCount = Math.Max(1, Math.Max(variants.Count, rootImages.Count));
        var vendor = root.Vendor ?? root.ShoppingFeedBrand ?? GetExtendedString(root.ExtendedData, ShopifyVendorKey);
        var normalizedTags = root.ProductRootTags
            .Where(prt => prt.ProductTag != null && !string.IsNullOrWhiteSpace(prt.ProductTag.Name))
            .Select(prt => prt.ProductTag.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var tags = normalizedTags.Count > 0
            ? string.Join(", ", normalizedTags)
            : GetExtendedString(root.ExtendedData, ShopifyTagsKey);
        var collections = string.Join(", ", root.Collections.Select(c => c.Name).Where(n => !string.IsNullOrWhiteSpace(n)));

        for (var i = 0; i < rowCount; i++)
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Handle"] = handle
            };

            if (i == 0)
            {
                var anyAvailable = variants.Any(v => v.AvailableForPurchase);
                row["Title"] = root.RootName;
                row["Body (HTML)"] = ExtractTipTapMarkup(root.Description);
                row["Vendor"] = vendor;
                row["Product Category"] = GetExtendedString(root.ExtendedData, ShopifyProductCategoryKey);
                row["Type"] = root.ProductType?.Name;
                row["Collection"] = collections;
                row["Tags"] = tags;
                row["Status"] = root.Status switch
                {
                    ProductStatus.Archived => "archived",
                    ProductStatus.Draft => "draft",
                    _ => "active"
                };
                row["Published"] = root.Status == ProductStatus.Active && anyAvailable ? "true" : "false";
                row["SEO Title"] = root.PageTitle;
                row["SEO Description"] = root.MetaDescription;
                row["Google Shopping / Google Product Category"] = root.GoogleShoppingFeedCategory;
                row["Google Shopping / Condition"] = root.ShoppingFeedCondition;

                if (extended)
                {
                    var addons = root.ProductOptions.Where(o => !o.IsVariant).ToList();
                    if (addons.Count > 0)
                    {
                        row["Merchello:AddonOptionsJson"] = JsonSerializer.Serialize(addons, JsonOptions);
                    }

                    if (root.ExtendedData.Count > 0)
                    {
                        row["Merchello:RootExtendedDataJson"] = JsonSerializer.Serialize(root.ExtendedData, JsonOptions);
                    }
                }
            }

            if (i < variants.Count)
            {
                var v = variants[i];
                var keyIds = (v.VariantOptionsKey ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                    .Where(g => g != Guid.Empty)
                    .ToList();

                for (var o = 0; o < variantOptions.Count; o++)
                {
                    if (i == 0)
                    {
                        row[$"Option{o + 1} Name"] = variantOptions[o].Name;
                    }

                    var matchedValue = variantOptions[o].ProductOptionValues
                        .FirstOrDefault(ov => keyIds.Contains(ov.Id))?.Name;
                    row[$"Option{o + 1} Value"] = matchedValue;
                }

                var pkg = v.PackageConfigurations.FirstOrDefault() ?? root.DefaultPackageConfigurations.FirstOrDefault();
                var relevantWarehouses = allowedWarehouseIds != null
                    ? v.ProductWarehouses.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId)).ToList()
                    : v.ProductWarehouses.ToList();
                var totalStock = relevantWarehouses.Sum(pw => pw.Stock);
                var tracked = relevantWarehouses.Any(pw => pw.TrackStock);

                row["Variant SKU"] = v.Sku;
                row["Variant Grams"] = pkg is { Weight: > 0 } ? Math.Round(pkg.Weight * 1000m, 2).ToString(CultureInfo.InvariantCulture) : "0";
                row["Variant Weight Unit"] = "g";
                row["Variant Inventory Tracker"] = tracked ? "merchello" : string.Empty;
                row["Variant Inventory Qty"] = totalStock.ToString(CultureInfo.InvariantCulture);
                var exportSale = v.GetEffectiveSalePricing();
                row["Variant Price"] = exportSale.EffectivePrice.ToString("0.00", CultureInfo.InvariantCulture);
                row["Variant Compare At Price"] = exportSale.IsOnSale && exportSale.CompareAtPrice.HasValue
                    ? exportSale.CompareAtPrice.Value.ToString("0.00", CultureInfo.InvariantCulture)
                    : null;
                row["Variant Requires Shipping"] = root.IsDigitalProduct ? "false" : "true";
                row["Variant Taxable"] = (root.TaxGroup?.TaxPercentage ?? 0m) > 0m ? "true" : "false";
                row["Variant Barcode"] = v.Gtin;
                row["Variant Tax Code"] = root.TaxGroup?.Name;
                row["Cost per item"] = v.CostOfGoods > 0 ? v.CostOfGoods.ToString("0.00", CultureInfo.InvariantCulture) : null;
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

    private async Task<(int LocalizedHtmlImages, int VariantsSynced)> ProcessProductHandleAsync(
        DataSyncProcessingContext context,
        string handle,
        List<DataSyncMappedRow> rows,
        string storeCurrency,
        bool truncateEnabled,
        Guid? defaultWarehouseId,
        Dictionary<string, ProductType> productTypes,
        Dictionary<string, ProductCollection> collections,
        List<TaxGroup> taxGroups,
        Dictionary<string, TaxGroup> taxGroupByName,
        Dictionary<string, int> folderCache,
        Dictionary<string, Guid?> mediaCache,
        Dictionary<string, Guid> rootIdsByShopifyHandle,
        HashSet<Guid>? allowedProductRootIds,
        List<ResolvedMarketPriceColumn> marketPriceTargets,
        Dictionary<Guid, List<UpsertPriceListEntryDto>> marketPriceEntriesByList,
        DataSyncProcessingResult result,
        CancellationToken ct)
    {
        var opts = context.Options;
        var primary = rows[0];
        var targetUrl = DataSyncHelpers.BuildTargetProductUrl(handle, opts);

        // Locate existing ProductRoot
        var (existingRoot, isCrossStoreConflict) = await FindExistingRootAsync(
            handle,
            targetUrl,
            rootIdsByShopifyHandle,
            allowedProductRootIds,
            ct);

        if (isCrossStoreConflict)
        {
            result.ItemsSkipped++;
            result.Issues.Add(issueFactory.Create(
                context.Run.Id,
                DataSyncIssueSeverity.Error,
                DataSyncStage.Import,
                "cross_store_product_conflict",
                $"Product handle '{handle}' already belongs to another store and cannot be modified from this store.",
                primary.RowNumber,
                handle));
            return (0, 0);
        }

        if (existingRoot != null && opts.UpdateMode == DataSyncUpdateMode.CreateOnly)
        {
            result.ItemsSkipped++;
            return (0, 0);
        }

        var isNew = existingRoot == null;
        var title = rows.Select(r => r.Get("Title")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)) ?? handle;
        var rawBodyHtml = rows.Select(r => r.GetRaw("BodyHtml")).FirstOrDefault(b => !string.IsNullOrWhiteSpace(b));
        var vendor = rows.Select(r => r.Get("Vendor")).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        var typeName = rows.Select(r => r.Get("Type")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var productCategory = rows.Select(r => r.Get("ProductCategory")).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
        var tags = rows.Select(r => r.Get("Tags")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var collectionRaw = rows.Select(r => r.Get("Collection")).FirstOrDefault(c => !string.IsNullOrWhiteSpace(c));
        var seoTitle = rows.Select(r => r.Get("SeoTitle")).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        var seoDesc = rows.Select(r => r.Get("SeoDescription")).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        var googleCategory = rows.Select(r => r.Get("GoogleProductCategory")).FirstOrDefault(g => !string.IsNullOrWhiteSpace(g)) ?? productCategory;
        var googleCondition = rows.Select(r => r.Get("GoogleCondition")).FirstOrDefault(g => !string.IsNullOrWhiteSpace(g));

        if (truncateEnabled)
        {
            seoTitle = DataSyncHelpers.Truncate(seoTitle, 100);
            seoDesc = DataSyncHelpers.Truncate(seoDesc, 200);
            googleCategory = DataSyncHelpers.Truncate(googleCategory, 1000);
            googleCondition = DataSyncHelpers.Truncate(googleCondition, 20);
            vendor = DataSyncHelpers.Truncate(vendor, 150);
        }

        // Inherit Published & Status from row 1 onto all variants and preserve ProductRoot.Status (Draft / Active / Archived)
        var statusStr = rows.Select(r => r.Get("Status")).FirstOrDefault(s => !string.IsNullOrWhiteSpace(s))?.Trim().ToLowerInvariant();
        var explicitStatus = ParseProductStatus(statusStr);
        var effectiveStatus = explicitStatus ?? existingRoot?.Status ?? ProductStatus.Active;
        var publishedDefault = rows.Select(r => r.GetBool("Published")).FirstOrDefault(b => b.HasValue) ?? true;
        var isPublishedRoot = publishedDefault && effectiveStatus == ProductStatus.Active;

        // Resolve ProductType, Collections, TaxGroup
        var productType = await ResolveProductTypeAsync(typeName, existingRoot?.ProductTypeId, opts.CreateMissingProductTypes, productTypes, ct);
        if (productType == null)
        {
            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                "product_type_missing", $"Could not resolve or create ProductType for '{handle}'.", primary.RowNumber, handle));
            return (0, 0);
        }

        var collectionIds = await ResolveCollectionsAsync(collectionRaw, existingRoot, opts.CreateMissingCollections, collections, ct);
        var variantRows = rows.Where(IsVariantRow).ToList();
        if (variantRows.Count == 0)
        {
            variantRows = [primary];
        }

        var anyTaxable = variantRows.Any(r => r.GetBool("VariantTaxable") ?? true);
        var taxCode = variantRows.Select(r => r.Get("VariantTaxCode")).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        var taxGroup = await ResolveTaxGroupAsync(taxCode, anyTaxable, existingRoot?.TaxGroupId, opts, taxGroups, taxGroupByName, ct);
        if (taxGroup == null)
        {
            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                "tax_group_missing", $"Could not resolve TaxGroup for '{handle}'.", primary.RowNumber, handle));
            return (0, 0);
        }

        var effectiveTaxRate = opts.SourceTaxRatePercent ?? taxGroup.TaxPercentage;

        // Media import (sorted by Image Position) + Body HTML CDN localization
        var productFolderId = mediaService.EnsureProductFolder(handle, folderCache);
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
            .ToList();

        var rootImageKeys = new List<Guid>();
        var seenRootUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in rootImageEntries)
        {
            if (!seenRootUrls.Add(entry.Url!))
            {
                continue;
            }

            var key = await mediaService.ImportImageAsync(new DataSyncImportImageParameters
            {
                RunId = context.Run.Id,
                Handle = handle,
                RowNumber = entry.RowNum,
                Field = "ImageSrc",
                ImageUrl = entry.Url!,
                AltText = entry.Alt,
                ParentMediaId = productFolderId,
                ContinueOnFailure = opts.ContinueOnImageFailure,
                Issues = result.Issues,
                SessionCache = mediaCache
            }, ct);

            if (key.HasValue)
            {
                rootImageKeys.Add(key.Value);
            }
        }

        var (sanitizedHtml, localizedCount) = await mediaService.SanitizeAndLocalizeHtmlAsync(new DataSyncLocalizeHtmlParameters
        {
            RunId = context.Run.Id,
            Handle = handle,
            RawHtml = rawBodyHtml,
            LocalizeShopifyCdnImages = opts.LocalizeBodyHtmlImages,
            ParentMediaId = productFolderId,
            ContinueOnFailure = opts.ContinueOnImageFailure,
            Issues = result.Issues,
            SessionCache = mediaCache
        }, ct);

        // Build default package from first variant's weight/dimensions
        var firstVariantRow = variantRows[0];
        var defaultPackage = BuildPackageDto(firstVariantRow);
        var hasExplicitShippingFlag = variantRows.Any(r => r.GetBool("VariantRequiresShipping").HasValue);
        var allNoShipping = hasExplicitShippingFlag && variantRows.All(r => r.GetBool("VariantRequiresShipping") == false);
        var hasVariantOptions = HasIncomingVariantOptions(rows) ||
                                (existingRoot != null &&
                                 (existingRoot.ProductOptions.Any(o => o.IsVariant) || existingRoot.Products.Count > 1));
        var isDigitalProduct = allNoShipping && !hasVariantOptions;
        var downgradedDigitalWithVariants = allNoShipping && hasVariantOptions;

        if (downgradedDigitalWithVariants)
        {
            result.Issues.Add(issueFactory.Create(
                context.Run.Id,
                DataSyncIssueSeverity.Warning,
                DataSyncStage.Import,
                "digital_product_with_variants_imported_as_standard",
                $"Product '{handle}' has Variant Requires Shipping = false with multiple variants. Imported with all variants preserved as a standard product (Merchello digital products support single-variant roots with add-on options).",
                primary.RowNumber,
                handle,
                field: "VariantRequiresShipping",
                rawValue: "false"));
        }

        // Create or update ProductRoot
        Guid productRootId;
        string finalRootUrl;

        if (isNew)
        {
            var initialPrice = DataSyncHelpers.ConvertPriceToNetIfNeeded(
                firstVariantRow.GetDecimal("VariantPrice") ?? 0m, effectiveTaxRate, opts, currencyService, storeCurrency);

            var parsedTags = string.IsNullOrWhiteSpace(tags)
                ? null
                : tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

            var createDto = new CreateProductRootDto
            {
                RootName = DataSyncHelpers.Truncate(title, 500) ?? handle,
                ProductTypeId = productType.Id,
                TaxGroupId = taxGroup.Id,
                CollectionIds = collectionIds,
                WarehouseIds = defaultWarehouseId.HasValue ? [defaultWarehouseId.Value] : null,
                RootImages = rootImageKeys.Count > 0 ? rootImageKeys : null,
                IsDigitalProduct = isDigitalProduct,
                Status = effectiveStatus,
                GoogleShoppingFeedCategory = googleCategory,
                Vendor = vendor,
                Tags = parsedTags,
                ShoppingFeedBrand = vendor,
                ShoppingFeedCondition = googleCondition,
                DefaultVariant = new CreateVariantDto
                {
                    Name = title,
                    Sku = DataSyncHelpers.Truncate(firstVariantRow.Get("VariantSku"), 150),
                    Gtin = DataSyncHelpers.Truncate(firstVariantRow.Get("VariantBarcode"), 150),
                    Price = initialPrice,
                    CostOfGoods = firstVariantRow.GetDecimal("CostPerItem") ?? 0m,
                    AvailableForPurchase = isPublishedRoot,
                    CanPurchase = isPublishedRoot
                }
            };

            var createRes = await productService.CreateProductRoot(createDto, ct);
            if (!createRes.Success || createRes.ResultObject == null)
            {
                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                    "create_product_failed",
                    $"Failed to create product '{handle}': {string.Join("; ", createRes.Messages.Select(m => m.Message))}",
                    primary.RowNumber, handle));
                return (localizedCount, 0);
            }

            productRootId = createRes.ResultObject.Id;
            rootIdsByShopifyHandle[handle] = productRootId;
            allowedProductRootIds?.Add(productRootId);
            finalRootUrl = targetUrl;
            result.ItemsCreated++;
            var createdRecord = recordFactory.Create(context.Run.Id, "ProductRoot", productRootId, DataSyncRecordAction.Created, handle);
            result.Records.Add(createdRecord);
            context.SharedRecords.Add(createdRecord);
        }
        else
        {
            productRootId = existingRoot!.Id;
            finalRootUrl = opts.AllowUrlChangeOnUpdate ? targetUrl : (existingRoot.RootUrl ?? targetUrl);
            result.ItemsUpdated++;
            var updatedRecord = recordFactory.Create(context.Run.Id, "ProductRoot", productRootId, DataSyncRecordAction.Updated, handle);
            result.Records.Add(updatedRecord);
            context.SharedRecords.Add(updatedRecord);
        }

        // Update root metadata (URL, description, SEO, collections, default packages, images, status)
        var updateParsedTags = tags != null
            ? tags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList()
            : null;
        var updateRootDto = new UpdateProductRootDto
        {
            RootName = DataSyncHelpers.Truncate(title, 500) ?? handle,
            RootUrl = finalRootUrl,
            Description = ToTipTapJson(sanitizedHtml),
            TaxGroupId = taxGroup.Id,
            ProductTypeId = productType.Id,
            CollectionIds = collectionIds.Count > 0 ? collectionIds : null,
            WarehouseIds = defaultWarehouseId.HasValue && isNew ? [defaultWarehouseId.Value] : null,
            RootImages = rootImageKeys.Count > 0 ? rootImageKeys : null,
            DefaultPackageConfigurations = defaultPackage != null ? [defaultPackage] : null,
            PageTitle = seoTitle,
            MetaDescription = seoDesc,
            GoogleShoppingFeedCategory = googleCategory,
            Vendor = vendor,
            Tags = updateParsedTags,
            ShoppingFeedBrand = vendor,
            ShoppingFeedCondition = googleCondition,
            // Preserve existing IsDigitalProduct on updates when CSV omits VariantRequiresShipping (never wipe digital files!)
            IsDigitalProduct = isNew ? isDigitalProduct : (hasExplicitShippingFlag ? isDigitalProduct : null),
            Status = explicitStatus ?? (isNew ? effectiveStatus : null)
        };

        var updateRootRes = await productService.UpdateProductRoot(productRootId, updateRootDto, ct);
        if (!updateRootRes.Success)
        {
            result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                "update_product_root_warning",
                $"Warnings updating product '{handle}': {string.Join("; ", updateRootRes.Messages.Select(m => m.Message))}",
                primary.RowNumber, handle));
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

        // Emit 301 redirect map entry if source /products/{handle} differs from final /{finalRootUrl}
        var sourcePath = $"/products/{handle.Trim().Trim('/')}";
        var targetPath = "/" + finalRootUrl.Trim('/');
        if (!string.Equals(sourcePath, targetPath, StringComparison.OrdinalIgnoreCase))
        {
            result.RedirectRows.Add(new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["SourcePath"] = sourcePath,
                ["TargetPath"] = targetPath,
                ["StatusCode"] = "301",
                ["Handle"] = handle
            });
        }

        // Reload root with current options & variants
        var currentRoot = await productService.GetProductRoot(productRootId, includeProducts: true, includeWarehouses: true, ct);
        if (currentRoot == null)
        {
            return (localizedCount, 0);
        }

        // Build surgical variant options (preserving existing Option.Id and Value.Id!)
        var variantOptionDtos = BuildSurgicalVariantOptions(rows, currentRoot, opts.NormalizeOptionValues);
        var addonOptionDtos = MapExistingAddonOptions(currentRoot);

        if (variantOptionDtos.Count > 0 || addonOptionDtos.Count > 0)
        {
            var allOptions = new List<SaveProductOptionDto>(variantOptionDtos.Count + addonOptionDtos.Count);
            allOptions.AddRange(variantOptionDtos);
            allOptions.AddRange(addonOptionDtos);

            var saveOptRes = await productService.SaveProductOptions(productRootId, allOptions, ct);
            if (!saveOptRes.Success)
            {
                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Error, DataSyncStage.Import,
                    "save_options_failed",
                    $"Failed to save options for '{handle}': {string.Join("; ", saveOptRes.Messages.Select(m => m.Message))}",
                    primary.RowNumber, handle));
                return (localizedCount, 0);
            }

            currentRoot = await productService.GetProductRoot(productRootId, includeProducts: true, includeWarehouses: true, ct);
            if (currentRoot == null)
            {
                return (localizedCount, 0);
            }
        }

        // Match each CSV variant row to its Merchello Product variant & apply price/SKU/GTIN/stock/image/package/market prices
        var variantsSynced = await SyncVariantsAsync(
            context,
            currentRoot,
            handle,
            variantRows,
            isPublishedRoot,
            effectiveTaxRate,
            storeCurrency,
            truncateEnabled,
            defaultWarehouseId,
            productFolderId,
            mediaCache,
            marketPriceTargets,
            marketPriceEntriesByList,
            result,
            ct);

        return (localizedCount, variantsSynced);
    }

    private async Task<int> SyncVariantsAsync(
        DataSyncProcessingContext context,
        ProductRoot root,
        string handle,
        List<DataSyncMappedRow> variantRows,
        bool isPublishedRoot,
        decimal effectiveTaxRate,
        string storeCurrency,
        bool truncateEnabled,
        Guid? defaultWarehouseId,
        int productFolderId,
        Dictionary<string, Guid?> mediaCache,
        List<ResolvedMarketPriceColumn> marketPriceTargets,
        Dictionary<Guid, List<UpsertPriceListEntryDto>> marketPriceEntriesByList,
        DataSyncProcessingResult result,
        CancellationToken ct)
    {
        var opts = context.Options;
        var variantOptions = root.ProductOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder).Take(3).ToList();
        var products = root.Products.ToList();
        var matchedVariantIds = new HashSet<Guid>();
        var syncedCount = 0;

        Dictionary<Guid, (int? ReorderPoint, int? ReorderQuantity)> existingWarehouseSettings = [];
        if (defaultWarehouseId.HasValue && products.Count > 0)
        {
            var productIds = products.Select(p => p.Id).ToList();
            using var stockScope = efCoreScopeProvider.CreateScope();
            var stockRows = await stockScope.ExecuteWithContextAsync(async db =>
                await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => pw.WarehouseId == defaultWarehouseId.Value && productIds.Contains(pw.ProductId))
                    .Select(pw => new { pw.ProductId, pw.ReorderPoint, pw.ReorderQuantity })
                    .ToListAsync(ct));
            stockScope.Complete();

            existingWarehouseSettings = stockRows.ToDictionary(
                r => r.ProductId,
                r => (r.ReorderPoint, r.ReorderQuantity));
        }

        for (var idx = 0; idx < variantRows.Count; idx++)
        {
            var row = variantRows[idx];
            var sku = row.Get("VariantSku");
            var matchedVariant = MatchVariant(products, variantOptions, row, sku, opts.NormalizeOptionValues, matchedVariantIds);

            if (matchedVariant == null && products.Count == 1 && variantOptions.Count == 0)
            {
                matchedVariant = products[0];
            }

            if (matchedVariant == null)
            {
                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                    "variant_not_matched",
                    $"Could not match variant row {row.RowNumber} (SKU '{sku}') on product '{handle}'.",
                    row.RowNumber, handle, field: "VariantSku", rawValue: sku));
                continue;
            }

            matchedVariantIds.Add(matchedVariant.Id);

            var rawPrice = row.GetDecimal("VariantPrice") ?? matchedVariant.Price;
            var netPrice = DataSyncHelpers.ConvertPriceToNetIfNeeded(rawPrice, effectiveTaxRate, opts, currencyService, storeCurrency);

            var rawCompareAt = row.GetDecimal("VariantCompareAtPrice");
            decimal? netCompareAt = rawCompareAt.HasValue
                ? DataSyncHelpers.ConvertPriceToNetIfNeeded(rawCompareAt.Value, effectiveTaxRate, opts, currencyService, storeCurrency)
                : null;
            var isOnSale = netCompareAt.HasValue && netCompareAt.Value > netPrice;

            var barcode = row.Get("VariantBarcode");
            var hsCode = row.Get("HsCode");
            if (truncateEnabled)
            {
                sku = DataSyncHelpers.Truncate(sku, 150);
                barcode = DataSyncHelpers.Truncate(barcode, 150);
                hsCode = DataSyncHelpers.Truncate(hsCode, 10);
            }

            List<Guid>? variantImages = null;
            var variantImgUrl = row.Get("VariantImage");
            if (!string.IsNullOrWhiteSpace(variantImgUrl))
            {
                var vKey = await mediaService.ImportImageAsync(new DataSyncImportImageParameters
                {
                    RunId = context.Run.Id,
                    Handle = handle,
                    RowNumber = row.RowNumber,
                    Field = "VariantImage",
                    ImageUrl = variantImgUrl,
                    ParentMediaId = productFolderId,
                    ContinueOnFailure = opts.ContinueOnImageFailure,
                    Issues = result.Issues,
                    SessionCache = mediaCache
                }, ct);

                if (vKey.HasValue)
                {
                    variantImages = [vKey.Value];
                }
            }

            var pkg = BuildPackageDto(row);
            var rowPublished = row.GetBool("Published") ?? isPublishedRoot;
            var available = isPublishedRoot && rowPublished;

            List<UpdateWarehouseStockDto>? warehouseStock = null;
            var qty = row.GetInt("VariantInventoryQty");
            var tracker = row.Get("VariantInventoryTracker");
            if (defaultWarehouseId.HasValue && (qty.HasValue || !string.IsNullOrWhiteSpace(tracker)))
            {
                existingWarehouseSettings.TryGetValue(matchedVariant.Id, out var preservedSettings);
                warehouseStock =
                [
                    new UpdateWarehouseStockDto
                    {
                        WarehouseId = defaultWarehouseId.Value,
                        Stock = Math.Max(0, qty ?? 0),
                        TrackStock = !string.IsNullOrWhiteSpace(tracker),
                        ReorderPoint = preservedSettings.ReorderPoint,
                        ReorderQuantity = preservedSettings.ReorderQuantity
                    }
                ];
            }

            var updateDto = new UpdateVariantDto
            {
                Default = idx == 0 ? true : null,
                Sku = sku,
                Gtin = barcode,
                Price = netPrice,
                CostOfGoods = row.GetDecimal("CostPerItem"),
                OnSale = isOnSale,
                PreviousPrice = isOnSale ? netCompareAt : null,
                ClearPreviousPrice = !isOnSale,
                ClearSaleStartUtc = true,
                ClearSaleEndUtc = true,
                AvailableForPurchase = available,
                CanPurchase = available,
                Images = variantImages,
                HsCode = hsCode,
                PackageConfigurations = pkg != null ? [pkg] : null,
                WarehouseStock = warehouseStock
            };

            var updateRes = await productService.UpdateVariant(root.Id, matchedVariant.Id, updateDto, ct);
            if (!updateRes.Success)
            {
                result.Issues.Add(issueFactory.Create(context.Run.Id, DataSyncIssueSeverity.Warning, DataSyncStage.Import,
                    "update_variant_failed",
                    $"Variant '{sku ?? matchedVariant.Id.ToString()}' update issue: {string.Join("; ", updateRes.Messages.Select(m => m.Message))}",
                    row.RowNumber, handle, field: "VariantSku", rawValue: sku));
            }
            else
            {
                syncedCount++;
                CollectMarketPriceListEntries(row, matchedVariant.Id, marketPriceTargets, marketPriceEntriesByList);
            }
        }

        // Disable sparse Cartesian matrix combinations not present in the CSV
        foreach (var extraVariant in products.Where(p => !matchedVariantIds.Contains(p.Id)))
        {
            await productService.UpdateVariant(root.Id, extraVariant.Id, new UpdateVariantDto
            {
                AvailableForPurchase = false,
                CanPurchase = false
            }, ct);
        }

        return syncedCount;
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

    private List<SaveProductOptionDto> BuildSurgicalVariantOptions(
        List<DataSyncMappedRow> rows,
        ProductRoot existingRoot,
        bool normalizeOptionValues)
    {
        var existingVariantOptions = existingRoot.ProductOptions.Where(o => o.IsVariant).ToList();
        var result = new List<SaveProductOptionDto>();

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

            if (rawValues.Count == 0)
            {
                continue;
            }

            // Skip Shopify's single-variant placeholder "Title" / "Default Title"
            if (rawValues.All(v => DataSyncHelpers.IsDefaultPlaceholderOption(optName, v)))
            {
                continue;
            }

            var normalizedValues = rawValues
                .Select(v => normalizeOptionValues ? csvEngine.NormalizeOptionValue(v) : v.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var existingOpt = existingVariantOptions.FirstOrDefault(o =>
                string.Equals(o.Name, optName, StringComparison.OrdinalIgnoreCase));

            var optTypeAlias = InferOptionTypeAlias(optName);
            var optUiAlias = string.Equals(optTypeAlias, "colour", StringComparison.OrdinalIgnoreCase) ? "colour" : "dropdown";

            var valueDtos = normalizedValues.Select((valName, valIdx) =>
            {
                var existingVal = existingOpt?.ProductOptionValues.FirstOrDefault(v =>
                    string.Equals(v.Name, valName, StringComparison.OrdinalIgnoreCase) ||
                    (normalizeOptionValues && string.Equals(csvEngine.NormalizeOptionValue(v.Name ?? string.Empty), valName, StringComparison.OrdinalIgnoreCase)));

                return new SaveOptionValueDto
                {
                    Id = existingVal?.Id,
                    Name = valName,
                    FullName = $"{optName}: {valName}",
                    SortOrder = valIdx,
                    HexValue = existingVal?.HexValue,
                    MediaKey = existingVal?.MediaKey
                };
            }).ToList();

            result.Add(new SaveProductOptionDto
            {
                Id = existingOpt?.Id,
                Name = optName,
                Alias = ProductInputValidation.IsValidOptionAlias(existingOpt?.Alias)
                    ? existingOpt!.Alias!.Trim()
                    : ProductInputValidation.SlugifyOptionAlias(optName),
                SortOrder = optIdx - 1,
                OptionTypeAlias = existingOpt?.OptionTypeAlias ?? optTypeAlias,
                OptionUiAlias = existingOpt?.OptionUiAlias ?? optUiAlias,
                IsVariant = true,
                IsMultiSelect = false,
                IsRequired = false,
                Values = valueDtos
            });
        }

        return result;
    }

    private static List<SaveProductOptionDto> MapExistingAddonOptions(ProductRoot root) =>
        root.ProductOptions
            .Where(o => !o.IsVariant)
            .OrderBy(o => o.SortOrder)
            .Select(o => new SaveProductOptionDto
            {
                Id = o.Id,
                Name = o.Name ?? string.Empty,
                Alias = o.Alias,
                SortOrder = o.SortOrder,
                OptionTypeAlias = o.OptionTypeAlias,
                OptionUiAlias = o.OptionUiAlias,
                IsVariant = false,
                IsMultiSelect = o.IsMultiSelect,
                IsRequired = o.IsRequired,
                Values = o.ProductOptionValues.OrderBy(v => v.SortOrder).Select(v => new SaveOptionValueDto
                {
                    Id = v.Id,
                    Name = v.Name ?? string.Empty,
                    FullName = v.FullName,
                    SortOrder = v.SortOrder,
                    HexValue = v.HexValue,
                    MediaKey = v.MediaKey,
                    PriceAdjustment = v.PriceAdjustment,
                    CostAdjustment = v.CostAdjustment,
                    SkuSuffix = v.SkuSuffix,
                    WeightKg = v.WeightKg
                }).ToList()
            }).ToList();

    internal static bool IsVariantRow(DataSyncMappedRow row) =>
        !string.IsNullOrWhiteSpace(row.Get("VariantSku")) ||
        row.GetDecimal("VariantPrice").HasValue ||
        !string.IsNullOrWhiteSpace(row.Get("Option1Value"));

    private static ProductPackageDto? BuildPackageDto(DataSyncMappedRow row)
    {
        var weightKg = DataSyncHelpers.ConvertWeightToKg(row.GetDecimal("VariantGrams"), row.Get("VariantWeightUnit"));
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

    private async Task<Dictionary<string, Guid>> LoadExistingRootsByShopifyHandleAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var map = await scope.ExecuteWithContextAsync(async db =>
        {
            var existingRoots = await db.RootProducts
                .AsNoTracking()
                .Select(r => new { r.Id, r.ExtendedData })
                .ToListAsync(ct);

            var lookup = new Dictionary<string, Guid>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in existingRoots)
            {
                if (r.ExtendedData.TryGetValue(ShopifyHandleKey, out var hObj))
                {
                    var handleValue = hObj.UnwrapJsonElement()?.ToString();
                    if (!string.IsNullOrWhiteSpace(handleValue))
                    {
                        lookup.TryAdd(handleValue, r.Id);
                    }
                }
            }

            return lookup;
        });
        scope.Complete();
        return map;
    }

    private async Task<(ProductRoot? Root, bool IsCrossStoreConflict)> FindExistingRootAsync(
        string handle,
        string targetUrl,
        Dictionary<string, Guid> rootIdsByShopifyHandle,
        HashSet<Guid>? allowedProductRootIds,
        CancellationToken ct)
    {
        Guid? rootId;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            rootId = await scope.ExecuteWithContextAsync(async db =>
                await db.RootProducts.AsNoTracking()
                    .Where(r => r.RootUrl == targetUrl || r.RootUrl == handle)
                    .Select(r => (Guid?)r.Id)
                    .FirstOrDefaultAsync(ct));
            scope.Complete();
        }

        if (!rootId.HasValue && rootIdsByShopifyHandle.TryGetValue(handle, out var cachedRootId))
        {
            rootId = cachedRootId;
        }

        if (!rootId.HasValue)
        {
            return (null, false);
        }

        if (allowedProductRootIds != null && !allowedProductRootIds.Contains(rootId.Value))
        {
            return (null, true);
        }

        var root = await productService.GetProductRoot(rootId.Value, includeProducts: true, includeWarehouses: true, ct);
        return (root, false);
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
        string? collectionRaw,
        ProductRoot? existingRoot,
        bool createMissing,
        Dictionary<string, ProductCollection> cache,
        CancellationToken ct)
    {
        var ids = new List<Guid>();
        if (string.IsNullOrWhiteSpace(collectionRaw))
        {
            return existingRoot?.Collections?.Select(c => c.Id).ToList() ?? ids;
        }

        var names = collectionRaw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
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
            if (header.StartsWith(MarketCompareAtPriceHeaderPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var marketName = header[MarketCompareAtPriceHeaderPrefix.Length..].Trim();
                if (!string.IsNullOrWhiteSpace(marketName))
                {
                    compareAtByMarket.TryAdd(marketName, header);
                }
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

    private async Task<List<ResolvedMarketPriceColumn>> ResolveMarketPriceColumnsAsync(
        DataSyncProcessingContext context,
        DataSyncProcessingResult result,
        CancellationToken ct)
    {
        var detectedColumns = DetectMarketPriceColumns(context.Document.Headers);
        if (detectedColumns.Count == 0 || priceListService == null)
        {
            return [];
        }

        // Only resolve columns that actually contain at least one non-empty value in the CSV
        var populatedColumns = detectedColumns
            .Where(col => context.Document.Rows.Any(r => !string.IsNullOrWhiteSpace(r[col.PriceHeader])))
            .ToList();
        if (populatedColumns.Count == 0)
        {
            return [];
        }

        var priceLists = (await priceListService.GetPriceListsAsync(includeInactive: true, ct)).ToList();
        var markets = marketService != null
            ? await marketService.GetMarketsAsync(includeInactive: true, ct)
            : [];

        var resolved = new List<ResolvedMarketPriceColumn>();

        foreach (var (marketName, priceHeader, compareAtHeader) in populatedColumns)
        {
            var (normalizedName, explicitCurrencyCode) = ExtractTrailingCurrencySuffix(marketName);
            var slugName = ProductInputValidation.SlugifyOptionAlias(normalizedName);

            // 1. Direct match against existing PriceList by Name or Alias
            var matchedPriceList = priceLists.FirstOrDefault(pl =>
                string.Equals(pl.Name, marketName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pl.Name, normalizedName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pl.Alias, marketName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(pl.Alias, slugName, StringComparison.OrdinalIgnoreCase));

            // 2. Match against existing Market by Name or Alias -> find or create an assigned PriceList
            if (matchedPriceList == null)
            {
                var matchedMarket = markets.FirstOrDefault(m =>
                    string.Equals(m.Name, marketName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.Name, normalizedName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.Alias, marketName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(m.Alias, slugName, StringComparison.OrdinalIgnoreCase));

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
                                context.Run.Id,
                                DataSyncIssueSeverity.Warning,
                                DataSyncStage.Import,
                                "market_price_list_currency_mismatch",
                                $"Market pricing column '{priceHeader}' specifies currency '{explicitCurrencyCode}', which does not match market '{matchedMarket.Name}' currency '{matchedMarket.CurrencyCode}'. Column skipped to prevent creating an unused price list or wrong-currency prices.",
                                field: priceHeader));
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
                                context.Run.Id,
                                "PriceList",
                                matchedPriceList.Id,
                                DataSyncRecordAction.Created,
                                matchedPriceList.Name);
                            result.Records.Add(plRecord);
                            context.SharedRecords.Add(plRecord);
                        }
                        else
                        {
                            result.Issues.Add(issueFactory.Create(
                                context.Run.Id,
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
                    context.Run.Id,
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
                    context.Run.Id,
                    DataSyncIssueSeverity.Warning,
                    DataSyncStage.Import,
                    "market_price_list_currency_mismatch",
                    $"Market pricing column '{priceHeader}' specifies currency '{explicitCurrencyCode}', which does not match price list '{matchedPriceList.Name}' currency '{matchedPriceList.CurrencyCode}'. Column skipped to prevent wrong-currency prices.",
                    field: priceHeader));
                continue;
            }

            resolved.Add(new ResolvedMarketPriceColumn(
                MarketName: marketName,
                PriceHeader: priceHeader,
                CompareAtHeader: compareAtHeader,
                PriceListId: matchedPriceList.Id,
                CurrencyCode: matchedPriceList.CurrencyCode));
        }

        return resolved;
    }

    private void CollectMarketPriceListEntries(
        DataSyncMappedRow row,
        Guid productId,
        List<ResolvedMarketPriceColumn> targets,
        Dictionary<Guid, List<UpsertPriceListEntryDto>> entriesByList)
    {
        if (targets.Count == 0)
        {
            return;
        }

        foreach (var target in targets)
        {
            var rawPriceStr = row.RawRow[target.PriceHeader]?.Trim();
            if (string.IsNullOrWhiteSpace(rawPriceStr) ||
                !decimal.TryParse(rawPriceStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedPrice) ||
                parsedPrice < 0m)
            {
                continue;
            }

            var roundedPrice = currencyService.Round(parsedPrice, target.CurrencyCode);
            decimal? roundedCompareAt = null;
            if (!string.IsNullOrWhiteSpace(target.CompareAtHeader))
            {
                var rawCompareStr = row.RawRow[target.CompareAtHeader]?.Trim();
                if (!string.IsNullOrWhiteSpace(rawCompareStr) &&
                    decimal.TryParse(rawCompareStr, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedCompare) &&
                    parsedCompare > roundedPrice)
                {
                    roundedCompareAt = currencyService.Round(parsedCompare, target.CurrencyCode);
                }
            }

            if (!entriesByList.TryGetValue(target.PriceListId, out var list))
            {
                list = [];
                entriesByList[target.PriceListId] = list;
            }

            list.Add(new UpsertPriceListEntryDto
            {
                ProductId = productId,
                CurrencyCode = target.CurrencyCode,
                Price = roundedPrice,
                CompareAtPrice = roundedCompareAt,
                MinQuantity = 1
            });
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

    private sealed record ResolvedMarketPriceColumn(
        string MarketName,
        string PriceHeader,
        string? CompareAtHeader,
        Guid PriceListId,
        string CurrencyCode);

    private static string InferOptionTypeAlias(string optionName)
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

    private static string ExtractTipTapMarkup(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(description);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("markup", out var markup) &&
                markup.ValueKind == JsonValueKind.String)
            {
                return markup.GetString() ?? string.Empty;
            }
        }
        catch
        {
            // Non-JSON HTML fallback
        }

        return description;
    }

    private static string? GetExtendedString(Dictionary<string, object> extendedData, string key) =>
        extendedData.TryGetValue(key, out var obj) ? obj.UnwrapJsonElement()?.ToString() : null;
}
