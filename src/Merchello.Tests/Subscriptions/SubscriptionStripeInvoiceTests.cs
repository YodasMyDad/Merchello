using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DigitalProducts.Services.Parameters;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Subscription;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using Subscription = Merchello.Core.Subscriptions.Models.Subscription;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// Stripe also makes invoices that are not for the next period, such as when a delivery is skipped or a price is prorated.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionStripeInvoiceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionStripeInvoiceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fixture.TaxProviderManagerMock
            .Setup(m => m.GetShippingTaxConfigurationAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ShippingTaxConfigurationResult.Proportional());
    }

    // https://docs.stripe.com/billing/subscriptions/billing-cycle: a new trial end makes an invoice of 0.00
    [Fact]
    public async Task ASkippedDelivery_MakesNoOrder_AndStaysSkipped()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);
        (await site.Subscriptions.SkipNextDeliveryAsync(subscription.Id)).Success.ShouldBeTrue();
        var skipped = await LoadAsync();
        skipped.NextDeliverySkippedUntilUtc.ShouldNotBeNull();

        var webhook = await new StripeInvoiceWebhook
        {
            SubscriptionId = subscription.ProviderSubscriptionId,
            Reason = "subscription_update",
            Lines = [new(0, End: skipped.NextDeliverySkippedUntilUtc)]
        }.SendAsync();
        await site.HandleAsync(webhook);

        webhook.EventType.ShouldBe(WebhookEventType.Unknown);
        var after = await LoadAsync();
        (after.NextDeliverySkippedUntilUtc, after.NextBillingDate).ShouldBe((skipped.NextDeliverySkippedUntilUtc, skipped.NextBillingDate));
        await ShouldHaveInvoicesAsync(1);
        VerifyRenewed(site, Times.Never());
    }

    // The last invoice was unpaid, a delivery was skipped, and then the bank accepted the retry
    [Fact]
    public async Task ARenewalFromBeforeASkip_KeepsTheSkippedDate()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);
        (await site.Subscriptions.SkipNextDeliveryAsync(subscription.Id)).Success.ShouldBeTrue();
        var skipped = await LoadAsync();

        await SendAsync(site, subscription, "subscription_cycle", 1400, 1400, new StripeInvoiceWebhookLine(1400, 1, DateTime.UtcNow.AddDays(-3), DateTime.UtcNow.AddDays(27)));

        var after = await LoadAsync();
        (after.NextDeliverySkippedUntilUtc, after.NextBillingDate, after.CurrentPeriodEnd)
            .ShouldBe((skipped.NextDeliverySkippedUntilUtc, skipped.NextBillingDate, skipped.CurrentPeriodEnd));
        (await GetLastAsync(1400)).Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
    }

    [Fact]
    public async Task TheRenewalAfterASkip_IsAnOrdinaryOne()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);
        (await site.Subscriptions.SkipNextDeliveryAsync(subscription.Id)).Success.ShouldBeTrue();
        var start = (await LoadAsync()).NextDeliverySkippedUntilUtc!.Value;

        await SendAsync(site, subscription, "subscription_cycle", 1400, 1400, new StripeInvoiceWebhookLine(1400, 1, start, start.AddDays(30)));

        (await LoadAsync()).NextDeliverySkippedUntilUtc.ShouldBeNull();
        VerifyRenewed(site, Times.Once());
    }

    // https://docs.stripe.com/tax/reports: Stripe reports an invoice with automatic tax, and its refunds, itself
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ARenewalSaysWhetherStripeReportsItsTax(bool hasAutomaticTax)
    {
        var webhook = await new StripeInvoiceWebhook
        {
            SubscriptionId = "sub_1",
            Reason = "subscription_cycle",
            Paid = 1400,
            Total = 1400,
            HasAutomaticTax = hasAutomaticTax,
            Lines = [new(1400)]
        }.SendAsync();

        webhook.EventType.ShouldBe(WebhookEventType.SubscriptionRenewed);
        webhook.SubscriptionData!.IsTaxReportedByProvider.ShouldBe(hasAutomaticTax);
    }

    // A full discount makes the total 0.00. A credit on the customer's balance leaves the total and nothing to pay.
    [Theory]
    [InlineData(0)]
    [InlineData(1400)]
    public async Task ARegularRenewalWithNothingToPay_IsSent_AndOwesNothing(int total)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);

        await SendAsync(site, subscription, "subscription_cycle", paid: 0, total, new StripeInvoiceWebhookLine(1400));

        var renewal = await GetLastAsync(0);
        renewal.Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill, OrderHoldState.GetDetails(renewal.Orders!.Single()).Reason);
        renewal.Notes.ShouldContain(note => note.Description!.Contains("0.00 GBP instead of 14.00 GBP") && !note.VisibleToCustomer);
        var status = _fixture.GetService<IPaymentService>().CalculatePaymentStatus(new CalculatePaymentStatusParameters
        {
            Payments = renewal.Payments!,
            InvoiceTotal = renewal.Total,
            CurrencyCode = renewal.CurrencyCode
        });
        (status.Status, status.BalanceDue).ShouldBe((InvoicePaymentStatus.Paid, 0m));
        (await FindAsync(InvoicePaymentStatusFilter.Unpaid)).ShouldNotContain(renewal.Id);
        (await FindAsync(InvoicePaymentStatusFilter.Paid)).ShouldContain(renewal.Id);
        VerifyRenewed(site, Times.Once());

        // Also not when staff give it a due date
        renewal.DueDate.ShouldBeNull();
        await using (var db = _fixture.CreateDbContext())
        {
            await db.Invoices.Where(i => i.Id == renewal.Id).ExecuteUpdateAsync(set => set.SetProperty(i => i.DueDate, DateTime.UtcNow.AddDays(-20)));
        }

        var reminders = await new InvoiceReminderService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<IPaymentService>(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            NullLogger<InvoiceReminderService>.Instance).ProcessRemindersAsync(new InvoiceReminderSettings());
        (reminders.DueSoonRemindersSent, reminders.OverdueRemindersSent).ShouldBe((0, 0));

        async Task<List<Guid>> FindAsync(InvoicePaymentStatusFilter filter) =>
            (await _fixture.GetService<IInvoiceService>().QueryInvoices(new InvoiceQueryParameters { PaymentStatusFilter = filter, AmountPerPage = 50 }))
            .Items.Select(i => i.Id).ToList();
    }

    [Theory]
    [InlineData("subscription_update", false)]
    [InlineData("subscription_update", true)]
    [InlineData("automatic_pending_invoice_item_invoice", true)]
    [InlineData("manual", true)]
    public async Task AProration_IsRecorded_ButStartsNoPeriod_AndNothingIsSent(string reason, bool isExtraItem)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);
        var before = await LoadAsync();

        await SendAsync(
            site, subscription, reason, 500, 500,
            new StripeInvoiceWebhookLine(-700) { IsProration = true, IsExtraItem = isExtraItem },
            new StripeInvoiceWebhookLine(1200, 3) { IsProration = true, IsExtraItem = isExtraItem });

        var invoice = await GetLastAsync(500);
        invoice.Payments!.Single().Amount.ShouldBe(5m);
        var order = invoice.Orders!.Single();
        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNull().ShouldContain("5.00 GBP in the middle of a period");
        var after = await LoadAsync();
        (after.Quantity, after.Amount, after.NextBillingDate, after.CurrentPeriodStart, after.CurrentPeriodEnd)
            .ShouldBe((before.Quantity, before.Amount, before.NextBillingDate, before.CurrentPeriodStart, before.CurrentPeriodEnd));
        VerifyRenewed(site, Times.Never());
    }

    [Fact]
    public async Task AProration_GivesNoNewDownloads()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RootProducts.SingleAsync()).IsDigitalProduct = true;
            await db.SaveChangesAsync();
        }

        await SendAsync(site, subscription, "subscription_update", 500, 500, new StripeInvoiceWebhookLine(500) { IsProration = true });

        var invoice = await GetLastAsync(500);
        invoice.Orders!.Single().Status.ShouldBe(OrderStatus.Completed);
        invoice.Notes.ShouldContain(note => note.Description!.Contains("in the middle of a period"));
        site.DigitalProducts.Verify(
            d => d.CreateDownloadLinksWithStatusAsync(It.IsAny<CreateDownloadLinksParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(-300, 0)] // A credit for later
    [InlineData(500, 0)]  // Paid from the customer's balance
    public async Task AProrationWithoutAPayment_IsIgnored(int total, int paid)
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);

        await SendAsync(site, subscription, "subscription_update", paid, total, new StripeInvoiceWebhookLine(total) { IsProration = true });

        await ShouldHaveInvoicesAsync(1);
    }

    // Another interval or billing date starts a period at once, and Stripe bills it in full
    [Fact]
    public async Task AnUpdateThatStartsAPeriod_IsARenewal()
    {
        var site = new SubscriptionRenewalTestHost(_fixture);
        var subscription = await SubscribeAsync(site);
        var end = DateTime.UtcNow.AddDays(90);

        await SendAsync(
            site, subscription, "subscription_update", 1100, 1100,
            new StripeInvoiceWebhookLine(-300) { IsProration = true },
            new StripeInvoiceWebhookLine(1400, 1, DateTime.UtcNow, end));

        (await GetLastAsync(1100)).Orders!.Single().Status.ShouldBe(OrderStatus.ReadyToFulfill);
        (await LoadAsync()).NextBillingDate!.Value.ShouldBe(end, TimeSpan.FromMinutes(1));
        VerifyRenewed(site, Times.Once());
    }

    // A regular invoice can also carry the prorations of the last period. The quantity is on the other line.
    [Fact]
    public async Task ARenewalWithProrations_ReadsTheQuantityOfThePeriod()
    {
        var webhook = await new StripeInvoiceWebhook
        {
            SubscriptionId = "sub_1",
            Reason = "subscription_cycle",
            Paid = 3500,
            Total = 3500,
            Lines = [new(500, 1) { IsProration = true }, new(3000, 3)]
        }.SendAsync();

        (webhook.SubscriptionData!.Quantity, webhook.SubscriptionData.IsRegularRenewal, webhook.SubscriptionData.IsBetweenPeriods).ShouldBe((3, true, false));
    }

    private static async Task<Subscription> SubscribeAsync(SubscriptionRenewalTestHost site) =>
        await site.SubscribeAsync(await site.CreateOrderAsync(price: 10m, deliveryCost: 4m));

    private static async Task SendAsync(
        SubscriptionRenewalTestHost site, Subscription subscription, string reason, long paid, long total, params StripeInvoiceWebhookLine[] lines) =>
        await site.HandleAsync(await new StripeInvoiceWebhook
        {
            SubscriptionId = subscription.ProviderSubscriptionId,
            Reason = reason,
            Paid = paid,
            Total = total,
            Lines = [.. lines]
        }.SendAsync());

    private async Task<Subscription> LoadAsync()
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Subscriptions.AsNoTracking().SingleAsync();
    }

    private async Task<Invoice> GetLastAsync(long paid)
    {
        await using var db = _fixture.CreateDbContext();
        var invoices = await db.Invoices.AsNoTracking().Include(i => i.Orders).Include(i => i.Payments).AsSplitQuery().ToListAsync();
        invoices.Count.ShouldBe(2);
        return invoices.Single(i => i.Source?.DisplayName == "Subscription Renewal" && i.Total == paid / 100m);
    }

    private async Task ShouldHaveInvoicesAsync(int count)
    {
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync(), await db.Orders.CountAsync()).ShouldBe((count, count));
    }

    private static void VerifyRenewed(SubscriptionRenewalTestHost site, Times times) =>
        site.Notifications.Verify(n => n.PublishAsync(It.IsAny<SubscriptionRenewedNotification>(), It.IsAny<CancellationToken>()), times);
}
