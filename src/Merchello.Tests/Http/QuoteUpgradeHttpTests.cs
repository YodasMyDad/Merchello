using System.Globalization;
using System.Net;
using Merchello.Core;
using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Baskets that version 2.14.2 left in the database.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteUpgradeHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task QuoteThatHasAPromotionInIt_CostsTheQuotedPriceAgain()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await _shop.QueryAsync(async db =>
        {
            var basket = await db.Baskets.SingleAsync(x => x.Id == basketId);
            basket.LineItems.Add(new LineItem
            {
                Id = Guid.NewGuid(), LineItemType = LineItemType.Discount, Name = "Automatic 10%", Sku = "AUTO", Amount = -105.01m, Quantity = 1,
                ExtendedData = new() { [Constants.ExtendedDataKeys.DiscountId] = Guid.NewGuid().ToString() }
            });
            db.Entry(basket).Property(x => x.LineItems).IsModified = true;
            return await db.SaveChangesAsync();
        });

        await _shop.PostOkAsync(browser, "/api/merchello/checkout/initialize", new { countryCode = "GB", postalCode = "SW1A 1AA" });

        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    /// <summary>
    /// A page of 2.14.2 was open during the upgrade. It shows the total it had, with a promotion in it or without, and it
    /// sends the address before it pays.
    /// </summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task PageOpenDuringTheUpgrade_DoesNotPayMoreThanItShowed(bool hasPromotion, bool sendsAddress)
    {
        using var browser = site.CreateStorefrontClient();
        // Only bespoke items, so there is no delivery to choose
        var quote = await _shop.CreateQuoteAsync(change: draft => (draft.LineItems, draft.DiscountAmount) = ([draft.LineItems[1]], 9m));
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await MakeOldBasketAsync(basketId, hasPromotion);
        if (sendsAddress)
        {
            await SendAddressAsync(browser);
        }

        var paid = await _shop.TryPayAsync(browser);
        if (hasPromotion)
        {
            paid.Status.ShouldBe(HttpStatusCode.BadRequest, paid.Body);
            paid.Json.GetProperty("errorMessageKey").GetString().ShouldBe("checkout.totalChangedPayAgain");
            paid.Json.GetProperty("errorMessage").GetString()!.ShouldContain(quote.Amounts.Total.ToString("N2", CultureInfo.InvariantCulture));
            (await _shop.GetOrdersAsync()).ShouldBeEmpty();
            await SendAddressAsync(browser);
            paid = await _shop.TryPayAsync(browser);
        }

        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        QuoteShop.Amounts.Of(await _shop.GetInvoiceAsync(paid.Json)).ShouldBe(quote.Amounts);
    }

    [Fact]
    public async Task PageLoadedAfterTheUpgrade_IsNotRefused()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await MakeOldBasketAsync(await _shop.OpenLinkAsync(browser, quote), hasPromotion: true);

        await _shop.LoadPageAsync(browser);

        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    /// <summary>Another browser opens the recovery link after the upgrade. That does not tell the old page anything.</summary>
    [Fact]
    public async Task PageOpenDuringTheUpgrade_IsRefused_AlsoAfterAnotherBrowserLoadedTheQuote()
    {
        using var browser = site.CreateStorefrontClient();
        using var otherBrowser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        var token = await _shop.AbandonAsync(basketId);
        await MakeOldBasketAsync(basketId, hasPromotion: true);
        await _shop.RecoverAsync(otherBrowser, token);
        await _shop.DeliverToAsync(otherBrowser, _shop.CreateAddress("7 Other Street"));

        await SendAddressAsync(browser);
        var paid = await _shop.TryPayAsync(browser);

        paid.Status.ShouldBe(HttpStatusCode.BadRequest, paid.Body);
        (await _shop.GetOrdersAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task OrdinaryBasketWithQuotedPrices_GetsTheStorePrices()
    {
        using var browser = site.CreateStorefrontClient();
        var basketId = await _shop.OpenLinkAsync(browser, await _shop.CreateQuoteAsync());
        await _shop.QueryAsync(db => db.Baskets.Where(x => x.Id == basketId)
            .ExecuteUpdateAsync(x => x.SetProperty(b => b.ProtectedExtendedDataJson, (string?)null)));

        await browser.GetAsync("/api/merchello/checkout/basket");

        var lines = (await _shop.GetBasketAsync(basketId)).LineItems;
        lines.ShouldNotContain(x => x.Sku == "BESPOKE", "it has no price outside the quote");
        lines.ShouldNotContain(x => x.Sku!.StartsWith("DRAFT-DISC-"));
        lines.Single(x => x.ProductId == _shop.Machine.Id).Amount.ShouldBe(1500m);
    }

    /// <summary>Turns the basket of a quote into the one that 2.14.2 has: no promise in it, and a promotion can be.</summary>
    private Task<int> MakeOldBasketAsync(Guid basketId, bool hasPromotion) => _shop.QueryAsync(async db =>
    {
        var basket = await db.Baskets.SingleAsync(x => x.Id == basketId);
        var data = basket.GetProtectedExtendedData();
        data.Remove("DraftQuote").ShouldBeTrue();
        basket.SetProtectedExtendedData(data);
        if (hasPromotion)
        {
            basket.LineItems.Add(new LineItem
            {
                Id = Guid.NewGuid(), LineItemType = LineItemType.Discount, Name = "Automatic", Sku = "AUTO", Amount = -5m, Quantity = 1,
                ExtendedData = new() { [Constants.ExtendedDataKeys.DiscountId] = Guid.NewGuid().ToString() }
            });
            db.Entry(basket).Property(x => x.LineItems).IsModified = true;
            basket.Total -= 6m;
        }

        return await db.SaveChangesAsync();
    });

    private Task SendAddressAsync(HttpClient browser)
    {
        var address = _shop.CreateAddress();
        return _shop.PostOkAsync(browser, "/api/merchello/checkout/addresses", new
        {
            email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true
        });
    }
}
