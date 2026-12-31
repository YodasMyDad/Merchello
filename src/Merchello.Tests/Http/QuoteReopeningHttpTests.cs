using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.DraftOrders.Models;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A buyer who opens the payment link again goes on with what they entered. When staff changed the quote in between, the
/// link has the new quote, and still what the buyer entered.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteReopeningHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Checkout = "/api/merchello/checkout";

    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData("the link")]
    [InlineData("the link and the page")]
    [InlineData("the page")]
    [InlineData("a second tab")]
    [InlineData("an unpaid order")]
    public async Task EverythingTheBuyerEntered_Survives(string opens)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var billing = _shop.CreateAddress("7 Office Park", "EC1A 1BB");
        (billing.Name, billing.Phone) = ("Another Buyer", "02011111111");
        var delivery = _shop.CreateNorthernIrishAddress();
        await _shop.PostOkAsync(browser, $"{Checkout}/initialize", new { countryCode = "GB", regionCode = "NIR", autoSelectShipping = true });
        await _shop.PostOkAsync(browser, $"{Checkout}/addresses", new
        {
            email = billing.Email, billingAddress = billing, shippingAddress = delivery, shippingSameAsBilling = false, acceptsMarketing = true
        });
        await _shop.ChooseShippingAsync(browser, option: 1);
        var before = Describe(await _shop.GetStateAsync(browser));

        if (opens == "an unpaid order")
        {
            await _shop.PlaceUnpaidOrderAsync(browser, basketId);
        }

        if (opens != "the page")
        {
            await _shop.OpenLinkAsync(browser, quote);
        }

        if (opens is "a second tab")
        {
            await _shop.LoadPageAsync(browser);
            await _shop.OpenLinkAsync(browser, quote);
        }

        if (opens != "the link")
        {
            await _shop.LoadPageAsync(browser);
        }

        var state = await _shop.GetStateAsync(browser);
        Describe(state).ShouldBe(before);
        var paid = await _shop.TryPayAsync(browser);
        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        var invoice = await _shop.GetInvoiceAsync(paid.Json);
        invoice.Total.ShouldBe(state.GetProperty("basket").GetProperty("displayTotal").GetDecimal());
        (invoice.BillingAddress.PostalCode, invoice.BillingAddress.Name, invoice.BillingAddress.Phone).ShouldBe((billing.PostalCode, billing.Name, billing.Phone));
        (invoice.ShippingAddress.PostalCode, invoice.ShippingAddress.CountyState?.RegionCode).ShouldBe((delivery.PostalCode, "NIR"));
        (await _shop.GetOrdersAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task AnotherDeliveryAddressInTheQuotedCountry_Stays_AtTheQuotedPrice()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress("9 Building Site", "M1 1AE"), billing: _shop.CreateAddress());

        await _shop.OpenLinkAsync(browser, quote);
        var invoice = await _shop.PayAsync(browser);

        QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts);
        invoice.ShippingAddress.PostalCode.ShouldBe("M1 1AE");
        invoice.BillingAddress.PostalCode.ShouldBe(_shop.CreateAddress().PostalCode);
    }

    [Fact]
    public async Task StaffChangeThePrice_TheLinkHasTheNewPrice_AndTheAddressTheBuyerTyped()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateNorthernIrishAddress(), billing: _shop.CreateAddress("7 Office Park", "EC1A 1BB"));
        await _shop.ChooseShippingAsync(browser);
        var changed = await _shop.ChangeQuoteAsync(quote, draft => draft.LineItems[0].UnitPrice += 100m);
        (await PayUnseenAsync(browser)).ShouldContain("reload your payment link");

        await _shop.OpenLinkAsync(browser, quote);
        var state = await _shop.GetStateAsync(browser);
        var invoice = await _shop.PayAsync(browser);

        state.GetProperty("shippingSameAsBilling").GetBoolean().ShouldBeFalse();
        invoice.Total.ShouldBe(state.GetProperty("basket").GetProperty("displayTotal").GetDecimal());
        (invoice.Total - invoice.Tax).ShouldBe(changed.Total - changed.Tax);
        (invoice.ShippingAddress.PostalCode, invoice.BillingAddress.PostalCode).ShouldBe(("BT1 1DA", "EC1A 1BB"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaffCorrectTheRegion_TheLinkHasTheNewQuote_AndTheOldTotalIsNotCharged(bool hasTypedRates)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.LineItems.ForEach(line =>
        {
            line.TaxRate = hasTypedRates ? 7.5m : null;
            line.IsManualTaxRateOverride = hasTypedRates;
        }));
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.ChooseShippingAsync(browser);
        var changed = await _shop.ChangeQuoteAsync(quote, draft => draft.BillingAddress = _shop.CreateNorthernIrishAddress());
        (await PayUnseenAsync(browser)).ShouldContain("reload your payment link");

        await _shop.OpenLinkAsync(browser, quote);
        var state = await _shop.GetStateAsync(browser);
        var invoice = await _shop.PayAsync(browser);

        state.GetProperty("shippingAddress").GetProperty("regionCode").GetString().ShouldBe("NIR", "the address staff put in the draft");
        state.GetProperty("basket").GetProperty("displayTotal").GetDecimal().ShouldBe(changed.Total);
        QuoteShop.Amounts.Of(invoice).ShouldBe(changed);
        invoice.ShippingAddress.PostalCode.ShouldBe("BT1 1DA");
    }

    [Fact]
    public async Task StaffChangeOnlyTheStreet_ItIsTheAddressOfTheOrder_AndTheQuoteStays()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.ChangeQuoteAsync(quote, draft => draft.BillingAddress = _shop.CreateAddress("2 Low Street", "SW1A 2BB"));

        await _shop.OpenLinkAsync(browser, quote);
        var invoice = await _shop.PayAsync(browser);

        QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts);
        (invoice.BillingAddress.PostalCode, invoice.ShippingAddress.PostalCode).ShouldBe(("SW1A 2BB", "SW1A 2BB"));
    }

    /// <summary>The change of staff counts once. What the buyer types after seeing it is newer.</summary>
    [Fact]
    public async Task AddressTypedAfterStaffChangedTheStreet_Stays()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.ChangeQuoteAsync(quote, draft => draft.BillingAddress = _shop.CreateAddress("2 Low Street", "SW1A 2BB"));
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress("9 Building Site", "M1 1AE"));

        await _shop.OpenLinkAsync(browser, quote);

        (await _shop.PayAsync(browser)).ShippingAddress.PostalCode.ShouldBe("M1 1AE");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SameAsBilling_StaysAsTheBuyerSetIt(bool isSame)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        var address = _shop.CreateAddress("9 New Road", "M1 1AE");
        await _shop.DeliverToAsync(browser, address, billing: isSame ? null : address);

        await _shop.OpenLinkAsync(browser, quote);

        (await _shop.GetStateAsync(browser)).GetProperty("shippingSameAsBilling").GetBoolean().ShouldBe(isSame);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinkOpenedBeforeTheUpgrade_CanStillBePaid(bool opensAgain)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var old = await GiveOldFingerprintAsync(quote, basketId);

        if (opensAgain)
        {
            (await _shop.OpenLinkAsync(browser, quote)).ShouldBe(basketId, "the quote did not change");
        }

        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
        old.ShouldNotStartWith("2-");
    }

    [Fact]
    public async Task LinkOpenedBeforeTheUpgrade_CannotBePaidAfterStaffChangedThePrice()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await GiveOldFingerprintAsync(quote, await _shop.OpenLinkAsync(browser, quote));
        await _shop.ChooseShippingAsync(browser);
        var changed = await _shop.ChangeQuoteAsync(quote, draft => draft.LineItems[0].UnitPrice += 100m);

        (await PayUnseenAsync(browser)).ShouldContain("reload your payment link");

        await _shop.OpenLinkAsync(browser, quote);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(changed);
    }

    /// <summary>Its tax rates are typed, so the amounts stay the same. Only the new fingerprint knows the region.</summary>
    [Fact]
    public async Task LinkOpenedBeforeTheUpgrade_KnowsTheRegionAfterTheNextStep()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.LineItems.ForEach(line =>
        {
            line.TaxRate = 7.5m;
            line.IsManualTaxRateOverride = true;
        }));
        await GiveOldFingerprintAsync(quote, await _shop.OpenLinkAsync(browser, quote));
        await _shop.LoadPageAsync(browser);
        await _shop.ChooseShippingAsync(browser);
        await _shop.ChangeQuoteAsync(quote, draft => draft.BillingAddress = _shop.CreateNorthernIrishAddress());

        (await PayUnseenAsync(browser)).ShouldContain("reload your payment link");
    }

    /// <summary>Presses Pay on a page that was loaded before the change.</summary>
    /// <returns>Why it was refused.</returns>
    private async Task<string> PayUnseenAsync(HttpClient browser)
    {
        var refused = await _shop.TryPayAsync(browser);
        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        (await _shop.GetOrdersAsync()).ShouldBeEmpty();
        return refused.Body;
    }

    /// <summary>Gives the basket the fingerprint that version 2.14.2 made, without the terms it did not have.</summary>
    private Task<string> GiveOldFingerprintAsync(QuoteShop.Quote quote, Guid basketId) => _shop.QueryAsync(async db =>
    {
        var draft = await db.DraftOrders.AsNoTracking().Include(x => x.LineItems).SingleAsync(x => x.Id == quote.Id);
        var basket = await db.Baskets.SingleAsync(x => x.Id == basketId);
        var data = basket.GetProtectedExtendedData();
        data.Remove("DraftQuote").ShouldBeTrue();
        var old = ComputeFingerprintOfVersion2142(draft);
        data[Constants.ExtendedDataKeys.DraftOrderQuoteRevision] = old;
        basket.SetProtectedExtendedData(data);
        await db.SaveChangesAsync();
        return old;
    });

    private static string ComputeFingerprintOfVersion2142(DraftOrder draft)
    {
        var text = new StringBuilder(string.Create(CultureInfo.InvariantCulture,
            $"{draft.Id:N}|{draft.CurrencyCode}|{(draft.TaxExempt ? 1 : 0)}|{draft.ShippingAmount:G29}|{draft.DiscountAmount:G29}|" +
            $"{draft.SubTotal:G29}|{draft.Tax:G29}|{draft.Total:G29}|{draft.SelectedShippingOptionId:N}"));
        foreach (var line in draft.LineItems.OrderBy(x => x.SortOrder))
        {
            text.Append(CultureInfo.InvariantCulture,
                $"\n{line.ProductId:N}|{line.Sku}|{line.Name}|{line.Quantity}|{line.UnitPrice:G29}|{(line.IsTaxable ? 1 : 0)}|{line.TaxRate:G29}|{(int)line.LineItemType}");
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }

    private static string Describe(JsonElement state) => string.Join('\n', new[]
    {
        "billingAddress", "shippingAddress", "shippingSameAsBilling", "email", "acceptsMarketing"
    }.Select(name => $"{name}: {state.GetProperty(name).GetRawText()}")
        .Append($"delivery: {state.GetProperty("shippingGroups")[0].GetProperty("selectedShippingOptionId").GetRawText()}")
        .Append($"total: {state.GetProperty("basket").GetProperty("displayTotal").GetRawText()}"));
}
