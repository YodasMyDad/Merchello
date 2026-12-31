using System.Text.Json;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// A shopper's own cart is neither mixed with a quote nor lost because of it.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteOwnCartHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GuestCart_ComesBack_WhenTheQuoteIsPaidOrCleared(bool pays)
    {
        using var browser = site.CreateStorefrontClient();
        await AddWarrantyAsync(browser, quantity: 3);
        var quote = await _shop.CreateQuoteAsync();
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);

        await LeaveAsync(browser, quote, pays);

        (await GetCartAsync(browser)).ShouldBe(["3 x Warranty"]);
        await AddWarrantyAsync(browser, quantity: 1);
        (await GetCartAsync(browser)).ShouldBe(["4 x Warranty"]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MemberCart_IsLeftAlone_AndComesBack_WhenTheQuoteIsPaidOrCleared(bool pays)
    {
        var member = await _shop.CreateMemberAsync();
        using var browser = site.CreateStorefrontClient();
        using var phone = site.CreateStorefrontClient();
        await _shop.SignInAsync(browser, member);
        await AddWarrantyAsync(browser, quantity: 3);
        var quote = await _shop.CreateQuoteAsync(member.CustomerId);

        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await _shop.SignInAsync(phone, member);

        (await GetCartAsync(phone)).ShouldBe(["3 x Warranty"], "another browser shows the member's own cart, not the quote");
        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
        await LeaveAsync(browser, quote, pays);
        (await GetCartAsync(browser)).ShouldBe(["3 x Warranty"]);
        (await GetCartAsync(phone)).ShouldBe(["3 x Warranty"]);
    }

    [Fact]
    public async Task SigningInOnTheQuote_KeepsTheMemberCart_AndTheGuestCart()
    {
        var member = await _shop.CreateMemberAsync();
        using var phone = site.CreateStorefrontClient();
        await _shop.SignInAsync(phone, member);
        await AddWarrantyAsync(phone, quantity: 1);
        using var browser = site.CreateStorefrontClient();
        await AddWarrantyAsync(browser, quantity: 2);
        var quote = await _shop.CreateQuoteAsync(member.CustomerId);
        await _shop.OpenLinkAsync(browser, quote);

        await _shop.SignInAsync(browser, member);

        (await GetCartAsync(phone)).ShouldBe(["1 x Warranty"]);
        await LeaveAsync(browser, quote, pays: true);
        (await GetCartAsync(browser)).ShouldBe(["3 x Warranty"], "as when a guest with a cart signs in without a quote");
    }

    [Fact]
    public async Task MemberWithoutCart_StartsAFreshOne_NotTheQuoteOfAnotherBrowser()
    {
        var member = await _shop.CreateMemberAsync();
        using var browser = site.CreateStorefrontClient();
        using var phone = site.CreateStorefrontClient();
        await _shop.SignInAsync(browser, member);
        var quote = await _shop.CreateQuoteAsync(member.CustomerId);
        var basketId = await _shop.OpenLinkAsync(browser, quote);
        await _shop.SignInAsync(phone, member);

        (await GetCartAsync(phone)).ShouldBeEmpty();
        await AddWarrantyAsync(phone, quantity: 1);

        (await GetCartAsync(phone)).ShouldBe(["1 x Warranty"]);
        QuoteShop.Amounts.Of(await _shop.GetBasketAsync(basketId)).ShouldBe(quote.Amounts);
        QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
        (await GetCartAsync(phone)).ShouldBe(["1 x Warranty"]);
    }

    private async Task LeaveAsync(HttpClient browser, QuoteShop.Quote quote, bool pays)
    {
        if (pays)
        {
            QuoteShop.Amounts.Of(await _shop.PayAsync(browser)).ShouldBe(quote.Amounts);
        }
        else
        {
            await _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/clear", new { });
        }
    }

    private Task AddWarrantyAsync(HttpClient browser, int quantity) =>
        _shop.PostOkAsync(browser, "/api/merchello/storefront/basket/add", new { productId = _shop.Warranty.Id, quantity });

    private async Task<List<string>> GetCartAsync(HttpClient browser)
    {
        var answer = await _shop.SendAsync(browser, HttpMethod.Get, "/api/merchello/checkout/basket");
        return answer.Json.TryGetProperty("lineItems", out var lines) && lines.ValueKind == JsonValueKind.Array
            ? lines.EnumerateArray()
                .Where(x => x.TryGetProperty("productId", out var id) && id.ValueKind == JsonValueKind.String)
                .Select(x => $"{x.GetProperty("quantity").GetInt32()} x {(x.GetProperty("productId").GetGuid() == _shop.Warranty.Id ? "Warranty" : x.GetProperty("name").GetString())}")
                .Order()
                .ToList()
            : [];
    }
}
