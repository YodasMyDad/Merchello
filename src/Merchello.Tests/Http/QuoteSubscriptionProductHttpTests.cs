using System.Net.Http.Json;
using System.Text.Json;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Subscriptions.Extensions;
using Merchello.Core.Subscriptions.Models;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Http;

/// <summary>
/// Staff cannot choose a subscription plan in a draft order, so a quote sells a subscription product once.
/// </summary>
[Collection(HttpTestCollection.Name)]
public class QuoteSubscriptionProductHttpTests(MerchelloHttpFixture site) : IAsyncLifetime
{
    private readonly QuoteShop _shop = new(site);
    private Guid _planId;

    public async Task InitializeAsync()
    {
        await _shop.OpenAsync();
        await _shop.QueryAsync(async db =>
        {
            (await db.RootProducts.SingleAsync(x => x.Id == _shop.Machine.ProductRootId)).IsSubscriptionProduct = true;
            var group = new SellingPlanGroup
            {
                Name = "Subscribe", AllowOneTimePurchase = false,
                SellingPlans = [new SellingPlan { Name = "Monthly", BillingInterval = BillingInterval.Monthly, PricingAdjustmentType = SellingPlanDiscountType.Percentage, PricingAdjustmentValue = 10m }]
            };
            _planId = group.SellingPlans.Single().Id;
            db.SellingPlanGroups.Add(group);
            db.ProductRootSellingPlanGroups.Add(new ProductRootSellingPlanGroup { ProductRootId = _shop.Machine.ProductRootId, SellingPlanGroupId = group.Id });
            return await db.SaveChangesAsync();
        });
    }

    public Task DisposeAsync() => _shop.CloseAsync();

    [Fact]
    public async Task SubscriptionProductInAQuote_IsSoldOnce_AtTheQuotedPrice()
    {
        using var cartBrowser = site.CreateStorefrontClient();
        await _shop.PostOkAsync(cartBrowser, "/api/merchello/storefront/basket/add", new { productId = _shop.Machine.Id, quantity = 1, sellingPlanId = _planId });
        (await GetMachineAsync(cartBrowser)).GetProperty("isSubscription").GetBoolean().ShouldBeTrue("in a cart it is a subscription");
        using var browser = site.CreateStorefrontClient();
        var quote = await _shop.CreateQuoteAsync();

        await _shop.OpenLinkAsync(browser, quote);
        await _shop.DeliverToAsync(browser, _shop.CreateAddress("9 New Road", "M1 1AE"));
        await _shop.ChooseShippingAsync(browser);
        await _shop.LoadPageAsync(browser);
        var line = await GetMachineAsync(browser);
        var shown = (await _shop.GetStateAsync(browser)).GetProperty("basket").GetProperty("displayTotal").GetDecimal();
        var invoice = await _shop.PayAsync(browser);

        line.GetProperty("isSubscription").GetBoolean().ShouldBeFalse(line.ToString());
        (line.TryGetProperty("renewalTotal", out var renewal) && renewal.ValueKind != JsonValueKind.Null).ShouldBeFalse(line.ToString());
        line.GetProperty("unitPrice").GetDecimal().ShouldBe(500.05m);
        shown.ShouldBe(quote.Amounts.Total);
        QuoteShop.Amounts.Of(invoice).ShouldBe(quote.Amounts);
        invoice.Orders!.SelectMany(x => x.LineItems!).ShouldAllBe(x => !x.IsSubscriptionLine()); // So nothing is set up after the payment
    }

    private async Task<JsonElement> GetMachineAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<JsonElement>("/api/merchello/checkout/basket")).GetProperty("lineItems").EnumerateArray()
        .Single(x => x.GetProperty("productId").ValueKind == JsonValueKind.String && x.GetProperty("productId").GetGuid() == _shop.Machine.Id);
}
