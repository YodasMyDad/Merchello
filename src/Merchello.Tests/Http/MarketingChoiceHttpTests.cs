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
        await _shop.PostOkAsync(_browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });
    }

    private Task SaveAddressAsync(bool accepts, bool? isChosen)
    {
        var address = _shop.CreateAddress();
        address.Email = _member.Email;
        return _shop.PostOkAsync(_browser, "/api/merchello/checkout/addresses", new
        {
            email = _member.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true, acceptsMarketing = accepts,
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
