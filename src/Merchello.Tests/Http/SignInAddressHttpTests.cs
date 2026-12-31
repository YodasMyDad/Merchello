using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Locality.Dtos;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A customer leaves a basket with an address in it, comes back as a guest in another browser and signs in. The checkout
/// then has the address, and the box "Use shipping address as billing address", as they left them.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class SignInAddressHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Home = "1 High Street";
    private const string Office = "9 Office Road";
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _firstBrowser = site.CreateStorefrontClient();
    private readonly HttpClient _secondBrowser = site.CreateStorefrontClient();
    private QuoteShop.Member _member = null!;
    private Guid _productId;

    public async Task InitializeAsync()
    {
        _member = await _shop.CreateMemberAsync();
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            data.AddServiceRegion(warehouse, "FR");
            data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
            var product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: 10m);
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse);
            _productId = product.Id;
        });
        await _shop.SignInAsync(_firstBrowser, _member);
        await AddProductAsync(_firstBrowser);
    }

    public Task DisposeAsync()
    {
        _firstBrowser.Dispose();
        _secondBrowser.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task OneAddressForBoth_StaysTicked()
    {
        await _shop.DeliverToAsync(_firstBrowser, CreateAddress(Home));

        await ReturnAndSignInAsync();

        await ShouldShowAsync(_secondBrowser, Home, isSame: true);
        await _shop.LoadPageAsync(_secondBrowser);
        await ShouldShowAsync(_secondBrowser, Home, isSame: true);
    }

    /// <summary>A parcel must not go to the billing address because the shopper changed to another browser.</summary>
    [Fact]
    public async Task AnotherBillingAddress_StaysAnotherOne()
    {
        await _shop.DeliverToAsync(_firstBrowser, CreateAddress(Home), CreateAddress(Office));

        await ReturnAndSignInAsync();

        await ShouldShowAsync(_secondBrowser, Home, isSame: false, Office);
        await _shop.LoadPageAsync(_secondBrowser);
        await ShouldShowAsync(_secondBrowser, Home, isSame: false, Office);
    }

    /// <summary>The basket can have no more of the billing address than its country. That is no address to deliver to.</summary>
    [Fact]
    public async Task BillingAddressIsOnlyACountry_DeliveryAddressStays()
    {
        await _shop.PostOkAsync(_firstBrowser, "/api/merchello/checkout/capture-address", new
        {
            email = _member.Email, billingAddress = new { countryCode = "GB" }, shippingAddress = CreateAddress(Home), shippingSameAsBilling = false
        });

        await ReturnAndSignInAsync();

        await ShouldShowAsync(_secondBrowser, Home, isSame: true);
        await _shop.LoadPageAsync(_secondBrowser);
        await ShouldShowAsync(_secondBrowser, Home, isSame: true, Home);
    }

    /// <summary>The first browser still has its box ticked when a billing address is entered in the second one.</summary>
    [Fact]
    public async Task BillingAddressEnteredInAnotherBrowser_LeavesTheDeliveryAddress()
    {
        await _shop.DeliverToAsync(_firstBrowser, CreateAddress(Home));
        await ReturnAndSignInAsync();
        await _shop.DeliverToAsync(_secondBrowser, CreateAddress(Home), CreateAddress(Office));

        await _shop.LoadPageAsync(_firstBrowser);

        await ShouldShowAsync(_firstBrowser, Home, isSame: false, Office);
    }

    /// <summary>The box is only unticked by the shopper, also when what a guest entered before them is taken out.</summary>
    [Fact]
    public async Task MembersBasketIsBeingPaid_BoxOfTheGuestBasketStaysTicked()
    {
        var basketId = await GetBasketIdAsync(_firstBrowser);
        await site.SeedAsync(data => data.CreateInvoiceWithOrders(1, 1, 10m).BasketId = basketId);

        await ReturnAndSignInAsync();

        (await GetBasketIdAsync(_secondBrowser)).ShouldNotBe(basketId, "the two baskets stay apart");
        (await _shop.GetStateAsync(_secondBrowser)).GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
        await _shop.LoadPageAsync(_secondBrowser);
        (await _shop.GetStateAsync(_secondBrowser)).GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
    }

    /// <summary>The checkout page opens in the country of the storefront, which would turn the address into another one.</summary>
    [Fact]
    public async Task AddressInAnotherCountry_StorefrontFollowsIt()
    {
        await _shop.DeliverToAsync(_firstBrowser, CreateAddress("5 Rue Haute", "FR"));
        await _shop.PostOkAsync(_secondBrowser, "/api/merchello/storefront/shipping/country", new { countryCode = "GB" });

        await ReturnAndSignInAsync();

        var shown = await _secondBrowser.GetFromJsonAsync<JsonElement>("/api/merchello/storefront/shipping/country");
        shown.GetProperty("code").GetString().ShouldBe("FR");
        await ShouldShowAsync(_secondBrowser, "5 Rue Haute", isSame: true);
    }

    private async Task ReturnAndSignInAsync()
    {
        await AddProductAsync(_secondBrowser);
        await _shop.PostOkAsync(_secondBrowser, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });
        await _shop.SignInAsync(_secondBrowser, _member);
    }

    private async Task ShouldShowAsync(HttpClient browser, string delivery, bool isSame, string? billing = null)
    {
        var state = await _shop.GetStateAsync(browser);
        state.GetProperty("shippingAddress").GetProperty("addressOne").GetString().ShouldBe(delivery);
        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBe(isSame);
        if (billing != null)
        {
            state.GetProperty("billingAddress").GetProperty("addressOne").GetString().ShouldBe(billing);
        }

        (await _shop.GetBasketAsync(await GetBasketIdAsync(browser))).ShippingAddress.AddressOne.ShouldBe(delivery);
    }

    private AddressDto CreateAddress(string street, string countryCode = "GB")
    {
        var address = _shop.CreateAddress(street);
        address.CountryCode = countryCode;
        address.Email = _member.Email;
        return address;
    }

    private Task AddProductAsync(HttpClient browser) =>
        _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _productId, quantity = 1 });

    private static async Task<Guid> GetBasketIdAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("id").GetGuid();
}
