using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Protocols;

/// <summary>
/// An event that is kept without its content, because its order was too busy, is sent with the state of the order at the
/// moment that the job adds the content.
/// </summary>
[Collection("Integration Tests")]
public class UcpKeptEventTests(ServiceTestFixture fixture)
{
    private static readonly TimeSpan Limit = TimeSpan.FromMinutes(1);

    [Fact]
    public async Task KeptEvent_IsNotSentBeforeItHasItsContent_AndThenOnce()
    {
        var invoice = await SeedAsync();
        var eventId = Guid.NewGuid();
        await KeepAsync(eventId, invoice.Id);
        await KeepAsync(eventId, invoice.Id);
        var deliveries = fixture.GetService<IUcpWebhookDeliveryService>();

        (await deliveries.DeliverAsync(eventId)).ShouldBeFalse();
        await deliveries.ProcessPendingAsync();
        fixture.GetService<MockHttpMessageHandler>().ReceivedRequests.ShouldBeEmpty();

        await using var db = fixture.CreateDbContext();
        await db.Invoices.ExecuteUpdateAsync(s => s.SetProperty(i => i.SubTotal, 80m).SetProperty(i => i.Tax, 0m).SetProperty(i => i.Total, 80m));
        await CompleteAsync();
        await CompleteAsync();
        await deliveries.ProcessPendingAsync();

        var row = await db.OutboundDeliveries.AsNoTracking().SingleAsync();
        (row.Id, row.EntityType, row.EntityId, row.Topic, row.Status).ShouldBe(
            (eventId, "Invoice", invoice.Id, "order.adjusted", OutboundDeliveryStatus.Succeeded));
        UcpTestAgent.TotalIn(row.RequestBody!).ShouldBe(8_000);
        fixture.GetService<MockHttpMessageHandler>().ReceivedRequests.Count.ShouldBe(1);
    }

    /// <summary>An order that nobody pays through an agent, and one that is gone.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeptEventThatNoAgentWaitsFor_IsRemoved(bool isGone)
    {
        var invoice = await SeedAsync(isUcp: false);
        await KeepAsync(Guid.NewGuid(), isGone ? Guid.NewGuid() : invoice.Id);

        await CompleteAsync();

        await using var db = fixture.CreateDbContext();
        (await db.OutboundDeliveries.AnyAsync()).ShouldBeFalse();
    }

    [Fact]
    public async Task LaterEventOfTheOrder_DoesNotWaitForAKeptOne()
    {
        var invoice = await SeedAsync();
        await KeepAsync(Guid.NewGuid(), invoice.Id);
        var payment = new Payment { InvoiceId = invoice.Id };

        await ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(fixture.ServiceProvider)
            .HandleAsync(new PaymentRefundedNotification(payment, payment), CancellationToken.None);

        fixture.GetService<MockHttpMessageHandler>().ReceivedRequests.Count.ShouldBe(1);
    }

    private async Task<Invoice> SeedAsync(bool isUcp = true)
    {
        fixture.ResetDatabase();
        fixture.GetService<MockHttpMessageHandler>().Reset();
        var builder = fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 100m);
        if (isUcp)
        {
            UcpTestAgent.MakeUcp(invoice);
        }

        await builder.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }

    private Task KeepAsync(Guid eventId, Guid invoiceId) =>
        new UcpKeptEvents(fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(), fixture.ServiceProvider.GetService<IStoreContext>(), NullLogger.Instance)
            .KeepAsync(eventId, new UcpEventSource("order.adjusted", InvoiceId: invoiceId), storeId: null, CancellationToken.None);

    private Task CompleteAsync() =>
        ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(fixture.ServiceProvider).CompleteKeptEventsAsync(Limit, CancellationToken.None);
}
