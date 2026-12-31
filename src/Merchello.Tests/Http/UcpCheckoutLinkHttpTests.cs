using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Dtos;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication;
using Merchello.Core.Protocols.Interfaces;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Protocols.UCP.Dtos;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Strings;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A buyer finishes the checkout of an agent on the shop's own page. Through the real pipeline: the link opens this
/// one checkout, filled in, and only while the agent can still leave it to the buyer.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class UcpCheckoutLinkHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Provider = Constants.PaymentProviders.Aliases.Manual;
    private const string Method = Constants.PaymentProviders.Aliases.PurchaseOrder;
    private const decimal Fee = 2.5m;
    private const string Password = "Test-Passw0rd!";
    private const string BasketUrl = "/api/merchello/checkout/basket";
    private const string StartUrl = "/api/merchello/checkout/payment-session/start";

    private static readonly AgentIdentity Agent = new()
    {
        AgentId = "https://agent.example.com/profile",
        ProfileUri = "https://agent.example.com/profile",
        Protocol = ProtocolAliases.Ucp,
        ProtocolVersion = ProtocolVersions.CurrentUcpVersion,
        Capabilities = [UcpCapabilityNames.Checkout, UcpExtensionNames.Fulfillment]
    };

    private static readonly string[] RateLimits =
    [
        "ucp-checkout-link", "checkout-pay:process-direct", "checkout-pay:free-order", "checkout-pay:complete-free-order", "checkout-pay:payment-start",
        "checkout-sign-in-ip", "checkout-capture", "giftcard", "basket-create", "storefront-basket-create-ip", "checkout-flow:initialize",
        "checkout-flow:addresses", "checkout-flow:shipping"
    ];

    private Guid? _addedSettingId;

    /// <summary>The site has one real payment method that an agent can use: a purchase order, with a fee.</summary>
    public async Task InitializeAsync()
    {
        await using var services = site.Services.CreateAsyncScope();
        // Every test here comes from the same address.
        var limiter = services.ServiceProvider.GetRequiredService<IRateLimiter>();
        foreach (var key in RateLimits)
        {
            limiter.Reset($"{key}:unknown");
        }

        var manager = services.ServiceProvider.GetRequiredService<IPaymentProviderManager>();
        var setting = (await manager.GetProviderSettingsAsync()).FirstOrDefault(s => s.ProviderAlias == Provider);
        if (setting == null)
        {
            var saved = await manager.SaveProviderSettingAsync(new PaymentProviderSetting { ProviderAlias = Provider, DisplayName = "Manual", IsEnabled = true });
            saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
            setting = saved.ResultObject!;
            _addedSettingId = setting.Id;
        }

        await SetFeeAsync(manager, setting.Id, PaymentFeeType.FixedAmount, Fee);
        await PublishAPageAsync(services.ServiceProvider);
    }

    /// <summary>Umbraco answers no address of a site that has no content at all, so not the checkout page either.</summary>
    private static async Task PublishAPageAsync(IServiceProvider services)
    {
        const string alias = "ucpTestHome";
        var types = services.GetRequiredService<IContentTypeService>();
        if (types.Get(alias) != null)
        {
            return;
        }

        var type = new ContentType(services.GetRequiredService<IShortStringHelper>(), Umbraco.Cms.Core.Constants.System.Root)
        {
            Alias = alias, Name = "Home", AllowedAsRoot = true
        };
        (await types.CreateAsync(type, Umbraco.Cms.Core.Constants.Security.SuperUserKey)).Success.ShouldBeTrue();
        var pages = services.GetRequiredService<IContentService>();
        var home = pages.Create("Home", Umbraco.Cms.Core.Constants.System.Root, alias);
        pages.Save(home);
        pages.Publish(home, ["*"]).Success.ShouldBeTrue();
    }

    public async Task DisposeAsync()
    {
        await using var services = site.Services.CreateAsyncScope();
        var manager = services.ServiceProvider.GetRequiredService<IPaymentProviderManager>();
        if (_addedSettingId is { } id)
        {
            await manager.DeleteProviderSettingAsync(id);
            return;
        }

        var setting = (await manager.GetProviderSettingsAsync()).First(s => s.ProviderAlias == Provider);
        await SetFeeAsync(manager, setting.Id, PaymentFeeType.None, null);
    }

    [Fact]
    public async Task Link_OpensTheCheckoutOfTheAgent()
    {
        var (session, product) = await CreateSessionAsync();
        using var buyer = site.CreateStorefrontClient();

        using var opened = await buyer.GetAsync(LinkOf(session));

        opened.StatusCode.ShouldBe(HttpStatusCode.Redirect, await opened.Content.ReadAsStringAsync());
        opened.Headers.Location!.ToString().ShouldBe("/checkout/information");
        opened.Headers.CacheControl!.NoStore.ShouldBeTrue();
        var basket = await buyer.GetFromJsonAsync<JsonElement>(BasketUrl);
        basket.GetProperty("id").GetString().ShouldBe(session["id"]!.GetValue<string>());
        QuantityOf(basket, product).ShouldBe(1);
        basket.GetProperty("shippingAddress").GetProperty("addressOne").GetString().ShouldBe("1 Test Street");
        basket.GetProperty("billingAddress").GetProperty("email").GetString().ShouldBe("jane@example.com");
        basket.GetProperty("total").GetDecimal().ShouldBe(Amount(session, "total") / 100m);
        (await buyer.GetAsync("/api/merchello/checkout/state?countryCode=GB")).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Someone without the link sees nothing of it.
        using var stranger = site.CreateStorefrontClient();
        await ShouldHaveNoBasketAsync(stranger);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkThatIsOpenedAgain_OpensTheSameBasket(bool isSignedIn)
    {
        var (session, product) = await CreateSessionAsync();
        var email = isSignedIn ? await CreateMemberAsync() : null;
        using var laptop = await CreateBuyerAsync(email);
        using var phone = await CreateBuyerAsync(email);

        foreach (var browser in new[] { laptop, laptop, phone, laptop, phone })
        {
            await OpenAsync(browser, session);

            var basket = await browser.GetFromJsonAsync<JsonElement>(BasketUrl);
            basket.GetProperty("id").GetString().ShouldBe(session["id"]!.GetValue<string>());
            QuantityOf(basket, product).ShouldBe(1);
            basket.GetProperty("lineItems").EnumerateArray().Count(l => l.GetProperty("productId").ValueKind == JsonValueKind.String).ShouldBe(1);
            basket.GetProperty("shippingAddress").GetProperty("addressOne").GetString().ShouldBe("1 Test Street");
        }

        var ofAgent = await ReadSessionAsync(session);
        ofAgent["line_items"]!.AsArray().ShouldHaveSingleItem()!["quantity"]!.GetValue<int>().ShouldBe(1);
        Amount(ofAgent, "total").ShouldBe(Amount(session, "total"));
    }

    [Fact]
    public async Task LinkThatARobotOpens_ChangesNothingForTheAgent()
    {
        var (session, _) = await CreateSessionAsync();
        using var preview = site.CreateClient();
        using var crawler = site.CreateClient();

        await OpenAsync(preview, session);
        await OpenAsync(crawler, session);

        var after = await ReadSessionAsync(session);
        after["totals"]!.ToJsonString().ShouldBe(session["totals"]!.ToJsonString());
        after["status"]!.GetValue<string>().ShouldBe(session["status"]!.GetValue<string>());
        after["fulfillment"]!.ToJsonString().ShouldBe(session["fulfillment"]!.ToJsonString());
        (after["payment"]?.ToJsonString()).ShouldBe(session["payment"]?.ToJsonString());
        (await CompleteAsync(session)).Success.ShouldBeTrue("the agent pays the total that it showed");
    }

    /// <summary>
    /// The signed-in case is a control: a member's basket is found again through the account, whatever the cookie says.
    /// What the link changes for a member is proven by <see cref="OwnBasketOfAMember_IsNotMixedWithTheCheckoutThatTheyStartedToPay"/>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnBasketOfTheVisitor_ComesBackWhenTheOrderOfTheAgentIsPaid(bool isSignedIn)
    {
        var (session, product) = await CreateSessionAsync();
        var own = await SeedProductAsync();
        using var visitor = await CreateBuyerAsync(isSignedIn ? await CreateMemberAsync() : null);
        await PostAsync(visitor, "/api/merchello/storefront/basket/add", new { productId = own.Id, quantity = 2 });

        await OpenAsync(visitor, session);
        await OpenAsync(visitor, session);
        var open = await visitor.GetFromJsonAsync<JsonElement>(BasketUrl);
        QuantityOf(open, product).ShouldBe(1);
        QuantityOf(open, own).ShouldBe(0);
        await PayOnThePageAsync(visitor);

        var left = await visitor.GetFromJsonAsync<JsonElement>(BasketUrl);
        QuantityOf(left, own).ShouldBe(2);
        QuantityOf(left, product).ShouldBe(0);
    }

    /// <summary>
    /// A member's own basket is found by their account, so the case above says nothing about them. Here the checkout of the
    /// agent is also linked to their account.
    /// </summary>
    [Fact]
    public async Task OwnBasketOfAMember_IsNotMixedWithTheCheckoutThatTheyStartedToPay()
    {
        var (session, product) = await CreateSessionAsync();
        var own = await SeedProductAsync();
        var email = await CreateMemberAsync();
        using var laptop = await CreateBuyerAsync(email);
        await PostAsync(laptop, "/api/merchello/storefront/basket/add", new { productId = own.Id, quantity = 2 });
        var ownId = (await laptop.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("id").GetString();
        await OpenAsync(laptop, session);
        await PostAsync(laptop, StartUrl, new { });
        (await ReadBasketAsync(IdOf(session))).CustomerId.ShouldNotBeNull();

        using var phone = await CreateBuyerAsync(email);
        await PostAsync(phone, "/api/merchello/storefront/basket/add", new { productId = own.Id, quantity = 1 });
        var onThePhone = await phone.GetFromJsonAsync<JsonElement>(BasketUrl);

        onThePhone.GetProperty("id").GetString().ShouldBe(ownId);
        QuantityOf(onThePhone, own).ShouldBe(3);
        QuantityOf(onThePhone, product).ShouldBe(0);
        await PayOnThePageAsync(laptop);
        (await ReadInvoiceAsync(IdOf(session))).SubTotal.ShouldBe(25m, "only the product of the agent");
        var left = await laptop.GetFromJsonAsync<JsonElement>(BasketUrl);
        left.GetProperty("id").GetString().ShouldBe(ownId);
        QuantityOf(left, own).ShouldBe(3);
    }

    /// <summary>
    /// Everything that a visitor can do without starting to pay: open the link, load the page and the payment form, and choose
    /// another country or currency for the shop. The rows of the agent's checkout stay as they are, to the last stamp.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LookingAtTheCheckout_WritesNothing(bool isSignedIn)
    {
        await SetExchangeRateAsync("SEK", 9.5m);
        var (session, _) = await CreateSessionAsync(taxRate: 20m);
        var before = await SnapshotAsync(session);
        using var visitor = await CreateBuyerAsync(isSignedIn ? await CreateMemberAsync() : null);

        await OpenAsync(visitor, session);
        foreach (var url in new[]
                 {
                     "/checkout/information", BasketUrl, "/api/merchello/checkout/state?countryCode=US", "/api/merchello/checkout/state",
                     "/api/merchello/checkout/express-config", "/api/merchello/checkout/payment-options",
                     "/api/merchello/checkout/payment-methods", "/api/merchello/storefront/basket", "/checkout/information"
                 })
        {
            using var read = await visitor.GetAsync(url);
            read.StatusCode.ShouldBe(HttpStatusCode.OK, $"{url}: {await read.Content.ReadAsStringAsync()}");
        }

        using (var currency = await visitor.PostAsJsonAsync("/api/merchello/storefront/currency", new { currencyCode = "SEK" }))
        {
            currency.StatusCode.ShouldBe(HttpStatusCode.OK, await currency.Content.ReadAsStringAsync());
        }

        using (var country = await visitor.PostAsJsonAsync("/api/merchello/storefront/shipping/country", new { countryCode = "GB" }))
        {
            country.StatusCode.ShouldBe(HttpStatusCode.OK, await country.Content.ReadAsStringAsync());
        }

        using (var form = await visitor.PostAsJsonAsync("/api/merchello/checkout/pay",
                   new { providerAlias = Provider, methodAlias = Method, returnUrl = "/checkout/return", cancelUrl = "/checkout/cancel" }))
        {
            form.StatusCode.ShouldBe(HttpStatusCode.OK, await form.Content.ReadAsStringAsync());
        }

        await OpenAsync(visitor, session);

        (await SnapshotAsync(session)).ShouldBe(before);
    }

    /// <summary>Somebody sent the link to a colleague with an account. The colleague looks, and the agent pays.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberWhoOnlyLooks_DoesNotGetTheOrderThatTheAgentPays(bool isTaxExempt)
    {
        var (session, _) = await CreateSessionAsync(taxRate: 20m);
        var email = await CreateMemberAsync();
        using var colleague = await CreateBuyerAsync(email);
        if (isTaxExempt)
        {
            await SetTaxExemptAsync(email);
        }

        await OpenAsync(colleague, session);
        (await colleague.GetAsync("/checkout/information")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await colleague.GetFromJsonAsync<JsonElement>(BasketUrl);

        await ShouldBePaidByTheAgentForJaneAsync(session, email);
    }

    [Theory]
    [InlineData(true)] // As the checkout page does it
    [InlineData(false)] // A client that pays right away
    public async Task MemberWhoPays_SeesTheTotalThatIsTheirsBeforeTheCharge(bool isStartedFirst)
    {
        var (session, _) = await CreateSessionAsync(taxRate: 20m);
        var email = await CreateMemberAsync();
        using var member = await CreateBuyerAsync(email);
        await SetTaxExemptAsync(email);
        await OpenAsync(member, session);
        (await member.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("total").GetDecimal().ShouldBe(Amount(session, "total") / 100m);

        if (isStartedFirst)
        {
            var started = await PostAsync(member, StartUrl, new { });
            started.GetProperty("isTotalChanged").GetBoolean().ShouldBeTrue();
            (await PostAsync(member, StartUrl, new { })).GetProperty("isTotalChanged").GetBoolean().ShouldBeFalse("they have seen it now");
        }
        else
        {
            using var refused = await PostPurchaseOrderAsync(member);
            refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            var answer = await refused.Content.ReadFromJsonAsync<JsonElement>();
            answer.GetProperty("isTotalChanged").GetBoolean().ShouldBeTrue();
            answer.GetProperty("errorMessage").GetString().ShouldNotBeNullOrWhiteSpace();
        }

        (await CountInvoicesAsync(IdOf(session))).ShouldBe(0, "nothing is ordered before they have seen it");
        var ofAgent = JsonSerializer.SerializeToNode((await CompleteAsync(session)).Data)!;
        ofAgent["status"]!.GetValue<string>().ShouldBe("requires_escalation");
        var shown = (await member.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("total").GetDecimal();
        shown.ShouldBeLessThan(Amount(session, "total") / 100m, "this member pays no tax");

        await PayOnThePageAsync(member);

        var invoice = await ReadInvoiceAsync(IdOf(session));
        invoice.Tax.ShouldBe(0m);
        invoice.Total.ShouldBe(shown);
        (await ReadEmailAsync(invoice.CustomerId)).ShouldBe(email);
    }

    /// <summary>Another website lets the browser of a member post a payment.</summary>
    [Theory]
    [InlineData("/api/merchello/checkout/complete-free-order")]
    [InlineData(StartUrl)]
    public async Task RequestOfAnotherWebsite_DoesNotStartThePayment(string url)
    {
        var (session, _) = await CreateSessionAsync();
        using var member = await CreateBuyerAsync(await CreateMemberAsync());
        await OpenAsync(member, session);
        var before = await SnapshotAsync(session);
        member.DefaultRequestHeaders.Remove("X-Requested-With");
        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.Add("Origin", "https://other.example");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");

        using var response = await member.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await SnapshotAsync(session)).ShouldBe(before);
    }

    [Fact]
    public async Task RequestOverTheLimit_DoesNotStartThePayment()
    {
        var (session, _) = await CreateSessionAsync();
        using var member = await CreateBuyerAsync(await CreateMemberAsync());
        // Every browser has its own address and limit. Used up before the checkout is opened, so nothing is paid yet.
        for (var request = 0; request < 30; request++)
        {
            using var _ = await PostPurchaseOrderAsync(member);
        }

        await OpenAsync(member, session);
        var before = await SnapshotAsync(session);

        using var response = await PostPurchaseOrderAsync(member);

        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        (await SnapshotAsync(session)).ShouldBe(before);
    }

    [Fact]
    public async Task AddressOfTheLink_IsNotKeptAsTheLandingPageOfTheOrder()
    {
        var (session, _) = await CreateSessionAsync();
        using var member = await CreateBuyerAsync(await CreateMemberAsync());
        await OpenAsync(member, session);
        await PostAsync(member, StartUrl, new { });
        await PayOnThePageAsync(member);

        (await ReadInvoiceAsync(IdOf(session))).LandingPage.ShouldNotBe(LinkOf(session));
        (await QueryAsync(db => db.Invoices.CountAsync(i => i.LandingPage!.Contains(UcpCheckoutLink.Path)))).ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MemberWhoStartsToPayAndGivesUp_LeavesNothingBehind(bool isTaxExempt)
    {
        var (session, _) = await CreateSessionAsync(taxRate: 20m);
        var email = await CreateMemberAsync();
        using var member = await CreateBuyerAsync(email);
        if (isTaxExempt)
        {
            await SetTaxExemptAsync(email);
        }

        await OpenAsync(member, session);
        await PostAsync(member, StartUrl, new { });
        await PostAsync(member, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true, email });
        using (var captured = await member.PostAsJsonAsync("/api/merchello/checkout/capture-email", new { email }))
        {
            captured.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        (await ReadBasketAsync(IdOf(session))).CustomerId.ShouldNotBeNull();
        var earlier = DateTimeOffset.UtcNow.AddMinutes(-16);
        var id = IdOf(session);
        await ChangeAsync(db => db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.UpdatedAtUtc, earlier)));

        await ShouldBePaidByTheAgentForJaneAsync(session, email);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CurrencyAndCountryOfTheVisitor_ComeBackOutsideTheCheckout(bool hasChosen)
    {
        await SetExchangeRateAsync("SEK", 9.5m);
        await SetExchangeRateAsync("GBP", 0.8m);
        var (session, _) = await CreateSessionAsync("SEK");
        using var visitor = site.CreateStorefrontClient();
        if (hasChosen)
        {
            using var chosen = await visitor.PostAsJsonAsync("/api/merchello/storefront/currency", new { currencyCode = "GBP" });
            chosen.StatusCode.ShouldBe(HttpStatusCode.OK, await chosen.Content.ReadAsStringAsync());
        }

        var ownCurrency = await ReadAsync(visitor, "/api/merchello/storefront/currency");
        var ownCountry = await ReadAsync(visitor, "/api/merchello/storefront/shipping/country");
        await OpenAsync(visitor, session);

        for (var turn = 0; turn < 2; turn++)
        {
            (await visitor.GetAsync("/checkout/information")).StatusCode.ShouldBe(HttpStatusCode.OK);
            var basket = await visitor.GetFromJsonAsync<JsonElement>(BasketUrl);
            basket.GetProperty("displayCurrencyCode").GetString().ShouldBe("SEK");
            basket.GetProperty("displayTotal").GetDecimal().ShouldBe(Amount(session, "total") / 100m);

            (await ReadAsync(visitor, "/api/merchello/storefront/currency")).ShouldBe(ownCurrency);
            (await ReadAsync(visitor, "/api/merchello/storefront/shipping/country")).ShouldBe(ownCountry);
        }

        await PayOnThePageAsync(visitor);
        (await ReadInvoiceAsync(IdOf(session))).CurrencyCode.ShouldBe("SEK");
        (await ReadAsync(visitor, "/api/merchello/storefront/currency")).ShouldBe(ownCurrency);
        (await ReadAsync(visitor, "/api/merchello/storefront/shipping/country")).ShouldBe(ownCountry);
    }

    [Theory]
    [InlineData("canceled")]
    [InlineData("expired")]
    public async Task CheckoutThatHasEnded_IsNoLongerShown(string end)
    {
        var (session, product) = await CreateSessionAsync();
        var own = await SeedProductAsync();
        using var visitor = site.CreateStorefrontClient();
        await PostAsync(visitor, "/api/merchello/storefront/basket/add", new { productId = own.Id, quantity = 2 });
        await OpenAsync(visitor, session);
        QuantityOf(await visitor.GetFromJsonAsync<JsonElement>(BasketUrl), product).ShouldBe(1);

        var id = IdOf(session);
        var past = DateTimeOffset.UtcNow.AddMinutes(-1);
        await ChangeAsync(db => end == "expired"
            ? db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAtUtc, past))
            : db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, ProtocolSessionStatuses.Canceled)));

        var left = await visitor.GetFromJsonAsync<JsonElement>(BasketUrl);
        QuantityOf(left, product).ShouldBe(0);
        QuantityOf(left, own).ShouldBe(2, "their own cart is back");
        using var again = await visitor.GetAsync(LinkOf(session));
        again.StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task PagesWithTheDetailsOfTheBuyer_AreNotKeptOrPassedOn()
    {
        var (session, _) = await CreateSessionAsync();
        using var visitor = site.CreateStorefrontClient();
        using var link = await visitor.GetAsync(LinkOf(session));
        using var page = await visitor.GetAsync("/checkout/information");
        using var basket = await visitor.GetAsync(BasketUrl);

        link.Headers.GetValues("Referrer-Policy").ShouldBe(["no-referrer"]);
        link.Headers.Location!.ToString().ShouldNotContain("ucp", Case.Insensitive, "the address of the page does not give the link away");
        foreach (var response in new[] { link, page, basket })
        {
            response.Headers.CacheControl!.NoStore.ShouldBeTrue(response.RequestMessage!.RequestUri!.AbsolutePath);
            response.Headers.GetValues("X-Robots-Tag").ShouldBe(["noindex, nofollow"]);
        }

        (await page.Content.ReadAsStringAsync()).ShouldNotContain(LinkOf(session));
    }

    /// <summary>The process stopped before the agent's payment reached the gateway.</summary>
    [Theory]
    [InlineData(5, HttpStatusCode.Gone)]
    [InlineData(16, HttpStatusCode.Redirect)]
    public async Task LinkOfAPaymentThatNeverStarted_WorksAgainAfterAWhile(int minutes, HttpStatusCode expected)
    {
        var (session, _) = await CreateSessionAsync();
        var id = IdOf(session);
        var claimedAt = DateTimeOffset.UtcNow.AddMinutes(-minutes);
        await ChangeAsync(db => db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, ProtocolSessionStatuses.CompleteInProgress).SetProperty(x => x.UpdatedAtUtc, claimedAt)));
        using var buyer = site.CreateStorefrontClient();

        using var opened = await buyer.GetAsync(LinkOf(session));

        opened.StatusCode.ShouldBe(expected);
        if (expected == HttpStatusCode.Redirect)
        {
            await PayOnThePageAsync(buyer);
            (await ReadSessionAsync(session))["status"]!.GetValue<string>().ShouldBe("completed");
        }
    }

    /// <summary>The buyer of an agent pays the whole checkout on the page with a gift card.</summary>
    [Fact]
    public async Task GiftCardThatPaysTheCheckout_CompletesItForTheAgent()
    {
        var (session, _) = await CreateSessionAsync();
        using var buyer = site.CreateStorefrontClient();
        await OpenAsync(buyer, session);
        await FillInAsync(buyer);
        using var admin = await site.CreateAdministratorClientAsync();
        using var issued = await admin.PostAsJsonAsync("/umbraco/api/v1/gift-cards", new { initialBalance = 500, currencyCode = "USD", isReloadable = true });
        var code = (await issued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
        using var applied = await buyer.PostAsJsonAsync("/api/merchello/checkout/gift-cards/apply", new { code });
        applied.StatusCode.ShouldBe(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());
        await PostAsync(buyer, "/api/merchello/checkout/complete-free-order", new { acceptedTerms = true });

        (await ReadSessionAsync(session))["status"]!.GetValue<string>().ShouldBe("completed");
        (await CompleteAsync(session)).StatusCode.ShouldBe(409);
        (await CountInvoicesAsync(IdOf(session))).ShouldBe(1);
    }

    [Fact]
    public async Task OrderThatTheBuyerPlacesOnThePage_IsKnownToTheAgent()
    {
        var (session, _) = await CreateSessionAsync();
        using var buyer = site.CreateStorefrontClient();
        await OpenAsync(buyer, session);
        await PayOnThePageAsync(buyer);

        var read = await ReadSessionAsync(session);

        var invoice = await ReadInvoiceAsync(IdOf(session));
        read["status"]!.GetValue<string>().ShouldBe("completed");
        read["order"]!["id"]!.GetValue<string>().ShouldBe(invoice.Id.ToString());
        Amount(read, "total").ShouldBe((long)(invoice.Total * 100));
        (await CompleteAsync(session)).StatusCode.ShouldBe(409);
        using var again = await buyer.GetAsync(LinkOf(session));
        again.StatusCode.ShouldBe(HttpStatusCode.Gone);
    }

    [Fact]
    public async Task MethodThatRecordsMoneyWithoutTakingIt_IsRefusedToTheBuyerAndTheAgent()
    {
        await ShowManualPaymentAsync(true);
        try
        {
            var (session, _) = await CreateSessionAsync();
            using var buyer = site.CreateStorefrontClient();
            await OpenAsync(buyer, session);
            using var ofBuyer = await buyer.PostAsJsonAsync("/api/merchello/checkout/process-direct-payment", new
            {
                providerAlias = Provider, methodAlias = Provider, formData = new Dictionary<string, string> { ["paymentMethod"] = "cash" }
            });
            var ofAgent = await CompleteAsync(session, Provider);

            ofBuyer.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
            ofAgent.StatusCode.ShouldBe(400);
            (await CountInvoicesAsync(IdOf(session))).ShouldBe(0);
        }
        finally
        {
            await ShowManualPaymentAsync(false);
        }
    }

    [Fact]
    public async Task CheckoutPage_ShowsTheCurrencyOfTheAgent()
    {
        await SetExchangeRateAsync("SEK", 9.5m);
        var (session, _) = await CreateSessionAsync("SEK");
        session["currency"]!.GetValue<string>().ShouldBe("SEK");
        using var buyer = site.CreateStorefrontClient();
        await OpenAsync(buyer, session);

        // The page asks for the delivery country first, and that country has a currency of its own.
        (await buyer.GetAsync("/api/merchello/checkout/state?countryCode=GB")).StatusCode.ShouldBe(HttpStatusCode.OK);
        await PostAsync(buyer, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true, email = "jane@example.com" });
        var basket = await buyer.GetFromJsonAsync<JsonElement>(BasketUrl);

        basket.GetProperty("displayCurrencyCode").GetString().ShouldBe("SEK");
        basket.GetProperty("displayTotal").GetDecimal().ShouldBe(Amount(session, "total") / 100m);
    }

    [Fact]
    public async Task LinkThatOpensNothing_ShowsAPageOfTheShop()
    {
        var link = UcpCheckoutLink.CreatePath(
            site.Services.GetRequiredService<IDataProtectionProvider>(), Guid.NewGuid(), DateTimeOffset.UtcNow.AddMinutes(-1));
        using var buyer = site.CreateClient();

        using var response = await buyer.GetAsync(link);

        response.StatusCode.ShouldBe(HttpStatusCode.Gone);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        var page = await response.Content.ReadAsStringAsync();
        page.ShouldContain("This checkout link is no longer active");
        page.ShouldContain("/App_Plugins/Merchello/css/checkout.css");
        page.ShouldNotContain("checkout.agentLink");
    }

    [Fact]
    public async Task LinkThatIsNotValid_OpensNothing()
    {
        var (session, _) = await CreateSessionAsync();
        var id = IdOf(session);
        var dataProtection = site.Services.GetRequiredService<IDataProtectionProvider>();
        using var buyer = site.CreateStorefrontClient();

        foreach (var link in new[]
                 {
                     UcpCheckoutLink.Path + id,
                     $"/uk{UcpCheckoutLink.Path}{id}",
                     $"/uk/en{UcpCheckoutLink.Path}{id}",
                     LinkOf(session)[..^4] + "AAAA",
                     UcpCheckoutLink.CreatePath(dataProtection, id, DateTimeOffset.UtcNow.AddMinutes(-1)),
                     UcpCheckoutLink.CreatePath(dataProtection, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(1))
                 })
        {
            using var response = await buyer.GetAsync(link);
            response.StatusCode.ShouldBe(HttpStatusCode.Gone, link);
        }

        await ShouldHaveNoBasketAsync(buyer);
    }

    [Theory]
    [InlineData(ProtocolSessionStatuses.CompleteInProgress, false)]
    [InlineData(ProtocolSessionStatuses.Completed, false)]
    [InlineData(ProtocolSessionStatuses.Canceled, false)]
    [InlineData(ProtocolSessionStatuses.RequiresEscalation, true)]
    public async Task SessionThatIsNotOpenHere_IsNotHandedOver(string status, bool isOfAnotherStore)
    {
        var (session, _) = await CreateSessionAsync();
        var id = IdOf(session);
        await ChangeAsync(db => db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, status)));
        if (isOfAnotherStore)
        {
            var otherStore = Guid.NewGuid();
            await ChangeAsync(db => db.ProtocolSessions.Where(s => s.Id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.StoreId, otherStore)));
        }

        using var buyer = site.CreateStorefrontClient();

        using var response = await buyer.GetAsync(LinkOf(session));

        response.StatusCode.ShouldBe(HttpStatusCode.Gone);
        await ShouldHaveNoBasketAsync(buyer);
    }

    [Fact]
    public async Task PurchaseOrderOfAnAgent_IsInvoicedWithTheFeeThatTheSessionShowed()
    {
        var (session, _) = await CreateSessionAsync();
        var total = Amount(session, "total");
        Amount(session, "fee").ShouldBe(250);
        var completed = await CompleteAsync(session);

        completed.Success.ShouldBeTrue(completed.Error?.Message);
        var invoice = await ReadInvoiceAsync(IdOf(session));
        invoice.PurchaseOrder.ShouldBe("PO-1");
        (invoice.Total * 100).ShouldBe(total);
    }

    /// <summary>An agent that says nothing about news and offers does not end the subscription of the buyer.</summary>
    [Fact]
    public async Task AgentPays_SubscriberStaysSubscribed()
    {
        await using (var services = site.Services.CreateAsyncScope())
        {
            await services.ServiceProvider.GetRequiredService<ICustomerService>().GetOrCreateByEmailAsync(
                new GetOrCreateCustomerParameters { Email = "jane@example.com", BillingAddress = new Address { Name = "Jane Doe" } });
        }

        await ChangeAsync(db => db.Customers.Where(c => c.Email == "jane@example.com").ExecuteUpdateAsync(x => x.SetProperty(c => c.AcceptsMarketing, true)));
        var (session, _) = await CreateSessionAsync();

        (await CompleteAsync(session)).Success.ShouldBeTrue();

        (await QueryAsync(db => db.Customers.AsNoTracking().SingleAsync(c => c.Email == "jane@example.com"))).AcceptsMarketing.ShouldBeTrue();
    }

    private static async Task SetFeeAsync(IPaymentProviderManager manager, Guid settingId, PaymentFeeType type, decimal? amount)
    {
        var saved = await manager.UpdateMethodSettingAsync(settingId, Method, new UpdatePaymentMethodSettingDto { FeeType = type, FeeAmount = amount });
        saved.Success.ShouldBeTrue(string.Join("; ", saved.Messages.Select(m => m.Message)));
    }

    private static async Task ShouldHaveNoBasketAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("isEmpty").GetBoolean().ShouldBeTrue();

    private static async Task OpenAsync(HttpClient browser, JsonNode session)
    {
        using var opened = await browser.GetAsync(LinkOf(session));
        opened.StatusCode.ShouldBe(HttpStatusCode.Redirect, await opened.Content.ReadAsStringAsync());
    }

    private static int QuantityOf(JsonElement basket, Product product) =>
        basket.TryGetProperty("lineItems", out var lines) && lines.ValueKind == JsonValueKind.Array
            ? lines.EnumerateArray()
                .Where(l => l.GetProperty("productId").ValueKind == JsonValueKind.String && l.GetProperty("productId").GetGuid() == product.Id)
                .Sum(l => l.GetProperty("quantity").GetInt32())
            : 0;

    private static async Task<JsonElement> PostAsync(HttpClient client, string url, object body)
    {
        using var response = await client.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, $"{url}: {text}");
        var json = JsonSerializer.Deserialize<JsonElement>(text);
        json.GetProperty("success").GetBoolean().ShouldBeTrue($"{url}: {text}");
        return json;
    }

    /// <summary>What the checkout page does from the information step to the order.</summary>
    private static async Task PayOnThePageAsync(HttpClient buyer)
    {
        await FillInAsync(buyer);
        using var paid = await PostPurchaseOrderAsync(buyer);
        paid.StatusCode.ShouldBe(HttpStatusCode.OK, await paid.Content.ReadAsStringAsync());
    }

    private static Task<HttpResponseMessage> PostPurchaseOrderAsync(HttpClient buyer) =>
        buyer.PostAsJsonAsync("/api/merchello/checkout/process-direct-payment", new
        {
            providerAlias = Provider, methodAlias = Method,
            formData = new Dictionary<string, string> { [Constants.FormFields.PurchaseOrderNumber] = "PO-2" }
        });

    private static async Task FillInAsync(HttpClient buyer)
    {
        const string email = "jane@example.com";
        var address = new { name = "Jane Doe", addressOne = "1 Test Street", townCity = "London", postalCode = "SW1A 1AA", countryCode = "GB", email, phone = "02079460000" };
        await PostAsync(buyer, "/api/merchello/checkout/initialize", new { countryCode = "GB", autoSelectShipping = true, email });
        await PostAsync(buyer, "/api/merchello/checkout/addresses", new { email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
        var state = await buyer.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/state?countryCode=GB");
        var selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            group => group.GetProperty("groupId").GetString()!,
            group => group.GetProperty("shippingOptions")[0].GetProperty("selectionKey").GetString()!);
        await PostAsync(buyer, "/api/merchello/checkout/shipping", new { selections });
    }

    /// <summary>The agent pays what its session showed, and the order is for its own buyer.</summary>
    private async Task ShouldBePaidByTheAgentForJaneAsync(JsonNode session, string memberEmail)
    {
        var after = await ReadSessionAsync(session);
        var completed = await CompleteAsync(session);

        Amount(after, "total").ShouldBe(Amount(session, "total"));
        completed.Success.ShouldBeTrue(completed.Error?.Message);
        JsonSerializer.SerializeToNode(completed.Data)!["status"]!.GetValue<string>().ShouldBe("completed");
        var invoice = await ReadInvoiceAsync(IdOf(session));
        (invoice.Total * 100).ShouldBe(Amount(session, "total"));
        invoice.Tax.ShouldBeGreaterThan(0m);
        invoice.BillingAddress.Email.ShouldBe("jane@example.com");
        (await ReadEmailAsync(invoice.CustomerId)).ShouldBe("jane@example.com");
        var member = await QueryAsync(db => db.Customers.AsNoTracking().SingleAsync(c => c.Email == memberEmail));
        new[] { member.FirstName, member.LastName }.ShouldNotContain("Doe", "an empty name is not filled with the buyer's");
    }

    /// <summary>The rows of the agent's checkout, with their stamps.</summary>
    private Task<string> SnapshotAsync(JsonNode session)
    {
        var id = IdOf(session);
        return QueryAsync(async db => JsonSerializer.Serialize(new
        {
            Basket = await db.Baskets.AsNoTracking().SingleAsync(b => b.Id == id),
            Session = await db.ProtocolSessions.AsNoTracking().SingleAsync(s => s.Id == id)
        }));
    }

    private Task<Basket> ReadBasketAsync(Guid id) => QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(b => b.Id == id));

    private Task<string> ReadEmailAsync(Guid customerId) =>
        QueryAsync(db => db.Customers.Where(c => c.Id == customerId).Select(c => c.Email).SingleAsync());

    private Task SetTaxExemptAsync(string email) =>
        ChangeAsync(db => db.Customers.Where(c => c.Email == email).ExecuteUpdateAsync(s => s.SetProperty(c => c.TaxExempt, true)));

    private static async Task<string> ReadAsync(HttpClient client, string url)
    {
        using var response = await client.GetAsync(url);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, url);
        return await response.Content.ReadAsStringAsync();
    }

    private readonly Dictionary<string, decimal> _rates = [];

    private async Task SetExchangeRateAsync(string currency, decimal rate)
    {
        _rates[currency] = rate;
        await using var services = site.Services.CreateAsyncScope();
        var settings = await services.ServiceProvider.GetRequiredService<IMerchelloStoreSettingsService>().GetRuntimeSettingsAsync();
        await services.ServiceProvider.GetRequiredService<IExchangeRateCache>().SetSnapshotAsync(new ExchangeRateSnapshot(
            "test", settings.Merchello.StoreCurrencyCode, new Dictionary<string, decimal>(_rates), DateTime.UtcNow));
    }

    private async Task<T> QueryAsync<T>(Func<MerchelloDbContext, Task<T>> query)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }

    private async Task<string> CreateMemberAsync()
    {
        var email = $"{Guid.NewGuid():N}@example.com";
        await using var services = site.Services.CreateAsyncScope();
        var created = await services.ServiceProvider.GetRequiredService<IMemberManager>()
            .CreateAsync(MemberIdentityUser.CreateNew(email, email, "Member", true, email), Password);
        created.Succeeded.ShouldBeTrue(string.Join("; ", created.Errors.Select(e => e.Description)));
        return email;
    }

    /// <summary>A browser, signed in when there is an email address.</summary>
    private async Task<HttpClient> CreateBuyerAsync(string? email)
    {
        var browser = site.CreateStorefrontClient();
        if (email != null)
        {
            await PostAsync(browser, "/api/merchello/checkout/sign-in", new { email, password = Password });
        }

        return browser;
    }

    /// <summary>
    /// Shows the method "manual" in the checkout. The Backoffice has no switch for it, but config sync, an import or the
    /// shop's own code can store it.
    /// </summary>
    private async Task ShowManualPaymentAsync(bool isShown)
    {
        await using var services = site.Services.CreateAsyncScope();
        var manager = services.ServiceProvider.GetRequiredService<IPaymentProviderManager>();
        var settingId = (await manager.GetProviderSettingsAsync()).First(s => s.ProviderAlias == Provider).Id;
        await ChangeAsync(async db =>
        {
            var setting = await db.Set<PaymentProviderSetting>().SingleAsync(x => x.Id == settingId);
            setting.SetMethodSettings([new PaymentMethodSetting { MethodAlias = Provider, IsEnabled = true, ShowInCheckout = isShown, SortOrder = 1 }]);
            return await db.SaveChangesAsync();
        });
        await SetFeeAsync(manager, settingId, PaymentFeeType.FixedAmount, Fee);
    }

    private async Task<Product> SeedProductAsync(decimal? taxRate = null)
    {
        Product product = null!;
        await site.SeedAsync(data =>
        {
            var warehouse = data.CreateWarehouse();
            data.AddServiceRegion(warehouse, "GB");
            data.CreateShippingOption("Delivery", warehouse, fixedCost: 5m);
            product = taxRate is { } rate
                ? data.CreateProduct("Taxed", data.CreateProductRoot("Taxed", data.CreateTaxGroup("VAT", rate)), 25m)
                : data.CreateProduct(price: 25m);
            data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
            data.CreateProductWarehouse(product, warehouse, stock: 100);
        });
        return product;
    }

    private async Task<(JsonNode Session, Product Product)> CreateSessionAsync(string? currency = null, decimal? taxRate = null)
    {
        var product = await SeedProductAsync(taxRate);
        var created = await RunAsync(adapter => adapter.CreateSessionAsync(new UcpCreateSessionRequestDto
        {
            Currency = currency,
            LineItems = [new UcpLineItemRequestDto { Item = new UcpItemInfoDto { Id = product.Id.ToString() }, Quantity = 1 }],
            Buyer = new UcpBuyerInfoDto { FirstName = "Jane", LastName = "Doe", Email = "jane@example.com", PhoneNumber = "+442079460000" },
            Payment = Payment(),
            Fulfillment = new UcpFulfillmentRequestDto
            {
                Methods =
                [
                    new UcpFulfillmentMethodRequestDto
                    {
                        Type = "shipping",
                        SelectedDestinationId = "home",
                        Destinations =
                        [
                            new UcpFulfillmentDestinationDto
                            {
                                Id = "home", FirstName = "Jane", LastName = "Doe", StreetAddress = "1 Test Street",
                                AddressLocality = "London", PostalCode = "SW1A 1AA", AddressCountry = "GB"
                            }
                        ]
                    }
                ]
            }
        }, Agent));

        created.Success.ShouldBeTrue(created.Error?.Message);
        var session = JsonSerializer.SerializeToNode(created.Data)!;
        var group = session["fulfillment"]!["methods"]![0]!["groups"]![0]!;
        var updated = await RunAsync(adapter => adapter.UpdateSessionAsync(session["id"]!.GetValue<string>(), new UcpUpdateSessionRequestDto
        {
            Fulfillment = new UcpFulfillmentRequestDto
            {
                Methods =
                [
                    new UcpFulfillmentMethodRequestDto
                    {
                        Type = "shipping",
                        Groups =
                        [
                            new UcpFulfillmentGroupSelectionDto
                            {
                                Id = group["id"]!.GetValue<string>(),
                                SelectedOptionId = group["options"]![0]!["id"]!.GetValue<string>()
                            }
                        ]
                    }
                ]
            }
        }, Agent));

        updated.Success.ShouldBeTrue(updated.Error?.Message);
        return (JsonSerializer.SerializeToNode(updated.Data)!, product);
    }

    private Task<ProtocolResponse> CompleteAsync(JsonNode session, string method = Method)
    {
        var payment = Payment(method);
        payment.Instruments![0].Credential!.AdditionalProperties = new Dictionary<string, JsonElement>
        {
            [Constants.FormFields.PurchaseOrderNumber] = JsonSerializer.SerializeToElement("PO-1")
        };
        return RunAsync(adapter => adapter.CompleteSessionAsync(
            session["id"]!.GetValue<string>(), new UcpCompleteSessionRequestDto { Payment = payment }, Agent));
    }

    /// <summary>The session as the agent sees it now.</summary>
    private async Task<JsonNode> ReadSessionAsync(JsonNode session)
    {
        var read = await RunAsync(adapter => adapter.GetSessionAsync(session["id"]!.GetValue<string>(), Agent));
        read.Success.ShouldBeTrue($"{read.StatusCode} {read.Error?.Message}");
        return JsonSerializer.SerializeToNode(read.Data)!;
    }

    private static UcpPaymentRequestDto Payment(string method = Method) => new()
    {
        Instruments =
        [
            new UcpPaymentInstrumentDto
            {
                Id = "instrument", HandlerId = $"{Provider}:{method}", Type = "manual", Selected = true,
                Credential = new UcpPaymentCredentialDto { Type = "form" }
            }
        ]
    };

    /// <summary>The adapter behind the UCP endpoints, which only answer requests that a real agent has signed.</summary>
    private async Task<ProtocolResponse> RunAsync(Func<ICommerceProtocolAdapter, Task<ProtocolResponse>> run)
    {
        await using var services = site.Services.CreateAsyncScope();
        var manager = services.ServiceProvider.GetRequiredService<ICommerceProtocolManager>();
        await manager.GetAdaptersAsync();
        return await run(manager.GetAdapter(ProtocolAliases.Ucp)!);
    }

    private static Guid IdOf(JsonNode session) => Guid.Parse(session["id"]!.GetValue<string>());

    private static string LinkOf(JsonNode session)
    {
        var url = session["continue_url"]!.GetValue<string>();
        return url[url.IndexOf(UcpCheckoutLink.Path, StringComparison.Ordinal)..];
    }

    private static long Amount(JsonNode session, string type) =>
        session["totals"]!.AsArray().Where(t => t!["type"]!.GetValue<string>() == type).Sum(t => t!["amount"]!.GetValue<long>());

    private async Task ChangeAsync(Func<MerchelloDbContext, Task<int>> change)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        (await scope.ExecuteWithContextAsync(change)).ShouldBe(1);
        scope.Complete();
    }

    private async Task<Invoice> ReadInvoiceAsync(Guid basketId)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var invoice = await scope.ExecuteWithContextAsync(db => db.Invoices.SingleAsync(x => x.BasketId == basketId));
        scope.Complete();
        return invoice;
    }

    private async Task<int> CountInvoicesAsync(Guid basketId)
    {
        await using var services = site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var count = await scope.ExecuteWithContextAsync(db => db.Invoices.CountAsync(x => x.BasketId == basketId));
        scope.Complete();
        return count;
    }
}
