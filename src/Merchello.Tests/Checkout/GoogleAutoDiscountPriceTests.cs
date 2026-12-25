using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The shopper pays the price Google signed, or the shop's own price when that is lower.
/// </summary>
[Collection("Integration Tests")]
public class GoogleAutoDiscountPriceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(80, 80)]
    [InlineData(99, 99)]
    [InlineData(100, 100)]
    [InlineData(130, 100)] // the shop has cut its price below the signed one
    [InlineData(null, 80)] // no signed price: the percentage applies
    public async Task ShopperPays_TheLowerOfBothPrices(int? signedPrice, int expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basket = await shop.AddAsync("GB", "USD", 1);

        basket = await ApplyAsync(shop, basket, signedPrice, "USD");

        basket.AdjustedSubTotal.ShouldBe(expected);
        basket.LineItems.Count(li => li.LineItemType == LineItemType.Discount).ShouldBe(expected < 100 ? 1 : 0);
    }

    [Theory]
    [InlineData(60, 60)]
    [InlineData(85, 80)]
    public async Task SignedPriceInTheCurrencyOfThePriceList_IsComparedWithTheListPrice(int signedPrice, int expectedInEuro)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        var basket = await shop.AddAsync("FR", "EUR", 1);

        basket = await ApplyAsync(shop, basket, signedPrice, "EUR", "FR");

        basket.AdjustedSubTotal.ShouldBe(expectedInEuro * 1.25m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignedPrice_HoldsWhenTheQuantityBreakChanges(bool freeze)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var basket = await ApplyAsync(shop, await shop.AddAsync("FR", "EUR", 1), 72m, "EUR", "FR");
        basket.AdjustedSubTotal.ShouldBe(90m);
        shop.OpenBasket(basket.Id);
        var lineId = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product).Id;

        // From ten pieces the list price of 70 is lower than the signed 72: no discount on top
        await shop.Checkout.UpdateLineItemQuantity(lineId, 10, "FR");
        var many = await shop.LoadAsync(basket.Id);
        many.AdjustedSubTotal.ShouldBe(875m);
        many.LineItems.ShouldNotContain(li => li.LineItemType == LineItemType.Discount);

        // Back to one piece the signed price is the lower one again
        fixture.MockHttpContext.HttpContext!.Items.Clear();
        await shop.Checkout.UpdateLineItemQuantity(lineId, 1, "FR");
        (await shop.LoadAsync(basket.Id)).AdjustedSubTotal.ShouldBe(90m);
    }

    private async Task<Basket> ApplyAsync(MarketPricedShop shop, Basket basket, decimal? signedPrice, string currency, string country = "GB")
    {
        var line = basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
        var result = await fixture.GetService<ICheckoutDiscountService>().ApplyGoogleAutoDiscountAsync(new ApplyGoogleAutoDiscountParameters
        {
            Basket = basket,
            LinkedSku = line.Sku!,
            ParentLineItemId = line.Id,
            DiscountPercentage = 20,
            DiscountedPrice = signedPrice,
            CurrencyCode = currency,
            DiscountCode = "GOOGLE",
            OfferId = shop.Product.Id.ToString(),
            CountryCode = country
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!;
    }
}
