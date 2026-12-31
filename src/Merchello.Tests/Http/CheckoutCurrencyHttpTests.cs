using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The currency on the page is the currency of the charge, also when the market of a country does not use the usual
/// currency of that country.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class CheckoutCurrencyHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private static readonly (string, decimal) Lamp = (YenMarketShop.Currency, YenMarketShop.LampPrice);
    private static readonly (string, decimal) LampAndDelivery = (YenMarketShop.Currency, YenMarketShop.LampPrice + 800m);
    private readonly YenMarketShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData("nothing")]
    [InlineData("the page")]
    [InlineData("the address")]
    [InlineData("the delivery")]
    [InlineData("the payment method")]
    public async Task ReloadingCheckout_KeepsTheCurrencyOfTheMarket(string reloadAfter)
    {
        using var browser = await _shop.StartShoppingAsync();
        await ExpectPageAsync(browser, LampAndDelivery);
        await ReloadAsync("the page");
        await _shop.SaveAddressAsync(browser);
        await ReloadAsync("the address");
        await _shop.ChooseShippingAsync(browser);
        await ReloadAsync("the delivery");
        await _shop.ChoosePaymentMethodAsync(browser);
        await ReloadAsync("the payment method");

        Charged(await _shop.PayAsync(browser)).ShouldBe(LampAndDelivery);

        async Task ReloadAsync(string step)
        {
            if (step == reloadAfter)
            {
                await ExpectPageAsync(browser, LampAndDelivery);
                await ExpectPageAsync(browser, LampAndDelivery);
            }
        }
    }

    [Fact]
    public async Task CollectingTheOrder_KeepsTheCurrencyOfTheMarket()
    {
        using var browser = await _shop.StartShoppingAsync();
        await _shop.LoadPageAsync(browser);
        await _shop.SaveAddressAsync(browser);

        await _shop.PostAsync(browser, "checkout/fulfillment-mode", new { fulfillmentMode = "pickup", pickupWarehouseId = _shop.PickupWarehouseId });

        (await _shop.GetShownAsync(browser)).ShouldBe(Lamp);
        await ExpectPageAsync(browser, Lamp);
        Charged(await _shop.PayAsync(browser)).ShouldBe(Lamp);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryLink_InAnotherBrowser_ShowsTheCurrencyOfTheBasket(bool onThePage)
    {
        using var first = await _shop.StartShoppingAsync();
        await _shop.LoadPageAsync(first);
        await _shop.SaveAddressAsync(first);
        using var second = site.CreateStorefrontClient();

        await _shop.RecoverAsync(second, (await _shop.GetBasketAsync(first)).Id, onThePage);

        (await _shop.GetShownAsync(second)).ShouldBe(LampAndDelivery);
        await ExpectPageAsync(second, LampAndDelivery);
        await _shop.ChooseShippingAsync(second);
        Charged(await _shop.PayAsync(second)).ShouldBe(LampAndDelivery);
    }

    /// <summary>The page saves the address while the shopper types it.</summary>
    [Fact]
    public async Task TypingAnAddressInAnotherCountry_ChangesTheCountryAndTheCurrencyTogether()
    {
        using var browser = await _shop.StartShoppingAsync();
        await _shop.LoadPageAsync(browser);
        var address = _shop.CreateAddress(YenMarketShop.CountryWithoutMarket);

        await _shop.PostAsync(browser, "checkout/capture-address", new { email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });

        (await _shop.GetStorefrontCountryAsync(browser)).ShouldBe(YenMarketShop.CountryWithoutMarket);
        (await _shop.GetShownAsync(browser)).Currency.ShouldBe("SEK");
        await ExpectPageAsync(browser, ("SEK", 550m));
        await _shop.ChooseShippingAsync(browser);
        Charged(await _shop.PayAsync(browser)).ShouldBe(("SEK", 550m));
    }

    [Fact]
    public async Task OrderAgain_StartsInTheCountryAndCurrencyOfTheShopper()
    {
        using var browser = site.CreateStorefrontClient();
        await _shop.SignInAsNewMemberAsync(browser);
        await _shop.FillBasketAsync(browser, YenMarketShop.Country);
        await _shop.LoadPageAsync(browser);
        await _shop.SaveAddressAsync(browser);
        await _shop.ChooseShippingAsync(browser);
        var order = await _shop.PayAsync(browser);

        await _shop.PostAsync(browser, $"account/orders/{order.Id}/reorder", new { });

        var basket = await _shop.GetBasketAsync(browser);
        (basket.ShippingAddress.CountryCode, basket.Currency).ShouldBe((YenMarketShop.Country, YenMarketShop.Currency));
        Line(basket).PresentmentUnitPriceOverride.ShouldBe(YenMarketShop.LampPrice);
        (await _shop.GetShownAsync(browser)).ShouldBe(Lamp);
        await ExpectPageAsync(browser, LampAndDelivery);
        await _shop.SaveAddressAsync(browser);
        await _shop.ChooseShippingAsync(browser);
        Charged(await _shop.PayAsync(browser)).ShouldBe(LampAndDelivery);
    }

    [Fact]
    public async Task OrderAgain_WithoutAChosenCountry_StartsInTheCountryOfTheStorefront()
    {
        using var first = site.CreateStorefrontClient();
        var member = await _shop.SignInAsNewMemberAsync(first);
        await _shop.FillBasketAsync(first, YenMarketShop.Country);
        await _shop.LoadPageAsync(first);
        await _shop.SaveAddressAsync(first);
        await _shop.ChooseShippingAsync(first);
        var order = await _shop.PayAsync(first);
        using var second = site.CreateStorefrontClient();
        await _shop.SignInAsync(second, member);

        await _shop.PostAsync(second, $"account/orders/{order.Id}/reorder", new { });

        var basket = await _shop.GetBasketAsync(second);
        (basket.ShippingAddress.CountryCode, basket.Currency).ShouldBe((await _shop.GetStorefrontCountryAsync(second), _shop.StoreCurrency));
        Line(basket).PresentmentUnitPriceOverride.ShouldBeNull();
        (await _shop.GetShownAsync(second)).ShouldBe((_shop.StoreCurrency, 50m));
    }

    /// <summary>Loads the checkout page, and checks what it shows itself and what its script then asks for.</summary>
    private async Task ExpectPageAsync(HttpClient browser, (string Currency, decimal Total) expected)
    {
        (await _shop.LoadPageAsync(browser)).ShouldBe(expected);
        (await _shop.GetShownAsync(browser)).ShouldBe(expected);
        (await _shop.GetBasketAsync(browser)).Currency.ShouldBe(expected.Currency);
    }

    private static (string, decimal) Charged(Invoice invoice) => (invoice.CurrencyCode, invoice.Total);

    private static LineItem Line(Basket basket) => basket.LineItems.Single(x => x.LineItemType == LineItemType.Product);
}
