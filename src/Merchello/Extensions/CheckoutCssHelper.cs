using System.Globalization;
using System.Text.RegularExpressions;
using Merchello.Core.Upsells.Models;

namespace Merchello.Extensions;

/// <summary>
/// Safe CSS sanitization and color conversion helpers for Razor checkout views.
/// </summary>
public static partial class CheckoutCssHelper
{
    private static readonly Dictionary<string, string> NamedColorRgbMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["black"] = "0 0 0",
        ["white"] = "255 255 255",
        ["red"] = "255 0 0",
        ["green"] = "0 128 0",
        ["blue"] = "0 0 255",
        ["navy"] = "0 0 128",
        ["gray"] = "128 128 128",
        ["grey"] = "128 128 128",
        ["silver"] = "192 192 192",
        ["maroon"] = "128 0 0",
        ["olive"] = "128 128 0",
        ["lime"] = "0 255 0",
        ["aqua"] = "0 255 255",
        ["teal"] = "0 128 128",
        ["purple"] = "128 0 128",
        ["fuchsia"] = "255 0 255",
        ["yellow"] = "255 255 0",
        ["orange"] = "255 165 0",
        ["indigo"] = "75 0 130",
        ["crimson"] = "220 20 60",
        ["coral"] = "255 127 80",
        ["gold"] = "255 215 0",
        ["slategray"] = "112 128 144",
        ["slategrey"] = "112 128 144",
        ["darkslategray"] = "47 79 79",
        ["darkslategrey"] = "47 79 79"
    };

    private static readonly HashSet<string> AllowedBorderStyles = new(StringComparer.OrdinalIgnoreCase)
    {
        "none", "solid", "dashed", "dotted", "double"
    };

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
        if (NamedColorRgbMap.TryGetValue(trimmed, out var namedRgb))
        {
            return namedRgb;
        }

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
    /// Validates a CSS background image URL (allows relative / paths or https:// URLs without quotes,
    /// parens, backslashes, control characters, or CSS delimiters) (H32).
    /// </summary>
    public static string? SanitizeBackgroundUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || ch is '\'' or '"' or '(' or ')' or '<' or '>' or '\\' or ';' or '{' or '}')
            {
                return null;
            }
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

    /// <summary>
    /// Builds a sanitized inline CSS string for an <see cref="UpsellElementStyle"/> (H32).
    /// Rejects any invalid colors or border styles to prevent CSS injection in Razor views.
    /// </summary>
    public static string BuildSanitizedUpsellStyle(UpsellElementStyle? style)
    {
        if (style == null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        var textColor = TrySanitizeOptionalColor(style.TextColor);
        var backgroundColor = TrySanitizeOptionalColor(style.BackgroundColor);
        var borderColor = TrySanitizeOptionalColor(style.BorderColor);
        var borderStyle = !string.IsNullOrWhiteSpace(style.BorderStyle) &&
                          AllowedBorderStyles.Contains(style.BorderStyle.Trim())
            ? style.BorderStyle.Trim().ToLowerInvariant()
            : null;

        if (textColor != null) parts.Add($"color: {textColor}");
        if (backgroundColor != null) parts.Add($"background-color: {backgroundColor}");
        if (borderColor != null) parts.Add($"border-color: {borderColor}");
        if (borderStyle != null) parts.Add($"border-style: {borderStyle}");
        else if (borderColor != null || style.BorderWidth.HasValue) parts.Add("border-style: solid");
        if (style.BorderWidth.HasValue) parts.Add($"border-width: {Math.Clamp(style.BorderWidth.Value, 0, 12)}px");
        if (style.BorderRadius.HasValue) parts.Add($"border-radius: {Math.Clamp(style.BorderRadius.Value, 0, 64)}px");

        return string.Join("; ", parts);
    }

    private static string? TrySanitizeOptionalColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        if (HexColorPattern().IsMatch(trimmed) ||
            trimmed.Equals("transparent", StringComparison.OrdinalIgnoreCase) ||
            NamedColorRgbMap.ContainsKey(trimmed))
        {
            return trimmed;
        }

        return null;
    }
}
