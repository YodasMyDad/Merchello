using Merchello.Core.Localization.Dtos;
using Merchello.Core.Localization.Models;
using Merchello.Core.Shared.Models;

namespace Merchello.Core.Localization.Services.Interfaces;

/// <summary>
/// Manages per-culture catalog, shipping, and email translations backed by Umbraco's configured languages (P4.3).
/// </summary>
public interface ICatalogLocalizationService
{
    Task<LanguagesOverviewDto> GetConfiguredLanguagesAsync(CancellationToken ct = default);

    Task<ProductRootTranslationDto?> GetProductRootTranslationAsync(
        Guid productRootId,
        string culture,
        CancellationToken ct = default);

    Task<List<string>> GetTranslatedCulturesForProductRootAsync(
        Guid productRootId,
        CancellationToken ct = default);

    Task<CrudResult<ProductRootTranslationDto>> SaveProductRootTranslationAsync(
        ProductRootTranslationDto dto,
        CancellationToken ct = default);

    Task<Guid?> ResolveProductRootIdByLocalizedUrlAsync(
        string? culture,
        string rootUrl,
        CancellationToken ct = default);

    Task<List<ProductAlternateUrl>> GetAlternateUrlsForProductRootAsync(
        Guid productRootId,
        string? defaultRootUrl,
        CancellationToken ct = default);

    Task<SimpleEntityTranslationDto?> GetCollectionTranslationAsync(Guid collectionId, string culture, CancellationToken ct = default);

    async Task<Dictionary<Guid, SimpleEntityTranslationDto>> GetCollectionTranslationsAsync(
        IEnumerable<Guid> collectionIds,
        string culture,
        CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, SimpleEntityTranslationDto>();
        foreach (var id in collectionIds.Distinct())
        {
            var translation = await GetCollectionTranslationAsync(id, culture, ct);
            if (translation != null)
            {
                result[id] = translation;
            }
        }

        return result;
    }

    Task<CrudResult<SimpleEntityTranslationDto>> SaveCollectionTranslationAsync(SimpleEntityTranslationDto dto, CancellationToken ct = default);

    Task<SimpleEntityTranslationDto?> GetFilterTranslationAsync(Guid filterId, string culture, CancellationToken ct = default);
    Task<CrudResult<SimpleEntityTranslationDto>> SaveFilterTranslationAsync(SimpleEntityTranslationDto dto, CancellationToken ct = default);

    Task<SimpleEntityTranslationDto?> GetShippingOptionTranslationAsync(Guid shippingOptionId, string culture, CancellationToken ct = default);
    Task<CrudResult<SimpleEntityTranslationDto>> SaveShippingOptionTranslationAsync(SimpleEntityTranslationDto dto, CancellationToken ct = default);

    Task<EmailConfigurationTranslationDto?> GetEmailTranslationAsync(Guid emailConfigurationId, string? culture, CancellationToken ct = default);
    Task<CrudResult<EmailConfigurationTranslationDto>> SaveEmailTranslationAsync(EmailConfigurationTranslationDto dto, CancellationToken ct = default);
}
