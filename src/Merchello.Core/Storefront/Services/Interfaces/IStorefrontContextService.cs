using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Parameters;

namespace Merchello.Core.Storefront.Services.Interfaces;

/// <summary>
/// Centralized service providing location-aware context for all storefront operations.
/// Handles customer shipping location preferences and location-aware stock/availability calculations.
/// </summary>
public interface IStorefrontContextService
{
    /// <summary>
    /// Gets the current customer's shipping location from cookie, settings, or fallback.
    /// </summary>
    Task<ShippingLocation> GetShippingLocationAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets the customer's preferred shipping country (writes cookie).
    /// Also automatically updates the currency based on the country.
    /// </summary>
    void SetShippingCountry(string countryCode, string? regionCode = null);

    /// <summary>
    /// Sets the customer's preferred shipping country and explicit currency (writes cookies).
    /// </summary>
    void SetShippingCountry(string countryCode, string? regionCode, string? currencyCodeOverride)
    {
        SetShippingCountry(countryCode, regionCode);
        if (!string.IsNullOrWhiteSpace(currencyCodeOverride))
        {
            SetCurrency(currencyCodeOverride);
        }
    }

    /// <summary>
    /// Resolves the target currency for a shipping country (checking active Market currency first,
    /// then country-to-currency mapping, validating against supported currencies and FX availability,
    /// falling back to store currency when unavailable) without writing cookies.
    /// </summary>
    Task<StorefrontCurrency> ResolveCurrencyForCountryAsync(string countryCode, CancellationToken ct = default) =>
        GetCurrencyAsync(ct);

    /// <summary>
    /// Gets the current customer's currency from cookie, derived from country, or store default.
    /// </summary>
    Task<StorefrontCurrency> GetCurrencyAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets the customer's preferred currency (writes cookie).
    /// </summary>
    void SetCurrency(string currencyCode);

    /// <summary>
    /// Shows this one request in a currency and for a country that the customer did not choose, such as those of an agent's
    /// checkout. The customer's own choice stays in their cookies: until the request ends, the setters above write none.
    /// </summary>
    void UseForThisRequest(string currencyCode, string? countryCode, string? regionCode)
    {
    }

    /// <summary>
    /// Gets stock available to the current customer's location.
    /// Only counts stock from warehouses that can ship to their country/region.
    /// </summary>
    Task<int> GetAvailableStockAsync(Product product, CancellationToken ct = default);

    /// <summary>
    /// Gets stock available for a specific location.
    /// Only counts stock from warehouses that can ship to the specified country/region.
    /// </summary>
    Task<int> GetAvailableStockForLocationAsync(GetStockForLocationParameters parameters, CancellationToken ct = default);

    /// <summary>
    /// Checks if a product can ship to the current customer's location.
    /// </summary>
    Task<bool> CanShipToCustomerAsync(Product product, CancellationToken ct = default);

    /// <summary>
    /// Gets full availability info for a product at the current location.
    /// </summary>
    Task<ProductLocationAvailability> GetProductAvailabilityAsync(
        Product product,
        int quantity = 1,
        CancellationToken ct = default);

    /// <summary>
    /// Batch-resolves availability for multiple product variants at the current customer's location,
    /// loading location, shipping provider capabilities, store warehouse scope, and stock settings once.
    /// </summary>
    async Task<Dictionary<Guid, ProductLocationAvailability>> GetProductsAvailabilityAsync(
        IReadOnlyCollection<Product> products,
        int quantity = 1,
        CancellationToken ct = default)
    {
        var results = new Dictionary<Guid, ProductLocationAvailability>(products.Count);
        foreach (var product in products)
        {
            if (product == null || results.ContainsKey(product.Id))
            {
                continue;
            }

            results[product.Id] = await GetProductAvailabilityAsync(product, quantity, ct);
        }

        return results;
    }

    /// <summary>
    /// Gets full availability info for a product at a specific location.
    /// </summary>
    Task<ProductLocationAvailability> GetProductAvailabilityForLocationAsync(
        ProductAvailabilityParameters parameters,
        CancellationToken ct = default);

    /// <summary>
    /// Gets the exchange rate from store currency to customer's selected currency.
    /// Returns 1.0 if same currency or rate unavailable.
    /// </summary>
    Task<decimal> GetExchangeRateAsync(CancellationToken ct = default);

    /// <summary>
    /// Converts a price from store currency to customer's selected currency.
    /// </summary>
    Task<decimal> ConvertToCustomerCurrencyAsync(decimal amount, CancellationToken ct = default);

    /// <summary>
    /// Gets full currency context for display (code, symbol, exchange rate).
    /// </summary>
    Task<StorefrontCurrencyContext> GetCurrencyContextAsync(CancellationToken ct = default);

    /// <summary>
    /// Gets complete display context including currency and tax-inclusive settings.
    /// Use this for product display price calculations.
    /// </summary>
    Task<StorefrontDisplayContext> GetDisplayContextAsync(CancellationToken ct = default);

    /// <summary>
    /// Gets complete display context for an explicit destination country/region
    /// (resolving shipping tax configuration and Market tax inclusivity for that destination).
    /// </summary>
    Task<StorefrontDisplayContext> GetDisplayContextForLocationAsync(
        string countryCode,
        string? regionCode = null,
        CancellationToken ct = default) =>
        GetDisplayContextAsync(ct);

    /// <summary>
    /// Gets availability info for all items in the current basket at a specific location.
    /// Checks if each item can ship to the location and has sufficient stock.
    /// </summary>
    Task<BasketLocationAvailability> GetBasketAvailabilityAsync(
        string? countryCode = null,
        string? regionCode = null,
        CancellationToken ct = default);

    /// <summary>
    /// Gets availability info for provided line items at a specific location.
    /// Use this overload when you already have the basket loaded to avoid duplicate DB calls.
    /// </summary>
    Task<BasketLocationAvailability> GetBasketAvailabilityAsync(
        IReadOnlyList<LineItem> lineItems,
        string? countryCode = null,
        string? regionCode = null,
        CancellationToken ct = default);
}
