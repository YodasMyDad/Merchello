using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Accounting.Helpers;

/// <summary>
/// Single source of truth for the home (origin) VAT rate embedded in gross shipping prices, resolved from the home
/// country's shipping tax configuration when stripping or re-basing embedded VAT (tax-exempt buyers, cross-border VAT).
/// </summary>
internal static class HomeShippingTaxRateHelper
{
    /// <summary>
    /// <see cref="ShippingTaxMode.FixedRate"/> returns its rate (a zero-rated shipping tax group's <c>FixedRate(0)</c> is an
    /// explicit 0%, never "no fixed rate"); <see cref="ShippingTaxMode.NotTaxed"/> returns 0; any other mode returns
    /// <c>null</c> so TaxCalculationService computes the net-weighted (proportional) home rate.
    /// </summary>
    public static decimal? ResolveHomeShippingTaxRate(ShippingTaxConfigurationResult? homeShippingTaxConfiguration)
        => homeShippingTaxConfiguration switch
        {
            { Mode: ShippingTaxMode.FixedRate } fixedRate => Math.Max(0m, fixedRate.Rate ?? 0m),
            { Mode: ShippingTaxMode.NotTaxed } => 0m,
            _ => null
        };
}
