using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// The merchant gives a discount in the payment provider's own dashboard, such as a Stripe coupon. Merchello only sees that
/// less was paid.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionDiscountedRenewalTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionDiscountedRenewalTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    // Stripe reports quantity 1 when delivery is part of one amount, and the real quantity otherwise. Others report none.
    [Theory]
    [InlineData(true, 1)]
    [InlineData(true, null)]
    [InlineData(false, 2)]
    [InlineData(false, null)]
    public async Task ACouponForAllRenewals_NeverHoldsAnOrder(bool hasDelivery, int? reportedQuantity)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 2, hasDelivery);
        var paid = hasDelivery ? 12m : 10m;

        for (var month = 0; month < 3; month++)
        {
            var renewal = await site.RenewAsync(subscription, paid, reportedQuantity);

            ShouldSend(renewal, quantity: 2, paid);
            renewal.Payments!.Single().Amount.ShouldBe(paid);
            GetNote(renewal).ShouldContain($"{paid:F2} GBP instead of {paid * 2:F2} GBP");
        }
    }

    [Fact]
    public async Task ARenewalAtItsPrice_HasNoNote()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 2);

        GetNotes(await site.RenewAsync(subscription, 24m)).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(-10, true)]
    [InlineData(0, false)]
    public async Task ACoupon_OnlyHoldsTheOrder_WhenTheRenewalCanBeFromBeforeAChange(int periodStartsInDays, bool isHeld)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 1);
        await ChangeQuantityAsync(site, subscription, 3, daysAgo: 5);

        var renewal = await site.RenewAsync(subscription, 17m, periodStart: DateTime.UtcNow.AddDays(periodStartsInDays));

        if (isHeld)
        {
            ShouldHold(renewal, "17.00 GBP");
        }
        else
        {
            ShouldSend(renewal, 3, 17m);
        }
    }

    // Half of 2 x 10.00 is also the price of 1, which was the quantity before. The billing date says which one it is.
    [Theory]
    [InlineData(40)]
    [InlineData(1)]
    public async Task ACouponThatLooksLikeAnEarlierPrice_IsNotTakenForIt(int daysAgo)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 1, hasDelivery: false);
        await ChangeQuantityAsync(site, subscription, 2, daysAgo);

        var renewal = await site.RenewAsync(subscription, 10m, periodStart: DateTime.UtcNow);

        ShouldSend(renewal, 2, 10m);
        GetNote(renewal).ShouldContain("10.00 GBP instead of 20.00 GBP");
    }

    // Braintree reports the day on which a period starts, and not the time
    [Fact]
    public async Task ACouponOnTheDayOfAChange_WaitsForStaff_WhenOnlyTheDayIsKnown()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 1);
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeTrue();

        ShouldHold(await site.RenewAsync(subscription, 17m, periodStart: DateTime.UtcNow.Date), "17.00 GBP");
    }

    [Fact]
    public async Task ANewPriceForTheSameQuantityAndAddress_IsNoReasonToHold()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 2, hasDelivery: false);
        (await site.Subscriptions.ProcessStatusWebhookAsync(
            SubscriptionRenewalTestHost.ProviderAlias,
            new SubscriptionWebhookData { ProviderSubscriptionId = subscription.ProviderSubscriptionId, Amount = 12m, Quantity = 2, CurrencyCode = "GBP" },
            SubscriptionStatus.Active)).Success.ShouldBeTrue();

        ShouldSend(await site.RenewAsync(subscription, 15m), 2, 15m);
        ShouldSend(await site.RenewAsync(subscription, amount: null), 2, 24m);
    }

    // The provider says that it is the bill for a new period, so a discount or a credit covered all of it
    [Theory]
    [InlineData(null)]
    [InlineData("price_1")]
    public async Task ARegularRenewalWithNothingToPay_IsSent(string? stripePriceId)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, stripePriceId: stripePriceId));

        var renewal = await site.RenewAsync(subscription, 0m, quantity: 1, isRegularRenewal: true);

        ShouldSend(renewal, 1, 0m);
        GetNote(renewal).ShouldContain("may have applied a discount or a credit");
    }

    // 14.00 is expected. A tenth of it is the limit.
    [Theory]
    [InlineData("0", true)]
    [InlineData("1.39", true)]
    [InlineData("1.40", false)]
    [InlineData("20", false)]
    public async Task ARenewalThatWasHardlyPaid_WaitsForStaff(string paid, bool isHeld)
    {
        var amount = decimal.Parse(paid, System.Globalization.CultureInfo.InvariantCulture);
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 1);

        var renewal = await site.RenewAsync(subscription, amount, quantity: 1);

        renewal.Total.ShouldBe(amount);
        if (isHeld)
        {
            ShouldHold(renewal, amount == 0m ? "Nothing was paid" : "less than a tenth");
        }
        else
        {
            ShouldSend(renewal, 1, amount);
            GetNote(renewal).ShouldContain($"{amount:F2} GBP instead of 14.00 GBP");
        }
    }

    // Merchello does not know what such a price should be
    [Theory]
    [InlineData("0.90", false)]
    [InlineData("0", true)]
    public async Task ARenewalAtTheProvidersOwnPrice_OnlyWaitsWhenNothingWasPaid(string paid, bool isHeld)
    {
        var amount = decimal.Parse(paid, System.Globalization.CultureInfo.InvariantCulture);
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, stripePriceId: "price_1"));

        var renewal = await site.RenewAsync(subscription, amount, quantity: 1);

        if (isHeld)
        {
            ShouldHold(renewal, "Nothing was paid");
        }
        else
        {
            ShouldSend(renewal, 1, amount);
            GetNotes(renewal).ShouldBeEmpty();
        }
    }

    // Before the terms were kept, delivery was not charged, and the providers reported either no quantity or the real one
    [Theory]
    [InlineData(10, null)]
    [InlineData(10, 1)]
    [InlineData(30, 3)]
    [InlineData(15, 3)] // A coupon of 50 %
    [InlineData(36, 3)] // Tax that the provider added
    public async Task ASubscriptionFromBeforeTheUpgrade_IsNotHeld(int paid, int? reportedQuantity)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site, quantity: 3);
        await using (var db = _fixture.CreateDbContext())
        {
            var old = await db.Subscriptions.SingleAsync();
            old.ExtendedData = old.ExtendedData
                .Where(item => item.Key is not ("SubscriptionRenewalShipping" or "LinePricesIncludeTax"))
                .ToDictionary(item => item.Key, item => item.Value);
            await db.SaveChangesAsync();
        }

        var order = (await site.RenewAsync(subscription, paid, reportedQuantity)).Orders!.Single();

        (order.Status, order.LineItems!.Single().Quantity).ShouldBe((OrderStatus.ReadyToFulfill, reportedQuantity ?? 3));
    }

    private static async Task<Subscription> SubscribeAsync(SubscriptionRenewalTestHost site, int quantity, bool hasDelivery = true) =>
        await site.SubscribeAsync(await site.CreateOrderAsync(
            price: 10m, deliveryCost: 4m, quantity: quantity, hasFreeRenewalShipping: !hasDelivery));

    private async Task ChangeQuantityAsync(SubscriptionRenewalTestHost site, Subscription subscription, int quantity, int daysAgo)
    {
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, quantity)).Success.ShouldBeTrue();
        await using var db = _fixture.CreateDbContext();
        var saved = await db.Subscriptions.SingleAsync();
        var data = new Dictionary<string, object>(saved.ExtendedData);
        data["SubscriptionReplacedRenewalTerms"] = data["SubscriptionReplacedRenewalTerms"].ToString()!
            .Replace(DateTime.UtcNow.ToString("yyyy-MM-dd"), DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-dd"));
        saved.ExtendedData = data;
        await db.SaveChangesAsync();
    }

    private static string GetNote(Invoice renewal) => GetNotes(renewal).ShouldHaveSingleItem();

    // Every invoice that is not made by checkout starts with a note about that
    private static List<string> GetNotes(Invoice renewal) =>
        renewal.Notes.Select(n => n.Description!).Where(n => n != "Manual order created").ToList();

    private static void ShouldSend(Invoice renewal, int quantity, decimal total)
    {
        var order = renewal.Orders!.Single();
        (renewal.Total, order.LineItems!.Single().Quantity, order.Status).ShouldBe((total, quantity, OrderStatus.ReadyToFulfill));
    }

    private static void ShouldHold(Invoice renewal, string reason)
    {
        var order = renewal.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNull().ShouldContain(reason);
    }
}
