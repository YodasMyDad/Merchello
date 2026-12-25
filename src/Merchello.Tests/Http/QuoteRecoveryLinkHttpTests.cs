using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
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

    public Task InitializeAsync()
    {
        // All tests come from the same address.
        site.Services.GetRequiredService<IRateLimiter>().Reset("cart-recovery:unknown");
        return _shop.OpenAsync();
    }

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

    /// <summary>
    /// The quote opens on its own. The cart that this browser is paying keeps its items, and comes back after the quote.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RecoveryLink_WhileOwnCartIsBeingPaid_LeavesThatCartAlone(bool draftHasCustomer)
    {
        var quote = await _shop.CreateQuoteAsync(draftHasCustomer ? (await _shop.CreateMemberAsync()).CustomerId : null);
        var token = await AbandonAsync(quote);
        using var browser = site.CreateStorefrontClient();
        var ownCartId = await FillCartAsync(browser);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress());
        await _shop.ChooseShippingAsync(browser);
        await _shop.PlaceUnpaidOrderAsync(browser, ownCartId);

        var quoteBasketId = await _shop.RecoverAsync(browser, token);
        await _shop.RecoverAsync(browser, token);

        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(quoteBasketId)).ShouldBe(quote.Amounts);
        (await _shop.GetBasketAsync(ownCartId)).LineItems.Single().ProductId.ShouldBe(_shop.Warranty.Id);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress());
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
        (await GetCartIdAsync(browser)).ShouldBe(ownCartId);
    }

    /// <summary>A customer with a quote and a cart uses the link of the cart: neither gets anything of the other.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task RecoveryLinkOfACart_InABrowserWithAQuote_KeepsTheQuote(int presses)
    {
        var member = await _shop.CreateMemberAsync();
        var quote = await _shop.CreateQuoteAsync(member.CustomerId);
        using var browser = site.CreateStorefrontClient();
        await _shop.SignInAsync(browser, member);
        var cartId = await FillCartAsync(browser);
        var token = await _shop.AbandonAsync(cartId);
        var quoteBasketId = await _shop.OpenLinkAsync(browser, quote);

        for (var press = 0; press < presses; press++)
        {
            (await _shop.RecoverAsync(browser, token)).ShouldBe(cartId);
        }

        (await GetCartIdAsync(browser)).ShouldBe(cartId);
        (await _shop.GetBasketAsync(cartId)).LineItems.Single().ProductId.ShouldBe(_shop.Warranty.Id);
        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(quoteBasketId)).ShouldBe(quote.Amounts);
    }

    /// <summary>A guest's own cart waits behind a quote while they use the link of another cart, and may open the quote again.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryLinkOfACart_WhileAQuoteIsOpen_KeepsTheGuestsOwnCart(bool opensQuoteAgain)
    {
        using var elsewhere = site.CreateStorefrontClient();
        await _shop.PostOkAsync(elsewhere, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });
        var token = await _shop.AbandonAsync(await GetCartIdAsync(elsewhere));
        var quote = await _shop.CreateQuoteAsync();
        using var browser = site.CreateStorefrontClient();
        await _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Warranty.Id, quantity = 3 });
        await _shop.OpenLinkAsync(browser, quote);

        await _shop.RecoverAsync(browser, token);
        if (opensQuoteAgain)
        {
            await _shop.OpenLinkAsync(browser, quote);
            await _shop.PayAsync(browser);
        }

        var lines = (await _shop.GetBasketAsync(await GetCartIdAsync(browser))).LineItems;
        lines.Where(x => x.ProductId == _shop.Machine.Id).Sum(x => x.Quantity).ShouldBe(1);
        lines.Where(x => x.ProductId == _shop.Warranty.Id).Sum(x => x.Quantity).ShouldBeGreaterThanOrEqualTo(3, "the guest's own cart is lost");
    }

    /// <summary>The next person on this device does not get the cart of the one who signed out.</summary>
    [Theory]
    [InlineData("/api/merchello/account/sign-out")]
    [InlineData("/api/merchello/checkout/sign-out")]
    public async Task SigningOut_ForgetsTheCartBehindTheQuote(string signOutUrl)
    {
        var quote = await _shop.CreateQuoteAsync();
        using var browser = site.CreateStorefrontClient();
        await FillCartAsync(browser);
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.SignInAsync(browser, await _shop.CreateMemberAsync());

        using var signOut = new HttpRequestMessage(HttpMethod.Post, signOutUrl);
        signOut.Headers.Add("X-Requested-With", "XMLHttpRequest");
        using var signedOut = await browser.SendAsync(signOut);

        signedOut.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("isEmpty").GetBoolean().ShouldBeTrue();
    }

    private async Task<Guid> FillCartAsync(HttpClient browser)
    {
        await _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Warranty.Id, quantity = 1 });
        return await GetCartIdAsync(browser);
    }

    private static async Task<Guid> GetCartIdAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("id").GetGuid();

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
