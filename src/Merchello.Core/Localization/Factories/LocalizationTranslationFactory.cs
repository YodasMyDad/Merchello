using Merchello.Core.Localization.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Factories;

public class LocalizationTranslationFactory
{
    public static string NormalizeCulture(string culture) =>
        string.IsNullOrWhiteSpace(culture) ? string.Empty : culture.Trim();

    public ProductRootTranslation CreateProductRootTranslation(Guid productRootId, string culture) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductRootId = productRootId,
            Culture = NormalizeCulture(culture),
            DateUpdatedUtc = DateTime.UtcNow
        };

    public ProductOptionTranslation CreateProductOptionTranslation(Guid productRootId, Guid productOptionId, string culture, string? name) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductRootId = productRootId,
            ProductOptionId = productOptionId,
            Culture = NormalizeCulture(culture),
            Name = name,
            DateUpdatedUtc = DateTime.UtcNow
        };

    public ProductOptionValueTranslation CreateProductOptionValueTranslation(
        Guid productRootId,
        Guid productOptionValueId,
        string culture,
        string? name,
        string? fullName) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductRootId = productRootId,
            ProductOptionValueId = productOptionValueId,
            Culture = NormalizeCulture(culture),
            Name = name,
            FullName = fullName,
            DateUpdatedUtc = DateTime.UtcNow
        };

    public ProductCollectionTranslation CreateCollectionTranslation(Guid collectionId, string culture, string? name) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductCollectionId = collectionId,
            Culture = NormalizeCulture(culture),
            Name = name,
            DateUpdatedUtc = DateTime.UtcNow
        };

    public ProductFilterTranslation CreateFilterTranslation(Guid filterId, string culture, string? name) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            ProductFilterId = filterId,
            Culture = NormalizeCulture(culture),
            Name = name,
            DateUpdatedUtc = DateTime.UtcNow
        };

    public ShippingOptionTranslation CreateShippingOptionTranslation(Guid shippingOptionId, string culture, string? name) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            ShippingOptionId = shippingOptionId,
            Culture = NormalizeCulture(culture),
            Name = name,
            DateUpdatedUtc = DateTime.UtcNow
        };

    public EmailConfigurationTranslation CreateEmailTranslation(Guid emailConfigurationId, string culture) =>
        new()
        {
            Id = GuidExtensions.NewSequentialGuid,
            EmailConfigurationId = emailConfigurationId,
            Culture = NormalizeCulture(culture),
            DateUpdatedUtc = DateTime.UtcNow
        };
}
