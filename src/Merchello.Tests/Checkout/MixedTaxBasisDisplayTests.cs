using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Storefront.Models;
using Merchello.Core.Storefront.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// The cart, checkout and confirmation page of a basket that holds prices with and without tax: the lines shown add up
/// to the subtotal shown, and the total is what the shopper pays.
/// </summary>
[Collection("Integration Tests")]
public class MixedTaxBasisDisplayTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    public async Task CartAndCheckout_ShowLinesThatAddUp(bool storePricesIncludeTax, bool listPricesIncludeTax, bool displayPricesIncTax)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax);
        var context = CreateContext(displayPricesIncTax, storePricesIncludeTax);
        var basket = await store.FillBasketAsync(store.Buyer, 2, 1);

        var checkout = new CheckoutDtoMapper(
            fixture.GetService<IStorefrontContextService>(),
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<IOptions<MerchelloSettings>>()).MapBasketToDto(basket, context);
        checkout.DisplayTotal.ShouldBe(345m);
        checkout.TaxInclusiveDisplaySubTotal.ShouldBe(345m);
        checkout.LineItems.Sum(li => li.DisplayLineTotal).ShouldBe(345m);
        checkout.LineItems.Single(li => li.Sku == store.ListProduct.Sku).DisplayUnitPrice.ShouldBe(120m);
        checkout.LineItems.Single(li => li.Sku == store.StoreProduct.Sku).DisplayUnitPrice.ShouldBe(105m);

        var cart = new StorefrontDtoMapper(
            fixture.GetService<ICurrencyService>(),
            fixture.GetService<ICurrencyConversionService>(),
            fixture.GetService<IOptions<MerchelloSettings>>()).MapBasket(basket, context, "£");
        cart.DisplayTotal.ShouldBe(345m);
        cart.Items.Sum(li => li.DisplayLineTotal).ShouldBe(345m);

        // Shoppers never see how a line is stored.
        JsonSerializer.Serialize(checkout).ShouldNotContain(Constants.ExtendedDataKeys.LinePricesIncludeTax, Case.Insensitive);
        JsonSerializer.Serialize(cart).ShouldNotContain(Constants.ExtendedDataKeys.LinePricesIncludeTax, Case.Insensitive);
    }

    [Theory]
    [InlineData(true, false, null, 345)]
    [InlineData(false, true, null, 345)]
    [InlineData(true, false, MixedTaxBasisStore.PercentageCode, 310.5)]
    [InlineData(false, true, MixedTaxBasisStore.PercentageCode, 310.5)]
    [InlineData(true, false, MixedTaxBasisStore.BuyXGetYCode, 240)]
    [InlineData(false, true, MixedTaxBasisStore.BuyXGetYCode, 240)]
    public async Task Confirmation_ShowsWhatWasCharged(bool storePricesIncludeTax, bool listPricesIncludeTax, string? code, decimal expectedTotal)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax);
        var invoice = await store.CheckOutAsync(await store.FillBasketAsync(store.Buyer, 2, 1, code));

        var confirmation = await fixture.GetService<IOrderConfirmationService>().GetOrderConfirmationAsync(invoice.Id);

        confirmation.ShouldNotBeNull();
        confirmation.Total.ShouldBe(expectedTotal);
        confirmation.SubTotal.ShouldBe(345m);
        confirmation.LineItems.Where(li => li.ProductId.HasValue).Sum(li => li.LineTotal).ShouldBe(345m);
        confirmation.LineItems.Sum(li => li.LineTotal).ShouldBe(expectedTotal); // a discount is a line below zero
        (confirmation.SubTotal - confirmation.Discount).ShouldBe(expectedTotal);
    }

    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(true, false, MixedTaxBasisStore.PercentageCode)]
    [InlineData(false, true, MixedTaxBasisStore.PercentageCode)]
    public async Task ShoppingAgents_GetLinesThatAddUpToTheTotal(bool storePricesIncludeTax, bool listPricesIncludeTax, string? code)
    {
        using var store = await CreateStoreAsync(storePricesIncludeTax, listPricesIncludeTax);
        var basket = await store.FillBasketAsync(store.Buyer, 2, 1, code);
        await store.SaveAsync(basket);

        var state = await fixture.GetService<ICheckoutProtocolStateService>().GetSessionStateAsync(new GetSessionStateParameters { BasketId = basket.Id });

        state.ShouldNotBeNull();
        state.LineItems.Sum(li => li.LineTotal).ShouldBe(34500);
        (state.LineItems.Sum(li => li.FinalTotal) - state.Discounts.Sum(d => d.Amount)).ShouldBe((long)(basket.Total * 100m));
        state.Totals.Total.ShouldBe((long)(basket.Total * 100m));
    }

    /// <summary>A price of a list in euros says nothing about a session in pounds.</summary>
    [Fact]
    public async Task ShoppingAgents_GetAListPriceInAnotherCurrencyConverted()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: false);
        fixture.SetExchangeRate("USD", "GBP", 0.75m);
        fixture.SetExchangeRate("GBP", "USD", 1m / 0.75m);
        var basket = await shop.AddAsync("FR", "EUR", 2);
        basket.LineItems.ShouldHaveSingleItem().PresentmentUnitPriceOverride.ShouldBe(80m);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Baskets.SingleAsync(b => b.Id == basket.Id)).Currency = "GBP";
            await db.SaveChangesAsync();
        }

        var state = await fixture.GetService<ICheckoutProtocolStateService>().GetSessionStateAsync(new GetSessionStateParameters { BasketId = basket.Id });

        // 80 euros are 100 dollars, and those are 75 pounds
        state.ShouldNotBeNull();
        state.Totals.Currency.ShouldBe("GBP");
        var line = state.LineItems.ShouldHaveSingleItem();
        line.UnitPrice.ShouldBe(7500);
        line.LineTotal.ShouldBe(15000);
        line.LineTotal.ShouldBe(state.Totals.Subtotal);
    }

    private Task<MixedTaxBasisStore> CreateStoreAsync(bool storePricesIncludeTax, bool listPricesIncludeTax) =>
        MixedTaxBasisStore.CreateAsync(
            fixture,
            "GBP",
            storePricesIncludeTax,
            listPricesIncludeTax,
            listPrice: listPricesIncludeTax ? 120m : 100m,
            storePrice: storePricesIncludeTax ? 105m : 100m);

    private static StorefrontDisplayContext CreateContext(bool displayPricesIncTax, bool catalogPricesIncludeTax) =>
        new("GBP", "£", 2, 1m, "GBP", displayPricesIncTax, "GB", null, true, 20m, ShippingTaxMode.FixedRate, catalogPricesIncludeTax);
}
