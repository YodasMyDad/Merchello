using System.Text.Json;

namespace Merchello.Core.Accounting.Extensions;

/// <summary>
/// Normalization and matching helpers for <see cref="Models.Invoice.TagsJson"/>.
/// </summary>
public static class InvoiceTagHelper
{
    public const int MaxTagsPerInvoice = 50;
    public const int MaxTagLength = 50;

    /// <summary>
    /// Trims, bounds, and deduplicates tags case-insensitively while preserving first-seen casing.
    /// </summary>
    public static List<string> NormalizeTags(IEnumerable<string>? tags)
    {
        if (tags == null)
        {
            return [];
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawTag in tags)
        {
            if (string.IsNullOrWhiteSpace(rawTag))
            {
                continue;
            }

            var trimmed = rawTag.Trim();
            if (trimmed.Length > MaxTagLength)
            {
                trimmed = trimmed[..MaxTagLength].Trim();
            }

            if (trimmed.Length == 0 || !seen.Add(trimmed))
            {
                continue;
            }

            result.Add(trimmed);
            if (result.Count >= MaxTagsPerInvoice)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>
    /// Parses a JSON-serialized tag array safely, returning an empty list on null/invalid JSON.
    /// </summary>
    public static List<string> ParseTags(string? tagsJson)
    {
        if (string.IsNullOrWhiteSpace(tagsJson))
        {
            return [];
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<List<string>>(tagsJson);
            return parsed is { Count: > 0 } ? NormalizeTags(parsed) : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>
    /// Checks whether a serialized tag JSON array contains the specified tag (case-insensitive exact match).
    /// </summary>
    public static bool ContainsTag(string? tagsJson, string tag)
    {
        if (string.IsNullOrWhiteSpace(tagsJson) || string.IsNullOrWhiteSpace(tag))
        {
            return false;
        }

        var target = tag.Trim();
        return ParseTags(tagsJson).Any(t => string.Equals(t, target, StringComparison.OrdinalIgnoreCase));
    }
}
