namespace Merchello.Core.Localization.Services.Interfaces;

/// <summary>
/// Resolves localized UI string bundles for Checkout, Account Portal, and Mini-Cart components
/// from Umbraco Dictionary items (when configured) with built-in multi-language and English fallbacks (P4.3).
/// </summary>
public interface ICheckoutLocalizationService
{
    Task<Dictionary<string, string>> GetLocalizedStringsAsync(
        string? culture = null,
        CancellationToken ct = default);
}
