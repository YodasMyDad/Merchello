using Merchello.Core.Storefront.Dtos.Catalog;
using Merchello.Core.Storefront.Services.Parameters;

namespace Merchello.Core.Storefront.Services.Interfaces;

/// <summary>
/// Public Headless Storefront Catalog API service (P5.4).
/// Enforces published-only visibility, multi-store context, multi-language localization,
/// Market / Price List resolution, and optional store-level API key authentication.
/// </summary>
public interface IStorefrontCatalogService
{
    Task<bool> IsAuthorizedRequestAsync(string? apiKeyHeader, CancellationToken ct = default);

    Task<CatalogProductPageDto> GetProductsAsync(CatalogQueryParameters parameters, CancellationToken ct = default);

    Task<CatalogProductDetailDto?> GetProductAsync(
        string slugOrId,
        string? culture = null,
        string? currencyCode = null,
        string? countryCode = null,
        CancellationToken ct = default);

    Task<List<CatalogCollectionDto>> GetCollectionsAsync(CancellationToken ct = default);

    Task<List<CatalogCollectionDto>> GetCollectionsAsync(string? culture, CancellationToken ct = default) =>
        GetCollectionsAsync(ct);

    Task<CatalogCollectionDto?> GetCollectionAsync(
        string collectionSlugOrId,
        string? culture = null,
        CancellationToken ct = default) =>
        Task.FromResult<CatalogCollectionDto?>(null);

    Task<CatalogProductPageDto?> GetCollectionProductsAsync(
        string collectionSlugOrId,
        CatalogQueryParameters parameters,
        CancellationToken ct = default);

    Task<List<CatalogProductTypeDto>> GetProductTypesAsync(CancellationToken ct = default);

    Task<List<CatalogFilterGroupDto>> GetFiltersAsync(CancellationToken ct = default);

    Task<List<CatalogFilterGroupDto>> GetFiltersAsync(string? culture, CancellationToken ct = default) =>
        GetFiltersAsync(ct);

    Task<CatalogSearchResultDto> SearchAsync(CatalogQueryParameters parameters, CancellationToken ct = default);

    Task<List<string>> SuggestAsync(
        string prefix,
        int maxResults = 8,
        string? culture = null,
        CancellationToken ct = default);
}
