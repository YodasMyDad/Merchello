using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The first product in a basket gets the price of the country the shopper chose, as the product page shows it.
/// </summary>
[Collection("Integration Tests")]
public class ShopperCountryBasketTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("FR", 80, 20)]
    [InlineData("DE", 90, 19)]
    public async Task NewBasket_IsPricedForTheChosenCountry(string country, int price, int taxRate)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        shop.ChooseCountry(country);

        var line = await AddFirstProductAsync(shop);

        line.PresentmentUnitPriceOverride.ShouldBe(price);
        line.TaxRate.ShouldBe(taxRate);
    }

    /// <summary>
    /// A British shop with a product of 100.00 without or 120.00 with tax, and a Spanish shopper (21%). There are no markets.
    /// </summary>
    [Theory]
    [InlineData(false, false, 100, 21, 121)]
    [InlineData(true, false, 120, 20.83, 120)] // the price is the same everywhere, so the tax is taken out of it
    [InlineData(true, true, 120, 21, 121)] // the British tax makes way for the Spanish
    public async Task FirstProduct_HasTheTaxOfTheChosenCountry(bool isGross, bool isDestinationTax, decimal price, decimal tax, decimal total)
    {
        var settings = (await fixture.GetService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync()).Merchello;
        var previous = (settings.PricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode);
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false, hasMarkets: false);
        try
        {
            (settings.PricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode) = (isGross, isDestinationTax, "GB");
            shop.Product.Price = price;
            fixture.DbContext.Products.Single().Price = price;
            await fixture.DbContext.SaveChangesAsync();
            fixture.DbContext.ChangeTracker.Clear();
            shop.ChooseCountry("ES");

            await shop.Checkout.AddToBasket(new AddToBasketParameters { ItemToAdd = shop.Checkout.CreateLineItem(shop.Product, 1) });

            await using var db = fixture.CreateDbContext();
            var basket = db.Baskets.Single();
            basket.ShippingAddress.CountryCode.ShouldBe("ES");
            basket.LineItems.Single().TaxRate.ShouldBe(21m);
            (basket.Tax, basket.Total).ShouldBe((tax, total));
        }
        finally
        {
            (settings.PricesIncludeTax, settings.EnableCrossBorderDynamicVat, settings.HomeTaxCountryCode) = previous;
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("XX")] // a country the shop does not deliver to
    public async Task NewBasketWithoutAUsableCountry_IsPricedForTheDefaultCountry(string? country)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        if (country != null)
        {
            shop.ChooseCountry(country);
        }

        var line = await AddFirstProductAsync(shop);

        line.PresentmentUnitPriceOverride.ShouldBeNull();
        line.Amount.ShouldBe(100m);
        line.TaxRate.ShouldBe(0m);
    }

    [Fact]
    public async Task BasketWithACountry_KeepsIt()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basket = await shop.AddAsync("FR", "EUR", 1);
        shop.OpenBasket(basket.Id, country: "DE");

        await shop.Checkout.AddToBasket(new AddToBasketParameters { ItemToAdd = shop.Checkout.CreateLineItem(shop.Product, 1) });

        var saved = await shop.LoadAsync(basket.Id);
        saved.ShippingAddress.CountryCode.ShouldBe("FR");
        saved.LineItems.Single().PresentmentUnitPriceOverride.ShouldBe(80m);
    }

    private async Task<LineItem> AddFirstProductAsync(MarketPricedShop shop)
    {
        await shop.Checkout.AddToBasket(new AddToBasketParameters { ItemToAdd = shop.Checkout.CreateLineItem(shop.Product, 1) });
        await using var db = fixture.CreateDbContext();
        Basket basket = db.Baskets.Single();
        return basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
    }
}
