using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Services;

/// <summary>
/// An express wallet is never charged more than the shopper approved. The basket can have changed since, for example in
/// another tab, and Braintree and WorldPay do not compare the amounts themselves.
/// </summary>
internal static class WalletTotalGuard
{
    /// <summary>
    /// Compares the amount to charge with the approved one. Nothing is remembered: another tab, or the second request of the
    /// same press, comes from a shopper who did not read the refusal.
    /// </summary>
    /// <param name="due">What the wallet would be charged, after gift cards.</param>
    /// <param name="currencyCode">The currency of <paramref name="due"/>.</param>
    /// <param name="currencySymbol">The symbol of that currency.</param>
    /// <param name="approvedTotal">The total that the shopper approved, or null when the page did not say it.</param>
    /// <param name="approvedCurrency">The currency of <paramref name="approvedTotal"/>.</param>
    /// <param name="currencyService">Formats the total.</param>
    /// <returns>The new total as text when the shopper must see it first, or null.</returns>
    internal static string? GetNewTotal(
        decimal due,
        string currencyCode,
        string? currencySymbol,
        decimal? approvedTotal,
        string? approvedCurrency,
        ICurrencyService currencyService)
    {
        var isSameCurrency = string.IsNullOrWhiteSpace(approvedCurrency) ||
                             string.Equals(approvedCurrency.Trim(), currencyCode, StringComparison.OrdinalIgnoreCase);
        return approvedTotal is not > 0m || (isSameCurrency && due <= approvedTotal)
            ? null
            : currencyService.FormatWithSymbol(due, currencySymbol ?? string.Empty, currencyService.GetDecimalPlaces(currencyCode));
    }
}
