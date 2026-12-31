using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Core.Markets.Dtos;
using Merchello.Core.Markets.Models;
using Merchello.Core.Markets.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A shop in dollars with a product of 100. The French list asks 80 euro and 70 from ten pieces (20% VAT). The German list
/// asks 90 euro and 75 from ten (19% VAT). Great Britain (no tax) and Spain (21% VAT) have no market.
/// Without markets the British tax is 20%. Restores the settings when disposed.
/// </summary>
internal sealed class MarketPricedShop : IDisposable
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloSettings _settings;
    private readonly (string, bool, string?) _previous;

    private MarketPricedShop(ServiceTestFixture fixture, MerchelloSettings settings)
    {
        _fixture = fixture;
        _settings = settings;
        _previous = (settings.StoreCurrencyCode, settings.FreezeBasketPrices, settings.DefaultShippingCountry);
    }

    public Product Product { get; private set; } = null!;

    public Market France { get; private set; } = null!;

    public Market Germany { get; private set; } = null!;

    public ICheckoutService Checkout { get; private set; } = null!;

    private ILocationsService _locations = null!;

    public static async Task<MarketPricedShop> CreateAsync(ServiceTestFixture fixture, bool freeze, bool hasMarkets = true)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        fixture.MockHttpContext.ClearSession();
        fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie = default;
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var shop = new MarketPricedShop(fixture, settings);
        settings.StoreCurrencyCode = "USD";
        settings.FreezeBasketPrices = freeze;
        settings.DefaultShippingCountry = "GB";
        fixture.SetExchangeRate("USD", "EUR", 0.8m);
        fixture.SetExchangeRate("EUR", "USD", 1.25m);
        await shop.BuildAsync(hasMarkets);
        return shop;
    }

    public async Task<Basket> AddAsync(string country, string currency, int quantity, Guid? customerId = null)
    {
        var basket = Checkout.CreateBasket(currency);
        basket.CustomerId = customerId;
        basket.ShippingAddress = new Address { CountryCode = country };
        await Checkout.RefreshBasketMarketPricingAsync(basket, country, currency);
        await Checkout.AddToBasketAsync(basket, Checkout.CreateLineItem(Product, quantity), country);
        await Checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = country });
        basket.Errors.ShouldBeEmpty();
        await Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _fixture.DbContext.ChangeTracker.Clear();
        return basket;
    }

    /// <summary>The checkout of another request, with some of its services replaced.</summary>
    public ICheckoutService CreateCheckout(params object[] services) =>
        ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, [_locations, .. services]);

    public async Task<Basket> LoadAsync(Guid basketId)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Baskets.AsNoTracking().SingleAsync(b => b.Id == basketId);
    }

    public void OpenBasket(Guid basketId, string? country = null) =>
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie = country == null
            ? $"{Core.Constants.Cookies.BasketId}={basketId}"
            : $"{Core.Constants.Cookies.BasketId}={basketId}; {Core.Constants.Cookies.ShippingCountry}={country}";

    /// <summary>The storefront also saves the currency of the country.</summary>
    public void ChooseCountry(string country) =>
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie =
            $"{Core.Constants.Cookies.ShippingCountry}={country}; {Core.Constants.Cookies.Currency}={(country is "FR" or "DE" ? "EUR" : "USD")}";

    public void Dispose()
    {
        (_settings.StoreCurrencyCode, _settings.FreezeBasketPrices, _settings.DefaultShippingCountry) = _previous!;
        _fixture.MockHttpContext.ClearSession();
        _fixture.MockHttpContext.HttpContext!.Request.Headers.Cookie = default;
    }

    private async Task BuildAsync(bool hasMarkets)
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "FR");
        builder.CreateShippingOption("Free delivery", warehouse, fixedCost: 0m);
        var tax = builder.CreateTaxGroup("VAT", 0m);
        foreach (var (country, rate) in new[] { ("FR", 20m), ("DE", 19m), ("GB", hasMarkets ? 0m : 20m), ("ES", 21m) })
        {
            builder.AddServiceRegion(warehouse, country);
            tax.Rates.Add(new TaxGroupRate { TaxGroupId = tax.Id, CountryCode = country, TaxPercentage = rate });
        }

        var root = builder.CreateProductRoot("Jacket", tax);
        Product = builder.CreateProduct("Jacket M", root, 100m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(Product, warehouse, stock: 1000);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        if (hasMarkets)
        {
            France = await CreateMarketAsync("France", "FR", 80m, 70m);
            Germany = await CreateMarketAsync("Germany", "DE", 90m, 75m);
        }

        var locations = new Mock<ILocationsService>();
        locations
            .Setup(l => l.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("FR", "France"), new CountryAvailability("DE", "Germany"), new CountryAvailability("GB", "United Kingdom"), new CountryAvailability("ES", "Spain")]);
        locations
            .Setup(l => l.GetAvailableRegionsAsync(It.IsAny<GetAvailableRegionsParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _locations = locations.Object;
        Checkout = CreateCheckout();
    }

    private async Task<Market> CreateMarketAsync(string name, string country, decimal price, decimal priceFromTen)
    {
        var market = (await _fixture.GetService<IMarketService>().CreateMarketAsync(new CreateMarketDto
        {
            Name = name, Alias = country.ToLowerInvariant(), CurrencyCode = "EUR", CountryCodes = [country], PricesIncludeTax = false, IsActive = true
        })).ResultObject!;
        var lists = _fixture.GetService<IPriceListService>();
        var list = (await lists.CreatePriceListAsync(new CreatePriceListDto
        {
            Name = name, Alias = country.ToLowerInvariant(), CurrencyCode = "EUR", IsActive = true,
            Assignments = [new PriceListAssignmentInputDto { AssignmentType = PriceListAssignmentType.Market, MarketId = market.Id }]
        })).ResultObject!;
        (await lists.UpsertEntriesAsync(list.Id,
        [
            new UpsertPriceListEntryDto { ProductId = Product.Id, CurrencyCode = "EUR", Price = price, MinQuantity = 1 },
            new UpsertPriceListEntryDto { ProductId = Product.Id, CurrencyCode = "EUR", Price = priceFromTen, MinQuantity = 10 }
        ])).Success.ShouldBeTrue();
        return market;
    }
}
