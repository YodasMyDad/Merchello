using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.DataSync.Models;

namespace Merchello.Core.Mcp.Services;

/// <summary>
/// Deterministically builds Shopify/Merchello-compatible UTF-8 CSV payloads from structured
/// MCP JSON product definitions and validates batch size caps.
/// <para>
/// A field that the caller did not send is not in the row: its column is left out, or listed in the
/// <see cref="DataSyncMappedRow.NotSentHeader"/> cell when another row has it. Null and "" are blanks, which clear a value.
/// </para>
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

    // The import fills these in for a new product that has none
    private static readonly string[] AlwaysWrittenHeaders = ["Handle", "Type", "Status", "Option1 Name", "Variant SKU"];

    public static (bool Success, byte[] CsvBytes, int RowCount, string? ErrorMessage) BuildProductsCsv(JsonElement productsArray)
    {
        if (productsArray.ValueKind != JsonValueKind.Array)
        {
            return (false, [], 0, "products must be a JSON array.");
        }

        var rows = new List<Dictionary<string, string?>>();
        var productIndex = 0;

        foreach (var prod in productsArray.EnumerateArray())
        {
            productIndex++;
            if (prod.ValueKind != JsonValueKind.Object)
            {
                return (false, [], 0, $"Product item #{productIndex} must be a JSON object.");
            }

            var title = ReadText(prod, "title", "name", "rootName");
            var handle = ReadText(prod, "handle", "slug") is { Length: > 0 } sentHandle ? sentHandle : Slugify(title ?? string.Empty, productIndex);
            var optionNames = ReadNames(prod, "optionNames") ?? [];
            var imageUrls = ReadNames(prod, "imageUrls", "images") ??
                            (ReadText(prod, "imageUrl", "imageSrc") is { } url ? url.Length > 0 ? [url] : [] : null);

            var productRow = NewRow(handle);
            Set(productRow, "Title", title);
            Set(productRow, "Body (HTML)", ReadText(prod, "bodyHtml", "description"));
            Set(productRow, "Vendor", ReadText(prod, "vendor", "brand"));
            Set(productRow, "Type", ReadText(prod, "productType", "type"));
            Set(productRow, "Collection", ReadNameList(prod, "collections", "collection"));
            Set(productRow, "Tags", ReadNameList(prod, "tags", "tag"));
            Set(productRow, "Published", ReadText(prod, "published"));
            Set(productRow, "Status", ReadText(prod, "status"));
            Set(productRow, "SEO Title", ReadText(prod, "seoTitle", "pageTitle"));
            Set(productRow, "SEO Description", ReadText(prod, "seoDescription", "metaDescription"));

            var productRows = new List<Dictionary<string, string?>>();
            if (prod.TryGetProperty("variants", out var variantsEl) &&
                variantsEl.ValueKind == JsonValueKind.Array &&
                variantsEl.GetArrayLength() > 0)
            {
                foreach (var variant in variantsEl.EnumerateArray())
                {
                    if (variant.ValueKind != JsonValueKind.Object)
                    {
                        return (false, [], 0, $"Variant #{productRows.Count + 1} on product '{handle}' must be a JSON object.");
                    }

                    var row = productRows.Count == 0 ? productRow : NewRow(handle);
                    ReadVariant(row, variant, prod);
                    ReadOptions(row, variant, prod, optionNames);
                    productRows.Add(row);
                    if (rows.Count + productRows.Count > MaxRowsPerMcpImport)
                    {
                        return TooManyRows(rows.Count + productRows.Count);
                    }
                }
            }
            else
            {
                ReadVariant(productRow, prod, null);
                ReadOptions(productRow, prod, prod, optionNames);
                productRows.Add(productRow);
            }

            for (var i = 0; i < imageUrls?.Count; i++)
            {
                if (i == productRows.Count)
                {
                    productRows.Add(NewRow(handle));
                }

                Set(productRows[i], "Image Src", imageUrls[i]);
                Set(productRows[i], "Image Position", (i + 1).ToString(CultureInfo.InvariantCulture));
                Set(productRows[i], "Image Alt Text", title);
            }

            if (imageUrls is { Count: 0 })
            {
                Set(productRow, "Image Src", string.Empty);
            }

            rows.AddRange(productRows);
            if (rows.Count > MaxRowsPerMcpImport)
            {
                return TooManyRows(rows.Count);
            }
        }

        if (rows.Count == 0)
        {
            return (false, [], 0, "At least one product is required.");
        }

        var sb = new StringBuilder(rows.Count * 256);
        List<string> headers = [.. CanonicalProductHeaders.Where(h => AlwaysWrittenHeaders.Contains(h) || rows.Any(r => r.ContainsKey(h)))];
        WriteCsvLine(sb, [.. headers, DataSyncMappedRow.NotSentHeader]);
        foreach (var row in rows)
        {
            WriteCsvLine(sb,
            [
                .. headers.Select(h => row.GetValueOrDefault(h) ?? string.Empty),
                string.Join(DataSyncMappedRow.NotSentSeparator, headers.Where(h => !row.ContainsKey(h)))
            ]);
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

    private static void WriteCsvLine(StringBuilder sb, List<string> values)
    {
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(',');
            }

            sb.Append(EscapeCsvField(values[i]));
        }

        sb.Append("\r\n");
    }

    private static string EscapeCsvField(string value)
    {
        var needsQuotes = value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r');
        return needsQuotes ? $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"" : value;
    }

    private static (bool, byte[], int, string?) TooManyRows(int count) =>
        (false, [], count, $"Import exceeds maximum of {MaxRowsPerMcpImport} rows per MCP batch. Split into smaller batches or upload directly in Backoffice.");

    private static Dictionary<string, string?> NewRow(string handle) => new() { ["Handle"] = handle };

    private static void Set(Dictionary<string, string?> row, string header, string? value)
    {
        if (value != null)
        {
            row[header] = value;
        }
    }

    /// <param name="product">Supplies the fields that apply to all variants, or null when the item has no variants.</param>
    private static void ReadVariant(Dictionary<string, string?> row, JsonElement item, JsonElement? product)
    {
        Set(row, "Variant SKU", ReadText(item, "sku", "variantSku"));
        Set(row, "Variant Barcode", ReadText(item, "barcode", "gtin", "variantBarcode"));
        Set(row, "Variant Price", ReadText(item, "price", "variantPrice") ?? FromProduct("price"));
        Set(row, "Variant Compare At Price", ReadText(item, "compareAtPrice", "previousPrice"));
        Set(row, "Cost per item", ReadText(item, "cost", "costOfGoods", "costPerItem"));
        Set(row, "Variant Tax Code", ReadText(item, "taxGroup", "taxCode", "variantTaxCode") ?? FromProduct("taxGroup", "taxCode", "variantTaxCode"));
        Set(row, "Variant Taxable", ReadText(item, "taxable") ?? FromProduct("taxable"));
        Set(row, "Variant Inventory Qty", ReadText(item, "stock", "inventoryQty", "quantity"));
        Set(row, "Variant Inventory Tracker", ReadText(item, "trackStock") switch
        {
            null or "" => null,
            var tracks => tracks.Equals("true", StringComparison.OrdinalIgnoreCase) ? "merchello" : "none"
        });
        Set(row, "Variant Requires Shipping", ReadText(item, "requiresShipping") ?? FromProduct("requiresShipping"));
        Set(row, "HS Code", ReadText(item, "hsCode") ?? FromProduct("hsCode"));

        var grams = ReadGrams(item) ?? (product is { } p ? ReadGrams(p) : null);
        Set(row, "Variant Grams", grams);
        Set(row, "Variant Weight Unit", string.IsNullOrEmpty(grams) ? null : "g");

        string? FromProduct(params string[] names) => product is { } source ? ReadText(source, names) : null;
    }

    private static void ReadOptions(Dictionary<string, string?> row, JsonElement item, JsonElement product, List<string> optionNames)
    {
        var options = item.TryGetProperty("options", out var optionsEl) && optionsEl.ValueKind == JsonValueKind.Object
            ? optionsEl.EnumerateObject().Take(3).ToList()
            : [];
        for (var i = 0; i < 3; i++)
        {
            var name = optionNames.ElementAtOrDefault(i) ?? ReadText(product, $"option{i + 1}Name");
            Set(row, $"Option{i + 1} Name", string.IsNullOrEmpty(name) && i < options.Count ? options[i].Name : name);
            Set(row, $"Option{i + 1} Value", i < options.Count ? options[i].Value.ToString() : ReadText(item, $"option{i + 1}Value"));
        }
    }

    /// <summary>
    /// Returns null when the caller did not send the field, and "" for null and blank. A value that is no valid number or
    /// flag is passed on, so that the validation of the import reports it.
    /// </summary>
    private static string? ReadText(JsonElement obj, params string[] names)
    {
        string? blank = null;
        foreach (var name in names)
        {
            if (!obj.TryGetProperty(name, out var prop))
            {
                continue;
            }

            switch (prop.ValueKind)
            {
                case JsonValueKind.String when prop.GetString()!.Trim() is { Length: > 0 } text:
                    return text;
                case JsonValueKind.Number:
                    return prop.TryGetDecimal(out var number) ? number.ToString(CultureInfo.InvariantCulture) : prop.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                case JsonValueKind.String or JsonValueKind.Null:
                    blank = string.Empty;
                    break;
            }
        }

        return blank;
    }

    private static string? ReadNameList(JsonElement obj, string arrayName, string singleName) =>
        ReadNames(obj, arrayName) is { } names ? string.Join(", ", names) : ReadText(obj, arrayName, singleName);

    /// <summary>
    /// Returns null when the caller did not send a list, and an empty list for null.
    /// </summary>
    private static List<string>? ReadNames(JsonElement obj, params string[] names)
    {
        List<string>? result = null;
        foreach (var name in names)
        {
            if (obj.TryGetProperty(name, out var prop) && prop.ValueKind is JsonValueKind.Array or JsonValueKind.Null)
            {
                result = prop.ValueKind == JsonValueKind.Null
                    ? []
                    : prop.EnumerateArray()
                        .Where(e => e.ValueKind == JsonValueKind.String)
                        .Select(e => e.GetString()!.Trim())
                        .Where(v => v.Length > 0)
                        .ToList();
                if (result.Count > 0)
                {
                    return result;
                }
            }
        }

        return result;
    }

    private static string? ReadGrams(JsonElement obj) =>
        ReadText(obj, "grams", "variantGrams") ??
        (obj.TryGetProperty("weightKg", out var kilograms) && kilograms.ValueKind == JsonValueKind.Number && kilograms.TryGetDecimal(out var kg)
            ? (kg * 1000m).ToString("0.###", CultureInfo.InvariantCulture)
            : ReadText(obj, "weightKg") == string.Empty ? string.Empty : null);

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
