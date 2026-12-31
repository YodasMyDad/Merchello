using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Locality.Dtos;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A recovery link opens a basket in a browser that knows nothing of it. The checkout shows the addresses of the basket, and
/// the box "Use shipping address as billing address" is unticked only when there are two.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class BasketLinkAddressHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Home = "1 High Street";
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _browser = site.CreateStorefrontClient();
    private readonly HttpClient _otherBrowser = site.CreateStorefrontClient();
    private Guid _productId;

    public Task InitializeAsync() => site.SeedAsync(data =>
    {
        var warehouse = data.CreateWarehouse();
        data.AddServiceRegion(warehouse, "GB");
        data.CreateShippingOption("Standard", warehouse, fixedCost: 5m);
        var product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: 10m);
        data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 100);
        _productId = product.Id;
    });

    public Task DisposeAsync()
    {
        _browser.Dispose();
        _otherBrowser.Dispose();
        return Task.CompletedTask;
    }

    [Theory]
    [InlineData("Leeds", "LS1 1AA", null)]
    [InlineData("London", "SW1A 1AA", "The Firm")]
    public async Task SameStreetButAnotherBillingAddress_DeliveryAddressStays(string town, string postalCode, string? name)
    {
        var billing = CreateAddress(town, postalCode);
        billing.Name = name ?? billing.Name;
        await AddProductAsync();
        await _shop.DeliverToAsync(_browser, CreateAddress(), billing);

        var state = await OpenLinkAsync();

        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeFalse();
        var delivery = state.GetProperty("shippingAddress");
        delivery.GetProperty("townCity").GetString().ShouldBe("London");
        delivery.GetProperty("name").GetString().ShouldBe(CreateAddress().Name);
        state.GetProperty("billingAddress").GetProperty("townCity").GetString().ShouldBe(town);
        state.GetProperty("billingAddress").GetProperty("name").GetString().ShouldBe(billing.Name);
    }

    [Fact]
    public async Task BillingAddressIsOnlyACountry_BoxIsTickedAndBillingFilledIn()
    {
        await AddProductAsync();
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-address", new
        {
            email = CreateAddress().Email, billingAddress = new { countryCode = "GB" }, shippingAddress = CreateAddress(), shippingSameAsBilling = false
        });

        var state = await OpenLinkAsync();

        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
        state.GetProperty("shippingAddress").GetProperty("addressOne").GetString().ShouldBe(Home);
        state.GetProperty("billingAddress").GetProperty("addressOne").GetString().ShouldBe(Home);
        state.GetProperty("email").GetString().ShouldNotBeNullOrEmpty();
    }

    [Fact]
    public async Task OneAddressForBoth_BoxIsTicked()
    {
        await AddProductAsync();
        await _shop.DeliverToAsync(_browser, CreateAddress());

        var state = await OpenLinkAsync();

        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
        state.GetProperty("shippingAddress").GetProperty("addressOne").GetString().ShouldBe(Home);
        state.GetProperty("billingAddress").GetProperty("addressOne").GetString().ShouldBe(Home);
    }

    private async Task<JsonElement> OpenLinkAsync()
    {
        var basketId = (await _browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("id").GetGuid();
        await _shop.RecoverAsync(_otherBrowser, await _shop.AbandonAsync(basketId));
        return await _shop.GetStateAsync(_otherBrowser);
    }

    private AddressDto CreateAddress(string town = "London", string postalCode = "SW1A 1AA")
    {
        var address = _shop.CreateAddress(Home, postalCode);
        address.TownCity = town;
        return address;
    }

    private Task AddProductAsync() =>
        _shop.PostOkAsync(_browser, "/api/merchello/storefront/basket/add", new { productId = _productId, quantity = 1 });
}
