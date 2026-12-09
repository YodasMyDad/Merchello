using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Microsoft.EntityFrameworkCore;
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
    ICustomerService? customerService = null) : IStorefrontCatalogService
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

        var pricingCtx = await ResolvePricingContextAsync(parameters.CurrencyCode, parameters.CountryCode, ct);
        var nowUtc = DateTime.UtcNow;
        var normalizedCulture = string.IsNullOrWhiteSpace(parameters.Culture) ? null : parameters.Culture.Trim();
        var neutralCulture = normalizedCulture?.Split('-')[0];

        List<ProductRoot> roots;
        Dictionary<Guid, ProductRootTranslation> translationsByRoot = [];
        Dictionary<Guid, string> collectionNamesById = [];

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (roots, translationsByRoot, collectionNamesById) = await scope.ExecuteWithContextAsync(async db =>
            {
                IQueryable<ProductRoot> query = db.RootProducts
                    .AsNoTracking()
                    .Where(pr => pr.Status == ProductStatus.Active &&
                                 (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                 (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc));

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

                var foundRoots = await query
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.ProductRootWarehouses)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .ToListAsync(ct);

                var trMap = new Dictionary<Guid, ProductRootTranslation>();
                var collMap = new Dictionary<Guid, string>();
                if (!string.IsNullOrWhiteSpace(normalizedCulture) && foundRoots.Count > 0)
                {
                    var rootIds = foundRoots.Select(r => r.Id).ToList();
                    var trRows = await db.ProductRootTranslations
                        .AsNoTracking()
                        .Where(t => rootIds.Contains(t.ProductRootId) &&
                                    (t.Culture == normalizedCulture ||
                                     (neutralCulture != null &&
                                      (t.Culture == neutralCulture || t.Culture.StartsWith(neutralCulture + "-")))))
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
                                         (neutralCulture != null &&
                                          (t.Culture == neutralCulture || t.Culture.StartsWith(neutralCulture + "-")))))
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
            });
            scope.Complete();
        }

        var summaries = new List<CatalogProductSummaryDto>();
        foreach (var root in roots)
        {
            if (root.Products.Count == 0)
            {
                continue;
            }

            translationsByRoot.TryGetValue(root.Id, out var rootTr);
            var summary = await MapSummaryAsync(root, rootTr, collectionNamesById, pricingCtx, ct);
            if (parameters.MinPrice.HasValue && summary.MaxPrice < parameters.MinPrice.Value)
            {
                continue;
            }
            if (parameters.MaxPrice.HasValue && summary.MinPrice > parameters.MaxPrice.Value)
            {
                continue;
            }
            if (parameters.InStockOnly == true && !summary.InStock)
            {
                continue;
            }

            summaries.Add(summary);
        }

        var ordered = (parameters.SortBy ?? "name-asc").ToLowerInvariant() switch
        {
            "price-asc" => summaries.OrderBy(s => s.MinPrice).ThenBy(s => s.Name),
            "price-desc" => summaries.OrderByDescending(s => s.MinPrice).ThenBy(s => s.Name),
            "name-desc" => summaries.OrderByDescending(s => s.Name),
            _ => summaries.OrderBy(s => s.Name)
        };

        var total = summaries.Count;
        var pageItems = ordered.Skip((page - 1) * pageSize).Take(pageSize).ToList();
        return new CatalogProductPageDto(pageItems, total, page, pageSize);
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

        var pricingCtx = await ResolvePricingContextAsync(currencyCode, countryCode, ct);

        ProductRootTranslationDto? translation = null;
        IReadOnlyList<ProductAlternateUrl> alternateUrls = [];
        var translatedCollectionNames = new Dictionary<Guid, string>();
        if (catalogLocalizationService != null)
        {
            if (!string.IsNullOrWhiteSpace(culture))
            {
                translation = await catalogLocalizationService.GetProductRootTranslationAsync(root.Id, culture, ct);
                foreach (var coll in root.Collections)
                {
                    var collTr = await catalogLocalizationService.GetCollectionTranslationAsync(coll.Id, culture, ct);
                    if (!string.IsNullOrWhiteSpace(collTr?.Name))
                    {
                        translatedCollectionNames[coll.Id] = collTr.Name;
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

        var variants = new List<CatalogProductVariantDto>();
        foreach (var variant in root.Products.OrderByDescending(v => v.Default).ThenBy(v => v.Name))
        {
            var resolved = await ResolveUnitPriceAsync(variant, pricingCtx, ct);
            var (inStock, availableStock) = await ComputeVariantStockAsync(root, variant, ct);

            variants.Add(new CatalogProductVariantDto
            {
                Id = variant.Id,
                Name = variant.Name ?? root.RootName ?? string.Empty,
                Sku = variant.Sku,
                Url = variant.Url,
                IsDefault = variant.Default,
                Price = resolved.Price,
                FormattedPrice = currencyService.FormatWithSymbol(resolved.Price, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
                CompareAtPrice = resolved.CompareAtPrice,
                FormattedCompareAtPrice = resolved.CompareAtPrice.HasValue
                    ? currencyService.FormatWithSymbol(resolved.CompareAtPrice.Value, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces)
                    : null,
                OnSale = variant.OnSale || (resolved.CompareAtPrice.HasValue && resolved.CompareAtPrice.Value > resolved.Price),
                AvailableForPurchase = variant.AvailableForPurchase && variant.CanPurchase,
                InStock = inStock,
                AvailableStock = pricingCtx.ShowStockLevels ? availableStock : null,
                IsBundle = variant.IsBundle,
                Images = variant.Images.ToList(),
                VariantOptionsKey = variant.VariantOptionsKey
            });
        }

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
            IsSubscriptionProduct = root.IsSubscriptionProduct,
            SubscriptionBillingInterval = root.SubscriptionBillingInterval,
            SubscriptionBillingIntervalCount = root.SubscriptionBillingIntervalCount,
            SubscriptionTrialDays = root.SubscriptionTrialDays,
            CurrencyCode = pricingCtx.TargetCurrencyCode,
            CurrencySymbol = pricingCtx.CurrencySymbol,
            PricesIncludeTax = pricingCtx.PricesIncludeTax,
            ProductTypeName = root.ProductType?.Name,
            ProductTypeAlias = root.ProductType?.Alias,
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
                    return new CatalogProductOptionValueDto
                    {
                        Id = v.Id,
                        Name = !string.IsNullOrWhiteSpace(valTr?.Name) ? valTr.Name : (v.Name ?? string.Empty),
                        FullName = !string.IsNullOrWhiteSpace(valTr?.FullName) ? valTr.FullName : v.FullName,
                        SortOrder = v.SortOrder,
                        HexValue = v.HexValue,
                        MediaKey = v.MediaKey,
                        PriceAdjustment = v.PriceAdjustment,
                        SkuSuffix = v.SkuSuffix
                    };
                }).ToList()
            }).ToList(),
            Variants = variants,
            AlternateUrls = alternateUrls.ToList()
        };
    }

    public async Task<List<CatalogCollectionDto>> GetCollectionsAsync(CancellationToken ct = default)
    {
        var storeId = storeContext?.CurrentStoreId ?? Guid.Empty;
        if (cacheService != null)
        {
            var cacheKey = storeId == Guid.Empty
                ? $"{Constants.CacheKeys.CatalogPrefix}collections"
                : Caching.StoreCacheKeyHelper.BuildKey(storeId, "catalog", "collections");
            string[] tags = storeId == Guid.Empty
                ? [Constants.CacheTags.Catalog]
                : [Constants.CacheTags.Catalog, Caching.StoreCacheKeyHelper.BuildStoreTag(storeId)];
            return await cacheService.GetOrCreateAsync(
                cacheKey,
                LoadCollectionsAsync,
                CatalogCacheTtl,
                tags,
                ct) ?? [];
        }

        return await LoadCollectionsAsync(ct);
    }

    private async Task<List<CatalogCollectionDto>> LoadCollectionsAsync(CancellationToken ct)
    {
        var allowedProductIds = await ResolveAllowedProductIdsAsync(ct);
        var nowUtc = DateTime.UtcNow;
        using var scope = efCoreScopeProvider.CreateScope();
        var collections = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductCollections
                .AsNoTracking()
                .Include(c => c.Products)
                .ToListAsync(ct));
        scope.Complete();

        return collections
            .Select(c => new CatalogCollectionDto
            {
                Id = c.Id,
                Name = c.Name ?? string.Empty,
                Slug = slugHelper.GenerateSlug(c.Name ?? c.Id.ToString("N")),
                ProductCount = c.Products.Count(pr =>
                    pr.IsCurrentlyPublished(nowUtc) &&
                    (allowedProductIds == null || allowedProductIds.Contains(pr.Id)))
            })
            .OrderBy(c => c.Name)
            .ToList();
    }

    public async Task<CatalogProductPageDto?> GetCollectionProductsAsync(
        string collectionSlugOrId,
        CatalogQueryParameters parameters,
        CancellationToken ct = default)
    {
        var collections = await GetCollectionsAsync(ct);
        var match = Guid.TryParse(collectionSlugOrId, out var id)
            ? collections.FirstOrDefault(c => c.Id == id)
            : collections.FirstOrDefault(c =>
                string.Equals(c.Slug, collectionSlugOrId.Trim(), StringComparison.OrdinalIgnoreCase) ||
                string.Equals(c.Name, collectionSlugOrId.Trim(), StringComparison.OrdinalIgnoreCase));

        if (match == null)
        {
            return null;
        }

        parameters.CollectionId = match.Id;
        return await GetProductsAsync(parameters, ct);
    }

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
        var types = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductTypes
                .AsNoTracking()
                .Include(t => t.Products)
                .ToListAsync(ct));
        scope.Complete();

        return types
            .Select(t => new CatalogProductTypeDto
            {
                Id = t.Id,
                Name = t.Name ?? string.Empty,
                Alias = t.Alias,
                ProductCount = t.Products.Count(pr =>
                    pr.IsCurrentlyPublished(nowUtc) &&
                    (allowedProductIds == null || allowedProductIds.Contains(pr.Id)))
            })
            .OrderBy(t => t.Name)
            .ToList();
    }

    public async Task<List<CatalogFilterGroupDto>> GetFiltersAsync(CancellationToken ct = default)
    {
        if (cacheService != null)
        {
            return await cacheService.GetOrCreateAsync(
                $"{Constants.CacheKeys.CatalogPrefix}filters",
                LoadFiltersAsync,
                CatalogCacheTtl,
                [Constants.CacheTags.Catalog],
                ct) ?? [];
        }

        return await LoadFiltersAsync(ct);
    }

    private async Task<List<CatalogFilterGroupDto>> LoadFiltersAsync(CancellationToken ct)
    {
        using var scope = efCoreScopeProvider.CreateScope();
        var groups = await scope.ExecuteWithContextAsync(async db =>
            await db.ProductFilterGroups
                .AsNoTracking()
                .Include(g => g.Filters)
                .OrderBy(g => g.SortOrder)
                .ToListAsync(ct));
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
                    Name = f.Name ?? string.Empty,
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

        var searchResult = await productSearchService.SearchAsync(new SearchQuery
        {
            Query = parameters.Query,
            StoreId = activeStoreId,
            Culture = parameters.Culture,
            CurrencyCode = pricingCtx.TargetCurrencyCode,
            CollectionIds = parameters.CollectionId.HasValue ? [parameters.CollectionId.Value] : null,
            ProductTypeIds = parameters.ProductTypeId.HasValue ? [parameters.ProductTypeId.Value] : null,
            FilterIds = parameters.FilterIds,
            MinPrice = parameters.MinPrice,
            MaxPrice = parameters.MaxPrice,
            InStockOnly = parameters.InStockOnly,
            SortBy = parameters.SortBy,
            Page = parameters.Page,
            PageSize = parameters.PageSize,
            IncludeFacets = true
        }, ct);

        // Resolve Market / Fixed Price List / FX presentment prices for returned hits so store-currency prices
        // are never mislabeled with a foreign target currency symbol.
        Dictionary<Guid, List<(Guid Id, decimal Price, decimal? PreviousPrice)>> variantsByRoot = [];
        if (priceResolutionService != null && searchResult.Hits.Count > 0)
        {
            var rootIds = searchResult.Hits.Select(h => h.ProductRootId).Distinct().ToList();
            using var scope = efCoreScopeProvider.CreateScope();
            var variants = await scope.ExecuteWithContextAsync(async db =>
                await db.Products
                    .AsNoTracking()
                    .Where(p => rootIds.Contains(p.ProductRootId))
                    .Select(p => new
                    {
                        p.Id,
                        p.ProductRootId,
                        p.Price,
                        p.PreviousPrice
                    })
                    .ToListAsync(ct));
            scope.Complete();

            variantsByRoot = variants
                .GroupBy(v => v.ProductRootId)
                .ToDictionary(g => g.Key, g => g.Select(v => (v.Id, v.Price, v.PreviousPrice)).ToList());
        }

        var items = new List<CatalogProductSummaryDto>(searchResult.Hits.Count);
        foreach (var h in searchResult.Hits)
        {
            var minPrice = h.MinPrice;
            var maxPrice = h.MaxPrice;

            if (priceResolutionService != null)
            {
                if (variantsByRoot.TryGetValue(h.ProductRootId, out var variants) && variants.Count > 0)
                {
                    var resolved = new List<decimal>(variants.Count);
                    foreach (var v in variants)
                    {
                        var r = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
                        {
                            ProductId = v.Id,
                            BasePriceInStoreCurrency = v.Price,
                            CompareAtPriceInStoreCurrency = v.PreviousPrice,
                            StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
                            TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
                            CountryCode = pricingCtx.CountryCode,
                            CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
                            MemberGroupKeys = pricingCtx.MemberGroupKeys,
                            MemberGroupNames = pricingCtx.MemberGroupNames,
                            StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
                        }, ct);
                        resolved.Add(r.UnitPrice);
                    }
                    minPrice = resolved.Min();
                    maxPrice = resolved.Max();
                }
                else
                {
                    var fallbackProductId = h.DefaultProductId ?? Guid.Empty;
                    var minResolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
                    {
                        ProductId = fallbackProductId,
                        BasePriceInStoreCurrency = h.MinPrice,
                        StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
                        TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
                        CountryCode = pricingCtx.CountryCode,
                        CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
                        MemberGroupKeys = pricingCtx.MemberGroupKeys,
                        MemberGroupNames = pricingCtx.MemberGroupNames,
                        StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
                    }, ct);
                    var maxResolved = h.MaxPrice == h.MinPrice
                        ? minResolved
                        : await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
                        {
                            ProductId = fallbackProductId,
                            BasePriceInStoreCurrency = h.MaxPrice,
                            StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
                            TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
                            CountryCode = pricingCtx.CountryCode,
                            CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
                            MemberGroupKeys = pricingCtx.MemberGroupKeys,
                            MemberGroupNames = pricingCtx.MemberGroupNames,
                            StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
                        }, ct);
                    minPrice = minResolved.UnitPrice;
                    maxPrice = maxResolved.UnitPrice;
                }
            }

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
                FormattedMinPrice = currencyService.FormatWithSymbol(minPrice, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
                FormattedMaxPrice = currencyService.FormatWithSymbol(maxPrice, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
                CurrencyCode = pricingCtx.TargetCurrencyCode,
                CurrencySymbol = pricingCtx.CurrencySymbol,
                PricesIncludeTax = pricingCtx.PricesIncludeTax,
                InStock = h.InStock,
                ProductTypeName = h.ProductTypeName,
                CollectionNames = h.CollectionNames
            });
        }

        return new CatalogSearchResultDto
        {
            ProviderKey = searchResult.ProviderKey,
            TotalCount = searchResult.TotalCount,
            Page = searchResult.Page,
            PageSize = searchResult.PageSize,
            TotalPages = searchResult.TotalPages,
            DurationMs = searchResult.DurationMs,
            CurrencyCode = pricingCtx.TargetCurrencyCode,
            CurrencySymbol = pricingCtx.CurrencySymbol,
            Items = items,
            Facets = searchResult.Facets
        };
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
        CancellationToken ct)
    {
        var defaultVariant = root.Products.FirstOrDefault(p => p.Default) ?? root.Products.First();
        var resolvedPrices = new List<decimal>();
        foreach (var variant in root.Products)
        {
            var r = await ResolveUnitPriceAsync(variant, pricingCtx, ct);
            resolvedPrices.Add(r.Price);
        }

        var minPrice = resolvedPrices.Min();
        var maxPrice = resolvedPrices.Max();

        var displayName = !string.IsNullOrWhiteSpace(translation?.RootName)
            ? translation.RootName
            : (root.RootName ?? defaultVariant.Name ?? string.Empty);
        var displayUrl = !string.IsNullOrWhiteSpace(translation?.RootUrl)
            ? translation.RootUrl
            : root.RootUrl;

        var inStock = root.IsDigitalProduct;
        if (!inStock)
        {
            foreach (var variant in root.Products)
            {
                var (variantInStock, _) = await ComputeVariantStockAsync(root, variant, ct);
                if (variantInStock)
                {
                    inStock = true;
                    break;
                }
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
            FormattedMinPrice = currencyService.FormatWithSymbol(minPrice, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
            FormattedMaxPrice = currencyService.FormatWithSymbol(maxPrice, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
            CurrencyCode = pricingCtx.TargetCurrencyCode,
            CurrencySymbol = pricingCtx.CurrencySymbol,
            PricesIncludeTax = pricingCtx.PricesIncludeTax,
            InStock = inStock,
            IsDigitalProduct = root.IsDigitalProduct,
            IsSubscriptionProduct = root.IsSubscriptionProduct,
            IsBundle = root.Products.Any(p => p.IsBundle),
            ProductTypeName = root.ProductType?.Name,
            CollectionNames = root.Collections
                .Select(c => translatedCollectionNames.TryGetValue(c.Id, out var tName) ? tName : (c.Name ?? string.Empty))
                .Where(n => !string.IsNullOrEmpty(n))
                .ToList(),
            VariantCount = root.Products.Count
        };
    }

    private async Task<(bool InStock, int? AvailableStock)> ComputeVariantStockAsync(
        ProductRoot root,
        Product variant,
        CancellationToken ct)
    {
        if (root.IsDigitalProduct)
        {
            return (true, null);
        }

        if (!variant.AvailableForPurchase || !variant.CanPurchase)
        {
            return (false, 0);
        }

        if (variant.IsBundle &&
            variant.BundleFulfilmentMode == BundleFulfilmentMode.ExplodeComponents &&
            productBundleService != null)
        {
            var warehouseIds = root.ProductRootWarehouses
                .Select(prw => prw.WarehouseId)
                .Concat(variant.ProductWarehouses.Select(pw => pw.WarehouseId))
                .Distinct()
                .ToList();

            if (warehouseIds.Count == 0)
            {
                return (false, 0);
            }

            var totalBundleStock = 0;
            var hasUnlimited = false;
            foreach (var whId in warehouseIds)
            {
                var avail = await productBundleService.CalculateBundleAvailableStockAsync(variant.Id, whId, ct);
                if (avail == int.MaxValue)
                {
                    hasUnlimited = true;
                    break;
                }

                totalBundleStock += Math.Max(0, avail);
            }

            return hasUnlimited ? (true, null) : (totalBundleStock > 0, totalBundleStock);
        }

        var trackedStock = variant.ProductWarehouses.Where(pw => pw.TrackStock).ToList();
        var availableStock = trackedStock.Count > 0
            ? trackedStock.Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock))
            : (int?)null;
        var inStock = !availableStock.HasValue || availableStock.Value > 0;
        return (inStock, availableStock);
    }

    private async Task<(decimal Price, decimal? CompareAtPrice)> ResolveUnitPriceAsync(
        Product variant,
        PricingContext pricingCtx,
        CancellationToken ct)
    {
        if (priceResolutionService != null)
        {
            var resolved = await priceResolutionService.ResolveProductPriceAsync(new PriceResolutionRequest
            {
                ProductId = variant.Id,
                BasePriceInStoreCurrency = variant.Price,
                CompareAtPriceInStoreCurrency = variant.PreviousPrice,
                StoreCurrencyCode = pricingCtx.StoreCurrencyCode,
                TargetCurrencyCode = pricingCtx.TargetCurrencyCode,
                CountryCode = pricingCtx.CountryCode,
                CustomerSegmentIds = pricingCtx.CustomerSegmentIds,
                MemberGroupKeys = pricingCtx.MemberGroupKeys,
                MemberGroupNames = pricingCtx.MemberGroupNames,
                StorePricesIncludeTax = pricingCtx.StorePricesIncludeTax
            }, ct);
            return (resolved.UnitPrice, resolved.CompareAtPrice);
        }

        return (variant.Price, variant.PreviousPrice);
    }

    private async Task<PricingContext> ResolvePricingContextAsync(
        string? requestedCurrencyCode,
        string? requestedCountryCode,
        CancellationToken ct)
    {
        var storeCurrency = "USD";
        var currencySymbol = "$";
        var pricesIncludeTax = false;
        var storePricesIncludeTax = false;
        var showStockLevels = false;

        if (storeSettingsService != null)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            storeCurrency = runtime.Merchello.StoreCurrencyCode;
            currencySymbol = runtime.Merchello.CurrencySymbol;
            pricesIncludeTax = runtime.Merchello.DisplayPricesIncTax || runtime.Merchello.PricesIncludeTax;
            storePricesIncludeTax = runtime.Merchello.PricesIncludeTax;
            showStockLevels = runtime.Merchello.ShowStockLevels;
        }

        var targetCurrency = !string.IsNullOrWhiteSpace(requestedCurrencyCode)
            ? requestedCurrencyCode.Trim().ToUpperInvariant()
            : storeCurrency;

        if (storefrontContextService != null && string.IsNullOrWhiteSpace(requestedCurrencyCode))
        {
            try
            {
                var displayCtx = await storefrontContextService.GetDisplayContextAsync(ct);
                targetCurrency = displayCtx.CurrencyCode;
                currencySymbol = displayCtx.CurrencySymbol;
                pricesIncludeTax = displayCtx.DisplayPricesIncTax || displayCtx.CatalogPricesIncludeTax;
            }
            catch
            {
                // Safe fallback when invoked outside HTTP context (e.g. integration tests)
            }
        }
        else if (!string.Equals(targetCurrency, storeCurrency, StringComparison.OrdinalIgnoreCase))
        {
            currencySymbol = currencyService.GetCurrency(targetCurrency).Symbol;
        }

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

        var decimalPlaces = currencyService.GetDecimalPlaces(targetCurrency);
        return new PricingContext(
            storeCurrency,
            targetCurrency,
            currencySymbol,
            decimalPlaces,
            requestedCountryCode,
            pricesIncludeTax,
            storePricesIncludeTax,
            showStockLevels,
            segmentIds,
            memberGroupKeys,
            memberGroupNames);
    }

    private sealed record PricingContext(
        string StoreCurrencyCode,
        string TargetCurrencyCode,
        string CurrencySymbol,
        int DecimalPlaces,
        string? CountryCode,
        bool PricesIncludeTax,
        bool StorePricesIncludeTax,
        bool ShowStockLevels,
        IReadOnlyList<Guid>? CustomerSegmentIds,
        IReadOnlyList<Guid>? MemberGroupKeys,
        IReadOnlyList<string>? MemberGroupNames);
}
