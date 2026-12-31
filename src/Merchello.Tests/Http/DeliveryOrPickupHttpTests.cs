using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A shopper changes between delivery and collecting the order, also in another browser. An order is never delivered to the
/// shop, and the delivery address stays what the shopper typed.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class DeliveryOrPickupHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Home = "1 High Street";
    private const string Office = "9 Office Road";
    private const string Warehouse = "99 Warehouse Way";
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _browser = site.CreateStorefrontClient();
    private readonly HttpClient _otherBrowser = site.CreateStorefrontClient();
    private QuoteShop.Member _member = null!;
    private Guid _productId;
    private Guid _warehouseId;

    public async Task InitializeAsync()
    {
        _member = await _shop.CreateMemberAsync();
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            warehouse.AllowLocalPickup = true;
            warehouse.Address.AddressOne = Warehouse;
            _warehouseId = warehouse.Id;
            data.AddServiceRegion(warehouse, "GB");
            data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
            var product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: 10m);
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse, stock: 100);
            _productId = product.Id;
        });
    }

    public Task DisposeAsync()
    {
        _browser.Dispose();
        _otherBrowser.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task DeliveryChosenTwice_KeepsBothAddresses()
    {
        await AddProductAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home), CreateAddress(Office));
        await ChooseAsync(_browser, "pickup");
        await ChooseAsync(_browser, "ship");

        var answer = await ChooseAsync(_browser, "ship");

        StreetOf(answer, "shippingAddress").ShouldBe(Home);
        answer.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeFalse();
        await ShouldDeliverAsync(_browser, Home, isSame: false, Office);
    }

    /// <summary>A browser that asks for delivery first has no address in its session yet. The basket has one.</summary>
    [Fact]
    public async Task DeliveryChosenInANewBrowser_KeepsTheAddressOfTheBasket()
    {
        await StartAsMemberAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home, _member.Email));
        await _shop.SignInAsync(_otherBrowser, _member);

        await ChooseAsync(_otherBrowser, "ship");

        await ShouldDeliverAsync(_otherBrowser, Home, isSame: true, Home);
    }

    /// <summary>While the order is collected there is only a billing form. With the box ticked it is the delivery address too.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyABillingAddressTyped_DeliversThere(bool isPageLoadedFirst)
    {
        await AddProductAsync(_browser);
        if (isPageLoadedFirst)
        {
            await _shop.PostOkAsync(_browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });
        }

        await ChooseAsync(_browser, "pickup");
        await SaveBillingAsync(_browser, Office);

        var answer = await ChooseAsync(_browser, "ship");

        StreetOf(answer, "shippingAddress").ShouldBe(Office);
        answer.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
        await ShouldDeliverAsync(_browser, Office, isSame: true, Office);
    }

    /// <summary>The answer to the change says the same about the box as the checkout does after that.</summary>
    [Fact]
    public async Task AnotherBillingAddressTypedForPickup_BoxIsUntickedAtOnce()
    {
        await AddProductAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home));
        await ChooseAsync(_browser, "pickup");
        await SaveBillingAsync(_browser, Office);

        var answer = await ChooseAsync(_browser, "ship");

        StreetOf(answer, "shippingAddress").ShouldBe(Home);
        answer.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeFalse();
        await ShouldDeliverAsync(_browser, Home, isSame: false, Office);
    }

    [Fact]
    public async Task PickupChosen_OtherBrowserOfTheCustomerCollectsToo()
    {
        await StartAsMemberAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home, _member.Email));
        await ChooseAsync(_browser, "pickup");

        await _shop.SignInAsync(_otherBrowser, _member);

        await ShouldCollectAsync(_otherBrowser);
        await _shop.LoadPageAsync(_otherBrowser);
        await ShouldCollectAsync(_otherBrowser);
        await ShouldCollectAsync(_browser);
    }

    [Fact]
    public async Task PickupChosen_RecoveryLinkOpensItAsPickup()
    {
        await AddProductAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home));
        await ChooseAsync(_browser, "pickup");
        var token = await _shop.AbandonAsync(await GetBasketIdAsync(_browser));

        await _shop.RecoverAsync(_otherBrowser, token);

        await ShouldCollectAsync(_otherBrowser);
        await _shop.LoadPageAsync(_otherBrowser);
        await ShouldCollectAsync(_otherBrowser);
    }

    /// <summary>The page is still open when the session of the browser has ended. It then only knows what it sends.</summary>
    [Fact]
    public async Task SessionEndedWhileCollecting_SavingTheBillingAddressKeepsPickup()
    {
        await StartAsMemberAsync(_browser);
        await ChooseAsync(_browser, "pickup");
        await _shop.SignInAsync(_otherBrowser, _member);

        await SaveBillingAsync(_otherBrowser, Office);

        await ShouldCollectAsync(_otherBrowser);
    }

    [Fact]
    public async Task DeliveryAfterPickupInAnotherBrowser_NeverGoesToTheShop()
    {
        await StartAsMemberAsync(_browser);
        await ChooseAsync(_browser, "pickup");
        await _shop.SignInAsync(_otherBrowser, _member);

        var answer = await ChooseAsync(_otherBrowser, "ship");

        StreetOf(answer, "shippingAddress").ShouldBeNullOrEmpty();
        (await _shop.GetBasketAsync(await GetBasketIdAsync(_otherBrowser))).ShippingAddress.AddressOne.ShouldBeNullOrEmpty();
    }

    /// <summary>Each browser goes on with what was chosen there. The basket follows the one that is used.</summary>
    [Theory]
    [InlineData("page")]
    [InlineData("addresses")]
    [InlineData("address field")]
    public async Task PickupChosenElsewhere_BrowserWithItsOwnAddressDelivers(string step)
    {
        await StartAsMemberAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home, _member.Email));
        await _shop.SignInAsync(_otherBrowser, _member);
        await ChooseAsync(_otherBrowser, "pickup");
        var address = CreateAddress(Home, _member.Email);
        switch (step)
        {
            case "page":
                await _shop.LoadPageAsync(_browser);
                break;
            case "addresses":
                await SaveAsync("addresses");
                break;
            default:
                address.Company = "Home Ltd";
                await SaveAsync("capture-address");
                break;
        }

        await _shop.LoadPageAsync(_browser);
        await ShouldDeliverAsync(_browser, Home, isSame: true, Home);
        var basket = await _shop.GetBasketAsync(await GetBasketIdAsync(_browser));
        basket.Shipping.ShouldBe(5m);
        basket.ShippingAddress.TownCity.ShouldBe("London");

        Task SaveAsync(string url) => _shop.PostOkAsync(_browser, $"/api/merchello/checkout/{url}", new
        {
            email = _member.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true
        });
    }

    /// <summary>The country that a page starts with is a guess for a delivery. It does not move the shop.</summary>
    [Fact]
    public async Task CheckoutStartedInAnotherCountry_PickupLocationStaysWhereItIs()
    {
        await AddProductAsync(_browser);
        await ChooseAsync(_browser, "pickup");
        var before = (await _shop.GetBasketAsync(await GetBasketIdAsync(_browser))).ShippingAddress;

        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/initialize", new { countryCode = "FR", autoSelectShipping = true });

        await ShouldCollectAsync(_browser);
        var after = (await _shop.GetBasketAsync(await GetBasketIdAsync(_browser))).ShippingAddress;
        after.CountryCode.ShouldBe(before.CountryCode);
        after.CountyState.RegionCode.ShouldBe(before.CountyState.RegionCode);
    }

    [Fact]
    public async Task ItemAddedWhileCollecting_NoDeliveryCharge()
    {
        await AddProductAsync(_browser);
        await ChooseAsync(_browser, "pickup");

        await AddProductAsync(_browser);

        await ShouldCollectAsync(_browser);
    }

    [Fact]
    public async Task PickupLocationClosed_ShopperCanStillChooseDelivery()
    {
        await AddProductAsync(_browser);
        await _shop.DeliverToAsync(_browser, CreateAddress(Home));
        await ChooseAsync(_browser, "pickup");
        (await _shop.UseAsync<IWarehouseService, bool>(async warehouses =>
            (await warehouses.UpdateWarehouse(new UpdateWarehouseParameters { WarehouseId = _warehouseId, AllowLocalPickup = false })).Success)).ShouldBeTrue();

        (await _shop.GetStateAsync(_browser)).GetProperty("pickupLocations").EnumerateArray()
            .Select(x => x.GetProperty("pickupWarehouseId").GetGuid()).ShouldNotContain(_warehouseId);
        (await _shop.SendAsync(_browser, HttpMethod.Post, "/api/merchello/checkout/fulfillment-mode", new { fulfillmentMode = "pickup", pickupWarehouseId = _warehouseId }))
            .Status.ShouldBe(HttpStatusCode.UnprocessableEntity);

        await ChooseAsync(_browser, "ship");
        await ShouldDeliverAsync(_browser, Home, isSame: true, Home);
    }

    private async Task StartAsMemberAsync(HttpClient browser)
    {
        await _shop.SignInAsync(browser, _member);
        await AddProductAsync(browser);
    }

    private Task SaveBillingAsync(HttpClient browser, string street) => _shop.PostOkAsync(browser, "/api/merchello/checkout/addresses", new
    {
        email = _member.Email, billingAddress = CreateAddress(street, _member.Email), shippingAddress = new AddressDto { CountryCode = "GB" },
        shippingSameAsBilling = false, isLocalPickup = true
    });

    private async Task ShouldDeliverAsync(HttpClient browser, string delivery, bool isSame, string billing)
    {
        var state = await _shop.GetStateAsync(browser);
        state.GetProperty("fulfillmentMode").GetString().ShouldBe("ship");
        StreetOf(state, "shippingAddress").ShouldBe(delivery);
        StreetOf(state, "billingAddress").ShouldBe(billing);
        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBe(isSame);
        (await _shop.GetBasketAsync(await GetBasketIdAsync(browser))).ShippingAddress.AddressOne.ShouldBe(delivery);
    }

    private async Task ShouldCollectAsync(HttpClient browser)
    {
        var state = await _shop.GetStateAsync(browser);
        state.GetProperty("fulfillmentMode").GetString().ShouldBe("pickup");
        state.GetProperty("selectedPickupWarehouseId").GetGuid().ShouldBe(_warehouseId);
        var basket = await _shop.GetBasketAsync(await GetBasketIdAsync(browser));
        basket.ShippingAddress.AddressOne.ShouldBe(Warehouse);
        basket.Shipping.ShouldBe(0m);
    }

    private Task<JsonElement> ChooseAsync(HttpClient browser, string mode) =>
        _shop.PostOkAsync(browser, "/api/merchello/checkout/fulfillment-mode", new
        {
            fulfillmentMode = mode, pickupWarehouseId = mode == "pickup" ? _warehouseId : (Guid?)null
        });

    private AddressDto CreateAddress(string street, string? email = null)
    {
        var address = _shop.CreateAddress(street);
        address.Email = email ?? address.Email;
        return address;
    }

    private Task AddProductAsync(HttpClient browser) =>
        _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _productId, quantity = 1 });

    private static async Task<Guid> GetBasketIdAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("id").GetGuid();

    private static string? StreetOf(JsonElement state, string address) => state.GetProperty(address).GetProperty("addressOne").GetString();
}
