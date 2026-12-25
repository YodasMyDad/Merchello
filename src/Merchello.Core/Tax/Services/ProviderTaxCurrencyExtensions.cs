using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;

namespace Merchello.Core.Tax.Services;

/// <summary>
/// Converts what a tax provider answered.
/// </summary>
internal static class ProviderTaxCurrencyExtensions
{
    /// <summary>
    /// The same tax in store currency. The rates stay as they are.
    /// </summary>
    /// <param name="result">The answer, in the shopper's currency.</param>
    /// <param name="toStoreRate">From the shopper's currency to the store currency.</param>
    /// <param name="storeCurrencyCode">The store currency.</param>
    /// <param name="currencyService">Used for rounding.</param>
    public static TaxCalculationResult ToStoreCurrency(
        this TaxCalculationResult result,
        decimal toStoreRate,
        string storeCurrencyCode,
        ICurrencyService currencyService)
    {
        return new TaxCalculationResult
        {
            Success = result.Success,
            ErrorMessage = result.ErrorMessage,
            TotalTax = Convert(result.TotalTax),
            ShippingTax = Convert(result.ShippingTax),
            LineResults = result.LineResults
                .Select(line => new LineTaxResult
                {
                    LineItemId = line.LineItemId,
                    Sku = line.Sku,
                    TaxRate = line.TaxRate,
                    TaxAmount = Convert(line.TaxAmount),
                    IsTaxable = line.IsTaxable,
                    TaxJurisdiction = line.TaxJurisdiction,
                    ExtendedData = line.ExtendedData
                })
                .ToList(),
            TransactionId = result.TransactionId,
            IsEstimated = result.IsEstimated,
            EstimationReason = result.EstimationReason,
            Warnings = result.Warnings
        };

        decimal Convert(decimal amount) => currencyService.Round(amount * toStoreRate, storeCurrencyCode);
    }
}
