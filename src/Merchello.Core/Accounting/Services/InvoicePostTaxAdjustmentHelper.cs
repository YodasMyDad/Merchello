using System.Globalization;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Providers.Models;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Services.Interfaces;

namespace Merchello.Core.Accounting.Services;

/// <summary>
/// Resolves persisted post-tax <see cref="Providers.Interfaces.IAmountAdjuster"/> totals
/// stored on an <see cref="Invoice"/> so subsequent invoice recalculations (edits, promotional
/// discounts, post-purchase upsells) preserve post-tax tender/round-up adjustments (XB-03).
/// </summary>
internal static class InvoicePostTaxAdjustmentHelper
{
    public static decimal GetPostTaxAdjustmentsDelta(Invoice invoice, ICurrencyService currencyService)
    {
        if (invoice.ExtendedData == null || invoice.ExtendedData.Count == 0)
        {
            return 0m;
        }

        var currencyCode = string.IsNullOrWhiteSpace(invoice.CurrencyCode) ? "USD" : invoice.CurrencyCode;

        // Primary path: exact presentment-currency delta persisted at invoice creation (zero FX drift)
        if (invoice.ExtendedData.TryGetValue(Constants.ExtendedDataKeys.PostTaxAdjustmentsAmount, out var rawAmount))
        {
            var unwrapped = rawAmount.UnwrapJsonElement();
            if (unwrapped is decimal decVal)
            {
                return currencyService.Round(decVal, currencyCode);
            }

            if (decimal.TryParse(unwrapped?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed))
            {
                return currencyService.Round(parsed, currencyCode);
            }
        }

        // Legacy fallback for invoices created before PostTaxAdjustmentsAmount existed:
        // sum IsPostTax entries from AppliedPriceAdjustments (stored in store currency) and convert via locked PricingExchangeRate.
        if (!invoice.ExtendedData.TryGetValue("AppliedPriceAdjustments", out var rawJson))
        {
            return 0m;
        }

        var json = rawJson.UnwrapJsonElement()?.ToString();
        if (string.IsNullOrWhiteSpace(json))
        {
            return 0m;
        }

        try
        {
            var adjustments = JsonSerializer.Deserialize<List<PriceAdjustment>>(json);
            if (adjustments == null || adjustments.Count == 0)
            {
                return 0m;
            }

            var postTaxStoreSum = adjustments.Where(a => a.IsPostTax).Sum(a => a.Amount);
            if (postTaxStoreSum == 0m)
            {
                return 0m;
            }

            if (!string.IsNullOrWhiteSpace(invoice.StoreCurrencyCode) &&
                !string.Equals(invoice.CurrencyCode, invoice.StoreCurrencyCode, StringComparison.OrdinalIgnoreCase) &&
                invoice.PricingExchangeRate is > 0m)
            {
                return currencyService.Round(postTaxStoreSum / invoice.PricingExchangeRate.Value, currencyCode);
            }

            return currencyService.Round(postTaxStoreSum, currencyCode);
        }
        catch (JsonException)
        {
            return 0m;
        }
    }
}
