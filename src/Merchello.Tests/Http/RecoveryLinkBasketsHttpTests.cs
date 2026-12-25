using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Discounts.Models;
using Merchello.Core.Discounts.Services.Interfaces;
using Merchello.Core.Discounts.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.UCP;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The basket of a recovery link next to the baskets the shopper already has. A basket whose payment settles is deleted,
/// so while one of them is being paid they stay apart: nothing is ordered twice and nothing is lost.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class RecoveryLinkBasketsHttpTests
{
    private const string BasketUrl = "/api/merchello/checkout/basket";
    private readonly MerchelloHttpFixture _site;
    private string _token = $"recovery-{Guid.NewGuid():N}";
    private Guid _checkoutId = Guid.NewGuid();
    private Guid _basketId;
    private Guid _productId;

    public RecoveryLinkBasketsHttpTests(MerchelloHttpFixture site)
    {
        _site = site;
        // All tests come from the same address.
        site.Services.GetRequiredService<IRateLimiter>().Reset("cart-recovery:unknown");
    }

    /// <summary>The visitor's own basket is being paid (bank app, other tab) when they press the button.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VisitorsBasketIsBeingPaid_PaidItemsGo(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);
        var invoiceId = await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper));

        using var response = await ContinueAsync(shopper);
        await SettleAsync(invoiceId);

        var units = await GetUnitsAsync(shopper);
        units.ShouldNotContainKey(ownProductId, "the items were just paid for and are still in the basket");
        units.ShouldContainKeyAndValue(_productId, 1);
    }

    /// <summary>The basket of the reminder is still being paid when the visitor presses the button.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveredBasketIsBeingPaid_OwnItemsStayAndPaidCopiesGo(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        var invoiceId = await CreateUnpaidInvoiceAsync(_basketId);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);

        using var response = await ContinueAsync(shopper);
        await SettleAsync(invoiceId);

        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [ownProductId] = 2 });
    }

    /// <summary>The visitor orders the recovered basket first. Then the own basket comes back.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnBasketComesBack_WhenTheRecoveredOneIsOrdered(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);
        await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper));
        using var response = await ContinueAsync(shopper);
        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [_productId] = 1 });

        await SettleAsync(await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper)));

        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [ownProductId] = 2 });
    }

    /// <summary>
    /// The visitor's unpaid order holds the last use of their code. The basket is left as it is, so the code is not
    /// checked again and lost.
    /// </summary>
    [Fact]
    public async Task BasketBeingPaid_KeepsTheLastUseOfItsCode()
    {
        await SeedAsync(hasCustomer: false);
        using var shopper = _site.CreateStorefrontClient();
        await FillOwnBasketAsync(shopper);
        var code = await CreateCodeAsync(totalUsageLimit: 1);
        await ApplyCodeAsync(shopper, code);
        var ownBasketId = await GetBasketIdAsync(shopper);
        var invoiceId = await CreateUnpaidInvoiceAsync(ownBasketId);
        await QueryAsync(async db =>
        {
            var discountId = await db.Discounts.Where(d => d.Code == code).Select(d => d.Id).SingleAsync();
            db.DiscountUsages.Add(new DiscountUsage { Id = Guid.NewGuid(), DiscountId = discountId, InvoiceId = invoiceId, DateCreated = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        var before = await LoadBasketAsync(ownBasketId);

        using var response = await ContinueAsync(shopper);

        var after = await LoadBasketAsync(ownBasketId);
        after.LineItems.Select(l => (l.Sku, l.Quantity, l.LineItemType)).ShouldBe(before.LineItems.Select(l => (l.Sku, l.Quantity, l.LineItemType)), ignoreOrder: true);
        after.LineItems.ShouldContain(l => l.LineItemType == LineItemType.Discount);
        after.Total.ShouldBe(before.Total);
    }

    /// <summary>A member whose own basket is being paid opens the link of a basket they filled as a guest.</summary>
    [Fact]
    public async Task MembersBasketIsBeingPaid_PaidItemsGoAndRecoveredOnesStay()
    {
        await SeedAsync(hasCustomer: false);
        Customer customer = null!;
        await _site.SeedAsync(data => customer = data.CreateCustomer());
        using var shopper = _site.CreateStorefrontClient();
        await SignInAsync(shopper, await CreateMemberAsync(customer.Id));
        await FillOwnBasketAsync(shopper);
        var invoiceId = await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper));

        using var response = await ContinueAsync(shopper);
        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [_productId] = 1 });
        await SettleAsync(invoiceId);

        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [_productId] = 1 });
    }

    /// <summary>The member's basket has an abandoned checkout of its own. The one of the link they used stays.</summary>
    [Fact]
    public async Task MembersOwnAbandonedCheckout_DoesNotExpireTheRecoveredOne()
    {
        await SeedAsync(hasCustomer: false);
        Customer customer = null!;
        await _site.SeedAsync(data => customer = data.CreateCustomer());
        using var shopper = _site.CreateStorefrontClient();
        await SignInAsync(shopper, await CreateMemberAsync(customer.Id));
        await FillOwnBasketAsync(shopper);
        var ownBasketId = await GetBasketIdAsync(shopper);
        await QueryAsync(db =>
        {
            db.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                Id = Guid.NewGuid(),
                BasketId = ownBasketId,
                CustomerId = customer.Id,
                Email = customer.Email,
                Status = AbandonedCheckoutStatus.Active,
                LastActivityUtc = DateTime.UtcNow,
                CurrencyCode = "GBP"
            });
            return db.SaveChangesAsync();
        });

        using var response = await ContinueAsync(shopper);

        (await GetUnitsAsync(shopper)).ShouldContainKeyAndValue(_productId, 1);
        var checkout = await LoadAsync();
        checkout.Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
        checkout.BasketId.ShouldBe(await GetBasketIdAsync(shopper));
    }

    /// <summary>The next person on this device does not get the baskets of the one who signed out.</summary>
    [Fact]
    public async Task SigningOut_ForgetsTheBasketThatWasSetAside()
    {
        await SeedAsync(hasCustomer: false);
        Customer customer = null!;
        await _site.SeedAsync(data => customer = data.CreateCustomer());
        var email = await CreateMemberAsync(customer.Id);
        using var shopper = _site.CreateStorefrontClient();
        await FillOwnBasketAsync(shopper);
        await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper));
        using var response = await ContinueAsync(shopper);
        await SignInAsync(shopper, email);

        using var signedOut = await shopper.PostAsync("/api/merchello/checkout/sign-out", null);

        signedOut.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await shopper.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("isEmpty").GetBoolean().ShouldBeTrue();
    }

    /// <summary>The confirmation page of one order leaves the other basket alone.</summary>
    [Fact]
    public async Task ConfirmationPage_KeepsTheRecoveredBasket()
    {
        await SeedAsync(hasCustomer: false);
        using var shopper = _site.CreateStorefrontClient();
        await FillOwnBasketAsync(shopper);
        var invoiceId = await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper));
        using var response = await ContinueAsync(shopper);
        await SettleAsync(invoiceId);

        var cookies = new Dictionary<string, string>
        {
            [Core.Constants.Cookies.BasketId] = (await GetBasketIdAsync(shopper)).ToString(),
            [Core.Constants.Cookies.ConfirmationToken] =
                ConfirmationTokenHelper.CreateToken(_site.Services.GetRequiredService<IDataProtectionProvider>(), invoiceId)
        };
        using var browser = _site.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/checkout/confirmation/{invoiceId}");
        request.Headers.Add("Cookie", string.Join("; ", cookies.Select(c => $"{c.Key}={Uri.EscapeDataString(c.Value)}")));
        using var page = await browser.SendAsync(request);

        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        var invoiceNumber = await QueryAsync(db => db.Invoices.Where(i => i.Id == invoiceId).Select(i => i.InvoiceNumber).SingleAsync());
        (await page.Content.ReadAsStringAsync()).ShouldContain(invoiceNumber);
        page.Headers.TryGetValues("Set-Cookie", out var set);
        (set ?? []).ShouldNotContain(c => c.StartsWith($"{Core.Constants.Cookies.BasketId}=;", StringComparison.Ordinal));
        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [_productId] = 1 });
    }

    /// <summary>
    /// A shop with a second address allows it in a named CORS policy, which cannot be looked up. The custom header shows
    /// that the browser asked that policy first.
    /// </summary>
    [Theory]
    [InlineData("GET", "X-Requested-With", true)]
    [InlineData("GET", "X-Merchello-Csrf", true)]
    [InlineData("GET", null, false)]
    [InlineData("POST", "X-Requested-With", true)]
    [InlineData("POST", "X-Merchello-Csrf", true)]
    [InlineData("POST", null, false)]
    public async Task SecondAddressOfTheShop_RestoresWithTheCustomHeader(string method, string? header, bool isRestored)
    {
        await SeedAsync(hasCustomer: false);
        using var shopper = _site.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), ApiLink);
        request.Headers.Add("Origin", "https://spa.example");
        request.Headers.Add("Sec-Fetch-Site", "same-site");
        request.Headers.Add("Sec-Fetch-Mode", "cors");
        request.Headers.Add("Sec-Fetch-Dest", "empty");
        if (header != null)
        {
            request.Headers.Add(header, "1");
        }

        using var response = await shopper.SendAsync(request);

        response.StatusCode.ShouldBe(isRestored ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await response.Content.ReadAsStringAsync());
        (await LoadAsync()).Status.ShouldBe(isRestored ? AbandonedCheckoutStatus.Recovered : AbandonedCheckoutStatus.Abandoned);
    }

    /// <summary>
    /// An app on Android that shows web pages puts X-Requested-With with its own name on everything it loads. Without a
    /// preflight that says nothing about who asks.
    /// </summary>
    [Theory]
    [InlineData("GET", "navigate", "document")]
    [InlineData("GET", "no-cors", "image")]
    [InlineData("POST", "navigate", "document")]
    public async Task PageInAnAndroidApp_RestoresNothing(string method, string mode, string destination)
    {
        await SeedAsync(hasCustomer: false);
        using var shopper = _site.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), ApiLink);
        request.Headers.Add("X-Requested-With", "com.example.mailapp");
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        request.Headers.Add("Sec-Fetch-Mode", mode);
        request.Headers.Add("Sec-Fetch-Dest", destination);
        if (method == "POST")
        {
            request.Headers.Add("Origin", "https://elsewhere.example");
        }

        using var response = await shopper.SendAsync(request);

        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Abandoned, response.StatusCode.ToString());
    }

    /// <summary>
    /// The visitor came from an agent, which pays for what is in that basket. The recovered items do not go into it.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CheckoutOfAnAgent_StaysAsItIs(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        using var shopper = _site.CreateStorefrontClient();
        await FillOwnBasketAsync(shopper);
        var agentBasketId = await GetBasketIdAsync(shopper);
        await MakeAgentCheckoutAsync(agentBasketId);
        var before = await LoadBasketAsync(agentBasketId);

        using var response = await ContinueAsync(shopper);

        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [_productId] = 1 });
        (await LoadBasketAsync(agentBasketId)).ConcurrencyStamp.ShouldBe(before.ConcurrencyStamp);
    }

    /// <summary>
    /// The guest's own cart waits behind the checkout of an agent. Another recovery link, and then the agent's again, do
    /// not make it disappear.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OwnCartBehindTheCheckoutOfAnAgent_IsNotLost(bool hasCustomer, bool opensAgentAgain)
    {
        await SeedAsync(hasCustomer: false);
        await MakeAgentCheckoutAsync(_basketId);
        var (agentToken, agentBasketId) = (_token, _basketId);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);
        using (await ContinueAsync(shopper))
        {
            (await GetBasketIdAsync(shopper)).ShouldBe(agentBasketId);
        }

        (_token, _checkoutId) = ($"recovery-{Guid.NewGuid():N}", Guid.NewGuid());
        await SeedAsync(hasCustomer);
        var before = await LoadBasketAsync(agentBasketId);
        var expected = new Dictionary<Guid, int> { [ownProductId] = 2, [_productId] = 1 };

        using var response = await ContinueAsync(shopper);

        (await GetUnitsAsync(shopper)).ShouldBe(expected, ignoreOrder: true);
        (await LoadBasketAsync(agentBasketId)).ConcurrencyStamp.ShouldBe(before.ConcurrencyStamp);
        if (opensAgentAgain)
        {
            _token = agentToken;
            using var again = await ContinueAsync(shopper);
            (await GetBasketIdAsync(shopper)).ShouldBe(agentBasketId);
            await QueryAsync(db => db.Baskets.Where(b => b.Id == agentBasketId).ExecuteDeleteAsync());
            (await GetUnitsAsync(shopper)).ShouldBe(expected, ignoreOrder: true);
        }
    }

    /// <summary>
    /// A link to the checkout of an agent whose session has ended. Nobody pays for that basket any more, so the visitor gets
    /// an ordinary copy of what is in it.
    /// </summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task EndedCheckoutOfAnAgent_GivesACopy(bool hasCustomer, bool hasOwnCart)
    {
        await SeedAsync(hasCustomer);
        await MakeAgentCheckoutAsync(_basketId, hoursLeft: -1);
        var before = await LoadBasketAsync(_basketId);
        using var shopper = _site.CreateStorefrontClient();
        var expected = new Dictionary<Guid, int> { [_productId] = 1 };
        if (hasOwnCart)
        {
            expected[await FillOwnBasketAsync(shopper)] = 2;
        }

        for (var i = 0; i < 2; i++)
        {
            using var response = await ContinueAsync(shopper);
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        (await GetUnitsAsync(shopper)).ShouldBe(expected, ignoreOrder: true);
        var copyId = await GetBasketIdAsync(shopper);
        copyId.ShouldNotBe(_basketId);
        var copy = await LoadBasketAsync(copyId);
        AgentBasket.IsAgentBasket(copy).ShouldBeFalse();
        copy.LineItems.ShouldAllBe(li => !li.ExtendedData.ContainsKey("UcpAgentId") && !li.ExtendedData.ContainsKey("UcpProtocol"));
        ToText(await LoadBasketAsync(_basketId)).ShouldBe(ToText(before));
        (await LoadAsync()).Status.ShouldBe(AbandonedCheckoutStatus.Recovered);
    }

    /// <summary>
    /// The agent can still pay for this checkout, at the total it knows. Opening the link shows it and changes nothing, also
    /// when the price or the address in the link is another one by now.
    /// </summary>
    [Fact]
    public async Task OpenCheckoutOfAnAgent_IsNotChangedByItsLink()
    {
        await SeedAsync(hasCustomer: false);
        await MakeAgentCheckoutAsync(_basketId);
        await QueryAsync(async db =>
        {
            (await db.Products.SingleAsync(p => p.Id == _productId)).Price = 99m;
            (await db.AbandonedCheckouts.SingleAsync(x => x.Id == _checkoutId)).ExtendedData["BillingAddressJson"] =
                """{"Name":"Somebody Else","AddressOne":"1 Old Street","CountryCode":"GB"}""";
            return await db.SaveChangesAsync();
        });
        var before = await LoadBasketAsync(_basketId);
        using var shopper = _site.CreateStorefrontClient();

        using var response = await ContinueAsync(shopper);

        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await GetBasketIdAsync(shopper)).ShouldBe(_basketId);
        ToText(await LoadBasketAsync(_basketId)).ShouldBe(ToText(before));
    }

    private static string ToText(Basket basket) => JsonSerializer.Serialize(basket);

    /// <summary>The shopper is told that there are two baskets.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoringThroughTheApi_TellsThatTheBasketsStayApart(bool isBeingPaid)
    {
        await SeedAsync(hasCustomer: false);
        using var shopper = _site.CreateStorefrontClient();
        await FillOwnBasketAsync(shopper);
        if (isBeingPaid)
        {
            await CreateUnpaidInvoiceAsync(await GetBasketIdAsync(shopper));
        }

        using var response = await shopper.PostAsync(ApiLink, null);

        (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("warnings").EnumerateArray()
            .Any(w => w.GetString()!.Contains("separate basket")).ShouldBe(isBeingPaid);
    }

    /// <summary>The customer opens the link signed out and signs in at the checkout.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerSignsInAfterTheButton_NothingDoubles(bool hasOwnBasketOnDevice)
    {
        await SeedAsync(hasCustomer: true);
        var customerId = (await QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(b => b.Id == _basketId))).CustomerId!.Value;
        var email = await CreateMemberAsync(customerId);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = hasOwnBasketOnDevice ? await FillOwnBasketAsync(shopper) : Guid.Empty;
        using var response = await ContinueAsync(shopper);

        await SignInAsync(shopper, email);

        var units = await GetUnitsAsync(shopper);
        units.ShouldContainKeyAndValue(_productId, 1);
        if (hasOwnBasketOnDevice)
        {
            units.ShouldContainKeyAndValue(ownProductId, 2);
        }
    }

    /// <summary>The signed-in owner presses the button, once or twice, with an own basket or items on this device.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SignedInOwner_KeepsBoth(int presses)
    {
        await SeedAsync(hasCustomer: true);
        var customerId = (await QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(b => b.Id == _basketId))).CustomerId!.Value;
        var email = await CreateMemberAsync(customerId);
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);
        await SignInAsync(shopper, email);

        for (var i = 0; i < presses; i++)
        {
            using var response = await ContinueAsync(shopper);
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        (await GetUnitsAsync(shopper)).ShouldBe(new Dictionary<Guid, int> { [_productId] = 1, [ownProductId] = 2 }, ignoreOrder: true);
    }

    /// <summary>A signed-in member with a basket opens the link of a basket they filled as a guest.</summary>
    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task MemberWithGuestLink_GetsTheLargerQuantity(bool hasSameItem, int presses)
    {
        await SeedAsync(hasCustomer: false);
        Customer customer = null!;
        await _site.SeedAsync(data => customer = data.CreateCustomer());
        var email = await CreateMemberAsync(customer.Id);
        using var shopper = _site.CreateStorefrontClient();
        await SignInAsync(shopper, email);
        var ownProductId = await FillOwnBasketAsync(shopper);
        if (hasSameItem)
        {
            using var added = await shopper.PostAsJsonAsync("/api/merchello/storefront/basket/add", new { productId = _productId, quantity = 3 });
            added.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        for (var i = 0; i < presses; i++)
        {
            await shopper.GetStringAsync(Link);
            var page = await shopper.GetStringAsync(Link);
            page.Contains("<form method=\"post\"").ShouldBeTrue($"press {i + 1}: no button any more");
            using var response = await PressButtonAsync(shopper, ReadFormToken(page));
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            await GetUnitsAsync(shopper);
        }

        (await GetUnitsAsync(shopper)).ShouldBe(
            new Dictionary<Guid, int> { [_productId] = hasSameItem ? 3 : 1, [ownProductId] = 2 }, ignoreOrder: true);
    }

    /// <summary>The visitor shops in another currency than the one of the basket in the reminder.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VisitorInAnotherCurrency_KeepsBothAtTheirPrices(bool hasCustomer)
    {
        // Not the rates of the internet, or those of another test
        var shop = new QuoteShop(_site);
        var rates = await shop.SetRateAsync(1.25m);
        try
        {
            await SeedAsync(hasCustomer);
            using var shopper = _site.CreateStorefrontClient();
            var ownProductId = await FillOwnBasketAsync(shopper);
            using var currency = await shopper.PostAsJsonAsync("/api/merchello/storefront/currency", new { currencyCode = "EUR" });
            currency.StatusCode.ShouldBe(HttpStatusCode.OK, await currency.Content.ReadAsStringAsync());
            var before = await shopper.GetFromJsonAsync<JsonElement>(BasketUrl);

            for (var i = 0; i < 2; i++)
            {
                using var response = await ContinueAsync(shopper);
                response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            }

            var after = await shopper.GetFromJsonAsync<JsonElement>(BasketUrl);
            after.GetProperty("lineItems").EnumerateArray().ToDictionary(l => l.GetProperty("productId").GetGuid(), l => (l.GetProperty("unitPrice").GetDecimal(), l.GetProperty("quantity").GetInt32()))
                .ShouldBe(new Dictionary<Guid, (decimal, int)> { [ownProductId] = (3m, 2), [_productId] = (10m, 1) }, ignoreOrder: true, before + " => " + after);
            after.GetProperty("subTotal").GetDecimal().ShouldBe(16m);
        }
        finally
        {
            await shop.RestoreRatesAsync(rates);
        }
    }

    /// <summary>Codes on either basket stay, once.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Coupons_StayOnce(bool hasCustomer, bool isOnRecovered)
    {
        await SeedAsync(hasCustomer);
        var code = await CreateCodeAsync();
        using var shopper = _site.CreateStorefrontClient();
        await FillOwnBasketAsync(shopper);
        if (isOnRecovered)
        {
            using var other = _site.CreateStorefrontClient();
            using var opened = await ContinueAsync(other);
            await ApplyCodeAsync(other, code);
        }
        else
        {
            await ApplyCodeAsync(shopper, code);
        }

        for (var i = 0; i < 2; i++)
        {
            using var response = await ContinueAsync(shopper);
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        }

        var basket = await shopper.GetFromJsonAsync<JsonElement>(BasketUrl);
        basket.GetProperty("lineItems").EnumerateArray().Count(l => l.TryGetProperty("productId", out var p) && p.ValueKind == JsonValueKind.String).ShouldBe(2);
        basket.GetProperty("discount").GetDecimal().ShouldBe(1.6m, basket.ToString());
    }

    /// <summary>One product is sold out or gone since. The rest comes back and nothing of the visitor is lost.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SoldOutLine_DoesNotTouchTheRest(bool hasCustomer)
    {
        await SeedAsync(hasCustomer);
        await QueryAsync(db => db.Products.Where(p => p.Id == _productId).ExecuteUpdateAsync(s => s.SetProperty(p => p.CanPurchase, false)));
        using var shopper = _site.CreateStorefrontClient();
        var ownProductId = await FillOwnBasketAsync(shopper);

        for (var i = 0; i < 2; i++)
        {
            using var response = await ContinueAsync(shopper);
            response.StatusCode.ShouldBe(HttpStatusCode.Redirect, await response.Content.ReadAsStringAsync());
        }

        (await GetUnitsAsync(shopper)).ShouldContainKeyAndValue(ownProductId, 2);
    }

    /// <summary>The auto-added card comes with the camera in the visitor's basket; the recovered basket has a card of its own.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task AutoAddedProduct_StaysAsTheShopperLeftIt(bool hasCustomer, bool isDeclined)
    {
        await SeedAsync(hasCustomer);
        Product camera = null!;
        await _site.SeedAsync(data => camera = CreateProduct(data, 100m));
        Product card = null!;
        LineItem ownCard = null!;
        await _site.SeedAsync(data =>
        {
            card = CreateProduct(data, 5m);
            ownCard = data.CreateBasketLineItem(card);
        });
        var ruleId = await CreateRuleAsync(camera.ProductRootId, [card.ProductRootId], 1);
        try
        {
            if (!isDeclined)
            {
                await QueryAsync(async db =>
                {
                    var basket = await db.Baskets.SingleAsync(b => b.Id == _basketId);
                    basket.LineItems.Add(ownCard);
                    return await db.SaveChangesAsync();
                });
            }

            using var shopper = _site.CreateStorefrontClient();
            await AddAsync(shopper, camera.Id, 1);
            (await GetProductUnitsAsync(shopper)).ShouldContainKeyAndValue(card.Id, 1);
            if (isDeclined)
            {
                var line = (await shopper.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems").EnumerateArray()
                    .Single(l => l.GetProperty("productId").GetGuid() == card.Id).GetProperty("id").GetGuid();
                using var removed = await shopper.DeleteAsync($"/api/merchello/storefront/basket/{line}");
                removed.StatusCode.ShouldBe(HttpStatusCode.OK);
            }

            for (var i = 0; i < 3; i++)
            {
                using var response = await ContinueAsync(shopper);
                response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
            }

            // the shopper's own card and the one of the rule are two different units
            (await GetProductUnitsAsync(shopper)).GetValueOrDefault(card.Id).ShouldBe(isDeclined ? 0 : 2);
            await AddAsync(shopper, camera.Id, 1);
            var units = await GetProductUnitsAsync(shopper);
            units[camera.Id].ShouldBe(2);
            units.GetValueOrDefault(card.Id).ShouldBe(isDeclined ? 0 : 2);
            units[_productId].ShouldBe(1);
        }
        finally
        {
            await DeactivateAsync(ruleId);
        }
    }

    private static async Task AddAsync(HttpClient client, Guid productId, int quantity)
    {
        using var added = await client.PostAsJsonAsync("/api/merchello/storefront/basket/add", new { productId, quantity });
        added.StatusCode.ShouldBe(HttpStatusCode.OK, await added.Content.ReadAsStringAsync());
    }

    private static async Task<Dictionary<Guid, int>> GetProductUnitsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems").EnumerateArray()
        .Where(l => l.GetProperty("productId").ValueKind == JsonValueKind.String)
        .GroupBy(l => l.GetProperty("productId").GetGuid())
        .ToDictionary(g => g.Key, g => g.Sum(l => l.GetProperty("quantity").GetInt32()));

    private async Task<Guid> CreateRuleAsync(Guid triggerRootId, List<Guid> recommendedRootIds, int maxProducts)
    {
        await using var scope = _site.Services.CreateAsyncScope();
        var upsells = scope.ServiceProvider.GetRequiredService<IUpsellService>();
        var rule = await upsells.CreateAsync(new CreateUpsellParameters
        {
            Name = $"Auto add {Guid.NewGuid():N}",
            Heading = "You need this",
            AutoAddToBasket = true,
            MaxProducts = maxProducts,
            TriggerRules = [new() { TriggerType = UpsellTriggerType.SpecificProducts, TriggerIds = [triggerRootId] }],
            RecommendationRules =
            [
                new() { RecommendationType = UpsellRecommendationType.SpecificProducts, RecommendationIds = recommendedRootIds }
            ]
        });
        (await upsells.ActivateAsync(rule.ResultObject!.Id)).Success.ShouldBeTrue();
        return rule.ResultObject.Id;
    }

    private async Task DeactivateAsync(Guid ruleId)
    {
        await using var scope = _site.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IUpsellService>().DeactivateAsync(ruleId);
    }

    /// <summary>Ten percent off the order.</summary>
    private async Task<string> CreateCodeAsync(int? totalUsageLimit = null)
    {
        var code = $"C{Guid.NewGuid():N}"[..12].ToUpperInvariant();
        await using var scope = _site.Services.CreateAsyncScope();
        var discounts = scope.ServiceProvider.GetRequiredService<IDiscountService>();
        var created = await discounts.CreateAsync(new CreateDiscountParameters
        {
            Name = code,
            Category = DiscountCategory.AmountOffOrder,
            Method = DiscountMethod.Code,
            Code = code,
            ValueType = DiscountValueType.Percentage,
            Value = 10m,
            TotalUsageLimit = totalUsageLimit,
            StartsAt = DateTime.UtcNow.AddHours(-1)
        });
        created.Success.ShouldBeTrue();
        await discounts.ActivateAsync(created.ResultObject!.Id);
        return code;
    }

    private static async Task ApplyCodeAsync(HttpClient client, string code)
    {
        using var response = await client.PostAsJsonAsync("/api/merchello/checkout/discount/apply", new { code });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        JsonDocument.Parse(text).RootElement.GetProperty("success").GetBoolean().ShouldBeTrue(text);
    }

    private async Task<Guid> CreateUnpaidInvoiceAsync(Guid basketId)
    {
        Invoice invoice = null!;
        await _site.SeedAsync(data =>
        {
            invoice = data.CreateInvoiceWithOrders(1, 1, 10m);
            invoice.BasketId = basketId;
        });
        return invoice.Id;
    }

    /// <summary>What the webhook does when the money arrives.</summary>
    private async Task SettleAsync(Guid invoiceId)
    {
        await using var scope = _site.Services.CreateAsyncScope();
        var paid = await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceId, ProviderAlias = "stripe", TransactionId = $"pi_{Guid.NewGuid():N}", Amount = 12m
        });
        paid.Success.ShouldBeTrue();
        await scope.ServiceProvider.GetRequiredService<IInvoiceService>().PublishDeferredInvoiceNotificationsAsync(invoiceId);
    }

    private const string Password = "Correct-Horse-1!";

    private async Task<string> CreateMemberAsync(Guid customerId)
    {
        var email = $"m{Guid.NewGuid():N}@example.com";
        await using var scope = _site.Services.CreateAsyncScope();
        var user = MemberIdentityUser.CreateNew(email, email, "Member", true, "Test Member");
        var made = await scope.ServiceProvider.GetRequiredService<IMemberManager>().CreateAsync(user, Password);
        made.Succeeded.ShouldBeTrue(string.Join(";", made.Errors.Select(e => e.Description)));
        Guid? key = user.Key;
        key.ShouldNotBeNull();
        await QueryAsync(async db =>
        {
            var customer = await db.Customers.SingleAsync(c => c.Id == customerId);
            customer.MemberKey = key;
            customer.Email = email;
            return await db.SaveChangesAsync();
        });
        return email;
    }

    private static async Task SignInAsync(HttpClient client, string email)
    {
        using var response = await client.PostAsJsonAsync("/api/merchello/checkout/sign-in", new { email, password = Password });
        var text = await response.Content.ReadAsStringAsync();
        response.StatusCode.ShouldBe(HttpStatusCode.OK, text);
        JsonDocument.Parse(text).RootElement.GetProperty("success").GetBoolean().ShouldBeTrue(text);
    }

    private string Link => $"/checkout/recover/{_token}";

    private string ApiLink => $"/api/merchello/checkout/recover/{_token}";

    /// <summary>Puts two units of another product in the visitor's own basket.</summary>
    private async Task<Guid> FillOwnBasketAsync(HttpClient client)
    {
        Product product = null!;
        await _site.SeedAsync(data => product = CreateProduct(data, 3m));
        using var response = await client.PostAsJsonAsync(
            "/api/merchello/storefront/basket/add", new { productId = product.Id, quantity = 2 });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return product.Id;
    }

    private static async Task<Dictionary<Guid, int>> GetUnitsAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("lineItems").EnumerateArray()
        .ToDictionary(l => l.GetProperty("productId").GetGuid(), l => l.GetProperty("quantity").GetInt32());

    private static Product CreateProduct(TestDataBuilder data, decimal price)
    {
        var warehouse = data.CreateWarehouse();
        data.AddServiceRegion(warehouse, "GB");
        var product = data.CreateProduct($"Product {Guid.NewGuid():N}", price: price);
        data.AddWarehouseToProductRoot(product.ProductRoot, warehouse);
        data.CreateProductWarehouse(product, warehouse);
        return product;
    }

    /// <summary>Opens the link and presses the button, like a person.</summary>
    private async Task<HttpResponseMessage> ContinueAsync(HttpClient client)
    {
        var page = await client.GetStringAsync(Link);
        return await PressButtonAsync(client, ReadFormToken(page));
    }

    private Task<HttpResponseMessage> PressButtonAsync(HttpClient client, string formToken) =>
        client.PostAsync(Link, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["__RequestVerificationToken"] = formToken
        }));

    private static string ReadFormToken(string page)
    {
        var form = Regex.Match(page, "<form method=\"post\"[^>]*>(.*?)</form>", RegexOptions.Singleline);
        form.Success.ShouldBeTrue(page);
        return Regex.Match(form.Groups[1].Value, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
    }

    private async Task SeedAsync(bool hasCustomer, AbandonedCheckoutStatus status = AbandonedCheckoutStatus.Abandoned)
    {
        await _site.PublishHomePageAsync();
        Basket basket = null!;
        await _site.SeedAsync(data =>
        {
            var product = CreateProduct(data, 10m);
            _productId = product.Id;
            basket = data.CreateBasket(hasCustomer ? data.CreateCustomer().Id : null);
            basket.LineItems.Add(data.CreateBasketLineItem(product));
        });
        _basketId = basket.Id;
        await QueryAsync(db =>
        {
            db.Baskets.Add(basket);
            db.AbandonedCheckouts.Add(new AbandonedCheckout
            {
                Id = _checkoutId,
                BasketId = basket.Id,
                CustomerId = basket.CustomerId,
                Email = $"{_checkoutId:N}@example.com",
                Status = status,
                DateAbandoned = DateTime.UtcNow.AddHours(-2),
                LastActivityUtc = DateTime.UtcNow.AddHours(-3),
                RecoveryToken = _token,
                RecoveryTokenExpiresUtc = DateTime.UtcNow.AddDays(7),
                BasketTotal = 10m,
                CurrencyCode = "GBP"
            });
            return db.SaveChangesAsync();
        });
    }

    private Task<int> MakeAgentCheckoutAsync(Guid basketId, int hoursLeft = 1) => QueryAsync(async db =>
    {
        var basket = await db.Baskets.SingleAsync(b => b.Id == basketId);
        AgentBasket.SetAgentBasket(basket);
        foreach (var line in basket.LineItems)
        {
            line.ExtendedData["UcpProtocol"] = ProtocolAliases.Ucp;
            line.ExtendedData["UcpAgentId"] = "https://agent.example.com/profile";
        }

        db.ProtocolSessions.Add(new ProtocolSession
        {
            Id = basketId,
            Protocol = ProtocolAliases.Ucp,
            AgentId = "https://agent.example.com/profile",
            StateJson = "{}",
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(hoursLeft)
        });
        return await db.SaveChangesAsync();
    });

    private Task<AbandonedCheckout> LoadAsync() =>
        QueryAsync(db => db.AbandonedCheckouts.AsNoTracking().SingleAsync(x => x.Id == _checkoutId));

    private Task<Basket> LoadBasketAsync(Guid basketId) =>
        QueryAsync(db => db.Baskets.AsNoTracking().SingleAsync(b => b.Id == basketId));

    private static async Task<Guid> GetBasketIdAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(BasketUrl)).GetProperty("id").GetGuid();

    private async Task<T> QueryAsync<T>(Func<MerchelloDbContext, Task<T>> query)
    {
        await using var services = _site.Services.CreateAsyncScope();
        using var scope = services.ServiceProvider.GetRequiredService<IEFCoreScopeProvider<MerchelloDbContext>>().CreateScope();
        var result = await scope.ExecuteWithContextAsync(query);
        scope.Complete();
        return result;
    }
}
