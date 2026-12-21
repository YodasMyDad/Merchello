using Merchello.Core.Localization.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Localization.Factories;

public class LocalizationTranslationFactory
{
    public const int MaxCultureLength = 20;

    public static string NormalizeCulture(string culture)
    {
        if (string.IsNullOrWhiteSpace(culture))
        {
            return string.Empty;
        }

        var replaced = culture.Trim().Replace('_', '-');
        if (replaced.Length > MaxCultureLength)
        {
            return string.Empty;
        }

        var parts = replaced.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            return string.Empty;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (!part.All(char.IsLetterOrDigit))
            {
                return string.Empty;
            }

            if (i == 0)
            {
                parts[i] = part.ToLowerInvariant();
            }
            else if (part.Length == 4 && part.All(char.IsLetter))
            {
                // ISO 15924 script subtag (e.g., Hant, Hans, Latn)
                parts[i] = char.ToUpperInvariant(part[0]) + part[1..].ToLowerInvariant();
            }
            else if ((part.Length == 2 && part.All(char.IsLetter)) || (part.Length == 3 && part.All(char.IsDigit)))
            {
                // ISO 3166-1 alpha-2 or UN M.49 numeric region subtag (e.g., DK, GB, US, 419)
                parts[i] = part.ToUpperInvariant();
            }
            else
            {
                parts[i] = part.ToLowerInvariant();
            }
        }

        var canonical = string.Join('-', parts);
        return canonical.Length <= MaxCultureLength ? canonical : string.Empty;
    }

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
