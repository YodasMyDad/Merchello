using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Subscriptions.Models;
using Merchello.Core.Subscriptions.Providers.Models;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// At PayPal the customer approves a new amount with a link. PayPal documents no way to end such a link, so the customer can
/// approve a change that they took back in the meantime.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionWithdrawnChangeTests : IClassFixture<ServiceTestFixture>
{
    private const string Approval = "https://www.paypal.com/approve";
    private readonly ServiceTestFixture _fixture;

    public SubscriptionWithdrawnChangeTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACorrectedStreet_KeepsTheQuantityThatWaitsForApproval(bool isApprovedFirst)
    {
        var (site, subscription) = await SubscribeAsync();
        await ChangeAsync(site, subscription, 3);
        if (isApprovedFirst)
        {
            await site.ReportAsync(subscription, "P-34");
        }

        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("GB", "3 Right Street"))).Success.ShouldBeTrue();
        if (!isApprovedFirst)
        {
            var waiting = (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!;
            (waiting.RenewalTotal, waiting.PendingRenewalTotal, waiting.ApprovalRedirectUrl).ShouldBe((14m, 34m, Approval));
            await site.ReportAsync(subscription, "P-34");
        }

        (await GetShownAsync(site, subscription)).ShouldBe(34m);
        var renewal = await site.RenewAsync(subscription, 34m);
        ShouldSend(renewal, 3);
        renewal.ShippingAddress.AddressOne.ShouldBe("3 Right Street");
        GetWarnings(renewal).ShouldBeEmpty();
    }

    // The webhook with the new plan can be missing. Then only the amount says what was approved.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACorrectedStreet_KeepsTheQuantity_AlsoWhenOnlyTheAmountIsReported(bool hasDelivery)
    {
        var (site, subscription) = await SubscribeAsync(hasDelivery);
        await ChangeAsync(site, subscription, 3);
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("GB", "3 Right Street"))).Success.ShouldBeTrue();

        ShouldSend(await site.RenewAsync(subscription, hasDelivery ? 34m : 30m), 3);
        (await GetShownAsync(site, subscription)).ShouldBe(hasDelivery ? 34m : 30m);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AWithdrawnChangeThatIsApproved_IsSentAsPaid_AndStaffAreTold(bool hasDelivery, bool isReported)
    {
        var (site, subscription) = await SubscribeAsync(hasDelivery);
        await ChangeAsync(site, subscription, 3);
        await ChangeAsync(site, subscription, 1);
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.PendingRenewalTotal.ShouldBeNull();
        if (isReported)
        {
            await site.ReportAsync(subscription, hasDelivery ? "P-34" : null, hasDelivery ? null : 3);
        }

        var paid = hasDelivery ? 34m : 30m;
        var renewal = await site.RenewAsync(subscription, paid);

        ShouldSend(renewal, 3);
        GetWarnings(renewal).ShouldHaveSingleItem().ShouldContain("took that back");
        (await GetShownAsync(site, subscription)).ShouldBe(paid);

        // Once is enough
        var next = await site.RenewAsync(subscription, paid);
        ShouldSend(next, 3);
        GetWarnings(next).ShouldBeEmpty();
    }

    // The customer has not approved the subscription itself yet
    [Fact]
    public async Task ACorrectedStreet_KeepsTheLinkThatStartsTheSubscription()
    {
        var (site, subscription) = await SubscribeAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            var saved = await db.Subscriptions.SingleAsync();
            saved.Status = SubscriptionStatus.Unpaid;
            saved.ExtendedData = new Dictionary<string, object>(saved.ExtendedData) { ["ApprovalRedirectUrl"] = Approval };
            await db.SaveChangesAsync();
        }

        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("GB", "3 Right Street"))).Success.ShouldBeTrue();

        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.ApprovalRedirectUrl.ShouldBe(Approval);
    }

    // The provider still bills the old quantity, so another request would only make one more link
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TakingAChangeBack_AsksTheProviderForNothing(bool hasDelivery)
    {
        var (site, subscription) = await SubscribeAsync(hasDelivery);
        await ChangeAsync(site, subscription, 3);
        await ChangeAsync(site, subscription, 1);

        (site.AmountUpdates.Count + site.QuantityUpdates.Count).ShouldBe(1);
        ShouldSend(await site.RenewAsync(subscription, hasDelivery ? 14m : 10m), 1);
    }

    [Theory]
    [InlineData(34, 3)]
    [InlineData(24, 2)]
    [InlineData(14, 1)]
    public async Task AnotherChange_LeavesBothLinksUsable(int paid, int quantity)
    {
        var (site, subscription) = await SubscribeAsync();
        await ChangeAsync(site, subscription, 3);
        await ChangeAsync(site, subscription, 2);
        if (paid > 14)
        {
            await site.ReportAsync(subscription, $"P-{paid}");
        }

        ShouldSend(await site.RenewAsync(subscription, paid), quantity);

        // The newest change can still be approved after an older one
        if (paid == 34)
        {
            await site.ReportAsync(subscription, "P-24");
            ShouldSend(await site.RenewAsync(subscription, 24m), 2);
        }
    }

    // The delivery to France is part of what is approved. The address of today is another one.
    [Fact]
    public async Task AWithdrawnAddress_IsUsedWhenItIsPaidFor()
    {
        var (site, subscription) = await SubscribeAsync();
        await site.SetDeliveryCostAsync("FR", 14m);
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR", "1 Rue"), 24m)).Success.ShouldBeTrue();
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("GB", "3 Right Street"))).Success.ShouldBeTrue();
        await site.ReportAsync(subscription, "P-24");

        var renewal = await site.RenewAsync(subscription, 24m);

        ShouldSend(renewal, 1);
        renewal.ShippingAddress.CountryCode.ShouldBe("FR");
        GetWarnings(renewal).ShouldHaveSingleItem();
    }

    // Which quantity a discounted amount is for cannot be told while the link may just have been used
    [Theory]
    [InlineData(1, OrderStatus.OnHold)]
    [InlineData(100, OrderStatus.ReadyToFulfill)]
    public async Task ADiscountedRenewal_IsOnlyInDoubtForSomeTime(int daysAgo, OrderStatus expected)
    {
        var (site, subscription) = await SubscribeAsync();
        await ChangeAsync(site, subscription, 3);
        await ChangeAsync(site, subscription, 1);
        await using (var db = _fixture.CreateDbContext())
        {
            var saved = await db.Subscriptions.SingleAsync();
            const string key = "SubscriptionWithdrawnRenewalChanges";
            saved.ExtendedData = new Dictionary<string, object>(saved.ExtendedData)
            {
                [key] = saved.ExtendedData[key].ToString()!.Replace(
                    DateTime.UtcNow.ToString("yyyy-MM-dd"), DateTime.UtcNow.AddDays(-daysAgo).ToString("yyyy-MM-dd"))
            };
            await db.SaveChangesAsync();
        }

        (await site.RenewAsync(subscription, 7m)).Orders!.Single().Status.ShouldBe(expected);

        // The full amount is clear at any time
        ShouldSend(await site.RenewAsync(subscription, 34m), 3);
    }

    // The customer never used the link, and never asked for anything else
    [Theory]
    [InlineData(1, OrderStatus.OnHold)]
    [InlineData(100, OrderStatus.ReadyToFulfill)]
    public async Task AnApprovalThatNeverCame_IsOnlyInDoubtForSomeTime(int daysAgo, OrderStatus expected)
    {
        var (site, subscription) = await SubscribeAsync();
        await ChangeAsync(site, subscription, 3);
        await ChangeSavedAsync(saved => Age(saved, daysAgo));

        (await site.RenewAsync(subscription, 7m)).Orders!.Single().Status.ShouldBe(expected);

        // The customer can still use it
        ShouldSend(await site.RenewAsync(subscription, 34m), 3);
    }

    // The store raised the price at PayPal in the meantime. The subscription is from before the delivery terms were kept.
    [Theory]
    [InlineData(1, 11, OrderStatus.OnHold)]
    [InlineData(200, 11, OrderStatus.ReadyToFulfill)]
    [InlineData(200, 10, OrderStatus.ReadyToFulfill)]
    public async Task AnotherPrice_AfterAnApprovalThatNeverCame_IsOnlyInDoubtForSomeTime(int daysAgo, int paid, OrderStatus expected)
    {
        var (site, subscription) = await SubscribeAsync();
        await ChangeSavedAsync(saved => { saved.Remove("SubscriptionRenewalShipping"); saved.Remove("LinePricesIncludeTax"); });
        await ChangeAsync(site, subscription, 3);
        await ChangeSavedAsync(saved => Age(saved, daysAgo));

        (await site.RenewAsync(subscription, paid)).Orders!.Single().Status.ShouldBe(expected);
    }

    // Version 2.14.2 and older kept only the quantity, without a date
    [Fact]
    public async Task AnApprovalFromAnOlderVersion_IsDatedByTheFirstRenewal()
    {
        var (site, subscription) = await SubscribeAsync();
        await ChangeAsync(site, subscription, 3);
        await ChangeSavedAsync(saved => saved.Remove("SubscriptionPendingRenewalChange"));

        (await site.RenewAsync(subscription, 7m)).Orders!.Single().Status.ShouldBe(OrderStatus.OnHold);
        await ChangeSavedAsync(saved => Age(saved, 100));

        (await site.RenewAsync(subscription, 7m)).Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    private static void Age(Dictionary<string, object> saved, int days) =>
        saved["SubscriptionPendingRenewalChange"] = saved["SubscriptionPendingRenewalChange"].ToString()!.Replace(
            DateTime.UtcNow.ToString("yyyy-MM-dd"), DateTime.UtcNow.AddDays(-days).ToString("yyyy-MM-dd"));

    private async Task ChangeSavedAsync(Action<Dictionary<string, object>> change)
    {
        await using var db = _fixture.CreateDbContext();
        var saved = await db.Subscriptions.SingleAsync();
        var data = new Dictionary<string, object>(saved.ExtendedData);
        change(data);
        saved.ExtendedData = data;
        await db.SaveChangesAsync();
    }

    // Stripe and Braintree: the answer got lost, and the customer went back to the old quantity
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnUnclearChange_CanStillBeWhatWasPaid_AfterItIsTakenBack(bool hasDelivery)
    {
        var (site, subscription) = await SubscribeAsync(hasDelivery);
        site.OnUpdateAmount = _ => ProviderSubscriptionResult.Unknown("No answer.");
        site.OnUpdateQuantity = (_, _, _) => ProviderSubscriptionResult.Unknown("No answer.");
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();
        (await GetShownAsync(site, subscription)).ShouldBe(hasDelivery ? 14m : 10m);
        site.OnUpdateAmount = r => ProviderSubscriptionResult.Succeeded(r.ProviderSubscriptionId);
        site.OnUpdateQuantity = (id, _, _) => ProviderSubscriptionResult.Succeeded(id);

        await ChangeAsync(site, subscription, 1);

        (site.AmountUpdates.Count + site.QuantityUpdates.Count).ShouldBe(2);
        ShouldSend(await site.RenewAsync(subscription, hasDelivery ? 34m : 30m), 3);
        ShouldSend(await site.RenewAsync(subscription, hasDelivery ? 14m : 10m), 1);
        (await GetShownAsync(site, subscription)).ShouldBe(hasDelivery ? 14m : 10m);
    }

    // The first change was made at the provider, and neither its answer nor the one to going back arrived
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TwoUnclearChanges_StayPossible_AlsoForLaterRenewals(bool hasDelivery)
    {
        var (site, subscription) = await SubscribeAsync(hasDelivery);
        site.OnUpdateAmount = _ => ProviderSubscriptionResult.Unknown("No answer.");
        site.OnUpdateQuantity = (_, _, _) => ProviderSubscriptionResult.Unknown("No answer.");
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 1)).Success.ShouldBeFalse();
        var paid = hasDelivery ? 34m : 30m;

        var first = await site.RenewAsync(subscription, paid, periodStart: DateTime.UtcNow.AddDays(30));
        var second = await site.RenewAsync(subscription, paid, periodStart: DateTime.UtcNow.AddDays(60));

        ShouldSend(first, 3);
        GetWarnings(first).ShouldHaveSingleItem().ShouldContain("no clear answer");
        ShouldSend(second, 3);
        (await GetShownAsync(site, subscription)).ShouldBe(paid);
    }

    // 3 items at home and 2 items abroad both cost 34.00
    [Fact]
    public async Task TwoUnclearChangesWithTheSamePrice_AreNotToldApart()
    {
        var (site, subscription) = await SubscribeAsync();
        site.OnUpdateAmount = r => ProviderSubscriptionResult.Succeeded(r.ProviderSubscriptionId);
        await ChangeAsync(site, subscription, 2);
        await site.SetDeliveryCostAsync("FR", 14m);
        site.OnUpdateAmount = _ => ProviderSubscriptionResult.Unknown("No answer.");
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();
        (await site.MoveAsync(subscription, SubscriptionRenewalTestHost.Address("FR"), 34m)).Success.ShouldBeFalse();
        site.AmountUpdates.Select(update => update.RenewalTotal).ShouldBe([24m, 34m, 34m]);

        var renewal = await site.RenewAsync(subscription, 34m, periodStart: DateTime.UtcNow.AddDays(30));

        var order = renewal.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNull().ShouldContain("Check at the payment provider which one was paid for");
        (await GetShownAsync(site, subscription)).ShouldBe(24m);
    }

    [Fact]
    public async Task AnUnclearQuantity_IsTakenOver_WhenItIsPaidFor()
    {
        var (site, subscription) = await SubscribeAsync(hasDelivery: false);
        site.OnUpdateQuantity = (_, _, _) => ProviderSubscriptionResult.Unknown("No answer.");
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, 3)).Success.ShouldBeFalse();

        ShouldSend(await site.RenewAsync(subscription, 30m), 3);
        (await GetShownAsync(site, subscription)).ShouldBe(30m);
    }

    private async Task<(SubscriptionRenewalTestHost Site, Subscription Subscription)> SubscribeAsync(bool hasDelivery = true)
    {
        var site = new SubscriptionRenewalTestHost(_fixture)
        {
            OnUpdateAmount = r => ProviderSubscriptionResult.Succeeded(
                r.ProviderSubscriptionId, SubscriptionStatus.Active, providerPlanId: $"P-{(int)r.RenewalTotal}", approvalRedirectUrl: Approval),
            OnUpdateQuantity = (id, _, _) => ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active, approvalRedirectUrl: Approval)
        };
        return (site, await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m, hasFreeRenewalShipping: !hasDelivery)));
    }

    private static async Task ChangeAsync(SubscriptionRenewalTestHost site, Subscription subscription, int quantity) =>
        (await site.Subscriptions.UpdateQuantityAsync(subscription.Id, quantity)).Success.ShouldBeTrue();

    private static async Task<decimal> GetShownAsync(SubscriptionRenewalTestHost site, Subscription subscription) =>
        (await site.Subscriptions.GetDetailByIdAsync(subscription.Id))!.RenewalTotal;

    private static List<string> GetWarnings(Invoice renewal) =>
        renewal.Notes.Where(n => n.Author == "System" && n.Description != "Manual order created").Select(n => n.Description!).ToList();

    private static void ShouldSend(Invoice renewal, int quantity)
    {
        var order = renewal.Orders!.Single();
        (order.LineItems!.Single().Quantity, order.Status)
            .ShouldBe((quantity, OrderStatus.ReadyToFulfill), OrderHoldState.GetDetails(order).Reason);
    }
}
