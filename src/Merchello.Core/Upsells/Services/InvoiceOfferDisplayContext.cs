using Merchello.Core.Accounting.Helpers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;

namespace Merchello.Core.Upsells.Services;

/// <summary>
/// How a product is priced when it is offered with an existing order: in the order's currency at its locked rate, and
/// for a tax exempt order without tax, because that is what the customer is charged. The rest comes from the display
/// context of the storefront, so the offer follows the same tax rules as the product page.
/// </summary>
internal static class InvoiceOfferDisplayContext
{
    public static async Task<StorefrontDisplayContext> CreateAsync(
        Invoice invoice,
        MerchelloSettings settings,
        ICurrencyService currencyService,
        IStorefrontContextService? storefrontContext,
        CancellationToken ct)
    {
        var storeCurrencyCode = string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode)
            ? settings.StoreCurrencyCode
            : invoice.StoreCurrencyCode;

        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode)
            ? storeCurrencyCode
            : invoice.CurrencyCode;

        var currencyInfo = currencyService.GetCurrency(currencyCode);
        var currencySymbol = string.IsNullOrWhiteSpace(invoice.CurrencySymbol)
            ? currencyInfo.Symbol
            : invoice.CurrencySymbol;

        var exchangeRate = 1m;
        if (!string.Equals(currencyCode, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
        {
            if (invoice.PricingExchangeRate.HasValue && invoice.PricingExchangeRate.Value > 0m)
            {
                exchangeRate = 1m / invoice.PricingExchangeRate.Value;
            }
            else
            {
                // Fall back to store currency when no locked exchange rate exists so store prices aren't labeled with a foreign symbol
                currencyCode = storeCurrencyCode;
                currencyInfo = currencyService.GetCurrency(storeCurrencyCode);
                currencySymbol = currencyInfo.Symbol;
            }
        }

        var taxCountryCode = invoice.ShippingAddress?.CountryCode
            ?? invoice.BillingAddress?.CountryCode
            ?? settings.DefaultShippingCountry
            ?? "US";

        var taxRegionCode = invoice.ShippingAddress?.CountyState?.RegionCode;
        var isTaxExempt = InvoiceTaxShippingHelper.IsInvoiceTaxExempt(invoice);

        var shared = storefrontContext == null
            ? null
            : await storefrontContext.GetDisplayContextForLocationAsync(taxCountryCode, taxRegionCode, ct);
        shared ??= new StorefrontDisplayContext(
            currencyCode,
            currencySymbol,
            currencyInfo.DecimalPlaces,
            exchangeRate,
            storeCurrencyCode,
            settings.DisplayPricesIncTax || settings.PricesIncludeTax, // As the storefront does
            taxCountryCode,
            taxRegionCode)
        {
            CatalogPricesIncludeTax = settings.PricesIncludeTax,
            CrossBorderHomeTaxCountryCode = settings.GetCrossBorderHomeTaxCountryCode()
        };

        return shared with
        {
            // The order's own, whatever currency the visitor has chosen since.
            CurrencyCode = currencyCode,
            CurrencySymbol = currencySymbol,
            DecimalPlaces = currencyInfo.DecimalPlaces,
            ExchangeRate = exchangeRate,
            StoreCurrencyCode = storeCurrencyCode,
            DisplayPricesIncTax = shared.DisplayPricesIncTax && !isTaxExempt,
            TaxCountryCode = taxCountryCode,
            TaxRegionCode = taxRegionCode,
            ShippingPricesIncludeTax = InvoiceTaxShippingHelper.ResolveInvoiceShippingPricesIncludeTax(invoice, settings),
            // Prices with tax hold the tax of the shop's own country, wherever an exempt order goes.
            HomeTaxCountryCode = isTaxExempt ? GetHomeCountryCode(settings) : null
        };
    }

    private static string GetHomeCountryCode(MerchelloSettings settings) =>
        !string.IsNullOrWhiteSpace(settings.HomeTaxCountryCode)
            ? settings.HomeTaxCountryCode
            : settings.DefaultShippingCountry ?? Constants.FallbackCountryCode;
}
