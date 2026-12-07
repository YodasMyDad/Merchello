using System.Globalization;
using System.Text.Json;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Produces structured newline-delimited product highlights (emitted as repeated <c>g:product_highlight</c>
/// tags in Google XML or structured highlights in OpenAI feeds).
/// </summary>
public class ProductFeedHighlightsResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "product-highlights";
    public string Description => "Extracts or generates concise product highlights (newline-separated for repeatable tags).";
    public string DisplayName => "Product Highlights";
    public string? HelpText => "Reads highlights from ExtendedData/ElementPropertyData (if 'key' is specified) or builds scannable bullet points from product attributes. Google requires at least 2 highlights when present.";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Optional: 'key' (ExtendedData/ElementProperty key containing string array or newline-separated bullets), 'max' (default 6, max 10), 'min' (default 2).";
    public string? ArgsExampleJson => """{"key": "highlights", "max": "6", "min": "2"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        var max = 6;
        if (args.TryGetValue("max", out var maxRaw) &&
            int.TryParse(maxRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMax) &&
            parsedMax > 0)
        {
            max = Math.Clamp(parsedMax, 1, 10);
        }

        var min = 2;
        if (args.TryGetValue("min", out var minRaw) &&
            int.TryParse(minRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMin) &&
            parsedMin >= 1)
        {
            min = Math.Min(parsedMin, max);
        }

        var highlights = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddHighlight(string? raw)
        {
            var cleaned = ProductFeedValueHelpers.StripHtmlToPlainText(raw)?.Trim();
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                return;
            }

            cleaned = ProductFeedValueHelpers.TruncateText(cleaned.Replace('\n', ' '), 150);
            if (!string.IsNullOrWhiteSpace(cleaned) && seen.Add(cleaned))
            {
                highlights.Add(cleaned);
            }
        }

        if (args.TryGetValue("key", out var key) && !string.IsNullOrWhiteSpace(key))
        {
            foreach (var item in ReadHighlightsFromKey(context, key.Trim()))
            {
                AddHighlight(item);
            }
        }

        if (highlights.Count < min)
        {
            var product = context.Product;
            var root = context.ProductRoot;

            var brand = !string.IsNullOrWhiteSpace(product.ShoppingFeedBrand)
                ? product.ShoppingFeedBrand
                : root.ShoppingFeedBrand;
            if (!string.IsNullOrWhiteSpace(brand)) AddHighlight($"Brand: {brand.Trim()}");

            var material = product.ShoppingFeedMaterial ??
                           ProductFeedValueHelpers.InferVariantOptionValue(product, root, "material");
            if (!string.IsNullOrWhiteSpace(material)) AddHighlight($"Material: {material.Trim()}");

            var color = product.ShoppingFeedColour ??
                        ProductFeedValueHelpers.InferVariantOptionValue(product, root, "colour") ??
                        ProductFeedValueHelpers.InferVariantOptionValue(product, root, "color");
            if (!string.IsNullOrWhiteSpace(color)) AddHighlight($"Color: {color.Trim()}");

            var size = product.ShoppingFeedSize ??
                       ProductFeedValueHelpers.InferVariantOptionValue(product, root, "size");
            if (!string.IsNullOrWhiteSpace(size)) AddHighlight($"Size: {size.Trim()}");

            if (!string.IsNullOrWhiteSpace(root.ProductType?.Name))
            {
                AddHighlight($"Category: {root.ProductType.Name.Trim()}");
            }

            foreach (var filter in product.Filters.OrderBy(f => f.SortOrder))
            {
                if (highlights.Count >= max)
                {
                    break;
                }

                if (!string.IsNullOrWhiteSpace(filter.Name))
                {
                    var groupName = filter.ParentGroup?.Name?.Trim();
                    AddHighlight(!string.IsNullOrWhiteSpace(groupName)
                        ? $"{groupName}: {filter.Name.Trim()}"
                        : filter.Name.Trim());
                }
            }
        }

        if (highlights.Count < min)
        {
            return Task.FromResult<string?>(null);
        }

        return Task.FromResult<string?>(string.Join("\n", highlights.Take(max)));
    }

    private static List<string> ReadHighlightsFromKey(ProductFeedResolverContext context, string key)
    {
        List<string> results = [];

        if (context.ProductRoot.ExtendedData.TryGetValue(key, out var extRaw) && extRaw != null)
        {
            if (extRaw is JsonElement jsonEl)
            {
                results.AddRange(ExtractJsonElementItems(jsonEl));
            }
            else
            {
                results.AddRange(ExtractStringItems(extRaw.UnwrapJsonElement()));
            }
        }

        if (!string.IsNullOrWhiteSpace(context.ProductRoot.ElementPropertyData))
        {
            try
            {
                using var doc = JsonDocument.Parse(context.ProductRoot.ElementPropertyData);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var prop in doc.RootElement.EnumerateObject())
                    {
                        if (!string.Equals(prop.Name, key, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in prop.Value.EnumerateArray())
                            {
                                var str = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
                                if (!string.IsNullOrWhiteSpace(str))
                                {
                                    results.Add(str);
                                }
                            }
                        }
                        else
                        {
                            var str = prop.Value.ValueKind == JsonValueKind.String
                                ? ProductFeedValueHelpers.ExtractTipTapMarkup(prop.Value.GetString())
                                : prop.Value.ToString();
                            results.AddRange(SplitDelimitedHighlights(str));
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // Malformed ElementPropertyData JSON; safely ignore.
            }
        }

        return results;
    }

    private static List<string> ExtractJsonElementItems(JsonElement element)
    {
        List<string> items = [];
        if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var el in element.EnumerateArray())
            {
                var str = el.ValueKind == JsonValueKind.String ? el.GetString() : el.ToString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    items.Add(str);
                }
            }

            return items;
        }

        if (element.ValueKind == JsonValueKind.String)
        {
            var raw = element.GetString();
            items.AddRange(SplitDelimitedHighlights(ProductFeedValueHelpers.ExtractTipTapMarkup(raw)));
            return items;
        }

        var fallback = element.UnwrapJsonElement()?.ToString();
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            items.Add(fallback);
        }

        return items;
    }

    private static IEnumerable<string> ExtractStringItems(object? unwrapped)
    {
        if (unwrapped == null)
        {
            yield break;
        }

        if (unwrapped is JsonElement jsonEl)
        {
            foreach (var item in ExtractJsonElementItems(jsonEl))
            {
                yield return item;
            }
            yield break;
        }

        if (unwrapped is string text)
        {
            var trimmed = text.Trim();
            if (trimmed.StartsWith('['))
            {
                List<string>? parsedArray = null;
                try
                {
                    using var doc = JsonDocument.Parse(trimmed);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        parsedArray = ExtractJsonElementItems(doc.RootElement);
                    }
                }
                catch (JsonException)
                {
                    // Fall back to delimited string splitting
                }

                if (parsedArray != null)
                {
                    foreach (var item in parsedArray)
                    {
                        yield return item;
                    }
                    yield break;
                }
            }

            foreach (var item in SplitDelimitedHighlights(text))
            {
                yield return item;
            }
            yield break;
        }

        if (unwrapped is IEnumerable<object> enumerable)
        {
            foreach (var element in enumerable)
            {
                var str = element?.UnwrapJsonElement()?.ToString();
                if (!string.IsNullOrWhiteSpace(str))
                {
                    yield return str;
                }
            }
            yield break;
        }

        var fallback = unwrapped.ToString();
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            yield return fallback;
        }
    }

    private static IEnumerable<string> SplitDelimitedHighlights(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            yield break;
        }

        var plain = ProductFeedValueHelpers.StripHtmlToPlainText(text) ?? text;
        foreach (var part in plain.Split(['\n', '|'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!string.IsNullOrWhiteSpace(part))
            {
                yield return part.TrimStart('-', '*', '•', ' ');
            }
        }
    }
}
