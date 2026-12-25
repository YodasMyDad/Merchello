using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Markets.Models;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A recovery link puts two baskets together, and a paid copy or a rule can take units out again. A frozen price then
/// follows its quantity and country, as when the shopper changes the basket. 80 euro in France, 70 from ten; 90 in Germany.
/// </summary>
[Collection("Integration Tests")]
public class RecoveredFrozenPriceTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData(true, false, 6, "FR", 10, 70)]
    [InlineData(true, true, 6, "FR", 10, 70)]
    [InlineData(false, false, 6, "FR", 10, 70)]
    [InlineData(false, true, 6, "FR", 10, 70)]
    [InlineData(true, false, 0, "DE", 1, 80)]
    [InlineData(true, true, 0, "DE", 1, 80)]
    [InlineData(false, false, 0, "DE", 1, 80)]
    public async Task OpeningTheLink_PricesTheMergedBasket(
        bool freeze, bool isOwn, int visitorQuantity, string recoveredCountry, int recoveredQuantity, decimal expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze);
        // Only for a link of the visitor's own basket does the recovered one stay, so there the other country is the visitor's
        var (visitorCountry, linkCountry) = isOwn ? (recoveredCountry, "FR") : ("FR", recoveredCountry);
        var customerId = isOwn ? (Guid?)null : await CreateCustomerAsync();
        var (inVisitorBasket, inRecovered) = isOwn && visitorQuantity == 0 ? (recoveredQuantity, 0) : (visitorQuantity, recoveredQuantity);
        var visitor = await AddOrWrapAsync(shop, visitorCountry, inVisitorBasket, null);
        var recovered = await AddOrWrapAsync(shop, linkCountry, inRecovered, customerId);

        var line = Line(await OpenLinkAsync(shop, visitor.Id, recovered.Id, isOwn));

        line.Quantity.ShouldBe(Math.Max(visitorQuantity, recoveredQuantity));
        line.PresentmentUnitPriceOverride.ShouldBe(expected);
        line.Amount.ShouldBe(expected * 1.25m);
        line.FrozenUnitPrice.ShouldBe(freeze ? line.Amount : null);
    }

    /// <summary>The price of the visitor's own line is a promise, also when a link brings nothing new.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OpeningTheLink_KeepsThePromisedPrice(bool isOwn)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var customerId = isOwn ? (Guid?)null : await CreateCustomerAsync();
        var visitor = await shop.AddAsync("FR", "EUR", 2);
        var recovered = await shop.AddAsync("FR", "EUR", 3, customerId);
        await using (var db = fixture.CreateDbContext())
        {
            await db.PriceListEntries.Where(e => e.Price == 80m).ExecuteUpdateAsync(s => s.SetProperty(e => e.Price, 99m));
        }

        var line = Line(await OpenLinkAsync(shop, visitor.Id, recovered.Id, isOwn));

        line.Quantity.ShouldBe(3);
        line.PresentmentUnitPriceOverride.ShouldBe(80m);
    }

    /// <summary>Somebody who is not signed in gets the items of the customer, not the prices of the customer's group.</summary>
    [Theory]
    [InlineData(true, PriceListAssignmentType.CustomerSegment, 80)]
    [InlineData(false, PriceListAssignmentType.CustomerSegment, 80)]
    [InlineData(true, PriceListAssignmentType.MemberGroup, 80)]
    [InlineData(true, PriceListAssignmentType.Market, 50)]
    [InlineData(false, PriceListAssignmentType.Market, 50)]
    public async Task CopyForAGuest_HasNoMemberPrice(bool hasBasket, PriceListAssignmentType assignedTo, decimal expected)
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var recovered = await shop.AddAsync("FR", "EUR", 1, await CreateCustomerAsync());
        await using (var db = fixture.CreateDbContext())
        {
            var list = new PriceList { Name = "Old", Alias = "old", CurrencyCode = "EUR", IsActive = false };
            list.Assignments.Add(new PriceListAssignment { AssignmentType = assignedTo, MarketId = assignedTo == PriceListAssignmentType.Market ? shop.France.Id : null });
            db.PriceLists.Add(list);
            var stored = await db.Baskets.SingleAsync(b => b.Id == recovered.Id);
            var lines = stored.LineItems.ToList();
            (Line(stored).PriceListId, Line(stored).PresentmentUnitPriceOverride) = (list.Id, 50m);
            (Line(stored).Amount, Line(stored).FrozenUnitPrice) = (62.50m, 62.50m);
            stored.LineItems = lines;
            await db.SaveChangesAsync();
        }

        var visitor = hasBasket ? await AddOrWrapAsync(shop, "FR", 0, null) : null;

        var line = Line(await OpenLinkAsync(shop, visitor?.Id, recovered.Id, isOwn: false));

        line.PresentmentUnitPriceOverride.ShouldBe(expected);
        Line(await shop.LoadAsync(recovered.Id)).PresentmentUnitPriceOverride.ShouldBe(50m); // the customer keeps theirs
    }

    [Fact]
    public async Task PaidCopiesLeave_TheRestHasThePriceOfItsQuantity()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var visitor = await shop.AddAsync("FR", "EUR", 1);
        var recovered = await shop.AddAsync("FR", "EUR", 10, await CreateCustomerAsync());
        Line(await OpenLinkAsync(shop, visitor.Id, recovered.Id, isOwn: false)).PresentmentUnitPriceOverride.ShouldBe(70m);
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoiceWithOrders(1, 1, 10m);
        (invoice.BasketId, invoice.PurchaseOrder) = (recovered.Id, "PO-1");
        await builder.SaveChangesAsync();
        Open(shop, visitor.Id);

        await shop.Checkout.GetBasket(new GetBasketParameters());

        var line = Line(await shop.LoadAsync(visitor.Id));
        line.Quantity.ShouldBe(1);
        line.PresentmentUnitPriceOverride.ShouldBe(80m);
    }

    [Fact]
    public async Task RuleTakesItsUnitBack_TheRestHasThePriceOfItsQuantity()
    {
        using var shop = await MarketPricedShop.CreateAsync(fixture, freeze: true);
        var basket = await shop.AddAsync("FR", "EUR", 10);
        AutoAddedUnits.Mark(Line(basket), Guid.NewGuid(), null);
        await shop.Checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        var handler = new AutoAddUpsellHandler(
            fixture.GetService<IUpsellEngine>(),
            fixture.GetService<IUpsellService>(),
            fixture.GetService<IUpsellContextBuilder>(),
            fixture.GetService<ILineItemService>(),
            fixture.GetService<LineItemFactory>(),
            shop.Checkout,
            fixture.GetService<ICheckoutSessionService>(),
            NullLogger<AutoAddUpsellHandler>.Instance,
            fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());

        await handler.HandleAsync(new BasketItemRemovedNotification(basket, new LineItem { ProductId = Guid.NewGuid() }), CancellationToken.None);

        var line = Line(await shop.LoadAsync(basket.Id));
        line.Quantity.ShouldBe(9);
        line.PresentmentUnitPriceOverride.ShouldBe(80m);
    }

    private async Task<Basket> OpenLinkAsync(MarketPricedShop shop, Guid? visitorBasketId, Guid recoveredBasketId, bool isOwn)
    {
        if (visitorBasketId is { } id)
        {
            Open(shop, id);
        }

        var opened = await shop.Checkout.OpenRecoveredBasketAsync(
            new OpenRecoveredBasketParameters { Basket = await shop.LoadAsync(recoveredBasketId), IsOwnBasket = isOwn });
        await shop.Checkout.RefreshRecoveredBasketAsync(opened.Basket);
        fixture.DbContext.ChangeTracker.Clear();
        return await shop.LoadAsync(opened.Basket.Id);
    }

    private void Open(MarketPricedShop shop, Guid basketId)
    {
        fixture.MockHttpContext.HttpContext!.Items.Clear();
        shop.OpenBasket(basketId);
    }

    /// <summary>A basket with the product, or for quantity 0 with something else, so it is not empty.</summary>
    private async Task<Basket> AddOrWrapAsync(MarketPricedShop shop, string country, int quantity, Guid? customerId)
    {
        var basket = await shop.AddAsync(country, "EUR", Math.Max(1, quantity), customerId);
        if (quantity == 0)
        {
            await using var db = fixture.CreateDbContext();
            (await db.Baskets.SingleAsync(b => b.Id == basket.Id)).LineItems =
                [LineItemFactory.CreateCustomLineItem(Guid.Empty, "Gift wrap", "WRAP", 4m, cost: 0m, 1, isTaxable: false, taxRate: 0m)];
            await db.SaveChangesAsync();
        }

        return basket;
    }

    private async Task<Guid> CreateCustomerAsync()
    {
        var builder = fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("member@example.com");
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return customer.Id;
    }

    private static LineItem Line(Basket basket) => basket.LineItems.Single(li => li.LineItemType == LineItemType.Product);
}
