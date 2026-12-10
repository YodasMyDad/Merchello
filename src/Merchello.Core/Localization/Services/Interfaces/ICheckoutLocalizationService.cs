using System.Globalization;

namespace Merchello.Core.Localization.Services.Interfaces;

/// <summary>
/// Resolves localized UI string bundles and text direction for Checkout, Account Portal,
/// Mini-Cart, and Storefront Widget components from Umbraco Dictionary items (when configured)
/// with built-in multi-language and English fallbacks (P4.3).
/// </summary>
public interface ICheckoutLocalizationService
{
    Task<Dictionary<string, string>> GetLocalizedStringsAsync(
        string? culture = null,
        CancellationToken ct = default);

    /// <summary>
    /// Returns whether the given (or current UI) culture is right-to-left (e.g. Arabic, Hebrew).
    /// </summary>
    bool IsRightToLeft(string? culture = null)
    {
        var effective = string.IsNullOrWhiteSpace(culture)
            ? CultureInfo.CurrentUICulture.Name
            : culture.Trim();
        if (string.IsNullOrWhiteSpace(effective))
        {
            return false;
        }

        try
        {
            return CultureInfo.GetCultureInfo(effective).TextInfo.IsRightToLeft;
        }
        catch (CultureNotFoundException)
        {
            var baseCode = effective.Split(['-', '_'])[0].ToLowerInvariant();
            return baseCode is "ar" or "he" or "iw" or "fa" or "ur" or "ps" or "sd" or "ug" or "yi" or "dv";
        }
    }
}
