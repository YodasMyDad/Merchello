using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.ExchangeRates.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A quote in another currency than the store's is paid in that currency, to the penny.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteCurrencyHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);
    private ExchangeRateSnapshot? _before;

    public async Task InitializeAsync()
    {
        await _shop.OpenAsync();
        _before = await _shop.SetRateAsync(1.17m);
    }

    public async Task DisposeAsync()
    {
        await _shop.CloseAsync();
        await _shop.RestoreRatesAsync(_before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForeignCurrencyQuote_IsShownAndPaidAsQuoted(bool rateChangesBeforeReopening)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.CurrencyCode = "EUR");
        await _shop.OpenLinkAsync(browser, quote);
        if (rateChangesBeforeReopening)
        {
            await _shop.SetRateAsync(1.31m);
            await _shop.OpenLinkAsync(browser, quote);
        }

        var initialized = await _shop.PostOkAsync(browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", postalCode = "M1 1AE" });
        initialized.GetProperty("combinedShippingTotal").GetDecimal().ShouldBe(quote.Amounts.Shipping);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress("9 New Road", "M1 1AE"));

        var express = await _shop.PostOkAsync(browser, "/api/merchello/checkout/express/quote", new { countryCode = "GB", postalCode = "M1 1AE" });
        (express.GetProperty("currencyCode").GetString(), express.GetProperty("shipping").GetDecimal(), express.GetProperty("total").GetDecimal())
            .ShouldBe(("EUR", quote.Amounts.Shipping, quote.Amounts.Total), express.ToString());
        var basket = await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket");
        basket.GetProperty("displayCurrencyCode").GetString().ShouldBe("EUR", "saving an address must not show another currency");
        (basket.GetProperty("displayDiscount").GetDecimal(), basket.GetProperty("displayShipping").GetDecimal(),
                basket.GetProperty("displayTax").GetDecimal(), basket.GetProperty("displayTotal").GetDecimal())
            .ShouldBe((quote.Amounts.Discount, quote.Amounts.Shipping, quote.Amounts.Tax, quote.Amounts.Total), basket.ToString());
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    /// <summary>
    /// A wallet shows its own summary and refuses one that does not add up, so its amounts are those of the page and the order.
    /// </summary>
    [Theory]
    [InlineData(null, false)]
    [InlineData(null, true)]
    [InlineData("EUR", false)]
    [InlineData("EUR", true)]
    public async Task ExpressWallet_ShowsTheAmountsOfThePageAndTheOrder(string? currency, bool goesToAnotherRegion)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft =>
        {
            draft.CurrencyCode = currency ?? draft.CurrencyCode;
            draft.DiscountAmount = 33.33m;
            draft.LineItems[0].Quantity = 7;
            draft.LineItems[0].UnitPrice = 19.99m;
        });
        await _shop.OpenLinkAsync(browser, quote);
        var address = goesToAnotherRegion ? _shop.CreateNorthernIrishAddress() : _shop.CreateAddress();

        var wallet = await _shop.PostOkAsync(browser, "/api/merchello/checkout/express/quote", new
        {
            countryCode = address.CountryCode, regionCode = address.RegionCode, postalCode = address.PostalCode
        });

        var page = (await _shop.DeliverToAsync(browser, address)).GetProperty("basket");
        var invoice = await _shop.PayAsync(browser);
        var shown = (Of(wallet, "discount"), Of(wallet, "shipping"), Of(wallet, "tax"), Of(wallet, "total"));
        shown.ShouldBe((Of(page, "displayDiscount"), Of(page, "displayShipping"), Of(page, "displayTax"), Of(page, "displayTotal")));
        shown.ShouldBe((invoice.Discount, invoice.Orders!.Sum(x => x.ShippingCost), invoice.Tax, invoice.Total));
        (Of(wallet, "subTotal") - Of(wallet, "discount") + Of(wallet, "shipping") + Of(wallet, "tax")).ShouldBe(Of(wallet, "total"));
        Of(wallet, "totalMinorUnits").ShouldBe(invoice.Total * 100m);
        if (!goesToAnotherRegion)
        {
            QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts);
        }

        static decimal Of(JsonElement amounts, string name) => amounts.GetProperty(name).GetDecimal();
    }

    /// <summary>
    /// The buyer pays the same in the quote's currency, and the store's books follow the rate of the day the link is opened.
    /// </summary>
    [Fact]
    public async Task ReopeningTheLink_TakesTheNewExchangeRate_ForTheStoresOwnAmounts()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.CurrencyCode = "EUR");
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var before = await _shop.GetBasketAsync(basketId);
        before.Total.ShouldBe(ToStore(1.17m, quote.Amounts.Total), 0.05m);

        await _shop.SetRateAsync(1.31m);
        (await _shop.OpenLinkAsync(browser, quote)).ShouldBe(basketId);

        var basket = await _shop.GetBasketAsync(basketId);
        (basket.Shipping, basket.Tax).ShouldBe((ToStore(1.31m, quote.Amounts.Shipping), ToStore(1.31m, quote.Amounts.Tax)));
        basket.Total.ShouldBe(ToStore(1.31m, quote.Amounts.Total), 0.05m);
        var invoice = await _shop.PayAsync(browser);
        QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts);
        invoice.TotalInStoreCurrency.ShouldBe(ToStore(1.31m, quote.Amounts.Total));
        invoice.TaxInStoreCurrency.ShouldBe(ToStore(1.31m, quote.Amounts.Tax));

        static decimal ToStore(decimal rate, decimal amount) => Math.Round(amount * rate, 2, MidpointRounding.AwayFromZero);
    }
}
