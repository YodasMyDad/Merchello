using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Auditing.Handlers;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.DigitalProducts.Handlers;
using Merchello.Core.DigitalProducts.Services.Interfaces;
using Merchello.Core.Notifications;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Protocols.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Upsells.Models;
using Merchello.Core.Upsells.Services;
using Merchello.Core.Upsells.Services.Interfaces;
using Merchello.Core.Upsells.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>
/// Verifies crash recovery via <see cref="UnfinishedOrderJob"/> for:
/// - F6: post-payment handlers (payment emails/webhooks deduplicated by payment ID, digital downloads,
///   timeline/audit dedup, and skipping post-purchase upsell hold windows during replay);
/// - N-277: UCP order lifecycle webhooks (<c>order.created</c>, order status changes, shipments, refunds).
/// </summary>
[Collection("Integration Tests")]
public class InterruptedPaymentAndUcpEventsTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly InterruptedSite _site;
    private readonly PaymentService _payments;

    public InterruptedPaymentAndUcpEventsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _site = new InterruptedSite(fixture);
        _payments = ActivatorUtilities.CreateInstance<PaymentService>(fixture.ServiceProvider, _site, _site.ScopeProvider);
    }

    [Theory]
    [InlineData("before")]
    [InlineData("between")]
    public async Task F6_PaymentCreatedInterrupted_JobReplaysMissingDeliveriesOnceWithoutDuplicates(string moment)
    {
        await _site.SubscribeToAsync("payment.created", "payment.captured");
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 50m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        if (moment == "before")
        {
            _site.StopsBefore = typeof(PaymentCreatedNotification);
        }
        else
        {
            _site.StopsBetweenEmailsAndWebhooks = typeof(PaymentCreatedNotification);
        }

        var recorded = await _payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = "tx_f6_1",
            Amount = 50m
        });
        recorded.Success.ShouldBeTrue();
        _site.Start();

        await using (var db = _fixture.CreateDbContext())
        {
            var saved = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            saved.ExtendedData.ShouldContainKey(UnfinishedWork.PaymentKey);
        }

        // Lease still active -> job leaves it alone
        await _site.RunJobAsync();
        var beforeLease = await _site.GetOutboxAsync();
        beforeLease.Count.ShouldBe(moment == "before" ? 0 : 1);

        // Lease expires -> job replays PaymentCreatedNotification; RepeatedNotifications deduplicates already-stored email
        await _site.LetTimePassAsync();
        await _site.RunJobAsync();
        await _site.RunJobAsync();

        var outbox = await _site.GetOutboxAsync();
        outbox.ShouldBe(["Email payment.created", "Webhook payment.captured"]);

        await using (var db = _fixture.CreateDbContext())
        {
            var saved = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            saved.ExtendedData.ShouldNotContainKey(UnfinishedWork.PaymentKey);
        }
    }

    [Fact]
    public async Task F6_PaymentNotInterrupted_ClearsPaymentFollowUpMarkImmediately()
    {
        await _site.SubscribeToAsync("payment.created", "payment.captured");
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 40m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var recorded = await _payments.RecordManualPaymentAsync(new RecordManualPaymentParameters
        {
            InvoiceId = invoice.Id,
            Amount = 40m,
            PaymentMethod = "Cash"
        });
        recorded.Success.ShouldBeTrue();

        await using var db = _fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        saved.ExtendedData.ShouldNotContainKey(UnfinishedWork.PaymentKey);
    }

    [Fact]
    public async Task F6_RepeatedNotifications_SkipsPostPurchaseAndDeduplicatesTimelineAndAudit()
    {
        var data = _fixture.CreateDataBuilder();
        var invoice = data.CreateInvoice(total: 60m);
        var payment = data.CreatePayment(invoice, amount: 60m);
        payment.PaymentProviderAlias = "stripe";
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        payment.Invoice = invoice;
        var notification = new PaymentCreatedNotification(payment);

        var timelineHandler = ActivatorUtilities.CreateInstance<InvoiceTimelineHandler>(_fixture.ServiceProvider);
        var auditHandler = ActivatorUtilities.CreateInstance<AuditTrailHandler>(_fixture.ServiceProvider);

        // First run writes one timeline note and one audit entry
        await timelineHandler.HandleAsync(notification, CancellationToken.None);
        await auditHandler.HandleAsync(notification, CancellationToken.None);

        int notesAfterFirstRun;
        await using (var dbBefore = _fixture.CreateDbContext())
        {
            notesAfterFirstRun = (await dbBefore.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Notes.Count;
        }

        var postPurchaseMock = new Mock<IPostPurchaseUpsellService>();
        var postPurchaseHandler = new PaymentPostPurchaseHandler(
            postPurchaseMock.Object,
            _fixture.PaymentProviderManagerMock.Object,
            Options.Create(new UpsellSettings { EnablePostPurchase = true }),
            NullLogger<PaymentPostPurchaseHandler>.Instance);

        var repeated = await RepeatedNotifications.LoadAsync(_site.ScopeProvider, invoice.Id, DateTime.UtcNow.AddMinutes(-5));
        using (repeated.Begin())
        {
            await timelineHandler.HandleAsync(notification, CancellationToken.None);
            await auditHandler.HandleAsync(notification, CancellationToken.None);
            await postPurchaseHandler.HandleAsync(notification, CancellationToken.None);
        }

        postPurchaseMock.Verify(
            s => s.InitializePostPurchaseAsync(It.IsAny<InitializePostPurchaseParameters>(), It.IsAny<CancellationToken>()),
            Times.Never);

        await using var db = _fixture.CreateDbContext();
        var savedInvoice = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
        savedInvoice.Notes.Count.ShouldBe(notesAfterFirstRun);
        savedInvoice.Notes.Count(n => n.Description?.Contains("via stripe", StringComparison.OrdinalIgnoreCase) == true).ShouldBe(1);
        (await db.AuditTrailEntries.CountAsync(e => e.EntityId == payment.Id && e.EntityType == "Payment")).ShouldBe(1);
    }

    [Fact]
    public async Task N277_UcpOrderCreatedAndStatusChangeInterrupted_JobQueuesUcpWebhooksOnce()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "US");
        var shippingOption = data.CreateShippingOption("Standard", warehouse, fixedCost: 0m);
        var invoice = data.CreateInvoice(total: 75m);
        invoice.Source = new InvoiceSource
        {
            Type = Constants.InvoiceSources.Ucp,
            SourceId = "https://agent.example.com/profile",
            Metadata = new Dictionary<string, object>
            {
                [Constants.UcpMetadataKeys.WebhookUrl] = "https://agent.example.com/webhooks/orders"
            }
        };
        var order = data.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        data.CreateLineItem(order, name: "Item", amount: 75m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var sessionStore = _fixture.GetService<IProtocolSessionStore>();
        var session = new ProtocolSession
        {
            Id = Guid.NewGuid(),
            Protocol = ProtocolAliases.Ucp,
            SessionType = "checkout",
            AgentId = "https://agent.example.com/profile",
            Status = ProtocolSessionStatuses.CompleteInProgress,
            StateJson = "{}",
            CreatedAtUtc = DateTimeOffset.UtcNow,
            UpdatedAtUtc = DateTimeOffset.UtcNow,
            ExpiresAtUtc = DateTimeOffset.UtcNow.AddHours(6)
        };
        await sessionStore.UpsertAsync(session);

        // Simulate crash right after TryCompleteAsync commits Completed (ProtocolSessionCompletedNotification never fires)
        (await sessionStore.TryCompleteAsync(session.Id, invoice.Id)).ShouldBeTrue();

        await using (var db = _fixture.CreateDbContext())
        {
            var afterComplete = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            afterComplete.ExtendedData.ShouldContainKey(UnfinishedWork.UcpOrderEventKey);
        }

        // Advance past 15-minute lease and run UnfinishedOrderJob
        await _site.LetTimePassAsync();
        await _site.RunJobAsync();
        await _site.RunJobAsync();

        await using (var db = _fixture.CreateDbContext())
        {
            var deliveries = await db.OutboundDeliveries.AsNoTracking()
                .Where(d => d.DeliveryType == OutboundDeliveryType.UcpWebhook && d.EntityId == invoice.Id)
                .ToListAsync();
            deliveries.Count.ShouldBe(1);
            deliveries[0].Topic.ShouldBe("order.created");

            var cleaned = await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id);
            cleaned.ExtendedData.ShouldNotContainKey(UnfinishedWork.UcpOrderEventKey);
        }

        // Now simulate a direct Order status change to Shipped where the process dies before UcpOrderWebhookHandler runs
        await using (var db = _fixture.CreateDbContext())
        {
            var trackedOrder = await db.Orders.SingleAsync(o => o.Id == order.Id);
            trackedOrder.Status = OrderStatus.Shipped;
            await db.SaveChangesAsync();
        }

        await _site.LetTimePassAsync();
        await _site.RunJobAsync();

        await using (var db = _fixture.CreateDbContext())
        {
            var deliveries = await db.OutboundDeliveries.AsNoTracking()
                .Where(d => d.DeliveryType == OutboundDeliveryType.UcpWebhook && d.EntityId == invoice.Id)
                .OrderBy(d => d.DateCreated)
                .ToListAsync();
            deliveries.Select(d => d.Topic).ShouldBe(["order.created", "order.shipped"]);
        }
    }
}
