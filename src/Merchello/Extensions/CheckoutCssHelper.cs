using System.Globalization;
using System.Text.RegularExpressions;
using Ganss.Xss;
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
    /// Computes an accessible contrasting text color for a given CSS background color
    /// using WCAG 2.1 sRGB relative luminance. Returns <c>#FFFFFF</c> for dark backgrounds,
    /// <c>#111827</c> when both background and fallback text are light, or the sanitized
    /// <paramref name="fallbackTextColor"/> otherwise.
    /// </summary>
    public static string GetContrastingTextColor(string? backgroundColor, string fallbackTextColor)
    {
        if (!TryParseRgb(backgroundColor, out var r, out var g, out var b))
        {
            return fallbackTextColor;
        }

        var bgLuminance = ComputeRelativeLuminance(r, g, b);
        if (bgLuminance < 0.35)
        {
            return "#FFFFFF";
        }

        if (TryParseRgb(fallbackTextColor, out var tr, out var tg, out var tb) &&
            ComputeRelativeLuminance(tr, tg, tb) >= 0.5)
        {
            return "#111827";
        }

        return fallbackTextColor;
    }

    private static bool TryParseRgb(string? color, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(color))
        {
            return false;
        }

        var triplet = ToRgbTriplet(color, string.Empty);
        if (string.IsNullOrEmpty(triplet))
        {
            return false;
        }

        var parts = triplet.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 3 &&
               byte.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out b);
    }

    private static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Linearize(r) + 0.7152 * Linearize(g) + 0.0722 * Linearize(b);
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

    /// <summary>
    /// Sanitizes merchant-authored policy rich-text HTML for safe rendering on standalone checkout policy pages.
    /// Strips scripts, event handlers, iframes, styles, and unsafe URI schemes while preserving headings, lists,
    /// links, blockquotes, and tables.
    /// </summary>
    public static string SanitizePolicyHtml(string? html)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var sanitizer = new HtmlSanitizer();
        sanitizer.AllowedTags.Clear();
        foreach (var tag in new[]
        {
            "p", "br", "strong", "b", "em", "i", "u", "s", "del",
            "h1", "h2", "h3", "h4", "h5", "h6",
            "ul", "ol", "li", "blockquote", "a", "hr", "span", "div",
            "table", "thead", "tbody", "tfoot", "tr", "th", "td", "caption",
            "sup", "sub", "code", "pre"
        })
        {
            sanitizer.AllowedTags.Add(tag);
        }

        sanitizer.AllowedAttributes.Clear();
        foreach (var attr in new[] { "href", "title", "colspan", "rowspan", "target", "rel" })
        {
            sanitizer.AllowedAttributes.Add(attr);
        }

        sanitizer.AllowedCssProperties.Clear();
        sanitizer.AllowedSchemes.Clear();
        foreach (var scheme in new[] { "http", "https", "mailto", "tel" })
        {
            sanitizer.AllowedSchemes.Add(scheme);
        }

        sanitizer.PostProcessNode += (_, e) =>
        {
            if (e.Node is AngleSharp.Html.Dom.IHtmlAnchorElement anchor)
            {
                if (string.Equals(anchor.Target, "_blank", StringComparison.OrdinalIgnoreCase))
                {
                    anchor.SetAttribute("rel", "noopener noreferrer");
                }
                else if (!string.IsNullOrEmpty(anchor.Target) &&
                         !string.Equals(anchor.Target, "_self", StringComparison.OrdinalIgnoreCase))
                {
                    anchor.RemoveAttribute("target");
                }
            }
        };

        return sanitizer.Sanitize(html);
    }

    /// <summary>
    /// Validates a storefront policy link URL (relative path starting with single '/' or absolute http/https URI).
    /// Rejects protocol-relative URLs ('//'), backslashes, control chars, and javascript:/data: schemes.
    /// </summary>
    public static string? SanitizePolicyUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.Contains('\0') || trimmed.Contains('\r') || trimmed.Contains('\n') || trimmed.Contains('\\'))
        {
            return null;
        }

        if (trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            return trimmed.StartsWith("//", StringComparison.Ordinal) ? null : trimmed;
        }

        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }

        return null;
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
