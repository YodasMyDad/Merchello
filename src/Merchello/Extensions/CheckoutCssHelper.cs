using System.Globalization;
using System.Text.RegularExpressions;

namespace Merchello.Extensions;

/// <summary>
/// Safe CSS sanitization and color conversion helpers for Razor checkout views.
/// </summary>
public static partial class CheckoutCssHelper
{
    [GeneratedRegex(@"^#([0-9a-fA-F]{3}|[0-9a-fA-F]{6})$")]
    private static partial Regex HexColorPattern();

    [GeneratedRegex(@"^[a-zA-Z]{3,20}$")]
    private static partial Regex NamedColorPattern();

    /// <summary>
    /// Whitelists safe CSS font-family characters to prevent style tag breakout and CSS injection.
    /// </summary>
    public static string SanitizeFontFamily(string? value, string fallback = "system-ui")
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var sanitized = new string(value.Where(c =>
            char.IsLetterOrDigit(c) || c is ' ' or ',' or '-' or '_').ToArray()).Trim();

        return string.IsNullOrWhiteSpace(sanitized) ? fallback : sanitized;
    }

    /// <summary>
    /// Validates a CSS color value (hex #RGB/#RRGGBB or simple named color) with safe fallback.
    /// </summary>
    public static string SanitizeColor(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var trimmed = value.Trim();
        if (HexColorPattern().IsMatch(trimmed) || NamedColorPattern().IsMatch(trimmed))
        {
            return trimmed;
        }

        return fallback;
    }

    /// <summary>
    /// Converts a hex color (#RGB or #RRGGBB) into a space-separated RGB triplet (e.g., "0 102 255")
    /// for Tailwind CSS opacity-modifier custom properties.
    /// </summary>
    public static string ToRgbTriplet(string? hexColor, string fallbackTriplet)
    {
        if (string.IsNullOrWhiteSpace(hexColor))
        {
            return fallbackTriplet;
        }

        var trimmed = hexColor.Trim();
        if (!HexColorPattern().IsMatch(trimmed))
        {
            return fallbackTriplet;
        }

        var hex = trimmed[1..];
        if (hex.Length == 3)
        {
            hex = string.Concat(hex[0], hex[0], hex[1], hex[1], hex[2], hex[2]);
        }

        if (byte.TryParse(hex[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) &&
            byte.TryParse(hex[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) &&
            byte.TryParse(hex[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
        {
            return $"{r} {g} {b}";
        }

        return fallbackTriplet;
    }

    /// <summary>
    /// Validates a CSS background image URL (allows relative / paths or https:// URLs without quotes/parens).
    /// </summary>
    public static string? SanitizeBackgroundUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\'') || trimmed.Contains('"') || trimmed.Contains('(') || trimmed.Contains(')') || trimmed.Contains('<') || trimmed.Contains('>'))
        {
            return null;
        }

        if (trimmed.StartsWith('/') && !trimmed.StartsWith("//"))
        {
            return trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) &&
            parsed.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
        {
            return parsed.AbsoluteUri;
        }

        return null;
    }
}
