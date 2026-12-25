using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A frozen price belongs to its quantity break. Buying fewer or more pieces gives the price of the new break.
/// </summary>
[Collection("Integration Tests")]
public class FrozenPriceQuantityTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, 10, 1, 80)]
    [InlineData(true, 1, 10, 70)]
    [InlineData(false, 10, 1, 80)]
    [InlineData(false, 1, 10, 70)]
    public async Task ChangedQuantity_GetsThePriceOfItsBreak(bool freeze, int quantity, int newQuantity, int expectedPrice)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var basket = await shop.AddAsync("FR", "EUR", quantity);
        var frozenAt = Line(basket).PriceFrozenAtUtc;
        shop.OpenBasket(basket.Id);

        await shop.Checkout.UpdateLineItemQuantity(Line(basket).Id, newQuantity, "FR");

        var line = Line(await shop.LoadAsync(basket.Id));
        line.Quantity.ShouldBe(newQuantity);
        line.PresentmentUnitPriceOverride.ShouldBe(expectedPrice);
        line.Amount.ShouldBe(expectedPrice * 1.25m);
        line.FrozenUnitPrice.ShouldBe(freeze ? line.Amount : null);
        // The freeze does not start again, or changing the quantity would keep an old price for ever
        line.PriceFrozenAtUtc.ShouldBe(frozenAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AddingMoreOfTheSameProduct_ReachesTheNextBreak(bool freeze)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var basket = await shop.AddAsync("FR", "EUR", 4);

        await shop.Checkout.AddToBasketAsync(basket, shop.Checkout.CreateLineItem(shop.Product, 6), "FR");

        Line(basket).Quantity.ShouldBe(10);
        Line(basket).PresentmentUnitPriceOverride.ShouldBe(70m);
        Line(basket).Amount.ShouldBe(87.50m);
    }

    [Fact]
    public async Task FrozenPrice_StaysWithinItsBreak_WhenTheShopChangesThePrice()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 2);
        await using (var db = fixture.CreateDbContext())
        {
            var entry = await db.PriceListEntries.SingleAsync(e => e.Price == 80m);
            entry.Price = 99m;
            await db.SaveChangesAsync();
        }

        shop.OpenBasket(basket.Id);
        await shop.Checkout.UpdateLineItemQuantity(Line(basket).Id, 3, "FR");
        await shop.Checkout.AddToBasketAsync(basket, shop.Checkout.CreateLineItem(shop.Product, 1), "FR");

        var line = Line(await shop.LoadAsync(basket.Id));
        line.PresentmentUnitPriceOverride.ShouldBe(80m);
        line.Amount.ShouldBe(100m);
        Line(basket).PresentmentUnitPriceOverride.ShouldBe(80m);
        Line(basket).Amount.ShouldBe(100m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SigningIn_AddsBothBaskets_AndReachesTheNextBreak(bool freeze)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var customerId = await CreateCustomerAsync();
        var own = await shop.AddAsync("FR", "EUR", 6, customerId);
        var guest = await shop.AddAsync("FR", "EUR", 4);
        Line(own).PresentmentUnitPriceOverride.ShouldBe(80m);
        shop.OpenBasket(guest.Id);

        await shop.Checkout.GetBasket(new GetBasketParameters { CustomerId = customerId });

        var line = Line(await shop.LoadAsync(own.Id));
        line.Quantity.ShouldBe(10);
        line.PresentmentUnitPriceOverride.ShouldBe(70m);
        line.Amount.ShouldBe(87.50m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SigningIn_PricesTheGuestsProductsForTheCustomersCountry(bool freeze)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        var customerId = await CreateCustomerAsync();
        var own = await shop.AddAsync("FR", "EUR", 1, customerId);
        await using (var db = fixture.CreateDbContext())
        {
            var saved = await db.Baskets.SingleAsync(b => b.Id == own.Id);
            saved.LineItems = [];
            await db.SaveChangesAsync();
        }

        var guest = await shop.AddAsync("DE", "EUR", 1);
        shop.OpenBasket(guest.Id);

        await shop.Checkout.GetBasket(new GetBasketParameters { CustomerId = customerId });

        Line(await shop.LoadAsync(own.Id)).PresentmentUnitPriceOverride.ShouldBe(80m);
    }

    private async Task<Guid> CreateCustomerAsync()
    {
        var builder = fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("member@example.com");
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return customer.Id;
    }

    private static LineItem Line(Core.Checkout.Models.Basket basket) =>
        basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
}
