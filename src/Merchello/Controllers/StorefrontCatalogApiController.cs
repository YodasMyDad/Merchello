using System.Globalization;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Storefront.Services.Parameters;
using Merchello.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Umbraco.Cms.Api.Common.Attributes;
using Umbraco.Cms.Core.Media;
using Umbraco.Cms.Core.PropertyEditors;
using Umbraco.Cms.Core.PublishedCache;
using Umbraco.Cms.Core.Services;

namespace Merchello.Controllers;

/// <summary>
/// Public Headless Storefront Catalog &amp; Search API for SPA / Next.js / Nuxt / Astro / mobile storefronts (P5.4).
/// Honors <c>X-Merchello-Store</c>, <c>Accept-Language</c>, Market pricing, published lifecycle visibility,
/// per-IP rate limiting, and optional store-level <c>X-Merchello-Api-Key</c> authentication.
/// </summary>
[ApiController]
[Route("api/merchello/storefront/catalog")]
[ApiExplorerSettings(GroupName = Core.Constants.StorefrontApiName)]
[MapToApi(Core.Constants.StorefrontApiName)]
public class StorefrontCatalogApiController(
    IStorefrontCatalogService catalogService,
    IRateLimiter? rateLimiter = null,
    IPublishedMediaCache? mediaCache = null,
    IMediaService? mediaService = null,
    MediaUrlGeneratorCollection? mediaUrlGenerators = null) : ControllerBase
{
    private const string ApiKeyHeaderName = "X-Merchello-Api-Key";
    private static readonly TimeSpan RateLimitWindow = TimeSpan.FromMinutes(1);
    private const int MaxRequestsPerMinute = 120;

    [HttpGet("products")]
    [ProducesResponseType<CatalogProductPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetProducts(
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        [FromQuery] string? q = null,
        [FromQuery] Guid? collectionId = null,
        [FromQuery] Guid? productTypeId = null,
        [FromQuery] string? productTypeAlias = null,
        [FromQuery] List<Guid>? filterIds = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] bool? inStockOnly = null,
        [FromQuery] string sortBy = "name-asc",
        [FromQuery] string? culture = null,
        [FromQuery] string? currency = null,
        [FromQuery] string? country = null,
        CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");

        var result = await catalogService.GetProductsAsync(new CatalogQueryParameters
        {
            Page = page,
            PageSize = pageSize,
            Query = q,
            CollectionId = collectionId,
            ProductTypeId = productTypeId,
            ProductTypeAlias = productTypeAlias,
            FilterIds = filterIds,
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            InStockOnly = inStockOnly,
            SortBy = sortBy,
            Culture = ResolveCulture(culture),
            CurrencyCode = currency,
            CountryCode = country
        }, ct);

        ResolveSummaryImageUrls(result?.Items);
        return Ok(result);
    }

    [HttpGet("products/{*slugOrId}")]
    [ProducesResponseType<CatalogProductDetailDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetProduct(
        string slugOrId,
        [FromQuery] string? culture = null,
        [FromQuery] string? currency = null,
        [FromQuery] string? country = null,
        CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");

        var product = await catalogService.GetProductAsync(slugOrId, ResolveCulture(culture), currency, country, ct);
        if (product == null)
        {
            return NotFound();
        }

        ResolveDetailImageUrls(product);
        return Ok(product);
    }

    [HttpGet("collections")]
    [ProducesResponseType<List<CatalogCollectionDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetCollections([FromQuery] string? culture = null, CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");
        var collections = await catalogService.GetCollectionsAsync(ResolveCulture(culture), ct);
        return Ok(CloneWithResolvedCollectionImageUrls(collections));
    }

    [HttpGet("collections/{slug}")]
    [ProducesResponseType<CatalogCollectionDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetCollection(
        string slug,
        [FromQuery] string? culture = null,
        CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");

        var collection = await catalogService.GetCollectionAsync(slug, ResolveCulture(culture), ct);
        if (collection == null)
        {
            return NotFound();
        }

        return Ok(CloneWithResolvedCollectionImageUrl(collection));
    }

    [HttpGet("collections/{slug}/products")]
    [ProducesResponseType<CatalogProductPageDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetCollectionProducts(
        string slug,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        [FromQuery] string? q = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] bool? inStockOnly = null,
        [FromQuery] string? sortBy = null,
        [FromQuery] string? culture = null,
        [FromQuery] string? currency = null,
        [FromQuery] string? country = null,
        [FromQuery] Guid? productTypeId = null,
        [FromQuery] string? productTypeAlias = null,
        CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");

        var result = await catalogService.GetCollectionProductsAsync(slug, new CatalogQueryParameters
        {
            Page = page,
            PageSize = pageSize,
            Query = q,
            ProductTypeId = productTypeId,
            ProductTypeAlias = productTypeAlias,
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            InStockOnly = inStockOnly,
            SortBy = string.IsNullOrWhiteSpace(sortBy) ? "default" : sortBy,
            Culture = ResolveCulture(culture),
            CurrencyCode = currency,
            CountryCode = country
        }, ct);

        if (result == null)
        {
            return NotFound();
        }

        ResolveSummaryImageUrls(result.Items);
        return Ok(result);
    }

    [HttpGet("product-types")]
    [ProducesResponseType<List<CatalogProductTypeDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetProductTypes(CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");
        return Ok(await catalogService.GetProductTypesAsync(ct));
    }

    [HttpGet("filters")]
    [ProducesResponseType<List<CatalogFilterGroupDto>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> GetFilters([FromQuery] string? culture = null, CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");
        return Ok(await catalogService.GetFiltersAsync(ResolveCulture(culture), ct));
    }

    [HttpGet("search")]
    [ProducesResponseType<CatalogSearchResultDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Search(
        [FromQuery] string? q = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 24,
        [FromQuery] Guid? collectionId = null,
        [FromQuery] Guid? productTypeId = null,
        [FromQuery] List<Guid>? filterIds = null,
        [FromQuery] decimal? minPrice = null,
        [FromQuery] decimal? maxPrice = null,
        [FromQuery] bool? inStockOnly = null,
        [FromQuery] string sortBy = "relevance",
        [FromQuery] string? culture = null,
        [FromQuery] string? currency = null,
        [FromQuery] string? country = null,
        CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");

        var result = await catalogService.SearchAsync(new CatalogQueryParameters
        {
            Query = q,
            Page = page,
            PageSize = pageSize,
            CollectionId = collectionId,
            ProductTypeId = productTypeId,
            FilterIds = filterIds,
            MinPrice = minPrice,
            MaxPrice = maxPrice,
            InStockOnly = inStockOnly,
            SortBy = sortBy,
            Culture = ResolveCulture(culture),
            CurrencyCode = currency,
            CountryCode = country
        }, ct);

        ResolveSummaryImageUrls(result?.Items);
        return Ok(result);
    }

    [HttpGet("search/suggest")]
    [ProducesResponseType<List<string>>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status429TooManyRequests)]
    public async Task<IActionResult> Suggest(
        [FromQuery] string q,
        [FromQuery] int maxResults = 8,
        [FromQuery] string? culture = null,
        CancellationToken ct = default)
    {
        if (CheckRateLimit() is { } rateLimitResult) return rateLimitResult;
        if (!await IsAuthorizedAsync(ct)) return Unauthorized("Valid X-Merchello-Api-Key header is required.");
        return Ok(await catalogService.SuggestAsync(q ?? string.Empty, maxResults, ResolveCulture(culture), ct));
    }

    private List<CatalogCollectionDto> CloneWithResolvedCollectionImageUrls(IEnumerable<CatalogCollectionDto>? collections)
    {
        if (collections == null)
        {
            return [];
        }

        return collections.Select(CloneWithResolvedCollectionImageUrl).ToList();
    }

    private CatalogCollectionDto CloneWithResolvedCollectionImageUrl(CatalogCollectionDto collection)
    {
        var raw = collection.ImageUrl ?? collection.ImageMediaKey?.ToString();
        var resolvedUrl = !string.IsNullOrWhiteSpace(raw)
            ? StorefrontMediaUrlResolver.Resolve(
                raw,
                mediaCache,
                mediaService,
                mediaUrlGenerators,
                width: 900)
            : collection.ImageUrl;

        return new CatalogCollectionDto
        {
            Id = collection.Id,
            Name = collection.Name,
            Slug = collection.Slug,
            Description = collection.Description,
            ImageMediaKey = collection.ImageMediaKey,
            ImageUrl = resolvedUrl,
            PageTitle = collection.PageTitle,
            MetaDescription = collection.MetaDescription,
            NoIndex = collection.NoIndex,
            DefaultSortOrder = collection.DefaultSortOrder,
            CollectionType = collection.CollectionType,
            ProductCount = collection.ProductCount
        };
    }

    private void ResolveSummaryImageUrls(IEnumerable<CatalogProductSummaryDto>? items)
    {
        if (items == null)
        {
            return;
        }

        foreach (var item in items)
        {
            if (!string.IsNullOrWhiteSpace(item.ImageUrl))
            {
                item.ImageUrl = StorefrontMediaUrlResolver.Resolve(
                    item.ImageUrl,
                    mediaCache,
                    mediaService,
                    mediaUrlGenerators,
                    width: 600,
                    height: 600);
            }
        }
    }

    private void ResolveDetailImageUrls(CatalogProductDetailDto product)
    {
        if (product.RootImages is { Count: > 0 })
        {
            product.RootImages = product.RootImages
                .Select(img => StorefrontMediaUrlResolver.Resolve(img, mediaCache, mediaService, mediaUrlGenerators, width: 900))
                .Where(url => !string.IsNullOrEmpty(url))
                .Cast<string>()
                .ToList();
        }

        if (product.Variants is { Count: > 0 })
        {
            foreach (var variant in product.Variants)
            {
                if (variant.Images is { Count: > 0 })
                {
                    variant.Images = variant.Images
                        .Select(img => StorefrontMediaUrlResolver.Resolve(img, mediaCache, mediaService, mediaUrlGenerators, width: 900))
                        .Where(url => !string.IsNullOrEmpty(url))
                        .Cast<string>()
                        .ToList();
                }

                if (variant.BundleComponents is { Count: > 0 })
                {
                    foreach (var component in variant.BundleComponents)
                    {
                        if (!string.IsNullOrWhiteSpace(component.ImageUrl))
                        {
                            component.ImageUrl = StorefrontMediaUrlResolver.Resolve(
                                component.ImageUrl,
                                mediaCache,
                                mediaService,
                                mediaUrlGenerators,
                                width: 120,
                                height: 120);
                        }
                    }
                }
            }
        }
    }

    private IActionResult? CheckRateLimit()
    {
        if (rateLimiter == null)
        {
            return null;
        }

        var ip = HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        var result = rateLimiter.TryAcquire($"storefront-catalog:{ip}", MaxRequestsPerMinute, RateLimitWindow);
        if (result.IsAllowed)
        {
            return null;
        }

        if (result.RetryAfter.HasValue && Response != null)
        {
            var retrySeconds = Math.Max(1, (int)Math.Ceiling(result.RetryAfter.Value.TotalSeconds));
            Response.Headers.RetryAfter = retrySeconds.ToString(CultureInfo.InvariantCulture);
        }

        return StatusCode(
            StatusCodes.Status429TooManyRequests,
            new { error = "Too many catalog requests. Please wait a moment and try again." });
    }

    private Task<bool> IsAuthorizedAsync(CancellationToken ct)
    {
        var headerVal = Request?.Headers.TryGetValue(ApiKeyHeaderName, out var vals) == true
            ? vals.FirstOrDefault()
            : null;
        return catalogService.IsAuthorizedRequestAsync(headerVal, ct);
    }

    private string? ResolveCulture(string? explicitCulture)
    {
        if (!string.IsNullOrWhiteSpace(explicitCulture))
        {
            var trimmed = explicitCulture.Trim();
            return IsValidBcp47Culture(trimmed) ? trimmed : null;
        }

        var acceptLanguage = Request?.Headers.AcceptLanguage.ToString();
        if (string.IsNullOrWhiteSpace(acceptLanguage))
        {
            return null;
        }

        if (Microsoft.Net.Http.Headers.StringWithQualityHeaderValue.TryParseList(
                acceptLanguage.Split(',', StringSplitOptions.RemoveEmptyEntries),
                out var parsed) &&
            parsed.Count > 0)
        {
            var best = parsed
                .Where(p => p.Value.HasValue &&
                            !string.IsNullOrWhiteSpace(p.Value.Value) &&
                            p.Value.Value.Trim() != "*" &&
                            (p.Quality ?? 1.0) > 0.0)
                .OrderByDescending(p => p.Quality ?? 1.0)
                .FirstOrDefault();

            if (best?.Value.HasValue == true)
            {
                var candidate = best.Value.Value.Trim();
                return IsValidBcp47Culture(candidate) ? candidate : null;
            }
        }

        var primary = acceptLanguage.Split(',')[0].Split(';')[0].Trim();
        return string.IsNullOrWhiteSpace(primary) || primary == "*" || !IsValidBcp47Culture(primary)
            ? null
            : primary;
    }

    private static bool IsValidBcp47Culture(string culture)
    {
        if (culture.Length is < 2 or > 20)
        {
            return false;
        }

        var segments = culture.Split('-');
        if (segments.Length is < 1 or > 3)
        {
            return false;
        }

        var primary = segments[0];
        if (primary.Length is < 2 or > 3 || !primary.All(char.IsAsciiLetter))
        {
            return false;
        }

        for (var i = 1; i < segments.Length; i++)
        {
            var seg = segments[i];
            if (seg.Length is < 2 or > 8 || !seg.All(char.IsAsciiLetterOrDigit))
            {
                return false;
            }
        }

        return true;
    }
}
