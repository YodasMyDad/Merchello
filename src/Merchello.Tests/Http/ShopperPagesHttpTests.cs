using System.Net;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Dtos;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.DraftOrders.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The pages that a shopper opens after an order or from an email say what is paid and what is due, and answer a link that
/// no longer works in words instead of JSON.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class ShopperPagesHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Browser = "text/html,application/xhtml+xml,*/*;q=0.8";
    private const string Json = "application/json";

    private readonly QuoteShop _shop = new(site);

    public async Task InitializeAsync()
    {
        await site.PublishHomePageAsync();
        await _shop.OpenAsync();
    }

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task GiftCardAndPurchaseOrder_ThePagesShowBothAndWhatIsDue()
    {
        using var shopper = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(shopper, quote);
        await _shop.PostOkAsync(shopper, "/api/merchello/checkout/gift-cards/apply", new { code = await _shop.CreateGiftCardAsync(50m) });
        var invoice = await _shop.PayAsync(shopper);
        var due = invoice.Total - 50m;
        var statusUrl = await _shop.UseAsync<IOrderStatusLookupService, string>(status => status.BuildOrderStatusUrlAsync(invoice));

        string[] pages = [$"/checkout/confirmation/{invoice.Id}", statusUrl];
        foreach (var url in pages)
        {
            var text = await GetTextAsync(shopper, url);
            text.ShouldContain("Gift Card (GC-", Case.Sensitive, url);
            text.ShouldContain($"-{Money(50m, invoice)} Remaining", Case.Sensitive, url);
            text.ShouldContain($"Remaining due {Money(due, invoice)}", Case.Sensitive, url);
            text.ShouldContain("Purchase order: PO-1", Case.Sensitive, url);
        }

        await _shop.UseAsync<IPaymentService, bool>(async payments => (await payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_{Guid.NewGuid():N}",
            Amount = due,
            Description = "Card"
        })).Success);

        var order = await _shop.UseAsync<IOrderConfirmationService, OrderConfirmationDto?>(orders => orders.GetOrderConfirmationAsync(invoice.Id));
        order.ShouldNotBeNull().Payments.Select(p => (p.Amount, p.IsGiftCard)).ShouldBe([(50m, true), (due, false)]);
        order.AmountDue.ShouldBe(0m);
        order.PaymentMethod.ShouldNotBeNull().Split(", ").Length.ShouldBe(2);
        foreach (var url in pages)
        {
            var text = await GetTextAsync(shopper, url);
            text.ShouldContain($"-{Money(50m, invoice)}", Case.Sensitive, url);
            text.ShouldContain($"-{Money(due, invoice)}", Case.Sensitive, url);
            text.ShouldNotContain("Remaining due", Case.Sensitive, url);
        }
    }

    /// <param name="goodwill">Given back while nothing was due, so it is not asked for again later.</param>
    [Theory]
    [InlineData(0)]
    [InlineData(60)]
    public async Task OnePaymentAndAnItemAddedLater_TheRowsAddUpToWhatIsDue(int goodwill)
    {
        using var shopper = site.CreateStorefrontClient();
        await _shop.OpenLinkAsync(shopper, await _shop.CreateQuoteAsync());
        var invoice = await _shop.PayAsync(shopper);
        var statusUrl = await _shop.UseAsync<IOrderStatusLookupService, string>(status => status.BuildOrderStatusUrlAsync(invoice));
        string[] pages = [$"/checkout/confirmation/{invoice.Id}", statusUrl];
        var payment = await _shop.UseAsync<IPaymentService, Payment?>(async payments => (await payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_{Guid.NewGuid():N}",
            Amount = invoice.Total,
            Description = "Card"
        })).ResultObject);
        if (goodwill > 0)
        {
            await RefundAsync(goodwill);
        }

        await ShouldShowAsync(isShown: false, "Remaining due");

        await _shop.QueryAsync(db => db.Invoices.Where(i => i.Id == invoice.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, invoice.Total + 20m)));
        await ShouldShowAsync(isShown: true, $"-{Money(invoice.Total, invoice)} Remaining due {Money(20m, invoice)}");

        await RefundAsync(5m);
        await ShouldShowAsync(isShown: true, $"-{Money(invoice.Total, invoice)} Refunded {Money(5m, invoice)} Remaining due {Money(25m, invoice)}");

        async Task RefundAsync(decimal amount) =>
            (await _shop.UseAsync<IPaymentService, bool>(async payments => (await payments.RecordManualRefundAsync(new RecordManualRefundParameters
            {
                PaymentId = payment.ShouldNotBeNull().Id,
                Amount = amount,
                Reason = "Refund"
            })).Success)).ShouldBeTrue();

        async Task ShouldShowAsync(bool isShown, string rows)
        {
            foreach (var url in pages)
            {
                (await GetTextAsync(shopper, url)).Contains(rows, StringComparison.Ordinal).ShouldBe(isShown, $"{url}: {rows}");
            }
        }
    }

    [Fact]
    public async Task OrderStatus_NamesTheChosenDelivery()
    {
        using var shopper = site.CreateStorefrontClient();
        await _shop.OpenLinkAsync(shopper, await _shop.CreateQuoteAsync());
        var invoice = await _shop.PayAsync(shopper);
        await _shop.QueryAsync(db => db.Orders.Where(o => o.InvoiceId == invoice.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.ShippingOptionId, _shop.ExpressId).SetProperty(o => o.ShippingServiceName, (string?)null)));
        var statusUrl = await _shop.UseAsync<IOrderStatusLookupService, string>(status => status.BuildOrderStatusUrlAsync(invoice));

        var text = await GetTextAsync(shopper, statusUrl);

        text.ShouldContain("Express");
        text.ShouldNotContain("Standard Shipping");
    }

    [Theory]
    [InlineData(null, HttpStatusCode.NotFound, "We can't open this payment link")]
    [InlineData(DraftOrderStatus.Cancelled, HttpStatusCode.Gone, "This checkout link is no longer active")]
    [InlineData(DraftOrderStatus.Expired, HttpStatusCode.Gone, "This checkout link is no longer active")]
    [InlineData(DraftOrderStatus.Completed, HttpStatusCode.Gone, "This checkout link is no longer active")]
    public async Task PaymentLinkThatNoLongerWorks_IsAPageForPeopleAndJsonForScripts(DraftOrderStatus? status, HttpStatusCode expected, string heading)
    {
        var token = "unknown";
        if (status is { } value)
        {
            var quote = await _shop.CreateQuoteAsync();
            await _shop.QueryAsync(db => db.DraftOrders.Where(d => d.Id == quote.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Status, value)));
            token = quote.Token;
        }

        await ShouldAnswerAsync(site.CreateClient(), $"/checkout/draft/{token}", expected, heading);
    }

    [Fact]
    public async Task PaymentLinkOpenedTooOften_IsAPage()
    {
        using var client = site.CreateClient();
        HttpResponseMessage answer;
        var count = 0;
        do
        {
            answer = await GetAsync(client, "/checkout/draft/unknown", Browser);
        }
        while (answer.StatusCode == HttpStatusCode.NotFound && ++count < 50);

        answer.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        ReadText(await answer.Content.ReadAsStringAsync()).ShouldContain("Too many attempts");
    }

    [Fact]
    public async Task Download_SignedOut_OffersToSignIn()
    {
        var page = await ShouldAnswerAsync(
            site.CreateClient(), "/api/merchello/downloads/unknown", HttpStatusCode.Unauthorized, "Sign in to download your file");

        page.ShouldContain("href=\"/account?tab=downloads\"");
    }

    [Fact]
    public async Task Download_UnknownOrOfSomebodyElse_SaysTheSame()
    {
        using var browser = site.CreateStorefrontClient();
        await _shop.SignInAsync(browser, await _shop.CreateMemberAsync());

        var page = await ShouldAnswerAsync(browser, "/api/merchello/downloads/unknown", HttpStatusCode.NotFound, "This download isn't available");

        page.ShouldNotContain("tab=downloads");
    }

    /// <summary>A reload asks for the address in the address bar, so the token must stay in it.</summary>
    [Fact]
    public async Task ReviewPage_KeepsItsAddress()
    {
        using var response = await GetAsync(site.CreateClient(), "/reviews/submit/unknown", Browser);

        response.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        var page = await response.Content.ReadAsStringAsync();
        page.ShouldContain("</html>");
        page.ShouldNotContain("replaceState");
    }

    private static async Task<string> ShouldAnswerAsync(HttpClient client, string url, HttpStatusCode expected, string heading)
    {
        using var json = await GetAsync(client, url, Json);
        json.StatusCode.ShouldBe(expected);
        json.Content.Headers.ContentType.ShouldNotBeNull().MediaType.ShouldBe(Json);
        (await json.Content.ReadAsStringAsync()).ShouldContain("\"error\"");

        using var html = await GetAsync(client, url, Browser);
        var page = await html.Content.ReadAsStringAsync();
        html.StatusCode.ShouldBe(expected);
        html.Content.Headers.ContentType.ShouldNotBeNull().MediaType.ShouldBe("text/html", page);
        html.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        html.Headers.CacheControl.ShouldNotBeNull().NoStore.ShouldBeTrue();
        ReadText(page).ShouldContain(heading);
        page.ShouldContain("</html>");
        return page;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string url, string accept)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Accept", accept);
        return await client.SendAsync(request);
    }

    private static async Task<string> GetTextAsync(HttpClient client, string url)
    {
        using var response = await GetAsync(client, url, Browser);
        var page = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{url}: {page[..Math.Min(500, page.Length)]}");
        return ReadText(page);
    }

    /// <summary>What a person reads: no tags, one space between words.</summary>
    private static string ReadText(string page) =>
        Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(page, "<(script|style)[^>]*>.*?</\\1>|<[^>]+>", " ", RegexOptions.Singleline)), "\\s+", " ");

    /// <summary>In the currency of the order: other tests change that of the store.</summary>
    private string Money(decimal amount, Invoice invoice) =>
        site.Services.GetRequiredService<ICurrencyService>().FormatAmount(amount, invoice.CurrencyCode);
}
