using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// Decides which existing variants go on when variant options are added to or removed from a product, so that they
/// keep their ID, SKU, GTIN, price, stock and every other setting.
/// </summary>
internal static class VariantCombinationPlanner
{
    /// <summary>
    /// Matches the existing variants with the new combinations. A variant goes on as the first combination that has all
    /// the option values it still has. When a removed option made several variants equal, the default one goes on, or
    /// else the first by name. A variant with a deleted option value does not go on.
    /// </summary>
    /// <param name="assignments">Combinations for which the caller decided. They go before the usual rule.</param>
    public static List<VariantCombination> Plan(
        IReadOnlyCollection<Product> variants,
        VariantOptionSnapshot before,
        IReadOnlyCollection<ProductOption> variantOptions,
        List<List<ProductOptionValue>> combinations,
        Func<string, string> createUrl,
        IReadOnlyList<(HashSet<Guid> ValueIds, Guid? VariantId)> assignments)
    {
        var currentValueIds = variantOptions.SelectMany(o => o.ProductOptionValues).Select(v => v.Id).ToHashSet();
        var deletedValueIds = before.GetDeletedValueIds(variantOptions);
        var candidates = variants
            .Select(v => (Variant: v, ValueIds: ParseKey(v.VariantOptionsKey)))
            .Where(c => !c.ValueIds.Any(deletedValueIds.Contains))
            .Select(c => (c.Variant, ValueIds: c.ValueIds.Where(currentValueIds.Contains).Order().ToList()))
            .OrderByDescending(c => c.Variant.Default)
            .ThenBy(c => c.Variant.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Variant.Id)
            .ToList();

        var valueIdsByCombination = combinations.Select(c => c.Select(v => v.Id).ToHashSet()).ToList();
        var urls = combinations.Select(c => createUrl(c.GenerateVariantKeyName().Name)).ToList();
        var existing = new Product?[combinations.Count];
        HashSet<int> decided = [];
        foreach (var (valueIds, variantId) in assignments)
        {
            var index = valueIdsByCombination.FindIndex(c => c.SetEquals(valueIds));
            if (index >= 0 && decided.Add(index))
            {
                existing[index] = variants.FirstOrDefault(v => v.Id == variantId && !existing.Contains(v));
            }
        }

        foreach (var (variant, valueIds) in candidates.Where(c => !existing.Contains(c.Variant)).DistinctBy(c => string.Join(",", c.ValueIds)).ToList())
        {
            // An option that was removed earlier and is added again gives the variant its old combination back
            var match = Enumerable.Range(0, combinations.Count)
                .Where(i => existing[i] == null && !decided.Contains(i) && valueIdsByCombination[i].IsSupersetOf(valueIds))
                .OrderByDescending(i => string.Equals(urls[i], variant.Url, StringComparison.OrdinalIgnoreCase))
                .Select(i => (int?)i)
                .FirstOrDefault();
            if (match is { } index)
            {
                existing[index] = variant;
            }
        }

        var defaultVariant = variants.FirstOrDefault(v => v.Default) ?? variants.FirstOrDefault();
        return combinations
            .Select((values, i) => new VariantCombination(
                values,
                existing[i],
                candidates.Where(c => valueIdsByCombination[i].IsSupersetOf(c.ValueIds)).Select(c => c.Variant).FirstOrDefault()
                    ?? defaultVariant))
            .ToList();
    }

    /// <summary>
    /// Finds the values with these names, one for each option.
    /// </summary>
    /// <returns>The value IDs, or null when an option has no value with that name.</returns>
    public static HashSet<Guid>? FindValueIds(IReadOnlyList<ProductOption> variantOptions, IReadOnlyList<string> valueNames)
    {
        if (variantOptions.Count != valueNames.Count)
        {
            return null;
        }

        var values = variantOptions
            .Zip(valueNames, (option, name) =>
                option.ProductOptionValues.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.Ordinal)) ??
                option.ProductOptionValues.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return values.Contains(null) ? null : values.Select(v => v!.Id).ToHashSet();
    }

    public static List<Guid> ParseKey(string? variantOptionsKey) =>
        (variantOptionsKey ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(id => Guid.TryParse(id, out var valueId) ? valueId : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToList();
}
