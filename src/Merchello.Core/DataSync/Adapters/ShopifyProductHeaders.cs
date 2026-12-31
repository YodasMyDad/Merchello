namespace Merchello.Core.DataSync.Adapters;

/// <summary>
/// The column names of Shopify's current product file, with the older name of the same column. Shopify accepts both.
/// </summary>
/// <remarks>See https://help.shopify.com/en/manual/products/import-export/using-csv.</remarks>
internal static class ShopifyProductHeaders
{
    public const string CurrentHandle = "URL handle";
    public const string CurrentMarketCompareAtPricePrefix = "Compare-at price / ";
    private const string MarketCompareAtPricePrefix = "Compare At Price / ";

    /// <summary>
    /// Current name to older name. Columns that only changed their capitals are not listed, because names ignore them.
    /// </summary>
    public static IReadOnlyDictionary<string, string> OlderNames { get; } =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [CurrentHandle] = "Handle",
            ["Description"] = "Body (HTML)",
            ["Category"] = "Collection",
            ["Published on online store"] = "Published",
            ["SKU"] = "Variant SKU",
            ["Barcode"] = "Variant Barcode",
            ["Barcodes"] = "Variant Barcodes",
            ["Option1 LinkedTo"] = "Option1 Linked To",
            ["Option2 LinkedTo"] = "Option2 Linked To",
            ["Option3 LinkedTo"] = "Option3 Linked To",
            ["Price"] = "Variant Price",
            ["Compare-at price"] = "Variant Compare At Price",
            ["Charge tax"] = "Variant Taxable",
            ["Inventory tracker"] = "Variant Inventory Tracker",
            ["Inventory quantity"] = "Variant Inventory Qty",
            ["Continue selling when out of stock"] = "Variant Inventory Policy",
            ["Weight value (grams)"] = "Variant Grams",
            ["Weight unit for display"] = "Variant Weight Unit",
            ["Packed product length"] = "Variant Packed Length",
            ["Packed product width"] = "Variant Packed Width",
            ["Packed product height"] = "Variant Packed Height",
            ["Packed product dimension unit"] = "Variant Packed Dimension Unit",
            ["Requires shipping"] = "Variant Requires Shipping",
            ["Fulfillment service"] = "Variant Fulfillment Service",
            ["Product image URL"] = "Image Src",
            ["Variant image URL"] = "Variant Image"
        };

    /// <summary>
    /// Gives every column its older name, unless the file has that column as well.
    /// </summary>
    public static List<string> ToOlderNames(IReadOnlyList<string> headers)
    {
        var used = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);
        return headers.Select(header => OlderName(header) is { } older && used.Add(older) ? older : header).ToList();
    }

    /// <summary>
    /// The market in the name of a market's compare-at price column. Shopify writes the start of that name in two ways.
    /// </summary>
    public static string? CompareAtPriceMarket(string header) =>
        new[] { MarketCompareAtPricePrefix, CurrentMarketCompareAtPricePrefix }
            .Where(prefix => header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(prefix => header[prefix.Length..].Trim())
            .FirstOrDefault(market => market.Length > 0);

    /// <summary>
    /// Reads one barcode from a cell that may list several, such as "gtin:5012345678900; upc:012345678905". The barcode
    /// the variant already has stays when the cell lists it, otherwise the first one is used.
    /// </summary>
    public static string? Barcode(string? cell, string? sourceHeader, string? current = null)
    {
        if (cell == null || cell == current || sourceHeader?.EndsWith("Barcodes", StringComparison.OrdinalIgnoreCase) != true)
        {
            return cell;
        }

        var barcodes = cell.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x[(x.IndexOf(':') + 1)..].Trim())
            .Where(x => x.Length > 0)
            .ToList();
        return barcodes.FirstOrDefault(x => string.Equals(x, current, StringComparison.OrdinalIgnoreCase))
               ?? barcodes.FirstOrDefault()
               ?? cell;
    }

    private static string? OlderName(string header) =>
        OlderNames.GetValueOrDefault(header) ??
        (CompareAtPriceMarket(header) is { } market ? MarketCompareAtPricePrefix + market : null);
}
