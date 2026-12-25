namespace Merchello.Core.Products.Extensions;

/// <summary>
/// The name of a product and its variant on one line, such as "Classic Backpack — Black - S".
/// </summary>
internal static class ProductDisplayName
{
    /// <summary>
    /// Puts the two names together, or gives the one there is. A variant that already starts with the name of its product
    /// does not get it twice.
    /// </summary>
    public static string? Combine(string? rootName, string? variantName)
    {
        if (string.IsNullOrWhiteSpace(rootName))
        {
            return variantName;
        }

        if (string.IsNullOrWhiteSpace(variantName))
        {
            return rootName;
        }

        return variantName.Equals(rootName, StringComparison.OrdinalIgnoreCase) ||
               variantName.StartsWith($"{rootName} ", StringComparison.OrdinalIgnoreCase)
            ? variantName
            : $"{rootName} — {variantName}";
    }
}
