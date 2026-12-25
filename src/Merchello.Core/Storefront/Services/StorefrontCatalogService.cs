using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Core.Subscriptions.Dtos;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Helpers;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Services.Interfaces;
using Merchello.Core.Tax.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Storefront.Services;

/// <summary>
/// Public Headless Storefront Catalog API implementation (P5.4).
/// Strictly serves currently published products only and never exposes server-only protected metadata.
/// </summary>
public class StorefrontCatalogService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IProductSearchService productSearchService,
    ICurrencyService currencyService,
    SlugHelper slugHelper,
    IMerchelloStoreSettingsService? storeSettingsService = null,
    IStorefrontContextService? storefrontContextService = null,
    ICatalogLocalizationService? catalogLocalizationService = null,
    IPriceResolutionService? priceResolutionService = null,
    IStoreContext? storeContext = null,
    IMerchelloMultiStoreService? multiStoreService = null,
    ICacheService? cacheService = null,
    IProductBundleService? productBundleService = null,
    ICustomerSegmentService? customerSegmentService = null,
    ICheckoutMemberService? checkoutMemberService = null,
    ICustomerService? customerService = null,
    ITaxService? taxService = null,
    IExchangeRateCache? exchangeRateCache = null,
    IMarketService? marketService = null,
    ISellingPlanService? sellingPlanService = null,
    ILogger<StorefrontCatalogService>? logger = null,
    ISubscriptionRenewalQuoteService? renewalQuoteService = null) : IStorefrontCatalogService
{
    private static readonly TimeSpan CatalogCacheTtl = TimeSpan.FromSeconds(60);

    public async Task<bool> IsAuthorizedRequestAsync(string? apiKeyHeader, CancellationToken ct = default)
    {
        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;
        bool requireKey;
        Guid? resolvedStoreId;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (requireKey, resolvedStoreId) = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.MerchelloStores.AsNoTracking();
                var store = activeStoreId.HasValue
                    ? await query.FirstOrDefaultAsync(s => s.Id == activeStoreId.Value, ct)
                      ?? await query.FirstOrDefaultAsync(s => s.IsDefault, ct)
                      ?? await query.FirstOrDefaultAsync(ct)
                    : await query.FirstOrDefaultAsync(s => s.IsDefault, ct)
                      ?? await query.FirstOrDefaultAsync(ct);
                return (store?.HeadlessCatalogRequireApiKey ?? false, store?.Id);
            });
            scope.Complete();
        }

        if (!requireKey)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(apiKeyHeader))
        {
            return false;
        }

        var token = apiKeyHeader.Trim();
        var hashHex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
        var nowUtc = DateTime.UtcNow;
        var effectiveStoreId = activeStoreId ?? resolvedStoreId;

        using var keyScope = efCoreScopeProvider.CreateScope();
        var matchedKey = await keyScope.ExecuteWithContextAsync(async db =>
            await db.McpApiKeys
                .AsNoTracking()
                .Where(k =>
                    k.KeyHash == hashHex &&
                    k.RevokedAtUtc == null &&
                    (k.ExpiresAtUtc == null || k.ExpiresAtUtc > nowUtc) &&
                    (k.StoreId == null || (effectiveStoreId.HasValue && k.StoreId == effectiveStoreId.Value)))
                .Select(k => new { k.Id, k.ScopesJson })
                .FirstOrDefaultAsync(ct));
        keyScope.Complete();

        if (matchedKey == null)
        {
            return false;
        }

        return HasCatalogReadScope(matchedKey.ScopesJson);
    }

    private static bool HasCatalogReadScope(string? scopesJson)
    {
        if (string.IsNullOrWhiteSpace(scopesJson))
        {
            return true;
        }

        try
        {
            var scopes = JsonSerializer.Deserialize<List<string>>(scopesJson);
            if (scopes == null || scopes.Count == 0)
            {
                return true;
            }

            return scopes.Any(s =>
                string.Equals(s, McpScopes.CatalogRead, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "storefront:catalog:read", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(s, "*", StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private async Task<HashSet<Guid>?> ResolveAllowedProductIdsAsync(CancellationToken ct)
    {
        if (multiStoreService == null || storeContext == null || storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        return await multiStoreService.GetAllowedProductRootIdsAsync(storeContext.CurrentStoreId, ct);
    }

    private async Task<HashSet<Guid>?> ResolveAllowedWarehouseIdsAsync(CancellationToken ct)
    {
        if (multiStoreService == null || storeContext == null || storeContext.CurrentStoreId == Guid.Empty)
        {
            return null;
        }

        return await multiStoreService.GetAllowedWarehouseIdsAsync(storeContext.CurrentStoreId, ct);
    }

    public async Task<CatalogProductPageDto> GetProductsAsync(
        CatalogQueryParameters parameters,
        CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 100);
        var allowedProductIds = await ResolveAllowedProductIdsAsync(ct);
        if (allowedProductIds is { Count: 0 })
        {
            return new CatalogProductPageDto([], 0, page, pageSize);
        }

        var allowedWarehouseIds = await ResolveAllowedWarehouseIdsAsync(ct);
        var allowedWarehouseList = allowedWarehouseIds?.ToList();

        var pricingCtx = await ResolvePricingContextAsync(parameters.CurrencyCode, parameters.CountryCode, ct);
        var nowUtc = DateTime.UtcNow;
        var normalizedCulture = string.IsNullOrWhiteSpace(parameters.Culture) ? null : parameters.Culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];
        var normalizedSort = SearchSortOptions.Normalize(parameters.SortBy, SearchSortOptions.NameAsc);

        var isPriceSort = normalizedSort is SearchSortOptions.PriceAsc or SearchSortOptions.PriceDesc;
        var isFeaturedSort = normalizedSort == SearchSortOptions.Featured && parameters.CollectionId.HasValue;
        var isFeaturedGlobalSort = normalizedSort == SearchSortOptions.Featured && !parameters.CollectionId.HasValue;
        var isRatingSort = normalizedSort == SearchSortOptions.Rating;
        var isDateOrPopularitySort = normalizedSort is SearchSortOptions.Newest or SearchSortOptions.Oldest or
            SearchSortOptions.BestSelling or SearchSortOptions.Rating || isFeaturedGlobalSort;
        var hasPriceFilter = parameters.MinPrice.HasValue || parameters.MaxPrice.HasValue;
        var needsLocalizedSort = !string.IsNullOrWhiteSpace(normalizedCulture);

        // Fast pure-SQL paging path: filter, count, sort, and Skip/Take in SQL, then hydrate ONLY the pageSize winning roots.
        if (!isPriceSort && !isDateOrPopularitySort && !hasPriceFilter && !needsLocalizedSort)
        {
            var canUsePureSql = true;
            var total = 0;
            List<Guid> pageRootIds = [];
            List<ProductRoot> pageRoots = [];
            Dictionary<Guid, ProductRootTranslation> translationsByRoot = [];
            Dictionary<Guid, string> collectionNamesById = [];

            using (var scope = efCoreScopeProvider.CreateScope())
            {
                (canUsePureSql, total, pageRootIds, pageRoots, translationsByRoot, collectionNamesById) =
                    await scope.ExecuteWithContextAsync(async db =>
                    {
                        var query = BuildCatalogRootsQuery(db, parameters, allowedProductIds, nowUtc);

                        if (parameters.InStockOnly == true)
                        {
                            var hasExplodeBundles = productBundleService != null &&
                                await query.AnyAsync(pr => pr.Products.Any(p =>
                                    p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents), ct);
                            if (hasExplodeBundles)
                            {
                                return (false, 0, new List<Guid>(), new List<ProductRoot>(),
                                    new Dictionary<Guid, ProductRootTranslation>(), new Dictionary<Guid, string>());
                            }

                            query = ApplySqlInStockFilter(query, allowedWarehouseList);
                        }

                        var count = await query.CountAsync(ct);
                        if (count == 0)
                        {
                            return (true, 0, new List<Guid>(), new List<ProductRoot>(),
                                new Dictionary<Guid, ProductRootTranslation>(), new Dictionary<Guid, string>());
                        }

                        IQueryable<ProductRoot> orderedQuery;
                        if (isFeaturedSort)
                        {
                            var featuredCollectionId = parameters.CollectionId!.Value;
                            orderedQuery = query
                                .OrderBy(pr => pr.ProductRootCollections
                                    .Where(prc => prc.CollectionId == featuredCollectionId)
                                    .Select(prc => prc.SortOrder)
                                    .FirstOrDefault())
                                .ThenBy(pr => (pr.RootName ?? string.Empty).ToLower())
                                .ThenBy(pr => pr.RootName ?? string.Empty)
                                .ThenBy(pr => pr.Id);
                        }
                        else if (normalizedSort is "name-desc" or "name_desc")
                        {
                            orderedQuery = query
                                .OrderByDescending(pr => (pr.RootName ?? string.Empty).ToLower())
                                .ThenByDescending(pr => pr.RootName ?? string.Empty)
                                .ThenBy(pr => pr.Id);
                        }
                        else
                        {
                            orderedQuery = query
                                .OrderBy(pr => (pr.RootName ?? string.Empty).ToLower())
                                .ThenBy(pr => pr.RootName ?? string.Empty)
                                .ThenBy(pr => pr.Id);
                        }

                        var ids = await orderedQuery
                            .Skip((page - 1) * pageSize)
                            .Take(pageSize)
                            .Select(pr => pr.Id)
                            .ToListAsync(ct);

                        var (hydratedRoots, trMap, collMap) = await HydrateCatalogRootsAsync(
                            db, ids, normalizedCulture, neutralCulture, ct);

                        return (true, count, ids, hydratedRoots, trMap, collMap);
                    });
                scope.Complete();
            }

            if (canUsePureSql)
            {
                var pageItems = await MapOrderedSummariesAsync(
                    pageRootIds, pageRoots, translationsByRoot, collectionNamesById, pricingCtx, allowedWarehouseIds, ct);
                return new CatalogProductPageDto(pageItems, total, page, pageSize);
            }
        }

        // Lightweight candidate path (price/date/bestselling sort, price filter, localized name sort, or InStockOnly with explode-component bundles):
        // project ONLY minimal scalar columns (no heavy includes/descriptions/JSON, no SQLite Min/Max in EF projections),
        // filter & sort lightweight candidates in memory, then hydrate ONLY the pageSize winning roots.
        List<LightweightVariantRow> variantRows;
        Dictionary<Guid, string> localizedNamesByRoot = [];
        Dictionary<Guid, List<Guid>> bundleWarehousesByRoot = [];
        Dictionary<Guid, List<Guid>> bundleWarehousesByVariant = [];
        Dictionary<Guid, int> featuredOrderByRoot = [];
        Dictionary<Guid, int> salesQtyByRoot = [];
        Dictionary<Guid, SearchProductMetricsHelper.RatingSummary> ratingsByRoot = [];
        var requiresBundleStockEvaluation = false;
        var isBestSellingSort = normalizedSort == SearchSortOptions.BestSelling;
        var activeStoreId = storeContext?.CurrentStoreId is { } activeSid && activeSid != Guid.Empty ? activeSid : (Guid?)null;

        using (var candidateScope = efCoreScopeProvider.CreateScope())
        {
            (variantRows, localizedNamesByRoot, requiresBundleStockEvaluation, bundleWarehousesByRoot, bundleWarehousesByVariant, featuredOrderByRoot, salesQtyByRoot, ratingsByRoot) =
                await candidateScope.ExecuteWithContextAsync(async db =>
                {
                    var query = BuildCatalogRootsQuery(db, parameters, allowedProductIds, nowUtc);
                    var hasExplodeBundles = false;

                    if (parameters.InStockOnly == true)
                    {
                        hasExplodeBundles = productBundleService != null &&
                            await query.AnyAsync(pr => pr.Products.Any(p =>
                                p.IsBundle && p.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents), ct);
                        if (!hasExplodeBundles)
                        {
                            query = ApplySqlInStockFilter(query, allowedWarehouseList);
                        }
                    }

                    var canSell = SellableStockRule.CanSell(allowedWarehouseList, countsBackorders: true);
                    var rows = await query
                        .SelectMany(pr => pr.Products, (pr, p) => new LightweightVariantRow
                        {
                            RootId = pr.Id,
                            RootName = pr.RootName,
                            TaxGroupId = pr.TaxGroupId,
                            IsDigitalProduct = pr.IsDigitalProduct,
                            VariantId = p.Id,
                            VariantName = p.Name,
                            IsDefault = p.Default,
                            Price = p.Price,
                            OnSale = p.OnSale,
                            PreviousPrice = p.PreviousPrice,
                            SaleStartUtc = p.SaleStartUtc,
                            SaleEndUtc = p.SaleEndUtc,
                            DateCreated = p.DateCreated,
                            AvailableForPurchase = p.AvailableForPurchase,
                            CanPurchase = p.CanPurchase,
                            IsBundle = p.IsBundle,
                            BundleFulfilmentMode = p.BundleFulfilmentMode,
                            HasRegularStock = p.ProductWarehouses.AsQueryable().Any(canSell)
                        })
                        .ToListAsync(ct);

                    if (rows.Count == 0)
                    {
                        return (rows, new Dictionary<Guid, string>(), false,
                            new Dictionary<Guid, List<Guid>>(), new Dictionary<Guid, List<Guid>>(),
                            new Dictionary<Guid, int>(), new Dictionary<Guid, int>(),
                            new Dictionary<Guid, SearchProductMetricsHelper.RatingSummary>());
                    }

                    var locNames = new Dictionary<Guid, string>();
                    if (!string.IsNullOrWhiteSpace(normalizedCulture))
                    {
                        var matchingRootIdsQuery = query.Select(pr => pr.Id);
                        var neutral = neutralCulture!;
                        var neutralPrefix = neutral + "-";
                        var trRows = await db.ProductRootTranslations
                            .AsNoTracking()
                            .Where(t => matchingRootIdsQuery.Contains(t.ProductRootId) &&
                                        t.RootName != null &&
                                        (t.Culture == normalizedCulture ||
                                         t.Culture == neutral ||
                                         t.Culture.StartsWith(neutralPrefix)))
                            .Select(t => new { t.ProductRootId, t.Culture, t.RootName })
                            .ToListAsync(ct);

                        foreach (var group in trRows.GroupBy(t => t.ProductRootId))
                        {
                            var chosen = group.FirstOrDefault(t =>
                                    string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                                ?? group.First();
                            if (!string.IsNullOrWhiteSpace(chosen.RootName))
                            {
                                locNames[group.Key] = chosen.RootName;
                            }
                        }
                    }

                    var candidateRootIdsForMetrics = rows.Select(r => r.RootId).Distinct().ToList();
                    var featuredMap = (isFeaturedSort || isFeaturedGlobalSort)
                        ? await SearchProductMetricsHelper.LoadFeaturedSortOrderByRootAsync(
                            db, candidateRootIdsForMetrics, parameters.CollectionId, ct)
                        : new Dictionary<Guid, int>();

                    var salesMap = isBestSellingSort
                        ? await SearchProductMetricsHelper.LoadSalesQuantityByRootAsync(
                            db, candidateRootIdsForMetrics, activeStoreId, ct)
                        : new Dictionary<Guid, int>();

                    var ratingsMap = isRatingSort
                        ? await SearchProductMetricsHelper.LoadApprovedRatingsByRootAsync(
                            db, candidateRootIdsForMetrics, activeStoreId, ct)
                        : new Dictionary<Guid, SearchProductMetricsHelper.RatingSummary>();

                    var rootWhMap = new Dictionary<Guid, List<Guid>>();
                    var varWhMap = new Dictionary<Guid, List<Guid>>();
                    if (hasExplodeBundles)
                    {
                        var explodeVariantIds = rows
                            .Where(r => r.IsBundle && r.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                            .Select(r => r.VariantId)
                            .Distinct()
                            .ToList();
                        var explodeRootIds = rows
                            .Where(r => r.IsBundle && r.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents)
                            .Select(r => r.RootId)
                            .Distinct()
                            .ToList();

                        if (explodeRootIds.Count > 0)
                        {
                            var rootWhRows = await db.ProductRootWarehouses
                                .AsNoTracking()
                                .Where(prw => explodeRootIds.Contains(prw.ProductRootId))
                                .Select(prw => new { prw.ProductRootId, prw.WarehouseId })
                                .ToListAsync(ct);
                            foreach (var grp in rootWhRows.GroupBy(x => x.ProductRootId))
                            {
                                rootWhMap[grp.Key] = grp.Select(x => x.WarehouseId).Distinct().ToList();
                            }

                            var varWhRows = await db.ProductWarehouses
                                .AsNoTracking()
                                .Where(pw => explodeVariantIds.Contains(pw.ProductId))
                                .Select(pw => new { pw.ProductId, pw.WarehouseId })
                                .ToListAsync(ct);
                            foreach (var grp in varWhRows.GroupBy(x => x.ProductId))
                            {
                                varWhMap[grp.Key] = grp.Select(x => x.WarehouseId).Distinct().ToList();
                            }
                        }
                    }

                    return (rows, locNames, hasExplodeBundles, rootWhMap, varWhMap, featuredMap, salesMap, ratingsMap);
                });
            candidateScope.Complete();
        }

        if (variantRows.Count == 0)
        {
            return new CatalogProductPageDto([], 0, page, pageSize);
        }

        var variantsByRoot = new Dictionary<Guid, List<LightweightVariantRow>>();
        foreach (var row in variantRows)
        {
            if (!variantsByRoot.TryGetValue(row.RootId, out var list))
            {
                list = [];
                variantsByRoot[row.RootId] = list;
            }
            list.Add(row);
        }

        var candidates = new List<CatalogSortCandidate>(variantsByRoot.Count);
        foreach (var (rootId, variants) in variantsByRoot)
        {
            var first = variants[0];

            if (requiresBundleStockEvaluation && parameters.InStockOnly == true)
            {
                var inStock = first.IsDigitalProduct;
                if (!inStock)
                {
                    foreach (var v in variants)
                    {
                        if (!v.AvailableForPurchase || !v.CanPurchase)
                        {
                            continue;
                        }

                        if (v.IsBundle &&
                            v.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
                            productBundleService != null)
                        {
                            var bundleWarehouseIds = bundleWarehousesByRoot.GetValueOrDefault(rootId)
                                ?? bundleWarehousesByVariant.GetValueOrDefault(v.VariantId)
                                ?? [];
                            foreach (var whId in bundleWarehouseIds.Where(id => allowedWarehouseIds == null || allowedWarehouseIds.Contains(id)))
                            {
                                var avail = await productBundleService.CalculateBundleAvailableStockAsync(v.VariantId, whId, ct);
                                if (avail > 0)
                                {
                                    inStock = true;
                                    break;
                                }
                            }

                            if (inStock)
                            {
                                break;
                            }
                        }
                        else if (v.HasRegularStock)
                        {
                            inStock = true;
                            break;
                        }
                    }
                }

                if (!inStock)
                {
                    continue;
                }
            }

            decimal minPrice = 0m;
            if (isPriceSort || hasPriceFilter)
            {
                minPrice = decimal.MaxValue;
                var maxPrice = decimal.MinValue;
                var saleNowUtc = DateTime.UtcNow;
                foreach (var v in variants)
                {
                    var sale = ProductSalePricingExtensions.GetEffectiveSalePricing(v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc, saleNowUtc);
                    var (resolvedPrice, _, _, _, _) = await ResolveUnitPriceAsync(v.VariantId, first.TaxGroupId, sale.EffectivePrice, sale.CompareAtPrice, pricingCtx, ct);
                    if (resolvedPrice < minPrice) minPrice = resolvedPrice;
                    if (resolvedPrice > maxPrice) maxPrice = resolvedPrice;
                }

                if (parameters.MinPrice.HasValue && maxPrice < parameters.MinPrice.Value)
                {
                    continue;
                }
                if (parameters.MaxPrice.HasValue && minPrice > parameters.MaxPrice.Value)
                {
                    continue;
                }
            }

            var defaultVariant = variants.FirstOrDefault(v => v.IsDefault) ?? first;
            var displayName = localizedNamesByRoot.TryGetValue(rootId, out var localizedName) && !string.IsNullOrWhiteSpace(localizedName)
                ? localizedName
                : (first.RootName ?? defaultVariant.VariantName ?? string.Empty);

            var createdAt = variants.Min(v => v.DateCreated);
            var featuredSort = featuredOrderByRoot.GetValueOrDefault(rootId, int.MaxValue);
            var salesQty = salesQtyByRoot.GetValueOrDefault(rootId, 0);
            var hasRating = ratingsByRoot.TryGetValue(rootId, out var ratingSummary);

            candidates.Add(new CatalogSortCandidate(
                rootId,
                displayName,
                minPrice,
                featuredSort,
                createdAt,
                salesQty,
                hasRating ? ratingSummary.AverageRating : 0d,
                hasRating ? ratingSummary.ReviewCount : 0));
        }

        var orderedCandidates = normalizedSort switch
        {
            SearchSortOptions.Featured => candidates
                .OrderBy(c => c.FeaturedSortOrder)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.BestSelling => candidates
                .OrderByDescending(c => c.SalesQuantity)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.Rating => candidates
                .OrderByDescending(c => c.AverageRating)
                .ThenByDescending(c => c.ReviewCount)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.Newest => candidates
                .OrderByDescending(c => c.DateCreated)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.Oldest => candidates
                .OrderBy(c => c.DateCreated)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.PriceAsc => candidates
                .OrderBy(c => c.MinPrice)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.PriceDesc => candidates
                .OrderByDescending(c => c.MinPrice)
                .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            SearchSortOptions.NameDesc => candidates
                .OrderByDescending(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList(),
            _ => candidates
                .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RootId)
                .ToList()
        };

        var totalCandidates = orderedCandidates.Count;
        var skip = (page - 1) * pageSize;
        if (skip >= totalCandidates)
        {
            return new CatalogProductPageDto([], totalCandidates, page, pageSize);
        }

        var winningIds = orderedCandidates
            .GetRange(skip, Math.Min(pageSize, totalCandidates - skip))
            .Select(c => c.RootId)
            .ToList();

        List<ProductRoot> winningRoots;
        Dictionary<Guid, ProductRootTranslation> winningTranslations;
        Dictionary<Guid, string> winningCollections;
        using (var hydrateScope = efCoreScopeProvider.CreateScope())
        {
            (winningRoots, winningTranslations, winningCollections) =
                await hydrateScope.ExecuteWithContextAsync(db =>
                    HydrateCatalogRootsAsync(db, winningIds, normalizedCulture, neutralCulture, ct));
            hydrateScope.Complete();
        }

        var winningItems = await MapOrderedSummariesAsync(
            winningIds, winningRoots, winningTranslations, winningCollections, pricingCtx, allowedWarehouseIds, ct);
        return new CatalogProductPageDto(winningItems, totalCandidates, page, pageSize);
    }

    private static IQueryable<ProductRoot> BuildCatalogRootsQuery(
        MerchelloDbContext db,
        CatalogQueryParameters parameters,
        HashSet<Guid>? allowedProductIds,
        DateTime nowUtc)
    {
        IQueryable<ProductRoot> query = db.RootProducts
            .AsNoTracking()
            .Where(pr => pr.Status == ProductStatus.Active &&
                         (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                         (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc) &&
                         pr.Products.Any());

        if (allowedProductIds != null)
        {
            var allowedList = allowedProductIds.ToList();
            query = query.Where(pr => allowedList.Contains(pr.Id));
        }

        if (parameters.ProductTypeId.HasValue)
        {
            var typeId = parameters.ProductTypeId.Value;
            query = query.Where(pr => pr.ProductTypeId == typeId);
        }
        else if (!string.IsNullOrWhiteSpace(parameters.ProductTypeAlias))
        {
            var aliasLower = parameters.ProductTypeAlias.Trim().ToLower();
            query = query.Where(pr => pr.ProductType != null &&
                                      pr.ProductType.Alias != null &&
                                      pr.ProductType.Alias.ToLower() == aliasLower);
        }

        if (parameters.CollectionId.HasValue)
        {
            var collId = parameters.CollectionId.Value;
            query = query.Where(pr => pr.Collections.Any(c => c.Id == collId));
        }

        if (parameters.FilterIds is { Count: > 0 } filterIds)
        {
            query = query.Where(pr => pr.Products.Any(p => p.Filters.Any(f => filterIds.Contains(f.Id))));
        }

        if (!string.IsNullOrWhiteSpace(parameters.Query))
        {
            var searchLower = parameters.Query.Trim().ToLower();
            query = query.Where(pr =>
                (pr.RootName != null && pr.RootName.ToLower().Contains(searchLower)) ||
                (pr.Description != null && pr.Description.ToLower().Contains(searchLower)) ||
                pr.Products.Any(p => p.Sku != null && p.Sku.ToLower().Contains(searchLower)));
        }

        return query;
    }

    private static IQueryable<ProductRoot> ApplySqlInStockFilter(
        IQueryable<ProductRoot> query,
        List<Guid>? allowedWarehouseList)
    {
        var canSell = SellableStockRule.CanSell(allowedWarehouseList, countsBackorders: true);
        return query.Where(pr =>
            pr.IsDigitalProduct ||
            pr.Products.Any(p =>
                p.AvailableForPurchase && p.CanPurchase &&
                p.ProductWarehouses.AsQueryable().Any(canSell)));
    }

    private static async Task<(
        List<ProductRoot> Roots,
        Dictionary<Guid, ProductRootTranslation> TranslationsByRoot,
        Dictionary<Guid, string> CollectionNamesById)> HydrateCatalogRootsAsync(
        MerchelloDbContext db,
        List<Guid> rootIds,
        string? normalizedCulture,
        string? neutralCulture,
        CancellationToken ct)
    {
        if (rootIds.Count == 0)
        {
            return ([], [], []);
        }

        var foundRoots = await db.RootProducts
            .AsNoTracking()
            .Where(pr => rootIds.Contains(pr.Id))
            .Include(pr => pr.ProductType)
            .Include(pr => pr.Collections)
            .Include(pr => pr.ProductRootTags)
                .ThenInclude(prt => prt.ProductTag)
            .Include(pr => pr.ProductRootWarehouses)
            .Include(pr => pr.Products)
                .ThenInclude(p => p.ProductWarehouses)
            .AsSplitQuery()
            .ToListAsync(ct);

        var trMap = new Dictionary<Guid, ProductRootTranslation>();
        var collMap = new Dictionary<Guid, string>();
        if (!string.IsNullOrWhiteSpace(normalizedCulture) && foundRoots.Count > 0)
        {
            var neutral = neutralCulture!;
            var neutralPrefix = neutral + "-";
            var trRows = await db.ProductRootTranslations
                .AsNoTracking()
                .Where(t => rootIds.Contains(t.ProductRootId) &&
                            (t.Culture == normalizedCulture ||
                             t.Culture == neutral ||
                             t.Culture.StartsWith(neutralPrefix)))
                .ToListAsync(ct);

            foreach (var group in trRows.GroupBy(t => t.ProductRootId))
            {
                trMap[group.Key] = group.FirstOrDefault(t =>
                        string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                    ?? group.First();
            }

            var collIds = foundRoots.SelectMany(r => r.Collections).Select(c => c.Id).Distinct().ToList();
            if (collIds.Count > 0)
            {
                var collTrRows = await db.ProductCollectionTranslations
                    .AsNoTracking()
                    .Where(t => collIds.Contains(t.ProductCollectionId) &&
                                (t.Culture == normalizedCulture ||
                                 t.Culture == neutral ||
                                 t.Culture.StartsWith(neutralPrefix)))
                    .ToListAsync(ct);

                foreach (var group in collTrRows.GroupBy(t => t.ProductCollectionId))
                {
                    var chosen = group.FirstOrDefault(t =>
                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                        ?? group.First();
                    if (!string.IsNullOrWhiteSpace(chosen.Name))
                    {
                        collMap[group.Key] = chosen.Name;
                    }
                }
            }
        }

        return (foundRoots, trMap, collMap);
    }

    private async Task<List<CatalogProductSummaryDto>> MapOrderedSummariesAsync(
        List<Guid> orderedRootIds,
        List<ProductRoot> roots,
        Dictionary<Guid, ProductRootTranslation> translationsByRoot,
        Dictionary<Guid, string> collectionNamesById,
        PricingContext pricingCtx,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct)
    {
        if (orderedRootIds.Count == 0 || roots.Count == 0)
        {
            return [];
        }

        var rootsById = roots.ToDictionary(r => r.Id);
        var sellingPlansByRoot = sellingPlanService != null
            ? await sellingPlanService.GetActiveGroupsForProductRootsBatchAsync(orderedRootIds, ct)
            : [];
        var items = new List<CatalogProductSummaryDto>(orderedRootIds.Count);
        foreach (var rootId in orderedRootIds)
        {
            if (!rootsById.TryGetValue(rootId, out var root) || root.Products.Count == 0)
            {
                continue;
            }

            translationsByRoot.TryGetValue(root.Id, out var rootTr);
            sellingPlansByRoot.TryGetValue(root.Id, out var activeSellingPlanGroups);
            items.Add(await MapSummaryAsync(root, rootTr, collectionNamesById, pricingCtx, allowedWarehouseIds, ct, activeSellingPlanGroups));
        }

        return items;
    }

    public async Task<CatalogProductDetailDto?> GetProductAsync(
        string slugOrId,
        string? culture = null,
        string? currencyCode = null,
        string? countryCode = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(slugOrId))
        {
            return null;
        }

        var key = slugOrId.Trim().Trim('/');
        Guid? resolvedRootId = null;

        if (Guid.TryParse(key, out var parsedId))
        {
            resolvedRootId = parsedId;
        }
        else if (catalogLocalizationService != null && !string.IsNullOrWhiteSpace(culture))
        {
            resolvedRootId = await catalogLocalizationService.ResolveProductRootIdByLocalizedUrlAsync(culture, key, ct);
        }

        ProductRoot? root;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            root = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.RootProducts
                    .AsNoTracking()
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootTags)
                        .ThenInclude(prt => prt.ProductTag)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery();

                if (resolvedRootId.HasValue)
                {
                    var byId = await query.FirstOrDefaultAsync(pr => pr.Id == resolvedRootId.Value, ct);
                    if (byId != null)
                    {
                        return byId;
                    }

                    // Allow looking up by variant ID as well
                    var byVariant = await query.FirstOrDefaultAsync(pr => pr.Products.Any(p => p.Id == resolvedRootId.Value), ct);
                    if (byVariant != null)
                    {
                        return byVariant;
                    }
                }

                var lowerKey = key.ToLower();
                return await query.FirstOrDefaultAsync(pr =>
                    pr.RootUrl != null && pr.RootUrl.ToLower() == lowerKey, ct);
            });
            scope.Complete();
        }

        if (root == null || !root.IsCurrentlyPublished())
        {
            return null;
        }

        var allowedProductIds = await ResolveAllowedProductIdsAsync(ct);
        if (allowedProductIds != null && !allowedProductIds.Contains(root.Id))
        {
            return null;
        }

        var allowedWarehouseIds = await ResolveAllowedWarehouseIdsAsync(ct);
        var pricingCtx = await ResolvePricingContextAsync(currencyCode, countryCode, ct);

        ProductRootTranslationDto? translation = null;
        IReadOnlyList<ProductAlternateUrl> alternateUrls = [];
        var translatedCollectionNames = new Dictionary<Guid, string>();
        if (catalogLocalizationService != null)
        {
            if (!string.IsNullOrWhiteSpace(culture))
            {
                translation = await catalogLocalizationService.GetProductRootTranslationAsync(root.Id, culture, ct);
                if (root.Collections.Count > 0)
                {
                    var collectionTranslations = await catalogLocalizationService.GetCollectionTranslationsAsync(
                        root.Collections.Select(c => c.Id),
                        culture,
                        ct);
                    foreach (var (collId, collTr) in collectionTranslations)
                    {
                        if (!string.IsNullOrWhiteSpace(collTr.Name))
                        {
                            translatedCollectionNames[collId] = collTr.Name;
                        }
                    }
                }
            }
            alternateUrls = await catalogLocalizationService.GetAlternateUrlsForProductRootAsync(root.Id, root.RootUrl, ct);
        }

        var optionNameMap = (translation?.OptionTranslations ?? [])
            .Where(o => !string.IsNullOrWhiteSpace(o.Name))
            .GroupBy(o => o.ProductOptionId)
            .ToDictionary(g => g.Key, g => g.First().Name!);
        var optionValueMap = (translation?.OptionValueTranslations ?? [])
            .GroupBy(v => v.ProductOptionValueId)
            .ToDictionary(g => g.Key, g => g.First());

        var orderedVariants = root.Products.OrderByDescending(v => v.Default).ThenBy(v => v.Name).ToList();

        // Batch-resolve unit prices + quantity-break tiers across all variants in one pass (eliminates per-variant N+1)
        Dictionary<Guid, ResolvedProductPriceWithTiers>? batchPricing = null;
        if (priceResolutionService != null && orderedVariants.Count > 0)
        {
            var nowUtc = DateTime.UtcNow;
            var priceRequests = orderedVariants
                .Select(v =>
                {
                    var sale = v.GetEffectiveSalePricing(nowUtc);
                    return new PriceResolutionRequest
                    {
                        ProductId = v.Id,
                        BasePriceInStoreCurrency = sale.EffectivePrice,
                        CompareAtPriceInStoreCurrency = sale.CompareAtPrice,
                        StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
                        TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
                        Quantity = 1,
                        CountryCode = pricingCtx.CountryCode,
                        CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
                        MemberGroupKeys = pricingCtx.MemberGroupKeys,
                        MemberGroupNames = pricingCtx.MemberGroupNames,
                        StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
                    };
                })
                .ToList();
            batchPricing = await priceResolutionService.ResolveProductPricesWithTiersBatchAsync(priceRequests, ct);
        }

        // Batch-load bundle configurations for all bundle variants in one DB query
        Dictionary<Guid, ProductBundleConfigDto> bundleConfigsByVariant = [];
        if (productBundleService != null)
        {
            var bundleVariantIds = orderedVariants.Where(v => v.IsBundle).Select(v => v.Id).ToList();
            if (bundleVariantIds.Count > 0)
            {
                bundleConfigsByVariant = await productBundleService.GetBundleConfigsAsync(bundleVariantIds, ct: ct);
            }
        }

        // Batch-load active selling plan groups for this product root
        ProductSellingPlansDto? productSellingPlans = sellingPlanService != null
            ? await sellingPlanService.GetForProductRootAsync(root.Id, activeOnly: true, ct)
            : null;
        var activeSellingPlanGroups = productSellingPlans?.AssignedGroups ?? [];
        var activeSellingPlans = activeSellingPlanGroups
            .SelectMany(g => g.SellingPlans)
            .ToList();
        var subscriptionProviders = renewalQuoteService != null && activeSellingPlans.Count > 0
            ? await renewalQuoteService.GetSubscriptionProvidersAsync(ct)
            : [];
        var fxRateCacheByCurrency = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);

        var variants = new List<CatalogProductVariantDto>();
        var variantIncludesTax = new List<bool>();
        string? detailCurrencyCode = null;
        foreach (var variant in orderedVariants)
        {
            var preResolved = batchPricing != null && batchPricing.TryGetValue(variant.Id, out var batchEntry)
                ? batchEntry
                : null;
            var resolved = preResolved != null
                ? await ResolveUnitPriceFromResolvedAsync(preResolved.UnitPrice, root.TaxGroupId, pricingCtx, ct)
                : await ResolveUnitPriceAsync(variant, root.TaxGroupId, pricingCtx, ct);
            variantIncludesTax.Add(resolved.IncludesTax);
            detailCurrencyCode ??= resolved.CurrencyCode;
            var variantCurrency = ResolveCurrencyMetadata(resolved.CurrencyCode, pricingCtx);
            var (inStock, availableStock, allowBackorder, isBackorderAvailable) = await ComputeVariantStockAsync(root, variant, allowedWarehouseIds, productBundleService, ct);
            var priceTiers = preResolved != null
                ? await MapResolvedPriceTiersAsync(preResolved.PriceTiers, root.TaxGroupId, resolved.Price, resolved.CurrencyCode, pricingCtx, ct)
                : await ResolvePriceTiersAsync(variant, root.TaxGroupId, resolved.Price, resolved.CurrencyCode, pricingCtx, ct);

            List<CatalogVariantSellingPlanPriceDto> variantSellingPlanPrices = [];
            if (activeSellingPlans.Count > 0)
            {
                if (!fxRateCacheByCurrency.TryGetValue(variantCurrency.Code, out var variantFxRate))
                {
                    if (string.Equals(variantCurrency.Code, pricingCtx.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
                    {
                        variantFxRate = 1m;
                    }
                    else if (exchangeRateCache != null)
                    {
                        var rate = await exchangeRateCache.GetRateAsync(pricingCtx.StoreCurrencyCode, variantCurrency.Code, ct);
                        variantFxRate = rate is > 0m ? rate.Value : null;
                        if (!variantFxRate.HasValue)
                        {
                            logger?.LogWarning(
                                "Exchange rate unavailable from {StoreCurrency} to {TargetCurrency} while pricing selling plans for product {ProductId}; fixed-currency selling plans will be omitted rather than falling back to 1:1.",
                                pricingCtx.StoreCurrencyCode,
                                variantCurrency.Code,
                                variant.Id);
                        }
                    }
                    else
                    {
                        variantFxRate = null;
                    }

                    fxRateCacheByCurrency[variantCurrency.Code] = variantFxRate;
                }

                var destTaxRate = !pricingCtx.BaseStorePricesIncludeTax && resolved.IncludesTax
                    ? await GetApplicableTaxRateAsync(root.TaxGroupId, pricingCtx, ct)
                    : 0m;
                var homeTaxRate = pricingCtx.BaseStorePricesIncludeTax && !resolved.IncludesTax
                    ? await GetHomeTaxRateAsync(root.TaxGroupId, pricingCtx, ct)
                    : 0m;

                var effectiveSellingPlanExchangeRate = variantFxRate.HasValue
                    ? SellingPlanPricingHelper.ComputeTaxAdjustedExchangeRate(
                        variantFxRate.Value,
                        storePricesIncludeTax: pricingCtx.BaseStorePricesIncludeTax,
                        targetPricesIncludeTax: resolved.IncludesTax,
                        destinationTaxRate: destTaxRate,
                        homeTaxRate: homeTaxRate)
                    : 0m;
                if (resolved.IncludesTax &&
                    pricingCtx.BaseStorePricesIncludeTax &&
                    await GetReplacedHomeTaxRateAsync(root.TaxGroupId, pricingCtx, ct) is { } replacedHomeTaxRate)
                {
                    var planTaxRate = await GetApplicableTaxRateAsync(root.TaxGroupId, pricingCtx, ct);
                    effectiveSellingPlanExchangeRate *= (1m + (planTaxRate / 100m)) / (1m + (replacedHomeTaxRate / 100m));
                }

                foreach (var plan in activeSellingPlans)
                {
                    var requiresStoreCurrencyFx =
                        plan.PricingAdjustmentType is SellingPlanDiscountType.FixedAmount or SellingPlanDiscountType.FixedPrice;
                    if (requiresStoreCurrencyFx && !variantFxRate.HasValue)
                    {
                        // Do not fabricate a 1:1 foreign-currency conversion for fixed store-currency adjustments.
                        continue;
                    }

                    var (upfront, recurring, savingsPct) = SellingPlanPricingHelper.ComputePrices(
                        resolved.Price,
                        plan.PricingAdjustmentType,
                        plan.PricingAdjustmentValue,
                        plan.TrialDays,
                        plan.IsZeroUpfrontTrial,
                        variantCurrency.Code,
                        currencyService,
                        requiresStoreCurrencyFx ? effectiveSellingPlanExchangeRate : 1m);
                    variantSellingPlanPrices.Add(new CatalogVariantSellingPlanPriceDto
                    {
                        SellingPlanId = plan.Id,
                        UpfrontUnitPrice = upfront,
                        FormattedUpfrontUnitPrice = currencyService.FormatWithSymbol(upfront, variantCurrency.Symbol, variantCurrency.DecimalPlaces),
                        RecurringUnitPrice = recurring,
                        FormattedRecurringUnitPrice = currencyService.FormatWithSymbol(recurring, variantCurrency.Symbol, variantCurrency.DecimalPlaces),
                        SavingsPercentage = savingsPct,
                        IsZeroUpfrontTrial = plan.IsZeroUpfrontTrial && plan.TrialDays is > 0
                    });
                }
            }

            List<CatalogBundleComponentDto> bundleComponents = [];
            if (variant.IsBundle &&
                bundleConfigsByVariant.TryGetValue(variant.Id, out var bundleConfig) &&
                bundleConfig.Components is { Count: > 0 })
            {
                bundleComponents = bundleConfig.Components
                    .OrderBy(c => c.SortOrder)
                    .ThenBy(c => c.ComponentName, StringComparer.OrdinalIgnoreCase)
                    .Select(c => new CatalogBundleComponentDto
                    {
                        ComponentProductId = c.ComponentProductId,
                        Name = !string.IsNullOrWhiteSpace(c.ComponentName) ? c.ComponentName : (c.ComponentProductRootName ?? string.Empty),
                        ProductRootName = c.ComponentProductRootName,
                        Sku = c.ComponentSku,
                        ProductUrl = c.ComponentProductUrl,
                        ImageUrl = c.ComponentImageUrl,
                        AvailableForPurchase = c.ComponentAvailableForPurchase,
                        InStock = c.ComponentInStock,
                        Quantity = c.Quantity,
                        IsOptional = c.IsOptional,
                        SortOrder = c.SortOrder
                    })
                    .ToList();
            }

            variants.Add(new CatalogProductVariantDto
            {
                Id = variant.Id,
                Name = variant.Name ?? root.RootName ?? string.Empty,
                Sku = variant.Sku,
                Url = variant.Url,
                IsDefault = variant.Default,
                Price = resolved.Price,
                FormattedPrice = currencyService.FormatWithSymbol(resolved.Price, variantCurrency.Symbol, variantCurrency.DecimalPlaces),
                CompareAtPrice = resolved.CompareAtPrice,
                FormattedCompareAtPrice = resolved.CompareAtPrice.HasValue
                    ? currencyService.FormatWithSymbol(resolved.CompareAtPrice.Value, variantCurrency.Symbol, variantCurrency.DecimalPlaces)
                    : null,
                OnSale = (resolved.CompareAtPrice.HasValue && resolved.CompareAtPrice.Value > resolved.Price) ||
                         (!resolved.HasPriceListOverride && variant.GetEffectiveSalePricing().IsOnSale),
                AvailableForPurchase = variant.AvailableForPurchase && variant.CanPurchase,
                InStock = inStock,
                AvailableStock = pricingCtx.ShowStockLevels ? availableStock : null,
                AllowBackorder = allowBackorder,
                IsBackorderAvailable = isBackorderAvailable,
                IsPreOrder = variant.IsPreOrder,
                ExpectedReleaseDateUtc = variant.ExpectedReleaseDateUtc,
                IsBundle = variant.IsBundle,
                Images = variant.Images.ToList(),
                VariantOptionsKey = variant.VariantOptionsKey,
                PriceTiers = priceTiers,
                BundleComponents = bundleComponents,
                SellingPlanPrices = variantSellingPlanPrices
            });
        }

        var detailCurrency = ResolveCurrencyMetadata(detailCurrencyCode ?? pricingCtx.FallbackCurrencyCode, pricingCtx);
        var detailPricesIncludeTax = variantIncludesTax.Count > 0
            ? variantIncludesTax.All(x => x)
            : pricingCtx.StorePricesIncludeTax;

        decimal? optionFxRate;
        if (string.Equals(detailCurrency.Code, pricingCtx.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            optionFxRate = 1m;
        }
        else if (fxRateCacheByCurrency.TryGetValue(detailCurrency.Code, out var cachedOptionFxRate))
        {
            optionFxRate = cachedOptionFxRate;
        }
        else if (exchangeRateCache != null)
        {
            var rate = await exchangeRateCache.GetRateAsync(pricingCtx.StoreCurrencyCode, detailCurrency.Code, ct);
            optionFxRate = rate is > 0m ? rate.Value : null;
        }
        else
        {
            optionFxRate = null;
        }

        if (!optionFxRate.HasValue &&
            root.ProductOptions.Any(o => o.ProductOptionValues.Any(v => v.PriceAdjustment != 0m)))
        {
            logger?.LogWarning(
                "Exchange rate unavailable from {StoreCurrency} to {TargetCurrency} while converting option price adjustments for product root {ProductRootId}; avoiding 1:1 foreign-currency fallback.",
                pricingCtx.StoreCurrencyCode,
                detailCurrency.Code,
                root.Id);
        }

        var optionTaxRate = await GetApplicableTaxRateAsync(root.TaxGroupId, pricingCtx, ct);
        var optionHomeTaxRate = await GetReplacedHomeTaxRateAsync(root.TaxGroupId, pricingCtx, ct);

        return new CatalogProductDetailDto
        {
            Id = root.Id,
            Name = !string.IsNullOrWhiteSpace(translation?.RootName) ? translation.RootName : (root.RootName ?? string.Empty),
            Description = !string.IsNullOrWhiteSpace(translation?.Description) ? translation.Description : root.Description,
            RootUrl = !string.IsNullOrWhiteSpace(translation?.RootUrl) ? translation.RootUrl : root.RootUrl,
            Culture = culture,
            PageTitle = !string.IsNullOrWhiteSpace(translation?.PageTitle) ? translation.PageTitle : root.PageTitle,
            MetaDescription = !string.IsNullOrWhiteSpace(translation?.MetaDescription) ? translation.MetaDescription : root.MetaDescription,
            CanonicalUrl = root.CanonicalUrl,
            OpenGraphImage = root.OpenGraphImage,
            NoIndex = root.NoIndex,
            IsDigitalProduct = root.IsDigitalProduct,
            IsSubscriptionProduct = root.IsSubscriptionProduct || (productSellingPlans?.RequiresSellingPlan ?? false),
            SubscriptionBillingInterval = root.SubscriptionBillingInterval,
            SubscriptionBillingIntervalCount = root.SubscriptionBillingIntervalCount,
            SubscriptionTrialDays = root.SubscriptionTrialDays,
            AllowOneTimePurchase = productSellingPlans?.AllowOneTimePurchase ?? true,
            RequiresSellingPlan = productSellingPlans?.RequiresSellingPlan ?? false,
            SellingPlanGroups = activeSellingPlanGroups.Select(g => new CatalogSellingPlanGroupDto
            {
                Id = g.Id,
                Name = g.Name,
                Description = g.Description,
                AllowOneTimePurchase = g.AllowOneTimePurchase,
                SortOrder = g.SortOrder,
                SellingPlans = g.SellingPlans.Select(p => new CatalogSellingPlanDto
                {
                    Id = p.Id,
                    Name = p.Name,
                    Description = p.Description,
                    BillingInterval = p.BillingInterval,
                    BillingIntervalCount = p.BillingIntervalCount,
                    PricingAdjustmentType = p.PricingAdjustmentType,
                    PricingAdjustmentValue = p.PricingAdjustmentValue,
                    TrialDays = p.TrialDays,
                    IsZeroUpfrontTrial = p.IsZeroUpfrontTrial && p.TrialDays is > 0,
                    RenewalShipping = root.GetRenewalShippingMode(p.FreeRenewalShipping, p.StripePriceId, p.PayPalPlanId, subscriptionProviders)?.ToString(),
                    SortOrder = p.SortOrder
                }).ToList()
            }).ToList(),
            CurrencyCode = detailCurrency.Code,
            CurrencySymbol = detailCurrency.Symbol,
            PricesIncludeTax = detailPricesIncludeTax,
            ProductTypeName = root.ProductType?.Name,
            ProductTypeAlias = root.ProductType?.Alias,
            Vendor = root.Vendor,
            Tags = root.ProductRootTags
                .Where(prt => prt.ProductTag != null)
                .Select(prt => prt.ProductTag.Name)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            RootImages = root.RootImages.ToList(),
            CollectionNames = root.Collections
                .Select(c => translatedCollectionNames.TryGetValue(c.Id, out var tName) ? tName : (c.Name ?? string.Empty))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList(),
            Options = root.ProductOptions.OrderBy(o => o.SortOrder).Select(o => new CatalogProductOptionDto
            {
                Id = o.Id,
                Name = optionNameMap.TryGetValue(o.Id, out var optName) ? optName : (o.Name ?? string.Empty),
                Alias = o.Alias,
                SortOrder = o.SortOrder,
                OptionTypeAlias = o.OptionTypeAlias,
                OptionUiAlias = o.OptionUiAlias,
                IsVariant = o.IsVariant,
                IsMultiSelect = o.IsMultiSelect,
                IsRequired = o.IsRequired,
                InputType = o.InputType,
                MaxLength = o.MaxLength,
                ValidationRegex = o.ValidationRegex,
                AllowedFileExtensions = o.AllowedFileExtensions,
                MaxFileSizeBytes = o.MaxFileSizeBytes,
                Values = o.ProductOptionValues.OrderBy(v => v.SortOrder).Select(v =>
                {
                    optionValueMap.TryGetValue(v.Id, out var valTr);
                    var isFxUnavailable = v.PriceAdjustment != 0m && !optionFxRate.HasValue;
                    var convertedAdjustment = isFxUnavailable
                        ? 0m
                        : ConvertOptionPriceAdjustment(
                            v.PriceAdjustment,
                            optionFxRate ?? 1m,
                            optionTaxRate,
                            optionHomeTaxRate,
                            pricingCtx.StorePricesIncludeTax,
                            pricingCtx.DisplayPricesIncTax,
                            detailCurrency.Code);
                    return new CatalogProductOptionValueDto
                    {
                        Id = v.Id,
                        Name = !string.IsNullOrWhiteSpace(valTr?.Name) ? valTr.Name : (v.Name ?? string.Empty),
                        FullName = !string.IsNullOrWhiteSpace(valTr?.FullName) ? valTr.FullName : v.FullName,
                        SortOrder = v.SortOrder,
                        HexValue = v.HexValue,
                        MediaKey = v.MediaKey,
                        PriceAdjustment = convertedAdjustment,
                        PriceAdjustmentCurrencyCode = isFxUnavailable ? pricingCtx.StoreCurrencyCode : detailCurrency.Code,
                        StoreCurrencyPriceAdjustment = v.PriceAdjustment != 0m ? v.PriceAdjustment : null,
                        IsPriceAdjustmentFxUnavailable = isFxUnavailable,
                        SkuSuffix = v.SkuSuffix
                    };
                }).ToList()
            }).ToList(),
            Variants = variants,
            PriceTiers = variants.FirstOrDefault(v => v.IsDefault)?.PriceTiers
                ?? variants.FirstOrDefault()?.PriceTiers
                ?? [],
            AlternateUrls = alternateUrls.ToList()
        };
    }

    public Task<List<CatalogCollectionDto>> GetCollectionsAsync(CancellationToken ct = default) =>
        GetCollectionsAsync(culture: null, ct);

    public async Task<List<CatalogCollectionDto>> GetCollectionsAsync(string? culture, CancellationToken ct = default)
    {
        var normalizedCulture = NormalizeValidCulture(culture);
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        if (cacheService != null)
        {
            var suffix = string.IsNullOrEmpty(normalizedCulture)
                ? "collections"
                : $"collections:{normalizedCulture.ToLowerInvariant()}";
            var cacheKey = storeId == Guid.Empty
                ? $"{Constants.CacheKeys.CatalogPrefix}{suffix}"
                : Caching.StoreCacheKeyHelper.BuildKey(storeId, "catalog", suffix);
            string[] tags = storeId == Guid.Empty
                ? [Constants.CacheTags.Catalog, Constants.CacheTags.Translations]
                : [Constants.CacheTags.Catalog, Constants.CacheTags.Translations, Caching.StoreCacheKeyHelper.BuildStoreTag(storeId)];
            return await cacheService.GetOrCreateAsync(
                cacheKey,
                token => LoadCollectionsAsync(normalizedCulture, token),
                CatalogCacheTtl,
                tags,
                ct) ?? [];
        }

        return await LoadCollectionsAsync(normalizedCulture, ct);
    }

    private async Task<List<CatalogCollectionDto>> LoadCollectionsAsync(string? normalizedCulture, CancellationToken ct)
    {
        var allowedProductIds = await ResolveAllowedProductIdsAsync(ct);
        var nowUtc = DateTime.UtcNow;
        var neutralCulture = normalizedCulture?.Split('-')[0];
        var neutralPrefix = neutralCulture != null ? neutralCulture + "-" : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var (rows, localizedNames) = await scope.ExecuteWithContextAsync(async db =>
        {
            var collectionRows = allowedProductIds is { Count: 0 }
                ? await db.ProductCollections
                    .AsNoTracking()
                    .Select(c => new
                    {
                        c.Id,
                        c.Name,
                        c.Slug,
                        c.Description,
                        c.ImageMediaKey,
                        c.PageTitle,
                        c.MetaDescription,
                        c.NoIndex,
                        c.DefaultSortOrder,
                        c.CollectionType,
                        ProductCount = 0
                    })
                    .ToListAsync(ct)
                : allowedProductIds != null
                    ? await db.ProductCollections
                        .AsNoTracking()
                        .Select(c => new
                        {
                            c.Id,
                            c.Name,
                            c.Slug,
                            c.Description,
                            c.ImageMediaKey,
                            c.PageTitle,
                            c.MetaDescription,
                            c.NoIndex,
                            c.DefaultSortOrder,
                            c.CollectionType,
                            ProductCount = c.Products.Count(pr =>
                                pr.Status == ProductStatus.Active &&
                                (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc) &&
                                pr.Products.Any() &&
                                allowedProductIds.Contains(pr.Id))
                        })
                        .ToListAsync(ct)
                    : await db.ProductCollections
                        .AsNoTracking()
                        .Select(c => new
                        {
                            c.Id,
                            c.Name,
                            c.Slug,
                            c.Description,
                            c.ImageMediaKey,
                            c.PageTitle,
                            c.MetaDescription,
                            c.NoIndex,
                            c.DefaultSortOrder,
                            c.CollectionType,
                            ProductCount = c.Products.Count(pr =>
                                pr.Status == ProductStatus.Active &&
                                (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc) &&
                                pr.Products.Any())
                        })
                        .ToListAsync(ct);

            Dictionary<Guid, string> translatedNames = [];
            if (!string.IsNullOrWhiteSpace(normalizedCulture) && collectionRows.Count > 0)
            {
                var ids = collectionRows.Select(c => c.Id).ToList();
                var trRows = await db.ProductCollectionTranslations
                    .AsNoTracking()
                    .Where(t => ids.Contains(t.ProductCollectionId) &&
                                (t.Culture == normalizedCulture ||
                                 t.Culture == neutralCulture ||
                                 (neutralPrefix != null && t.Culture.StartsWith(neutralPrefix))))
                    .ToListAsync(ct);

                foreach (var group in trRows.GroupBy(t => t.ProductCollectionId))
                {
                    var winner = group.FirstOrDefault(t =>
                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                        ?? group.First();
                    if (!string.IsNullOrWhiteSpace(winner.Name))
                    {
                        translatedNames[group.Key] = winner.Name;
                    }
                }
            }

            return (collectionRows, translatedNames);
        });
        scope.Complete();

        return rows
            .Select(c =>
            {
                var displayName = localizedNames.GetValueOrDefault(c.Id) ?? c.Name ?? string.Empty;
                var effectiveSlug = !string.IsNullOrWhiteSpace(c.Slug)
                    ? c.Slug
                    : ProductCollectionService.NormalizeCollectionSlug(c.Name, slugHelper)
                      ?? $"collection-{c.Id:N}"[..20];
                return new CatalogCollectionDto
                {
                    Id = c.Id,
                    Name = displayName,
                    Slug = effectiveSlug,
                    Description = c.Description,
                    ImageMediaKey = c.ImageMediaKey,
                    ImageUrl = c.ImageMediaKey?.ToString(),
                    PageTitle = c.PageTitle,
                    MetaDescription = c.MetaDescription,
                    NoIndex = c.NoIndex,
                    DefaultSortOrder = c.DefaultSortOrder,
                    CollectionType = c.CollectionType,
                    ProductCount = c.ProductCount
                };
            })
            .OrderBy(c => c.Name)
            .ToList();
    }

    public async Task<CatalogCollectionDto?> GetCollectionAsync(
        string collectionSlugOrId,
        string? culture = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(collectionSlugOrId))
        {
            return null;
        }

        var collections = await GetCollectionsAsync(culture, ct);
        var trimmed = collectionSlugOrId.Trim();
        if (Guid.TryParse(trimmed, out var id))
        {
            return collections.FirstOrDefault(c => c.Id == id);
        }

        // Prefer exact slug match before falling back to collection name
        return collections.FirstOrDefault(c =>
                string.Equals(c.Slug, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? collections.FirstOrDefault(c =>
                string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<CatalogProductPageDto?> GetCollectionProductsAsync(
        string collectionSlugOrId,
        CatalogQueryParameters parameters,
        CancellationToken ct = default)
    {
        var match = await GetCollectionAsync(collectionSlugOrId, parameters.Culture, ct);
        if (match == null)
        {
            return null;
        }

        parameters.CollectionId = match.Id;
        if (string.IsNullOrWhiteSpace(parameters.SortBy) ||
            string.Equals(parameters.SortBy, "default", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(parameters.SortBy, "relevance", StringComparison.OrdinalIgnoreCase))
        {
            parameters.SortBy = MapCollectionDefaultSort(match.DefaultSortOrder);
        }

        return await GetProductsAsync(parameters, ct);
    }

    private static string MapCollectionDefaultSort(CollectionSortOrder sortOrder) =>
        sortOrder switch
        {
            CollectionSortOrder.Featured => "featured",
            CollectionSortOrder.BestSelling => "bestselling",
            CollectionSortOrder.TitleAsc => "name-asc",
            CollectionSortOrder.TitleDesc => "name-desc",
            CollectionSortOrder.PriceAsc => "price-asc",
            CollectionSortOrder.PriceDesc => "price-desc",
            CollectionSortOrder.Newest => "newest",
            CollectionSortOrder.Oldest => "oldest",
            _ => "featured"
        };

    public async Task<List<CatalogProductTypeDto>> GetProductTypesAsync(CancellationToken ct = default)
    {
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        if (cacheService != null)
        {
            var cacheKey = storeId == Guid.Empty
                ? $"{Constants.CacheKeys.CatalogPrefix}product-types"
                : Caching.StoreCacheKeyHelper.BuildKey(storeId, "catalog", "product-types");
            string[] tags = storeId == Guid.Empty
                ? [Constants.CacheTags.Catalog]
                : [Constants.CacheTags.Catalog, Caching.StoreCacheKeyHelper.BuildStoreTag(storeId)];
            return await cacheService.GetOrCreateAsync(
                cacheKey,
                LoadProductTypesAsync,
                CatalogCacheTtl,
                tags,
                ct) ?? [];
        }

        return await LoadProductTypesAsync(ct);
    }

    private async Task<List<CatalogProductTypeDto>> LoadProductTypesAsync(CancellationToken ct)
    {
        var allowedProductIds = await ResolveAllowedProductIdsAsync(ct);
        var nowUtc = DateTime.UtcNow;

        using var scope = efCoreScopeProvider.CreateScope();
        var (types, countsByType) = await scope.ExecuteWithContextAsync(async db =>
        {
            var typeRows = await db.ProductTypes
                .AsNoTracking()
                .Select(t => new { t.Id, t.Name, t.Alias })
                .ToListAsync(ct);

            if (allowedProductIds is { Count: 0 })
            {
                return (typeRows, new Dictionary<Guid, int>());
            }

            var publishedRoots = db.RootProducts
                .AsNoTracking()
                .Where(pr => pr.Status == ProductStatus.Active &&
                             (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                             (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc));

            if (allowedProductIds != null)
            {
                var allowedList = allowedProductIds.ToList();
                publishedRoots = publishedRoots.Where(pr => allowedList.Contains(pr.Id));
            }

            var counts = await publishedRoots
                .GroupBy(pr => pr.ProductTypeId)
                .Select(g => new { ProductTypeId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(x => x.ProductTypeId, x => x.Count, ct);

            return (typeRows, counts);
        });
        scope.Complete();

        return types
            .Select(t => new CatalogProductTypeDto
            {
                Id = t.Id,
                Name = t.Name ?? string.Empty,
                Alias = t.Alias,
                ProductCount = countsByType.GetValueOrDefault(t.Id, 0)
            })
            .OrderBy(t => t.Name)
            .ToList();
    }

    public Task<List<CatalogFilterGroupDto>> GetFiltersAsync(CancellationToken ct = default) =>
        GetFiltersAsync(culture: null, ct);

    public async Task<List<CatalogFilterGroupDto>> GetFiltersAsync(string? culture, CancellationToken ct = default)
    {
        var normalizedCulture = NormalizeValidCulture(culture);
        if (cacheService != null)
        {
            var suffix = string.IsNullOrEmpty(normalizedCulture)
                ? "filters"
                : $"filters:{normalizedCulture.ToLowerInvariant()}";
            return await cacheService.GetOrCreateAsync(
                $"{Constants.CacheKeys.CatalogPrefix}{suffix}",
                token => LoadFiltersAsync(normalizedCulture, token),
                CatalogCacheTtl,
                [Constants.CacheTags.Catalog, Constants.CacheTags.Translations],
                ct) ?? [];
        }

        return await LoadFiltersAsync(normalizedCulture, ct);
    }

    private async Task<List<CatalogFilterGroupDto>> LoadFiltersAsync(string? normalizedCulture, CancellationToken ct)
    {
        var neutralCulture = normalizedCulture?.Split('-')[0];
        var neutralPrefix = neutralCulture != null ? neutralCulture + "-" : null;

        using var scope = efCoreScopeProvider.CreateScope();
        var (groups, filterTranslations) = await scope.ExecuteWithContextAsync(async db =>
        {
            var loadedGroups = await db.ProductFilterGroups
                .AsNoTracking()
                .Include(g => g.Filters)
                .OrderBy(g => g.SortOrder)
                .ToListAsync(ct);

            Dictionary<Guid, string> translatedNames = [];
            if (!string.IsNullOrWhiteSpace(normalizedCulture) && loadedGroups.Count > 0)
            {
                var filterIds = loadedGroups.SelectMany(g => g.Filters).Select(f => f.Id).Distinct().ToList();
                if (filterIds.Count > 0)
                {
                    var trRows = await db.ProductFilterTranslations
                        .AsNoTracking()
                        .Where(t => filterIds.Contains(t.ProductFilterId) &&
                                    (t.Culture == normalizedCulture ||
                                     t.Culture == neutralCulture ||
                                     (neutralPrefix != null && t.Culture.StartsWith(neutralPrefix))))
                        .ToListAsync(ct);

                    foreach (var group in trRows.GroupBy(t => t.ProductFilterId))
                    {
                        var winner = group.FirstOrDefault(t =>
                                string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                            ?? group.First();
                        if (!string.IsNullOrWhiteSpace(winner.Name))
                        {
                            translatedNames[group.Key] = winner.Name;
                        }
                    }
                }
            }

            return (loadedGroups, translatedNames);
        });
        scope.Complete();

        return groups.Select(g => new CatalogFilterGroupDto
        {
            Id = g.Id,
            Name = g.Name ?? string.Empty,
            SortOrder = g.SortOrder,
            Filters = g.Filters
                .OrderBy(f => f.SortOrder)
                .Select(f => new CatalogFilterValueDto
                {
                    Id = f.Id,
                    Name = filterTranslations.GetValueOrDefault(f.Id) ?? f.Name ?? string.Empty,
                    HexColour = f.HexColour,
                    SortOrder = f.SortOrder
                })
                .ToList()
        }).ToList();
    }

    public async Task<CatalogSearchResultDto> SearchAsync(CatalogQueryParameters parameters, CancellationToken ct = default)
    {
        var pricingCtx = await ResolvePricingContextAsync(parameters.CurrencyCode, parameters.CountryCode, ct);
        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;

        // Convert presentment-currency MinPrice/MaxPrice into store currency before querying search providers
        // (DatabaseSearchProvider & LuceneSearchProvider filter against store-currency Product.Price).
        var searchMinPrice = parameters.MinPrice;
        var searchMaxPrice = parameters.MaxPrice;
        if ((searchMinPrice.HasValue || searchMaxPrice.HasValue) &&
            !string.Equals(pricingCtx.TargetCurrencyCode, pricingCtx.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
            exchangeRateCache != null)
        {
            var presentmentToStore = await exchangeRateCache.GetRateAsync(
                pricingCtx.TargetCurrencyCode,
                pricingCtx.StoreCurrencyCode,
                ct);
            if (presentmentToStore is null or <= 0m)
            {
                var storeToPresentment = await exchangeRateCache.GetRateAsync(
                    pricingCtx.StoreCurrencyCode,
                    pricingCtx.TargetCurrencyCode,
                    ct);
                if (storeToPresentment is > 0m)
                {
                    presentmentToStore = 1m / storeToPresentment.Value;
                }
            }

            if (presentmentToStore is > 0m)
            {
                if (searchMinPrice.HasValue)
                {
                    searchMinPrice = currencyService.Round(searchMinPrice.Value * presentmentToStore.Value, pricingCtx.StoreCurrencyCode);
                }

                if (searchMaxPrice.HasValue)
                {
                    searchMaxPrice = currencyService.Round(searchMaxPrice.Value * presentmentToStore.Value, pricingCtx.StoreCurrencyCode);
                }
            }
        }

        var searchResult = await productSearchService.SearchAsync(new SearchQuery
        {
            Query = parameters.Query,
            StoreId = activeStoreId,
            Culture = parameters.Culture,
            CurrencyCode = pricingCtx.TargetCurrencyCode,
            CollectionIds = parameters.CollectionId.HasValue ? [parameters.CollectionId.Value] : null,
            ProductTypeIds = parameters.ProductTypeId.HasValue ? [parameters.ProductTypeId.Value] : null,
            FilterIds = parameters.FilterIds,
            MinPrice = searchMinPrice,
            MaxPrice = searchMaxPrice,
            InStockOnly = parameters.InStockOnly,
            SortBy = parameters.SortBy,
            Page = parameters.Page,
            PageSize = parameters.PageSize,
            IncludeFacets = true
        }, ct);

        // Resolve Market / Fixed Price List / FX presentment prices, sale state & tax for returned hits so
        // store-currency or ex-tax prices are never mislabeled with a foreign target currency symbol or "inc. tax",
        // and always populate accurate VariantCount and sale/compare-at metadata on every search hit.
        Dictionary<Guid, List<(Guid Id, Guid TaxGroupId, decimal Price, decimal? PreviousPrice, bool OnSale, DateTime? SaleStartUtc, DateTime? SaleEndUtc, bool IsDefault)>> variantsByRoot = [];
        Dictionary<Guid, int> variantCountsByRoot = [];
        Dictionary<Guid, bool> hasRequiredOptionsByRoot = [];
        Dictionary<Guid, List<SellingPlanGroupDto>> sellingPlansByRoot = [];
        var needsVariantPriceResolution =
            searchResult.Hits.Count > 0 &&
            (priceResolutionService != null ||
             (taxService != null && (pricingCtx.DisplayPricesIncTax || pricingCtx.StorePricesIncludeTax)));

        if (searchResult.Hits.Count > 0)
        {
            var rootIds = searchResult.Hits.Select(h => h.ProductRootId).Distinct().ToList();
            if (sellingPlanService != null)
            {
                sellingPlansByRoot = await sellingPlanService.GetActiveGroupsForProductRootsBatchAsync(rootIds, ct);
            }

            using var scope = efCoreScopeProvider.CreateScope();
            var (variants, rootOptions) = await scope.ExecuteWithContextAsync(async db =>
            {
                var variantRows = await db.Products
                    .AsNoTracking()
                    .Where(p => rootIds.Contains(p.ProductRootId))
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        TaxGroupId = p.ProductRoot.TaxGroupId,
                        p.Price,
                        p.PreviousPrice,
                        p.OnSale,
                        p.SaleStartUtc,
                        p.SaleEndUtc,
                        p.Default
                    })
                    .ToListAsync(ct);

                var optionRows = await db.RootProducts
                    .AsNoTracking()
                    .Where(pr => rootIds.Contains(pr.Id))
                    .Select(pr => new { pr.Id, pr.ProductOptions })
                    .ToListAsync(ct);

                return (variantRows, optionRows);
            });
            scope.Complete();

            variantsByRoot = variants
                .GroupBy(v => v.ProductRootId)
                .ToDictionary(g => g.Key, g => g.Select(v => (v.Id, v.TaxGroupId, v.Price, v.PreviousPrice, v.OnSale, v.SaleStartUtc, v.SaleEndUtc, v.Default)).ToList());
            variantCountsByRoot = variantsByRoot.ToDictionary(kvp => kvp.Key, kvp => kvp.Value.Count);
            hasRequiredOptionsByRoot = rootOptions.ToDictionary(
                r => r.Id,
                r => HasRequiredNonVariantOptions(r.ProductOptions));
        }

        var items = new List<CatalogProductSummaryDto>(searchResult.Hits.Count);
        foreach (var h in searchResult.Hits)
        {
            var minPrice = h.MinPrice;
            var maxPrice = h.MaxPrice;
            decimal? compareAtPrice = null;
            var onSale = false;
            int? discountPercentage = null;
            var pricesIncludeTax = pricingCtx.StorePricesIncludeTax;
            var hitCurrencyCode = pricingCtx.StoreCurrencyCode;

            if (variantsByRoot.TryGetValue(h.ProductRootId, out var variants) && variants.Count > 0)
            {
                var resolvedEntries = new List<(decimal Price, decimal? CompareAtPrice, bool OnSale, bool IsDefault)>(variants.Count);
                var allIncludeTax = true;
                string? firstCurrency = null;
                var saleNowUtc = DateTime.UtcNow;
                foreach (var v in variants)
                {
                    var sale = ProductSalePricingExtensions.GetEffectiveSalePricing(v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc, saleNowUtc);
                    if (needsVariantPriceResolution)
                    {
                        var r = await ResolveUnitPriceAsync(v.Id, v.TaxGroupId, sale.EffectivePrice, sale.CompareAtPrice, pricingCtx, ct);
                        var validCompare = r.CompareAtPrice is decimal cmp && cmp > r.Price ? cmp : (decimal?)null;
                        var isOnSale = validCompare.HasValue || (!r.HasPriceListOverride && sale.IsOnSale);
                        resolvedEntries.Add((r.Price, validCompare, isOnSale, v.IsDefault));
                        allIncludeTax &= r.IncludesTax;
                        firstCurrency ??= r.CurrencyCode;
                    }
                    else
                    {
                        resolvedEntries.Add((sale.EffectivePrice, sale.CompareAtPrice, sale.IsOnSale, v.IsDefault));
                    }
                }

                minPrice = resolvedEntries.Min(e => e.Price);
                maxPrice = resolvedEntries.Max(e => e.Price);
                if (needsVariantPriceResolution)
                {
                    pricesIncludeTax = allIncludeTax;
                    hitCurrencyCode = firstCurrency ?? pricingCtx.StoreCurrencyCode;
                }

                (compareAtPrice, onSale, discountPercentage) = ResolveSummarySaleState(resolvedEntries, minPrice);
            }
            else if (priceResolutionService != null)
            {
                var fallbackProductId = h.DefaultProductId ?? Guid.Empty;
                var minResolved = await ResolveUnitPriceAsync(fallbackProductId, null, h.MinPrice, null, pricingCtx, ct);
                var maxResolved = h.MaxPrice == h.MinPrice
                    ? minResolved
                    : await ResolveUnitPriceAsync(fallbackProductId, null, h.MaxPrice, null, pricingCtx, ct);
                minPrice = minResolved.Price;
                maxPrice = maxResolved.Price;
                pricesIncludeTax = minResolved.IncludesTax && maxResolved.IncludesTax;
                hitCurrencyCode = minResolved.CurrencyCode;
            }

            var hitCurrency = ResolveCurrencyMetadata(hitCurrencyCode, pricingCtx);
            sellingPlansByRoot.TryGetValue(h.ProductRootId, out var hitSellingPlanGroups);
            var storeReferencePrice = variantsByRoot.TryGetValue(h.ProductRootId, out var hitStoreVariants) && hitStoreVariants.Count > 0
                ? hitStoreVariants.Min(v => ProductSalePricingExtensions.GetEffectiveSalePricing(
                    v.Price, v.OnSale, v.PreviousPrice, v.SaleStartUtc, v.SaleEndUtc).EffectivePrice)
                : h.MinPrice;
            var (hitHasSellingPlans, hitRequiresSellingPlan, hitMaxSellingPlanDiscountPct) =
                ComputeSellingPlanSummaryFlags(hitSellingPlanGroups, storeReferencePrice);
            items.Add(new CatalogProductSummaryDto
            {
                Id = h.ProductRootId,
                DefaultVariantId = h.DefaultProductId,
                Name = h.Name,
                RootUrl = h.RootUrl,
                Sku = h.Sku,
                ImageUrl = h.ImageUrl,
                MinPrice = minPrice,
                MaxPrice = maxPrice,
                FormattedMinPrice = currencyService.FormatWithSymbol(minPrice, hitCurrency.Symbol, hitCurrency.DecimalPlaces),
                FormattedMaxPrice = currencyService.FormatWithSymbol(maxPrice, hitCurrency.Symbol, hitCurrency.DecimalPlaces),
                CompareAtPrice = compareAtPrice,
                FormattedCompareAtPrice = compareAtPrice.HasValue
                    ? currencyService.FormatWithSymbol(compareAtPrice.Value, hitCurrency.Symbol, hitCurrency.DecimalPlaces)
                    : null,
                OnSale = onSale,
                DiscountPercentage = discountPercentage,
                CurrencyCode = hitCurrency.Code,
                CurrencySymbol = hitCurrency.Symbol,
                PricesIncludeTax = pricesIncludeTax,
                InStock = h.InStock,
                IsSubscriptionProduct = hitRequiresSellingPlan,
                HasSellingPlans = hitHasSellingPlans,
                RequiresSellingPlan = hitRequiresSellingPlan,
                MaxSellingPlanDiscountPercentage = hitMaxSellingPlanDiscountPct,
                VariantCount = variantCountsByRoot.GetValueOrDefault(h.ProductRootId, h.DefaultProductId.HasValue ? 1 : 0),
                HasRequiredOptions = hasRequiredOptionsByRoot.GetValueOrDefault(h.ProductRootId) || hitRequiresSellingPlan,
                ProductTypeName = h.ProductTypeName,
                CollectionNames = h.CollectionNames
            });
        }

        var facets = await LocalizeSearchFacetsAsync(searchResult.Facets, parameters.Culture, ct);
        var searchCurrency = ResolveCurrencyMetadata(
            items.FirstOrDefault()?.CurrencyCode ?? pricingCtx.FallbackCurrencyCode,
            pricingCtx);

        return new CatalogSearchResultDto
        {
            ProviderKey = searchResult.ProviderKey,
            TotalCount = searchResult.TotalCount,
            Page = searchResult.Page,
            PageSize = searchResult.PageSize,
            TotalPages = searchResult.TotalPages,
            DurationMs = searchResult.DurationMs,
            CurrencyCode = searchCurrency.Code,
            CurrencySymbol = searchCurrency.Symbol,
            Items = items,
            Facets = facets
        };
    }

    private async Task<List<SearchFacetGroup>> LocalizeSearchFacetsAsync(
        List<SearchFacetGroup> facets,
        string? culture,
        CancellationToken ct)
    {
        var normalizedCulture = string.IsNullOrWhiteSpace(culture) ? null : culture.Trim();
        if (string.IsNullOrWhiteSpace(normalizedCulture) || facets.Count == 0)
        {
            return facets;
        }

        var collectionIds = new HashSet<Guid>();
        var filterIds = new HashSet<Guid>();

        foreach (var group in facets)
        {
            if (string.Equals(group.Key, "collection", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var val in group.Values)
                {
                    if (Guid.TryParse(val.Key, out var id)) collectionIds.Add(id);
                }
            }
            else if (group.Key.StartsWith("filter:", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var val in group.Values)
                {
                    if (Guid.TryParse(val.Key, out var id)) filterIds.Add(id);
                }
            }
        }

        if (collectionIds.Count == 0 && filterIds.Count == 0)
        {
            return facets;
        }

        var neutralCulture = normalizedCulture.Split('-')[0];
        var neutralPrefix = neutralCulture + "-";

        using var scope = efCoreScopeProvider.CreateScope();
        var (collectionNames, filterNames) = await scope.ExecuteWithContextAsync(async db =>
        {
            Dictionary<Guid, string> collMap = [];
            if (collectionIds.Count > 0)
            {
                var ids = collectionIds.ToList();
                var rows = await db.ProductCollectionTranslations
                    .AsNoTracking()
                    .Where(t => ids.Contains(t.ProductCollectionId) &&
                                (t.Culture == normalizedCulture ||
                                 t.Culture == neutralCulture ||
                                 t.Culture.StartsWith(neutralPrefix)))
                    .ToListAsync(ct);

                foreach (var grp in rows.GroupBy(t => t.ProductCollectionId))
                {
                    var winner = grp.FirstOrDefault(t =>
                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                        ?? grp.First();
                    if (!string.IsNullOrWhiteSpace(winner.Name))
                    {
                        collMap[grp.Key] = winner.Name;
                    }
                }
            }

            Dictionary<Guid, string> filterMap = [];
            if (filterIds.Count > 0)
            {
                var ids = filterIds.ToList();
                var rows = await db.ProductFilterTranslations
                    .AsNoTracking()
                    .Where(t => ids.Contains(t.ProductFilterId) &&
                                (t.Culture == normalizedCulture ||
                                 t.Culture == neutralCulture ||
                                 t.Culture.StartsWith(neutralPrefix)))
                    .ToListAsync(ct);

                foreach (var grp in rows.GroupBy(t => t.ProductFilterId))
                {
                    var winner = grp.FirstOrDefault(t =>
                            string.Equals(t.Culture, normalizedCulture, StringComparison.OrdinalIgnoreCase))
                        ?? grp.First();
                    if (!string.IsNullOrWhiteSpace(winner.Name))
                    {
                        filterMap[grp.Key] = winner.Name;
                    }
                }
            }

            return (collMap, filterMap);
        });
        scope.Complete();

        if (collectionNames.Count == 0 && filterNames.Count == 0)
        {
            return facets;
        }

        return facets.Select(group => new SearchFacetGroup
        {
            Key = group.Key,
            Label = group.Label,
            Values = group.Values.Select(val =>
            {
                var localizedLabel = val.Label;
                if (Guid.TryParse(val.Key, out var id))
                {
                    if (string.Equals(group.Key, "collection", StringComparison.OrdinalIgnoreCase) &&
                        collectionNames.TryGetValue(id, out var collName))
                    {
                        localizedLabel = collName;
                    }
                    else if (group.Key.StartsWith("filter:", StringComparison.OrdinalIgnoreCase) &&
                             filterNames.TryGetValue(id, out var filterName))
                    {
                        localizedLabel = filterName;
                    }
                }

                return new SearchFacetValue
                {
                    Key = val.Key,
                    Label = localizedLabel,
                    Count = val.Count
                };
            }).ToList()
        }).ToList();
    }

    public async Task<List<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        string? culture = null,
        CancellationToken ct = default)
    {
        var suggestions = await productSearchService.SuggestAsync(prefix, maxResults, culture, ct);
        return suggestions.ToList();
    }

    private async Task<CatalogProductSummaryDto> MapSummaryAsync(
        ProductRoot root,
        ProductRootTranslation? translation,
        Dictionary<Guid, string> translatedCollectionNames,
        PricingContext pricingCtx,
        HashSet<Guid>? allowedWarehouseIds,
        CancellationToken ct,
        List<SellingPlanGroupDto>? activeSellingPlanGroups = null)
    {
        var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
        var resolvedEntries = new List<(decimal Price, decimal? CompareAtPrice, bool OnSale, bool IsDefault)>(root.Products.Count);
        var allIncludeTax = true;
        string? summaryCurrencyCode = null;
        foreach (var variant in root.Products)
        {
            var r = await ResolveUnitPriceAsync(variant, root.TaxGroupId, pricingCtx, ct);
            var validCompare = r.CompareAtPrice is decimal cmp && cmp > r.Price ? cmp : (decimal?)null;
            var isOnSale = validCompare.HasValue || (!r.HasPriceListOverride && variant.GetEffectiveSalePricing().IsOnSale);
            resolvedEntries.Add((r.Price, validCompare, isOnSale, variant.Default));
            allIncludeTax &= r.IncludesTax;
            summaryCurrencyCode ??= r.CurrencyCode;
        }

        var summaryCurrency = ResolveCurrencyMetadata(summaryCurrencyCode ?? pricingCtx.FallbackCurrencyCode, pricingCtx);
        var minPrice = resolvedEntries.Min(e => e.Price);
        var maxPrice = resolvedEntries.Max(e => e.Price);
        var pricesIncludeTax = resolvedEntries.Count > 0 && allIncludeTax;
        var (compareAtPrice, onSale, discountPercentage) = ResolveSummarySaleState(resolvedEntries, minPrice);
        var minStorePrice = root.Products.Min(p => p.GetEffectiveSalePricing().EffectivePrice);
        var (hasSellingPlans, requiresSellingPlan, maxSellingPlanDiscountPct) =
            ComputeSellingPlanSummaryFlags(activeSellingPlanGroups, minStorePrice);

        var displayName = !string.IsNullOrWhiteSpace(translation?.RootName)
            ? translation.RootName
            : (root.RootName ?? defaultVariant.Name ?? string.Empty);
        var displayUrl = !string.IsNullOrWhiteSpace(translation?.RootUrl)
            ? translation.RootUrl
            : root.RootUrl;

        var inStock = root.IsDigitalProduct;
        var allowsBackorder = false;
        var isBackorderAvailable = false;
        var isPreOrder = false;
        DateTime? earliestReleaseDateUtc = null;

        foreach (var variant in root.Products)
        {
            var (variantInStock, _, variantAllowsBackorder, variantBackorderAvailable) =
                await ComputeVariantStockAsync(root, variant, allowedWarehouseIds, productBundleService, ct);
            if (variantInStock)
            {
                inStock = true;
            }
            if (variantAllowsBackorder)
            {
                allowsBackorder = true;
            }
            if (variantBackorderAvailable)
            {
                isBackorderAvailable = true;
            }
            if (variant.IsPreOrder)
            {
                isPreOrder = true;
            }
            if (variant.ExpectedReleaseDateUtc.HasValue &&
                (!earliestReleaseDateUtc.HasValue || variant.ExpectedReleaseDateUtc.Value < earliestReleaseDateUtc.Value))
            {
                earliestReleaseDateUtc = variant.ExpectedReleaseDateUtc.Value;
            }
        }

        return new CatalogProductSummaryDto
        {
            Id = root.Id,
            DefaultVariantId = defaultVariant.Id,
            Name = displayName,
            RootUrl = displayUrl,
            Sku = defaultVariant.Sku,
            ImageUrl = defaultVariant.Images.FirstOrDefault() ?? root.RootImages.FirstOrDefault(),
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            FormattedMinPrice = currencyService.FormatWithSymbol(minPrice, summaryCurrency.Symbol, summaryCurrency.DecimalPlaces),
            FormattedMaxPrice = currencyService.FormatWithSymbol(maxPrice, summaryCurrency.Symbol, summaryCurrency.DecimalPlaces),
            CompareAtPrice = compareAtPrice,
            FormattedCompareAtPrice = compareAtPrice.HasValue
                ? currencyService.FormatWithSymbol(compareAtPrice.Value, summaryCurrency.Symbol, summaryCurrency.DecimalPlaces)
                : null,
            OnSale = onSale,
            DiscountPercentage = discountPercentage,
            CurrencyCode = summaryCurrency.Code,
            CurrencySymbol = summaryCurrency.Symbol,
            PricesIncludeTax = pricesIncludeTax,
            InStock = inStock,
            AllowsBackorder = allowsBackorder,
            IsBackorderAvailable = !inStock && isBackorderAvailable,
            IsPreOrder = isPreOrder,
            EarliestExpectedReleaseDateUtc = earliestReleaseDateUtc,
            IsDigitalProduct = root.IsDigitalProduct,
            IsSubscriptionProduct = root.IsSubscriptionProduct || requiresSellingPlan,
            HasSellingPlans = hasSellingPlans,
            RequiresSellingPlan = requiresSellingPlan,
            MaxSellingPlanDiscountPercentage = maxSellingPlanDiscountPct,
            IsBundle = root.Products.Any(p => p.IsBundle),
            ProductTypeName = root.ProductType?.Name,
            Vendor = root.Vendor,
            Tags = root.ProductRootTags
                .Where(prt => prt.ProductTag != null)
                .Select(prt => prt.ProductTag.Name)
                .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
                .ToList(),
            CollectionNames = root.Collections
                .Select(c => translatedCollectionNames.TryGetValue(c.Id, out var tName) ? tName : (c.Name ?? string.Empty))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList(),
            VariantCount = root.Products.Count,
            HasRequiredOptions = HasRequiredNonVariantOptions(root.ProductOptions) || requiresSellingPlan
        };
    }

    private static (bool HasSellingPlans, bool RequiresSellingPlan, decimal? MaxDiscountPercentage) ComputeSellingPlanSummaryFlags(
        List<SellingPlanGroupDto>? activeGroups,
        decimal referencePrice)
    {
        if (activeGroups is not { Count: > 0 })
        {
            return (false, false, null);
        }

        var plans = activeGroups.SelectMany(g => g.SellingPlans).ToList();
        if (plans.Count == 0)
        {
            return (false, false, null);
        }

        var allowOneTime = activeGroups.Any(g => g.AllowOneTimePurchase);
        var maxPct = 0m;
        foreach (var plan in plans)
        {
            var (_, _, savingsPct) = SellingPlanPricingHelper.ComputePrices(
                referencePrice,
                plan.PricingAdjustmentType,
                plan.PricingAdjustmentValue,
                plan.TrialDays,
                plan.IsZeroUpfrontTrial,
                currencyCode: string.Empty);
            if (savingsPct > maxPct)
            {
                maxPct = savingsPct;
            }
        }

        return (true, !allowOneTime, maxPct > 0m ? maxPct : null);
    }

    private static bool HasRequiredNonVariantOptions(List<ProductOption>? options) =>
        options is { Count: > 0 } &&
        options.Any(o => !o.IsVariant && (o.IsRequired || o.InputType != OptionInputType.Select));

    /// <summary>
    /// Whether shoppers can buy a variant now. The catalogue for agents asks this too, so that both say the same.
    /// </summary>
    internal static async Task<(bool InStock, int? AvailableStock, bool AllowBackorder, bool IsBackorderAvailable)> ComputeVariantStockAsync(
        ProductRoot root,
        Product variant,
        HashSet<Guid>? allowedWarehouseIds,
        IProductBundleService? productBundleService,
        CancellationToken ct)
    {
        if (root.IsDigitalProduct)
        {
            return (true, null, false, false);
        }

        if (!variant.AvailableForPurchase || !variant.CanPurchase)
        {
            return (false, 0, false, false);
        }

        if (variant.IsBundle &&
            variant.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null)
        {
            var bundleWarehouseIds = root.ProductRootWarehouses.Count > 0
                ? root.ProductRootWarehouses.Select(prw => prw.WarehouseId)
                : variant.ProductWarehouses.Select(pw => pw.WarehouseId);
            var warehouseIds = bundleWarehouseIds
                .Where(whId => allowedWarehouseIds == null || allowedWarehouseIds.Contains(whId))
                .Distinct()
                .ToList();

            if (warehouseIds.Count == 0)
            {
                return (false, 0, false, false);
            }

            var totalBundleStock = 0;
            var hasUnlimited = false;
            var bundleAllowsBackorder = false;
            var bundleBackorderHasCapacity = false;
            foreach (var whId in warehouseIds)
            {
                var capacity = await productBundleService.CalculateBundleStockCapacityAsync(variant.Id, whId, ct: ct);
                if (capacity.ImmediateAvailable == int.MaxValue)
                {
                    hasUnlimited = true;
                    break;
                }

                totalBundleStock += Math.Max(0, capacity.ImmediateAvailable);
                if (capacity.AllowsBackorder)
                {
                    bundleAllowsBackorder = true;
                    if (!capacity.MaxOrderableQuantity.HasValue || capacity.MaxOrderableQuantity.Value > 0)
                    {
                        bundleBackorderHasCapacity = true;
                    }
                }
            }

            if (hasUnlimited)
            {
                return (true, null, false, false);
            }

            var bundleInStock = totalBundleStock > 0;
            return (bundleInStock, totalBundleStock, bundleAllowsBackorder, !bundleInStock && bundleBackorderHasCapacity);
        }

        var productWarehouseIds = root.ProductRootWarehouses.Select(prw => prw.WarehouseId).ToHashSet();
        var scopedWarehouses = variant.ProductWarehouses
            .Where(pw => (allowedWarehouseIds == null || allowedWarehouseIds.Contains(pw.WarehouseId)) &&
                         SellableStockRule.IsWarehouseOfProduct(pw.WarehouseId, productWarehouseIds))
            .ToList();

        if (scopedWarehouses.Count == 0)
        {
            return (false, 0, false, false);
        }

        if (scopedWarehouses.Any(pw => !pw.TrackStock))
        {
            return (true, null, false, false);
        }

        var trackedStock = scopedWarehouses.Where(pw => pw.TrackStock).ToList();
        var availableStock = trackedStock.Count > 0
            ? trackedStock.Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock))
            : (int?)null;
        var inStock = !availableStock.HasValue || availableStock.Value > 0;
        var allowBackorder = trackedStock.Any(pw => pw.AllowBackorder);
        var isBackorderAvailable = !inStock && trackedStock.Any(pw =>
            pw.AllowBackorder &&
            (!pw.BackorderLimit.HasValue || (pw.Stock + pw.BackorderLimit.Value) > pw.ReservedStock));
        return (inStock, availableStock, allowBackorder, isBackorderAvailable);
    }

    private decimal ConvertOptionPriceAdjustment(
        decimal priceAdjustment,
        decimal fxRate,
        decimal taxRate,
        decimal? homeTaxRate,
        bool sourcePricesIncludeTax,
        bool displayPricesIncTax,
        string targetCurrency)
    {
        if (priceAdjustment == 0m)
        {
            return 0m;
        }

        if (sourcePricesIncludeTax && CrossBorderTax.Applies(homeTaxRate, taxRate))
        {
            return ReplaceHomeTax(
                currencyService.Round(priceAdjustment * fxRate, targetCurrency), displayPricesIncTax, homeTaxRate.Value, taxRate, targetCurrency);
        }

        decimal taxAdjusted;
        if (sourcePricesIncludeTax)
        {
            taxAdjusted = displayPricesIncTax || taxRate <= 0m
                ? priceAdjustment
                : priceAdjustment / (1m + (taxRate / 100m));
        }
        else
        {
            taxAdjusted = displayPricesIncTax && taxRate > 0m
                ? priceAdjustment * (1m + (taxRate / 100m))
                : priceAdjustment;
        }

        return currencyService.Round(taxAdjusted * fxRate, targetCurrency);
    }

    private Task<(decimal Price, decimal? CompareAtPrice, bool IncludesTax, string CurrencyCode, bool HasPriceListOverride)> ResolveUnitPriceAsync(
        Product variant,
        Guid? taxGroupId,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        var sale = variant.GetEffectiveSalePricing();
        return ResolveUnitPriceAsync(
            variant.Id,
            taxGroupId,
            sale.EffectivePrice,
            sale.CompareAtPrice,
            pricingCtx,
            ct);
    }

    private async Task<List<CatalogProductPriceTierDto>> ResolvePriceTiersAsync(
        Product variant,
        Guid? taxGroupId,
        decimal baseDisplayUnitPrice,
        string baseCurrencyCode,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        if (priceResolutionService == null)
        {
            return [];
        }

        var sale = variant.GetEffectiveSalePricing();
        var resolvedTiers = await priceResolutionService.ResolvePriceTiersAsync(new PriceResolutionRequest
        {
            ProductId = variant.Id,
            BasePriceInStoreCurrency = sale.EffectivePrice,
            CompareAtPriceInStoreCurrency = sale.CompareAtPrice,
            StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
            TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
            Quantity = 1,
            CountryCode = pricingCtx.CountryCode,
            CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
            MemberGroupKeys = pricingCtx.MemberGroupKeys,
            MemberGroupNames = pricingCtx.MemberGroupNames,
            StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
        }, ct);

        return await MapResolvedPriceTiersAsync(resolvedTiers, taxGroupId, baseDisplayUnitPrice, baseCurrencyCode, pricingCtx, ct);
    }

    private async Task<List<CatalogProductPriceTierDto>> MapResolvedPriceTiersAsync(
        IReadOnlyList<ResolvedPriceTier> resolvedTiers,
        Guid? taxGroupId,
        decimal baseDisplayUnitPrice,
        string baseCurrencyCode,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        if (resolvedTiers is not { Count: >= 2 })
        {
            return [];
        }

        var taxRate = await GetApplicableTaxRateAsync(taxGroupId, pricingCtx, ct);
        var homeTaxRate = await GetReplacedHomeTaxRateAsync(taxGroupId, pricingCtx, ct);
        var result = new List<CatalogProductPriceTierDto>(resolvedTiers.Count);
        string? firstTierCurrencyCode = null;

        foreach (var tier in resolvedTiers)
        {
            var effectiveCurrencyCode = !string.IsNullOrWhiteSpace(tier.CurrencyCode)
                ? tier.CurrencyCode.Trim().ToUpperInvariant()
                : pricingCtx.StoreCurrencyCode;
            var currencyMeta = ResolveCurrencyMetadata(effectiveCurrencyCode, pricingCtx);

            var (adjustedPrice, adjustedCompareAt, _) = ApplyCatalogDisplayTaxAdjustment(
                tier.UnitPrice,
                tier.CompareAtPrice,
                tier.PricesIncludeTax,
                pricingCtx.DisplayPricesIncTax,
                taxRate,
                homeTaxRate,
                effectiveCurrencyCode);

            var referenceUnitPrice = result.Count > 0
                ? result[0].UnitPrice
                : (baseDisplayUnitPrice > 0m ? baseDisplayUnitPrice : adjustedPrice);
            var referenceCurrencyCode = result.Count > 0
                ? (firstTierCurrencyCode ?? effectiveCurrencyCode)
                : baseCurrencyCode;
            int? savingsPct = string.Equals(effectiveCurrencyCode, referenceCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                              referenceUnitPrice > 0m &&
                              adjustedPrice < referenceUnitPrice
                ? (int)Math.Round((1m - (adjustedPrice / referenceUnitPrice)) * 100m, MidpointRounding.AwayFromZero)
                : null;
            if (savingsPct is <= 0)
            {
                savingsPct = null;
            }

            firstTierCurrencyCode ??= effectiveCurrencyCode;
            result.Add(new CatalogProductPriceTierDto
            {
                MinQuantity = tier.MinQuantity,
                MaxQuantity = tier.MaxQuantity,
                UnitPrice = adjustedPrice,
                FormattedUnitPrice = currencyService.FormatWithSymbol(adjustedPrice, currencyMeta.Symbol, currencyMeta.DecimalPlaces),
                CompareAtPrice = adjustedCompareAt,
                FormattedCompareAtPrice = adjustedCompareAt.HasValue
                    ? currencyService.FormatWithSymbol(adjustedCompareAt.Value, currencyMeta.Symbol, currencyMeta.DecimalPlaces)
                    : null,
                SavingsPercentage = savingsPct
            });
        }

        return result;
    }

    private (decimal Price, decimal? CompareAtPrice, bool IncludesTax) ApplyCatalogDisplayTaxAdjustment(
        decimal resolvedPrice,
        decimal? resolvedCompareAt,
        bool sourcePricesIncludeTax,
        bool displayPricesIncTax,
        decimal taxRate,
        decimal? homeTaxRate,
        string currencyCode)
    {
        if (sourcePricesIncludeTax && CrossBorderTax.Applies(homeTaxRate, taxRate))
        {
            return (
                ReplaceHomeTax(resolvedPrice, displayPricesIncTax, homeTaxRate.Value, taxRate, currencyCode),
                resolvedCompareAt.HasValue
                    ? ReplaceHomeTax(resolvedCompareAt.Value, displayPricesIncTax, homeTaxRate.Value, taxRate, currencyCode)
                    : null,
                displayPricesIncTax && taxRate > 0m);
        }

        if (sourcePricesIncludeTax)
        {
            if (displayPricesIncTax || taxRate <= 0m)
            {
                return (resolvedPrice, resolvedCompareAt, displayPricesIncTax && taxRate > 0m);
            }

            var divisor = 1m + (taxRate / 100m);
            var netPrice = currencyService.Round(resolvedPrice / divisor, currencyCode);
            decimal? netCompareAt = resolvedCompareAt.HasValue
                ? currencyService.Round(resolvedCompareAt.Value / divisor, currencyCode)
                : null;
            return (netPrice, netCompareAt, false);
        }

        if (displayPricesIncTax && taxRate > 0m)
        {
            var multiplier = 1m + (taxRate / 100m);
            var grossPrice = currencyService.Round(resolvedPrice * multiplier, currencyCode);
            decimal? grossCompareAt = resolvedCompareAt.HasValue
                ? currencyService.Round(resolvedCompareAt.Value * multiplier, currencyCode)
                : null;
            return (grossPrice, grossCompareAt, true);
        }

        return (resolvedPrice, resolvedCompareAt, false);
    }

    private static (decimal? CompareAtPrice, bool OnSale, int? DiscountPercentage) ResolveSummarySaleState(
        List<(decimal Price, decimal? CompareAtPrice, bool OnSale, bool IsDefault)> entries,
        decimal minPrice)
    {
        if (entries.Count == 0)
        {
            return (null, false, null);
        }

        var minPriceEntry = entries
            .Where(e => e.Price == minPrice)
            .OrderByDescending(e => e.CompareAtPrice.HasValue)
            .ThenByDescending(e => e.IsDefault)
            .First();

        var compareAt = minPriceEntry.CompareAtPrice is decimal cmp && cmp > minPrice ? cmp : (decimal?)null;
        var anyOnSale = compareAt.HasValue || entries.Any(e => e.OnSale);
        int? discountPct = null;
        if (compareAt.HasValue && compareAt.Value > minPrice && compareAt.Value > 0m)
        {
            var pct = (int)Math.Round((1m - (minPrice / compareAt.Value)) * 100m, MidpointRounding.AwayFromZero);
            if (pct > 0)
            {
                discountPct = pct;
            }
        }

        return (compareAt, anyOnSale, discountPct);
    }

    private async Task<(decimal Price, decimal? CompareAtPrice, bool IncludesTax, string CurrencyCode, bool HasPriceListOverride)> ResolveUnitPriceFromResolvedAsync(
        ResolvedProductPrice resolved,
        Guid? taxGroupId,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        var effectiveCurrencyCode = !string.IsNullOrWhiteSpace(resolved.CurrencyCode)
            ? resolved.CurrencyCode.Trim().ToUpperInvariant()
            : pricingCtx.StoreCurrencyCode;
        var taxRate = (pricingCtx.DisplayPricesIncTax || resolved.PricesIncludeTax)
            ? await GetApplicableTaxRateAsync(taxGroupId, pricingCtx, ct)
            : 0m;
        var (price, compareAt, includesTax) = ApplyCatalogDisplayTaxAdjustment(
            resolved.UnitPrice,
            resolved.CompareAtPrice,
            resolved.PricesIncludeTax,
            pricingCtx.DisplayPricesIncTax,
            taxRate,
            await GetReplacedHomeTaxRateAsync(taxGroupId, pricingCtx, ct),
            effectiveCurrencyCode);
        return (price, compareAt, includesTax, effectiveCurrencyCode, resolved.PriceListId.HasValue);
    }

    private async Task<(decimal Price, decimal? CompareAtPrice, bool IncludesTax, string CurrencyCode, bool HasPriceListOverride)> ResolveUnitPriceAsync(
        Guid variantId,
        Guid? taxGroupId,
        decimal basePriceInStoreCurrency,
        decimal? compareAtPriceInStoreCurrency,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        decimal resolvedPrice;
        decimal? resolvedCompareAt;
        bool resolvedPricesIncludeTax;
        var hasPriceListOverride = false;
        var effectiveCurrencyCode = pricingCtx.StoreCurrencyCode;

        if (priceResolutionService != null)
        {
            var resolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
            {
                ProductId = variantId,
                BasePriceInStoreCurrency = basePriceInStoreCurrency,
                CompareAtPriceInStoreCurrency = compareAtPriceInStoreCurrency,
                StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
                TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
                CountryCode = pricingCtx.CountryCode,
                CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
                MemberGroupKeys = pricingCtx.MemberGroupKeys,
                MemberGroupNames = pricingCtx.MemberGroupNames,
                StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
            }, ct);

            resolvedPrice = resolved.UnitPrice;
            resolvedCompareAt = resolved.CompareAtPrice;
            resolvedPricesIncludeTax = resolved.PricesIncludeTax;
            hasPriceListOverride = resolved.PriceListId.HasValue;
            if (!string.IsNullOrWhiteSpace(resolved.CurrencyCode))
            {
                effectiveCurrencyCode = resolved.CurrencyCode.Trim().ToUpperInvariant();
            }
        }
        else
        {
            resolvedPrice = basePriceInStoreCurrency;
            resolvedCompareAt = compareAtPriceInStoreCurrency;
            resolvedPricesIncludeTax = pricingCtx.StorePricesIncludeTax;
        }

        var taxRate = (pricingCtx.DisplayPricesIncTax || resolvedPricesIncludeTax)
            ? await GetApplicableTaxRateAsync(taxGroupId, pricingCtx, ct)
            : 0m;
        var (price, compareAt, includesTax) = ApplyCatalogDisplayTaxAdjustment(
            resolvedPrice,
            resolvedCompareAt,
            resolvedPricesIncludeTax,
            pricingCtx.DisplayPricesIncTax,
            taxRate,
            await GetReplacedHomeTaxRateAsync(taxGroupId, pricingCtx, ct),
            effectiveCurrencyCode);
        return (price, compareAt, includesTax, effectiveCurrencyCode, hasPriceListOverride);
    }

    private (string Code, string Symbol, int DecimalPlaces) ResolveCurrencyMetadata(
        string? currencyCode,
        PricingContext pricingCtx)
    {
        var normalized = string.IsNullOrWhiteSpace(currencyCode)
            ? pricingCtx.StoreCurrencyCode
            : currencyCode.Trim().ToUpperInvariant();

        if (string.Equals(normalized, pricingCtx.TargetCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            return (pricingCtx.TargetCurrencyCode, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces);
        }

        var info = currencyService.GetCurrency(normalized);
        return (info.Code, info.Symbol, info.DecimalPlaces);
    }

    private async Task<decimal> GetApplicableTaxRateAsync(
        Guid? taxGroupId,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        if (taxService == null ||
            taxGroupId is not Guid id ||
            id == Guid.Empty ||
            string.IsNullOrWhiteSpace(pricingCtx.CountryCode))
        {
            return 0m;
        }

        if (pricingCtx.TaxRateCache.TryGetValue(id, out var cachedRate))
        {
            return cachedRate;
        }

        var rate = await taxService.GetApplicableRateAsync(
            id,
            pricingCtx.CountryCode,
            pricingCtx.TaxRegionCode,
            ct);
        pricingCtx.TaxRateCache[id] = rate;
        return rate;
    }

    private async Task<decimal> GetHomeTaxRateAsync(
        Guid? taxGroupId,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        if (taxService == null ||
            taxGroupId is not Guid id ||
            id == Guid.Empty ||
            string.IsNullOrWhiteSpace(pricingCtx.HomeTaxCountryCode))
        {
            return 0m;
        }

        if (pricingCtx.HomeTaxRateCache.TryGetValue(id, out var cachedRate))
        {
            return cachedRate;
        }

        var rate = await taxService.GetApplicableRateAsync(
            id,
            pricingCtx.HomeTaxCountryCode,
            null,
            ct);
        pricingCtx.HomeTaxRateCache[id] = rate;
        return rate;
    }

    /// <summary>
    /// The home tax rate inside prices with tax, when checkout replaces it by the destination's. Null otherwise.
    /// </summary>
    private async Task<decimal?> GetReplacedHomeTaxRateAsync(
        Guid? taxGroupId,
        PricingContext pricingCtx,
        CancellationToken ct) =>
        pricingCtx.ReplacesHomeTax &&
        taxService != null &&
        taxGroupId is { } id &&
        id != Guid.Empty
            ? await GetHomeTaxRateAsync(id, pricingCtx, ct)
            : null;

    private decimal ReplaceHomeTax(decimal price, bool displayPricesIncTax, decimal homeTaxRate, decimal taxRate, string currencyCode)
    {
        var (net, _, gross) = CrossBorderTax.Convert(price, homeTaxRate, taxRate, currencyService, currencyCode);
        return displayPricesIncTax ? gross : net;
    }

    private async Task<PricingContext> ResolvePricingContextAsync(
        string? requestedCurrencyCode,
        string? requestedCountryCode,
        CancellationToken ct)
    {
        var storeCurrency = "USD";
        var currencySymbol = "$";
        var displayPricesIncTax = false;
        var storePricesIncludeTax = false;
        var baseStorePricesIncludeTax = false;
        var homeTaxCountryCode = Constants.FallbackCountryCode;
        string? replacedHomeTaxCountryCode = null;
        var showStockLevels = false;

        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            storeCurrency = runtime.Merchello.StoreCurrencyCode;
            currencySymbol = runtime.Merchello.CurrencySymbol;
            displayPricesIncTax = runtime.Merchello.DisplayPricesIncTax;
            storePricesIncludeTax = runtime.Merchello.PricesIncludeTax;
            baseStorePricesIncludeTax = runtime.Merchello.PricesIncludeTax;
            homeTaxCountryCode = !string.IsNullOrWhiteSpace(runtime.Merchello.HomeTaxCountryCode)
                ? runtime.Merchello.HomeTaxCountryCode
                : (runtime.Merchello.DefaultShippingCountry ?? Constants.FallbackCountryCode);
            replacedHomeTaxCountryCode = runtime.Merchello.GetCrossBorderHomeTaxCountryCode();
            showStockLevels = runtime.Merchello.ShowStockLevels;
        }

        StorefrontDisplayContext? displayCtx = null;
        if (storefrontContextService != null)
        {
            try
            {
                displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
            }
            catch
            {
                // Safe fallback when invoked outside HTTP context (e.g. integration tests)
            }
        }

        string targetCurrency;
        if (!string.IsNullOrWhiteSpace(requestedCurrencyCode))
        {
            targetCurrency = requestedCurrencyCode.Trim().ToUpperInvariant();
            if (!string.Equals(targetCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
            {
                currencySymbol = currencyService.GetCurrency(targetCurrency).Symbol;
            }
        }
        else if (displayCtx != null)
        {
            targetCurrency = displayCtx.CurrencyCode;
            currencySymbol = displayCtx.CurrencySymbol;
        }
        else
        {
            targetCurrency = storeCurrency;
        }

        var rawRequestedCountry = !string.IsNullOrWhiteSpace(requestedCountryCode)
            ? requestedCountryCode.Trim().ToUpperInvariant()
            : null;
        var trimmedRequestedCountry = rawRequestedCountry is { Length: 2 } &&
                                      char.IsAsciiLetter(rawRequestedCountry[0]) &&
                                      char.IsAsciiLetter(rawRequestedCountry[1])
            ? rawRequestedCountry
            : null;
        var displayCountryCode = displayCtx?.TaxCountryCode;
        var matchesDisplayCountry = trimmedRequestedCountry == null ||
            string.Equals(trimmedRequestedCountry, displayCountryCode, StringComparison.OrdinalIgnoreCase);

        if (displayCtx != null && matchesDisplayCountry)
        {
            displayPricesIncTax = displayCtx.DisplayPricesIncTax;
            storePricesIncludeTax = displayCtx.CatalogPricesIncludeTax;
        }
        else if (trimmedRequestedCountry != null && marketService != null)
        {
            // Explicit ?country= differs from visitor cookie country: derive tax inclusivity strictly
            // from the explicit country's active Market against store defaults so cookie markets never leak.
            var explicitMarket = await marketService.ResolveMarketForCountryAsync(trimmedRequestedCountry, ct);
            if (explicitMarket?.PricesIncludeTax.HasValue == true)
            {
                storePricesIncludeTax = explicitMarket.PricesIncludeTax.Value;
                if (explicitMarket.PricesIncludeTax.Value)
                {
                    displayPricesIncTax = true;
                }
            }
        }

        var effectiveCountryCode = trimmedRequestedCountry
            ?? (!string.IsNullOrWhiteSpace(displayCountryCode)
                ? displayCountryCode.Trim().ToUpperInvariant()
                : null);
        var effectiveTaxRegionCode = matchesDisplayCountry
            ? displayCtx?.TaxRegionCode
            : null;

        IReadOnlyList<Guid>? segmentIds = null;
        IReadOnlyList<Guid>? memberGroupKeys = null;
        IReadOnlyList<string>? memberGroupNames = null;
        if (checkoutMemberService != null)
        {
            try
            {
                var (keys, names) = await checkoutMemberService.GetCurrentMemberGroupsAsync(ct);
                if (keys is { Count: > 0 }) memberGroupKeys = keys;
                if (names is { Count: > 0 }) memberGroupNames = names;

                if (customerSegmentService != null && customerService != null)
                {
                    var memberKey = await checkoutMemberService.GetCurrentMemberKeyAsync(ct);
                    if (memberKey.HasValue)
                    {
                        var customer = await customerService.GetByMemberKeyAsync(memberKey.Value, ct);
                        if (customer != null && !customer.IsAnonymized)
                        {
                            var ids = await customerSegmentService.GetCustomerSegmentIdsAsync(customer.Id, ct);
                            if (ids is { Count: > 0 }) segmentIds = ids;
                        }
                    }
                }
            }
            catch
            {
                // Safe fallback outside authenticated HTTP context
            }
        }

        var fallbackCurrency = targetCurrency;
        if (!string.Equals(targetCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase) &&
            exchangeRateCache != null)
        {
            var rate = await exchangeRateCache.GetRateAsync(storeCurrency, targetCurrency, ct);
            if (!rate.HasValue || rate.Value <= 0m)
            {
                fallbackCurrency = storeCurrency;
            }
        }

        var decimalPlaces = currencyService.GetDecimalPlaces(targetCurrency);
        return new PricingContext(
            storeCurrency,
            targetCurrency,
            fallbackCurrency,
            currencySymbol,
            decimalPlaces,
            effectiveCountryCode,
            effectiveTaxRegionCode,
            displayPricesIncTax,
            storePricesIncludeTax,
            baseStorePricesIncludeTax,
            homeTaxCountryCode,
            CrossBorderTax.ReplacesHomeTax(replacedHomeTaxCountryCode, effectiveCountryCode),
            showStockLevels,
            segmentIds,
            memberGroupKeys,
            memberGroupNames,
            new Dictionary<Guid, decimal>(),
            new Dictionary<Guid, decimal>());
    }

    private sealed class LightweightVariantRow
    {
        public Guid RootId { get; init; }
        public string? RootName { get; init; }
        public Guid TaxGroupId { get; init; }
        public bool IsDigitalProduct { get; init; }
        public Guid VariantId { get; init; }
        public string? VariantName { get; init; }
        public bool IsDefault { get; init; }
        public decimal Price { get; init; }
        public bool OnSale { get; init; }
        public decimal? PreviousPrice { get; init; }
        public DateTime? SaleStartUtc { get; init; }
        public DateTime? SaleEndUtc { get; init; }
        public DateTime DateCreated { get; init; }
        public bool AvailableForPurchase { get; init; }
        public bool CanPurchase { get; init; }
        public bool IsBundle { get; init; }
        public BundleFulfilmentMode BundleFulfilmentMode { get; init; }
        public bool HasRegularStock { get; init; }
    }

    private sealed record CatalogSortCandidate(
        Guid RootId,
        string DisplayName,
        decimal MinPrice,
        int FeaturedSortOrder,
        DateTime DateCreated,
        int SalesQuantity,
        double AverageRating,
        int ReviewCount);

    private sealed record PricingContext(
        string StoreCurrencyCode,
        string TargetCurrencyCode,
        string FallbackCurrencyCode,
        string CurrencySymbol,
        int DecimalPlaces,
        string? CountryCode,
        string? TaxRegionCode,
        bool DisplayPricesIncTax,
        bool StorePricesIncludeTax,
        bool BaseStorePricesIncludeTax,
        string HomeTaxCountryCode,
        bool ReplacesHomeTax,
        bool ShowStockLevels,
        IReadOnlyList<Guid>? CustomerSegmentIds,
        IReadOnlyList<Guid>? MemberGroupKeys,
        IReadOnlyList<string>? MemberGroupNames,
        Dictionary<Guid, decimal> TaxRateCache,
        Dictionary<Guid, decimal> HomeTaxRateCache);

    private static string? NormalizeValidCulture(string? culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return null;
        }

        var trimmed = culture.Trim();
        if (trimmed.Length is < 2 or > 20)
        {
            return null;
        }

        var segments = trimmed.Split('-');
        if (segments.Length is < 1 or > 3)
        {
            return null;
        }

        if (segments[0].Length is < 2 or > 3 || !segments[0].All(char.IsAsciiLetter))
        {
            return null;
        }

        for (var i = 1; i < segments.Length; i++)
        {
            if (segments[i].Length is < 2 or > 8 || !segments[i].All(char.IsAsciiLetterOrDigit))
            {
                return null;
            }
        }

        return trimmed;
    }
}
