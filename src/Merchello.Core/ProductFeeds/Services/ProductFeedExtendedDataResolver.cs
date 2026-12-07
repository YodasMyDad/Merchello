using System.Globalization;
using System.Text.Json;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Core.ProductFeeds.Services;

/// <summary>
/// Reads a custom property value from <c>ProductRoot.ExtendedData</c> or Umbraco Element Type
/// <c>ProductRoot.ElementPropertyData</c> JSON.
/// </summary>
public class ProductFeedExtendedDataResolver : IProductFeedValueResolver, IProductFeedResolverMetadata
{
    public string Alias => "extended-data";
    public string Description => "Reads a key from ProductRoot ExtendedData or Element Type properties.";
    public string DisplayName => "Extended Data / Element Property";
    public string? HelpText => "Looks up a custom key from ProductRoot.ExtendedData or ElementPropertyData (with TipTap/HTML unwrapping).";
    public bool SupportsArgs => true;
    public string? ArgsHelpText => "Required: 'key'. Optional: 'source' ('auto'|'extendedData'|'elementProperty', default 'auto'), 'default', 'stripHtml' ('true'|'false', default 'true').";
    public string? ArgsExampleJson => """{"key": "careInstructions", "source": "auto", "stripHtml": "true"}""";

    public Task<string?> ResolveAsync(
        ProductFeedResolverContext context,
        IReadOnlyDictionary<string, string> args,
        CancellationToken cancellationToken = default)
    {
        if (!args.TryGetValue("key", out var key) || string.IsNullOrWhiteSpace(key))
        {
            return Task.FromResult<string?>(null);
        }

        var trimmedKey = key.Trim();
        var source = args.TryGetValue("source", out var src) && !string.IsNullOrWhiteSpace(src)
            ? src.Trim().ToLowerInvariant()
            : "auto";
        var stripHtml = !args.TryGetValue("stripHtml", out var stripRaw) ||
                        !string.Equals(stripRaw.Trim(), "false", StringComparison.OrdinalIgnoreCase);

        string? resolved = null;

        if (source is "auto" or "extendeddata")
        {
            resolved = ReadFromExtendedData(context.ProductRoot.ExtendedData, trimmedKey);
        }

        if (string.IsNullOrWhiteSpace(resolved) && source is "auto" or "elementproperty")
        {
            resolved = ReadFromElementPropertyData(context.ProductRoot.ElementPropertyData, trimmedKey);
        }

        if (!string.IsNullOrWhiteSpace(resolved))
        {
            resolved = ProductFeedValueHelpers.ExtractTipTapMarkup(resolved) ?? resolved;
            if (stripHtml)
            {
                resolved = ProductFeedValueHelpers.StripHtmlToPlainText(resolved);
            }
        }

        if (string.IsNullOrWhiteSpace(resolved) &&
            args.TryGetValue("default", out var fallback) &&
            !string.IsNullOrWhiteSpace(fallback))
        {
            resolved = fallback.Trim();
        }

        return Task.FromResult<string?>(string.IsNullOrWhiteSpace(resolved) ? null : resolved.Trim());
    }

    private static string? ReadFromExtendedData(Dictionary<string, object> extendedData, string key)
    {
        if (extendedData.Count == 0)
        {
            return null;
        }

        foreach (var (existingKey, rawValue) in extendedData)
        {
            if (!string.Equals(existingKey, key, StringComparison.OrdinalIgnoreCase) || rawValue == null)
            {
                continue;
            }

            var unwrapped = rawValue.UnwrapJsonElement();
            return unwrapped switch
            {
                null => null,
                bool b => b ? "true" : "false",
                IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
                _ => unwrapped.ToString()
            };
        }

        return null;
    }

    private static string? ReadFromElementPropertyData(string? elementPropertyData, string key)
    {
        if (string.IsNullOrWhiteSpace(elementPropertyData))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(elementPropertyData);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var property in doc.RootElement.EnumerateObject())
            {
                if (!string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                return property.Value.ValueKind switch
                {
                    JsonValueKind.Null or JsonValueKind.Undefined => null,
                    JsonValueKind.String => property.Value.GetString(),
                    JsonValueKind.True => "true",
                    JsonValueKind.False => "false",
                    JsonValueKind.Number => property.Value.GetRawText(),
                    JsonValueKind.Array => string.Join(", ", property.Value.EnumerateArray()
                        .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : e.GetRawText())
                        .Where(s => !string.IsNullOrWhiteSpace(s))),
                    JsonValueKind.Object => property.Value.TryGetProperty("markup", out var markup) &&
                                            markup.ValueKind == JsonValueKind.String
                        ? markup.GetString()
                        : property.Value.GetRawText(),
                    _ => null
                };
            }
        }
        catch (JsonException)
        {
            // Ignore invalid ElementPropertyData JSON.
        }

        return null;
    }
}
