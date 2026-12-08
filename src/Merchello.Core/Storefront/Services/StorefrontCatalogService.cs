using System.Security.Cryptography;
using System.Text;
using Merchello.Core.Data;
using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Localization.Services.Interfaces;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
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
    IStoreContext? storeContext = null) : IStorefrontCatalogService
{
    public async Task<bool> IsAuthorizedRequestAsync(string? apiKeyHeader, CancellationToken ct = default)
    {
        var activeStoreId = storeContext?.CurrentStoreId is { } sid && sid != Guid.Empty ? sid : (Guid?)null;
        bool requireKey;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            requireKey = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.MerchelloStores.AsNoTracking();
                var store = activeStoreId.HasValue
                    ? await query.FirstOrDefaultAsync(s => s.Id == activeStoreId.Value, ct)
                      ?? await query.FirstOrDefaultAsync(s => s.IsDefault, ct)
                      ?? await query.FirstOrDefaultAsync(ct)
                    : await query.FirstOrDefaultAsync(s => s.IsDefault, ct)
                      ?? await query.FirstOrDefaultAsync(ct);
                return store?.HeadlessCatalogRequireApiKey ?? false;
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

        using var keyScope = efCoreScopeProvider.CreateScope();
        var isValid = await keyScope.ExecuteWithContextAsync(async db =>
            await db.McpApiKeys
                .AsNoTracking()
                .AnyAsync(k =>
                    k.KeyHash == hashHex &&
                    k.RevokedAtUtc == null &&
                    (k.ExpiresAtUtc == null || k.ExpiresAtUtc > nowUtc) &&
                    (k.StoreId == null || !activeStoreId.HasValue || k.StoreId == activeStoreId.Value), ct));
        keyScope.Complete();
        return isValid;
    }

    public async Task<CatalogProductPageDto> GetProductsAsync(
        CatalogQueryParameters parameters,
        CancellationToken ct = default)
    {
        var page = Math.Max(1, parameters.Page);
        var pageSize = Math.Clamp(parameters.PageSize, 1, 100);
        var nowUtc = DateTime.UtcNow;

        var pricingCtx = await ResolvePricingContextAsync(parameters.CurrencyCode, parameters.CountryCode, ct);

        List<ProductRoot> roots;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            roots = await scope.ExecuteWithContextAsync(async db =>
            {
                IQueryable<ProductRoot> query = db.RootProducts
                    .AsNoTracking()
                    .Where(pr => pr.Status == ProductStatus.Active &&
                                 (pr.PublishAtUtc == null || pr.PublishAtUtc <= nowUtc) &&
                                 (pr.UnpublishAtUtc == null || pr.UnpublishAtUtc > nowUtc));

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

                return await query
                    .Include(pr => pr.ProductType)
                    .Include(pr => pr.Collections)
                    .Include(pr => pr.Products)
                        .ThenInclude(p => p.ProductWarehouses)
                    .AsSplitQuery()
                    .ToListAsync(ct);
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

            var summary = await MapSummaryAsync(root, parameters.Culture, pricingCtx, ct);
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

        var pricingCtx = await ResolvePricingContextAsync(currencyCode, countryCode, ct);

        ProductRootTranslationDto? translation = null;
        IReadOnlyList<ProductAlternateUrl> alternateUrls = [];
        if (catalogLocalizationService != null)
        {
            if (!string.IsNullOrWhiteSpace(culture))
            {
                translation = await catalogLocalizationService.GetProductRootTranslationAsync(root.Id, culture, ct);
            }
            alternateUrls = await catalogLocalizationService.GetAlternateUrlsForProductRootAsync(root.Id, root.RootUrl, ct);
        }

        var variants = new List<CatalogProductVariantDto>();
        foreach (var variant in root.Products.OrderByDescending(v => v.Default).ThenBy(v => v.Name))
        {
            var resolved = await ResolveUnitPriceAsync(variant, pricingCtx, ct);
            var trackedStock = variant.ProductWarehouses.Where(pw => pw.TrackStock).ToList();
            var availableStock = trackedStock.Count > 0
                ? trackedStock.Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock))
                : (int?)null;
            var inStock = root.IsDigitalProduct ||
                          (variant.AvailableForPurchase && variant.CanPurchase && (!availableStock.HasValue || availableStock.Value > 0));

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
            CollectionNames = root.Collections.Select(c => c.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList(),
            Options = root.ProductOptions.OrderBy(o => o.SortOrder).Select(o => new CatalogProductOptionDto
            {
                Id = o.Id,
                Name = o.Name ?? string.Empty,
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
                Values = o.ProductOptionValues.OrderBy(v => v.SortOrder).Select(v => new CatalogProductOptionValueDto
                {
                    Id = v.Id,
                    Name = v.Name ?? string.Empty,
                    FullName = v.FullName,
                    SortOrder = v.SortOrder,
                    HexValue = v.HexValue,
                    MediaKey = v.MediaKey,
                    PriceAdjustment = v.PriceAdjustment,
                    SkuSuffix = v.SkuSuffix
                }).ToList()
            }).ToList(),
            Variants = variants,
            AlternateUrls = alternateUrls.ToList()
        };
    }

    public async Task<List<CatalogCollectionDto>> GetCollectionsAsync(CancellationToken ct = default)
    {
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
                ProductCount = c.Products.Count(pr => pr.IsCurrentlyPublished(nowUtc))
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
                ProductCount = t.Products.Count(pr => pr.IsCurrentlyPublished(nowUtc))
            })
            .OrderBy(t => t.Name)
            .ToList();
    }

    public async Task<List<CatalogFilterGroupDto>> GetFiltersAsync(CancellationToken ct = default)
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

        var searchResult = await productSearchService.SearchAsync(new SearchQuery
        {
            Query = parameters.Query,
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

        var items = searchResult.Hits.Select(h => new CatalogProductSummaryDto
        {
            Id = h.ProductRootId,
            DefaultVariantId = h.DefaultProductId,
            Name = h.Name,
            RootUrl = h.RootUrl,
            Sku = h.Sku,
            ImageUrl = h.ImageUrl,
            MinPrice = h.MinPrice,
            MaxPrice = h.MaxPrice,
            FormattedMinPrice = currencyService.FormatWithSymbol(h.MinPrice, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
            FormattedMaxPrice = currencyService.FormatWithSymbol(h.MaxPrice, pricingCtx.CurrencySymbol, pricingCtx.DecimalPlaces),
            CurrencyCode = pricingCtx.TargetCurrencyCode,
            CurrencySymbol = pricingCtx.CurrencySymbol,
            PricesIncludeTax = pricingCtx.PricesIncludeTax,
            InStock = h.InStock,
            ProductTypeName = h.ProductTypeName,
            CollectionNames = h.CollectionNames
        }).ToList();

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
        string? culture,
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

        string displayName = root.RootName ?? defaultVariant.Name ?? string.Empty;
        string? displayUrl = root.RootUrl;
        if (catalogLocalizationService != null && !string.IsNullOrWhiteSpace(culture))
        {
            var tr = await catalogLocalizationService.GetProductRootTranslationAsync(root.Id, culture, ct);
            if (!string.IsNullOrWhiteSpace(tr?.RootName)) displayName = tr.RootName;
            if (!string.IsNullOrWhiteSpace(tr?.RootUrl)) displayUrl = tr.RootUrl;
        }

        var inStock = root.IsDigitalProduct || root.Products.Any(p =>
            p.AvailableForPurchase && p.CanPurchase &&
            (!p.ProductWarehouses.Any(pw => pw.TrackStock) ||
             p.ProductWarehouses.Where(pw => pw.TrackStock).Sum(pw => Math.Max(0, pw.Stock - pw.ReservedStock)) > 0));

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
            CollectionNames = root.Collections.Select(c => c.Name ?? string.Empty).Where(n => !string.IsNullOrEmpty(n)).ToList(),
            VariantCount = root.Products.Count
        };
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
                pricesIncludeTax = displayCtx.DisplayPricesIncTax;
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

        var decimalPlaces = currencyService.GetDecimalPlaces(targetCurrency);
        return new PricingContext(
            storeCurrency,
            targetCurrency,
            currencySymbol,
            decimalPlaces,
            requestedCountryCode,
            pricesIncludeTax,
            storePricesIncludeTax,
            showStockLevels);
    }

    private sealed record PricingContext(
        string StoreCurrencyCode,
        string TargetCurrencyCode,
        string CurrencySymbol,
        int DecimalPlaces,
        string? CountryCode,
        bool PricesIncludeTax,
        bool StorePricesIncludeTax,
        bool ShowStockLevels);
}
