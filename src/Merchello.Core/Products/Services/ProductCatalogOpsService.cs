using System.Linq.Expressions;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Factories;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Products.Services.Parameters;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Subscriptions.Factories;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Products.Services;

public class ProductCatalogOpsService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    ProductRootFactory productRootFactory,
    ProductFactory productFactory,
    ProductOptionFactory productOptionFactory,
    ProductTagFactory productTagFactory,
    ProductBundleFactory productBundleFactory,
    IWarehouseService warehouseService,
    SlugHelper slugHelper,
    IMerchelloNotificationPublisher notificationPublisher,
    ILogger<ProductCatalogOpsService> logger,
    ICurrencyService? currencyService = null,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ProductCollectionFactory? productCollectionFactory = null,
    SellingPlanFactory? sellingPlanFactory = null) : IProductCatalogOpsService
{
    public const int MaxBulkEditProducts = 200;
    private const int MaxVendorLength = 200;
    private const int MaxSkuLength = 150;
    private static readonly SemaphoreSlim CloneLock = new(1, 1);
    private readonly ProductCollectionFactory _collectionFactory = productCollectionFactory ?? new ProductCollectionFactory();
    private readonly SellingPlanFactory _sellingPlanFactory = sellingPlanFactory ?? new SellingPlanFactory();

    private Task<HashSet<Guid>?> GetAllowedProductRootIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedProductRootIdsAsync(multiStoreService, ct);

    private Task<HashSet<Guid>?> GetAllowedWarehouseIdsAsync(CancellationToken ct) =>
        storeContext.ResolveEffectiveAllowedWarehouseIdsAsync(multiStoreService, ct);

    public async Task<List<ProductTagDto>> GetTagsAsync(
        GetProductTagsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(parameters.Limit, 1, 200);
        var allowedProductRootIds = await GetAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var items = await scope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<ProductTag> query = db.ProductTags.AsNoTracking();

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(t => t.NormalizedName.Contains(term));
            }

            if (allowedProductRootIds != null)
            {
                var allowedList = allowedProductRootIds.ToList();
                var projected = await query
                    .Select(t => new ProductTagDto
                    {
                        Id = t.Id,
                        Name = t.Name,
                        NormalizedName = t.NormalizedName,
                        ProductCount = t.ProductRootTags.Count(prt => allowedList.Contains(prt.ProductRootId))
                    })
                    .Where(t => t.ProductCount > 0)
                    .OrderByDescending(t => t.ProductCount)
                    .ThenBy(t => t.Name)
                    .Take(limit)
                    .ToListAsync(cancellationToken);
                return projected;
            }

            return await query
                .Select(t => new ProductTagDto
                {
                    Id = t.Id,
                    Name = t.Name,
                    NormalizedName = t.NormalizedName,
                    ProductCount = t.ProductRootTags.Count
                })
                .Where(t => t.ProductCount > 0)
                .OrderByDescending(t => t.ProductCount)
                .ThenBy(t => t.Name)
                .Take(limit)
                .ToListAsync(cancellationToken);
        });
        scope.Complete();

        return items ?? [];
    }

    public async Task<List<string>> GetVendorsAsync(
        GetProductVendorsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var limit = Math.Clamp(parameters.Limit, 1, 200);
        var allowedProductRootIds = await GetAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds is { Count: 0 })
        {
            return [];
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var vendors = await scope.ExecuteWithContextAsync(async db =>
        {
            IQueryable<ProductRoot> query = db.RootProducts
                .AsNoTracking()
                .Where(pr => pr.Vendor != null && pr.Vendor != string.Empty);

            if (allowedProductRootIds != null)
            {
                var allowedList = allowedProductRootIds.ToList();
                query = query.Where(pr => allowedList.Contains(pr.Id));
            }

            if (!string.IsNullOrWhiteSpace(parameters.Search))
            {
                var term = parameters.Search.Trim().ToLowerInvariant();
                query = query.Where(pr => pr.Vendor!.ToLower().Contains(term));
            }

            return await query
                .Select(pr => pr.Vendor!)
                .Distinct()
                .OrderBy(v => v)
                .Take(limit)
                .ToListAsync(cancellationToken);
        });
        scope.Complete();

        return vendors ?? [];
    }

    public async Task<CrudResult<ProductRoot>> CloneProductAsync(
        CloneProductParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<ProductRoot>();
        var allowedProductRootIds = await GetAllowedProductRootIdsAsync(cancellationToken);
        if (allowedProductRootIds != null && !allowedProductRootIds.Contains(parameters.SourceProductRootId))
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(cancellationToken);

        // Phase 1: Short read scope to load full source product graph
        ProductRoot? source = null;
        using (var readScope = efCoreScopeProvider.CreateScope())
        {
            source = await readScope.ExecuteWithContextAsync(async db =>
                await db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.TaxGroup)
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootTags)
                        .ThenInclude(prt => prt.ProductTag)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.ProductRootSellingPlanGroups)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.Filters)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.AllowedShippingOptions)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ExcludedShippingOptions)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.BundleComponents)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(pr => pr.Id == parameters.SourceProductRootId, cancellationToken));
            readScope.Complete();
        }

        if (source == null)
        {
            result.AddErrorMessage("Product not found.");
            return result;
        }

        var newRootName = !string.IsNullOrWhiteSpace(parameters.NewRootName)
            ? parameters.NewRootName.Trim()
            : $"{source.RootName ?? "Product"} (Copy)";
        var skuSuffix = string.IsNullOrWhiteSpace(parameters.SkuSuffix)
            ? "-COPY"
            : parameters.SkuSuffix.Trim();

        ProductRoot? clonedRoot = null;
        List<(Guid VariantId, Guid WarehouseId, int Stock, int? ReorderPoint, int? ReorderQuantity)> stockToInitialize = [];

        // Phase 2: build the copy, let handlers see it while no lock or transaction is open, then save it. Another product
        // may take the name in between. The copy is then built again.
        const int maxAttempts = 3;
        TaxGroup? taxGroup = null;
        ProductType? productType = null;
        List<ProductCollection> collections = [];
        List<ProductFilter> filters = [];
        List<ShippingOption> shippingOptions = [];
        var uniqueRootSlug = string.Empty;
        List<string> uniqueSkus = [];
        bool? saved = null;
        for (var attempt = 1; saved == null; attempt++)
        {
            stockToInitialize.Clear();
            uniqueSkus.Clear();
            if (!await BuildAsync() || clonedRoot == null)
            {
                return result;
            }

            // Publish cancelable creating notification
            var creatingNotification = new ProductCreatingNotification(clonedRoot);
            if (await notificationPublisher.PublishCancelableAsync(creatingNotification, cancellationToken))
            {
                result.AddErrorMessage(creatingNotification.CancelReason ?? "Product cloning was cancelled.");
                return result;
            }

            saved = await SaveAsync(clonedRoot);
            if (saved == null && attempt == maxAttempts)
            {
                result.AddErrorMessage("Another product with the same name or SKU was added at the same moment. Please try again.");
                return result;
            }
        }

        async Task<bool> BuildAsync()
        {
            using (var buildScope = efCoreScopeProvider.CreateScope())
            {
                var isBuilt = await buildScope.ExecuteWithContextAsync<bool>(async db =>
            {
                taxGroup = await db.TaxGroups.FindAsync([source.TaxGroupId], cancellationToken);
                productType = await db.ProductTypes.FindAsync([source.ProductTypeId], cancellationToken);
                if (taxGroup == null || productType == null)
                {
                    result.AddErrorMessage("Source product references a missing tax group or product type.");
                    return false;
                }

                // Generate unique root slug
                var baseRootSlug = slugHelper.GenerateSlug(newRootName);
                if (string.IsNullOrWhiteSpace(baseRootSlug))
                {
                    baseRootSlug = $"{source.RootUrl ?? "product"}-copy";
                }
                uniqueRootSlug = await GenerateUniqueRootSlugAsync(db, baseRootSlug, cancellationToken);

                // Collections (copy only Manual collections; Automated collections materialize via ProductCreatedNotification)
                collections = [];
                if (parameters.CopyCollections && source.Collections.Count > 0)
                {
                    var collectionIds = source.Collections
                        .Where(c => c.CollectionType == CollectionType.Manual)
                        .Select(c => c.Id)
                        .Distinct()
                        .ToList();
                    if (collectionIds.Count > 0)
                    {
                        collections = await db.ProductCollections
                            .Where(c => collectionIds.Contains(c.Id) && c.CollectionType == CollectionType.Manual)
                            .ToListAsync(cancellationToken);
                    }
                }

                clonedRoot = productRootFactory.Create(
                    name: newRootName,
                    rootUrl: uniqueRootSlug,
                    taxGroup: taxGroup,
                    productType: productType,
                    collections: [],
                    isDigitalProduct: source.IsDigitalProduct,
                    rootImages: parameters.CopyMedia ? [.. source.RootImages] : []);

                // Cloned products always start in Draft with cleared publishing schedules & canonical URL
                clonedRoot.Status = ProductStatus.Draft;
                clonedRoot.PublishAtUtc = null;
                clonedRoot.UnpublishAtUtc = null;
                clonedRoot.Vendor = source.Vendor;
                clonedRoot.GoogleShoppingFeedCategory = source.GoogleShoppingFeedCategory;
                clonedRoot.ShoppingFeedBrand = source.ShoppingFeedBrand;
                clonedRoot.ShoppingFeedCondition = source.ShoppingFeedCondition;
                clonedRoot.AllowExternalCarrierShipping = source.AllowExternalCarrierShipping;
                clonedRoot.Description = source.Description;
                clonedRoot.MetaDescription = source.MetaDescription;
                clonedRoot.PageTitle = source.PageTitle;
                clonedRoot.NoIndex = source.NoIndex;
                clonedRoot.OpenGraphImage = parameters.CopyMedia ? source.OpenGraphImage : null;
                clonedRoot.CanonicalUrl = null;
                clonedRoot.ElementTypeAlias = source.ElementTypeAlias;
                clonedRoot.ElementPropertyData = source.ElementPropertyData;
                clonedRoot.ViewAlias = source.ViewAlias;
                clonedRoot.IsSubscriptionProduct = source.IsSubscriptionProduct;
                clonedRoot.SubscriptionBillingInterval = source.SubscriptionBillingInterval;
                clonedRoot.SubscriptionBillingIntervalCount = source.SubscriptionBillingIntervalCount;
                clonedRoot.SubscriptionTrialDays = source.SubscriptionTrialDays;
                clonedRoot.ExtendedData = CloneExtendedData(source.ExtendedData);

                if (parameters.CopyPackages && source.DefaultPackageConfigurations.Count > 0)
                {
                    clonedRoot.DefaultPackageConfigurations = source.DefaultPackageConfigurations
                        .Select(p => new ProductPackage
                        {
                            Weight = p.Weight,
                            LengthCm = p.LengthCm,
                            WidthCm = p.WidthCm,
                            HeightCm = p.HeightCm
                        })
                        .ToList();
                }

                // Deep-clone ProductOptions and ProductOptionValues with fresh GUIDs, tracking value-ID remapping
                var optionValueIdMap = new Dictionary<Guid, Guid>();
                var clonedOptions = new List<ProductOption>();
                foreach (var srcOption in source.ProductOptions.OrderBy(o => o.SortOrder))
                {
                    var clonedOption = productOptionFactory.CreateEmpty();
                    clonedOption.Name = srcOption.Name;
                    clonedOption.Alias = srcOption.Alias;
                    clonedOption.SortOrder = srcOption.SortOrder;
                    clonedOption.OptionTypeAlias = srcOption.OptionTypeAlias;
                    clonedOption.OptionUiAlias = srcOption.OptionUiAlias;
                    clonedOption.IsVariant = srcOption.IsVariant;
                    clonedOption.IsMultiSelect = srcOption.IsMultiSelect;
                    clonedOption.IsRequired = srcOption.IsRequired;
                    clonedOption.InputType = srcOption.InputType;
                    clonedOption.MaxLength = srcOption.MaxLength;
                    clonedOption.ValidationRegex = srcOption.ValidationRegex;
                    clonedOption.AllowedFileExtensions = srcOption.AllowedFileExtensions != null
                        ? [.. srcOption.AllowedFileExtensions]
                        : null;
                    clonedOption.MaxFileSizeBytes = srcOption.MaxFileSizeBytes;

                    var clonedValues = new List<ProductOptionValue>();
                    foreach (var srcVal in srcOption.ProductOptionValues.OrderBy(v => v.SortOrder))
                    {
                        var clonedVal = productOptionFactory.CreateEmptyValue();
                        clonedVal.Name = srcVal.Name;
                        clonedVal.FullName = srcVal.FullName;
                        clonedVal.SortOrder = srcVal.SortOrder;
                        clonedVal.HexValue = srcVal.HexValue;
                        clonedVal.MediaKey = parameters.CopyMedia ? srcVal.MediaKey : null;
                        clonedVal.PriceAdjustment = srcVal.PriceAdjustment;
                        clonedVal.CostAdjustment = srcVal.CostAdjustment;
                        clonedVal.SkuSuffix = srcVal.SkuSuffix;
                        clonedVal.WeightKg = srcVal.WeightKg;
                        optionValueIdMap[srcVal.Id] = clonedVal.Id;
                        clonedValues.Add(clonedVal);
                    }

                    clonedOption.ProductOptionValues = clonedValues;
                    clonedOptions.Add(clonedOption);
                }
                clonedRoot.ProductOptions = clonedOptions;

                // Tags
                if (parameters.CopyTags && source.ProductRootTags.Count > 0)
                {
                    var tagIds = source.ProductRootTags.Select(prt => prt.ProductTagId).Distinct().ToList();
                    var existingTagIds = await db.ProductTags
                        .AsNoTracking()
                        .Where(t => tagIds.Contains(t.Id))
                        .Select(t => t.Id)
                        .ToListAsync(cancellationToken);

                    foreach (var tagId in existingTagIds)
                    {
                        clonedRoot.ProductRootTags.Add(productTagFactory.CreateLink(clonedRoot.Id, tagId));
                    }
                }

                // Warehouse assignments (scoped to active store)
                var sourceRootWarehouses = source.ProductRootWarehouses
                    .Where(prw => allowedWarehouseIds == null || allowedWarehouseIds.Contains(prw.WarehouseId))
                    .OrderBy(prw => prw.PriorityOrder)
                    .ToList();
                var candidateWarehouseIds = sourceRootWarehouses.Select(prw => prw.WarehouseId).Distinct().ToList();
                var validWarehouseIds = candidateWarehouseIds.Count > 0
                    ? (await db.Warehouses
                        .AsNoTracking()
                        .Where(w => candidateWarehouseIds.Contains(w.Id))
                        .Select(w => w.Id)
                        .ToListAsync(cancellationToken))
                        .ToHashSet()
                    : [];

                foreach (var srcPrw in sourceRootWarehouses)
                {
                    if (!validWarehouseIds.Contains(srcPrw.WarehouseId)) continue;
                    clonedRoot.ProductRootWarehouses.Add(new ProductRootWarehouse
                    {
                        ProductRootId = clonedRoot.Id,
                        WarehouseId = srcPrw.WarehouseId,
                        PriorityOrder = srcPrw.PriorityOrder
                    });
                }

                // Selling plan group links (copied only for groups visible in the active store scope)
                if (source.ProductRootSellingPlanGroups.Count > 0)
                {
                    var candidateGroupIds = source.ProductRootSellingPlanGroups
                        .Select(l => l.SellingPlanGroupId)
                        .Distinct()
                        .ToList();
                    var validGroupIds = (await db.SellingPlanGroups
                            .AsNoTracking()
                            .ApplyStoreScope(storeContext, g => g.StoreId)
                            .Where(g => candidateGroupIds.Contains(g.Id))
                            .Select(g => g.Id)
                            .ToListAsync(cancellationToken))
                        .ToHashSet();

                    foreach (var srcLink in source.ProductRootSellingPlanGroups.OrderBy(l => l.SortOrder))
                    {
                        if (!validGroupIds.Contains(srcLink.SellingPlanGroupId))
                        {
                            continue;
                        }

                        clonedRoot.ProductRootSellingPlanGroups.Add(
                            _sellingPlanFactory.CreateProductLink(clonedRoot.Id, srcLink.SellingPlanGroupId, srcLink.SortOrder));
                    }
                }

                // Preload referenced filters and shipping options for variants
                var allFilterIds = parameters.CopyFilters
                    ? source.Products.SelectMany(p => p.Filters).Select(f => f.Id).Distinct().ToList()
                    : [];
                var filtersById = allFilterIds.Count > 0
                    ? await db.ProductFilters.Where(f => allFilterIds.Contains(f.Id)).ToDictionaryAsync(f => f.Id, cancellationToken)
                    : [];

                var allShippingOptionIds = source.Products
                    .SelectMany(p => p.AllowedShippingOptions.Concat(p.ExcludedShippingOptions))
                    .Select(so => so.Id)
                    .Distinct()
                    .ToList();
                var shippingOptionsById = allShippingOptionIds.Count > 0
                    ? await db.ShippingOptions.Where(so => allShippingOptionIds.Contains(so.Id)).ToDictionaryAsync(so => so.Id, cancellationToken)
                    : [];
                filters = [.. filtersById.Values];
                shippingOptions = [.. shippingOptionsById.Values];

                // Reserve unique SKUs and variant URLs across targeted DB prefix matches + in-flight batch
                var usedSkus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var usedVariantUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var sourceVariants = source.Products.OrderByDescending(p => p.Default).ThenBy(p => p.Name).ToList();
                var candidateSkuPrefixes = sourceVariants
                    .Select(v => ComputeSkuLookupPrefix(v.Sku, skuSuffix))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var existingSkus = await QueryExistingSkusByPrefixesAsync(db, candidateSkuPrefixes, cancellationToken);
                usedSkus.UnionWith(existingSkus);
                var isSingleVariant = sourceVariants.Count == 1;

                foreach (var srcVariant in sourceVariants)
                {
                    var remappedOptionsKey = RemapVariantOptionsKey(srcVariant.VariantOptionsKey, optionValueIdMap);
                    var variantName = isSingleVariant
                        ? newRootName
                        : (srcVariant.Name ?? newRootName);
                    var uniqueSku = GenerateUniqueSku(srcVariant.Sku, skuSuffix, usedSkus);
                    uniqueSkus.Add(uniqueSku);
                    var baseVariantSlug = isSingleVariant
                        ? uniqueRootSlug
                        : slugHelper.GenerateSlug($"{newRootName}-{srcVariant.Name}");
                    var uniqueVariantUrl = GenerateUniqueLocalSlug(
                        string.IsNullOrWhiteSpace(baseVariantSlug) ? uniqueRootSlug : baseVariantSlug,
                        usedVariantUrls);

                    var clonedVariant = productFactory.Create(
                        productRoot: clonedRoot,
                        name: variantName,
                        price: srcVariant.Price,
                        costOfGoods: srcVariant.CostOfGoods,
                        gtin: srcVariant.Gtin ?? string.Empty,
                        sku: uniqueSku,
                        isDefault: srcVariant.Default,
                        variantOptionsKey: remappedOptionsKey);

                    clonedVariant.ProductRootId = clonedRoot.Id;
                    clonedVariant.Url = uniqueVariantUrl;
                    clonedVariant.SupplierSku = srcVariant.SupplierSku;
                    clonedVariant.OnSale = srcVariant.OnSale;
                    clonedVariant.PreviousPrice = srcVariant.PreviousPrice;
                    clonedVariant.SaleStartUtc = srcVariant.SaleStartUtc;
                    clonedVariant.SaleEndUtc = srcVariant.SaleEndUtc;
                    clonedVariant.AvailableForPurchase = srcVariant.AvailableForPurchase;
                    clonedVariant.CanPurchase = srcVariant.CanPurchase;
                    clonedVariant.ExcludeRootProductImages = srcVariant.ExcludeRootProductImages;
                    clonedVariant.Images = parameters.CopyMedia ? [.. srcVariant.Images] : [];
                    clonedVariant.HsCode = srcVariant.HsCode;
                    clonedVariant.ShoppingFeedTitle = srcVariant.ShoppingFeedTitle;
                    clonedVariant.ShoppingFeedDescription = srcVariant.ShoppingFeedDescription;
                    clonedVariant.ShoppingFeedColour = srcVariant.ShoppingFeedColour;
                    clonedVariant.ShoppingFeedMaterial = srcVariant.ShoppingFeedMaterial;
                    clonedVariant.ShoppingFeedSize = srcVariant.ShoppingFeedSize;
                    clonedVariant.ShoppingFeedBrand = srcVariant.ShoppingFeedBrand;
                    clonedVariant.ShoppingFeedCondition = srcVariant.ShoppingFeedCondition;
                    clonedVariant.ShoppingFeedWidth = srcVariant.ShoppingFeedWidth;
                    clonedVariant.ShoppingFeedHeight = srcVariant.ShoppingFeedHeight;
                    clonedVariant.RemoveFromFeed = srcVariant.RemoveFromFeed;
                    clonedVariant.ShippingRestrictionMode = srcVariant.ShippingRestrictionMode;
                    clonedVariant.IsPreOrder = srcVariant.IsPreOrder;
                    clonedVariant.ExpectedReleaseDateUtc = srcVariant.ExpectedReleaseDateUtc;
                    clonedVariant.IsBundle = srcVariant.IsBundle;
                    clonedVariant.BundleFulfilmentMode = srcVariant.BundleFulfilmentMode;
                    clonedVariant.DateCreated = DateTime.UtcNow;
                    clonedVariant.DateUpdated = DateTime.UtcNow;

                    if (parameters.CopyPackages && srcVariant.PackageConfigurations.Count > 0)
                    {
                        clonedVariant.PackageConfigurations = srcVariant.PackageConfigurations
                            .Select(p => new ProductPackage
                            {
                                Weight = p.Weight,
                                LengthCm = p.LengthCm,
                                WidthCm = p.WidthCm,
                                HeightCm = p.HeightCm
                            })
                            .ToList();
                    }

                    if (parameters.CopyFilters)
                    {
                        foreach (var srcFilter in srcVariant.Filters)
                        {
                            if (filtersById.TryGetValue(srcFilter.Id, out var filter))
                            {
                                clonedVariant.Filters.Add(filter);
                            }
                        }
                    }

                    foreach (var allowedOpt in srcVariant.AllowedShippingOptions)
                    {
                        if (shippingOptionsById.TryGetValue(allowedOpt.Id, out var opt))
                        {
                            clonedVariant.AllowedShippingOptions.Add(opt);
                        }
                    }

                    foreach (var excludedOpt in srcVariant.ExcludedShippingOptions)
                    {
                        if (shippingOptionsById.TryGetValue(excludedOpt.Id, out var opt))
                        {
                            clonedVariant.ExcludedShippingOptions.Add(opt);
                        }
                    }

                    if (srcVariant.IsBundle && srcVariant.BundleComponents.Count > 0)
                    {
                        foreach (var comp in srcVariant.BundleComponents)
                        {
                            clonedVariant.BundleComponents.Add(productBundleFactory.CreateComponent(
                                bundleProductId: clonedVariant.Id,
                                componentProductId: comp.ComponentProductId,
                                quantity: comp.Quantity,
                                isOptional: comp.IsOptional,
                                priceAdjustment: comp.PriceAdjustment,
                                sortOrder: comp.SortOrder));
                        }
                    }

                    // Warehouse links (Stock starts at 0 here; if ZeroStock == false, WarehouseService.SetProductStock
                    // initializes the stock post-commit with proper InventoryMovement audit rows)
                    foreach (var srcPw in srcVariant.ProductWarehouses)
                    {
                        if (!validWarehouseIds.Contains(srcPw.WarehouseId)) continue;
                        clonedVariant.ProductWarehouses.Add(new ProductWarehouse
                        {
                            ProductId = clonedVariant.Id,
                            WarehouseId = srcPw.WarehouseId,
                            TrackStock = srcPw.TrackStock,
                            ReorderPoint = srcPw.ReorderPoint,
                            ReorderQuantity = srcPw.ReorderQuantity,
                            AllowBackorder = srcPw.AllowBackorder,
                            BackorderLimit = srcPw.BackorderLimit
                        });

                        if (!parameters.ZeroStock && srcPw.Stock > 0)
                        {
                            stockToInitialize.Add((
                                clonedVariant.Id,
                                srcPw.WarehouseId,
                                srcPw.Stock,
                                srcPw.ReorderPoint,
                                srcPw.ReorderQuantity));
                        }
                    }

                    clonedRoot.Products.Add(clonedVariant);
                }

                return true;
            });
                buildScope.Complete();
                return isBuilt;
            }
        }

        // Null when another product has taken the name or a SKU. CloneLock lets one copy at a time check and save.
        async Task<bool?> SaveAsync(ProductRoot clonedRoot)
        {
            await CloneLock.WaitAsync(cancellationToken);
            try
            {
                using var writeScope = efCoreScopeProvider.CreateScope();
                var isSaved = await writeScope.ExecuteWriteWithContextAsync<bool?>(async db =>
            {
                if (await db.RootProducts.AnyAsync(r => r.RootUrl == uniqueRootSlug, cancellationToken) ||
                    await db.Products.AnyAsync(p => p.Sku != null && uniqueSkus.Contains(p.Sku), cancellationToken))
                {
                    return null;
                }

                // These exist already, only the product is new
                object[] existing = [taxGroup!, productType!, .. collections, .. filters, .. shippingOptions];
                db.AttachRange(existing);
                db.RootProducts.Add(clonedRoot);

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
                        var link = _collectionFactory.CreateMembership(col.Id, clonedRoot.Id, sortOrder: nextSort, isAutomatic: false);
                        link.Collection = col;
                        link.ProductRoot = clonedRoot;
                        db.ProductRootCollections.Add(link);
                    }
                }
                await db.SaveChangesAsyncLogged(logger, result, cancellationToken);
                return result.Success;
            });

                if (isSaved == true && result.Success)
                {
                    writeScope.Complete();
                }

                return isSaved;
            }
            finally
            {
                CloneLock.Release();
            }
        }

        if (saved != true || !result.Success || clonedRoot == null)
        {
            return result;
        }

        // Auto-assign cloned product to owning store(s) if catalog restrictions are active
        if (multiStoreService != null && storeContext != null)
        {
            var scopeFilter = storeContext.GetScopeFilter();
            if (!scopeFilter.IsAllStores && scopeFilter.StoreId != Guid.Empty)
            {
                var assignTask = multiStoreService.AssignProductToStoreAsync(
                    scopeFilter.StoreId,
                    clonedRoot.Id,
                    cancellationToken);
                if (assignTask != null)
                {
                    await assignTask;
                }
            }
            else if (scopeFilter.IsAllStores && scopeFilter.AllowedStoreIds is { Count: > 0 })
            {
                var sourceStoreIds = await multiStoreService.GetProductStoreIdsAsync(source.Id, cancellationToken);
                var targetStoreIds = sourceStoreIds
                    .Where(id => scopeFilter.AllowedStoreIds.Contains(id))
                    .Distinct()
                    .ToList();

                foreach (var targetStoreId in targetStoreIds)
                {
                    var assignTask = multiStoreService.AssignProductToStoreAsync(
                        targetStoreId,
                        clonedRoot.Id,
                        cancellationToken);
                    if (assignTask != null)
                    {
                        await assignTask;
                    }
                }
            }
        }

        // Copy non-zero warehouse stock via WarehouseService when requested (ZeroStock == false)
        var anyStockCopied = false;
        foreach (var item in stockToInitialize)
        {
            var stockResult = await warehouseService.SetProductStock(
                new SetProductStockParameters
                {
                    ProductId = item.VariantId,
                    WarehouseId = item.WarehouseId,
                    Stock = item.Stock,
                    ReorderPoint = item.ReorderPoint,
                    ReorderQuantity = item.ReorderQuantity,
                    Reason = $"Cloned from '{source.RootName ?? source.Id.ToString()}'",
                    ActorName = parameters.ActorName
                },
                cancellationToken);

            if (stockResult.Success)
            {
                anyStockCopied = true;
            }
            else
            {
                var stockError = stockResult.Messages.FirstOrDefault()?.Message ?? "Failed to copy warehouse stock.";
                logger.LogWarning(
                    "Cloned product {ProductRootId} variant {VariantId} failed to copy stock ({Stock}) to warehouse {WarehouseId}: {Error}",
                    clonedRoot.Id,
                    item.VariantId,
                    item.Stock,
                    item.WarehouseId,
                    stockError);
                result.Messages.Add(new Shared.Models.ResultMessage
                {
                    ResultMessageType = Shared.Models.Enums.ResultMessageType.Warning,
                    Message = $"Stock copy failed for warehouse {item.WarehouseId}: {stockError}"
                });
            }
        }

        if (anyStockCopied)
        {
            var clonedVariantIds = clonedRoot.Products.Select(p => p.Id).ToList();
            using var refreshScope = efCoreScopeProvider.CreateScope();
            var refreshedWarehouses = await refreshScope.ExecuteWithContextAsync(async db =>
                await db.ProductWarehouses
                    .AsNoTracking()
                    .Where(pw => clonedVariantIds.Contains(pw.ProductId))
                    .ToListAsync(cancellationToken));
            refreshScope.Complete();

            var refreshedByVariant = refreshedWarehouses
                .GroupBy(pw => pw.ProductId)
                .ToDictionary(g => g.Key, g => g.ToList());
            foreach (var variant in clonedRoot.Products)
            {
                if (refreshedByVariant.TryGetValue(variant.Id, out var updatedWarehouses))
                {
                    variant.ProductWarehouses = updatedWarehouses;
                }
            }
        }

        await notificationPublisher.PublishAsync(new ProductCreatedNotification(clonedRoot), cancellationToken);

        result.ResultObject = clonedRoot;
        return result;
    }

    public async Task<CrudResult<BulkEditProductsResultDto>> BulkEditProductsAsync(
        BulkEditProductsParameters parameters,
        CancellationToken cancellationToken = default)
    {
        var result = new CrudResult<BulkEditProductsResultDto>();
        var request = parameters.Request;
        var rootIds = request.ProductRootIds
            .Where(id => id != Guid.Empty)
            .Distinct()
            .ToList();

        if (rootIds.Count == 0)
        {
            result.AddErrorMessage("At least one product must be selected.");
            return result;
        }

        if (rootIds.Count > MaxBulkEditProducts)
        {
            result.AddErrorMessage($"Bulk edit supports at most {MaxBulkEditProducts} products per request.");
            return result;
        }

        var hasAnyOperation =
            request.Status.HasValue ||
            request.TaxGroupId.HasValue ||
            request.ClearVendor ||
            request.Vendor != null ||
            request.PriceAdjustment != null ||
            request.CompareAtPriceAdjustment != null ||
            request.AddTags is { Count: > 0 } ||
            request.RemoveTags is { Count: > 0 } ||
            request.AddCollectionIds is { Count: > 0 } ||
            request.RemoveCollectionIds is { Count: > 0 } ||
            request.AddWarehouseIds is { Count: > 0 } ||
            request.RemoveWarehouseIds is { Count: > 0 };

        if (!hasAnyOperation)
        {
            result.AddErrorMessage("Select at least one change to apply.");
            return result;
        }

        if (!request.ClearVendor && request.Vendor != null && string.IsNullOrWhiteSpace(request.Vendor))
        {
            result.AddErrorMessage("Vendor name cannot be blank. Use Clear Vendor to remove the vendor.");
            return result;
        }

        if (request.PriceAdjustment != null && request.PriceAdjustment.Value < 0m)
        {
            result.AddErrorMessage("Price adjustment value cannot be negative.");
            return result;
        }

        if (request.CompareAtPriceAdjustment != null &&
            request.CompareAtPriceAdjustment.Mode is not (BulkCompareAtPriceMode.Clear or BulkCompareAtPriceMode.SetFromCurrentPrice) &&
            (!request.CompareAtPriceAdjustment.Value.HasValue || request.CompareAtPriceAdjustment.Value.Value < 0m))
        {
            result.AddErrorMessage("Compare-at price adjustment value must be zero or greater.");
            return result;
        }

        var allowedProductRootIds = await GetAllowedProductRootIdsAsync(cancellationToken);
        var allowedWarehouseIds = await GetAllowedWarehouseIdsAsync(cancellationToken);

        var requestedWarehouseIds = (request.AddWarehouseIds ?? [])
            .Concat(request.RemoveWarehouseIds ?? [])
            .Distinct()
            .ToList();

        if (allowedWarehouseIds != null && requestedWarehouseIds.Any(id => !allowedWarehouseIds.Contains(id)))
        {
            result.AddErrorMessage("One or more selected warehouses are not accessible in the current store.");
            return result;
        }

        // Resolve store currency for deterministic price rounding
        var storeCurrencyCode = "USD";
        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(runtime.Merchello.StoreCurrencyCode))
            {
                storeCurrencyCode = runtime.Merchello.StoreCurrencyCode;
            }
        }

        const int maxTagRetryAttempts = 3;
        var summary = new BulkEditProductsResultDto();
        var updatedRoots = new List<ProductRoot>();

        bool saved = false;
        for (var tagAttempt = 1; tagAttempt <= maxTagRetryAttempts; tagAttempt++)
        {
            result = new CrudResult<BulkEditProductsResultDto>();
            summary = new BulkEditProductsResultDto();
            updatedRoots = [];
            saved = false;

            try
            {
                using (var scope = efCoreScopeProvider.CreateScope())
                {
                    saved = await scope.ExecuteWriteWithContextAsync<bool>(async db =>
                    {
                        // Validate referenced TaxGroup if specified
                        if (request.TaxGroupId.HasValue)
                        {
                            var taxGroupExists = await db.TaxGroups.AnyAsync(t => t.Id == request.TaxGroupId.Value, cancellationToken);
                            if (!taxGroupExists)
                            {
                                result.AddErrorMessage("Selected tax group was not found.");
                                return false;
                            }
                        }

                        // Load target product roots with collections, join rows, tags, warehouses, and variants
                        var roots = await db.RootProducts
                            .Include(pr => pr.Collections)
                            .Include(pr => pr.ProductRootCollections)
                                .ThenInclude(prc => prc.Collection)
                            .Include(pr => pr.ProductRootTags)
                                .ThenInclude(prt => prt.ProductTag)
                            .Include(pr => pr.ProductRootWarehouses)
                            .Include(pr => pr.Products)
                                .ThenInclude(p => p.ProductWarehouses)
                            .AsSplitQuery()
                            .Where(pr => rootIds.Contains(pr.Id))
                            .ToListAsync(cancellationToken);

                        var scopedRoots = allowedProductRootIds != null
                            ? roots.Where(r => allowedProductRootIds.Contains(r.Id)).ToList()
                            : roots;

                        summary.SkippedCount = rootIds.Count - scopedRoots.Count;
                        if (scopedRoots.Count == 0)
                        {
                            result.AddErrorMessage("No accessible products were found to update.");
                            return false;
                        }

                        // Preload manual collections to add (automated collections are rule-managed);
                        // deduplicate overlapping add/remove IDs so EF Core never removes + adds the same composite PK.
                        var addCollectionIds = request.AddCollectionIds?.Distinct().ToList() ?? [];
                        var removeCollectionIds = request.RemoveCollectionIds?.Distinct().ToHashSet() ?? [];
                        removeCollectionIds.ExceptWith(addCollectionIds);
                        var collectionsToAdd = addCollectionIds.Count > 0
                            ? await db.ProductCollections
                                .Where(c => addCollectionIds.Contains(c.Id) && c.CollectionType == CollectionType.Manual)
                                .ToDictionaryAsync(c => c.Id, cancellationToken)
                            : [];

                        // Preload existing normalized tags & stage brand-new tags in memory only until
                        // at least one non-cancelled root references them (avoids orphan ProductTag rows).
                        var addTagNames = NormalizeDistinctTags(request.AddTags);
                        var addTagNormalized = addTagNames
                            .Select(t => t.Normalized)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        var removeTagKeys = NormalizeDistinctTags(request.RemoveTags)
                            .Select(t => t.Normalized)
                            .ToHashSet(StringComparer.OrdinalIgnoreCase);
                        removeTagKeys.ExceptWith(addTagNormalized);

                        var tagsByNormalized = new Dictionary<string, ProductTag>(StringComparer.OrdinalIgnoreCase);
                        var pendingNewTags = new Dictionary<Guid, ProductTag>();
                        if (addTagNames.Count > 0)
                        {
                            var normalizedKeys = addTagNames.Select(t => t.Normalized).ToList();
                            var existingTags = await db.ProductTags
                                .Where(t => normalizedKeys.Contains(t.NormalizedName))
                                .ToListAsync(cancellationToken);

                            foreach (var existing in existingTags)
                            {
                                tagsByNormalized[existing.NormalizedName] = existing;
                            }

                            foreach (var (display, normalized) in addTagNames)
                            {
                                if (!tagsByNormalized.ContainsKey(normalized))
                                {
                                    var created = productTagFactory.Create(display);
                                    tagsByNormalized[normalized] = created;
                                    pendingNewTags[created.Id] = created;
                                }
                            }
                        }

                        // Validate warehouses to add (deduplicate overlapping add/remove IDs)
                        var addWarehouseIds = request.AddWarehouseIds?.Distinct().ToList() ?? [];
                        var removeWarehouseIds = request.RemoveWarehouseIds?.Distinct().ToHashSet() ?? [];
                        removeWarehouseIds.ExceptWith(addWarehouseIds);
                        var validAddWarehouseIds = addWarehouseIds.Count > 0
                            ? (await db.Warehouses
                                .AsNoTracking()
                                .Where(w => addWarehouseIds.Contains(w.Id))
                                .Select(w => w.Id)
                                .ToListAsync(cancellationToken))
                                .ToHashSet()
                            : [];

                        var trimmedVendor = request.ClearVendor
                            ? null
                            : request.Vendor != null
                                ? TruncateOrNull(request.Vendor, MaxVendorLength)
                                : null;

                        var nowUtc = DateTime.UtcNow;

                        // Preload next SortOrder per collection being added so bulk-added products append cleanly
                        var nextSortByCollectionId = new Dictionary<Guid, int>();
                        if (collectionsToAdd.Count > 0)
                        {
                            var addColIds = collectionsToAdd.Keys.ToList();
                            var existingSortRows = await db.ProductRootCollections
                                .AsNoTracking()
                                .Where(prc => addColIds.Contains(prc.CollectionId))
                                .Select(prc => new { prc.CollectionId, prc.SortOrder })
                                .ToListAsync(cancellationToken);
                            foreach (var grp in existingSortRows.GroupBy(x => x.CollectionId))
                            {
                                nextSortByCollectionId[grp.Key] = grp.Max(x => x.SortOrder) + 1;
                            }
                        }

                        foreach (var root in scopedRoots)
                        {
                            // Guard against removing warehouses that still hold active reserved stock on any variant
                            if (!root.IsDigitalProduct && removeWarehouseIds.Count > 0)
                            {
                                var blockedByReservations = root.Products.Any(v =>
                                    v.ProductWarehouses.Any(pw =>
                                        removeWarehouseIds.Contains(pw.WarehouseId) && pw.ReservedStock > 0));
                                if (blockedByReservations)
                                {
                                    summary.Errors.Add(
                                        $"{root.RootName ?? root.Id.ToString()}: Cannot unassign warehouse(s) while variants have reserved stock.");
                                    summary.SkippedCount++;
                                    continue;
                                }
                            }

                            var addedTagLinks = new List<ProductRootTag>();
                            var removedTagLinks = new List<ProductRootTag>();
                            var addedCollectionLinks = new List<ProductRootCollection>();
                            var removedCollectionLinks = new List<ProductRootCollection>();
                            var addedRootWarehouses = new List<ProductRootWarehouse>();
                            var removedRootWarehouses = new List<ProductRootWarehouse>();
                            var addedVariantWarehouses = new List<(Product Variant, ProductWarehouse Row)>();
                            var removedVariantWarehouses = new List<(Product Variant, ProductWarehouse Row)>();
                            var updatedVariantsForRoot = 0;
                            var removedScheduleDate = false;

                            if (request.Status.HasValue)
                            {
                                var previousStatus = root.Status;
                                root.Status = request.Status.Value;
                                removedScheduleDate = ProductScheduleRules.DiscardSpentDates(
                                    root, previousStatus, root.PublishAtUtc, root.UnpublishAtUtc, nowUtc);
                                if (request.Status.Value == ProductStatus.Active)
                                {
                                    if (root.UnpublishAtUtc.HasValue && root.UnpublishAtUtc.Value <= nowUtc)
                                    {
                                        ProductScheduleRules.CancelUnpublish(root);
                                        removedScheduleDate = true;
                                    }

                                    if (root.PublishAtUtc.HasValue && root.PublishAtUtc.Value > nowUtc)
                                    {
                                        root.PublishAtUtc = null;
                                    }
                                }
                            }

                            if (request.TaxGroupId.HasValue)
                            {
                                root.TaxGroupId = request.TaxGroupId.Value;
                            }

                            if (request.ClearVendor || request.Vendor != null)
                            {
                                root.Vendor = trimmedVendor;
                            }

                            // Tags: remove then add
                            if (removeTagKeys.Count > 0)
                            {
                                var toRemove = root.ProductRootTags
                                    .Where(prt => prt.ProductTag != null && removeTagKeys.Contains(prt.ProductTag.NormalizedName))
                                    .ToList();
                                foreach (var link in toRemove)
                                {
                                    root.ProductRootTags.Remove(link);
                                    db.ProductRootTags.Remove(link);
                                    removedTagLinks.Add(link);
                                }
                            }

                            if (tagsByNormalized.Count > 0)
                            {
                                var currentTagIds = root.ProductRootTags.Select(prt => prt.ProductTagId).ToHashSet();
                                foreach (var tag in tagsByNormalized.Values)
                                {
                                    if (!currentTagIds.Contains(tag.Id))
                                    {
                                        var link = productTagFactory.CreateLink(root.Id, tag.Id);
                                        link.ProductTag = tag;
                                        root.ProductRootTags.Add(link);
                                        db.ProductRootTags.Add(link);
                                        addedTagLinks.Add(link);
                                        currentTagIds.Add(tag.Id);
                                    }
                                }
                            }

                            // Collections: remove then add (Manual collections only; Automated collections refresh on save).
                            // Operate directly on ProductRootCollection join rows so cancel rollback preserves SortOrder & IsAutomatic.
                            if (removeCollectionIds.Count > 0)
                            {
                                var linksToRemove = root.ProductRootCollections
                                    .Where(prc => removeCollectionIds.Contains(prc.CollectionId) &&
                                                  prc.Collection?.CollectionType == CollectionType.Manual)
                                    .ToList();
                                foreach (var link in linksToRemove)
                                {
                                    root.ProductRootCollections.Remove(link);
                                    if (link.Collection != null)
                                    {
                                        root.Collections.Remove(link.Collection);
                                    }

                                    db.ProductRootCollections.Remove(link);
                                    removedCollectionLinks.Add(link);
                                }
                            }

                            if (collectionsToAdd.Count > 0)
                            {
                                var currentColIds = root.ProductRootCollections.Select(prc => prc.CollectionId).ToHashSet();
                                foreach (var col in collectionsToAdd.Values)
                                {
                                    if (!currentColIds.Contains(col.Id))
                                    {
                                        var nextSort = nextSortByCollectionId.GetValueOrDefault(col.Id, 0);
                                        nextSortByCollectionId[col.Id] = nextSort + 1;
                                        var link = _collectionFactory.CreateMembership(col.Id, root.Id, sortOrder: nextSort, isAutomatic: false);
                                        link.Collection = col;
                                        link.ProductRoot = root;
                                        root.ProductRootCollections.Add(link);
                                        if (!root.Collections.Any(c => c.Id == col.Id))
                                        {
                                            root.Collections.Add(col);
                                        }

                                        db.ProductRootCollections.Add(link);
                                        addedCollectionLinks.Add(link);
                                        currentColIds.Add(col.Id);
                                    }
                                }
                            }

                            // Warehouses (skip for digital products)
                            if (!root.IsDigitalProduct)
                            {
                                // Read before any removal, so moving a variant between warehouses keeps its setting.
                                // Untracked (unlimited) only when the variant is already untracked everywhere.
                                var untrackedVariantIds = root.Products
                                    .Where(v => v.ProductWarehouses.Count > 0 && v.ProductWarehouses.All(pw => !pw.TrackStock))
                                    .Select(v => v.Id)
                                    .ToHashSet();

                                if (removeWarehouseIds.Count > 0)
                                {
                                    foreach (var prw in root.ProductRootWarehouses.Where(x => removeWarehouseIds.Contains(x.WarehouseId)).ToList())
                                    {
                                        root.ProductRootWarehouses.Remove(prw);
                                        db.ProductRootWarehouses.Remove(prw);
                                        removedRootWarehouses.Add(prw);
                                    }

                                    // Also remove corresponding zero-reserved variant ProductWarehouse rows so no orphan
                                    // inventory rows remain visible on the Inventory workspace.
                                    foreach (var variant in root.Products)
                                    {
                                        foreach (var pw in variant.ProductWarehouses.Where(x => removeWarehouseIds.Contains(x.WarehouseId)).ToList())
                                        {
                                            variant.ProductWarehouses.Remove(pw);
                                            db.ProductWarehouses.Remove(pw);
                                            removedVariantWarehouses.Add((variant, pw));
                                        }
                                    }
                                }

                                if (validAddWarehouseIds.Count > 0)
                                {
                                    var existingWhIds = root.ProductRootWarehouses.Select(x => x.WarehouseId).ToHashSet();
                                    var nextPriority = root.ProductRootWarehouses.Count > 0
                                        ? root.ProductRootWarehouses.Max(x => x.PriorityOrder) + 1
                                        : 1;

                                    foreach (var whId in addWarehouseIds)
                                    {
                                        if (!validAddWarehouseIds.Contains(whId)) continue;
                                        if (!existingWhIds.Contains(whId))
                                        {
                                            var link = new ProductRootWarehouse
                                            {
                                                ProductRootId = root.Id,
                                                WarehouseId = whId,
                                                PriorityOrder = nextPriority++
                                            };
                                            root.ProductRootWarehouses.Add(link);
                                            db.ProductRootWarehouses.Add(link);
                                            addedRootWarehouses.Add(link);
                                            existingWhIds.Add(whId);
                                        }

                                        foreach (var variant in root.Products)
                                        {
                                            if (!variant.ProductWarehouses.Any(pw => pw.WarehouseId == whId))
                                            {
                                                // The new location starts empty with backorders off, so assigning a
                                                // warehouse never makes a sold-out variant buyable.
                                                var pw = new ProductWarehouse
                                                {
                                                    ProductId = variant.Id,
                                                    WarehouseId = whId,
                                                    TrackStock = !untrackedVariantIds.Contains(variant.Id)
                                                };
                                                variant.ProductWarehouses.Add(pw);
                                                db.ProductWarehouses.Add(pw);
                                                addedVariantWarehouses.Add((variant, pw));
                                            }
                                        }
                                    }
                                }
                            }

                            // Variant-level price / compare-at adjustments:
                            // Apply PriceAdjustment first while preserving originalPrice for SetFromCurrentPrice,
                            // so CompareAtPriceAdjustment evaluates PreviousPrice > Price against the final Price.
                            foreach (var variant in root.Products)
                            {
                                var originalPrice = variant.Price;
                                var variantModified = false;

                                if (request.PriceAdjustment != null)
                                {
                                    variant.Price = ComputeAdjustedAmount(variant.Price, request.PriceAdjustment.Mode, request.PriceAdjustment.Value, storeCurrencyCode);
                                    variantModified = true;
                                }

                                if (request.CompareAtPriceAdjustment != null)
                                {
                                    if (ApplyCompareAtAdjustment(variant, originalPrice, request.CompareAtPriceAdjustment, storeCurrencyCode))
                                    {
                                        variantModified = true;
                                    }
                                }

                                // Single sale-state invariant: OnSale requires a strictly greater PreviousPrice
                                if ((request.PriceAdjustment != null || request.CompareAtPriceAdjustment != null) &&
                                    variant.OnSale &&
                                    (!variant.PreviousPrice.HasValue || variant.PreviousPrice.Value <= variant.Price))
                                {
                                    variant.OnSale = false;
                                    variant.SaleStartUtc = null;
                                    variant.SaleEndUtc = null;
                                    variantModified = true;
                                }

                                if (variantModified)
                                {
                                    variant.DateUpdated = nowUtc;
                                    updatedVariantsForRoot++;
                                }
                            }

                            var savingNotification = new ProductSavingNotification(root);
                            if (await notificationPublisher.PublishCancelableAsync(savingNotification, cancellationToken))
                            {
                                summary.Errors.Add($"{root.RootName ?? root.Id.ToString()}: {savingNotification.CancelReason ?? "Update cancelled."}");

                                // Revert all tracked changes for this cancelled product root cleanly
                                var rootEntry = db.Entry(root);
                                rootEntry.CurrentValues.SetValues(rootEntry.OriginalValues);
                                rootEntry.State = EntityState.Unchanged;

                                foreach (var variant in root.Products)
                                {
                                    var vEntry = db.Entry(variant);
                                    vEntry.CurrentValues.SetValues(vEntry.OriginalValues);
                                    vEntry.State = EntityState.Unchanged;
                                }

                                foreach (var addedLink in addedTagLinks)
                                {
                                    root.ProductRootTags.Remove(addedLink);
                                    db.Entry(addedLink).State = EntityState.Detached;
                                }
                                foreach (var removedLink in removedTagLinks)
                                {
                                    db.Entry(removedLink).State = EntityState.Unchanged;
                                    root.ProductRootTags.Add(removedLink);
                                }

                                foreach (var addedColLink in addedCollectionLinks)
                                {
                                    root.ProductRootCollections.Remove(addedColLink);
                                    if (addedColLink.Collection != null)
                                    {
                                        root.Collections.Remove(addedColLink.Collection);
                                    }

                                    db.Entry(addedColLink).State = EntityState.Detached;
                                }
                                foreach (var removedColLink in removedCollectionLinks)
                                {
                                    db.Entry(removedColLink).State = EntityState.Unchanged;
                                    root.ProductRootCollections.Add(removedColLink);
                                    if (removedColLink.Collection != null &&
                                        !root.Collections.Any(c => c.Id == removedColLink.CollectionId))
                                    {
                                        root.Collections.Add(removedColLink.Collection);
                                    }
                                }

                                foreach (var addedPrw in addedRootWarehouses)
                                {
                                    root.ProductRootWarehouses.Remove(addedPrw);
                                    db.Entry(addedPrw).State = EntityState.Detached;
                                }
                                foreach (var removedPrw in removedRootWarehouses)
                                {
                                    db.Entry(removedPrw).State = EntityState.Unchanged;
                                    root.ProductRootWarehouses.Add(removedPrw);
                                }

                                foreach (var (variant, addedPw) in addedVariantWarehouses)
                                {
                                    variant.ProductWarehouses.Remove(addedPw);
                                    db.Entry(addedPw).State = EntityState.Detached;
                                }
                                foreach (var (variant, removedPw) in removedVariantWarehouses)
                                {
                                    db.Entry(removedPw).State = EntityState.Unchanged;
                                    variant.ProductWarehouses.Add(removedPw);
                                }

                                summary.SkippedCount++;
                                continue;
                            }

                            summary.UpdatedVariantCount += updatedVariantsForRoot;
                            updatedRoots.Add(root);
                            summary.ProcessedRootCount++;
                            if (removedScheduleDate) summary.RemovedScheduleDateCount++;
                        }

                        // Only persist brand-new ProductTag entities that are referenced by at least one
                        // non-cancelled updated product root (prevents orphan tags when all roots cancel).
                        if (pendingNewTags.Count > 0)
                        {
                            var referencedNewTagIds = updatedRoots
                                .SelectMany(r => r.ProductRootTags)
                                .Select(prt => prt.ProductTagId)
                                .ToHashSet();

                            foreach (var (tagId, newTag) in pendingNewTags)
                            {
                                if (referencedNewTagIds.Contains(tagId))
                                {
                                    if (db.Entry(newTag).State == EntityState.Detached)
                                    {
                                        db.ProductTags.Add(newTag);
                                    }
                                }
                                else if (db.Entry(newTag).State != EntityState.Detached)
                                {
                                    db.Entry(newTag).State = EntityState.Detached;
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
                                                IsProductTagUniqueConstraintViolation(ex))
            {
                logger.LogWarning(
                    ex,
                    "Concurrent ProductTag creation conflict during bulk edit. Retry {Attempt}/{MaxAttempts}.",
                    tagAttempt,
                    maxTagRetryAttempts);
            }
        }

        if (!saved || !result.Success)
        {
            return result;
        }

        foreach (var root in updatedRoots)
        {
            await notificationPublisher.PublishAsync(new ProductSavedNotification(root), cancellationToken);
        }

        result.ResultObject = summary;
        return result;
    }

    public async Task<int> BackfillVendorAndTagsFromExtendedDataAsync(CancellationToken cancellationToken = default)
    {
        const int batchSize = 200;
        var candidateIds = new List<Guid>();

        // Phase 1: Lightweight read-only paginated scan (no write lock acquired when nothing needs backfill).
        Guid? cursor = null;
        while (true)
        {
            List<(Guid Id, string? Vendor, Dictionary<string, object> ExtendedData, bool HasTags)> page;
            using (var readScope = efCoreScopeProvider.CreateScope())
            {
                page = await readScope.ExecuteWithContextAsync(async db =>
                {
                    IQueryable<ProductRoot> query = db.RootProducts.AsNoTracking();
                    if (cursor.HasValue)
                    {
                        var lastId = cursor.Value;
                        query = query.Where(pr => pr.Id.CompareTo(lastId) > 0);
                    }

                    var rows = await query
                        .OrderBy(pr => pr.Id)
                        .Take(batchSize)
                        .Select(pr => new
                        {
                            pr.Id,
                            pr.Vendor,
                            pr.ExtendedData,
                            HasTags = pr.ProductRootTags.Any()
                        })
                        .ToListAsync(cancellationToken);

                    return rows
                        .Select(r => (r.Id, r.Vendor, r.ExtendedData, r.HasTags))
                        .ToList();
                });
                readScope.Complete();
            }

            if (page.Count == 0)
            {
                break;
            }

            cursor = page[^1].Id;

            foreach (var row in page)
            {
                if (row.ExtendedData == null || row.ExtendedData.Count == 0)
                {
                    continue;
                }

                var needsVendor = string.IsNullOrWhiteSpace(row.Vendor) &&
                    !string.IsNullOrWhiteSpace(ReadFirstExtendedString(row.ExtendedData, "Vendor", "VendorId", "Shopify:Vendor"));
                var needsTags = !row.HasTags && ReadLegacyTags(row.ExtendedData).Count > 0;
                if (needsVendor || needsTags)
                {
                    candidateIds.Add(row.Id);
                }
            }

            if (page.Count < batchSize)
            {
                break;
            }
        }

        if (candidateIds.Count == 0)
        {
            return 0;
        }

        // Phase 2: Process only candidate roots in bounded short write scopes.
        var updatedCount = 0;
        foreach (var batch in candidateIds.Chunk(batchSize))
        {
            var batchIds = batch.ToList();
            using var writeScope = efCoreScopeProvider.CreateScope();
            var batchUpdated = await writeScope.ExecuteWriteWithContextAsync(async db =>
            {
                var roots = await db.RootProducts
                    .Include(pr => pr.ProductRootTags)
                    .Where(pr => batchIds.Contains(pr.Id))
                    .ToListAsync(cancellationToken);

                if (roots.Count == 0)
                {
                    return 0;
                }

                var desiredTagKeys = roots
                    .Where(r => r.ProductRootTags.Count == 0)
                    .SelectMany(r => ReadLegacyTags(r.ExtendedData))
                    .Select(t => t.Normalized)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var existingTags = desiredTagKeys.Count > 0
                    ? await db.ProductTags
                        .Where(t => desiredTagKeys.Contains(t.NormalizedName))
                        .ToListAsync(cancellationToken)
                    : [];
                var tagsByNormalized = existingTags.ToDictionary(t => t.NormalizedName, StringComparer.OrdinalIgnoreCase);

                var localUpdated = 0;
                foreach (var root in roots)
                {
                    var changed = false;

                    if (string.IsNullOrWhiteSpace(root.Vendor))
                    {
                        var legacyVendor = ReadFirstExtendedString(root.ExtendedData, "Vendor", "VendorId", "Shopify:Vendor");
                        if (!string.IsNullOrWhiteSpace(legacyVendor))
                        {
                            root.Vendor = TruncateOrNull(legacyVendor, MaxVendorLength);
                            changed = true;
                        }
                    }

                    if (root.ProductRootTags.Count == 0)
                    {
                        var legacyTags = ReadLegacyTags(root.ExtendedData);
                        if (legacyTags.Count > 0)
                        {
                            var assignedTagIds = new HashSet<Guid>();
                            foreach (var (display, normalized) in legacyTags)
                            {
                                if (!tagsByNormalized.TryGetValue(normalized, out var tag))
                                {
                                    tag = productTagFactory.Create(display);
                                    db.ProductTags.Add(tag);
                                    tagsByNormalized[normalized] = tag;
                                }

                                if (assignedTagIds.Add(tag.Id))
                                {
                                    var link = productTagFactory.CreateLink(root.Id, tag.Id);
                                    root.ProductRootTags.Add(link);
                                    db.ProductRootTags.Add(link);
                                    changed = true;
                                }
                            }
                        }
                    }

                    if (changed)
                    {
                        localUpdated++;
                    }
                }

                if (localUpdated > 0)
                {
                    await db.SaveChangesAsync(cancellationToken);
                }

                return localUpdated;
            });
            writeScope.Complete();
            updatedCount += batchUpdated;
        }

        return updatedCount;
    }

    private decimal ComputeAdjustedAmount(decimal currentAmount, BulkPriceAdjustmentMode mode, decimal value, string currencyCode)
    {
        var raw = mode switch
        {
            BulkPriceAdjustmentMode.SetFixed => value,
            BulkPriceAdjustmentMode.IncreaseAmount => currentAmount + value,
            BulkPriceAdjustmentMode.DecreaseAmount => currentAmount - value,
            BulkPriceAdjustmentMode.IncreasePercent => currentAmount * (1m + (value / 100m)),
            BulkPriceAdjustmentMode.DecreasePercent => currentAmount * (1m - (value / 100m)),
            _ => currentAmount
        };

        var clamped = Math.Max(0m, raw);
        return currencyService != null
            ? currencyService.Round(clamped, currencyCode)
            : Math.Round(clamped, 2, MidpointRounding.AwayFromZero);
    }

    private bool ApplyCompareAtAdjustment(
        Product variant,
        decimal originalPrice,
        BulkCompareAtPriceAdjustmentDto adjustment,
        string currencyCode)
    {
        if (adjustment.Mode == BulkCompareAtPriceMode.Clear)
        {
            variant.PreviousPrice = null;
            variant.OnSale = false;
            variant.SaleStartUtc = null;
            variant.SaleEndUtc = null;
            return true;
        }

        if (adjustment.Mode == BulkCompareAtPriceMode.SetFromCurrentPrice)
        {
            variant.PreviousPrice = originalPrice;
            if (adjustment.SetOnSale.HasValue)
            {
                variant.OnSale = adjustment.SetOnSale.Value && variant.PreviousPrice > variant.Price;
                if (!variant.OnSale)
                {
                    variant.SaleStartUtc = null;
                    variant.SaleEndUtc = null;
                }
            }
            return true;
        }

        var value = adjustment.Value ?? 0m;
        if (adjustment.Mode == BulkCompareAtPriceMode.SetFixed)
        {
            variant.PreviousPrice = ComputeAdjustedAmount(0m, BulkPriceAdjustmentMode.SetFixed, value, currencyCode);
            if (adjustment.SetOnSale.HasValue)
            {
                variant.OnSale = adjustment.SetOnSale.Value && variant.PreviousPrice > variant.Price;
                if (!variant.OnSale)
                {
                    variant.SaleStartUtc = null;
                    variant.SaleEndUtc = null;
                }
            }
            else if (variant.OnSale && variant.PreviousPrice <= variant.Price)
            {
                variant.OnSale = false;
                variant.SaleStartUtc = null;
                variant.SaleEndUtc = null;
            }
            return true;
        }

        // Relative compare-at adjustments (+/-/%) only adjust variants that already have a compare-at price;
        // never silently fabricate a compare-at price from current price (use SetFromCurrentPrice explicitly).
        if (!variant.PreviousPrice.HasValue)
        {
            return false;
        }

        var priceMode = adjustment.Mode switch
        {
            BulkCompareAtPriceMode.IncreaseAmount => BulkPriceAdjustmentMode.IncreaseAmount,
            BulkCompareAtPriceMode.DecreaseAmount => BulkPriceAdjustmentMode.DecreaseAmount,
            BulkCompareAtPriceMode.IncreasePercent => BulkPriceAdjustmentMode.IncreasePercent,
            BulkCompareAtPriceMode.DecreasePercent => BulkPriceAdjustmentMode.DecreasePercent,
            _ => BulkPriceAdjustmentMode.SetFixed
        };

        variant.PreviousPrice = ComputeAdjustedAmount(variant.PreviousPrice.Value, priceMode, value, currencyCode);
        if (adjustment.SetOnSale.HasValue)
        {
            variant.OnSale = adjustment.SetOnSale.Value && variant.PreviousPrice > variant.Price;
            if (!variant.OnSale)
            {
                variant.SaleStartUtc = null;
                variant.SaleEndUtc = null;
            }
        }
        else if (variant.OnSale && variant.PreviousPrice <= variant.Price)
        {
            variant.OnSale = false;
            variant.SaleStartUtc = null;
            variant.SaleEndUtc = null;
        }

        return true;
    }

    private static async Task<string> GenerateUniqueRootSlugAsync(
        MerchelloDbContext db,
        string baseSlug,
        CancellationToken ct)
    {
        var candidate = baseSlug;
        var counter = 2;
        while (await db.RootProducts.AsNoTracking().AnyAsync(pr => pr.RootUrl == candidate, ct))
        {
            candidate = $"{baseSlug}-{counter++}";
        }

        return candidate;
    }

    private static string GenerateUniqueLocalSlug(string baseSlug, HashSet<string> usedSlugs)
    {
        var candidate = baseSlug;
        var counter = 2;
        while (!usedSlugs.Add(candidate))
        {
            candidate = $"{baseSlug}-{counter++}";
        }

        return candidate;
    }

    internal static bool IsProductTagUniqueConstraintViolation(DbUpdateException ex)
    {
        var message = $"{ex.Message} {ex.InnerException?.Message}";
        return message.Contains("merchelloProductTags", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("IX_merchelloProductTags_NormalizedName", StringComparison.OrdinalIgnoreCase);
    }

    private static string ComputeSkuLookupPrefix(string? sourceSku, string suffix)
    {
        var baseSku = string.IsNullOrWhiteSpace(sourceSku)
            ? $"PROD{suffix}"
            : $"{sourceSku.Trim()}{suffix}";

        if (baseSku.Length > MaxSkuLength)
        {
            baseSku = baseSku[..MaxSkuLength];
        }

        // Leave room for collision suffixes ("-2" .. "-99999") that truncate the tail of max-length SKUs
        const int suffixReserve = 8;
        return baseSku.Length > MaxSkuLength - suffixReserve
            ? baseSku[..(MaxSkuLength - suffixReserve)]
            : baseSku;
    }

    private static async Task<List<string>> QueryExistingSkusByPrefixesAsync(
        MerchelloDbContext db,
        List<string> prefixes,
        CancellationToken ct)
    {
        if (prefixes.Count == 0)
        {
            return [];
        }

        var results = new List<string>();
        var toLowerMethod = typeof(string).GetMethod(nameof(string.ToLower), Type.EmptyTypes)!;
        var startsWithMethod = typeof(string).GetMethod(nameof(string.StartsWith), [typeof(string)])!;

        foreach (var chunk in prefixes.Chunk(25))
        {
            var param = Expression.Parameter(typeof(Product), "p");
            var skuProp = Expression.Property(param, nameof(Product.Sku));
            var skuNotNull = Expression.NotEqual(skuProp, Expression.Constant(null, typeof(string)));
            var skuLower = Expression.Call(skuProp, toLowerMethod);

            Expression? orChain = null;
            foreach (var rawPrefix in chunk)
            {
                if (string.IsNullOrEmpty(rawPrefix)) continue;
                var lowerPrefix = rawPrefix.ToLowerInvariant();
                var startsWithCall = Expression.Call(skuLower, startsWithMethod, Expression.Constant(lowerPrefix));
                orChain = orChain == null ? startsWithCall : Expression.OrElse(orChain, startsWithCall);
            }

            if (orChain == null) continue;

            var lambda = Expression.Lambda<Func<Product, bool>>(Expression.AndAlso(skuNotNull, orChain), param);
            var matched = await db.Products
                .AsNoTracking()
                .Where(lambda)
                .Select(p => p.Sku!)
                .ToListAsync(ct);

            results.AddRange(matched);
        }

        return results;
    }

    private static string GenerateUniqueSku(string? sourceSku, string suffix, HashSet<string> usedSkus)
    {
        var baseSku = string.IsNullOrWhiteSpace(sourceSku)
            ? $"PROD{suffix}"
            : $"{sourceSku.Trim()}{suffix}";

        if (baseSku.Length > MaxSkuLength)
        {
            baseSku = baseSku[..MaxSkuLength];
        }

        var candidate = baseSku;
        var counter = 2;
        while (!usedSkus.Add(candidate))
        {
            var counterText = $"-{counter++}";
            var prefixLen = Math.Max(1, MaxSkuLength - counterText.Length);
            var prefix = baseSku.Length > prefixLen ? baseSku[..prefixLen] : baseSku;
            candidate = $"{prefix}{counterText}";
        }

        return candidate;
    }

    private static string? RemapVariantOptionsKey(string? variantOptionsKey, Dictionary<Guid, Guid> idMap)
    {
        if (string.IsNullOrWhiteSpace(variantOptionsKey) || idMap.Count == 0)
        {
            return variantOptionsKey;
        }

        var parts = variantOptionsKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var remapped = parts.Select(part =>
            Guid.TryParse(part, out var oldId) && idMap.TryGetValue(oldId, out var newId)
                ? newId.ToString()
                : part);

        return string.Join(',', remapped);
    }

    private static Dictionary<string, object> CloneExtendedData(Dictionary<string, object>? source)
    {
        if (source == null || source.Count == 0)
        {
            return [];
        }

        var copy = new Dictionary<string, object>(source.Count);
        foreach (var (key, value) in source)
        {
            if (value == null) continue;
            var unwrapped = value.UnwrapJsonElement();
            if (unwrapped != null)
            {
                copy[key] = unwrapped;
            }
        }

        return copy;
    }

    internal static List<(string Display, string Normalized)> NormalizeDistinctTags(IEnumerable<string>? rawTags)
    {
        if (rawTags == null)
        {
            return [];
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<(string Display, string Normalized)>();

        foreach (var raw in rawTags)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var display = raw.Trim();
            if (display.Length > ProductTagFactory.MaxTagLength)
            {
                display = display[..ProductTagFactory.MaxTagLength].Trim();
            }

            if (string.IsNullOrEmpty(display)) continue;
            var normalized = display.ToLowerInvariant();
            if (seen.Add(normalized))
            {
                result.Add((display, normalized));
            }
        }

        return result;
    }

    private static string? TruncateOrNull(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Length > maxLength ? trimmed[..maxLength].Trim() : trimmed;
    }

    private static string? ReadFirstExtendedString(Dictionary<string, object>? extendedData, params string[] keys)
    {
        if (extendedData == null || extendedData.Count == 0)
        {
            return null;
        }

        foreach (var key in keys)
        {
            if (TryGetExtendedValueCaseInsensitive(extendedData, key, out var raw) && raw != null)
            {
                var str = raw.UnwrapJsonElement()?.ToString()?.Trim();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    return str;
                }
            }
        }

        return null;
    }

    private static bool TryGetExtendedValueCaseInsensitive(
        Dictionary<string, object> extendedData,
        string targetKey,
        out object? value)
    {
        if (extendedData.TryGetValue(targetKey, out value))
        {
            return true;
        }

        foreach (var (k, v) in extendedData)
        {
            if (string.Equals(k, targetKey, StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }

        value = null;
        return false;
    }

    private static List<(string Display, string Normalized)> ReadLegacyTags(Dictionary<string, object>? extendedData)
    {
        if (extendedData == null || extendedData.Count == 0)
        {
            return [];
        }

        var rawValues = new List<string>();
        var targetKeys = new[] { "Tags", "Shopify:Tags" };
        foreach (var (key, raw) in extendedData)
        {
            if (raw == null || !targetKeys.Any(tk => string.Equals(tk, key, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            if (raw is JsonElement jsonElement && jsonElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in jsonElement.EnumerateArray())
                {
                    var text = item.GetString();
                    if (!string.IsNullOrWhiteSpace(text))
                    {
                        rawValues.Add(text);
                    }
                }
                continue;
            }

            if (raw is IEnumerable<string> enumerable)
            {
                rawValues.AddRange(enumerable);
                continue;
            }

            var str = raw.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(str))
            {
                rawValues.AddRange(str.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }

        return NormalizeDistinctTags(rawValues);
    }
}
