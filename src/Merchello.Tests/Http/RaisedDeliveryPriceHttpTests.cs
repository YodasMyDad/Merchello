using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Merchello.Core;
using Merchello.Core.Caching.Services.Interfaces;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// The shop changes its delivery price within half an hour. The page does what the real page does: Pay saves the address and
/// the delivery again and then asks for the money with the total it showed.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class RaisedDeliveryPriceHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly YenMarketShop _shop = new(site);
    private readonly QuoteShop _tools = new(site);

    public Task InitializeAsync() => _shop.OpenAsync();

    public Task DisposeAsync() => _shop.CloseAsync();

    [Theory]
    [InlineData(5, "pay")]
    [InlineData(5, "reload")]
    [InlineData(5, "quote")]
    [InlineData(5, "same address")]
    [InlineData(0, "pay")]
    [InlineData(0, "no total")]
    [InlineData(5, "no total")]
    public async Task RaisedWithinHalfAnHour_TheShownPriceCounts(int before, string step)
    {
        await SetPriceAsync(before);
        using var browser = await _shop.StartShoppingAsync(YenMarketShop.CountryWithoutMarket);
        await _shop.LoadPageAsync(browser);
        await SaveAddressAsync(browser, "0155");
        await QuoteAsync(browser, "0155");
        var selections = await SaveDeliveryAsync(browser);
        await _shop.ChoosePaymentMethodAsync(browser);
        var shown = (await _shop.LoadPageAsync(browser)).Total;

        await SetPriceAsync(before + 3);
        var log = $"shown {shown}";
        switch (step)
        {
            case "reload":
                log += $", after reload {(await _shop.LoadPageAsync(browser)).Total}";
                break;
            case "quote":
                await QuoteAsync(browser, "0155", selections);
                log += $", after a new quote {(await _shop.GetShownAsync(browser)).Total}";
                break;
            case "same address":
                await SaveAddressAsync(browser, "0155");
                log += $", after the address {(await _shop.GetShownAsync(browser)).Total}";
                break;
        }

        var body = JsonSerializer.SerializeToNode(QuoteShop.PurchaseOrder)!;
        if (step != "no total")
        {
            await SaveAddressAsync(browser, "0155");
            await _shop.PostAsync(browser, "checkout/shipping", new { selections });
            log += $", after Pay saved {(await _shop.GetShownAsync(browser)).Total}";
            body["orderTotalShown"] = shown;
            body["orderCurrencyShown"] = "SEK";
        }

        body["idempotencyKey"] = Guid.NewGuid().ToString();
        var answer = await _tools.SendAsync(browser, HttpMethod.Post, "/api/merchello/checkout/process-direct-payment", body);
        log += $", answer {(int)answer.Status} {answer.Body}";
        answer.Status.ShouldBe(HttpStatusCode.OK, log);
        (await _tools.GetInvoiceAsync(answer.Json)).Total.ShouldBe(shown, log);
    }

    [Theory]
    [InlineData("0155", null, true)]
    [InlineData("0155", "", true)]
    [InlineData("0155", " ", true)]
    [InlineData("11122", "", false)]
    [InlineData("0155", "AB", false)]
    public async Task Address_KeepsTheDeliveryOnlyForTheSamePlace(string postcode, string? region, bool isKept)
    {
        using var browser = await _shop.StartShoppingAsync(YenMarketShop.CountryWithoutMarket);
        await SaveAddressAsync(browser, "0155", "");
        await QuoteAsync(browser, "0155");
        await SaveDeliveryAsync(browser);

        await SaveAddressAsync(browser, postcode, region);

        var state = await _shop.GetAsync(browser, "checkout/state");
        var chosen = state.GetProperty("shippingGroups").EnumerateArray()
            .Count(g => g.TryGetProperty("selectedShippingOptionId", out var id) && !string.IsNullOrEmpty(id.GetString()));
        (chosen > 0).ShouldBe(isKept, state.GetProperty("shippingGroups").ToString());
    }

    /// <summary>The page asks for a quote as soon as the region is chosen, and saves the address with that region a moment later.</summary>
    [Theory]
    [InlineData("AB", "0155")]
    [InlineData("", "11122")]
    [InlineData("AB", "11122")]
    public async Task Address_KeepsTheDelivery_WhenThePlaceWasQuotedFirst(string region, string postcode)
    {
        using var browser = await _shop.StartShoppingAsync(YenMarketShop.CountryWithoutMarket);
        await SaveAddressAsync(browser, "0155", "");
        await _shop.PostAsync(browser, "checkout/initialize", new
        {
            countryCode = YenMarketShop.CountryWithoutMarket, regionCode = region, stateCode = region, postalCode = postcode, autoSelectShipping = true
        });

        await SaveAddressAsync(browser, postcode, region);

        (await _shop.GetAsync(browser, "checkout/state")).GetProperty("selectedShippingOptions").EnumerateObject().ShouldNotBeEmpty();
        var basket = await _shop.GetBasketAsync(browser);
        (basket.BillingAddress.PostalCode, basket.BillingAddress.CountyState?.RegionCode ?? "").ShouldBe((postcode, region));
    }

    /// <summary>A billing address of its own is never changed by a delivery quote.</summary>
    [Fact]
    public async Task Quote_LeavesAnotherBillingAddressAlone()
    {
        using var browser = await _shop.StartShoppingAsync(YenMarketShop.CountryWithoutMarket);
        var delivery = _shop.CreateAddress(YenMarketShop.CountryWithoutMarket);
        var billing = _shop.CreateAddress(YenMarketShop.CountryWithoutMarket);
        (billing.AddressOne, billing.PostalCode) = ("2 Kungsgatan", "22233");
        await _shop.PostAsync(browser, "checkout/addresses", new { email = billing.Email, billingAddress = billing, shippingAddress = delivery, shippingSameAsBilling = false });

        await QuoteAsync(browser, "11122");

        (await _shop.GetBasketAsync(browser)).BillingAddress.PostalCode.ShouldBe("22233");
    }

    private Task QuoteAsync(HttpClient browser, string postcode, Dictionary<string, string>? selections = null) =>
        _shop.PostAsync(browser, "checkout/initialize", new
        {
            countryCode = YenMarketShop.CountryWithoutMarket, postalCode = postcode, autoSelectShipping = true, previousShippingSelections = selections
        });

    private async Task SaveAddressAsync(HttpClient browser, string postcode, string? region = "")
    {
        var address = _shop.CreateAddress(YenMarketShop.CountryWithoutMarket);
        address.PostalCode = postcode;
        address.RegionCode = region;
        address.CountyState = region;
        await _shop.PostAsync(browser, "checkout/addresses", new { email = address.Email, billingAddress = address, shippingAddress = address, shippingSameAsBilling = true });
    }

    private async Task<Dictionary<string, string>> SaveDeliveryAsync(HttpClient browser)
    {
        var state = await _shop.GetAsync(browser, "checkout/state");
        var selections = state.GetProperty("shippingGroups").EnumerateArray().ToDictionary(
            g => g.GetProperty("groupId").GetString()!, g => g.GetProperty("shippingOptions")[0].GetProperty("selectionKey").GetString()!);
        await _shop.PostAsync(browser, "checkout/shipping", new { selections });
        return selections;
    }

    private async Task SetPriceAsync(int price)
    {
        await _tools.QueryAsync(async db =>
        {
            (await db.ShippingOptions.SingleAsync(o => o.WarehouseId == _shop.PickupWarehouseId)).FixedCost = price;
            return await db.SaveChangesAsync();
        });
        await _tools.UseAsync<ICacheService, bool>(async cache =>
        {
            foreach (var tag in typeof(Constants.CacheTags).GetFields().Select(f => f.GetValue(null)).OfType<string>())
            {
                await cache.RemoveByTagAsync(tag);
            }

            return true;
        });
    }
}
