using System.Globalization;
using System.Text.Json;
using Merchello.Core.DataSync.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.DataSync.Services.Processors;

/// <summary>
/// The values a product export writes. The import compares its cells with these to find out what was edited, so both
/// sides always agree on what "unchanged" means.
/// </summary>
internal static class ProductExportCells
{
    public const string ProductIdHeader = "Merchello Product ID";
    public const string VariantIdHeader = "Merchello Variant ID";
    public const string OnHandHeader = "Merchello On Hand At Export";
    public const string SalePriceHeader = "Sale Price";
    public const string SaleStartHeader = "Sale Start (UTC)";
    public const string SaleEndHeader = "Sale End (UTC)";
    public const string OwnInventoryTracker = "merchello";
    public const int MaxOptions = 3;

    public const string ShopifyHandleKey = "Shopify:Handle";
    public const string ShopifyVendorKey = "Shopify:Vendor";
    public const string ShopifyTagsKey = "Shopify:Tags";
    public const string ShopifyProductCategoryKey = "Shopify:ProductCategory";

    public static string Handle(ProductRoot root) => Handle(GetExtendedString(root.ExtendedData, ShopifyHandleKey), root.RootUrl, root.RootName);

    public static string Handle(string? shopifyHandle, string? rootUrl, string? rootName)
    {
        if (!string.IsNullOrWhiteSpace(shopifyHandle))
        {
            return shopifyHandle;
        }

        var handle = (rootUrl ?? rootName ?? string.Empty).Trim('/');
        var slash = handle.LastIndexOf('/');
        return slash >= 0 && slash < handle.Length - 1 ? handle[(slash + 1)..] : handle;
    }

    public static string? Vendor(ProductRoot root) =>
        root.Vendor ?? root.ShoppingFeedBrand ?? GetExtendedString(root.ExtendedData, ShopifyVendorKey);

    public static List<string> TagNames(ProductRoot root) =>
        root.ProductRootTags
            .Select(t => t.ProductTag?.Name)
            .OfType<string>()
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public static string? Tags(ProductRoot root) =>
        TagNames(root) is { Count: > 0 } names ? string.Join(", ", names) : GetExtendedString(root.ExtendedData, ShopifyTagsKey);

    public static List<string> CollectionNames(ProductRoot root) =>
        root.Collections.Select(c => c.Name).OfType<string>().Where(n => !string.IsNullOrWhiteSpace(n)).ToList();

    public static bool IsPublished(ProductRoot root) =>
        root.Status == ProductStatus.Active && root.Products.Any(v => v.AvailableForPurchase);

    /// <summary>
    /// The options that have a column. A product can have more.
    /// </summary>
    public static List<ProductOption> OptionColumns(ProductRoot root) =>
        root.ProductOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder).Take(MaxOptions).ToList();

    public static HashSet<Guid> OptionValueIds(Product variant) =>
        (variant.VariantOptionsKey ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(s => Guid.TryParse(s, out var id) ? id : Guid.Empty)
            .Where(id => id != Guid.Empty)
            .ToHashSet();

    public static ProductOptionValue? OptionValue(ProductOption option, IReadOnlySet<Guid> variantValueIds) =>
        option.ProductOptionValues.FirstOrDefault(v => variantValueIds.Contains(v.Id));

    public static List<ProductWarehouse> StockRows(Product variant, IReadOnlySet<Guid>? allowedWarehouseIds) =>
        variant.ProductWarehouses.Where(pw => allowedWarehouseIds == null || allowedWarehouseIds.Contains(pw.WarehouseId)).ToList();

    public static ProductPackage? Package(ProductRoot root, Product variant) =>
        variant.PackageConfigurations.FirstOrDefault() ?? root.DefaultPackageConfigurations.FirstOrDefault();

    public static string? Date(DateTime? utc) => utc?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string Price(decimal price) => price.ToString("0.00##", CultureInfo.InvariantCulture);

    public static string? GetExtendedString(Dictionary<string, object> extendedData, string key) =>
        extendedData.TryGetValue(key, out var value) ? value.UnwrapJsonElement()?.ToString() : null;

    public static string DescriptionMarkup(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return string.Empty;
        }

        try
        {
            using var document = JsonDocument.Parse(description);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("markup", out var markup) &&
                markup.ValueKind == JsonValueKind.String)
            {
                return markup.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Plain HTML from before the rich text editor
        }

        return description;
    }

    /// <summary>
    /// True when any row shows that Merchello wrote the file. Files of releases without the ID columns are recognised by
    /// their inventory tracker.
    /// </summary>
    public static bool IsOwnFile(IReadOnlyList<DataSyncMappedRow> rows) =>
        rows.Count > 0 &&
        !rows[0].HasRawColumn(DataSyncMappedRow.NotSentHeader) &&
        (rows[0].HasRawColumn(ProductIdHeader) ||
         rows.Any(r => string.Equals(r.Get("VariantInventoryTracker"), OwnInventoryTracker, StringComparison.OrdinalIgnoreCase)));

    // The older product sync writes these columns for Shopify and never fills them. Shopify always fills the first five.
    private static readonly string[] _unusedHeaders =
    [
        "Variant Inventory Policy", "Variant Fulfillment Service", "Variant Grams", "Variant Requires Shipping", "Variant Taxable",
        "Variant Inventory Tracker", "Variant Inventory Qty", "Variant Weight Unit", "Image Alt Text", "SEO Title", "SEO Description",
        "Google Shopping / Google Product Category", "Google Shopping / MPN", "Google Shopping / Condition"
    ];
    private static readonly string _unusedHeaderList = string.Join(DataSyncMappedRow.NotSentSeparator, _unusedHeaders);

    // Files of release 2.14.2 and before have it empty
    public const string GiftCardHeader = "Gift Card";

    /// <summary>
    /// The columns that tell a file of the older product sync apart.
    /// </summary>
    public static IReadOnlyList<string> ProductSyncHeaders { get; } = [GiftCardHeader, .. _unusedHeaders.Take(5)];

    /// <summary>
    /// The older product sync leaves the columns empty that it does not know. That says nothing about the product, so for
    /// such a file they count as missing.
    /// </summary>
    public static void MarkUnusedColumns(IReadOnlyList<DataSyncMappedRow> rows)
    {
        if (IsProductSyncFile(rows))
        {
            foreach (var row in rows)
            {
                row.RawRow[DataSyncMappedRow.NotSentHeader] = _unusedHeaderList;
            }
        }
    }

    /// <summary>
    /// True for a file that the older product sync exported in release 2.14.2 or before. It wrote default and guessed
    /// values for things it did not know.
    /// </summary>
    public static bool IsOldProductSyncFile(IReadOnlyList<DataSyncMappedRow> rows) =>
        IsProductSyncFile(rows) && IsUnused(rows, GiftCardHeader);

    private static bool IsProductSyncFile(IReadOnlyList<DataSyncMappedRow> rows) =>
        rows.Count > 0 && _unusedHeaders.Take(5).All(h => IsUnused(rows, h));

    private static bool IsUnused(IReadOnlyList<DataSyncMappedRow> rows, string header) =>
        rows[0].RawRow.Values.ContainsKey(header) && rows.All(r => r.GetFromColumn(header) == null);

    /// <summary>
    /// The option type that release 2.14.2 of the older product sync wrote for an option without one.
    /// </summary>
    public static string GuessedOptionType(string optionName)
    {
        var name = optionName.Trim().ToLowerInvariant();
        return name.Contains("color") || name.Contains("colour") ? "colour"
            : name.Contains("size") ? "size"
            : name.Contains("material") ? "material"
            : name.Contains("pattern") ? "pattern"
            : name.Replace(" ", "-");
    }

    public static Guid? ProductId(DataSyncMappedRow row) => ReadId(row, "ProductId", ProductIdHeader);

    public static Guid? VariantId(DataSyncMappedRow row) => ReadId(row, "VariantId", VariantIdHeader);

    // A saved mapping preset replaces every mapping, so columns it does not know are read by their header
    private static Guid? ReadId(DataSyncMappedRow row, string field, string header) =>
        Guid.TryParse(row.Get(field) ?? row.GetFromColumn(header), out var id) ? id : null;
}
