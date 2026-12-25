using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// An open payment link while the stock, the quote or its payment changes, and a quote that a gift card pays a part of.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteChangesHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private const string Checkout = "/api/merchello/checkout";

    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StockRunsOut_NoOrder_AndTheQuoteIsStillThereWhenItIsBack(bool opensAgain)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress());
        await _shop.ChooseShippingAsync(browser);
        await SetStockAsync(0);
        if (opensAgain)
        {
            await _shop.OpenLinkAsync(browser, quote);
        }

        var refused = await _shop.TryPayAsync(browser);

        ((int)refused.Status).ShouldBeInRange(400, 499, refused.Body);
        (await _shop.GetOrdersAsync()).ShouldBeEmpty();
        await SetStockAsync(500);
        await _shop.OpenLinkAsync(browser, quote);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaffRaiseThePrice_TheOldOneIsNotCharged(bool hasUnpaidOrder)
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress());
        await _shop.ChooseShippingAsync(browser);
        if (hasUnpaidOrder)
        {
            await _shop.PlaceUnpaidOrderAsync(browser, basketId);
        }

        var changed = await _shop.ChangeQuoteAsync(quote, draft => draft.LineItems[0].UnitPrice += 100m);

        (await _shop.TryPayAsync(browser)).Status.ShouldBe(HttpStatusCode.BadRequest);
        await _shop.OpenLinkAsync(browser, quote);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(changed);
        (await _shop.GetOrdersAsync()).ShouldHaveSingleItem().Total.ShouldBe(changed.Total);
    }

    [Fact]
    public async Task PaidLink_CannotBePaidAgain()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();
        await _shop.OpenLinkAsync(browser, quote);
        await _shop.PayAsync(browser);

        var opened = await _shop.SendAsync(browser, HttpMethod.Post, $"{Checkout}/draft/{quote.Token}/start");
        var paid = await _shop.TryPayAsync(browser);

        opened.Status.ShouldBeOneOf(HttpStatusCode.Gone, HttpStatusCode.NotFound);
        paid.Status.ShouldNotBe(HttpStatusCode.OK, paid.Body);
        (await _shop.GetOrdersAsync()).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("EUR", false)]
    [InlineData(null, true)]
    [InlineData("EUR", true)]
    public async Task GiftCard_PaysItsPartOfTheShownTotal(string? currency, bool goesToAnotherRegion)
    {
        var before = await _shop.SetRateAsync(1.17m);
        try
        {
            using var browser = site.CreateStorefrontClient();
            var quote = await _shop.CreateQuoteAsync(change: draft => draft.CurrencyCode = currency ?? draft.CurrencyCode);
            await _shop.OpenLinkAsync(browser, quote);
            await _shop.DeliverToAsync(browser, goesToAnotherRegion ? _shop.CreateNorthernIrishAddress() : _shop.CreateAddress());
            await _shop.PostOkAsync(browser, $"{Checkout}/gift-cards/apply", new { code = await _shop.CreateGiftCardAsync(50m, currency) });
            await _shop.OpenLinkAsync(browser, quote);

            var state = await _shop.GetStateAsync(browser);
            var total = state.GetProperty("basket").GetProperty("displayTotal").GetDecimal();
            var card = state.GetProperty("giftCardTotal").GetDecimal();
            var invoice = await _shop.PayAsync(browser);

            card.ShouldBeGreaterThan(0m);
            state.GetProperty("remainingBalanceDue").GetDecimal().ShouldBe(total - card);
            invoice.Total.ShouldBe(total);
            var payments = await _shop.QueryAsync(db => db.Payments.AsNoTracking().Where(x => x.InvoiceId == invoice.Id).ToListAsync());
            payments.ShouldHaveSingleItem().Amount.ShouldBe(card, "the purchase order is paid later");
        }
        finally
        {
            await _shop.RestoreRatesAsync(before);
        }
    }

    [Theory]
    [InlineData("MerchOwnBasketId")]
    [InlineData("MerchBasketId")]
    public async Task CookieWithTheBasketOfACustomer_ShowsNothingToSomeoneElse(string cookie)
    {
        var member = await _shop.CreateMemberAsync();
        using var customer = site.CreateStorefrontClient();
        await _shop.SignInAsync(customer, member);
        await _shop.PostOkAsync(customer, "/api/merchello/storefront/basket/add", new { productId = _shop.Warranty.Id, quantity = 1 });
        var basketId = await _shop.QueryAsync(db => db.Baskets.Where(x => x.CustomerId == member.CustomerId).Select(x => x.Id).SingleAsync());

        using var stranger = site.CreateStorefrontClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Checkout}/basket");
        request.Headers.Add("Cookie", $"{cookie}={basketId}");
        using var response = await stranger.SendAsync(request);

        var body = await response.Content.ReadAsStringAsync();
        JsonSerializer.Deserialize<JsonElement>(body).GetProperty("lineItems").GetArrayLength().ShouldBe(0, body);
    }

    /// <summary>A quote with only bespoke items has nothing to pick from in the shop's delivery options, and still its charge.</summary>
    [Fact]
    public async Task OnlyBespokeItems_ShowAndChargeTheDeliveryCharge()
    {
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync(change: draft =>
        {
            draft.LineItems.RemoveAt(0);
            draft.DiscountAmount = 10m;
        });
        await _shop.OpenLinkAsync(browser, quote);

        var basket = (await _shop.GetStateAsync(browser)).GetProperty("basket");
        var paid = await _shop.TryPayAsync(browser);

        basket.GetProperty("displayShipping").GetDecimal().ShouldBe(quote.Amounts.Shipping);
        (basket.GetProperty("displaySubTotal").GetDecimal() - basket.GetProperty("displayDiscount").GetDecimal() +
         basket.GetProperty("displayShipping").GetDecimal() + basket.GetProperty("displayTax").GetDecimal()).ShouldBe(basket.GetProperty("displayTotal").GetDecimal());
        paid.Status.ShouldBe(HttpStatusCode.OK, paid.Body);
        var invoice = await _shop.GetInvoiceAsync(paid.Json);
        (invoice.Tax, invoice.Total).ShouldBe((quote.Amounts.Tax, quote.Amounts.Total));
    }

    private Task SetStockAsync(int stock) => _shop.QueryAsync(db => db.ProductWarehouses
        .Where(x => x.ProductId == _shop.Machine.Id)
        .ExecuteUpdateAsync(x => x.SetProperty(p => p.TrackStock, true).SetProperty(p => p.Stock, stock)));
}
