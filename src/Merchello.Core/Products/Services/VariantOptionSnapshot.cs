using Merchello.Core.Products.Models;

namespace Merchello.Core.Products.Services;

/// <summary>
/// The variant options of a product as they were before a save changed them.
/// </summary>
internal sealed record VariantOptionSnapshot(
    Dictionary<Guid, HashSet<Guid>> ValueIdsByOption,
    HashSet<Guid> VariantIdsWithGeneratedName)
{
    public static VariantOptionSnapshot Of(ProductRoot productRoot)
    {
        var variantOptions = productRoot.ProductOptions.Where(o => o.IsVariant).ToList();
        return new VariantOptionSnapshot(
            variantOptions.ToDictionary(o => o.Id, o => o.ProductOptionValues.Select(v => v.Id).ToHashSet()),
            productRoot.Products
                .Where(p => GenerateName(p, variantOptions) is { } name && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Id)
                .ToHashSet());
    }

    /// <summary>
    /// Values that were deleted from an option that is still there.
    /// </summary>
    public HashSet<Guid> GetDeletedValueIds(IReadOnlyCollection<ProductOption> currentVariantOptions) =>
        currentVariantOptions
            .Where(o => ValueIdsByOption.ContainsKey(o.Id))
            .SelectMany(o => ValueIdsByOption[o.Id].Except(o.ProductOptionValues.Select(v => v.Id)))
            .ToHashSet();

    /// <summary>
    /// True when the variant had the name that was made from its option values.
    /// </summary>
    public bool HasGeneratedName(Product variant) => VariantIdsWithGeneratedName.Contains(variant.Id);

    /// <summary>
    /// Gives the variants of a renamed option value their new name. A name that somebody typed stays.
    /// </summary>
    public void RenameVariants(ProductRoot productRoot)
    {
        var variantOptions = productRoot.ProductOptions.Where(o => o.IsVariant).ToList();
        foreach (var variant in productRoot.Products.Where(HasGeneratedName))
        {
            variant.Name = GenerateName(variant, variantOptions) ?? variant.Name;
        }
    }

    /// <returns>The name, or null when the variant has no option values or one of them is gone.</returns>
    private static string? GenerateName(Product variant, List<ProductOption> variantOptions)
    {
        var values = variantOptions.SelectMany(o => o.ProductOptionValues).ToLookup(v => v.Id, v => v.Name);
        var ids = VariantCombinationPlanner.ParseKey(variant.VariantOptionsKey);
        return ids.Count > 0 && ids.All(values.Contains) ? string.Join(" - ", ids.Select(id => values[id].First())) : null;
    }
}
