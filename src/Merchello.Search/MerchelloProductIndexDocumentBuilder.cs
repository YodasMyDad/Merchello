using System.Text.RegularExpressions;
using Merchello.Core.Localization.Models;
using Merchello.Core.Products.Extensions;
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
        int featuredSortOrder,
        IReadOnlyCollection<Guid>? assignedStoreIds = null)
    {
        ArgumentNullException.ThrowIfNull(root);

        // Emit exactly one invariant document per ProductRoot so providers like Examine never
        // match both invariant + culture-variant documents and return 2x hits, totals, or facet counts.
        var variations = new List<Variation> { new(null, null) };
        var fields = new List<IndexField>();

        // Always index canonical root ID as keyword
        fields.Add(new IndexField(
            MerchelloSearchFieldNames.ProductRootId,
            new IndexValue { Keywords = [root.Id.ToString("D")] },
            Culture: null,
            Segment: null));

        // Multi-store catalog assignments (single KeywordFilter eliminates 512-ID limits & facet/suggestion leaks)
        if (assignedStoreIds is { Count: > 0 })
        {
            var storeKeywords = assignedStoreIds
                .Where(id => id != Guid.Empty)
                .Select(id => id.ToString("D"))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (storeKeywords.Length > 0)
            {
                fields.Add(new IndexField(
                    MerchelloSearchFieldNames.StoreIds,
                    new IndexValue { Keywords = storeKeywords },
                    Culture: null,
                    Segment: null));
            }
        }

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

        // Facet & filter keywords (always emit sentinel when empty so Examine SortedSetDocValues facet dimensions exist)
        fields.Add(new IndexField(
            MerchelloSearchFieldNames.ProductTypeId,
            new IndexValue
            {
                Keywords = root.ProductTypeId != Guid.Empty
                    ? [root.ProductTypeId.ToString("D")]
                    : [MerchelloSearchConstants.EmptyFacetSentinel]
            },
            Culture: null,
            Segment: null));

        var collectionIds = root.Collections
            .Select(c => c.Id.ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        fields.Add(new IndexField(
            MerchelloSearchFieldNames.CollectionIds,
            new IndexValue
            {
                Keywords = collectionIds.Length > 0 ? collectionIds : [MerchelloSearchConstants.EmptyFacetSentinel]
            },
            Culture: null,
            Segment: null));

        var filterIds = root.Products
            .SelectMany(p => p.Filters)
            .Select(f => f.Id.ToString("D"))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        fields.Add(new IndexField(
            MerchelloSearchFieldNames.FilterIds,
            new IndexValue
            {
                Keywords = filterIds.Length > 0 ? filterIds : [MerchelloSearchConstants.EmptyFacetSentinel]
            },
            Culture: null,
            Segment: null));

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
        var nowUtc = DateTime.UtcNow;
        var prices = root.Products.Select(p => p.GetEffectiveSalePricing(nowUtc).EffectivePrice).ToList();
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
        var normalizedCreatedUtc = createdUtc.Kind == DateTimeKind.Local
            ? createdUtc.ToUniversalTime()
            : DateTime.SpecifyKind(createdUtc, DateTimeKind.Utc);
        var createdOffset = new DateTimeOffset(normalizedCreatedUtc, TimeSpan.Zero);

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

        // Multi-language searchable text indexed into invariant fields so every translated product
        // matches full-text search at Tier-1/Standard relevance without duplicating Lucene documents.
        if (translations is { Count: > 0 })
        {
            var localizedNames = new List<string>();
            var localizedDescriptions = new List<string>();
            var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenDescriptions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (!string.IsNullOrWhiteSpace(root.RootName))
            {
                seenNames.Add(root.RootName.Trim());
            }

            foreach (var translation in translations)
            {
                if (string.IsNullOrWhiteSpace(translation.Culture))
                {
                    continue;
                }

                if (!string.IsNullOrWhiteSpace(translation.RootName))
                {
                    var localizedName = translation.RootName.Trim();
                    if (seenNames.Add(localizedName))
                    {
                        localizedNames.Add(localizedName);
                    }
                }

                var localizedDesc = StripHtml(translation.Description);
                if (!string.IsNullOrWhiteSpace(localizedDesc) && seenDescriptions.Add(localizedDesc))
                {
                    localizedDescriptions.Add(localizedDesc);
                }
            }

            if (localizedNames.Count > 0)
            {
                fields.Add(new IndexField(
                    MerchelloSearchFieldNames.LocalizedNames,
                    new IndexValue { TextsR1 = localizedNames.ToArray() },
                    Culture: null,
                    Segment: null));
            }

            if (localizedDescriptions.Count > 0)
            {
                fields.Add(new IndexField(
                    MerchelloSearchFieldNames.LocalizedDescriptions,
                    new IndexValue { Texts = localizedDescriptions.ToArray() },
                    Culture: null,
                    Segment: null));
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
