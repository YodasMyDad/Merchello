using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Factories;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications.BasketNotifications;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Upsells;

/// <summary>
/// A basket never grows by itself: an auto-add rule adds its product once, what the shopper takes out stays out, and
/// units the shopper added themselves stay theirs. Every step works on the stored basket, as separate requests do.
/// </summary>
[Collection("Integration Tests")]
public class AutoAddedUnitsTests : IClassFixture<ServiceTestFixture>
{
    private const string Camera = "Camera";
    private const string Tripod = "Tripod";
    private const string Mug = "Mug";
    private const string CardA = "Card A";
    private const string CardB = "Card B";
    private const string CardC = "Card C";

    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutService _checkout;
    private readonly ICheckoutSessionService _sessions;
    private readonly Dictionary<string, Product> _products = [];
    private Guid _basketId;
    private Guid _cameraTypeId;
    private Guid _cardTypeId;

    public AutoAddedUnitsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _checkout = fixture.GetService<ICheckoutService>();
        _sessions = fixture.GetService<ICheckoutSessionService>();
    }

    [Theory]
    [InlineData(UpsellSortBy.Random)]
    [InlineData(UpsellSortBy.PriceLowToHigh)]
    public async Task ManyChanges_AddTheProductOnce(UpsellSortBy sortBy)
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1, sortBy: sortBy);
        await AddAsync(Camera);

        for (var quantity = 2; quantity <= 6; quantity++)
        {
            await SetQuantityAsync(Camera, quantity);
            await AddAsync(Mug);
        }

        (await AutoAddedAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task RecommendationChanges_TheBasketDoesNot()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        (await AutoAddedAsync()).ShouldBe([CardA]);

        await SetStockAsync(CardA, 0);
        await SetQuantityAsync(Camera, 2);
        await AddAsync(Mug);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 1, [Mug] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task RemovedProduct_IsNotReplacedByTheNextOne()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);

        await RemoveAsync(CardA);
        await SetQuantityAsync(Camera, 2);
        await AddAsync(Tripod);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [Tripod] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task RemovedProduct_StaysOutWhenTheSessionIsGone()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await RemoveAsync(CardA);

        await _sessions.ClearSessionAsync(_basketId);
        await SetQuantityAsync(Camera, 2);
        await RemoveAsync(Camera);
        await AddAsync(Camera);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1 });
    }

    [Fact]
    public async Task RemovedProduct_IsNotAddedByAnotherRule()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1, recommend: CardA);
        await CreateRuleAsync(maxProducts: 1, recommend: CardA);
        await AddAsync(Camera);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1, [CardA] = 1 }, ignoreOrder: true);

        await RemoveAsync(CardA);
        await AddAsync(Tripod);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1, [Tripod] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task OwnProductRemovedByTheShopper_IsNotPutBackByTheRule()
    {
        await SeedAsync();
        await AddAsync(CardA);
        await CreateRuleAsync(maxProducts: 1, recommend: CardA);
        await AddAsync(Camera);
        (await AutoAddedAsync()).ShouldBeEmpty();

        await RemoveAsync(CardA);
        await SetQuantityAsync(Camera, 2);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2 });
    }

    [Fact]
    public async Task TriggerTakenOutAndPutBack_AddsTheProductOnceMore()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);

        await RemoveAsync(Camera);
        (await UnitsAsync()).ShouldBeEmpty();

        await AddAsync(Camera);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1, [CardA] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task SecondTrigger_AddsOnlyWhatItBringsItself()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 4, recommend: CardA);
        await CreateRuleAsync(maxProducts: 4, trigger: Tripod, recommend: CardB);
        await AddAsync(Camera);
        (await AutoAddedAsync()).ShouldBe([CardA]);

        await AddAsync(Tripod);

        (await AutoAddedAsync()).ShouldBe([CardA, CardB], ignoreOrder: true);
    }

    /// <summary>A rule that matches filters added the red card for the red camera. Only the blue tripod is left.</summary>
    [Fact]
    public async Task TriggerGoes_WhatItsFiltersBroughtGoesToo()
    {
        await SeedAsync();
        var filterIds = await PaintAsync([Camera, CardA], [Tripod, CardB]);
        await CreateRuleAsync(maxProducts: 2, matchFilterIds: filterIds);
        await AddAsync(Camera);
        await AddAsync(Tripod);
        (await AutoAddedAsync()).ShouldBe([CardA, CardB], ignoreOrder: true);

        await RemoveAsync(Camera);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Tripod] = 1, [CardB] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task TriggerGoes_WhatTheOtherTriggerAlsoBringsStays()
    {
        await SeedAsync();
        var filterIds = await PaintAsync([Camera, Tripod, CardA, CardB, CardC], []);
        await CreateRuleAsync(maxProducts: 1, sortBy: UpsellSortBy.Random, matchFilterIds: filterIds);
        await AddAsync(Camera);
        var added = await AutoAddedAsync();
        await AddAsync(Tripod);

        await RemoveAsync(Camera);

        added.Count.ShouldBe(1);
        (await AutoAddedAsync()).ShouldBe(added);
    }

    [Fact]
    public async Task NewProductInTheRulesList_IsNotAddedToAnOldBasket()
    {
        await SeedAsync();
        await SetStockAsync(CardB, 0);
        await SetStockAsync(CardC, 0);
        await CreateRuleAsync(maxProducts: 4);
        await AddAsync(Camera);
        (await AutoAddedAsync()).ShouldBe([CardA]);

        await SetStockAsync(CardB, 10);
        await SetQuantityAsync(Camera, 2);
        await AddAsync(Mug);

        (await AutoAddedAsync()).ShouldBe([CardA]);
    }

    [Fact]
    public async Task AutoAddedProduct_TriggersNoOtherRule()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1, recommend: CardA);
        await CreateRuleAsync(maxProducts: 1, trigger: CardA, recommend: Mug);

        await AddAsync(Camera);
        await SetQuantityAsync(Camera, 2);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 1 }, ignoreOrder: true);

        // The shopper wants one themselves: now it is their product, and it does
        await AddAsync(CardA);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 2, [Mug] = 1 }, ignoreOrder: true);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnUnitsOnAnAutoAddedLine_StayWhenTheTriggerGoes(bool suppressIfInCart)
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1, suppressIfInCart: suppressIfInCart, recommend: CardA);
        await AddAsync(Camera);
        await AddAsync(CardA, 2);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1, [CardA] = 3 }, ignoreOrder: true);

        await RemoveAsync(Camera);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [CardA] = 2 });
        var basket = await LoadBasketAsync();
        basket.SubTotal.ShouldBe(10m);
        basket.LineItems.ShouldNotContain(li => li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AutoAddedByUpsellRule));
    }

    [Fact]
    public async Task OwnUnitsAddedThroughTheQuantity_StayWhenTheTriggerGoes()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await SetQuantityAsync(CardA, 4);

        await RemoveAsync(Camera);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [CardA] = 3 });
    }

    [Fact]
    public async Task ShopperLowersTheQuantity_TheRulesUnitGoesFirst()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await AddAsync(CardA, 2);

        await SetQuantityAsync(CardA, 2);
        (await AutoAddedAsync()).ShouldBeEmpty();
        await SetQuantityAsync(Camera, 2);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 2 }, ignoreOrder: true);

        await RemoveAsync(Camera);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [CardA] = 2 });
    }

    [Fact]
    public async Task RuleSwitchedOff_TakesBackItsOwnUnitOnly()
    {
        await SeedAsync();
        var ruleId = await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await AddAsync(CardA);

        await _fixture.GetService<IUpsellService>().DeactivateAsync(ruleId);
        await SetQuantityAsync(Camera, 2);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task MoreOfTheTrigger_ThroughAddToBasket_AddsNothing()
    {
        await SeedAsync();
        await SetStockAsync(CardB, 0);
        await SetStockAsync(CardC, 0);
        await CreateRuleAsync(maxProducts: 2);
        (await AddToBasketAsync(Camera)).Quantity.ShouldBe(1);
        (await AutoAddedAsync()).ShouldBe([CardA]);
        await SetStockAsync(CardB, 10);

        var added = await AddToBasketAsync(Camera);

        added.Quantity.ShouldBe(1);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 1 }, ignoreOrder: true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignIn_KeepsTheRulesUnitApartFromTheShoppersOwn(bool isRuleUnitInCustomerBasket)
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        Task AddTriggerAsync() => AddAsync(Camera);
        Task AddOwnUnitsAsync() => AddAsync(CardA, 2);
        await (isRuleUnitInCustomerBasket ? AddOwnUnitsAsync() : AddTriggerAsync());
        var guestBasketId = _basketId;
        var customerId = await StartCustomerBasketAsync();
        await (isRuleUnitInCustomerBasket ? AddTriggerAsync() : AddOwnUnitsAsync());

        await SignInAsync(guestBasketId, customerId);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1, [CardA] = 3 }, ignoreOrder: true);
        await RemoveAsync(Camera);
        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [CardA] = 2 });
    }

    [Fact]
    public async Task SignIn_WithTheRulesUnitInBothBaskets_KeepsOne()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        var guestBasketId = _basketId;
        var customerId = await StartCustomerBasketAsync();
        await AddAsync(Camera);

        await SignInAsync(guestBasketId, customerId);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [CardA] = 1 }, ignoreOrder: true);
        await RemoveAsync(Camera);
        (await UnitsAsync()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignIn_WhatTheShopperTookOutOfEitherBasket_StaysOut(bool isTakenOutBySignedInShopper)
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        if (!isTakenOutBySignedInShopper) await RemoveAsync(CardA);
        var guestBasketId = _basketId;
        var customerId = await StartCustomerBasketAsync();
        await AddAsync(Camera);
        if (isTakenOutBySignedInShopper) await RemoveAsync(CardA);

        await SignInAsync(guestBasketId, customerId);
        await AddAsync(Tripod);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 2, [Tripod] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task CopyForAnotherDevice_RemembersWhatTheShopperTookOut()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await RemoveAsync(CardA);

        var copy = await _checkout.CloneRecoveredBasketForGuestAsync(await LoadBasketAsync());
        _basketId = copy.Id;
        await AddAsync(Tripod);

        (await UnitsAsync()).ShouldBe(new Dictionary<string, int> { [Camera] = 1, [Tripod] = 1 }, ignoreOrder: true);
    }

    [Fact]
    public async Task Order_CreditsTheRuleWithItsOwnUnitOnly()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await AddAsync(CardA, 2);

        (await GetConversionsAsync()).ShouldHaveSingleItem().Amount.ShouldBe(5m);
    }

    [Fact]
    public async Task Order_ShopperTookTheRulesUnitOff_CreditsNothing()
    {
        await SeedAsync();
        await CreateRuleAsync(maxProducts: 1);
        await AddAsync(Camera);
        await AddAsync(CardA, 2);
        await SetQuantityAsync(CardA, 2);
        (await AutoAddedAsync()).ShouldBeEmpty();

        (await GetConversionsAsync()).ShouldBeEmpty();
    }

    /// <summary>Adds a product with the real method and gives the handler what that method announced.</summary>
    private async Task<BasketItemAddedNotification> AddToBasketAsync(string name)
    {
        BasketItemAddedNotification? added = null;
        var publisher = new Mock<IMerchelloNotificationPublisher>();
        publisher.Setup(x => x.PublishAsync(It.IsAny<BasketItemAddedNotification>(), It.IsAny<CancellationToken>()))
            .Callback<BasketItemAddedNotification, CancellationToken>((n, _) => added = n)
            .Returns(Task.CompletedTask);
        var checkout = ActivatorUtilities.CreateInstance<CheckoutService>(_fixture.ServiceProvider, publisher.Object);
        var basket = await LoadBasketAsync();
        await checkout.AddToBasketAsync(basket, _checkout.CreateLineItem(_products[name], 1), "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        await CreateHandler().HandleAsync(added.ShouldNotBeNull(), CancellationToken.None);
        return added;
    }

    /// <summary>Goes on with a new, empty basket of a signed-in customer.</summary>
    private async Task<Guid> StartCustomerBasketAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var customer = builder.CreateCustomer("signs-in@example.com");
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var basket = _checkout.CreateBasket("GBP", "£");
        basket.CustomerId = customer.Id;
        basket.ShippingAddress = builder.CreateTestAddress(countryCode: "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _basketId = basket.Id;
        return customer.Id;
    }


    /// <summary>The first request after the sign-in, in the browser with the guest's basket.</summary>
    private async Task SignInAsync(Guid guestBasketId, Guid customerId)
    {
        var request = _fixture.MockHttpContext.HttpContext!;
        request.Items.Clear();
        request.Request.Headers.Cookie = $"{Constants.Cookies.BasketId}={guestBasketId}";
        try
        {
            _basketId = (await _checkout.GetBasket(new GetBasketParameters { CustomerId = customerId }))!.Id;
        }
        finally
        {
            request.Request.Headers.Remove("Cookie");
            request.Items.Clear();
        }
    }

    /// <summary>What the rules are credited with when the basket becomes an order.</summary>
    private async Task<List<RecordUpsellConversionParameters>> GetConversionsAsync()
    {
        var session = await _sessions.GetSessionAsync(_basketId);
        var invoice = new Invoice { Id = Guid.NewGuid() };
        invoice.ExtendedData[Constants.ExtendedDataKeys.UpsellImpressions] = JsonSerializer.Serialize(session.UpsellImpressions);
        var order = new Order { Id = Guid.NewGuid(), InvoiceId = invoice.Id, Invoice = invoice, LineItems = (await LoadBasketAsync()).LineItems };
        invoice.Orders = [order];
        return await UpsellConversionHandlerTests.RecordAsync(order);
    }

    private async Task SeedAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main", "GB");
        builder.AddServiceRegion(warehouse, "GB");
        var taxGroup = builder.CreateTaxGroup("Zero", 0m);
        var cameras = builder.CreateProductType("Cameras", "cameras");
        var cards = builder.CreateProductType("Cards", "cards");
        var other = builder.CreateProductType("Other", "other");
        foreach (var (name, type, price) in new[]
                 {
                     (Camera, cameras, 100m), (Tripod, cameras, 50m), (Mug, other, 8m),
                     (CardA, cards, 5m), (CardB, cards, 6m), (CardC, cards, 7m)
                 })
        {
            var root = builder.CreateProductRoot(name, taxGroup, type);
            var product = builder.CreateProduct(name, root, price);
            builder.AddWarehouseToProductRoot(root, warehouse);
            builder.CreateProductWarehouse(product, warehouse, stock: 10, trackStock: true);
            _products[name] = product;
        }

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        (_cameraTypeId, _cardTypeId) = (cameras.Id, cards.Id);

        var basket = _checkout.CreateBasket("GBP", "£");
        basket.ShippingAddress = builder.CreateTestAddress(countryCode: "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        _basketId = basket.Id;
    }

    private async Task<List<Guid>> PaintAsync(string[] red, string[] blue)
    {
        await using var db = _fixture.CreateDbContext();
        var colours = new ProductFilterGroup { Name = "Colour" };
        db.Add(colours);
        foreach (var (name, painted) in new[] { ("Red", red), ("Blue", blue) })
        {
            var ids = painted.Select(p => _products[p].Id).ToList();
            colours.Filters.Add(new ProductFilter { Name = name, Products = await db.Products.Where(p => ids.Contains(p.Id)).ToListAsync() });
        }

        await db.SaveChangesAsync();
        return colours.Filters.Select(f => f.Id).ToList();
    }

    private async Task<Guid> CreateRuleAsync(
        int maxProducts,
        UpsellSortBy sortBy = UpsellSortBy.PriceLowToHigh,
        bool suppressIfInCart = true,
        string? trigger = null,
        string? recommend = null,
        List<Guid>? matchFilterIds = null)
    {
        var upsells = _fixture.GetService<IUpsellService>();
        var created = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = "Auto-add",
            Heading = "You need this",
            AutoAddToBasket = true,
            MaxProducts = maxProducts,
            SortBy = sortBy,
            SuppressIfInCart = suppressIfInCart,
            TriggerRules =
            [
                new CreateUpsellTriggerRuleParameters
                {
                    TriggerType = trigger == null ? UpsellTriggerType.ProductTypes : UpsellTriggerType.SpecificProducts,
                    TriggerIds = [trigger == null ? _cameraTypeId : _products[trigger].ProductRootId],
                    ExtractFilterIds = matchFilterIds
                }
            ],
            RecommendationRules =
            [
                new CreateUpsellRecommendationRuleParameters
                {
                    RecommendationType = recommend == null
                        ? UpsellRecommendationType.ProductTypes
                        : UpsellRecommendationType.SpecificProducts,
                    RecommendationIds = [recommend == null ? _cardTypeId : _products[recommend].ProductRootId],
                    MatchTriggerFilters = matchFilterIds != null
                }
            ]
        });
        created.Success.ShouldBeTrue();
        (await upsells.ActivateAsync(created.ResultObject!.Id)).Success.ShouldBeTrue();
        return created.ResultObject.Id;
    }

    private async Task AddAsync(string name, int quantity = 1)
    {
        var basket = await LoadBasketAsync();
        var lineItem = _checkout.CreateLineItem(_products[name], quantity);
        await _checkout.AddToBasketAsync(basket, lineItem, "GB");
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
        await CreateHandler().HandleAsync(
            new BasketItemAddedNotification(basket, lineItem, _products[name], quantity), CancellationToken.None);
    }

    private async Task SetQuantityAsync(string name, int quantity)
    {
        var basket = await LoadBasketAsync();
        var lineItem = basket.LineItems.Single(li => li.ProductId == _products[name].Id);
        var oldQuantity = lineItem.Quantity;
        lineItem.Quantity = quantity;
        await SaveAsync(basket);
        await CreateHandler().HandleAsync(
            new BasketItemQuantityChangedNotification(basket, lineItem, oldQuantity, quantity), CancellationToken.None);
    }

    private async Task RemoveAsync(string name)
    {
        var basket = await LoadBasketAsync();
        var lineItem = basket.LineItems.Single(li => li.ProductId == _products[name].Id);
        basket.LineItems.Remove(lineItem);
        await SaveAsync(basket);
        var notification = new BasketItemRemovedNotification(basket, lineItem);
        await new AutoAddRemovalTracker(_sessions, NullLogger<AutoAddRemovalTracker>.Instance)
            .HandleAsync(notification, CancellationToken.None);
        await CreateHandler().HandleAsync(notification, CancellationToken.None);
    }

    private async Task SaveAsync(Basket basket)
    {
        await _checkout.CalculateBasketAsync(new CalculateBasketParameters { Basket = basket, CountryCode = "GB" });
        await _checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
    }

    private async Task SetStockAsync(string name, int stock)
    {
        var productId = _products[name].Id;
        await _fixture.DbContext.ProductWarehouses
            .Where(pw => pw.ProductId == productId)
            .ExecuteUpdateAsync(s => s.SetProperty(pw => pw.Stock, stock));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Basket> LoadBasketAsync()
    {
        _fixture.DbContext.ChangeTracker.Clear();
        return await _fixture.DbContext.Baskets.AsNoTracking().SingleAsync(b => b.Id == _basketId);
    }

    private async Task<Dictionary<string, int>> UnitsAsync() =>
        (await LoadBasketAsync()).LineItems.ToDictionary(li => li.Name!, li => li.Quantity);

    private async Task<List<string>> AutoAddedAsync() =>
        (await LoadBasketAsync()).LineItems
        .Where(li => li.ExtendedData.ContainsKey(Constants.ExtendedDataKeys.AutoAddedByUpsellRule))
        .Select(li => li.Name!)
        .ToList();

    private AutoAddUpsellHandler CreateHandler() => new(
        _fixture.GetService<IUpsellEngine>(),
        _fixture.GetService<IUpsellService>(),
        _fixture.GetService<IUpsellContextBuilder>(),
        _fixture.GetService<ILineItemService>(),
        _fixture.GetService<LineItemFactory>(),
        _checkout,
        _sessions,
        NullLogger<AutoAddUpsellHandler>.Instance,
        _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());
}
