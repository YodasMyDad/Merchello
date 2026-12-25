using System.Net;
using System.Text.Json;
using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The tax of a quote in checkout: as quoted where the quote was made for, and the shop's own tax anywhere else.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteTaxHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task DeliveryToARegionWithAnotherTaxRate_ShowsTheNewTax_AndIsPaidAsShown()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);

        var shown = (await _shop.DeliverToAsync(browser, _shop.CreateNorthernIrishAddress())).GetProperty("basket");

        var tax = shown.GetProperty("displayTax").GetDecimal();
        tax.ShouldBeLessThan(quote.Amounts.Tax);
        shown.GetProperty("displayTotal").GetDecimal().ShouldBe(quote.Amounts.Total - quote.Amounts.Tax + tax);
        shown.GetProperty("formattedChangedQuoteTax").GetString().ShouldNotBeNull().ShouldEndWith($"{tax:0.00}");
        var invoice = await _shop.PayAsync(browser);
        QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts with { Tax = tax, Total = quote.Amounts.Total - quote.Amounts.Tax + tax });
        var notes = await _shop.QueryAsync(db => db.Invoices.AsNoTracking().Where(x => x.Id == invoice.Id).Select(x => x.Notes).SingleAsync());
        notes.ShouldContain(x => x.Description!.Contains("NIR") && !x.VisibleToCustomer);
    }

    [Fact]
    public async Task GoingBackToTheQuotedRegion_BringsTheQuoteBack()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateNorthernIrishAddress());

        var shown = (await _shop.DeliverToAsync(browser, _shop.CreateAddress("9 New Road", "M1 1AE"))).GetProperty("basket");

        shown.GetProperty("formattedChangedQuoteTax").ValueKind.ShouldBe(JsonValueKind.Null);
        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    [Fact]
    public async Task RegionThatStaffLeftOut_IsTaxedAsQuoted_WhenTheShopTaxesItTheSame()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft =>
        {
            foreach (var line in draft.LineItems)
            {
                line.TaxRate = 7.5m;
                line.IsManualTaxRateOverride = true;
            }
        });
        await _shop.OpenLinkAsync(browser, quote);
        var address = _shop.CreateAddress();
        address.RegionCode = "ENG";
        address.CountyState = "England";

        var shown = (await _shop.DeliverToAsync(browser, address)).GetProperty("basket");

        shown.GetProperty("displayTotal").GetDecimal().ShouldBe(quote.Amounts.Total);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    /// <summary>
    /// A payment that was started for one destination cannot be finished at its tax after the address moved to another.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OrderThatWasStartedForAnotherRegion_IsNotCharged_AndTheBuyerCanStillPay(bool startsInTheOtherRegion)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var quoted = _shop.CreateAddress();
        var other = _shop.CreateNorthernIrishAddress();
        other.PostalCode = quoted.PostalCode;
        await _shop.DeliverToAsync(browser, startsInTheOtherRegion ? other : quoted);
        await _shop.ChooseShippingAsync(browser);
        var started = await _shop.PlaceUnpaidOrderAsync(browser, basketId);
        var shown = (await _shop.DeliverToAsync(browser, startsInTheOtherRegion ? quoted : other)).GetProperty("basket");
        await _shop.ChooseShippingAsync(browser);

        var refused = await _shop.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", new
        {
            invoiceId = started,
            providerAlias = Constants.PaymentProviders.Aliases.Manual,
            methodAlias = Constants.PaymentProviders.Aliases.PurchaseOrder,
            formData = new Dictionary<string, string> { [Constants.FormFields.PurchaseOrderNumber] = "PO-1" },
            acceptedTerms = true
        });

        refused.Status.ShouldBe(HttpStatusCode.BadRequest, refused.Body);
        var invoice = await _shop.PayAsync(browser);
        invoice.Tax.ShouldBe(shown.GetProperty("displayTax").GetDecimal());
        invoice.Total.ShouldBe(shown.GetProperty("displayTotal").GetDecimal());
    }

    [Theory]
    [InlineData("exempt")]
    [InlineData("own rate")]
    [InlineData("not taxable")]
    public async Task TaxSetByTheMerchant_IsKept_AndCanBePaid(string tax)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft =>
        {
            draft.TaxExempt = tax == "exempt";
            foreach (var line in draft.LineItems)
            {
                line.IsTaxable = tax != "not taxable";
                line.TaxRate = tax == "own rate" ? 7.5m : null;
                line.IsManualTaxRateOverride = tax == "own rate";
            }
        });
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress("9 New Road", "M1 1AE"));

        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    [Fact]
    public async Task ExemptQuote_StaysExempt_InAnotherRegion()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft => draft.TaxExempt = true);
        await _shop.OpenLinkAsync(browser, quote);

        var shown = (await _shop.DeliverToAsync(browser, _shop.CreateNorthernIrishAddress())).GetProperty("basket");

        shown.GetProperty("displayTotal").GetDecimal().ShouldBe(quote.Amounts.Total);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }
}
