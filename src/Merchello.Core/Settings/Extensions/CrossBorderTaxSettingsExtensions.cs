using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Models;
using Merchello.Core.Tax.Services;

namespace Merchello.Core.Settings.Extensions;

internal static class CrossBorderTaxSettingsExtensions
{
    /// <summary>
    /// Whether the home tax inside the prices of a sale to this country is replaced by the destination's. Everything that
    /// charges, quotes or reports a sale asks this, and never <see cref="MerchelloSettings.EnableCrossBorderDynamicVat"/>.
    /// Whether the buyer pays tax at all is a separate question.
    /// </summary>
    public static bool ReplacesHomeTax(this MerchelloSettings settings, string? destinationCountryCode) =>
        CrossBorderTax.ReplacesHomeTax(settings.GetCrossBorderHomeTaxCountryCode(), destinationCountryCode);

    /// <summary>
    /// Returns the country whose tax is inside prices that include tax, when checkout replaces it by the destination's.
    /// Null when cross-border dynamic VAT is off, or when the store charges the tax of its own address everywhere.
    /// </summary>
    public static string? GetCrossBorderHomeTaxCountryCode(this MerchelloSettings settings)
    {
        if (!settings.EnableCrossBorderDynamicVat || settings.TaxCalculationSource == TaxCalculationSource.Origin)
        {
            return null;
        }

        return !string.IsNullOrWhiteSpace(settings.HomeTaxCountryCode)
            ? settings.HomeTaxCountryCode
            : settings.DefaultShippingCountry ?? Constants.FallbackCountryCode;
    }
}
