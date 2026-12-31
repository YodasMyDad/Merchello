using System.Net;
using Merchello.Core;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A payment link opened in another browser while a payment for the quote is unclear.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuotePaymentHoldHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Hold = "/api/merchello/checkout/payment-session/hold";

    /// <summary>What the first buyer typed: street, postcode, name, phone and notes.</summary>
    private static readonly string[] Secrets =
        ["13 Secret Lane", "M1 9ZZ", "Hidden Person", "07999999999", "secret note", "key under the mat", "secret gift"];

    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task PaymentInFlight_StopsTheLinkInEveryBrowser()
    {
        var quote = await _shop.CreateQuoteAsync();
        using var browser = site.CreateStorefrontClient();
        await StartUnclearPaymentAsync(browser, quote, TimeSpan.FromMinutes(5));
        using var otherBrowser = site.CreateStorefrontClient();

        var started = await _shop.SendAsync(otherBrowser, HttpMethod.Post, $"/api/merchello/checkout/draft/{quote.Token}/start");
        var preview = await _shop.SendAsync(otherBrowser, HttpMethod.Get, $"/api/merchello/checkout/draft/{quote.Token}");
        var page = await _shop.SendAsync(otherBrowser, HttpMethod.Get, $"/checkout/draft/{quote.Token}");

        started.Status.ShouldBe(HttpStatusCode.Gone, started.Body);
        started.Json.GetProperty("error").GetString()!.ShouldContain("being processed");
        started.Json.GetProperty("errorKey").GetString().ShouldBe("checkout.paymentInFlight");
        preview.Status.ShouldBe(HttpStatusCode.Gone, preview.Body);
        page.Status.ShouldBe(HttpStatusCode.Gone);
        page.Body.ShouldContain("being processed");
        page.Body.ShouldContain("<html");
        page.Body.ShouldNotContain("<form");
    }

    /// <summary>The basket of the payment holds what the first buyer typed. Someone else who has the link sees none of it.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)] // The other browser had the quote open already, in a basket of its own
    [InlineData(false, true)] // The basket of the payment was cleaned up
    [InlineData(true, true)]
    public async Task UnconfirmedPayment_AnotherBrowserSeesNothingOfIt_AndCannotPay(bool hadItOpen, bool isBasketGone)
    {
        var quote = await _shop.CreateQuoteAsync();
        using var otherBrowser = site.CreateStorefrontClient();
        if (hadItOpen)
        {
            await _shop.OpenLinkAsync(otherBrowser, quote);
        }

        using var browser = site.CreateStorefrontClient();
        var basketId = await StartUnclearPaymentAsync(browser, quote, TimeSpan.FromMinutes(16));
        var typed = await _shop.GetBasketAsync(basketId);
        if (isBasketGone)
        {
            await _shop.QueryAsync(db => db.Baskets.Where(x => x.Id == basketId).ExecuteDeleteAsync());
        }

        var started = await _shop.SendAsync(otherBrowser, HttpMethod.Post, $"/api/merchello/checkout/draft/{quote.Token}/start");
        var page = await _shop.OpenLandingPageAsync(otherBrowser, quote);

        started.Status.ShouldBe(HttpStatusCode.Gone, started.Body);
        started.Json.GetProperty("error").GetString()!.ShouldContain("started in another browser");
        page.Status.ShouldBe(HttpStatusCode.Gone, page.Body);
        page.Body.ShouldContain("<html");
        page.Body.ShouldContain("started in another browser");
        var seen = started.Body + page.Body;
        foreach (var path in new[] { "state", "basket", "payment-session/hold", "shipping-groups", $"draft/{quote.Token}" })
        {
            seen += (await _shop.SendAsync(otherBrowser, HttpMethod.Get, $"/api/merchello/checkout/{path}")).Body;
        }

        foreach (var secret in Secrets)
        {
            seen.ShouldNotContain(secret);
        }

        seen.ShouldNotContain(basketId.ToString());
        if (hadItOpen)
        {
            seen.ShouldContain("1 High Street", Case.Sensitive, "what staff filled in");
            var refused = await TryPayAsync(otherBrowser);
            refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        }

        (await _shop.GetOrdersAsync()).Count.ShouldBe(1);
        if (!isBasketGone)
        {
            var after = await _shop.GetBasketAsync(basketId);
            (after.ShippingAddress.AddressOne, after.CustomerNote, after.DateUpdated)
                .ShouldBe((typed.ShippingAddress.AddressOne, typed.CustomerNote, typed.DateUpdated), "nobody else wrote in it");
        }
    }

    [Theory]
    [InlineData("basket", false)]
    [InlineData("basket", true)]
    [InlineData("session", false)] // The buyer started a cart of their own since
    [InlineData("session", true)]
    public async Task UnconfirmedPayment_TheBuyersOwnBrowserIsWarned_AndCanPayAgain(string knownBy, bool isBasketGone)
    {
        var quote = await _shop.CreateQuoteAsync();
        using var browser = site.CreateStorefrontClient();
        var basketId = await StartUnclearPaymentAsync(browser, quote, TimeSpan.FromMinutes(16));
        if (isBasketGone)
        {
            await _shop.QueryAsync(db => db.Baskets.Where(x => x.Id == basketId).ExecuteDeleteAsync());
        }

        if (knownBy == "session")
        {
            await _shop.OpenLinkAsync(browser, await _shop.CreateQuoteAsync());
        }

        (await _shop.OpenLinkAsync(browser, quote)).ShouldBe(basketId, "the basket that knows about the payment");

        (await _shop.GetStateAsync(browser)).GetRawText().ShouldContain(Secrets[0]);
        var refused = await TryPayAsync(browser);
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        var hold = await _shop.SendAsync(browser, HttpMethod.Get, Hold);
        hold.Json.GetProperty("canPayAnotherWay").GetBoolean().ShouldBeTrue(hold.Body);
        await _shop.PostOkAsync(browser, $"{Hold}/release", new { });
        var paid = await _shop.PayAsync(browser);
        QuoteShop.Amounts.Of(paid).ShouldBe(quote.Amounts);
        paid.ShippingAddress.AddressOne.ShouldBe(Secrets[0]);
        (await _shop.GetOrdersAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task OpenAndPayInTwoBrowsers_IsPaidOnce()
    {
        var quote = await _shop.CreateQuoteAsync();
        using var browser = site.CreateStorefrontClient();
        using var otherBrowser = site.CreateStorefrontClient();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.OpenLinkAsync(otherBrowser, quote);

        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);

        var second = await TryPayAsync(otherBrowser);
        (second.Status == HttpStatusCode.OK && second.Json.GetProperty("success").GetBoolean()).ShouldBeFalse(second.Body);
        var reopened = await _shop.SendAsync(otherBrowser, HttpMethod.Post, $"/api/merchello/checkout/draft/{quote.Token}/start");
        reopened.Status.ShouldBeOneOf(HttpStatusCode.Gone, HttpStatusCode.NotFound);
        (await _shop.GetOrdersAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task CancelledQuote_CannotBeOpenedOrPaid()
    {
        var quote = await _shop.CreateQuoteAsync();
        using var browser = site.CreateStorefrontClient();
        await _shop.OpenLinkAsync(browser, quote);
        (await _shop.UseAsync<IDraftOrderService, bool>(async drafts => (await drafts.CancelAsync(quote.Id)).Success)).ShouldBeTrue();

        (await TryPayAsync(browser)).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await _shop.SendAsync(browser, HttpMethod.Post, $"/api/merchello/checkout/draft/{quote.Token}/start")).Status.ShouldBeOneOf(HttpStatusCode.Gone, HttpStatusCode.NotFound);
    }

    /// <summary>The buyer typed an address and notes and left for a gateway, and nothing was heard of the payment since.</summary>
    /// <returns>The basket of the payment.</returns>
    private async Task<Guid> StartUnclearPaymentAsync(HttpClient browser, QuoteShop.Quote quote, TimeSpan age)
    {
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var address = _shop.CreateAddress(Secrets[0], Secrets[1]);
        (address.Name, address.Phone) = (Secrets[2], Secrets[3]);
        await _shop.DeliverToAsync(browser, address);
        await _shop.ChooseShippingAsync(browser);
        await _shop.PostOkAsync(browser, "/api/merchello/checkout/notes", new
        {
            customerNote = Secrets[4], deliveryInstructions = Secrets[5], isGift = true, giftMessage = Secrets[6]
        });
        var invoiceId = await _shop.PlaceUnpaidOrderAsync(browser, basketId);
        await _shop.QueryAsync(async db =>
        {
            var invoice = await db.Invoices.SingleAsync(x => x.Id == invoiceId);
            invoice.ExtendedData[Constants.ExtendedDataKeys.PendingPaymentInitiatedUtc] = DateTime.UtcNow.Subtract(age).ToString("O");
            db.Entry(invoice).Property(x => x.ExtendedData).IsModified = true;
            return await db.SaveChangesAsync();
        });
        return basketId;
    }

    private async Task<QuoteShop.Answer> TryPayAsync(HttpClient browser)
    {
        await _shop.ChooseShippingAsync(browser);
        return await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", QuoteShop.PurchaseOrder);
    }
}
