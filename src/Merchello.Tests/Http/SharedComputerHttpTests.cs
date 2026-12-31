using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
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

    /// <summary>
    /// The customer fills in their email address before they sign in, and the page saves the address that is still in the form
    /// with it, for the price or for a payment form.
    /// </summary>
    [Theory]
    [InlineData("capture-address", false)]
    [InlineData("addresses", false)]
    [InlineData("initialize", false)]
    [InlineData("capture-address", true)]
    [InlineData("initialize", true)]
    [InlineData("capture-address", false, "pickup")]
    [InlineData("addresses", false, "pickup")]
    [InlineData("capture-address", true, "pickup")]
    [InlineData("capture-address", false, "digital")]
    [InlineData("addresses", false, "digital")]
    [InlineData("capture-address", true, "digital")]
    public async Task PageSavedTheOldAddressWithTheNewEmail_IsStillOfSomebodyElse(string save, bool isPageLoadedAgain, string kind = "delivery")
    {
        if (kind == "digital")
        {
            await MakeDigitalAsync();
        }

        await FillInAsync(Stranger);
        if (kind == "pickup")
        {
            await ChooseAsync(_browser, "pickup");
        }

        await _shop.LoadPageAsync(_browser);
        var address = CreateAddress(Private, _member.Email);
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-email", new { email = _member.Email });
        for (var i = 0; i < 2; i++)
        {
            await _shop.PostOkAsync(_browser, $"/api/merchello/checkout/{save}", save == "initialize"
                ? new { countryCode = "GB", autoSelectShipping = true, email = _member.Email, postalCode = "SW1A 9ZZ" }
                : kind == "delivery"
                    ? new { email = _member.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true }
                    : new { email = _member.Email, billingAddress = address, shippingSameAsBilling = kind == "digital", isLocalPickup = kind == "pickup" });
        }

        if (isPageLoadedAgain)
        {
            await _shop.LoadPageAsync(_browser);
        }

        (await SignInWithAnswerAsync()).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeTrue();

        if (kind == "pickup")
        {
            StreetOf(await _shop.GetStateAsync(_browser), "billingAddress").ShouldBeNullOrEmpty();
            await ChooseAsync(_browser, "ship");
        }

        await ShouldShowNothingAsync();
    }

    /// <summary>
    /// An order without delivery can have the email address in the billing address only. Saving the new one was the last
    /// moment to see that somebody else typed the rest.
    /// </summary>
    [Fact]
    public async Task OnlyABillingAddressWithTheNewEmail_IsStillOfSomebodyElse()
    {
        await MakeDigitalAsync();
        await AddProductAsync(_browser);
        await SaveAsync(Stranger);

        await SaveAsync(_member.Email);

        (await SignInWithAnswerAsync()).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeTrue();
        await ShouldShowNothingAsync();

        async Task SaveAsync(string email)
        {
            await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-email", new { email });
            await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-address", new
            {
                email, billingAddress = CreateAddress(Private, email), shippingSameAsBilling = false
            });
        }
    }

    /// <summary>
    /// The customer types their own billing address where somebody else chose pickup. The delivery address of that person is
    /// not on the page then, and must not appear when the customer chooses delivery.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OwnBillingAddressWithThePickupOfSomebodyElse_OnlyThatStays(bool isTypedHere)
    {
        await FillInAsync(Stranger);
        await ChooseAsync(_browser, "pickup");
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-email", new { email = _member.Email });
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-address", new
        {
            email = _member.Email, billingAddress = CreateAddress(Home, _member.Email), shippingSameAsBilling = false, isLocalPickup = true
        });

        (await SignInWithAnswerAsync(isTypedHere)).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeFalse();

        StreetOf(await _shop.GetStateAsync(_browser), "billingAddress").ShouldBe(Home);
        await ChooseAsync(_browser, "ship");
        StreetOf(await _shop.GetStateAsync(_browser), "shippingAddress").ShouldNotBe(Private);
    }

    /// <summary>The page knows that the shopper typed it there. An email address with a mistake in it changes nothing.</summary>
    [Theory]
    [InlineData(Situation.NoBasket)]
    [InlineData(Situation.OwnBasket)]
    [InlineData(Situation.BeingPaid)]
    public async Task TypedOnThePageThatSignsIn_StaysWhateverTheEmail(Situation situation)
    {
        await PrepareAsync(situation);
        await FillInAsync(Stranger);
        if (situation == Situation.BeingPaid)
        {
            await StartPayingAsync();
        }

        (await SignInWithAnswerAsync(isTypedHere: true)).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeFalse();

        var state = await _shop.GetStateAsync(_browser);
        StreetOf(state, "shippingAddress").ShouldBe(Private);
        state.GetProperty("customerNote").GetString().ShouldBe("Note");
        state.GetProperty("appliedGiftCards").GetArrayLength().ShouldBe(1);
    }

    /// <summary>An address that the customer changed after they gave their email address is theirs.</summary>
    [Fact]
    public async Task AddressChangedWithTheOwnEmail_Stays()
    {
        await FillInAsync(Stranger);
        var address = CreateAddress(Private, _member.Email);
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-address", new { email = _member.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
        address.AddressOne = Home;
        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-address", new { email = _member.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });

        (await SignInWithAnswerAsync()).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeFalse();

        StreetOf(await _shop.GetStateAsync(_browser), "shippingAddress").ShouldBe(Home);
    }

    /// <summary>Orders placed as a guest are not linked to an account by themselves. The basket is not theirs then, but the details go.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberWhoseOrdersAreNotLinked_SeesNothingOfSomebodyElse(bool isSignedInElsewhere)
    {
        await UnlinkCustomerAsync();
        await FillInAsync(Stranger);

        if (isSignedInElsewhere)
        {
            var cookies = await SignInWithoutBasketAsync();
            cookies[Core.Constants.Cookies.BasketId] = (await GetBasketIdAsync(_browser)).ToString();

            var state = JsonDocument.Parse(await GetAsync("/api/merchello/checkout/state", cookies)).RootElement;
            state.GetProperty("isLoggedIn").GetBoolean().ShouldBeTrue();
            StreetOf(state, "shippingAddress").ShouldBeNullOrEmpty();
            state.GetProperty("basket").GetProperty("isEmpty").GetBoolean().ShouldBeFalse();
            state.GetProperty("customerNote").GetString().ShouldBeNullOrEmpty();
        }
        else
        {
            (await SignInWithAnswerAsync()).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeTrue();
            await ShouldShowNothingAsync();
        }

        (await _shop.QueryAsync(db => db.Baskets.AsNoTracking().OrderByDescending(b => b.DateUpdated).FirstAsync())).CustomerId.ShouldBeNull();
    }

    /// <summary>The same for the page of checkout itself, which saves the email address of the member before it shows anything.</summary>
    [Fact]
    public async Task MemberWhoseOrdersAreNotLinked_OpensAPageWithNothingOfSomebodyElse()
    {
        await site.PublishHomePageAsync();
        await UnlinkCustomerAsync();
        await FillInAsync(Stranger);
        var cookies = await SignInWithoutBasketAsync();
        cookies[Core.Constants.Cookies.BasketId] = (await GetBasketIdAsync(_browser)).ToString();

        var page = await GetAsync("/checkout/information", cookies);

        page.ShouldContain(_member.Email);
        page.ShouldNotContain(Private);
        page.ShouldNotContain(Stranger);
    }

    /// <summary>A mistake in the email address does not come back to them later: what a member types is theirs.</summary>
    [Fact]
    public async Task MemberWhoseOrdersAreNotLinked_KeepsWhatTheyTyped()
    {
        await UnlinkCustomerAsync();
        await FillInAsync("mistake@example.com");
        (await SignInWithAnswerAsync(isTypedHere: true)).GetProperty("areDetailsRemoved").GetBoolean().ShouldBeFalse();
        await _shop.LoadPageAsync(_browser);
        StreetOf(await _shop.GetStateAsync(_browser), "shippingAddress").ShouldBe(Private);

        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/capture-address", new
        {
            email = _member.Email, billingAddress = CreateAddress(Home, _member.Email), shippingSameAsBilling = false
        });
        await _shop.LoadPageAsync(_browser);

        var state = await _shop.GetStateAsync(_browser);
        StreetOf(state, "billingAddress").ShouldBe(Home);
        StreetOf(state, "shippingAddress").ShouldBe(Private);
        state.GetProperty("customerNote").GetString().ShouldBe("Note");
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
            await StartPayingAsync();
        }

        await _shop.SignInAsync(_browser, _member);
    }

    private async Task StartPayingAsync()
    {
        var basketId = await GetBasketIdAsync(_browser);
        await site.SeedAsync(data => data.CreateInvoiceWithOrders(1, 1, 10m).BasketId = basketId);
    }

    private Task UnlinkCustomerAsync() => _shop.UseAsync<ICustomerService, bool>(async customers =>
    {
        var customer = (await customers.GetByEmailAsync(_member.Email)).ShouldNotBeNull();
        await customers.UpdateAsync(new UpdateCustomerParameters { Id = customer.Id, ClearMemberKey = true });
        await site.SeedAsync(data => data.CreateInvoiceWithOrders(1, 1, 10m).CustomerId = customer.Id);
        return true;
    });

    private Task MakeDigitalAsync() => _shop.QueryAsync(db => db.RootProducts
        .Where(root => root.Products.Any(product => product.Id == _productId))
        .ExecuteUpdateAsync(update => update.SetProperty(root => root.IsDigitalProduct, true)));

    /// <summary>Signs in as another page of the shop does, which knows nothing of the basket.</summary>
    /// <returns>The cookies of the member.</returns>
    private async Task<Dictionary<string, string>> SignInWithoutBasketAsync()
    {
        using var browser = site.CreateStorefrontClient();
        using var response = await browser.PostAsJsonAsync(
            "/api/merchello/checkout/sign-in", new { email = _member.Email, password = QuoteShop.MemberPassword });
        response.EnsureSuccessStatusCode();
        return response.Headers.GetValues("Set-Cookie")
            .Select(cookie => cookie.Split(';')[0].Split('=', 2))
            .ToDictionary(cookie => cookie[0], cookie => Uri.UnescapeDataString(cookie[1]));
    }

    private async Task<string> GetAsync(string url, Dictionary<string, string> cookies)
    {
        using var browser = site.CreateStorefrontClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={Uri.EscapeDataString(c.Value)}")));
        using var response = await browser.SendAsync(request);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync();
    }

    private Task<JsonElement> SignInWithAnswerAsync(bool isTypedHere = false) =>
        _shop.PostOkAsync(_browser, "/api/merchello/checkout/sign-in", new
        {
            email = _member.Email, password = QuoteShop.MemberPassword, areDetailsTypedHere = isTypedHere
        });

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
