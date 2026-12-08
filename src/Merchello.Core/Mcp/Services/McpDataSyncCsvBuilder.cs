using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Merchello.Core.Mcp.Services;

/// <summary>
/// Deterministically builds Shopify/Merchello-compatible UTF-8 CSV payloads from structured
/// MCP JSON product definitions and validates batch size caps.
/// </summary>
public static partial class McpDataSyncCsvBuilder
{
    public const int MaxRowsPerMcpImport = 500;
    public const int MaxImportCsvBytes = 5_242_880; // 5 MiB

    private static readonly string[] CanonicalProductHeaders =
    [
        "Handle",
        "Title",
        "Body (HTML)",
        "Vendor",
        "Type",
        "Collection",
        "Tags",
        "Published",
        "Status",
        "Option1 Name",
        "Option1 Value",
        "Option2 Name",
        "Option2 Value",
        "Option3 Name",
        "Option3 Value",
        "Variant SKU",
        "Variant Barcode",
        "Variant Price",
        "Variant Compare At Price",
        "Cost per item",
        "Variant Tax Code",
        "Variant Taxable",
        "Variant Inventory Tracker",
        "Variant Inventory Qty",
        "Variant Requires Shipping",
        "Variant Grams",
        "Variant Weight Unit",
        "HS Code",
        "Image Src",
        "Image Position",
        "Image Alt Text",
        "SEO Title",
        "SEO Description"
    ];

    public static (bool Success, byte[] CsvBytes, int RowCount, string? ErrorMessage) BuildProductsCsv(JsonElement productsArray)
    {
        if (productsArray.ValueKind != JsonValueKind.Array)
        {
            return (false, [], 0, "products must be a JSON array.");
        }

        var rows = new List<string[]>();
        var productIndex = 0;

        foreach (var prod in productsArray.EnumerateArray())
        {
            productIndex++;
            if (prod.ValueKind != JsonValueKind.Object)
            {
                return (false, [], 0, $"Product item #{productIndex} must be a JSON object.");
            }

            var title = ReadString(prod, "title", "name", "rootName") ?? string.Empty;
            var handle = ReadString(prod, "handle", "slug") ?? Slugify(title, productIndex);
            var bodyHtml = ReadString(prod, "bodyHtml", "description") ?? string.Empty;
            var vendor = ReadString(prod, "vendor", "brand") ?? string.Empty;
            var productType = ReadString(prod, "productType", "type") ?? "General";
            var collection = ReadJoinedListOrString(prod, "collections", "collection");
            var tags = ReadJoinedListOrString(prod, "tags", "tag");
            var published = ReadBoolString(prod, "published", defaultValue: true);
            var status = ReadString(prod, "status") ?? (published == "true" ? "active" : "draft");
            var taxGroup = ReadString(prod, "taxGroup", "taxCode", "variantTaxCode") ?? string.Empty;
            var taxable = ReadBoolString(prod, "taxable", defaultValue: true);
            var requiresShipping = ReadBoolString(prod, "requiresShipping", defaultValue: true);
            var seoTitle = ReadString(prod, "seoTitle", "pageTitle") ?? string.Empty;
            var seoDescription = ReadString(prod, "seoDescription", "metaDescription") ?? string.Empty;
            var imageUrls = ReadStringArray(prod, "imageUrls", "images");
            var firstImage = imageUrls.Count > 0 ? imageUrls[0] : (ReadString(prod, "imageUrl", "imageSrc") ?? string.Empty);

            var optionNames = ReadStringArray(prod, "optionNames");
            var opt1Name = optionNames.Count > 0 ? optionNames[0] : (ReadString(prod, "option1Name") ?? string.Empty);
            var opt2Name = optionNames.Count > 1 ? optionNames[1] : (ReadString(prod, "option2Name") ?? string.Empty);
            var opt3Name = optionNames.Count > 2 ? optionNames[2] : (ReadString(prod, "option3Name") ?? string.Empty);

            if (prod.TryGetProperty("variants", out var variantsEl) &&
                variantsEl.ValueKind == JsonValueKind.Array &&
                variantsEl.GetArrayLength() > 0)
            {
                var variantIdx = 0;
                foreach (var variant in variantsEl.EnumerateArray())
                {
                    if (variant.ValueKind != JsonValueKind.Object)
                    {
                        return (false, [], 0, $"Variant #{variantIdx + 1} on product '{handle}' must be a JSON object.");
                    }

                    // Extract option names/values from variant.options dictionary if supplied
                    var vOpt1Name = opt1Name;
                    var vOpt2Name = opt2Name;
                    var vOpt3Name = opt3Name;
                    var vOpt1Val = ReadString(variant, "option1Value") ?? string.Empty;
                    var vOpt2Val = ReadString(variant, "option2Value") ?? string.Empty;
                    var vOpt3Val = ReadString(variant, "option3Value") ?? string.Empty;

                    if (variant.TryGetProperty("options", out var optObj) && optObj.ValueKind == JsonValueKind.Object)
                    {
                        var pairs = optObj.EnumerateObject().Take(3).ToList();
                        if (pairs.Count > 0)
                        {
                            vOpt1Name = string.IsNullOrWhiteSpace(vOpt1Name) ? pairs[0].Name : vOpt1Name;
                            vOpt1Val = pairs[0].Value.ToString();
                        }

                        if (pairs.Count > 1)
                        {
                            vOpt2Name = string.IsNullOrWhiteSpace(vOpt2Name) ? pairs[1].Name : vOpt2Name;
                            vOpt2Val = pairs[1].Value.ToString();
                        }

                        if (pairs.Count > 2)
                        {
                            vOpt3Name = string.IsNullOrWhiteSpace(vOpt3Name) ? pairs[2].Name : vOpt3Name;
                            vOpt3Val = pairs[2].Value.ToString();
                        }
                    }

                    if (string.IsNullOrWhiteSpace(vOpt1Name) && !string.IsNullOrWhiteSpace(vOpt1Val))
                    {
                        vOpt1Name = "Option";
                    }

                    var sku = ReadString(variant, "sku", "variantSku") ?? $"{handle.ToUpperInvariant()}-{variantIdx + 1}";
                    var barcode = ReadString(variant, "barcode", "gtin", "variantBarcode") ?? string.Empty;
                    var price = ReadDecimalString(variant, "price", "variantPrice") ?? ReadDecimalString(prod, "price") ?? "0.00";
                    var compareAt = ReadDecimalString(variant, "compareAtPrice", "previousPrice") ?? string.Empty;
                    var cost = ReadDecimalString(variant, "cost", "costOfGoods", "costPerItem") ?? string.Empty;
                    var vTaxCode = ReadString(variant, "taxGroup", "taxCode") ?? taxGroup;
                    var vTaxable = ReadOptionalBoolString(variant, "taxable") ?? taxable;
                    var stock = ReadIntString(variant, "stock", "inventoryQty", "quantity");
                    var tracker = !string.IsNullOrEmpty(stock) || ReadBool(variant, "trackStock", defaultValue: false) ? "merchello" : string.Empty;
                    var vRequiresShipping = ReadOptionalBoolString(variant, "requiresShipping") ?? requiresShipping;
                    var grams = ReadGramsString(variant) ?? ReadGramsString(prod) ?? string.Empty;
                    var hsCode = ReadString(variant, "hsCode") ?? ReadString(prod, "hsCode") ?? string.Empty;
                    var imgSrc = variantIdx == 0 ? firstImage : (variantIdx < imageUrls.Count ? imageUrls[variantIdx] : string.Empty);

                    rows.Add(
                    [
                        handle,
                        variantIdx == 0 ? title : string.Empty,
                        variantIdx == 0 ? bodyHtml : string.Empty,
                        variantIdx == 0 ? vendor : string.Empty,
                        variantIdx == 0 ? productType : string.Empty,
                        variantIdx == 0 ? collection : string.Empty,
                        variantIdx == 0 ? tags : string.Empty,
                        variantIdx == 0 ? published : string.Empty,
                        variantIdx == 0 ? status : string.Empty,
                        vOpt1Name,
                        vOpt1Val,
                        vOpt2Name,
                        vOpt2Val,
                        vOpt3Name,
                        vOpt3Val,
                        sku,
                        barcode,
                        price,
                        compareAt,
                        cost,
                        vTaxCode,
                        vTaxable,
                        tracker,
                        stock ?? string.Empty,
                        vRequiresShipping,
                        grams,
                        string.IsNullOrEmpty(grams) ? string.Empty : "g",
                        hsCode,
                        imgSrc,
                        string.IsNullOrEmpty(imgSrc) ? string.Empty : (variantIdx + 1).ToString(CultureInfo.InvariantCulture),
                        string.IsNullOrEmpty(imgSrc) ? string.Empty : title,
                        variantIdx == 0 ? seoTitle : string.Empty,
                        variantIdx == 0 ? seoDescription : string.Empty
                    ]);

                    variantIdx++;
                    if (rows.Count > MaxRowsPerMcpImport)
                    {
                        return (false, [], rows.Count, $"Import exceeds maximum of {MaxRowsPerMcpImport} rows per MCP batch. Split into smaller batches or upload directly in Backoffice.");
                    }
                }
            }
            else
            {
                var sku = ReadString(prod, "sku", "variantSku") ?? $"{handle.ToUpperInvariant()}-01";
                var barcode = ReadString(prod, "barcode", "gtin") ?? string.Empty;
                var price = ReadDecimalString(prod, "price", "variantPrice") ?? "0.00";
                var compareAt = ReadDecimalString(prod, "compareAtPrice", "previousPrice") ?? string.Empty;
                var cost = ReadDecimalString(prod, "cost", "costOfGoods", "costPerItem") ?? string.Empty;
                var stock = ReadIntString(prod, "stock", "inventoryQty", "quantity");
                var tracker = !string.IsNullOrEmpty(stock) || ReadBool(prod, "trackStock", defaultValue: false) ? "merchello" : string.Empty;
                var grams = ReadGramsString(prod) ?? string.Empty;
                var hsCode = ReadString(prod, "hsCode") ?? string.Empty;

                rows.Add(
                [
                    handle,
                    title,
                    bodyHtml,
                    vendor,
                    productType,
                    collection,
                    tags,
                    published,
                    status,
                    string.IsNullOrWhiteSpace(opt1Name) ? "Title" : opt1Name,
                    "Default Title",
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    sku,
                    barcode,
                    price,
                    compareAt,
                    cost,
                    taxGroup,
                    taxable,
                    tracker,
                    stock ?? string.Empty,
                    requiresShipping,
                    grams,
                    string.IsNullOrEmpty(grams) ? string.Empty : "g",
                    hsCode,
                    firstImage,
                    string.IsNullOrEmpty(firstImage) ? string.Empty : "1",
                    string.IsNullOrEmpty(firstImage) ? string.Empty : title,
                    seoTitle,
                    seoDescription
                ]);

                if (rows.Count > MaxRowsPerMcpImport)
                {
                    return (false, [], rows.Count, $"Import exceeds maximum of {MaxRowsPerMcpImport} rows per MCP batch. Split into smaller batches or upload directly in Backoffice.");
                }
            }
        }

        if (rows.Count == 0)
        {
            return (false, [], 0, "At least one product is required.");
        }

        var sb = new StringBuilder(rows.Count * 256);
        WriteCsvLine(sb, CanonicalProductHeaders);
        foreach (var row in rows)
        {
            WriteCsvLine(sb, row);
        }

        var bytes = Encoding.UTF8.GetBytes(sb.ToString());
        if (bytes.Length > MaxImportCsvBytes)
        {
            return (false, [], rows.Count, $"Generated CSV exceeds maximum MCP import size of {MaxImportCsvBytes / (1024 * 1024)} MB.");
        }

        return (true, bytes, rows.Count, null);
    }

    public static int CountCsvDataRows(string csvText)
    {
        if (string.IsNullOrWhiteSpace(csvText))
        {
            return 0;
        }

        var inQuotes = false;
        var logicalLines = 0;
        var hasContentOnLine = false;

        for (var i = 0; i < csvText.Length; i++)
        {
            var ch = csvText[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < csvText.Length && csvText[i + 1] == '"')
                {
                    i++;
                }
                else
                {
                    inQuotes = !inQuotes;
                }

                hasContentOnLine = true;
            }
            else if (!inQuotes && (ch == '\n' || ch == '\r'))
            {
                if (ch == '\r' && i + 1 < csvText.Length && csvText[i + 1] == '\n')
                {
                    i++;
                }

                if (hasContentOnLine)
                {
                    logicalLines++;
                    hasContentOnLine = false;
                }
            }
            else if (!char.IsWhiteSpace(ch))
            {
                hasContentOnLine = true;
            }
        }

        if (hasContentOnLine)
        {
            logicalLines++;
        }

        return Math.Max(0, logicalLines - 1);
    }

    private static void WriteCsvLine(StringBuilder sb, IReadOnlyList<string> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(EscapeCsvField(values[i] ?? string.Empty));
        }

        sb.Append("\r\n");
    }

    private static string EscapeCsvField(string value)
    {
        var needsQuotes = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        return needsQuotes ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }

    private static string? ReadString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String)
                {
                    var s = prop.GetString()?.Trim();
                    if (!string.IsNullOrEmpty(s))
                    {
                        return s;
                    }
                }
                else if (prop.ValueKind == JsonValueKind.Number)
                {
                    return prop.GetRawText();
                }
            }
        }

        return null;
    }

    private static string ReadJoinedListOrString(JsonElement obj, string arrayName, string singleName)
    {
        var items = ReadStringArray(obj, arrayName);
        if (items.Count > 0)
        {
            return string.Join(", ", items);
        }

        return ReadString(obj, arrayName, singleName) ?? string.Empty;
    }

    private static List<string> ReadStringArray(JsonElement obj, params string[] names)
    {
        var list = new List<string>();
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.Array)
            {
                foreach (var el in prop.EnumerateArray())
                {
                    if (el.ValueKind == JsonValueKind.String)
                    {
                        var val = el.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val))
                        {
                            list.Add(val);
                        }
                    }
                }

                if (list.Count > 0)
                {
                    return list;
                }
            }
        }

        return list;
    }

    private static bool ReadBool(JsonElement obj, string name, bool defaultValue)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return defaultValue;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var b) => b,
            _ => defaultValue
        };
    }

    private static string ReadBoolString(JsonElement obj, string name, bool defaultValue) =>
        ReadBool(obj, name, defaultValue) ? "true" : "false";

    private static string? ReadOptionalBoolString(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var prop))
        {
            return null;
        }

        return prop.ValueKind switch
        {
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.String when bool.TryParse(prop.GetString(), out var b) => b ? "true" : "false",
            _ => null
        };
    }

    private static string? ReadDecimalString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetDecimal(out var dec))
                {
                    return dec.ToString("0.00", CultureInfo.InvariantCulture);
                }

                if (prop.ValueKind == JsonValueKind.String &&
                    decimal.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed.ToString("0.00", CultureInfo.InvariantCulture);
                }
            }
        }

        return null;
    }

    private static string? ReadIntString(JsonElement obj, params string[] names)
    {
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var iv))
                {
                    return iv.ToString(CultureInfo.InvariantCulture);
                }

                if (prop.ValueKind == JsonValueKind.String &&
                    int.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                {
                    return parsed.ToString(CultureInfo.InvariantCulture);
                }
            }
        }

        return null;
    }

    private static string? ReadGramsString(JsonElement obj)
    {
        var grams = ReadDecimalString(obj, "grams", "variantGrams");
        if (grams != null)
        {
            return grams;
        }

        if (obj.TryGetProperty("weightKg", out var kgProp))
        {
            if (kgProp.ValueKind == JsonValueKind.Number && kgProp.TryGetDecimal(out var kg))
            {
                return Math.Round(kg * 1000m, 0).ToString("0", CultureInfo.InvariantCulture);
            }
        }

        return null;
    }

    private static string Slugify(string input, int fallbackIndex)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return $"product-{fallbackIndex}";
        }

        var slug = NonAlphanumericRegex().Replace(input.Trim().ToLowerInvariant(), "-").Trim('-');
        return string.IsNullOrWhiteSpace(slug) ? $"product-{fallbackIndex}" : slug;
    }

    [GeneratedRegex(@"[^a-z0-9]+", RegexOptions.Compiled)]
    private static partial Regex NonAlphanumericRegex();
}
