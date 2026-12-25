using System.Net;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A quoted price stays the quoted price: does everything a shopper can do between opening a payment link and paying,
/// and compares every amount with the quote.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuotedBasketHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Checkout = "/api/merchello/checkout";
    private const string Storefront = "/api/merchello/storefront";

    /// <summary>
    /// What a shopper can do, by name. The routes in the name are compared with the routes of the site.
    /// </summary>
    private static readonly Dictionary<string, Func<Visit, Task>> Steps = new()
    {
        ["nothing"] = _ => Task.CompletedTask,
        ["POST checkout/draft/{token}/start: open the link again"] = visit => visit.Shop.OpenLinkAsync(visit.Browser, visit.Quote),
        ["POST checkout/recover/{token}: the link in a recovery email, pressed twice"] = async visit =>
        {
            var token = await visit.AbandonAsync();
            await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/recover/{token}");
            await visit.AmountsShouldBeQuotedAsync();
            await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/recover/{token}");
        },
        ["GET checkout/state"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Checkout}/state?countryCode=GB"),
        ["GET checkout/basket"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Checkout}/basket"),
        ["GET storefront/basket"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Storefront}/basket"),
        ["GET checkout/shipping-groups"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Checkout}/shipping-groups"),
        ["GET storefront/upsells"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Storefront}/upsells?location=Checkout"),
        ["GET checkout/payment-options"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Checkout}/payment-options"),
        ["GET checkout/express-config"] = visit => visit.AllowAsync(HttpMethod.Get, $"{Checkout}/express-config"),
        ["POST checkout/initialize: same address"] = visit => visit.InitializeAsync("SW1A 1AA"),
        ["POST checkout/initialize: new postcode"] = visit => visit.InitializeAsync("M1 1AE"),
        ["POST checkout/addresses: new address"] = visit => visit.SaveAddressAsync("9 New Road", "M1 1AE"),
        ["POST checkout/addresses: create an account"] = visit => visit.SaveAddressAsync("9 New Road", "M1 1AE", QuoteShop.MemberPassword),
        ["POST checkout/capture-address"] = visit => visit.AllowAsync(HttpMethod.Post, $"{Checkout}/capture-address", new
        {
            email = "typing@example.com", shippingAddress = visit.Shop.CreateAddress("9 New Road", "M1 1AE"), isPartial = true
        }),
        ["POST checkout/capture-email"] = visit => visit.AllowAsync(HttpMethod.Post, $"{Checkout}/capture-email", new { email = "typing@example.com" }),
        ["POST checkout/shipping: every option"] = async visit =>
        {
            foreach (var option in Enumerable.Range(0, 2))
            {
                await visit.Shop.ChooseShippingAsync(visit.Browser, option);
                await visit.AmountsShouldBeQuotedAsync();
            }
        },
        ["POST checkout/fulfillment-mode"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Checkout}/fulfillment-mode", new { fulfillmentMode = "pickup" }),
        ["POST checkout/payment-method"] = visit => visit.AllowAsync(HttpMethod.Post, $"{Checkout}/payment-method", new
        {
            providerAlias = Constants.PaymentProviders.Aliases.Manual, methodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder
        }),
        ["POST checkout/discount/apply"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Checkout}/discount/apply", new { code = visit.Shop.DiscountCode }),
        ["DELETE checkout/discount/{discountId:guid}"] = visit => visit.RefuseAsync(HttpMethod.Delete, $"{Checkout}/discount/{Guid.NewGuid()}"),
        ["POST checkout/promo-code/apply: discount code"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Checkout}/promo-code/apply", new { code = visit.Shop.DiscountCode }),
        ["GET discount/{code}: discount link"] = async visit =>
        {
            await visit.Shop.SendAsync(visit.Browser, HttpMethod.Get, $"/discount/{visit.Shop.DiscountCode}");
            await visit.InitializeAsync("SW1A 1AA");
        },
        ["POST checkout/gift-cards/check-balance, POST checkout/gift-cards/apply, DELETE checkout/gift-cards/{giftCardId:guid}"] = async visit =>
        {
            var code = await visit.Shop.CreateGiftCardAsync(50m);
            await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/gift-cards/check-balance", new { code });
            await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/gift-cards/apply", new { code });
            await visit.AmountsShouldBeQuotedAsync();
            var giftCardId = await visit.Shop.QueryAsync(db => Task.FromResult(db.GiftCards.Single(x => x.Code == code).Id));
            await visit.AllowAsync(HttpMethod.Delete, $"{Checkout}/gift-cards/{giftCardId}");
        },
        ["POST checkout/gift-cards/apply-store-credit, DELETE checkout/gift-cards/store-credit"] = async visit =>
        {
            await visit.SignInAsync();
            await visit.Shop.SendAsync(visit.Browser, HttpMethod.Post, $"{Checkout}/gift-cards/apply-store-credit", new { amount = 10m });
            await visit.AmountsShouldBeQuotedAsync();
            await visit.Shop.SendAsync(visit.Browser, HttpMethod.Delete, $"{Checkout}/gift-cards/store-credit");
        },
        ["POST checkout/notes"] = visit => visit.AllowAsync(HttpMethod.Post, $"{Checkout}/notes", new { customerNote = "Ring the bell" }),
        ["POST checkout/check-email"] = visit => visit.AllowAsync(HttpMethod.Post, $"{Checkout}/check-email", new { email = "buyer@example.com" }),
        ["POST checkout/sign-in, POST checkout/initialize"] = async visit =>
        {
            await visit.SignInAsync();
            await visit.AmountsShouldBeQuotedAsync();
            await visit.InitializeAsync("SW1A 1AA");
        },
        ["POST checkout/sign-in, POST checkout/sign-out"] = async visit =>
        {
            await visit.SignInAsync();
            await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/sign-out");
            (await visit.Shop.OpenLinkAsync(visit.Browser, visit.Quote)).ShouldNotBe(Guid.Empty);
        },
        ["POST storefront/basket/add"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Storefront}/basket/add", new { productId = visit.Shop.Machine.Id, quantity = 1 }),
        ["POST storefront/basket/update"] = async visit => await visit.RefuseAsync(HttpMethod.Post, $"{Storefront}/basket/update", new { lineItemId = await visit.GetLineIdAsync(), quantity = 9 }),
        ["DELETE storefront/basket/{lineItemId:guid}"] = async visit => await visit.RefuseAsync(HttpMethod.Delete, $"{Storefront}/basket/{await visit.GetLineIdAsync()}"),
        ["POST storefront/shipping/country"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Storefront}/shipping/country", new { countryCode = "FR" }),
        ["POST storefront/currency"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Storefront}/currency", new { currencyCode = "EUR" }),
        ["POST checkout/express/quote"] = async visit =>
        {
            var quote = await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/express/quote", new { countryCode = "GB", postalCode = "M1 1AE", townCity = "Manchester" });
            var quoted = visit.Quote.Amounts;
            (quote.GetProperty("shipping").GetDecimal(), quote.GetProperty("tax").GetDecimal(), quote.GetProperty("total").GetDecimal())
                .ShouldBe((quoted.Shipping, quoted.Tax, quoted.Total), quote.ToString());
            quote.GetProperty("shippingOptions").EnumerateArray().Select(x => x.GetProperty("amount").GetDecimal()).Distinct()
                .ShouldBe([quoted.Shipping]);
        },
        ["POST checkout/payment-session/check"] = visit => visit.Shop.SendAsync(visit.Browser, HttpMethod.Post, $"{Checkout}/payment-session/check", new { invoiceId = Guid.NewGuid() }),
        ["POST checkout/payment-session/hold/release"] = visit => visit.AllowAsync(HttpMethod.Post, $"{Checkout}/payment-session/hold/release"),
        ["POST checkout/pay"] = async visit =>
        {
            await visit.Shop.ChooseShippingAsync(visit.Browser);
            await visit.AllowAsync(HttpMethod.Post, $"{Checkout}/pay", new
            {
                providerAlias = Constants.PaymentProviders.Aliases.Manual,
                methodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
                returnUrl = "https://localhost/checkout/return",
                cancelUrl = "https://localhost/checkout/cancel",
                acceptedTerms = true
            });
        },
        ["POST checkout/process-saved-payment"] = async visit =>
        {
            await visit.SignInAsync();
            await visit.Shop.SendAsync(visit.Browser, HttpMethod.Post, $"{Checkout}/process-saved-payment", new { savedPaymentMethodId = Guid.NewGuid(), acceptedTerms = true });
        },
        ["POST checkout/complete-free-order"] = visit => visit.RefuseAsync(HttpMethod.Post, $"{Checkout}/complete-free-order", new { acceptedTerms = true })
    };

    /// <summary>Requests that cannot touch the basket of a quote, or that have their own test, with the reason.</summary>
    private static readonly Dictionary<string, string> NotWalked = new()
    {
        ["POST checkout/process-direct-payment"] = "Pays the order at the end of every walk",
        ["POST storefront/basket/clear"] = "Leaves the quote: see QuoteOwnCartHttpTests",
        ["POST checkout/order-lookup"] = "Finds a placed order",
        ["POST checkout/address-lookup/suggestions"] = "Only looks up addresses",
        ["POST checkout/address-lookup/resolve"] = "Only looks up addresses",
        ["POST checkout/credit-check"] = "Only reads the customer's credit",
        ["POST checkout/validate-password"] = "Only checks a password",
        ["POST checkout/forgot-password"] = "Only sends an email",
        ["POST checkout/validate-reset-token"] = "Only checks a token",
        ["POST checkout/reset-password"] = "Only changes a password",
        ["POST checkout/recover/unsubscribe"] = "Only changes an email preference",
        ["POST checkout/{invoiceId:guid}/pay"] = "Pays an invoice, not a basket",
        ["POST checkout/process-payment"] = "Pays the invoice that POST checkout/pay made",
        ["POST checkout/express"] = "Needs a wallet. Charges the amount of the invoice: see CheckoutExpressSecurityAndParityTests",
        ["POST checkout/express-payment-intent"] = "Needs a wallet: see CheckoutExpressSecurityAndParityTests",
        ["POST checkout/{providerAlias}/create-order"] = "Needs a wallet: see CheckoutExpressSecurityAndParityTests",
        ["POST checkout/{providerAlias}/capture-order"] = "Captures the order that create-order made",
        ["POST checkout/worldpay/apple-pay-validate"] = "Only talks to the gateway",
        ["POST checkout/paypal/patch-order"] = "Sends the amounts of POST checkout/express/quote to the gateway",
        ["POST checkout/worldpay/3ds-return"] = "Settles an invoice",
        ["POST checkout/opayo/3ds-return"] = "Settles an invoice",
        ["POST checkout/payment-session/vault"] = "Only decides whether a card is saved",
        ["POST checkout/payment-session/start"] = "Only for the checkout of an agent, which is never a quote",
        ["POST checkout/post-purchase/{invoiceId:guid}/preview"] = "Adds to a paid invoice",
        ["POST checkout/post-purchase/{invoiceId:guid}/add"] = "Adds to a paid invoice",
        ["POST checkout/post-purchase/{invoiceId:guid}/skip"] = "Adds to a paid invoice",
        ["POST storefront/custom-uploads"] = "Only stores a file",
        ["POST storefront/upsells/events"] = "Only counts views",
        ["POST checkout/log"] = "Only writes to the log",
        ["POST storefront/back-in-stock/subscribe"] = "Only an email subscription",
        ["POST storefront/back-in-stock/unsubscribe"] = "Only an email subscription",
        ["POST storefront/reviews"] = "Only a review",
        ["POST storefront/reviews/photos"] = "Only a review",
        ["POST storefront/reviews/{reviewId:guid}/vote"] = "Only a review",
        ["POST storefront/payment-methods/setup"] = "Only the customer's saved cards",
        ["POST storefront/payment-methods/confirm"] = "Only the customer's saved cards",
        ["POST storefront/payment-methods/{id:guid}/set-default"] = "Only the customer's saved cards",
        ["DELETE storefront/payment-methods/{id:guid}"] = "Only the customer's saved cards"
    };

    private readonly QuoteShop _shop = new(site);

    public static TheoryData<string> StepNames => [.. Steps.Keys];

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [MemberData(nameof(StepNames))]
    public async Task Quote_CostsWhatTheMerchantQuoted_WhateverTheShopperDoes(string step)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var visit = new Visit(_shop, browser, quote, await _shop.OpenLinkAsync(browser, quote));
        await visit.AmountsShouldBeQuotedAsync();

        await Steps[step](visit);

        await visit.AmountsShouldBeQuotedAsync();
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    [Fact]
    public async Task OrdinaryBasket_StillGetsThePromotionAndTheUpsell()
    {
        using var browser = site.CreateStorefrontClient();
        await _shop.PostOkAsync(browser, $"{Storefront}/basket/add", new { productId = _shop.Machine.Id, quantity = 1 });

        var basket = await _shop.SendAsync(browser, HttpMethod.Get, $"{Checkout}/basket");

        var lines = basket.Json.GetProperty("lineItems").EnumerateArray().ToList();
        lines.ShouldContain(x => x.GetProperty("sku").GetString() == _shop.Warranty.Sku, basket.Body);
        basket.Json.GetProperty("discount").GetDecimal().ShouldNotBe(0m, basket.Body);
    }

    [Fact]
    public void EveryRequestThatChangesSomething_IsWalkedOrHasAReason()
    {
        var routes = site.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .Where(x => x.ControllerTypeInfo.Assembly == typeof(Merchello.Controllers.CheckoutApiController).Assembly)
            .SelectMany(x => (x.ActionConstraints ?? []).OfType<Microsoft.AspNetCore.Mvc.ActionConstraints.HttpMethodActionConstraint>()
                .SelectMany(constraint => constraint.HttpMethods)
                .Select(method => (Method: method, Template: x.AttributeRouteInfo?.Template ?? string.Empty)))
            .Where(x => x.Method != "GET" &&
                        (x.Template.StartsWith("api/merchello/checkout/", StringComparison.Ordinal) ||
                         x.Template.StartsWith("api/merchello/storefront/", StringComparison.Ordinal)))
            .Select(x => $"{x.Method} {x.Template["api/merchello/".Length..]}")
            .Distinct()
            .ToList();
        routes.Count.ShouldBeGreaterThan(30);
        var walked = Steps.Keys.SelectMany(x => x.Split(", ")).Select(x => x.Split(": ")[0]).ToHashSet();

        routes.Where(x => !walked.Contains(x) && !NotWalked.ContainsKey(x)).ShouldBeEmpty(
            "Add a step to this test, or say why the request cannot change the price of a quote.");
        NotWalked.Keys.Except(routes).ShouldBeEmpty("These requests no longer exist.");
    }

    private sealed class Visit(QuoteShop shop, HttpClient browser, QuoteShop.Quote quote, Guid basketId)
    {
        public QuoteShop Shop => shop;

        public HttpClient Browser => browser;

        public QuoteShop.Quote Quote => quote;

        public async Task AmountsShouldBeQuotedAsync() =>
            QuoteShop.Amounts.Of(await shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);

        public Task<string> AbandonAsync() => shop.AbandonAsync(basketId);

        public async Task<JsonElement> AllowAsync(HttpMethod method, string url, object? body = null)
        {
            var answer = await shop.SendAsync(browser, method, url, body);
            answer.Status.ShouldBe(HttpStatusCode.OK, $"{url}: {answer.Body}");
            return answer.Json;
        }

        public async Task RefuseAsync(HttpMethod method, string url, object? body = null)
        {
            var answer = await shop.SendAsync(browser, method, url, body);
            answer.Status.ShouldBe(HttpStatusCode.BadRequest, $"{url}: {answer.Body}");
        }

        public async Task InitializeAsync(string postalCode)
        {
            var initialized = await AllowAsync(HttpMethod.Post, $"{Checkout}/initialize", new { countryCode = "GB", postalCode, autoSelectShipping = true });
            initialized.GetProperty("success").GetBoolean().ShouldBeTrue(initialized.ToString());
            initialized.GetProperty("shippingGroups").GetArrayLength().ShouldBe(1, initialized.ToString());
        }

        public Task SaveAddressAsync(string street, string postalCode, string? password = null)
        {
            var address = shop.CreateAddress(street, postalCode);
            address.Email = password == null ? address.Email : $"new-{Guid.NewGuid():N}@example.com";
            return AllowAsync(HttpMethod.Post, $"{Checkout}/addresses", new
            {
                email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true, password
            });
        }

        public async Task SignInAsync() => await shop.SignInAsync(browser, await shop.CreateMemberAsync());

        public async Task<Guid> GetLineIdAsync() =>
            (await shop.GetBasketAsync(basketId)).LineItems.First(x => x.LineItemType == LineItemType.Product).Id;
    }
}
