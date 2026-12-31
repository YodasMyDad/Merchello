using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Somebody starts a checkout as a guest, and a customer signs in with the same browser. Everything that was typed with the
/// customer's own email address stays. What was typed with another one can be of somebody else, so the customer gets the
/// items and nothing more. Two baskets that become one, a basket that becomes the customer's, and one that is being paid all
/// follow this rule.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class SharedComputerHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Home = "1 High Street";
    private const string Private = "7 Private Lane";
    private const string Stranger = "stranger@example.com";
    private const string Warehouse = "99 Warehouse Way";
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _browser = site.CreateStorefrontClient();
    private readonly HttpClient _otherBrowser = site.CreateStorefrontClient();
    private QuoteShop.Member _member = null!;
    private Guid _productId;
    private Guid _warehouseId;

    /// <summary>What the customer has when they sign in.</summary>
    public enum Situation
    {
        NoBasket,
        OwnBasket,

        /// <summary>A basket of their own, while the one in this browser is being paid. The two stay apart.</summary>
        BeingPaid
    }

    public async Task InitializeAsync()
    {
        _member = await _shop.CreateMemberAsync();
        (await ShowOrderNotesAsync(true)).ShouldBeTrue();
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

    public async Task DisposeAsync()
    {
        _browser.Dispose();
        _otherBrowser.Dispose();
        await ShowOrderNotesAsync(false);
    }

    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    [InlineData(Situation.BeingPaid)]
    public async Task TypedBySomebodyElse_CustomerSeesNothingOfIt(Situation situation)
    {
        await PrepareAsync(situation);
        await FillInAsync(Stranger);

        await SignInAsync(situation);

        await ShouldShowNothingAsync();
        await _shop.LoadPageAsync(_browser);
        await ShouldShowNothingAsync();
    }

    /// <summary>The delivery address waits in the session while the order is collected, and comes back with delivery.</summary>
    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    [InlineData(Situation.BeingPaid)]
    public async Task TypedBySomebodyElseBeforePickup_DoesNotComeBackWithDelivery(Situation situation)
    {
        await PrepareAsync(situation);
        await FillInAsync(Stranger);
        await ChooseAsync(_browser, "pickup");

        await SignInAsync(situation);

        if (situation != Situation.OwnBasket)
        {
            var state = await _shop.GetStateAsync(_browser);
            state.GetProperty("fulfillmentMode").GetString().ShouldBe("pickup");
            StreetOf(state, "shippingAddress").ShouldBe(Warehouse, "where to collect is not private");
            state.GetProperty("shippingAddress").GetProperty("name").GetString().ShouldNotBe("Test Buyer");
            state.GetProperty("shippingAddress").GetProperty("email").GetString().ShouldNotBe(Stranger);
        }

        await ChooseAsync(_browser, "ship");
        await ShouldShowNothingAsync();
    }

    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    [InlineData(Situation.BeingPaid)]
    public async Task TypedWithTheOwnEmail_StaysAfterSigningIn(Situation situation)
    {
        await PrepareAsync(situation);
        await FillInAsync(_member.Email);

        await SignInAsync(situation);

        await ShouldShowEverythingAsync();
        await _shop.LoadPageAsync(_browser);
        await ShouldShowEverythingAsync();

        async Task ShouldShowEverythingAsync()
        {
            var state = await _shop.GetStateAsync(_browser);
            StreetOf(state, "shippingAddress").ShouldBe(Private);
            StreetOf(state, "billingAddress").ShouldBe(Private);
            state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
            state.GetProperty("customerNote").GetString().ShouldBe("Note");
            state.GetProperty("deliveryInstructions").GetString().ShouldBe("Under the mat");
            state.GetProperty("isGift").GetBoolean().ShouldBeTrue();
            state.GetProperty("giftMessage").GetString().ShouldBe("With love");
            state.GetProperty("acceptsMarketing").GetBoolean().ShouldBeTrue();
            state.GetProperty("appliedGiftCards").GetArrayLength().ShouldBe(1);
        }
    }

    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    public async Task PickupChosenWithTheOwnEmail_StaysPickup(Situation situation)
    {
        await PrepareAsync(situation);
        await FillInAsync(_member.Email);
        await ChooseAsync(_browser, "pickup");

        await SignInAsync(situation);

        var state = await _shop.GetStateAsync(_browser);
        state.GetProperty("fulfillmentMode").GetString().ShouldBe("pickup");
        await ChooseAsync(_browser, "ship");
        StreetOf(await _shop.GetStateAsync(_browser), "shippingAddress").ShouldBe(Private);
    }

    /// <summary>A shopper who has typed nothing yet can only be the one who signs in.</summary>
    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    [InlineData(Situation.BeingPaid)]
    public async Task NothingPersonalTyped_GiftCardStays(Situation situation)
    {
        await PrepareAsync(situation);
        await AddProductAsync(_browser);
        await ApplyGiftCardAsync();

        await SignInAsync(situation);

        (await _shop.GetStateAsync(_browser)).GetProperty("appliedGiftCards").GetArrayLength().ShouldBe(1);
    }

    /// <summary>The address in the customer's own basket is theirs. The one in this browser does not replace it.</summary>
    [Fact]
    public async Task CustomerHasAnAddressAlready_KeepsIt()
    {
        await PrepareAsync(Situation.OwnBasket);
        await _shop.DeliverToAsync(_otherBrowser, CreateAddress(Home, _member.Email));
        await FillInAsync(_member.Email);

        await SignInAsync(Situation.OwnBasket);

        var state = await _shop.GetStateAsync(_browser);
        StreetOf(state, "shippingAddress").ShouldBe(Home);
        state.GetProperty("customerNote").GetString().ShouldBe("Note", "their own basket has none");
        state.GetProperty("appliedGiftCards").GetArrayLength().ShouldBe(1);
    }

    /// <summary>A reminder shows what is in the basket. It must not go to whoever used the browser before.</summary>
    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    [InlineData(Situation.BeingPaid)]
    public async Task TypedBySomebodyElse_ReminderOfTheBasketGoesToTheCustomer(Situation situation)
    {
        await PrepareAsync(situation);
        await FillInAsync(Stranger);

        await SignInAsync(situation);
        await AddProductAsync(_browser);

        var basketId = await GetBasketIdAsync(_browser);
        (await ReadCheckoutsAsync()).ShouldNotContain(x => x.BasketId == basketId && x.Email == Stranger);
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });
        (await ReadCheckoutsAsync()).Single(x => x.BasketId == basketId).Email.ShouldBe(_member.Email);
    }

    /// <summary>Somebody who came with the link in a reminder has shown whose mailbox it is.</summary>
    [Fact]
    public async Task CameWithARecoveryLink_ReminderStaysRecovered()
    {
        await AddProductAsync(_otherBrowser);
        await _shop.DeliverToAsync(_otherBrowser, CreateAddress(Private));
        var token = await _shop.AbandonAsync(await GetBasketIdAsync(_otherBrowser));
        await _shop.RecoverAsync(_browser, token);

        await _shop.SignInAsync(_browser, _member);

        var basketId = await GetBasketIdAsync(_browser);
        var checkout = (await ReadCheckoutsAsync()).Single(x => x.BasketId == basketId);
        checkout.Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
        checkout.Email.ShouldBe(_member.Email);
    }

    private async Task PrepareAsync(Situation situation)
    {
        if (situation != Situation.NoBasket)
        {
            await _shop.SignInAsync(_otherBrowser, _member);
            await AddProductAsync(_otherBrowser);
        }
    }

    private async Task SignInAsync(Situation situation)
    {
        if (situation == Situation.BeingPaid)
        {
            var basketId = await GetBasketIdAsync(_browser);
            await site.SeedAsync(data => data.CreateInvoiceWithOrders(1, 1, 10m).BasketId = basketId);
        }

        await _shop.SignInAsync(_browser, _member);
    }

    private async Task FillInAsync(string email)
    {
        await AddProductAsync(_browser);
        var address = CreateAddress(Private, email);
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/addresses", new
        {
            email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true, acceptsMarketing = true
        });
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/notes", new
        {
            customerNote = "Note", deliveryInstructions = "Under the mat", isGift = true, giftMessage = "With love"
        });
        await ApplyGiftCardAsync();
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-email", new { email });
    }

    private async Task ApplyGiftCardAsync()
    {
        var currency = (await _shop.GetStateAsync(_browser)).GetProperty("basket").GetProperty("displayCurrencyCode").GetString();
        var code = await _shop.CreateGiftCardAsync(3m, currency);
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/gift-cards/apply", new { code });
    }

    private async Task ShouldShowNothingAsync()
    {
        var state = await _shop.GetStateAsync(_browser);
        foreach (var address in new[] { "shippingAddress", "billingAddress" })
        {
            StreetOf(state, address).ShouldBeNullOrEmpty(address);
            ReadAddress(state, address, "name").ShouldBeNullOrEmpty(address);
            ReadAddress(state, address, "postalCode").ShouldBeNullOrEmpty(address);
        }

        state.GetProperty("email").GetString().ShouldBe(_member.Email);
        state.GetProperty("customerNote").GetString().ShouldBeNullOrEmpty();
        state.GetProperty("deliveryInstructions").GetString().ShouldBeNullOrEmpty();
        state.GetProperty("isGift").GetBoolean().ShouldBeFalse();
        state.GetProperty("giftMessage").GetString().ShouldBeNullOrEmpty();
        state.GetProperty("acceptsMarketing").GetBoolean().ShouldBeFalse();
        state.GetProperty("appliedGiftCards").GetArrayLength().ShouldBe(0);
        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeTrue();
        state.GetProperty("basket").GetProperty("isEmpty").GetBoolean().ShouldBeFalse();
    }

    private Task<List<AbandonedCheckout>> ReadCheckoutsAsync() => _shop.QueryAsync(db => db.AbandonedCheckouts.AsNoTracking().ToListAsync());

    private Task<bool> ShowOrderNotesAsync(bool isShown) => _shop.UseAsync<IMerchelloStoreSettingsService, bool>(async settings =>
    {
        var store = await settings.GetStoreConfigurationAsync();
        store.Checkout.ShowOrderNotes = isShown;
        store.Checkout.ShowDeliveryInstructions = isShown;
        store.Checkout.ShowGiftOptions = isShown;
        return (await settings.SaveStoreConfigurationAsync(store)).Success;
    });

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

    private static string? StreetOf(JsonElement state, string address) => ReadAddress(state, address, "addressOne");

    /// <summary>A basket that has no address yet has none in the checkout either.</summary>
    private static string? ReadAddress(JsonElement state, string address, string field) =>
        state.GetProperty(address) is { ValueKind: JsonValueKind.Object } shown ? shown.GetProperty(field).GetString() : null;
}
