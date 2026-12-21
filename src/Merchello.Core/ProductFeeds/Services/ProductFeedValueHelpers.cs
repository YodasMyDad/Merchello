using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.Products.Extensions;
using Merchello.Core.Products.Models;
using Merchello.Core.Warehouses.Models;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Shared, single-source-of-truth helpers used across Google Shopping, OpenAI, and built-in feed value resolvers.
/// </summary>
public static partial class ProductFeedValueHelpers
{
    internal const string ExplodedBundleStockStateKey = "exploded-bundle-stock";
    internal const string AllowedWarehouseIdsStateKey = "allowed-warehouse-ids";

    private const decimal KgToGrams = 1000m;
    private const decimal KgToPounds = 2.20462262185m;
    private const decimal KgToOunces = 35.2739619496m;

    private const decimal CmToMillimeters = 10m;
    private const decimal CmToMeters = 0.01m;
    private const decimal CmToInches = 0.3937007874m;
    private const decimal CmToFeet = 0.03280839895m;

    [GeneratedRegex(@"<(?:br|hr)\s*/?>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LineBreakTagRegex();

    [GeneratedRegex(@"</(?:p|div|li|h[1-6]|tr|blockquote|section|article)>", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex BlockClosingTagRegex();

    [GeneratedRegex(@"<(?:script|style)[^>]*>.*?</(?:script|style)>", RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled)]
    private static partial Regex ScriptStyleTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Compiled)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"[ \t\r\f\v]+", RegexOptions.Compiled)]
    private static partial Regex HorizontalWhitespaceRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.Compiled)]
    private static partial Regex ExcessiveNewlinesRegex();

    public static bool HasValidSale(Product product)
    {
        var sale = product.GetEffectiveSalePricing();
        return sale.IsOnSale && sale.CompareAtPrice.HasValue && sale.CompareAtPrice.Value > sale.EffectivePrice;
    }

    public static string? ResolveSupplierName(ProductRoot root)
    {
        var prioritizedSupplier = root.ProductRootWarehouses
            .OrderBy(x => x.PriorityOrder)
            .Select(x => x.Warehouse?.Supplier?.Name)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n));

        if (!string.IsNullOrWhiteSpace(prioritizedSupplier))
        {
            return prioritizedSupplier.Trim();
        }

        return root.ProductRootWarehouses
            .Select(x => x.Warehouse?.Supplier?.Name)
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n))
            ?.Trim();
    }

    public static IReadOnlyList<ProductWarehouse> ResolveRelevantProductWarehouses(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry) =>
        ResolveRelevantProductWarehousesCore(product, root, countryCode, scopeToTargetCountry, allowedWarehouseIds: null);

    private static IReadOnlyList<ProductWarehouse> ResolveRelevantProductWarehousesCore(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry,
        HashSet<Guid>? allowedWarehouseIds)
    {
        var all = allowedWarehouseIds != null
            ? product.ProductWarehouses.Where(pw => allowedWarehouseIds.Contains(pw.WarehouseId)).ToList()
            : product.ProductWarehouses.ToList();

        var rootWarehouses = allowedWarehouseIds != null
            ? root.ProductRootWarehouses.Where(prw => allowedWarehouseIds.Contains(prw.WarehouseId)).ToList()
            : root.ProductRootWarehouses.ToList();

        if (!scopeToTargetCountry ||
            string.IsNullOrWhiteSpace(countryCode) ||
            root.IsDigitalProduct ||
            rootWarehouses.Count == 0)
        {
            return all;
        }

        var eligibleWarehouseIds = rootWarehouses
            .Where(prw => prw.Warehouse != null && prw.Warehouse.CanServeCountry(countryCode))
            .Select(prw => prw.WarehouseId)
            .ToHashSet();

        if (eligibleWarehouseIds.Count == 0)
        {
            // If warehouses are configured with explicit service regions and none serve the country,
            // return empty so availability reflects regional stock accurately.
            var anyWarehouseHasRegions = rootWarehouses.Any(prw =>
                prw.Warehouse != null && prw.Warehouse.ServiceRegions.Count > 0);
            return anyWarehouseHasRegions ? [] : all;
        }

        return all.Where(pw => eligibleWarehouseIds.Contains(pw.WarehouseId)).ToList();
    }

    public static string ResolveAvailability(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry) =>
        ResolveAvailability(product, root, countryCode, scopeToTargetCountry, runContext: null);

    public static string ResolveAvailability(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry,
        ProductFeedRunContext? runContext)
    {
        if (!product.CanPurchase || !product.AvailableForPurchase)
        {
            return "out_of_stock";
        }

        if (root.IsDigitalProduct)
        {
            return product.IsPreOrder ? "preorder" : "in_stock";
        }

        if (TryResolveExplodedBundleStock(product, root, countryCode, scopeToTargetCountry, runContext, out var bundleHasUntracked, out var bundleTotalStock, out _))
        {
            return bundleHasUntracked || bundleTotalStock > 0
                ? (product.IsPreOrder ? "preorder" : "in_stock")
                : "out_of_stock";
        }

        var allowedWarehouseIds = runContext?.GetState<HashSet<Guid>>(AllowedWarehouseIdsStateKey);
        var relevantWarehouses = ResolveRelevantProductWarehousesCore(product, root, countryCode, scopeToTargetCountry, allowedWarehouseIds);
        if (relevantWarehouses.Count == 0)
        {
            if (allowedWarehouseIds != null &&
                (allowedWarehouseIds.Count == 0 ||
                 product.ProductWarehouses.Count > 0 ||
                 (root.ProductRootWarehouses.Count > 0 && !root.ProductRootWarehouses.Any(prw => allowedWarehouseIds.Contains(prw.WarehouseId)))))
            {
                return "out_of_stock";
            }

            // When scoped warehouses were explicitly excluded by region, check if any warehouse had regions blocking the country.
            var scopedRootWarehouses = allowedWarehouseIds != null
                ? root.ProductRootWarehouses.Where(prw => allowedWarehouseIds.Contains(prw.WarehouseId))
                : root.ProductRootWarehouses;
            if (scopeToTargetCountry &&
                !string.IsNullOrWhiteSpace(countryCode) &&
                scopedRootWarehouses.Any(prw => prw.Warehouse != null && prw.Warehouse.ServiceRegions.Count > 0))
            {
                return "out_of_stock";
            }

            return product.IsPreOrder ? "preorder" : "in_stock";
        }

        // Any untracked warehouse OR any tracked warehouse with positive sellable stock fulfills orders immediately.
        var hasAvailableStock = relevantWarehouses.Any(w => !w.TrackStock || (w.Stock - w.ReservedStock) > 0);
        if (hasAvailableStock)
        {
            return product.IsPreOrder ? "preorder" : "in_stock";
        }

        // When no physical stock is on hand, honor backorder / preorder capacity across relevant tracked warehouses.
        var allowsBackorder = relevantWarehouses.Any(w =>
            w.TrackStock &&
            w.AllowBackorder &&
            (!w.BackorderLimit.HasValue || Math.Max(0, w.ReservedStock - w.Stock) < w.BackorderLimit.Value));
        if (allowsBackorder)
        {
            return product.IsPreOrder ? "preorder" : "backorder";
        }

        return "out_of_stock";
    }

    /// <summary>
    /// Returns total sellable quantity across tracked relevant warehouses, or null when inventory is untracked (digital / unlimited).
    /// </summary>
    public static int? ResolveSellableStock(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry) =>
        ResolveSellableStock(product, root, countryCode, scopeToTargetCountry, runContext: null);

    public static int? ResolveSellableStock(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry,
        ProductFeedRunContext? runContext)
    {
        if (!product.CanPurchase || !product.AvailableForPurchase)
        {
            return 0;
        }

        if (root.IsDigitalProduct)
        {
            return null;
        }

        if (TryResolveExplodedBundleStock(product, root, countryCode, scopeToTargetCountry, runContext, out var bundleHasUntracked, out var bundleTotalStock, out _))
        {
            return bundleHasUntracked ? null : bundleTotalStock;
        }

        var allowedWarehouseIds = runContext?.GetState<HashSet<Guid>>(AllowedWarehouseIdsStateKey);
        var relevantWarehouses = ResolveRelevantProductWarehousesCore(product, root, countryCode, scopeToTargetCountry, allowedWarehouseIds);
        if (relevantWarehouses.Count == 0)
        {
            if (allowedWarehouseIds != null &&
                (allowedWarehouseIds.Count == 0 ||
                 product.ProductWarehouses.Count > 0 ||
                 (root.ProductRootWarehouses.Count > 0 && !root.ProductRootWarehouses.Any(prw => allowedWarehouseIds.Contains(prw.WarehouseId)))))
            {
                return 0;
            }

            var scopedRootWarehouses = allowedWarehouseIds != null
                ? root.ProductRootWarehouses.Where(prw => allowedWarehouseIds.Contains(prw.WarehouseId))
                : root.ProductRootWarehouses;
            if (scopeToTargetCountry &&
                !string.IsNullOrWhiteSpace(countryCode) &&
                scopedRootWarehouses.Any(prw => prw.Warehouse != null && prw.Warehouse.ServiceRegions.Count > 0))
            {
                return 0;
            }

            return null;
        }

        if (relevantWarehouses.Any(w => !w.TrackStock))
        {
            return null;
        }

        var total = 0;
        foreach (var pw in relevantWarehouses)
        {
            var available = pw.Stock - pw.ReservedStock;
            if (available > 0)
            {
                total += available;
            }
        }

        return total;
    }

    public static string ResolveStockLevel(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry,
        int defaultLowStockThreshold) =>
        ResolveStockLevel(product, root, countryCode, scopeToTargetCountry, defaultLowStockThreshold, runContext: null);

    public static string ResolveStockLevel(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry,
        int defaultLowStockThreshold,
        ProductFeedRunContext? runContext)
    {
        var availability = ResolveAvailability(product, root, countryCode, scopeToTargetCountry, runContext);
        if (availability != "in_stock")
        {
            return "out_of_stock";
        }

        if (root.IsDigitalProduct)
        {
            return "in_stock";
        }

        if (TryResolveExplodedBundleStock(product, root, countryCode, scopeToTargetCountry, runContext, out var bundleHasUntracked, out _, out var maxWarehouseBundleStock))
        {
            if (bundleHasUntracked)
            {
                return "in_stock";
            }

            var bundleThreshold = Math.Max(1, defaultLowStockThreshold);
            return maxWarehouseBundleStock > bundleThreshold ? "in_stock" : "low_stock";
        }

        var allowedWarehouseIds = runContext?.GetState<HashSet<Guid>>(AllowedWarehouseIdsStateKey);
        var relevantWarehouses = ResolveRelevantProductWarehousesCore(product, root, countryCode, scopeToTargetCountry, allowedWarehouseIds);
        if (relevantWarehouses.Count == 0 || relevantWarehouses.Any(w => !w.TrackStock))
        {
            return "in_stock";
        }

        var threshold = Math.Max(1, defaultLowStockThreshold);
        var anyHealthy = relevantWarehouses.Any(w =>
        {
            var sellable = w.Stock - w.ReservedStock;
            var reorderPoint = w.ReorderPoint ?? threshold;
            return sellable > reorderPoint;
        });

        return anyHealthy ? "in_stock" : "low_stock";
    }

    private static bool TryResolveExplodedBundleStock(
        Product product,
        ProductRoot root,
        string? countryCode,
        bool scopeToTargetCountry,
        ProductFeedRunContext? runContext,
        out bool hasUntrackedWarehouse,
        out int totalTrackedStock,
        out int maxTrackedWarehouseStock)
    {
        hasUntrackedWarehouse = false;
        totalTrackedStock = 0;
        maxTrackedWarehouseStock = 0;

        if (!product.IsBundle || product.BundleFulfilmentMode != BundleFulfilmentMode.ExplodeComponents)
        {
            return false;
        }

        var bundleStockMap = runContext?.GetState<Dictionary<Guid, Dictionary<Guid, (int AvailableStock, bool IsTracked)>>>(
            ExplodedBundleStockStateKey);
        if (bundleStockMap == null || !bundleStockMap.TryGetValue(product.Id, out var perWarehouse))
        {
            return false;
        }

        var allowedWarehouseIds = runContext?.GetState<HashSet<Guid>>(AllowedWarehouseIdsStateKey);
        var scopedRootWarehouses = allowedWarehouseIds != null
            ? root.ProductRootWarehouses.Where(prw => allowedWarehouseIds.Contains(prw.WarehouseId)).ToList()
            : root.ProductRootWarehouses.ToList();

        HashSet<Guid>? eligibleWarehouseIds = null;
        if (scopeToTargetCountry &&
            !string.IsNullOrWhiteSpace(countryCode) &&
            scopedRootWarehouses.Count > 0)
        {
            var matching = scopedRootWarehouses
                .Where(prw => prw.Warehouse != null && prw.Warehouse.CanServeCountry(countryCode))
                .Select(prw => prw.WarehouseId)
                .ToHashSet();

            if (matching.Count > 0)
            {
                eligibleWarehouseIds = matching;
            }
            else if (scopedRootWarehouses.Any(prw => prw.Warehouse != null && prw.Warehouse.ServiceRegions.Count > 0))
            {
                // All configured warehouses explicitly exclude this country
                return true;
            }
        }

        IEnumerable<KeyValuePair<Guid, (int AvailableStock, bool IsTracked)>> filtered = perWarehouse;
        if (allowedWarehouseIds != null)
        {
            filtered = filtered.Where(kvp => allowedWarehouseIds.Contains(kvp.Key));
        }

        if (eligibleWarehouseIds != null)
        {
            filtered = filtered.Where(kvp => eligibleWarehouseIds.Contains(kvp.Key));
        }

        var entries = filtered.Select(kvp => kvp.Value).ToList();

        if (entries.Count == 0)
        {
            return true;
        }

        foreach (var (availableStock, isTracked) in entries)
        {
            if (!isTracked)
            {
                hasUntrackedWarehouse = true;
                return true;
            }

            if (availableStock > 0)
            {
                totalTrackedStock += availableStock;
                if (availableStock > maxTrackedWarehouseStock)
                {
                    maxTrackedWarehouseStock = availableStock;
                }
            }
        }

        return true;
    }

    public static IReadOnlyList<ProductPackage> ResolvePackages(Product product, ProductRoot root) =>
        product.PackageConfigurations.Count > 0
            ? product.PackageConfigurations
            : root.DefaultPackageConfigurations;

    public static decimal? ResolveTotalWeightKg(Product product, ProductRoot root)
    {
        var packages = ResolvePackages(product, root);
        if (packages.Count == 0)
        {
            return null;
        }

        var total = packages.Sum(p => p.Weight);
        return total > 0m ? total : null;
    }

    public static (decimal? LengthCm, decimal? WidthCm, decimal? HeightCm) ResolvePrimaryDimensionsCm(
        Product product,
        ProductRoot root)
    {
        var packages = ResolvePackages(product, root);
        var packageWithDims = packages.FirstOrDefault(p =>
            p.LengthCm is > 0m || p.WidthCm is > 0m || p.HeightCm is > 0m);

        if (packageWithDims == null)
        {
            return (null, null, null);
        }

        return (
            packageWithDims.LengthCm is > 0m ? packageWithDims.LengthCm : null,
            packageWithDims.WidthCm is > 0m ? packageWithDims.WidthCm : null,
            packageWithDims.HeightCm is > 0m ? packageWithDims.HeightCm : null);
    }

    public static (decimal Value, string Unit) ConvertWeight(decimal weightKg, string? targetUnit)
    {
        var normalized = NormalizeWeightUnit(targetUnit);
        var converted = normalized switch
        {
            "g" => Math.Round(weightKg * KgToGrams, 2, MidpointRounding.AwayFromZero),
            "lb" => Math.Round(weightKg * KgToPounds, 3, MidpointRounding.AwayFromZero),
            "oz" => Math.Round(weightKg * KgToOunces, 2, MidpointRounding.AwayFromZero),
            _ => Math.Round(weightKg, 3, MidpointRounding.AwayFromZero)
        };

        return (converted, normalized);
    }

    public static string NormalizeWeightUnit(string? unit)
    {
        return unit?.Trim().ToLowerInvariant() switch
        {
            "g" or "gram" or "grams" => "g",
            "lb" or "lbs" or "pound" or "pounds" => "lb",
            "oz" or "ounce" or "ounces" => "oz",
            _ => "kg"
        };
    }

    public static (decimal Value, string Unit) ConvertDimension(decimal valueCm, string? targetUnit)
    {
        var normalized = NormalizeDimensionUnit(targetUnit);
        var converted = normalized switch
        {
            "mm" => Math.Round(valueCm * CmToMillimeters, 2, MidpointRounding.AwayFromZero),
            "m" => Math.Round(valueCm * CmToMeters, 4, MidpointRounding.AwayFromZero),
            "in" => Math.Round(valueCm * CmToInches, 2, MidpointRounding.AwayFromZero),
            "ft" => Math.Round(valueCm * CmToFeet, 3, MidpointRounding.AwayFromZero),
            _ => Math.Round(valueCm, 2, MidpointRounding.AwayFromZero)
        };

        return (converted, normalized);
    }

    public static string NormalizeDimensionUnit(string? unit)
    {
        return unit?.Trim().ToLowerInvariant() switch
        {
            "in" or "inch" or "inches" => "in",
            "mm" => "mm",
            "m" => "m",
            "ft" => "ft",
            _ => "cm"
        };
    }

    public static string FormatDecimalInvariant(decimal value) =>
        value.ToString("0.###", CultureInfo.InvariantCulture);

    public static HashSet<Guid> ParseVariantOptionValueIds(string? variantOptionsKey)
    {
        var ids = new HashSet<Guid>();
        if (string.IsNullOrWhiteSpace(variantOptionsKey))
        {
            return ids;
        }

        foreach (var part in variantOptionsKey.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var id) && id != Guid.Empty)
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    public static string? InferVariantOptionValue(Product product, ProductRoot root, string optionAliasOrName)
    {
        if (string.IsNullOrWhiteSpace(optionAliasOrName))
        {
            return null;
        }

        var normalizedTarget = optionAliasOrName.Trim();
        var options = root.ProductOptions
            .Where(o => o.IsVariant &&
                        (string.Equals(o.OptionTypeAlias, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(o.Alias, normalizedTarget, StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(o.Name, normalizedTarget, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        if (options.Count == 0)
        {
            return null;
        }

        var selectedValueIds = ParseVariantOptionValueIds(product.VariantOptionsKey);
        if (selectedValueIds.Count > 0)
        {
            foreach (var option in options)
            {
                var matched = option.ProductOptionValues
                    .OrderBy(v => v.SortOrder)
                    .FirstOrDefault(v => selectedValueIds.Contains(v.Id) && !string.IsNullOrWhiteSpace(v.Name));

                if (matched != null)
                {
                    return matched.Name!.Trim();
                }
            }

            return null;
        }

        if (string.IsNullOrWhiteSpace(product.Name))
        {
            return null;
        }

        var nameTokens = product.Name
            .Split([' ', '-', '/', ',', '(', ')', '|', ':'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var option in options)
        {
            foreach (var value in option.ProductOptionValues.OrderBy(v => v.SortOrder))
            {
                var candidate = value.Name?.Trim();
                if (string.IsNullOrWhiteSpace(candidate))
                {
                    continue;
                }

                if (string.Equals(product.Name.Trim(), candidate, StringComparison.OrdinalIgnoreCase) ||
                    nameTokens.Any(token => string.Equals(token, candidate, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// Extracts a key-value dictionary of selected variant options for OpenAI's <c>variant_dict</c> field.
    /// </summary>
    public static Dictionary<string, string> ExtractVariantDictionary(Product product, ProductRoot root)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var selectedIds = ParseVariantOptionValueIds(product.VariantOptionsKey);

        foreach (var option in root.ProductOptions.Where(o => o.IsVariant).OrderBy(o => o.SortOrder))
        {
            var key = NormalizeVariantDictKey(option.OptionTypeAlias ?? option.Alias ?? option.Name);
            if (string.IsNullOrWhiteSpace(key))
            {
                continue;
            }

            ProductOptionValue? matched = null;
            if (selectedIds.Count > 0)
            {
                matched = option.ProductOptionValues
                    .OrderBy(v => v.SortOrder)
                    .FirstOrDefault(v => selectedIds.Contains(v.Id) && !string.IsNullOrWhiteSpace(v.Name));
            }

            if (matched != null && !string.IsNullOrWhiteSpace(matched.Name))
            {
                dict[key] = matched.Name.Trim();
            }
        }

        // Supplement with explicit shopping feed variant attributes if missing
        if (!dict.ContainsKey("color") && !string.IsNullOrWhiteSpace(product.ShoppingFeedColour))
        {
            dict["color"] = product.ShoppingFeedColour.Trim();
        }

        if (!dict.ContainsKey("size") && !string.IsNullOrWhiteSpace(product.ShoppingFeedSize))
        {
            dict["size"] = product.ShoppingFeedSize.Trim();
        }

        if (!dict.ContainsKey("material") && !string.IsNullOrWhiteSpace(product.ShoppingFeedMaterial))
        {
            dict["material"] = product.ShoppingFeedMaterial.Trim();
        }

        return dict;
    }

    private static string NormalizeVariantDictKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var normalized = raw.Trim().ToLowerInvariant().Replace(" ", "_").Replace("-", "_");
        return normalized == "colour" ? "color" : normalized;
    }

    public static string? ExtractTipTapMarkup(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();

        try
        {
            using var document = JsonDocument.Parse(trimmed);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("markup", out var markupElement) &&
                markupElement.ValueKind == JsonValueKind.String)
            {
                var markup = markupElement.GetString();
                return string.IsNullOrWhiteSpace(markup) ? null : markup.Trim();
            }
        }
        catch (JsonException)
        {
            // Not TipTap JSON; preserve raw value.
        }

        return trimmed;
    }

    public static string? StripHtmlToPlainText(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var text = ScriptStyleTagRegex().Replace(value, " ");
        text = LineBreakTagRegex().Replace(text, "\n");
        text = BlockClosingTagRegex().Replace(text, "\n");
        text = HtmlTagRegex().Replace(text, " ");
        text = WebUtility.HtmlDecode(text);
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");

        // Normalize spaces per line while preserving paragraph breaks
        var lines = text.Split('\n')
            .Select(line => HorizontalWhitespaceRegex().Replace(line, " ").Trim())
            .ToArray();

        text = string.Join("\n", lines);
        text = ExcessiveNewlinesRegex().Replace(text, "\n\n").Trim();

        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    public static string TruncateText(string value, int maxLength)
    {
        if (string.IsNullOrEmpty(value) || value.Length <= maxLength)
        {
            return value;
        }

        var sliced = value[..maxLength];
        var lastSpace = sliced.LastIndexOf(' ');
        if (lastSpace > maxLength - 25 && lastSpace > 0)
        {
            sliced = sliced[..lastSpace];
        }

        return sliced.TrimEnd();
    }

    public static bool ContainsHtmlTags(string? value) =>
        !string.IsNullOrWhiteSpace(value) && HtmlTagRegex().IsMatch(value);

    /// <summary>
    /// Validates GTIN-8, GTIN-12 (UPC), GTIN-13 (EAN), or GTIN-14 format and GS1 check digit.
    /// </summary>
    public static bool IsValidGtin(string? rawGtin)
    {
        if (string.IsNullOrWhiteSpace(rawGtin))
        {
            return false;
        }

        var digits = new StringBuilder(rawGtin.Length);
        foreach (var ch in rawGtin)
        {
            if (char.IsDigit(ch))
            {
                digits.Append(ch);
            }
            else if (ch is not ('-' or ' '))
            {
                return false;
            }
        }

        if (digits.Length is not (8 or 12 or 13 or 14))
        {
            return false;
        }

        var sum = 0;
        var length = digits.Length;
        for (var i = 0; i < length - 1; i++)
        {
            var digit = digits[i] - '0';
            var weight = ((length - 2 - i) % 2 == 0) ? 3 : 1;
            sum += digit * weight;
        }

        var expectedCheckDigit = (10 - (sum % 10)) % 10;
        var actualCheckDigit = digits[length - 1] - '0';
        return expectedCheckDigit == actualCheckDigit;
    }

    public static string? AppendUtmParameters(string? url, string? utmSource, string? utmMedium, string? utmCampaign)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        var hasSource = !string.IsNullOrWhiteSpace(utmSource);
        var hasMedium = !string.IsNullOrWhiteSpace(utmMedium);
        var hasCampaign = !string.IsNullOrWhiteSpace(utmCampaign);
        if (!hasSource && !hasMedium && !hasCampaign)
        {
            return url;
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url;
        }

        var builder = new UriBuilder(uri);
        var existingQuery = builder.Query.TrimStart('?');
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(existingQuery))
        {
            parts.Add(existingQuery);
        }

        if (hasSource) parts.Add($"utm_source={Uri.EscapeDataString(utmSource!.Trim())}");
        if (hasMedium) parts.Add($"utm_medium={Uri.EscapeDataString(utmMedium!.Trim())}");
        if (hasCampaign) parts.Add($"utm_campaign={Uri.EscapeDataString(utmCampaign!.Trim())}");

        builder.Query = string.Join("&", parts);
        return builder.Uri.ToString();
    }
}
