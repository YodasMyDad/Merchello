using System.Globalization;
using System.Text.Json;
using Merchello.Core.Products.Dtos;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Tests.TestInfrastructure;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The product files that the older product sync wrote in release 2.14.2.
/// </summary>
internal static class Release2142ProductSync
{
    public static async Task<string> ExportAsync(ServiceTestFixture fixture, bool extended, Func<string, string?> resolveMediaUrl)
    {
        List<string> headers =
        [
            "Handle", "Title", "Body (HTML)", "Vendor", "Product Category", "Type", "Tags", "Published",
            "Option1 Name", "Option1 Value", "Option2 Name", "Option2 Value", "Option3 Name", "Option3 Value",
            "Variant SKU", "Variant Grams", "Variant Inventory Tracker", "Variant Inventory Qty",
            "Variant Inventory Policy", "Variant Fulfillment Service", "Variant Price", "Variant Compare At Price",
            "Variant Requires Shipping", "Variant Taxable", "Variant Barcode",
            "Image Src", "Image Position", "Image Alt Text", "Gift Card", "SEO Title", "SEO Description",
            "Google Shopping / Google Product Category", "Google Shopping / MPN", "Google Shopping / Condition",
            "Variant Image", "Variant Weight Unit", "Variant Tax Code", "Cost per item", "Status"
        ];
        if (extended)
        {
            headers.AddRange(["Merchello:AddonOptionsJson", "Merchello:OptionTypeMapJson", "Merchello:RootExtendedDataJson", "Merchello:VariantExtendedDataJson"]);
        }

        return Release2142Csv.Write(headers, (await Release2142Products.LoadAsync(fixture)).SelectMany(r => MapRoot(r, extended, resolveMediaUrl)));
    }

    private static IEnumerable<Dictionary<string, string?>> MapRoot(ProductRoot root, bool extended, Func<string, string?> resolveMediaUrl)
    {
        var variants = root.Products.OrderByDescending(x => x.Default).ThenBy(x => x.Name).ToList();
        var exportOptions = root.ProductOptions.Where(x => x.IsVariant).OrderBy(x => x.SortOrder).ThenBy(x => x.Id).Take(3).ToList();
        var optionTypeMap = exportOptions
            .Where(x => !string.IsNullOrWhiteSpace(x.Name))
            .GroupBy(x => x.Name!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().OptionTypeAlias ?? InferOptionTypeAlias(g.Key), StringComparer.OrdinalIgnoreCase);
        var handle = string.IsNullOrWhiteSpace(root.RootUrl) ? string.Empty : root.RootUrl.Trim();
        var rootImageUrls = root.RootImages.Select(resolveMediaUrl).Where(url => !string.IsNullOrWhiteSpace(url)).ToList();
        var exportTags = root.ProductRootTags
            .Where(prt => prt.ProductTag != null && !string.IsNullOrWhiteSpace(prt.ProductTag.Name))
            .Select(prt => prt.ProductTag.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var variantIndex = 0; variantIndex < variants.Count; variantIndex++)
        {
            var variant = variants[variantIndex];
            var sale = variant.GetEffectiveSalePricing();
            var isFirstWithImage = variantIndex == 0 && rootImageUrls.Count > 0;
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Handle"] = handle,
                ["Title"] = root.RootName,
                ["Body (HTML)"] = Release2142Products.DescriptionMarkup(root.Description),
                ["Vendor"] = root.Vendor ?? root.ShoppingFeedBrand ?? Release2142Products.ExtendedText(root, "Shopify:Vendor"),
                ["Product Category"] = Release2142Products.ExtendedText(root, "Shopify:ProductCategory"),
                ["Type"] = root.ProductType?.Name,
                ["Tags"] = exportTags.Count > 0 ? string.Join(", ", exportTags) : Release2142Products.ExtendedText(root, "Shopify:Tags"),
                ["Published"] = variant.AvailableForPurchase ? "TRUE" : "FALSE",
                ["Status"] = variant.AvailableForPurchase ? "active" : "draft",
                ["Variant SKU"] = variant.Sku,
                ["Variant Price"] = FormatDecimal(sale.EffectivePrice),
                ["Variant Compare At Price"] = sale.IsOnSale && sale.CompareAtPrice.HasValue ? FormatDecimal(sale.CompareAtPrice.Value) : null,
                ["Variant Barcode"] = variant.Gtin,
                ["Variant Tax Code"] = root.TaxGroup?.Name,
                ["Cost per item"] = FormatDecimal(variant.CostOfGoods),
                ["Image Src"] = isFirstWithImage ? rootImageUrls[0] : null,
                ["Image Position"] = isFirstWithImage ? "1" : null,
                ["Variant Image"] = variant.Images.FirstOrDefault() is { } image ? resolveMediaUrl(image) : null
            };

            var valueIds = (variant.VariantOptionsKey ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => Guid.TryParse(x, out var id) ? id : Guid.Empty)
                .Where(x => x != Guid.Empty)
                .ToList();
            for (var optionIndex = 0; optionIndex < exportOptions.Count; optionIndex++)
            {
                // By position in the key, so a value can be missing
                var valueId = optionIndex < valueIds.Count ? valueIds[optionIndex] : Guid.Empty;
                row[$"Option{optionIndex + 1} Name"] = exportOptions[optionIndex].Name;
                row[$"Option{optionIndex + 1} Value"] = exportOptions[optionIndex].ProductOptionValues.FirstOrDefault(x => x.Id == valueId)?.Name;
            }

            if (extended)
            {
                row["Merchello:AddonOptionsJson"] = JsonSerializer.Serialize(MapAddonOptions(root), Release2142Products.JsonOptions);
                row["Merchello:OptionTypeMapJson"] = JsonSerializer.Serialize(optionTypeMap, Release2142Products.JsonOptions);
                row["Merchello:RootExtendedDataJson"] = JsonSerializer.Serialize(root.ExtendedData, Release2142Products.JsonOptions);
            }

            yield return row;
        }

        for (var imageIndex = 1; imageIndex < rootImageUrls.Count; imageIndex++)
        {
            yield return new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
            {
                ["Handle"] = handle,
                ["Image Src"] = rootImageUrls[imageIndex],
                ["Image Position"] = (imageIndex + 1).ToString(CultureInfo.InvariantCulture)
            };
        }
    }

    // It left out the ID, the kind of field and its limits, so the file has the default values of these
    private static List<SaveProductOptionDto> MapAddonOptions(ProductRoot root) =>
        root.ProductOptions
            .Where(x => !x.IsVariant)
            .OrderBy(x => x.SortOrder)
            .ThenBy(x => x.Name)
            .Select(option => new SaveProductOptionDto
            {
                Name = option.Name ?? string.Empty,
                Alias = option.Alias,
                SortOrder = option.SortOrder,
                OptionTypeAlias = option.OptionTypeAlias,
                OptionUiAlias = option.OptionUiAlias,
                IsVariant = false,
                IsMultiSelect = option.IsMultiSelect,
                IsRequired = option.IsRequired,
                Values = option.ProductOptionValues
                    .OrderBy(x => x.SortOrder)
                    .ThenBy(x => x.Name)
                    .Select(value => new SaveOptionValueDto
                    {
                        Name = value.Name ?? string.Empty,
                        FullName = value.FullName,
                        SortOrder = value.SortOrder,
                        HexValue = value.HexValue,
                        MediaKey = value.MediaKey,
                        PriceAdjustment = value.PriceAdjustment,
                        CostAdjustment = value.CostAdjustment,
                        SkuSuffix = value.SkuSuffix,
                        WeightKg = value.WeightKg
                    })
                    .ToList()
            })
            .ToList();

    private static string InferOptionTypeAlias(string optionName)
    {
        var name = optionName.Trim().ToLowerInvariant();
        return name.Contains("color") || name.Contains("colour") ? "colour"
            : name.Contains("size") ? "size"
            : name.Contains("material") ? "material"
            : name.Contains("pattern") ? "pattern"
            : name.Replace(" ", "-");
    }

    private static string FormatDecimal(decimal value) => value.ToString("0.####", CultureInfo.InvariantCulture);
}
