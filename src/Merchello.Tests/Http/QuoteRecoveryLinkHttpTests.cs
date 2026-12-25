using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The "you left something behind" email of a quote: its link opens the quote, never an ordinary basket at quoted prices.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteRecoveryLinkHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(true)] // The link then makes a copy of the basket, without the customer's address
    [InlineData(false)]
    public async Task RecoveryLink_InAnotherBrowser_OpensTheQuote(bool draftHasCustomer)
    {
        var quote = await _shop.CreateQuoteAsync(draftHasCustomer ? (await _shop.CreateMemberAsync()).CustomerId : null);
        var token = await AbandonAsync(quote);
        using var browser = site.CreateStorefrontClient();
        await _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Warranty.Id, quantity = 1 });

        var basketId = await _shop.RecoverAsync(browser, token);

        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
        (await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 }))
            .Status.ShouldBe(HttpStatusCode.BadRequest);
        var address = _shop.CreateAddress();
        await _shop.PostOkAsync(browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", postalCode = address.PostalCode });
        await _shop.PostOkAsync(browser, "/api/merchello/checkout/addresses", new
        {
            email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true
        });
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);

        var ownCart = await _shop.SendAsync(browser, HttpMethod.Get, "/api/merchello/checkout/basket");
        ownCart.Json.GetProperty("lineItems").GetArrayLength().ShouldBe(1, ownCart.Body);
    }

    [Theory]
    [InlineData("cancelled", true)]
    [InlineData("cancelled", false)]
    [InlineData("expired", true)]
    [InlineData("expired", false)]
    [InlineData("paid", true)]
    [InlineData("paid", false)]
    public async Task QuoteThatEnds_AfterItsRecoveryLinkWasOpened_CannotBePaid(string ending, bool draftHasCustomer)
    {
        var quote = await _shop.CreateQuoteAsync(draftHasCustomer ? (await _shop.CreateMemberAsync()).CustomerId : null);
        var token = await AbandonAsync(quote);
        using var browser = site.CreateStorefrontClient();
        await _shop.RecoverAsync(browser, token);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress());
        await _shop.ChooseShippingAsync(browser);

        await EndAsync(quote, ending);

        var paid = await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", QuoteShop.PurchaseOrder);
        paid.Status.ShouldBe(HttpStatusCode.BadRequest, paid.Body);
        (await _shop.GetOrdersAsync()).Count.ShouldBe(ending == "paid" ? 1 : 0);
    }

    [Theory]
    [InlineData("cancelled", "This quote is no longer available")]
    [InlineData("expired", "This quote has expired")]
    [InlineData("paid", "This checkout has already been completed")]
    [InlineData("deleted", "This quote is no longer available")]
    public async Task RecoveryLink_OfAQuoteThatEnded_SaysSoWhenItIsOpened(string ending, string message)
    {
        var quote = await _shop.CreateQuoteAsync();
        var token = await AbandonAsync(quote);
        await EndAsync(quote, ending);
        using var browser = site.CreateStorefrontClient();

        var validated = await _shop.SendAsync(browser, HttpMethod.Get, $"/api/merchello/checkout/recover/{token}/validate");
        var recovered = await _shop.SendAsync(browser, HttpMethod.Get, $"/api/merchello/checkout/recover/{token}");

        validated.Json.GetProperty("valid").GetBoolean().ShouldBeFalse(validated.Body);
        validated.Json.GetProperty("message").GetString().ShouldNotBeNull().ShouldContain(message);
        recovered.Status.ShouldBe(HttpStatusCode.NotFound, recovered.Body);
        recovered.Json.GetProperty("message").GetString().ShouldNotBeNull().ShouldContain(message);
        (await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("lineItems").GetArrayLength()
            .ShouldBe(0, "nothing of the quote is in this browser");
    }

    private async Task<string> AbandonAsync(QuoteShop.Quote quote)
    {
        using var browser = site.CreateStorefrontClient();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        return await _shop.AbandonAsync(basketId);
    }

    private async Task EndAsync(QuoteShop.Quote quote, string ending)
    {
        if (ending == "cancelled")
        {
            (await _shop.UseAsync<IDraftOrderService, bool>(async drafts => (await drafts.CancelAsync(quote.Id)).Success)).ShouldBeTrue();
            return;
        }

        if (ending == "deleted")
        {
            await _shop.QueryAsync(db => db.DraftOrders.Where(x => x.Id == quote.Id).ExecuteDeleteAsync());
            return;
        }

        if (ending == "paid")
        {
            using var browser = site.CreateStorefrontClient();
            await _shop.OpenLinkAsync(browser, quote);
            await _shop.PayAsync(browser);
            return;
        }

        await _shop.QueryAsync(async db =>
        {
            var draft = await db.DraftOrders.SingleAsync(x => x.Id == quote.Id);
            draft.PaymentLinkExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1);
            return await db.SaveChangesAsync();
        });
        await _shop.UseAsync<IDraftOrderService, int>(drafts => drafts.ProcessExpirationsAsync());
    }
}
