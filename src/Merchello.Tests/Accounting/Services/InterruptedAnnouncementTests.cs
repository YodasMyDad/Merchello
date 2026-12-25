using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Notifications.Aggregate;
using Merchello.Core.Notifications.Invoice;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// The site stops while a new, paid order is announced. The announcement is finished later: nothing is lost, and no email or
/// webhook is stored twice.
/// </summary>
[Collection("Integration Tests")]
public class InterruptedAnnouncementTests : IClassFixture<ServiceTestFixture>
{
    private static readonly string[] Announced =
    [
        "Email invoice.created", "Email order.created", "Webhook invoice.created", "Webhook order.created", "Webhook order.updated"
    ];

    private static readonly string[] Notifications =
    [
        nameof(InvoiceSavedNotification), nameof(OrderCreatedNotification), nameof(OrderSavedNotification), nameof(InvoiceAggregateChangedNotification)
    ];

    private readonly ServiceTestFixture _fixture;
    private readonly InterruptedSite _site;

    public InterruptedAnnouncementTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _site = new InterruptedSite(fixture);
    }

    [Theory]
    [InlineData("before the first")]
    [InlineData("between the emails and the webhooks")]
    [InlineData("before the last")]
    [InlineData("after the last")]
    public async Task TheSiteStops_TheJobAnnouncesTheRest_Once(string moment)
    {
        var invoice = await CreateOrderAsync();
        (_site.StopsBefore, _site.StopsBetweenEmailsAndWebhooks, _site.StopsAfter) = moment switch
        {
            "before the first" => (typeof(InvoiceSavedNotification), null, null),
            "between the emails and the webhooks" => (null, typeof(OrderCreatedNotification), null),
            "before the last" => (typeof(InvoiceAggregateChangedNotification), null, null),
            _ => ((Type?)null, (Type?)null, typeof(InvoiceAggregateChangedNotification))
        };
        await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id);
        _site.Start();
        var stored = (await _site.GetDeliveriesAsync()).Select(d => (d.Id, d.RequestBody)).ToList();
        (await LoadAsync(invoice.Id)).ExtendedData.ShouldContainKey(Constants.ExtendedDataKeys.NotificationsPublished);

        // The one who did it can still be busy
        await _site.RunJobAsync();
        (await _site.GetDeliveriesAsync()).Count.ShouldBe(stored.Count);

        await _site.LetTimePassAsync();
        _site.Published.Clear();
        await _site.RunJobAsync();

        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        // A webhook that was stored keeps its event ID
        (await _site.GetDeliveriesAsync()).Select(d => (d.Id, d.RequestBody)).ToList().ShouldSatisfyAllConditions(all => stored.ShouldBeSubsetOf(all));
        _site.Published.ShouldBe(Notifications);
        await ShouldBeDoneAsync(invoice.Id);
    }

    [Fact]
    public async Task NothingStops_ItIsAnnouncedOnce_AndLeavesNoMark()
    {
        var invoice = await CreateOrderAsync();

        (await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id)).ShouldBeTrue();
        (await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id)).ShouldBeTrue();

        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        _site.Published.ShouldBe(Notifications);
        await ShouldBeDoneAsync(invoice.Id);
    }

    /// <summary>The shopper opens the confirmation page again, or the gateway repeats its webhook, before the job runs.</summary>
    [Fact]
    public async Task TheNextRequestForTheOrder_AnnouncesTheRestToo()
    {
        var invoice = await CreateOrderAsync();
        _site.StopsBetweenEmailsAndWebhooks = typeof(OrderCreatedNotification);
        await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id);
        _site.Start();
        (await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id)).ShouldBeTrue();
        (await _site.GetOutboxAsync()).Count.ShouldBeLessThan(Announced.Length, "another server can still be busy with it");
        await _site.LetTimePassAsync();

        await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id);

        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        await ShouldBeDoneAsync(invoice.Id);
    }

    /// <summary>An error takes back the claim for the next request. When there is none, the job does it.</summary>
    [Fact]
    public async Task AnErrorAndNoNextRequest_TheJobAnnouncesIt()
    {
        var invoice = await CreateOrderAsync();
        var hasFailed = false;
        _site.OnPublishing = notification =>
        {
            if (notification is OrderSavedNotification && !hasFailed)
            {
                hasFailed = true;
                throw new InvalidOperationException("Something failed.");
            }

            return Task.CompletedTask;
        };
        (await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id)).ShouldBeFalse();
        (await LoadAsync(invoice.Id)).ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.NotificationsPublished);
        await _site.LetTimePassAsync();

        await _site.RunJobAsync();

        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        await ShouldBeDoneAsync(invoice.Id);
    }

    /// <summary>The first write claims the order, before there is a mark that the job could find. The second removes the mark.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task AWriteLosesADeadlock_TheOrderIsAnnouncedOnce_AtOnce(int write)
    {
        var invoice = await CreateOrderAsync();
        var deadlock = new DeadlockOnce("merchelloInvoices", occurrence: write);
        var site = new InterruptedSite(_fixture, deadlock);

        (await site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id)).ShouldBeTrue();

        deadlock.Count.ShouldBe(1);
        site.Published.ShouldBe(Notifications);
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        await ShouldBeDoneAsync(invoice.Id);
    }

    [Fact]
    public async Task TheJobLosesADeadlockWhileItLooks_ItStillAnnouncesTheOrder()
    {
        var invoice = await InterruptAsync();
        var deadlock = new DeadlockOnce("LIKE", "SELECT");
        var site = new InterruptedSite(_fixture, deadlock);

        await site.RunJobAsync();

        deadlock.Count.ShouldBe(1);
        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        await ShouldBeDoneAsync(invoice.Id);
    }

    [Fact]
    public async Task TwoServersRunTheJobAtOnce_ItIsAnnouncedOnce()
    {
        var invoice = await InterruptAsync();
        var other = new InterruptedSite(_fixture);

        await InterruptedSite.RunAtOnceAsync(() => _site.RunJobAsync(), () => other.RunJobAsync());

        (await _site.GetOutboxAsync()).ShouldBe(Announced);
        _site.Published.Concat(other.Published).ShouldBe(Notifications);
        await ShouldBeDoneAsync(invoice.Id);
    }

    [Theory]
    [InlineData("the invoice is cancelled")]
    [InlineData("an order is cancelled")]
    [InlineData("it is refunded")]
    [InlineData("staff changed it")]
    [InlineData("the customer is erased")]
    public async Task TheOrderIsNotTheSameAnyMore_ItIsLeftAlone_AndStaffAreTold(string change)
    {
        var invoice = await InterruptAsync();
        await ChangeAsync(_fixture, invoice.Id, change);

        await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id);
        await _site.RunJobAsync();
        await _site.RunJobAsync();

        _site.Published.ShouldBeEmpty();
        (await _site.GetOutboxAsync()).ShouldBeEmpty();
        await ShouldBeDoneAsync(invoice.Id);
        (await LoadAsync(invoice.Id)).Notes.Count(n => n is { Author: "System", VisibleToCustomer: false } && n.Description!.Contains("The site stopped"))
            .ShouldBe(1);
    }

    /// <summary>Orders from before the upgrade, imported orders and orders that nobody confirmed have no mark.</summary>
    [Fact]
    public async Task AnOrderWithoutTheMark_IsNeverAnnounced()
    {
        var confirmed = await CreateOrderAsync();
        var imported = await CreateOrderAsync();
        var notConfirmed = await CreateOrderAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            (await db.Invoices.SingleAsync(i => i.Id == confirmed.Id)).ExtendedData =
                new Dictionary<string, object> { [Constants.ExtendedDataKeys.NotificationsPublished] = true };
            (await db.Payments.SingleAsync(p => p.InvoiceId == imported.Id)).PaymentProviderAlias = Constants.PaymentProviders.Aliases.Imported;
            await db.SaveChangesAsync();
        }

        await _site.RunJobAsync();

        _site.Published.ShouldBeEmpty();
        (await _site.GetOutboxAsync()).ShouldBeEmpty();
        (await LoadAsync(notConfirmed.Id)).ExtendedData.ShouldNotContainKey(Constants.ExtendedDataKeys.NotificationsPublished);
    }

    [Fact]
    public async Task TheSiteStopsEveryTime_StaffAreToldAndItEnds()
    {
        var invoice = await InterruptAsync();
        for (var i = 0; i < 3; i++)
        {
            _site.StopsBefore = typeof(InvoiceSavedNotification);
            await _site.RunJobAsync();
            _site.Start();
            await _site.LetTimePassAsync();
        }

        await _site.RunJobAsync();
        await _site.RunJobAsync();

        _site.Published.ShouldBeEmpty();
        await ShouldBeDoneAsync(invoice.Id);
        (await LoadAsync(invoice.Id)).Notes.Count(n => n.Description!.Contains("several times")).ShouldBe(1);
    }

    /// <summary>The changes after which interrupted work is left alone.</summary>
    internal static async Task ChangeAsync(ServiceTestFixture fixture, Guid invoiceId, string change)
    {
        await using var db = fixture.CreateDbContext();
        var invoice = await db.Invoices.Include(i => i.Orders).Include(i => i.Payments).SingleAsync(i => i.Id == invoiceId);
        switch (change)
        {
            case "the invoice is cancelled":
                invoice.IsCancelled = true;
                break;
            case "an order is cancelled":
                invoice.Orders!.First().Status = OrderStatus.Cancelled;
                break;
            case "it is refunded":
                var payment = invoice.Payments!.Single();
                db.Payments.Add(new Payment
                {
                    Id = Guid.NewGuid(),
                    InvoiceId = invoiceId,
                    ParentPaymentId = payment.Id,
                    Amount = -1m,
                    CurrencyCode = payment.CurrencyCode,
                    PaymentType = PaymentType.PartialRefund,
                    PaymentSuccess = true,
                    TransactionId = $"re_{Guid.NewGuid():N}"
                });
                break;
            case "staff changed it":
                invoice.Notes.Add(new InvoiceNote { DateCreated = DateTime.UtcNow, AuthorId = Guid.NewGuid(), Author = "Staff", Description = "Changed" });
                break;
            case "the customer is erased":
                (await db.Customers.SingleAsync(c => c.Id == invoice.CustomerId)).IsAnonymized = true;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        await db.SaveChangesAsync();
    }

    private async Task<Invoice> InterruptAsync()
    {
        var invoice = await CreateOrderAsync();
        _site.StopsBefore = typeof(InvoiceSavedNotification);
        await _site.Invoices.TryPublishDeferredInvoiceNotificationsAsync(invoice.Id);
        _site.Start();
        await _site.LetTimePassAsync();
        return invoice;
    }

    private async Task<Invoice> CreateOrderAsync()
    {
        await using (var db = _fixture.CreateDbContext())
        {
            if (!await db.WebhookSubscriptions.AnyAsync())
            {
                await _site.SubscribeToAsync("invoice.created", "order.created", "order.updated");
            }
        }

        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 75m, customer: data.CreateCustomer($"{Guid.NewGuid():N}@example.com"));
        data.CreateOrder(invoice, status: OrderStatus.ReadyToFulfill);
        data.CreatePayment(invoice, 75m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private async Task ShouldBeDoneAsync(Guid invoiceId)
    {
        var data = (await LoadAsync(invoiceId)).ExtendedData;
        data.ShouldContainKey(Constants.ExtendedDataKeys.NotificationsPublished);
        data.ShouldNotContainKey(UnfinishedWork.AnnouncementsKey);
        var before = (await _site.GetOutboxAsync()).Count;
        await _site.LetTimePassAsync();
        await _site.RunJobAsync();
        (await _site.GetOutboxAsync()).Count.ShouldBe(before);
    }

    private async Task<Invoice> LoadAsync(Guid id)
    {
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == id);
    }
}
