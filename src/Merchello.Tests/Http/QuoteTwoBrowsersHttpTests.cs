using System.Net;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Shipping.Extensions;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// One quote that is open in two browsers, for example through a recovery link. Each buyer pays what their own page
/// showed, for their own address, or is told the new total first.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteTwoBrowsersHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Checkout = "/api/merchello/checkout";
    private const string PurchaseOrder = Constants.PaymentProviders.Aliases.PurchaseOrder;
    private const string TotalChanged = "checkout.totalChangedPayAgain";

    private readonly QuoteShop _shop = new(site);

    public static TheoryData<int> Journeys => [.. Enumerable.Range(1, 40)];

    public Task InitializeAsync() => _shop.OpenAsync();

    public async Task DisposeAsync()
    {
        await _shop.SetPurchaseOrderFeeAsync(0m);
        await _shop.CloseAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // The other browser also left an unpaid order behind
    public async Task OtherBrowserMovesTheOrder_ThisOneIsChargedWhatItShowed(bool hasUnpaidOrder)
    {
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        var (_, basketId) = await OpenInBothAsync(first, second);
        await _shop.DeliverToAsync(first, _shop.CreateWelshAddress());
        await _shop.ChooseShippingAsync(first);
        await _shop.ChoosePaymentMethodAsync(first, PurchaseOrder);
        var shown = Page.Of(await _shop.GetStateAsync(first));

        await _shop.DeliverToAsync(second, _shop.CreateNorthernIrishAddress());
        if (hasUnpaidOrder)
        {
            await _shop.PlaceUnpaidOrderAsync(second, basketId);
        }

        var paid = await _shop.TryPayAsync(first);

        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        Page.Of(await _shop.GetInvoiceAsync(paid.Json)).ShouldBe(shown);
        (await _shop.GetOrdersAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task ReloadingThePage_ShowsThisBrowsersOwnOrder()
    {
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        await OpenInBothAsync(first, second);
        await _shop.DeliverToAsync(first, _shop.CreateWelshAddress());
        await _shop.ChooseShippingAsync(first, option: 1);
        var shown = Page.Of(await _shop.GetStateAsync(first));

        await _shop.DeliverToAsync(second, _shop.CreateNorthernIrishAddress());
        await _shop.LoadPageAsync(first);

        Page.Of(await _shop.GetStateAsync(first)).ShouldBe(shown);
    }

    /// <summary>Each step saves the basket, which holds the address and the payment method of the other browser.</summary>
    [Theory]
    [InlineData("contact details")]
    [InlineData("addresses")]
    [InlineData("shipping")]
    [InlineData("initialize")]
    public async Task EveryStep_AnswersWithThisBrowsersOwnOrder(string step)
    {
        await _shop.SetPurchaseOrderFeeAsync(3m);
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        await OpenInBothAsync(first, second);
        var address = _shop.CreateWelshAddress();
        await _shop.DeliverToAsync(first, address);
        await _shop.ChooseShippingAsync(first);
        await _shop.ChoosePaymentMethodAsync(first, PurchaseOrder);
        var state = await _shop.GetStateAsync(first);
        var shown = Page.Of(state);
        await _shop.DeliverToAsync(second, _shop.CreateNorthernIrishAddress());
        await _shop.ChoosePaymentMethodAsync(second, Constants.PaymentProviders.Aliases.Manual);

        var answer = step switch
        {
            "contact details" => await _shop.PostOkAsync(first, $"{Checkout}/capture-address", new { email = "other@example.com", shippingSameAsBilling = true }),
            "addresses" => await _shop.PostOkAsync(first, $"{Checkout}/addresses", new
            {
                email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true
            }),
            "shipping" => await _shop.PostOkAsync(first, $"{Checkout}/shipping", new { selections = state.GetProperty("selectedShippingOptions") }),
            _ => await _shop.PostOkAsync(first, $"{Checkout}/initialize", new { countryCode = "GB", regionCode = "WLS", autoSelectShipping = true })
        };

        if (answer.TryGetProperty("basket", out var basket))
        {
            basket.GetProperty("displayTotal").GetDecimal().ShouldBe(shown.Total);
            basket.GetProperty("displayTax").GetDecimal().ShouldBe(shown.Tax);
        }
        else
        {
            step.ShouldBe("contact details", "the page shows the answer of the other steps");
        }

        var after = await _shop.GetStateAsync(first);
        Page.Of(after).ShouldBe(shown);
        after.GetProperty("shippingAddress").GetProperty("addressOne").GetString().ShouldBe(address.AddressOne);
    }

    /// <summary>
    /// The session ends long before the cookie of the basket. The page then shows the address in the basket, and that is
    /// the address of this buyer from then on.
    /// </summary>
    [Fact]
    public async Task BuyerWhoComesBackAfterTheSessionEnded_GetsTheOrderWhereTheirPageSaid()
    {
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        var basketId = await _shop.OpenLinkAsync(first, await _shop.CreateQuoteAsync());
        second.DefaultRequestHeaders.Add("Cookie", $"{Constants.Cookies.BasketId}={basketId}");
        var shown = (await _shop.GetStateAsync(second)).GetProperty("shippingAddress").GetProperty("addressOne").GetString();

        // Nothing but the street tells the two orders apart
        await _shop.DeliverToAsync(first, _shop.CreateAddress("9 New Road", "M1 1AE"));

        var invoice = await _shop.PayAsync(second);
        invoice.ShippingAddress.AddressOne.ShouldBe(shown);
        shown.ShouldBe("1 High Street");
    }

    [Fact]
    public async Task TaxRateChangesInTheShop_PayIsRefusedOnce_WithTheNewTotal()
    {
        using var browser = site.CreateStorefrontClient();
        using var other = site.CreateStorefrontClient();
        await OpenInBothAsync(browser, other);
        await _shop.DeliverToAsync(browser, _shop.CreateWelshAddress());
        await _shop.ChooseShippingAsync(browser);
        var before = Page.Of(await _shop.GetStateAsync(browser));
        await _shop.DeliverToAsync(other, _shop.CreateNorthernIrishAddress());
        await _shop.ChangeTaxRateAsync("WLS", 15m);

        var refused = await _shop.TryPayAsync(browser);

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        refused.Json.GetProperty("errorMessageKey").GetString().ShouldBe(TotalChanged);
        (await _shop.GetOrdersAsync()).ShouldBeEmpty();
        var after = Page.Of(await _shop.GetStateAsync(browser));
        after.Total.ShouldBeGreaterThan(before.Total);
        refused.Json.GetProperty("errorMessage").GetString()!.ShouldContain(after.Total.ToString("N2"));
        var paid = await _shop.TryPayAsync(browser);
        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        Page.Of(await _shop.GetInvoiceAsync(paid.Json)).ShouldBe(after);
    }

    [Fact]
    public async Task PaymentMethodWithAFee_ThatThePageDidNotShow_IsRefusedOnce()
    {
        await _shop.SetPurchaseOrderFeeAsync(3m);
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.ChooseShippingAsync(browser);
        Page.Of(await _shop.GetStateAsync(browser)).Total.ShouldBe(quote.Amounts.Total);

        var refused = await _shop.TryPayAsync(browser);

        refused.Json.GetProperty("errorMessageKey").GetString().ShouldBe(TotalChanged, refused.Body);
        var shown = Page.Of(await _shop.GetStateAsync(browser));
        shown.Total.ShouldBeGreaterThan(quote.Amounts.Total);
        Page.Of(await _shop.GetInvoiceAsync((await _shop.TryPayAsync(browser)).Json)).ShouldBe(shown);
    }

    [Fact]
    public async Task OtherBrowserPicksAnotherPaymentMethod_ThisOneKeepsItsFee_AndIsNotRefused()
    {
        await _shop.SetPurchaseOrderFeeAsync(3m);
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        var (quote, _) = await OpenInBothAsync(first, second);
        await _shop.ChooseShippingAsync(first);
        await _shop.ChoosePaymentMethodAsync(first, PurchaseOrder);
        var shown = Page.Of(await _shop.GetStateAsync(first));
        shown.Total.ShouldBeGreaterThan(quote.Amounts.Total);

        await _shop.ChoosePaymentMethodAsync(second, Constants.PaymentProviders.Aliases.Manual);

        Page.Of(await _shop.GetStateAsync(first)).ShouldBe(shown);
        Page.Of(await _shop.PayAsync(first)).ShouldBe(shown);
    }

    /// <summary>
    /// Two buyers change address, delivery and payment method, reload, reopen and leave unpaid orders, in any order. Then
    /// one pays: exactly what that browser showed last.
    /// </summary>
    [Theory]
    [MemberData(nameof(Journeys))]
    public async Task RandomJourney_ChargesWhatTheBuyersOwnPageShowed(int seed)
    {
        var random = new Random(seed * 7919);
        await _shop.SetPurchaseOrderFeeAsync(random.Next(2) == 0 ? 3m : 0m);
        using var first = site.CreateStorefrontClient();
        using var second = site.CreateStorefrontClient();
        var hasTypedRates = random.Next(2) == 0;
        var (quote, basketId) = await OpenInBothAsync(first, second, hasTypedRates ? 7.5m : null);
        var buyers = new[] { new Buyer(first), new Buyer(second) };
        foreach (var buyer in buyers)
        {
            await buyer.LookAsync(_shop);
        }

        var steps = new List<string>();
        for (var i = 0; i < 9; i++)
        {
            var buyer = buyers[random.Next(2)];
            var step = random.Next(8);
            steps.Add($"{(buyer == buyers[0] ? "first" : "second")} {step}");
            switch (step)
            {
                case 0: await buyer.DeliverToAsync(_shop, _shop.CreateWelshAddress()); break;
                case 1: await buyer.DeliverToAsync(_shop, _shop.CreateNorthernIrishAddress()); break;
                case 2: await buyer.DeliverToAsync(_shop, _shop.CreateAddress("9 New Road", "M1 1AE")); break;
                case 3: await buyer.ChooseShippingAsync(_shop, random.Next(2)); break;
                case 4:
                    await _shop.ChoosePaymentMethodAsync(buyer.Browser, random.Next(2) == 0 ? PurchaseOrder : Constants.PaymentProviders.Aliases.Manual);
                    break;
                case 5: await _shop.OpenLinkAsync(buyer.Browser, quote); break;
                case 6: await _shop.LoadPageAsync(buyer.Browser); break;
                default: await _shop.PlaceUnpaidOrderAsync(buyer.Browser, basketId); break;
            }

            if (step != 7)
            {
                await buyer.LookAsync(_shop);
            }

            if (random.Next(6) == 0)
            {
                await _shop.ChangeTaxRateAsync("WLS", random.Next(1, 25));
                steps.Add("Welsh tax rate changes");
            }
        }

        var payer = buyers[random.Next(2)];
        if (payer.Page!.Option == null)
        {
            await payer.ChooseShippingAsync(_shop, 0);
            await payer.LookAsync(_shop);
        }

        var what = string.Join(", ", steps);
        var paid = await _shop.TryPayAsync(payer.Browser);
        if (paid.Status != HttpStatusCode.OK)
        {
            paid.Json.GetProperty("errorMessageKey").GetString().ShouldBe(TotalChanged, $"{what}: {paid.Body}");
            var before = payer.Page;
            await payer.LookAsync(_shop);
            payer.Page.Total.ShouldNotBe(before.Total, what);
            paid = await _shop.TryPayAsync(payer.Browser);
        }

        paid.Status.ShouldBe(HttpStatusCode.OK, $"{what}: {paid.Body}");
        var invoice = await _shop.GetInvoiceAsync(paid.Json);
        Page.Of(invoice).ShouldBe(payer.Page, what);
        payer.PostalCode.ShouldBe(invoice.ShippingAddress.PostalCode, what);
        var orders = await _shop.GetOrdersAsync();
        orders.Count.ShouldBe(1, what);
        orders[0].Id.ShouldBe(invoice.Id, what);
        if (invoice.ShippingAddress.CountyState?.RegionCode == null && (invoice.PaymentFee ?? 0m) == 0m)
        {
            QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts, what);
        }

        var other = await _shop.TryPayAsync((payer == buyers[0] ? buyers[1] : buyers[0]).Browser);
        other.Status.ShouldNotBe(HttpStatusCode.OK, $"{what}: the quote is paid. {other.Body}");
        (await _shop.GetOrdersAsync()).Count.ShouldBe(1, what);
    }

    private async Task<(QuoteShop.Quote Quote, Guid BasketId)> OpenInBothAsync(HttpClient first, HttpClient second, decimal? typedRate = null)
    {
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.LineItems.ForEach(line =>
        {
            line.TaxRate = typedRate;
            line.IsManualTaxRateOverride = typedRate != null;
        }));
        var basketId = await _shop.OpenLinkAsync(first, quote);
        (await _shop.RecoverAsync(second, await _shop.AbandonAsync(basketId))).ShouldBe(basketId);
        return (quote, basketId);
    }

    /// <summary>What a checkout page shows, or what an invoice charges.</summary>
    private sealed record Page(decimal Total, decimal Tax, decimal Shipping, string? Region, string? Option)
    {
        public static Page Of(JsonElement state)
        {
            var basket = state.GetProperty("basket");
            return new Page(
                basket.GetProperty("displayTotal").GetDecimal(),
                basket.GetProperty("displayTax").GetDecimal(),
                basket.GetProperty("displayShipping").GetDecimal(),
                state.GetProperty("shippingAddress").GetProperty("regionCode").GetString(),
                state.GetProperty("shippingGroups").EnumerateArray().Single().GetProperty("selectedShippingOptionId").GetString());
        }

        public static Page Of(Invoice invoice) => new(
            invoice.Total,
            invoice.Tax,
            invoice.Orders!.Sum(x => x.ShippingCost),
            invoice.ShippingAddress.CountyState?.RegionCode,
            SelectionKeyExtensions.ForShippingOption(invoice.Orders!.Single().ShippingOptionId));
    }

    private sealed class Buyer(HttpClient browser)
    {
        public HttpClient Browser => browser;

        public Page? Page { get; private set; }

        /// <summary>The postcode this buyer typed, or the one of the quote.</summary>
        public string PostalCode { get; private set; } = "SW1A 1AA";

        public async Task LookAsync(QuoteShop shop) => Page = Page.Of(await shop.GetStateAsync(browser));

        public async Task DeliverToAsync(QuoteShop shop, AddressDto address)
        {
            await shop.DeliverToAsync(browser, address);
            PostalCode = address.PostalCode!;
        }

        public async Task ChooseShippingAsync(QuoteShop shop, int option)
        {
            var state = await shop.GetStateAsync(browser);
            await shop.PostOkAsync(browser, $"{Checkout}/shipping", new
            {
                selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
                    group => group.GetProperty("groupId").GetString()!,
                    group => group.GetProperty("shippingOptions")[option].GetProperty("selectionKey").GetString()!)
            });
        }
    }
}
