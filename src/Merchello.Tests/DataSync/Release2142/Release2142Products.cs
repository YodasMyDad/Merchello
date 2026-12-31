using System.Globalization;
using System.Text.Json;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;

namespace Merchello.Tests.DataSync.Release2142;

/// <summary>
/// The product files that DataSync wrote in release 2.14.2.
/// </summary>
internal static class Release2142Products
{
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static async Task<string> ExportAsync(ServiceTestFixture fixture, bool extended, Func<string, string?> resolveMediaUrl)
    {
        List<string> headers =
        [
            "Handle", "Title", "Body (HTML)", "Vendor", "Product Category", "Type", "Collection", "Tags",
            "Published", "Status",
            "Option1 Name", "Option1 Value", "Option2 Name", "Option2 Value", "Option3 Name", "Option3 Value",
            "Variant SKU", "Variant Grams", "Variant Inventory Tracker", "Variant Inventory Qty",
            "Variant Price", "Variant Compare At Price", "Variant Requires Shipping", "Variant Taxable",
            "Variant Barcode", "Image Src", "Image Position", "Image Alt Text",
            "SEO Title", "SEO Description",
            "Google Shopping / Google Product Category", "Google Shopping / Condition",
            "Variant Image", "Variant Weight Unit", "Variant Tax Code", "Cost per item", "HS Code"
        ];
        if (extended)
        {
            headers.AddRange(["Merchello:AddonOptionsJson", "Merchello:OptionTypeMapJson", "Merchello:RootExtendedDataJson"]);
        }

        return Release2142Csv.Write(headers, (await LoadAsync(fixture)).SelectMany(r => MapRoot(r, extended, resolveMediaUrl)));
    }

    public static async Task<List<ProductRoot>> LoadAsync(ServiceTestFixture fixture)
    {
        await using var db = fixture.CreateDbContext();
        return await db.RootProducts
            .AsNoTracking()
            .Include(r => r.Products).ThenInclude(p => p.ProductWarehouses)
            .Include(r => r.ProductType)
            .Include(r => r.Collections)
            .Include(r => r.ProductRootTags).ThenInclude(prt => prt.ProductTag)
            .Include(r => r.TaxGroup)
            .AsSplitQuery()
            .OrderBy(r => r.Id)
            .ToListAsync();
    }

    public static string DescriptionMarkup(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
        {
            return string.Empty;
        }

        try
        {
            using var doc = JsonDocument.Parse(description);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("markup", out var markup) &&
                markup.ValueKind == JsonValueKind.String)
            {
                return markup.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            // Plain HTML
        }

        return description;
    }

    public static string? ExtendedText(ProductRoot root, string key) =>
        root.ExtendedData.TryGetValue(key, out var value) ? value.UnwrapJsonElement()?.ToString() : null;

    private static IEnumerable<Dictionary<string, string?>> MapRoot(ProductRoot root, bool extended, Func<string, string?> resolveMediaUrl)
    {
        var handle = ExtendedText(root, "Shopify:Handle");
        if (string.IsNullOrWhiteSpace(handle))
        {
            handle = (root.RootUrl ?? root.RootName ?? string.Empty).Trim('/');
            var slash = handle.LastIndexOf('/');
            if (slash >= 0 && slash < handle.Length - 1)
            {
                handle = handle[(slash + 1)..];
            }
        }

        var variantOptions = root.ProductOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder).Take(3).ToList();
        var variants = root.Products.OrderByDescending(p => p.Default).ThenBy(p => p.Sku).ToList();
        var rootImages = root.RootImages.Select(resolveMediaUrl).Where(url => !string.IsNullOrWhiteSpace(url)).ToList();
        var normalizedTags = root.ProductRootTags
            .Where(prt => prt.ProductTag != null && !string.IsNullOrWhiteSpace(prt.ProductTag.Name))
            .Select(prt => prt.ProductTag.Name)
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .ToList();

        for (var i = 0; i < Math.Max(1, Math.Max(variants.Count, rootImages.Count)); i++)
        {
            var row = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase) { ["Handle"] = handle };
            if (i == 0)
            {
                row["Title"] = root.RootName;
                row["Body (HTML)"] = DescriptionMarkup(root.Description);
                row["Vendor"] = root.Vendor ?? root.ShoppingFeedBrand ?? ExtendedText(root, "Shopify:Vendor");
                row["Product Category"] = ExtendedText(root, "Shopify:ProductCategory");
                row["Type"] = root.ProductType?.Name;
                row["Collection"] = string.Join(", ", root.Collections.Select(c => c.Name).Where(n => !string.IsNullOrWhiteSpace(n)));
                row["Tags"] = normalizedTags.Count > 0 ? string.Join(", ", normalizedTags) : ExtendedText(root, "Shopify:Tags");
                row["Status"] = root.Status switch
                {
                    ProductStatus.Archived => "archived",
                    ProductStatus.Draft => "draft",
                    _ => "active"
                };
                row["Published"] = root.Status == ProductStatus.Active && variants.Any(v => v.AvailableForPurchase) ? "true" : "false";
                row["SEO Title"] = root.PageTitle;
                row["SEO Description"] = root.MetaDescription;
                row["Google Shopping / Google Product Category"] = root.GoogleShoppingFeedCategory;
                row["Google Shopping / Condition"] = root.ShoppingFeedCondition;
                if (extended)
                {
                    var addons = root.ProductOptions.Where(o => !o.IsVariant).ToList();
                    row["Merchello:AddonOptionsJson"] = addons.Count > 0 ? JsonSerializer.Serialize(addons, JsonOptions) : null;
                    row["Merchello:RootExtendedDataJson"] = root.ExtendedData.Count > 0 ? JsonSerializer.Serialize(root.ExtendedData, JsonOptions) : null;
                }
            }

            if (i < variants.Count)
            {
                var v = variants[i];
                var keyIds = (v.VariantOptionsKey ?? string.Empty)
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(s => Guid.TryParse(s, out var g) ? g : Guid.Empty)
                    .ToList();
                for (var o = 0; o < variantOptions.Count; o++)
                {
                    row[$"Option{o + 1} Name"] = i == 0 ? variantOptions[o].Name : null;
                    row[$"Option{o + 1} Value"] = variantOptions[o].ProductOptionValues.FirstOrDefault(ov => keyIds.Contains(ov.Id))?.Name;
                }

                var package = v.PackageConfigurations.FirstOrDefault() ?? root.DefaultPackageConfigurations.FirstOrDefault();
                var sale = v.GetEffectiveSalePricing();
                row["Variant SKU"] = v.Sku;
                row["Variant Grams"] = package is { Weight: > 0 } ? Math.Round(package.Weight * 1000m, 2).ToString(CultureInfo.InvariantCulture) : "0";
                row["Variant Weight Unit"] = "g";
                row["Variant Inventory Tracker"] = v.ProductWarehouses.Any(pw => pw.TrackStock) ? "merchello" : string.Empty;
                row["Variant Inventory Qty"] = v.ProductWarehouses.Sum(pw => pw.Stock).ToString(CultureInfo.InvariantCulture);
                row["Variant Price"] = sale.EffectivePrice.ToString("0.00", CultureInfo.InvariantCulture);
                row["Variant Compare At Price"] = sale.IsOnSale ? sale.CompareAtPrice?.ToString("0.00", CultureInfo.InvariantCulture) : null;
                row["Variant Requires Shipping"] = root.IsDigitalProduct ? "false" : "true";
                row["Variant Taxable"] = (root.TaxGroup?.TaxPercentage ?? 0m) > 0m ? "true" : "false";
                row["Variant Barcode"] = v.Gtin;
                row["Variant Tax Code"] = root.TaxGroup?.Name;
                row["Cost per item"] = v.CostOfGoods > 0 ? v.CostOfGoods.ToString("0.00", CultureInfo.InvariantCulture) : null;
                row["HS Code"] = v.HsCode;
                row["Variant Image"] = v.Images.Count > 0 ? resolveMediaUrl(v.Images[0]) : null;
            }

            if (i < rootImages.Count)
            {
                row["Image Src"] = rootImages[i];
                row["Image Position"] = (i + 1).ToString(CultureInfo.InvariantCulture);
            }

            yield return row;
        }
    }
}
