using System.Text.RegularExpressions;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Providers.BuiltIn;
using Umbraco.Cms.Search.Core.Models.Indexing;

namespace Merchello.Search;

/// <summary>
/// Builds <c>Umbraco.Cms.Search.Core</c> <see cref="Variation"/> and <see cref="IndexField"/> payloads
/// from a Merchello <see cref="ProductRoot"/>, preserving store-currency pricing, localized text fields,
/// warehouse availability sentinels, and merchandising sort metrics.
/// </summary>
public sealed partial class MerchelloProductIndexDocumentBuilder
{
    [GeneratedRegex("<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    /// <summary>
    /// Builds variations and index fields for a single published <see cref="ProductRoot"/>.
    /// Prices are ALWAYS indexed in store currency (never display currency).
    /// </summary>
    public (IReadOnlyList<Variation> Variations, IReadOnlyList<IndexField> Fields) Build(
        ProductRoot root,
        IReadOnlyList<ProductRootTranslation>? translations,
        IReadOnlyDictionary<Guid, HashSet<Guid>> explodedBundleInStockWarehouses,
        int salesCount,
        double? averageRating,
        int reviewCount,
        int featuredSortOrder)
    {
        ArgumentNullException.ThrowIfNull(root);

        var variations = new List<Variation> { new(null, null) };
        var fields = new List<IndexField>();

        // Always index canonical root ID as keyword for store catalog allow-list filtering
        fields.Add(new IndexField(
            MerchelloSearchFieldNames.ProductRootId,
            new IndexValue { Keywords = [root.Id.ToString("D")] },
            Culture: null,
            Segment: null));

        // Relevance Tier 1: Name & SKUs
        if (!string.IsNullOrWhiteSpace(root.RootName))
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.Name,
                new IndexValue { TextsR1 = [root.RootName.Trim()] },
                Culture: null,
                Segment: null));
        }

        var skus = root.Products
            .SelectMany(p => new[] { p.Sku, p.Gtin, p.SupplierSku })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .Select(s => s!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (skus.Length > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.Sku,
                new IndexValue { TextsR1 = skus, Keywords = skus },
                Culture: null,
                Segment: null));
        }

        // Relevance Tier 2: Variant names, Vendor, Tags
        var variantNames = root.Products
            .Where(p => !string.IsNullOrWhiteSpace(p.Name))
            .Select(p => p.Name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (variantNames.Length > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.VariantNames,
                new IndexValue { TextsR2 = variantNames },
                Culture: null,
                Segment: null));
        }

        if (!string.IsNullOrWhiteSpace(root.Vendor))
        {
            var vendor = root.Vendor.Trim();
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.Vendor,
                new IndexValue { TextsR2 = [vendor], Keywords = [vendor] },
                Culture: null,
                Segment: null));
        }

        var tags = root.ProductRootTags
            .Where(rt => rt.ProductTag != null && !string.IsNullOrWhiteSpace(rt.ProductTag.Name))
            .Select(rt => rt.ProductTag.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (tags.Length > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.Tags,
                new IndexValue { TextsR2 = tags, Keywords = tags },
                Culture: null,
                Segment: null));
        }

        // Relevance Tier 3: Product Type & Collection Names
        if (!string.IsNullOrWhiteSpace(root.ProductType?.Name))
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.ProductTypeName,
                new IndexValue { TextsR3 = [root.ProductType.Name.Trim()] },
                Culture: null,
                Segment: null));
        }

        var collectionNames = root.Collections
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .Select(c => c.Name!.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (collectionNames.Length > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.CollectionNames,
                new IndexValue { TextsR3 = collectionNames },
                Culture: null,
                Segment: null));
        }

        // Standard relevance: Description (stripped of HTML)
        var plainDescription = StripHtml(root.Description);
        if (!string.IsNullOrWhiteSpace(plainDescription))
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.Description,
                new IndexValue { Texts = [plainDescription] },
                Culture: null,
                Segment: null));
        }

        // Facet & filter keywords
        if (root.ProductTypeId != Guid.Empty)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.ProductTypeId,
                new IndexValue { Keywords = [root.ProductTypeId.ToString("D")] },
                Culture: null,
                Segment: null));
        }

        var collectionIds = root.Collections
            .Select(c => c.Id.ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (collectionIds.Length > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.CollectionIds,
                new IndexValue { Keywords = collectionIds },
                Culture: null,
                Segment: null));
        }

        var filterIds = root.Products
            .SelectMany(p => p.Filters)
            .Select(f => f.Id.ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (filterIds.Length > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.FilterIds,
                new IndexValue { Keywords = filterIds },
                Culture: null,
                Segment: null));
        }

        // Availability & warehouse scoping keywords
        SearchBundleAvailabilityHelper.CollectRootAvailability(
            root,
            explodedBundleInStockWarehouses,
            out var hasNoWarehousesUnrestrictedInStock,
            out var inStockWarehouseIds);

        var availabilityKeywords = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var isDigitalEffective = root.IsDigitalProduct ||
            inStockWarehouseIds.Contains(SearchBundleAvailabilityHelper.DigitalOnlyBundleSentinel);

        if (isDigitalEffective)
        {
            availabilityKeywords.Add(MerchelloSearchConstants.DigitalSentinel);
            availabilityKeywords.Add(MerchelloSearchConstants.InStockAnySentinel);
        }

        if (hasNoWarehousesUnrestrictedInStock || inStockWarehouseIds.Count > 0)
        {
            availabilityKeywords.Add(MerchelloSearchConstants.InStockAnySentinel);
        }

        foreach (var warehouseId in inStockWarehouseIds)
        {
            if (warehouseId != SearchBundleAvailabilityHelper.DigitalOnlyBundleSentinel)
            {
                availabilityKeywords.Add(warehouseId.ToString("D"));
            }
        }

        if (availabilityKeywords.Count > 0)
        {
            fields.Add(new IndexField(
                MerchelloSearchFieldNames.InStockWarehouses,
                new IndexValue { Keywords = availabilityKeywords.ToArray() },
                Culture: null,
                Segment: null));
        }

        // Store-currency prices (strictly base/store currency; never display currency)
        var prices = root.Products.Select(p => p.Price).ToList();
        var minPrice = prices.Count > 0 ? prices.Min() : 0m;
        var maxPrice = prices.Count > 0 ? prices.Max() : 0m;

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.MinPrice,
            new IndexValue { Decimals = [minPrice] },
            Culture: null,
            Segment: null));

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.MaxPrice,
            new IndexValue { Decimals = [maxPrice] },
            Culture: null,
            Segment: null));

        // Merchandising sort metrics
        var createdUtc = root.Products.Count > 0
            ? root.Products.Min(p => p.DateCreated)
            : DateTime.UtcNow;
        var createdOffset = createdUtc.Kind == DateTimeKind.Utc
            ? new DateTimeOffset(createdUtc, TimeSpan.Zero)
            : new DateTimeOffset(createdUtc.ToUniversalTime(), TimeSpan.Zero);

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.DateCreated,
            new IndexValue { DateTimeOffsets = [createdOffset] },
            Culture: null,
            Segment: null));

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.SalesCount,
            new IndexValue { Integers = [Math.Max(0, salesCount)] },
            Culture: null,
            Segment: null));

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.AverageRating,
            new IndexValue { Decimals = [averageRating.HasValue ? Math.Round((decimal)averageRating.Value, 4) : 0m] },
            Culture: null,
            Segment: null));

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.ReviewCount,
            new IndexValue { Integers = [Math.Max(0, reviewCount)] },
            Culture: null,
            Segment: null));

        fields.Add(new IndexField(
            MerchelloSearchFieldNames.FeaturedOrder,
            new IndexValue { Integers = [featuredSortOrder] },
            Culture: null,
            Segment: null));

        // Multi-language variations (ProductRootTranslation)
        if (translations is { Count: > 0 })
        {
            var seenCultures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var translation in translations)
            {
                if (string.IsNullOrWhiteSpace(translation.Culture))
                {
                    continue;
                }

                var culture = translation.Culture.Trim();
                if (!seenCultures.Add(culture))
                {
                    continue;
                }

                variations.Add(new Variation(culture, null));

                var localizedName = !string.IsNullOrWhiteSpace(translation.RootName)
                    ? translation.RootName.Trim()
                    : root.RootName?.Trim();
                if (!string.IsNullOrWhiteSpace(localizedName))
                {
                    fields.Add(new IndexField(
                        MerchelloSearchFieldNames.Name,
                        new IndexValue { TextsR1 = [localizedName] },
                        Culture: culture,
                        Segment: null));
                }

                var localizedDesc = StripHtml(translation.Description);
                if (!string.IsNullOrWhiteSpace(localizedDesc))
                {
                    fields.Add(new IndexField(
                        MerchelloSearchFieldNames.Description,
                        new IndexValue { Texts = [localizedDesc] },
                        Culture: culture,
                        Segment: null));
                }
            }
        }

        return (variations, fields);
    }

    private static string? StripHtml(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var stripped = HtmlTagRegex().Replace(value, " ").Trim();
        return string.IsNullOrWhiteSpace(stripped) ? null : stripped;
    }
}
