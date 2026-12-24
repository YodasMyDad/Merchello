using System.Collections.Concurrent;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Payments.Models;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shared.Services.Interfaces;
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
            (ILogger<UcpOrderWebhookHandler>)new RecordingWarningLogger<UcpOrderWebhookHandler>(messages));
        var refund = new Payment { InvoiceId = invoice.Id };

        await handler.HandleAsync(new PaymentRefundedNotification(refund, refund), CancellationToken.None);

        messages.ShouldHaveSingleItem().ShouldStartWith("Error: ");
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

    private OutboundDeliveryJob CreateJob() => new(
        fixture.GetService<IServiceScopeFactory>(),
        fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
        Mock.Of<ISeedDataInstallationState>(),
        Options.Create(new WebhookSettings()),
        Options.Create(new EmailSettings()),
        Mock.Of<IRuntimeState>(),
        NullLogger<OutboundDeliveryJob>.Instance);
}
