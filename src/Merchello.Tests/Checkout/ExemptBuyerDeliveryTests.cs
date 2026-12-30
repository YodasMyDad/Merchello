using Merchello.Core.Checkout.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Customers.Models;
using Merchello.Core.DraftOrders.Helpers;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Extensions;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Providers;
using Merchello.Core.Shipping.Services;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A British shop with prices that include 20% VAT. Delivery is 12.00, and free from 100.00 including tax. The product is
/// 108.00, so a taxed buyer gets free delivery. An exempt buyer pays 90.00 and does not.
/// </summary>
[Collection("Integration Tests")]
public sealed class ExemptBuyerDeliveryTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly MerchelloSettings _settings;
    private readonly (bool, bool, string?, string?) _previous;
    private Customer _customer = null!;
    private ShippingOption _delivery = null!;

    public ExemptBuyerDeliveryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        fixture.ResetDatabase();
        fixture.ResetMocks();
        _checkout = fixture.GetService<ICheckoutService>();
        _settings = fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettings().Merchello;
        _previous = (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.DefaultShippingCountry, _settings.HomeTaxCountryCode);
        (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.DefaultShippingCountry, _settings.HomeTaxCountryCode) = (true, true, "GB", null);
        fixture.ShippingQuoteServiceMock
            .Setup(x => x.GetQuotesAsync(It.IsAny<Basket>(), It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Basket basket, string _, string? _, CancellationToken _) =>
            [
                new ShippingRateQuote
                {
                    ProviderKey = "flat-rate", ProviderName = "Flat rate",
                    ServiceLevels = [new ShippingServiceLevel { ServiceCode = "standard", ServiceName = "Standard", TotalCost = ReadOptionPriceInQuote(basket), CurrencyCode = _settings.StoreCurrencyCode }]
                }
            ]);
        fixture.TaxProviderManagerMock
            .Setup(x => x.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string country, string? _, CancellationToken _) => ShippingTaxConfigurationResult.FixedRate(country == "GB" ? 20m : 0m));
    }

    public void Dispose() =>
        (_settings.PricesIncludeTax, _settings.ShippingPricesIncludeTax, _settings.DefaultShippingCountry, _settings.HomeTaxCountryCode) = _previous!;

    [Fact]
    public async Task LoadedBasket_HasTheDeliveryPriceOfTheCalculatedOne()
    {
        var calculated = await FillAsync();
        var loaded = await LoadAsync(calculated.Id);

        (await ReadOptionPriceAsync(calculated)).ShouldBe(12m);
        (await ReadOptionPriceAsync(loaded)).ShouldBe(12m);
        ReadShownPrice(calculated).ShouldBe(10m);
        ReadShownPrice(loaded).ShouldBe(10m);

        var session = CreateSession(loaded);
        var group = (await _checkout.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = loaded, Session = session })).Groups.ShouldHaveSingleItem();
        var saved = await _checkout.SaveShippingSelectionsAsync(new SaveShippingSelectionsParameters
        {
            Basket = loaded, Session = session, Selections = new() { [group.GroupId] = SelectionKeyExtensions.ForShippingOption(_delivery.Id) }
        });

        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
        saved.ResultObject!.Shipping.ShouldBe(10m);
        saved.ResultObject.Tax.ShouldBe(0m);
        saved.ResultObject.Total.ShouldBe(100m);
    }

    [Fact]
    public async Task ExemptionTakenAway_TheNextCalculationPricesDeliveryForATaxedBuyer()
    {
        var basket = await LoadAsync((await FillAsync()).Id);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Customers.SingleAsync(c => c.Id == _customer.Id)).TaxExempt = false;
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });

        basket.Shipping.ShouldBe(0m);
        basket.Total.ShouldBe(108m);
        ReadShownPrice(basket).ShouldBe(12m);
    }

    /// <summary>The home country comes from the store settings, not from appsettings, where nobody fills it in.</summary>
    [Fact]
    public async Task DeliveryPriceShown_TakesOffTheTaxOfTheStoresOwnCountry()
    {
        var context = await ActivatorUtilities.CreateInstance<StorefrontContextService>(
            _fixture.ServiceProvider,
            Options.Create(new MerchelloSettings { DefaultShippingCountry = null!, HomeTaxCountryCode = null }),
            Mock.Of<ICountryCurrencyMappingService>()).GetDisplayContextForLocationAsync("GB", null);
        var basket = _checkout.CreateBasket("GBP");
        basket.IsTaxExempt = true;

        context.HomeShippingTaxRate.ShouldBe(20m);
        DisplayCurrencyExtensions.GetDisplayShippingOptionCost(12m, context.ForQuote(basket), _fixture.GetService<ICurrencyService>()).ShouldBe(10m);
    }

    private async Task<Basket> FillAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        _delivery = builder.CreateShippingOption("Free from 100", warehouse, fixedCost: 12m);
        _delivery.SetPriceTiers([new ShippingPriceTier { CountryCode = "GB", MinOrderTotal = 100m, Rate = 0m, IncludeTaxInThreshold = true }]);
        var root = builder.CreateProductRoot("Lamp", builder.CreateTaxGroup("VAT", 20m));
        var product = builder.CreateProduct("Lamp", root, 108m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 50);
        _customer = builder.CreateCustomer("exempt@example.com");
        _customer.TaxExempt = true;
        _customer.MemberKey = Guid.NewGuid();
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var basket = _checkout.CreateBasket(_settings.StoreCurrencyCode);
        basket.CustomerId = _customer.Id;
        basket.BillingAddress = builder.CreateTestAddress(countryCode: "GB", email: _customer.Email);
        basket.ShippingAddress = builder.CreateTestAddress(countryCode: "GB", email: _customer.Email);
        await _checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(product, 1), "GB");
        await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
        basket.Errors.ShouldBeEmpty();
        basket.Total.ShouldBe(100m);
        ReadOptionPriceInQuote(basket).ShouldBe(12m);
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.DbContext.ChangeTracker.Clear();
        return basket;
    }

    /// <summary>The price of the option as the delivery providers work it out from the basket.</summary>
    private decimal ReadOptionPriceInQuote(Basket basket)
    {
        var (net, tax) = ShippingGroupMetricsHelper.ComputeBasketLineItemsNetAndTax(
            basket.LineItems, basket, _settings.StoreCurrencyCode, _fixture.GetService<ICurrencyService>());
        return net + tax >= 100m ? 0m : 12m;
    }

    private async Task<Basket> LoadAsync(Guid basketId) =>
        (await _checkout.GetBasketByIdAsync(new GetBasketByIdParameters { BasketId = basketId })).ShouldNotBeNull();

    private async Task<decimal> ReadOptionPriceAsync(Basket basket) =>
        (await _checkout.GetOrderGroupsAsync(new GetOrderGroupsParameters { Basket = basket, Session = CreateSession(basket) }))
        .Groups.ShouldHaveSingleItem().AvailableShippingOptions.ShouldHaveSingleItem().Cost;

    /// <summary>What the checkout page shows for the option of 12.00.</summary>
    private decimal ReadShownPrice(Basket basket)
    {
        var currency = _settings.StoreCurrencyCode;
        var context = new StorefrontDisplayContext(currency, currency, 2, 1m, currency, true, "GB", null, true, 20m, ShippingTaxMode.FixedRate, true, true)
        {
            HomeShippingTaxRate = 20m
        };
        return DisplayCurrencyExtensions.GetDisplayShippingOptionCost(12m, context.ForQuote(basket), _fixture.GetService<ICurrencyService>());
    }

    private static CheckoutSession CreateSession(Basket basket) =>
        new() { BasketId = basket.Id, BillingAddress = basket.BillingAddress, ShippingAddress = basket.ShippingAddress };
}
