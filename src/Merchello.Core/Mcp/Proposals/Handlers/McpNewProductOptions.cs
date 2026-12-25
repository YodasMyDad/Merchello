using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.Mcp.Proposals.Handlers;

/// <summary>
/// The options of a new product: puts them in the form in which they are stored, and works out the variants they make.
/// </summary>
internal static class McpNewProductOptions
{
    public const int MaxVariants = 100;

    private const int MaxSkuLength = 150;

    /// <summary>
    /// Brings the options into their stored form, in order. Returns the first problem.
    /// </summary>
    public static string? Normalize(List<SaveProductOptionDto> options)
    {
        var variantCount = 1L;
        var ordered = options.Where(o => o != null).OrderBy(o => o.SortOrder).ToList();
        options.Clear();
        options.AddRange(ordered);
        for (var i = 0; i < options.Count; i++)
        {
            var option = options[i];
            if (string.IsNullOrWhiteSpace(option.Name))
            {
                return "Every option needs a name.";
            }

            if (option.Alias != null && !ProductInputValidation.IsValidOptionAlias(option.Alias))
            {
                return $"The alias of option {McpProposalText.Quote(option.Name)} may only have letters, numbers, hyphens and underscores.";
            }

            option.Id = null;
            option.SortOrder = i;
            option.Values = (option.Values ?? []).Where(v => v != null).OrderBy(v => v.SortOrder).ToList();
            if (option.IsVariant)
            {
                // The service drops these for an option that makes variants
                option.IsMultiSelect = false;
                option.IsRequired = false;
                option.InputType = OptionInputType.Select;
                option.MaxLength = null;
                option.ValidationRegex = null;
                option.AllowedFileExtensions = null;
                option.MaxFileSizeBytes = null;
                variantCount *= option.Values.Count;
                if (variantCount is 0 or > MaxVariants)
                {
                    return variantCount == 0
                        ? $"Option {McpProposalText.Quote(option.Name)} needs at least one value."
                        : $"The options make more than {MaxVariants} variants. Use fewer values.";
                }
            }

            for (var j = 0; j < option.Values.Count; j++)
            {
                var value = option.Values[j];
                if (string.IsNullOrWhiteSpace(value.Name))
                {
                    return $"Every value of option {McpProposalText.Quote(option.Name)} needs a name.";
                }

                if (!ProductInputValidation.TryNormalizeCssHexColor(value.HexValue, out var hexValue))
                {
                    return $"The colour {McpProposalText.Quote(value.HexValue)} of option value {McpProposalText.Quote(value.Name)} is not a CSS hex colour (for example #ff0000).";
                }

                value.Id = null;
                value.SortOrder = j;
                value.HexValue = hexValue;
                value.FullName ??= $"{option.Name}: {value.Name}";
            }
        }

        return null;
    }

    /// <summary>
    /// The variants in the order in which the product service makes them. The first one is the default.
    /// </summary>
    public static List<List<SaveOptionValueDto>> Combine(IEnumerable<SaveProductOptionDto> options) =>
        options.Where(o => o.IsVariant)
            .Select(o => o.Values)
            .CartesianObjects()
            .Select(combination => combination.ToList())
            .ToList();

    public static string VariantName(IEnumerable<SaveOptionValueDto> combination) => string.Join(" - ", combination.Select(v => v.Name));

    /// <summary>The SKU the product service gives a variant when it makes it.</summary>
    public static string GeneratedSku(string productName, string variantName, SlugHelper slugHelper) =>
        slugHelper.GenerateSlug($"{productName} - {variantName}").ToUpperInvariant();

    /// <summary>
    /// The SKU a variant gets: the SKU of the product followed by the suffix, or else the name, of each value.
    /// </summary>
    public static string Sku(string? productSku, string productName, IReadOnlyList<SaveOptionValueDto> combination, SlugHelper slugHelper)
    {
        if (productSku == null && combination.All(v => v.SkuSuffix == null))
        {
            return GeneratedSku(productName, VariantName(combination), slugHelper);
        }

        var parts = combination.Select(v => v.SkuSuffix ?? slugHelper.GenerateSlug(v.Name).ToUpperInvariant());
        return $"{productSku ?? slugHelper.GenerateSlug(productName).ToUpperInvariant()}-{string.Join('-', parts)}";
    }

    /// <summary>
    /// Returns what is wrong with the SKUs of the new variants, before anything is saved.
    /// </summary>
    public static string? CheckSkus(IReadOnlyCollection<string> skus)
    {
        var tooLong = skus.FirstOrDefault(s => s.Length > MaxSkuLength);
        if (tooLong != null)
        {
            return $"SKU {McpProposalText.Quote(tooLong)} is longer than {MaxSkuLength} characters. Use shorter names or skuSuffix values.";
        }

        var twice = skus.GroupBy(s => s, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        return twice == null
            ? null
            : $"Two variants would get the SKU {McpProposalText.Quote(twice.Key)}. Give the option values different names or skuSuffix values.";
    }
}
