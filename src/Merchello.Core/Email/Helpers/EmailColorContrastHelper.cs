using System.Globalization;

namespace Merchello.Core.Email.Helpers;

/// <summary>
/// Computes WCAG 2.1 contrasting foreground colors for email headers and buttons.
/// </summary>
public static class EmailColorContrastHelper
{
    public const string DarkTextHex = "#111827";
    public const string LightTextHex = "#ffffff";

    /// <summary>
    /// Returns <see cref="DarkTextHex"/> on light backgrounds and <see cref="LightTextHex"/> on dark
    /// or unrecognized backgrounds based on WCAG 2.1 relative luminance.
    /// </summary>
    public static string GetContrastingTextColor(string? backgroundHex)
    {
        if (!TryParseHexRgb(backgroundHex, out var r, out var g, out var b))
        {
            return LightTextHex;
        }

        var luminance = ComputeRelativeLuminance(r, g, b);
        var contrastWithWhite = 1.05 / (luminance + 0.05);
        var darkLuminance = ComputeRelativeLuminance(0x11, 0x18, 0x27);
        var contrastWithDark = (luminance + 0.05) / (darkLuminance + 0.05);

        return contrastWithDark >= contrastWithWhite ? DarkTextHex : LightTextHex;
    }

    private static double ComputeRelativeLuminance(byte r, byte g, byte b)
    {
        static double Linearize(byte channel)
        {
            var s = channel / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Linearize(r)) + (0.7152 * Linearize(g)) + (0.0722 * Linearize(b));
    }

    private static bool TryParseHexRgb(string? hex, out byte r, out byte g, out byte b)
    {
        r = g = b = 0;
        if (string.IsNullOrWhiteSpace(hex))
        {
            return false;
        }

        var trimmed = hex.Trim();
        if (trimmed.StartsWith('#'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.Length == 3)
        {
            trimmed = string.Create(6, trimmed, static (span, src) =>
            {
                span[0] = src[0];
                span[1] = src[0];
                span[2] = src[1];
                span[3] = src[1];
                span[4] = src[2];
                span[5] = src[2];
            });
        }

        if (trimmed.Length != 6)
        {
            return false;
        }

        return byte.TryParse(trimmed[..2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out r) &&
               byte.TryParse(trimmed[2..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out g) &&
               byte.TryParse(trimmed[4..6], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out b);
    }
}
