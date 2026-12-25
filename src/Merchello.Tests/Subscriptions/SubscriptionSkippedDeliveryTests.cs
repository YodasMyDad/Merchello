using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Notifications.Subscription;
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
/// Stripe makes an invoice of 0.00 when a delivery is skipped, and does not document its billing reason. A renewal that a
/// coupon or a credit covers is 0.00 as well, and has to be sent.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionSkippedDeliveryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly SubscriptionRenewalTestHost _site;

    public SubscriptionSkippedDeliveryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
        _site = new SubscriptionRenewalTestHost(_fixture);
    }

    // The line has no price, or its full price when the customer has a coupon of 100 %
    [Theory]
    [InlineData("subscription_update", 0, true)]
    [InlineData("subscription_update", 0, false)]
    [InlineData("subscription_update", 1400, true)]
    [InlineData("subscription_update", 1400, false)]
    [InlineData("subscription_cycle", 0, true)]
    [InlineData("subscription_cycle", 0, false)]
    [InlineData("subscription_cycle", 1400, true)]
    [InlineData("subscription_cycle", 1400, false)]
    [InlineData("subscription_threshold", 0, false)]
    [InlineData("a_new_reason", 1400, false)]
    public async Task ASkip_MakesNoOrder_WhateverTheReasonIs(string reason, long price, bool hasMetadata)
    {
        var subscription = await SubscribeAsync();
        var skipped = await SkipAsync(subscription);
        var until = skipped.NextDeliverySkippedUntilUtc!.Value;
        var webhook = Bill(subscription, reason, DateTime.UtcNow, until, price, hasMetadata ? until : null);

        await _site.HandleAsync(await webhook.SendAsync());
        await _site.HandleAsync(await webhook.SendAsync());

        await ShouldHaveNoRenewalAsync();
        await ShouldStillBeSkippedAsync(skipped);
    }

    // A credit on the customer's balance leaves the total as it is
    [Fact]
    public async Task ASkip_MakesNoOrder_ForACustomerWithACredit()
    {
        var subscription = await SubscribeAsync();
        var skipped = await SkipAsync(subscription);

        await _site.HandleAsync(await (Bill(subscription, "subscription_update", DateTime.UtcNow, skipped.NextDeliverySkippedUntilUtc!.Value, 1400)
            with { Total = 1400 }).SendAsync());

        await ShouldHaveNoRenewalAsync();
        await ShouldStillBeSkippedAsync(skipped);
    }

    [Theory]
    [InlineData("subscription_update", 0)]
    [InlineData("subscription_cycle", 0)]
    [InlineData("subscription_cycle", 1400)]
    public async Task TheBillOfASkip_CanArriveBeforeMerchelloSavedTheSkip(string reason, long price)
    {
        var subscription = await SubscribeAsync();
        SendDuringSkip(subscription, until => Bill(subscription, reason, DateTime.UtcNow, until, price, until));

        var skipped = await SkipAsync(subscription);

        await ShouldHaveNoRenewalAsync();
        skipped.NextDeliverySkippedUntilUtc.ShouldNotBeNull();
    }

    // Without the date on the bill there is nothing yet that tells what it is for
    [Fact]
    public async Task ABillWithoutAPrice_IsHeld_WhenNoSkipIsKnownYet()
    {
        var subscription = await SubscribeAsync();
        SendDuringSkip(subscription, until => Bill(subscription, "subscription_cycle", DateTime.UtcNow, until, price: 0));

        var skipped = await SkipAsync(subscription);

        await ShouldHoldAsync();
        skipped.NextDeliverySkippedUntilUtc.ShouldNotBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1400)]
    public async Task TheBillOfASkip_CanArriveAfterTheNextRenewal(long price)
    {
        var subscription = await SubscribeAsync();
        var skippedAt = DateTime.UtcNow;
        var until = (await SkipAsync(subscription)).NextDeliverySkippedUntilUtc!.Value;
        await _site.HandleAsync(await (Bill(subscription, "subscription_cycle", until, until.AddMonths(1), 1400, until) with { Paid = 1400, Total = 1400 }).SendAsync());
        var renewed = await LoadAsync();

        await _site.HandleAsync(await Bill(subscription, "subscription_cycle", skippedAt, until, price, until).SendAsync());

        (await LoadRenewalsAsync()).ShouldHaveSingleItem();
        var after = await LoadAsync();
        (after.CurrentPeriodStart, after.NextBillingDate).ShouldBe((renewed.CurrentPeriodStart, renewed.NextBillingDate));
    }

    // Also with a coupon of 100 %, with and without the date that stays in the metadata
    [Theory]
    [InlineData(1400, true)]
    [InlineData(0, true)]
    [InlineData(0, false)]
    public async Task TheFirstRenewalAfterASkip_IsSent(long paid, bool hasMetadata)
    {
        var subscription = await SubscribeAsync();
        var until = (await SkipAsync(subscription)).NextDeliverySkippedUntilUtc!.Value;
        await _site.HandleAsync(await Bill(subscription, "subscription_cycle", DateTime.UtcNow, until, 0, until).SendAsync());

        await _site.HandleAsync(await (Bill(subscription, "subscription_cycle", until, until.AddMonths(1), 1400, hasMetadata ? until : null)
            with { Paid = paid, Total = paid }).SendAsync());

        await ShouldSendAsync();
        var after = await LoadAsync();
        after.NextDeliverySkippedUntilUtc.ShouldBeNull();
        after.NextBillingDate!.Value.ShouldBe(until.AddMonths(1), TimeSpan.FromMinutes(1));
    }

    // Some of the amounts of a line can be after its discount
    [Theory]
    [InlineData(1400)]
    [InlineData(0)]
    public async Task ACouponOnTheLine_IsNoSkip(long amount)
    {
        var subscription = await SubscribeAsync();
        var bill = Bill(subscription, "subscription_cycle", DateTime.UtcNow, DateTime.UtcNow.AddMonths(1), amount);

        await _site.HandleAsync(await (bill with { Lines = [bill.Lines[0] with { Subtotal = 1400 }] }).SendAsync());

        await ShouldSendAsync();
    }

    // The renewal was covered by a coupon, then a delivery was skipped, and only then the webhook arrived
    [Fact]
    public async Task ACoveredRenewalFromBeforeTheSkip_IsSent_AndTheSkipStays()
    {
        var subscription = await SubscribeAsync();
        var skipped = await SkipAsync(subscription);
        var end = skipped.NextDeliverySkippedUntilUtc!.Value.AddMonths(-1);

        await _site.HandleAsync(await Bill(subscription, "subscription_cycle", end.AddMonths(-1).AddDays(-2), end.AddDays(-2), 1400).SendAsync());

        await ShouldSendAsync();
        await ShouldStillBeSkippedAsync(skipped);
    }

    // The period is not what the documentation says, so a covered renewal and the skip look the same
    [Theory]
    [InlineData(5, 1400)]
    [InlineData(5, 0)]
    [InlineData(60, 1400)]
    public async Task ABillOfNothingThatFitsNoPeriod_IsHeld_WhileADeliveryIsSkipped(int endsInDays, long price)
    {
        var subscription = await SubscribeAsync();
        var skipped = await SkipAsync(subscription);

        await _site.HandleAsync(await Bill(
            subscription, "subscription_cycle", DateTime.UtcNow.AddDays(1), skipped.NextDeliverySkippedUntilUtc!.Value.AddDays(endsInDays - 20), price).SendAsync());

        await ShouldHoldAsync();
        await ShouldStillBeSkippedAsync(skipped);
    }

    [Fact]
    public async Task ABillOfNothingForAPeriodThatHasItsOrder_IsHeld_WhileADeliveryIsSkipped()
    {
        var subscription = await SubscribeAsync();
        var skipped = await SkipAsync(subscription);
        var start = skipped.CurrentPeriodStart!.Value;

        await _site.HandleAsync(await Bill(subscription, "subscription_cycle", start, start.AddMonths(1), 1400).SendAsync());

        await ShouldHoldAsync();
    }

    // The renewal was billed, and the customer skipped the next one before its webhook arrived. Both bills are then for the
    // same period, and only a price tells that something was to be sent.
    [Theory]
    [InlineData(1400, true)]
    [InlineData(0, false)]
    public async Task ABillFromTheMomentOfTheSkip_IsHeld_WhenItHasAPrice(long price, bool isHeld)
    {
        var subscription = await SubscribeAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Subscriptions.SingleAsync()).NextBillingDate = DateTime.UtcNow.AddMinutes(-1);
            await db.SaveChangesAsync();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        var skipped = await SkipAsync(subscription);

        await _site.HandleAsync(await Bill(subscription, "subscription_cycle", DateTime.UtcNow, DateTime.UtcNow.AddMonths(1), price).SendAsync());

        await (isHeld ? ShouldHoldAsync() : ShouldHaveNoRenewalAsync());
        await ShouldStillBeSkippedAsync(skipped);
    }

    [Fact]
    public async Task ABillInDoubt_GivesNoNewDownloads()
    {
        var subscription = await SubscribeAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RootProducts.SingleAsync()).IsDigitalProduct = true;
            await db.SaveChangesAsync();
        }

        await _site.HandleAsync(await Bill(subscription, "subscription_cycle", DateTime.UtcNow, DateTime.UtcNow.AddMonths(1), price: 0).SendAsync());

        (await LoadRenewalsAsync()).Single().Notes.ShouldContain(note => note.Description!.Contains("skipped delivery") && !note.VisibleToCustomer);
        _site.DigitalProducts.Verify(
            d => d.CreateDownloadLinksWithStatusAsync(It.IsAny<CreateDownloadLinksParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyRenewed(Times.Never());
    }

    private async Task<Subscription> SubscribeAsync() =>
        await _site.SubscribeAsync(await _site.CreateOrderAsync(price: 10m, deliveryCost: 4m));

    private async Task<Subscription> SkipAsync(Subscription subscription)
    {
        var result = await _site.Subscriptions.SkipNextDeliveryAsync(subscription.Id);
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        return await LoadAsync();
    }

    private void SendDuringSkip(Subscription subscription, Func<DateTime, StripeInvoiceWebhook> getBill) =>
        _site.OnSkip = async (id, until) =>
        {
            await _site.HandleAsync(await getBill(until).SendAsync());
            return ProviderSubscriptionResult.Succeeded(id, SubscriptionStatus.Active, nextBillingDateUtc: until);
        };

    private static StripeInvoiceWebhook Bill(
        Subscription subscription, string reason, DateTime start, DateTime end, long price, DateTime? skippedUntil = null) => new()
    {
        SubscriptionId = subscription.ProviderSubscriptionId,
        Reason = reason,
        SkippedUntil = skippedUntil,
        Lines = [new(price, 1, start, end)]
    };

    private async Task<Subscription> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Subscriptions.AsNoTracking().SingleAsync();
    }

    private async Task<List<Invoice>> LoadRenewalsAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var invoices = await db.Invoices.AsNoTracking().Include(i => i.Orders).ToListAsync();
        return invoices.Where(i => i.Source?.DisplayName == "Subscription Renewal").ToList();
    }

    private async Task ShouldHaveNoRenewalAsync()
    {
        (await LoadRenewalsAsync()).ShouldBeEmpty();
        VerifyRenewed(Times.Never());
    }

    private async Task ShouldSendAsync()
    {
        (await LoadRenewalsAsync()).Single().Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
        VerifyRenewed(Times.Once());
    }

    private async Task ShouldHoldAsync()
    {
        var order = (await LoadRenewalsAsync()).Single().Orders!.Single();
        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNull().ShouldContain("skipped delivery");
        VerifyRenewed(Times.Never());
    }

    private async Task ShouldStillBeSkippedAsync(Subscription skipped)
    {
        var after = await LoadAsync();
        (after.NextDeliverySkippedUntilUtc, after.NextBillingDate, after.CurrentPeriodEnd)
            .ShouldBe((skipped.NextDeliverySkippedUntilUtc, skipped.NextBillingDate, skipped.CurrentPeriodEnd));
    }

    private void VerifyRenewed(Times times) =>
        _site.Notifications.Verify(n => n.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()), times);
}
