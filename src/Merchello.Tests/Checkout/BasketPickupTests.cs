using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Checkout;

/// <summary>
/// A basket remembers that it is collected, for the browsers that did not make it.
/// </summary>
[Collection("Integration Tests")]
public class BasketPickupTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICheckoutSessionService _sessions;
    private readonly Guid _warehouseId = Guid.NewGuid();

    public BasketPickupTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.MockHttpContext.ClearSession();
        _sessions = fixture.GetService<ICheckoutSessionService>();
    }

    [Fact]
    public void Location_IsKeptUntilTheOrderIsDelivered()
    {
        var basket = new Basket();
        var data = basket.GetProtectedExtendedData();
        data["other"] = "stays";
        basket.SetProtectedExtendedData(data);

        BasketPickup.SetLocation(basket, _warehouseId).ShouldBeTrue();
        BasketPickup.SetLocation(basket, _warehouseId).ShouldBeFalse("nothing changed");
        BasketPickup.GetLocation(basket).ShouldBe(_warehouseId);

        BasketPickup.SetLocation(basket, null).ShouldBeTrue();
        BasketPickup.GetLocation(basket).ShouldBeNull();
        basket.GetProtectedExtendedData()["other"].ShouldBe("stays");
    }

    [Fact]
    public async Task NewBrowser_CollectsTheBasketToo()
    {
        var basket = CreateCollectedBasket();

        var session = await BasketPickup.GetSessionAsync(_sessions, basket, CancellationToken.None);

        BasketPickup.IsChosenIn(session).ShouldBeTrue();
        session.SelectedPickupWarehouseId.ShouldBe(_warehouseId);
        session.ShippingAddress.AddressOne.ShouldBe("5 Depot Lane");
        session.ShippingSameAsBilling.ShouldBeFalse("the buyer does not live in the shop");
    }

    [Fact]
    public async Task BrowserWithAnAddressOfItsOwn_GoesOnDelivering()
    {
        var basket = CreateCollectedBasket();
        await SaveAsync(basket, Home(), Home(), isTicked: true);

        var session = await BasketPickup.GetSessionAsync(_sessions, basket, CancellationToken.None);

        BasketPickup.IsChosenIn(session).ShouldBeFalse();
        session.ShippingAddress.AddressOne.ShouldBe("1 High Street");
    }

    [Fact]
    public async Task Basket_FollowsTheBrowserThatGoesOn()
    {
        var basket = CreateCollectedBasket();
        await SaveAsync(basket, Home(), Home(), isTicked: true);
        var session = await _sessions.GetSessionAsync(basket.Id);

        BasketPickup.UseChoiceOf(session, basket).ShouldBeTrue();

        BasketPickup.GetLocation(basket).ShouldBeNull();
        basket.ShippingAddress.AddressOne.ShouldBe("1 High Street");
        BasketPickup.UseChoiceOf(session, basket).ShouldBeFalse("it is as this browser has it");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChoosingDeliveryAgain_GivesBackTheAddressAndTheBox(bool isTicked)
    {
        var basket = new Basket { Id = Guid.NewGuid() };
        await SaveAsync(basket, isTicked ? Home() : Office(), Home(), isTicked);
        await _sessions.SaveFulfillmentModeAsync(basket.Id, "pickup", _warehouseId, Depot());

        var (delivery, isSameAsBilling) = BasketPickup.GetDelivery(await _sessions.GetSessionAsync(basket.Id), basket);

        delivery.AddressOne.ShouldBe("1 High Street");
        isSameAsBilling.ShouldBe(isTicked);
    }

    [Fact]
    public void ShopperWhoOnlyGaveABillingAddress_HasItDeliveredThere()
    {
        var session = new CheckoutSession
        {
            FulfillmentMode = "pickup",
            SelectedPickupWarehouseId = _warehouseId,
            BillingAddress = Home(),
            ShippingAddress = Depot(),
            StashedShippingAddress = new Address { CountryCode = "GB" }
        };

        var (delivery, isSameAsBilling) = BasketPickup.GetDelivery(session, new Basket());

        delivery.AddressOne.ShouldBe("1 High Street");
        isSameAsBilling.ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgentsAreToldTheBoxAsTheBasketHasIt(bool isSame)
    {
        var basket = new Basket { Id = Guid.NewGuid(), Currency = "GBP", BillingAddress = isSame ? Home() : Office(), ShippingAddress = Home() };
        await using (var db = _fixture.CreateDbContext())
        {
            db.Baskets.Add(basket);
            await db.SaveChangesAsync();
        }

        var state = await _fixture.GetService<ICheckoutProtocolStateService>()
            .GetSessionStateAsync(new GetSessionStateParameters { BasketId = basket.Id });

        state.ShouldNotBeNull().ShippingSameAsBilling.ShouldBe(isSame);
    }

    private Basket CreateCollectedBasket()
    {
        var basket = new Basket { Id = Guid.NewGuid(), BillingAddress = Home(), ShippingAddress = Depot() };
        BasketPickup.SetLocation(basket, _warehouseId);
        return basket;
    }

    private Task SaveAsync(Basket basket, Address billing, Address delivery, bool isTicked) =>
        _sessions.SaveAddressesAsync(new SaveSessionAddressesParameters
        {
            BasketId = basket.Id,
            Billing = billing,
            Shipping = delivery,
            SameAsBilling = isTicked
        });

    private static Address Home() => CreateAddress("Ann Buyer", "1 High Street", "Leeds", "LS1 1AA");
    private static Address Office() => CreateAddress("Ann Buyer", "9 Office Road", "York", "YO1 1AA");
    private static Address Depot() => CreateAddress("The Shop", "5 Depot Lane", "Hull", "HU1 1AA");

    private static Address CreateAddress(string name, string street, string town, string postcode) => new()
    {
        Name = name, AddressOne = street, TownCity = town, PostalCode = postcode, CountryCode = "GB", CountyState = new CountyState()
    };
}
