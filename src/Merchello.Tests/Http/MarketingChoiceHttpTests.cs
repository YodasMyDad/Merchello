using Merchello.Core.Customers.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The box for news and offers in checkout. Only the shopper changes a subscription: a page that loads, or a box that nobody
/// touched, says nothing.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class MarketingChoiceHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);
    private readonly HttpClient _browser = site.CreateStorefrontClient();
    private QuoteShop.Member _member = null!;

    public async Task InitializeAsync()
    {
        await _shop.OpenAsync();
        _member = await _shop.CreateMemberAsync();
    }

    public async Task DisposeAsync()
    {
        _browser.Dispose();
        await _shop.CloseAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PageLoaded_BoxShowsTheSubscriptionOfTheCustomer(bool isSubscribed)
    {
        await SubscribeAsync(isSubscribed);
        await StartAsync();

        await _shop.PostOkAsync(_browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });

        (await IsTickedAsync()).ShouldBe(isSubscribed);
        await _shop.LoadPageAsync(_browser);
        (await IsTickedAsync()).ShouldBe(isSubscribed);
    }

    [Fact]
    public async Task BoxNotTouched_SubscriberStaysSubscribed()
    {
        await SubscribeAsync(true);
        await StartAsync();

        await SaveAddressAsync(accepts: false, isChosen: false);
        await _shop.PayAsync(_browser);

        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBeTrue();
    }

    [Fact]
    public async Task BoxUnticked_StaysUntickedAndEndsTheSubscription()
    {
        await SubscribeAsync(true);
        await StartAsync();
        await SaveAddressAsync(accepts: false, isChosen: true);

        await _shop.LoadPageAsync(_browser);
        (await IsTickedAsync()).ShouldBeFalse();

        // The page that was loaded again knows nothing of the choice that was made before
        await SaveAddressAsync(accepts: false, isChosen: false);
        (await IsTickedAsync()).ShouldBeFalse();
        await _shop.PayAsync(_browser);
        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBeFalse();
    }

    /// <summary>
    /// A card form has an order as soon as it opens, and that order took the choice that was made until then. The shopper can
    /// still change their mind.
    /// </summary>
    [Theory]
    [InlineData("capture-address", true)]
    [InlineData("capture-address", false)]
    [InlineData("addresses", true)]
    [InlineData("addresses", false)]
    public async Task BoxChangedAfterTheCardFormOpened_ChangesTheSubscription(string save, bool accepts)
    {
        await SubscribeAsync(!accepts);
        await StartAsync();
        await SaveAddressAsync(accepts: !accepts, isChosen: false);
        await OpenCardFormAsync();

        await SaveAddressAsync(accepts, isChosen: true, save);

        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBe(accepts);
    }

    [Fact]
    public async Task BoxNotTouchedAfterTheCardFormOpened_ChangesNothing()
    {
        await SubscribeAsync(true);
        await StartAsync();
        await SaveAddressAsync(accepts: false, isChosen: false);
        await OpenCardFormAsync();

        await SaveAddressAsync(accepts: false, isChosen: false, "capture-address");
        await SaveAddressAsync(accepts: false, isChosen: false);

        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBeTrue();
    }

    /// <summary>The page repeats the choice with every address. It must not undo what the customer did elsewhere since.</summary>
    [Fact]
    public async Task UnsubscribedWithALinkInTheMeantime_SavingAnAddressDoesNotUndoIt()
    {
        await StartAsync();
        await SaveAddressAsync(accepts: true, isChosen: true);
        await OpenCardFormAsync();
        await SubscribeAsync(false);

        await SaveAddressAsync(accepts: true, isChosen: true, "capture-address");

        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBeFalse();
    }

    /// <summary>The order was made for another email address, and is replaced by one that has the choice.</summary>
    [Fact]
    public async Task GuestGaveAnotherEmailAddress_NothingChangesForTheFirst()
    {
        await SubscribeAsync(true);
        await AddProductAsync();
        await SaveAddressAsync(accepts: false, isChosen: false);
        await OpenCardFormAsync();

        await SaveAddressAsync(accepts: false, isChosen: true, "capture-address", $"other-{Guid.NewGuid():N}@example.com");

        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBeTrue();
    }

    /// <summary>A page of the shop's own that does not say whether the box was touched works as before.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PageDoesNotSayWhetherItIsAChoice_ItIsOne(bool accepts)
    {
        await SubscribeAsync(!accepts);
        await StartAsync();

        await SaveAddressAsync(accepts, isChosen: null);
        await _shop.PayAsync(_browser);

        (await ReadCustomerAsync()).AcceptsMarketing.ShouldBe(accepts);
    }

    /// <summary>The shop can leave the box out. Nobody is asked then, whatever the page sends.</summary>
    [Fact]
    public async Task ShopDoesNotShowTheBox_SubscriberStaysSubscribed()
    {
        await SetBoxAsync(isShown: false, isTicked: false);
        try
        {
            await SubscribeAsync(true);
            await StartAsync();

            await SaveAddressAsync(accepts: false, isChosen: null);
            await _shop.PayAsync(_browser);

            (await ReadCustomerAsync()).AcceptsMarketing.ShouldBeTrue();
        }
        finally
        {
            await SetBoxAsync(isShown: true, isTicked: false);
        }
    }

    [Fact]
    public async Task ShopTicksTheBoxForGuests_StaysTickedWhenThePageLoads()
    {
        await SetBoxAsync(isShown: true, isTicked: true);
        try
        {
            await _shop.PostOkAsync(_browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });

            await _shop.PostOkAsync(_browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true });

            (await IsTickedAsync()).ShouldBeTrue();
        }
        finally
        {
            await SetBoxAsync(isShown: true, isTicked: false);
        }
    }

    private Task SetBoxAsync(bool isShown, bool isTicked) => _shop.UseAsync<IMerchelloStoreSettingsService, bool>(async settings =>
    {
        var store = await settings.GetStoreConfigurationAsync();
        (store.Checkout.ShowMarketingOptIn, store.Checkout.DefaultMarketingOptIn) = (isShown, isTicked);
        (await settings.SaveStoreConfigurationAsync(store)).Success.ShouldBeTrue();
        return true;
    });

    private async Task StartAsync()
    {
        await _shop.SignInAsync(_browser, _member);
        await AddProductAsync();
    }

    private Task AddProductAsync() =>
        _shop.PostOkAsync(_browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });

    private async Task OpenCardFormAsync()
    {
        var basketId = (await _shop.GetStateAsync(_browser)).GetProperty("basket").GetProperty("id").GetGuid();
        await site.SeedAsync(data =>
        {
            var invoice = data.CreateInvoiceWithOrders(1, 1, 10m);
            (invoice.BasketId, invoice.CustomerId) = (basketId, _member.CustomerId);
        });
    }

    private Task SaveAddressAsync(bool accepts, bool? isChosen, string save = "addresses", string? email = null)
    {
        email ??= _member.Email;
        var address = _shop.CreateAddress();
        address.Email = email;
        return _shop.PostOkAsync(_browser, $"/api/merchello/checkout/{save}", new
        {
            email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true, acceptsMarketing = accepts,
            hasExplicitMarketingPreference = isChosen
        });
    }

    private async Task<bool> IsTickedAsync() => (await _shop.GetStateAsync(_browser)).GetProperty("acceptsMarketing").GetBoolean();

    private Task<int> SubscribeAsync(bool isSubscribed) => _shop.QueryAsync(db => db.Customers
        .Where(c => c.Id == _member.CustomerId)
        .ExecuteUpdateAsync(x => x.SetProperty(c => c.AcceptsMarketing, isSubscribed)));

    private Task<Customer> ReadCustomerAsync() =>
        _shop.QueryAsync(db => db.Customers.AsNoTracking().SingleAsync(c => c.Id == _member.CustomerId));
}
