using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Dtos;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A price freeze protects against a price change of the shop. Another country is another offer, with its own price,
/// tax and market.
/// </summary>
[Collection("Integration Tests")]
public class FrozenPriceCountryTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChoosingAnotherCountryInTheShop_GivesItsPriceAndTax(bool freeze)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var basket = await shop.AddAsync("FR", "EUR", 1);
        shop.OpenBasket(basket.Id);

        (await CreateController(shop).SetCurrentCountry(new SetCountryDto { CountryCode = "DE" }, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();

        await ShouldBeGermanAsync(shop, basket.Id, freeze);
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    public async Task AnotherCountryAtCheckout_GivesItsPriceAndTax(bool freeze, bool isPartial, bool preserveCurrency)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var basket = await shop.AddAsync("FR", "EUR", 1);

        var saved = await shop.Checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = await shop.LoadAsync(basket.Id),
            Email = "a@example.com",
            BillingAddress = new AddressDto
            {
                Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Berlin", PostalCode = "10115", CountryCode = "DE"
            },
            ShippingSameAsBilling = true,
            IsPartial = isPartial,
            PreserveCurrency = preserveCurrency
        });

        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
        await ShouldBeGermanAsync(shop, basket.Id, freeze);
    }

    [Fact]
    public async Task SameCountryAtCheckout_KeepsTheFrozenPrice()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 1);
        await using (var db = fixture.CreateDbContext())
        {
            foreach (var entry in db.PriceListEntries)
            {
                entry.Price += 5m;
            }

            await db.SaveChangesAsync();
        }

        shop.OpenBasket(basket.Id);
        await shop.Checkout.RefreshBasketMarketPricingAsync(basket, "FR", "EUR");

        basket.LineItems.Single().PresentmentUnitPriceOverride.ShouldBe(80m);
        basket.LineItems.Single().FrozenUnitPrice.ShouldBe(100m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavingAnAddressInTheSameCountry_KeepsTheFrozenPrice(bool isPartial)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 1);
        await using (var db = fixture.CreateDbContext())
        {
            foreach (var entry in db.PriceListEntries)
            {
                entry.Price += 5m;
            }

            await db.SaveChangesAsync();
        }

        var saved = await shop.Checkout.SaveAddressesAsync(new SaveAddressesParameters
        {
            Basket = await shop.LoadAsync(basket.Id),
            Email = "a@example.com",
            BillingAddress = new AddressDto
            {
                Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Paris", PostalCode = "75001", CountryCode = "FR"
            },
            ShippingSameAsBilling = true,
            IsPartial = isPartial
        });

        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
        (await shop.LoadAsync(basket.Id)).LineItems.Single().PresentmentUnitPriceOverride.ShouldBe(80m);
    }

    private static async Task ShouldBeGermanAsync(MarketPricedShop shop, Guid basketId, bool freeze)
    {
        var basket = await shop.LoadAsync(basketId);
        var line = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
        basket.ShippingAddress.CountryCode.ShouldBe("DE");
        basket.MarketId.ShouldBe(shop.Germany.Id);
        line.PresentmentUnitPriceOverride.ShouldBe(90m);
        line.Amount.ShouldBe(112.50m);
        line.TaxRate.ShouldBe(19m);
        basket.SubTotal.ShouldBe(112.50m);
        line.FrozenUnitPrice.ShouldBe(freeze ? 112.50m : null);
    }

    private StorefrontApiController CreateController(MarketPricedShop shop)
    {
        var locations = new Mock<ILocationsService>();
        locations
            .Setup(l => l.GetAvailableCountriesAsync(It.IsAny<GetAvailableCountriesParameters>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CountryAvailability("FR", "France"), new CountryAvailability("DE", "Germany")]);
        var context = new Mock<IStorefrontContextService>();
        context.Setup(s => s.GetCurrencyContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrencyContext("EUR", "€", 2, 0.8m, "USD"));
        context.Setup(s => s.GetCurrencyAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new StorefrontCurrency("EUR", "€", 2));
        context.Setup(s => s.ResolveCurrencyForCountryAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StorefrontCurrency("EUR", "€", 2));
        var mapper = new Mock<IStorefrontDtoMapper>();
        mapper.Setup(m => m.MapSetCountryResult(It.IsAny<CountryAvailability>(), It.IsAny<StorefrontCurrency>()))
            .Returns(new SetCountryResultDto { CountryCode = "DE", CountryName = "Germany", CurrencyCode = "EUR", CurrencySymbol = "€" });
        return new StorefrontApiController(
            shop.Checkout,
            fixture.GetService<ICheckoutDiscountService>(),
            context.Object,
            fixture.GetService<IProductService>(),
            locations.Object,
            fixture.GetService<ICurrencyService>(),
            mapper.Object,
            Options.Create(new MerchelloSettings()))
        {
            ControllerContext = new ControllerContext { HttpContext = fixture.MockHttpContext.HttpContext! }
        };
    }
}
