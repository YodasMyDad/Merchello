using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A frozen price is a promise. A shopper who never picks a country has a basket without one, priced for the default
/// country (GB), so naming that country is not another market. The price holds for its quantity, and more.
/// </summary>
[Collection("Integration Tests")]
public class FrozenPricePromiseTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    public enum Step
    {
        OpenCheckout,
        PartialAddress,
        FullAddress,
        ChooseCountry,
        SwitchToDelivery,
        NameTheCurrency
    }

    [Theory]
    [InlineData(Step.OpenCheckout, "GB", 100)]
    [InlineData(Step.PartialAddress, "GB", 100)]
    [InlineData(Step.FullAddress, "GB", 100)]
    [InlineData(Step.ChooseCountry, "GB", 100)]
    [InlineData(Step.SwitchToDelivery, "GB", 100)]
    [InlineData(Step.NameTheCurrency, "GB", 100)]
    [InlineData(Step.OpenCheckout, "ES", 130)]
    [InlineData(Step.PartialAddress, "ES", 130)]
    [InlineData(Step.FullAddress, "ES", 130)]
    [InlineData(Step.ChooseCountry, "ES", 130)]
    public async Task BasketWithoutACountry_KeepsTheFrozenPrice_InTheDefaultCountryOnly(Step step, string country, decimal expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true, hasMarkets: false);
        await shop.Checkout.AddToBasket(new AddToBasketParameters { ItemToAdd = shop.Checkout.CreateLineItem(shop.Product, 1) });
        var basket = await OnlyBasketAsync();
        basket.ShippingAddress.CountryCode.ShouldBeNullOrEmpty();
        Line(basket).FrozenUnitPrice.ShouldBe(100m);
        await SetPriceAsync(shop, 130m);
        if (step == Step.NameTheCurrency)
        {
            await using var db = fixture.CreateDbContext();
            await db.Baskets.ExecuteUpdateAsync(s => s.SetProperty(b => b.Currency, (string?)null));
            basket = await OnlyBasketAsync();
        }

        Open(shop, basket);
        var address = new AddressDto { Name = "A B", Email = "a@example.com", AddressOne = "1 St", TownCity = "Town", PostalCode = "N1 1AA", CountryCode = country };
        switch (step)
        {
            case Step.OpenCheckout:
                await shop.Checkout.InitializeCheckoutAsync(new InitializeCheckoutParameters { Basket = basket, CountryCode = country, AutoSelectShipping = true });
                break;
            case Step.PartialAddress:
            case Step.FullAddress:
                (await shop.Checkout.SaveAddressesAsync(new SaveAddressesParameters
                {
                    Basket = basket, Email = "a@example.com", BillingAddress = address, ShippingSameAsBilling = true, IsPartial = step == Step.PartialAddress
                })).Success.ShouldBeTrue();
                break;
            case Step.SwitchToDelivery:
                await shop.Checkout.SetFulfillmentModeAsync(new SetFulfillmentModeParameters { Basket = basket, Session = new CheckoutSession { BasketId = basket.Id }, FulfillmentMode = "ship" });
                break;
            case Step.NameTheCurrency:
                await shop.Checkout.EnsureBasketCurrencyAsync(new EnsureBasketCurrencyParameters { Basket = basket, CurrencyCode = "USD", CurrencySymbol = "$" });
                (await shop.LoadAsync(basket.Id)).Currency.ShouldBe("USD");
                break;
            default:
                await shop.Checkout.RefreshBasketMarketPricingAsync(basket, country, "USD");
                Line(basket).Amount.ShouldBe(expected);
                return;
        }

        Line(await shop.LoadAsync(basket.Id)).Amount.ShouldBe(expected);
    }

    [Fact]
    public async Task SigningIn_KeepsTheFrozenPriceOfAGuestWithoutACountry()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true, hasMarkets: false);
        var builder = fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("member@example.com");
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        await shop.Checkout.AddToBasket(new AddToBasketParameters { ItemToAdd = shop.Checkout.CreateLineItem(shop.Product, 1) });
        var guest = await OnlyBasketAsync();
        var own = await shop.AddAsync("GB", "USD", 1, customer.Id);
        await using (var db = fixture.CreateDbContext())
        {
            (await db.Baskets.SingleAsync(b => b.Id == own.Id)).LineItems = [];
            await db.SaveChangesAsync();
        }

        await SetPriceAsync(shop, 130m);
        Open(shop, guest);

        await shop.Checkout.GetBasket(new GetBasketParameters { CustomerId = customer.Id });

        Line(await shop.LoadAsync(own.Id)).Amount.ShouldBe(100m);
    }

    /// <summary>The order gets the prices of the country in the wallet, so the wallet must show those as well.</summary>
    [Theory]
    [InlineData("FR", 80)]
    [InlineData("DE", 90)]
    public async Task WalletQuote_HasThePriceOfTheCountryInTheWallet(string country, decimal expected)
    {
        var express = new ExpressCheckoutTestDriver(fixture); // this empties the database
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        await using (var db = fixture.CreateDbContext())
        {
            var warehouseId = await db.Warehouses.Select(w => w.Id).SingleAsync();
            db.ShippingOptions.Add(new ShippingOption { Name = "Post", WarehouseId = warehouseId, FixedCost = 0m, IsEnabled = true });
            await db.SaveChangesAsync();
        }

        fixture.DbContext.ChangeTracker.Clear();
        var basket = await shop.AddAsync("FR", "EUR", 1);
        Open(shop, basket);
        express.UseCurrency("EUR", 1.25m, 2);
        try
        {
            var quote = (await express.CreateService().QuoteExpressCheckoutAsync(new ExpressQuoteRequestDto
            {
                CountryCode = country, PostalCode = "10115", TownCity = "Town"
            })).Payload.ShouldBeOfType<ExpressQuoteResponseDto>();

            quote.Success.ShouldBeTrue(quote.ErrorMessage);
            quote.SubTotal.ShouldBe(expected);
        }
        finally
        {
            express.ForgetCurrency();
        }
    }

    /// <summary>Today both quantities cost 80, so comparing today's prices does not show that 70 was a bulk price.</summary>
    [Theory]
    [InlineData(1, 80)]
    [InlineData(9, 80)]
    [InlineData(10, 70)]
    [InlineData(30, 70)]
    public async Task BulkPrice_HoldsFromItsBreak_WhenTheShopEndsIt(int newQuantity, decimal expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 20);
        Line(basket).PresentmentUnitPriceOverride.ShouldBe(70m);
        await using (var db = fixture.CreateDbContext())
        {
            await db.PriceListEntries.Where(e => e.MinQuantity == 10).ExecuteDeleteAsync();
        }

        await ChangeQuantityAsync(shop, basket, newQuantity);

        Line(await shop.LoadAsync(basket.Id)).PresentmentUnitPriceOverride.ShouldBe(expected);
    }

    [Theory]
    [InlineData(110, 80)] // the bulk price is higher than the promised one now
    [InlineData(75, 75)]
    public async Task MorePieces_NeverCostMoreThanTheFrozenPrice(decimal newBulkPrice, decimal expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 1);
        await SetListPriceAsync(1, 130m);
        await SetListPriceAsync(10, newBulkPrice);

        await ChangeQuantityAsync(shop, basket, 10);

        var line = Line(await shop.LoadAsync(basket.Id));
        line.PresentmentUnitPriceOverride.ShouldBe(expected);
        line.Amount.ShouldBe(expected * 1.25m);
        line.FrozenUnitPrice.ShouldBe(line.Amount);
    }

    /// <summary>The price without a list has no break, so it holds for fewer pieces as well.</summary>
    [Fact]
    public async Task CataloguePrice_HoldsForFewerPieces()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true, hasMarkets: false);
        var basket = await shop.AddAsync("GB", "USD", 5);
        await SetPriceAsync(shop, 130m);

        await ChangeQuantityAsync(shop, basket, 2);

        Line(await shop.LoadAsync(basket.Id)).Amount.ShouldBe(100m);
    }

    /// <summary>Baskets from before the break was recorded follow today's prices.</summary>
    [Theory]
    [InlineData(1, 80)]
    [InlineData(12, 70)]
    public async Task BasketFromAnEarlierVersion_StillFollowsTheBreaks(int newQuantity, decimal expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 20);
        await using (var db = fixture.CreateDbContext())
        {
            var saved = await db.Baskets.SingleAsync(b => b.Id == basket.Id);
            Line(saved).ExtendedData.Remove(Core.Constants.ExtendedDataKeys.FrozenPriceFromQuantity).ShouldBeTrue();
            db.Entry(saved).Property(b => b.LineItems).IsModified = true;
            await db.SaveChangesAsync();
        }

        await ChangeQuantityAsync(shop, basket, newQuantity);

        Line(await shop.LoadAsync(basket.Id)).PresentmentUnitPriceOverride.ShouldBe(expected);
    }

    private async Task ChangeQuantityAsync(MarketPricedShop shop, Basket basket, int quantity)
    {
        Open(shop, basket);
        await shop.Checkout.UpdateLineItemQuantity(Line(basket).Id, quantity, "FR");
    }

    private void Open(MarketPricedShop shop, Basket basket)
    {
        shop.OpenBasket(basket.Id);
        fixture.MockHttpContext.HttpContext!.Items.Clear();
        fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task SetPriceAsync(MarketPricedShop shop, decimal price)
    {
        await using var db = fixture.CreateDbContext();
        (await db.Products.SingleAsync(p => p.Id == shop.Product.Id)).Price = price;
        await db.SaveChangesAsync();
    }

    private async Task SetListPriceAsync(int minQuantity, decimal price)
    {
        await using var db = fixture.CreateDbContext();
        foreach (var entry in await db.PriceListEntries.Where(e => e.MinQuantity == minQuantity).ToListAsync())
        {
            entry.Price = price;
        }

        await db.SaveChangesAsync();
    }

    private async Task<Basket> OnlyBasketAsync()
    {
        await using var db = fixture.CreateDbContext();
        return await db.Baskets.AsNoTracking().SingleAsync();
    }

    private static LineItem Line(Basket basket) => basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
}
