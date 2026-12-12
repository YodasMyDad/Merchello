using System.Text.RegularExpressions;

namespace Merchello.Core.Products.Extensions;

/// <summary>
/// Validation and normalization helpers for product option aliases and CSS hex colors.
/// </summary>
public static partial class ProductInputValidation
{
    public const string DefaultFallbackHexColor = "#ccc";

    private const int MaxViewAliasLength = 200;

    [GeneratedRegex(@"^[a-zA-Z0-9_-]{1,100}$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex OptionAliasRegex();

    [GeneratedRegex(@"[^a-zA-Z0-9_-]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex InvalidAliasCharsRegex();

    [GeneratedRegex(@"-{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex RepeatedHyphensRegex();

    [GeneratedRegex(@"^#(?:[0-9a-fA-F]{3}|[0-9a-fA-F]{4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 200)]
    private static partial Regex CssHexColorRegex();

    /// <summary>
    /// Validates that a product option alias matches <c>^[a-zA-Z0-9_-]{1,100}$</c>.
    /// </summary>
    public static bool IsValidOptionAlias(string? alias)
    {
        if (string.IsNullOrWhiteSpace(alias))
        {
            return false;
        }

        return OptionAliasRegex().IsMatch(alias.Trim());
    }

    /// <summary>
    /// Validates that a product view alias (trimmed) is a safe single view-file name: 1-200 characters with no path
    /// separators (<c>/</c>, <c>\</c>), no <c>..</c>, no <c>:</c>, no leading <c>~</c> and no control characters.
    /// Dots and spaces are allowed, so view files such as <c>Product.Gallery.cshtml</c> or <c>Gift Card.cshtml</c>
    /// (offered by <c>GetAvailableViews()</c>) keep working.
    /// </summary>
    public static bool IsValidViewAlias(string? viewAlias)
    {
        if (string.IsNullOrWhiteSpace(viewAlias))
        {
            return false;
        }

        var alias = viewAlias.AsSpan().Trim();
        return alias.Length <= MaxViewAliasLength &&
            alias[0] != '~' &&
            !alias.Contains("..", StringComparison.Ordinal) &&
            alias.IndexOfAny('/', '\\', ':') < 0 &&
            !alias.ContainsAnyInRange('\u0000', '\u001f') &&
            !alias.ContainsAnyInRange('\u007f', '\u009f');
    }

    /// <summary>
    /// Converts a display name into a valid option alias slug matching <c>^[a-zA-Z0-9_-]{1,100}$</c>,
    /// or <see langword="null"/> if no valid characters remain.
    /// </summary>
    public static string? SlugifyOptionAlias(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = InvalidAliasCharsRegex().Replace(value.Trim().ToLowerInvariant(), "-");
        normalized = RepeatedHyphensRegex().Replace(normalized, "-").Trim('-');
        if (normalized.Length > 100)
        {
            normalized = normalized[..100].TrimEnd('-');
        }

        return string.IsNullOrEmpty(normalized) ? null : normalized;
    }

    /// <summary>
    /// Returns <see langword="true"/> if <paramref name="hexColor"/> is a strict 3-, 4-, 6-, or 8-digit CSS hex color.
    /// </summary>
    public static bool IsValidCssHexColor(string? hexColor)
    {
        if (string.IsNullOrWhiteSpace(hexColor))
        {
            return false;
        }

        return CssHexColorRegex().IsMatch(hexColor.Trim());
    }

    /// <summary>
    /// Attempts to validate and normalize an optional CSS hex color.
    /// Null or whitespace values normalize to <see langword="null"/> and return <see langword="true"/>.
    /// Non-empty invalid values return <see langword="false"/>.
    /// </summary>
    public static bool TryNormalizeCssHexColor(string? hexColor, out string? normalized)
    {
        if (string.IsNullOrWhiteSpace(hexColor))
        {
            normalized = null;
            return true;
        }

        var trimmed = hexColor.Trim();
        if (CssHexColorRegex().IsMatch(trimmed))
        {
            normalized = trimmed;
            return true;
        }

        normalized = null;
        return false;
    }

    /// <summary>
    /// Returns the trimmed CSS hex color if valid; otherwise <see langword="null"/>.
    /// </summary>
    public static string? NormalizeCssHexColor(string? hexColor)
    {
        return TryNormalizeCssHexColor(hexColor, out var normalized) ? normalized : null;
    }

    /// <summary>
    /// Returns the trimmed CSS hex color if valid; otherwise <paramref name="fallback"/>.
    /// </summary>
    public static string SanitizeCssHexColor(string? hexColor, string fallback = DefaultFallbackHexColor)
    {
        if (TryNormalizeCssHexColor(hexColor, out var normalized) && !string.IsNullOrEmpty(normalized))
        {
            return normalized;
        }

        return CssHexColorRegex().IsMatch(fallback) ? fallback : DefaultFallbackHexColor;
    }
}
