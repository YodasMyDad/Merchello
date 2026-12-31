using System.Diagnostics.CodeAnalysis;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Cross-border dynamic VAT on one amount: takes the home tax out of a price that includes it, and puts the tax of the
/// destination in. Checkout and every place that shows a price use this, so that they agree to the penny.
/// </summary>
internal static class CrossBorderTax
{
    /// <summary>
    /// Whether a sale to this country has its home tax replaced at all. A shopper in the home country pays the price that
    /// is shown, whatever the tax of their region is: that tax is inside the price.
    /// </summary>
    /// <param name="homeTaxCountryCode">
    /// From <see cref="Settings.Extensions.CrossBorderTaxSettingsExtensions.GetCrossBorderHomeTaxCountryCode"/>.
    /// </param>
    /// <param name="destinationCountryCode">Where the goods go.</param>
    public static bool ReplacesHomeTax([NotNullWhen(true)] string? homeTaxCountryCode, string? destinationCountryCode) =>
        !string.IsNullOrWhiteSpace(homeTaxCountryCode) &&
        !string.IsNullOrWhiteSpace(destinationCountryCode) &&
        !string.Equals(homeTaxCountryCode.Trim(), destinationCountryCode.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Returns true when the tax inside the price is known and is not the destination's. A home rate of 0 is known: the
    /// price then holds no tax, and the destination's is added to it.
    /// </summary>
    public static bool Applies([NotNullWhen(true)] decimal? homeTaxRate, decimal destinationTaxRate) =>
        homeTaxRate.HasValue && homeTaxRate.Value != destinationTaxRate;

    /// <param name="amount">An amount that includes the home tax.</param>
    /// <param name="homeTaxRate">The home tax rate, as a percentage.</param>
    /// <param name="destinationTaxRate">The destination's tax rate, as a percentage.</param>
    /// <param name="currencyService">Used for rounding.</param>
    /// <param name="currencyCode">The currency of the amount.</param>
    public static (decimal Net, decimal Tax, decimal Gross) Convert(
        decimal amount,
        decimal homeTaxRate,
        decimal destinationTaxRate,
        ICurrencyService currencyService,
        string currencyCode)
    {
        var exactNet = amount / (1m + (homeTaxRate / 100m));
        var net = currencyService.Round(exactNet, currencyCode);
        var tax = destinationTaxRate > 0m
            ? currencyService.Round(exactNet * (destinationTaxRate / 100m), currencyCode)
            : 0m;
        return (net, tax, currencyService.Round(net + tax, currencyCode));
    }

    /// <summary>
    /// The same for a delivery price. Checkout works out the tax on delivery from the rounded price without tax.
    /// </summary>
    public static decimal ConvertShipping(
        decimal amount,
        decimal homeTaxRate,
        decimal destinationTaxRate,
        ICurrencyService currencyService,
        string currencyCode)
    {
        var net = currencyService.Round(amount / (1m + (homeTaxRate / 100m)), currencyCode);
        return currencyService.Round(net + currencyService.Round(net * (Math.Max(0m, destinationTaxRate) / 100m), currencyCode), currencyCode);
    }
}
