using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Notifications.Shipment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An event that the database does not take is reported as an error, and the delivery job tries again.
/// </summary>
[Collection("Integration Tests")]
public class UcpUnstoredEventTests(ServiceTestFixture fixture)
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EventThatCannotBeStored_IsStoredByTheJob_WithTheStateOfThatMoment(bool isCancelledByItself)
    {
        fixture.ResetDatabase();
        var agent = fixture.GetService<MockHttpMessageHandler>();
        agent.Reset();
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        UcpTestAgent.MakeUcp(invoice);
        await builder.SaveChangesAsync();

        var brokenStore = new Mock<IUcpWebhookDeliveryService>();
        brokenStore
            .Setup(s => s.QueueAsync(
                It.IsAny<Guid>(), It.IsAny<Invoice>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(isCancelledByItself
                ? new TaskCanceledException("The database does not answer")
                : new TimeoutException("The database does not answer"));
        var messages = new ConcurrentQueue<string>();
        var handler = ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(
            fixture.ServiceProvider,
            brokenStore.Object,
            CreateFullDatabase(),
            (ILogger<UcpOrderWebhookHandler>)new RecordingWarningLogger<UcpOrderWebhookHandler>(messages));
        var refund = new Payment { InvoiceId = invoice.Id };

        await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);

        messages.Where(m => m.StartsWith("Error: ")).ShouldHaveSingleItem();
        await handler.StoreUnstoredEventsAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        await using var db = fixture.CreateDbContext();
        (await db.OutboundDeliveries.AnyAsync()).ShouldBeFalse();

        // The order changes before the database works again.
        await db.Invoices.ExecuteUpdateAsync(s => s
            .SetProperty(i => i.SubTotal, 80m)
            .SetProperty(i => i.Tax, 0m)
            .SetProperty(i => i.Total, 80m));
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);

        var row = await db.OutboundDeliveries.AsNoTracking().SingleAsync();
        row.Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        row.Topic.ShouldBe("order.adjusted");
        UcpTestAgent.TotalIn(row.RequestBody!).ShouldBe(8_000);
        agent.ReceivedRequests.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("order status", "order.shipped")]
    [InlineData("shipment created", "order.shipped")]
    [InlineData("shipment status", "order.shipped")]
    [InlineData("shipment saved", "order.delivered")]
    [InlineData("refund", "order.adjusted")]
    public async Task OrderThatCannotBeRead_StillGivesAnEvent(string change, string expectedEvent)
    {
        var (order, shipment) = await SeedUcpShipmentAsync();
        var brokenReads = new Mock<IInvoiceService>();
        brokenReads.Setup(s => s.GetInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The database does not answer"));
        brokenReads.Setup(s => s.GetOrderWithDetailsAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The database does not answer"));
        var handler = CreateHandler(brokenReads.Object);

        await (change switch
        {
            "order status" => handler.HandleAsync(
                new OrderStatusChangedNotification(order, OrderStatus.Processing, OrderStatus.Shipped), CancellationToken.None),
            "shipment created" => handler.HandleAsync(new ShipmentCreatedNotification(shipment), CancellationToken.None),
            "shipment status" => handler.HandleAsync(
                new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Preparing, ShipmentStatus.Shipped), CancellationToken.None),
            "shipment saved" => handler.HandleAsync(new ShipmentSavedNotification(Delivered(shipment)), CancellationToken.None),
            _ => handler.HandleAsync(
                new PaymentRefundedNotification(new Payment { InvoiceId = order.InvoiceId }, new Payment { InvoiceId = order.InvoiceId }),
                CancellationToken.None)
        });
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        var row = await db.OutboundDeliveries.AsNoTracking().SingleAsync();
        row.Topic.ShouldBe(expectedEvent);
        row.EntityId.ShouldBe(order.InvoiceId);
        fixture.GetService<MockHttpMessageHandler>().ReceivedRequests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task OrderOfAShopper_ThatCannotBeRead_GivesNoEvent()
    {
        var (order, _) = await SeedUcpShipmentAsync(isUcp: false);
        var brokenReads = new Mock<IInvoiceService>();
        brokenReads.Setup(s => s.GetInvoiceAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The database does not answer"));

        await CreateHandler(brokenReads.Object).HandleAsync(
            new OrderStatusChangedNotification(order, OrderStatus.Processing, OrderStatus.Shipped), CancellationToken.None);
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        (await db.OutboundDeliveries.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task DeliveredEventKeptInMemory_IsNotSentAgain_WhenALaterSaveSendsIt()
    {
        var (_, shipment) = await SeedUcpShipmentAsync();
        Delivered(shipment);
        List<Guid> failedIds = [];
        var brokenStore = new Mock<IUcpWebhookDeliveryService>();
        brokenStore
            .Setup(s => s.QueueAsync(
                Capture.In(failedIds), It.IsAny<Invoice>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("The database does not answer"));

        await CreateHandler(brokenStore.Object, CreateFullDatabase()).HandleAsync(
            new ShipmentStatusChangedNotification(shipment, ShipmentStatus.Shipped, ShipmentStatus.Delivered), CancellationToken.None);
        await CreateHandler().HandleAsync(new ShipmentSavedNotification(shipment), CancellationToken.None);
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        var row = await db.OutboundDeliveries.AsNoTracking().SingleAsync();
        row.Topic.ShouldBe("order.delivered");
        row.Id.ShouldBe(failedIds.ShouldHaveSingleItem(), "the agent recognises an event by its ID");
        fixture.GetService<MockHttpMessageHandler>().ReceivedRequests.Count.ShouldBe(1);
    }

    /// <summary>The order can be read, but the database is too busy a moment later, before the event is stored.</summary>
    [Fact]
    public async Task DatabaseThatIsBusyAfterTheOrderWasRead_StillKeepsTheEvent()
    {
        var (order, _) = await SeedUcpShipmentAsync();
        var busy = InterruptedService<IUcpWebhookDeliveryService>.Create(
            fixture.GetService<IUcpWebhookDeliveryService>(),
            () => throw new TimeoutException("The database does not answer"),
            nameof(IUcpWebhookDeliveryService.GetPositionAsync));
        var refund = new Payment { InvoiceId = order.InvoiceId };

        await CreateHandler(busy).HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        (await db.OutboundDeliveries.CountAsync()).ShouldBe(1, "the event is only in the memory of this server");
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);
        await CreateJob().ProcessPendingRetriesAsync(CancellationToken.None);
        (await db.OutboundDeliveries.AsNoTracking().SingleAsync()).Status.ShouldBe(OutboundDeliveryStatus.Succeeded);
        fixture.GetService<MockHttpMessageHandler>().ReceivedRequests.Count.ShouldBe(1);
    }

    /// <summary>Takes nothing at all, also not an event without its content.</summary>
    private static IEFCoreScopeProvider<MerchelloDbContext> CreateFullDatabase() =>
        new Mock<IEFCoreScopeProvider<MerchelloDbContext>>(MockBehavior.Strict).Object;

    private async Task<(Order Order, Shipment Shipment)> SeedUcpShipmentAsync(bool isUcp = true)
    {
        fixture.ResetDatabase();
        fixture.GetService<MockHttpMessageHandler>().Reset();
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        if (isUcp)
        {
            UcpTestAgent.MakeUcp(invoice);
        }

        var order = builder.CreateOrder(invoice);
        var shipment = builder.CreateShipment(order);
        shipment.Status = ShipmentStatus.Shipped;
        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return (order, shipment);
    }

    private static Shipment Delivered(Shipment shipment)
    {
        shipment.Status = ShipmentStatus.Delivered;
        return shipment;
    }

    private UcpOrderWebhookHandler CreateHandler(params object[] replacements) =>
        ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(fixture.ServiceProvider, replacements);

    private OutboundDeliveryJob CreateJob() => new(
        fixture.GetService<IServiceScopeFactory>(),
        fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        Mock.Of<ISeedDataInstallationState>(),
        Options.Create(new WebhookSettings()),
        Options.Create(new EmailSettings()),
        Mock.Of<IRuntimeState>(),
        NullLogger<OutboundDeliveryJob>.Instance);
}
