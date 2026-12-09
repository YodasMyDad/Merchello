using Merchello.Core.Settings.Models;
using Merchello.Core.Shared.Extensions;

namespace Merchello.Testing.Builders;

/// <summary>
/// Fluent builder for creating <see cref="MerchelloStore"/> instances in tests.
/// </summary>
public class StoreBuilder
{
    private readonly MerchelloStore _store;

    public StoreBuilder()
    {
        _store = TestEntityFactory.CreateStore();
        _store.Id = GuidExtensions.NewSequentialGuid;
        _store.StoreKey = "default";
        _store.DisplayName = "Test Store";
        _store.StoreName = "Test Store";
        _store.StoreCurrencyCode = "USD";
        _store.DefaultShippingCountry = "US";
        _store.IsDefault = true;
        _store.IsActive = true;
        _store.InvoiceNumberPrefix = "INV-";
    }

    public StoreBuilder WithId(Guid id)
    {
        _store.Id = id;
        return this;
    }

    public StoreBuilder WithStoreKey(string storeKey)
    {
        _store.StoreKey = storeKey;
        return this;
    }

    public StoreBuilder WithDisplayName(string displayName)
    {
        _store.DisplayName = displayName;
        _store.StoreName = displayName;
        return this;
    }

    public StoreBuilder WithCurrency(string currencyCode)
    {
        _store.StoreCurrencyCode = currencyCode.Trim().ToUpperInvariant();
        return this;
    }

    public StoreBuilder WithDefaultCountry(string countryCode)
    {
        _store.DefaultShippingCountry = countryCode.Trim().ToUpperInvariant();
        return this;
    }

    public StoreBuilder WithPricesIncludeTax(bool pricesIncludeTax = true, bool shippingPricesIncludeTax = false, string? homeTaxCountryCode = null)
    {
        _store.PricesIncludeTax = pricesIncludeTax;
        _store.ShippingPricesIncludeTax = shippingPricesIncludeTax;
        _store.DisplayPricesIncTax = pricesIncludeTax;
        _store.HomeTaxCountryCode = homeTaxCountryCode;
        return this;
    }

    public StoreBuilder WithDisplayPricesIncTax(bool displayPricesIncTax = true)
    {
        _store.DisplayPricesIncTax = displayPricesIncTax;
        return this;
    }

    public StoreBuilder WithFreezeBasketPrices(bool freeze = true, int durationMinutes = 1440)
    {
        _store.FreezeBasketPrices = freeze;
        _store.PriceFreezeDurationMinutes = durationMinutes;
        return this;
    }

    public StoreBuilder WithOrderRoundingMode(OrderRoundingMode roundingMode)
    {
        _store.OrderRoundingMode = roundingMode;
        return this;
    }

    public StoreBuilder WithTaxCalculationSource(TaxCalculationSource source)
    {
        _store.TaxCalculationSource = source;
        return this;
    }

    public StoreBuilder WithMeasurementSystem(MeasurementSystem system)
    {
        _store.MeasurementSystem = system;
        return this;
    }

    public StoreBuilder WithInvoicePrefix(string prefix, string? template = null)
    {
        _store.InvoiceNumberPrefix = prefix;
        _store.InvoiceNumberTemplate = template;
        return this;
    }

    public StoreBuilder AsDefault(bool isDefault = true)
    {
        _store.IsDefault = isDefault;
        return this;
    }

    public StoreBuilder WithActive(bool isActive)
    {
        _store.IsActive = isActive;
        return this;
    }

    public MerchelloStore Build() => _store;
}
