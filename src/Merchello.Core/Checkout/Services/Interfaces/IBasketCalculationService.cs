using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;

namespace Merchello.Core.Checkout.Services.Interfaces;

/// <summary>
/// Calculates basket totals, resolves location-based line item and shipping tax rates,
/// and coordinates basket currency synchronization.
/// </summary>
public interface IBasketCalculationService
{
    /// <summary>
    /// Recalculates basket subtotal, discounts, shipping, tax, and total in store currency.
    /// </summary>
    Task CalculateBasketAsync(CalculateBasketParameters parameters, CancellationToken cancellationToken = default);

    /// <summary>
    /// Synchronizes the basket's display currency to the shipping country's mapped currency
    /// when country-to-currency mapping is configured and an exchange rate is available.
    /// </summary>
    Task SyncBasketCurrencyToCountryAsync(Basket basket, string? countryCode, CancellationToken cancellationToken = default);

    /// <summary>
    /// Checks whether the specified shipping provider returns tax-inclusive rates.
    /// </summary>
    Task<bool> DoesShippingProviderIncludeTaxAsync(
        string? providerKey,
        Dictionary<string, bool> cache,
        CancellationToken cancellationToken = default);
}
