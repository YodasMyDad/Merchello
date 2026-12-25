using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Data;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Services;
using Merchello.Core.Webhooks.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// A transaction that is still open keeps its locks. Deliveries that have nothing to do with it go on.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class OutboundDeliveryLockTests(SqlServerFixture fixture)
{
    [SqlServerTheory]
    [InlineData(OutboundDeliveryType.UcpWebhook)]
    [InlineData(OutboundDeliveryType.Webhook)]
    [InlineData(OutboundDeliveryType.Email)]
    public async Task RowThatSomeoneIsStoring_DoesNotHoldUpOtherDeliveries(OutboundDeliveryType type)
    {
        var services = Reset();
        var subscription = new WebhookSubscription
        {
            Name = "Receiver", Topic = Constants.WebhookTopics.OrderCreated, TargetUrl = UcpTestAgent.Url, Secret = "secret", IsActive = true
        };
        var waiting = CreateRow(type, subscription.Id);
        await using (var db = services.CreateDbContext())
        {
            db.WebhookSubscriptions.Add(subscription);
            db.OutboundDeliveries.Add(waiting);
            await db.SaveChangesAsync();
        }

        await using var other = services.CreateDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        var beingStored = CreateRow(type, subscription.Id);
        other.OutboundDeliveries.Add(beingStored);
        await other.SaveChangesAsync();

        await using var locks = await SqlServerLockWatcher.StartAsync(other);
        using var scope = services.CreateScope();
        if (type == OutboundDeliveryType.UcpWebhook)
        {
            var ucp = scope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>();
            (await ucp.QueueAsync(Guid.NewGuid(), new Invoice { Id = Guid.NewGuid() }, "order.updated", UcpTestAgent.Url, "{}")).ShouldBeTrue();
            await ucp.ProcessPendingAsync();
        }
        else if (type == OutboundDeliveryType.Webhook)
        {
            await scope.ServiceProvider.GetRequiredService<IWebhookService>().ProcessPendingRetriesAsync();
        }
        else
        {
            await scope.ServiceProvider.GetRequiredService<IEmailService>().ProcessPendingRetriesAsync();
        }

        locks.MostWaiting.ShouldBe(0);
        await transaction.CommitAsync();
        await using var after = services.CreateDbContext();
        (await after.OutboundDeliveries.SingleAsync(d => d.Id == beingStored.Id)).Status.ShouldBe(OutboundDeliveryStatus.Pending);
        (await after.OutboundDeliveries.Where(d => d.Id != beingStored.Id).Select(d => d.Status).ToListAsync())
            .ShouldAllBe(s => s == OutboundDeliveryStatus.Succeeded);
    }

    [SqlServerFact]
    public async Task EventThatWaitsToBeStored_DoesNotHoldUpAPaymentForTheOrder()
    {
        var services = Reset();
        var builder = services.CreateDataBuilder();
        var invoice = builder.CreateInvoice();
        await builder.SaveChangesAsync();

        // Another server is storing an event of the order and does not finish.
        await using var other = services.CreateDbContext();
        await using var transaction = await other.Database.BeginTransactionAsync();
        var stuck = CreateRow(OutboundDeliveryType.UcpWebhook, Guid.Empty);
        stuck.EntityId = invoice.Id;
        other.OutboundDeliveries.Add(stuck);
        await other.SaveChangesAsync();

        await using var locks = await SqlServerLockWatcher.StartAsync(other);
        using var eventScope = services.CreateScope();
        var eventId = Guid.NewGuid();
        var storing = Task.Run(() => eventScope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>()
            .QueueAsync(eventId, invoice, "order.updated", UcpTestAgent.Url, "{}"));
        await locks.WaitForFirstAsync();

        using var paymentScope = services.CreateScope();
        var payment = await paymentScope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id, ProviderAlias = "stripe", TransactionId = "pi_1", Amount = invoice.Total, WebhookEventId = "evt_1"
        });

        payment.Success.ShouldBeTrue();
        locks.MostWaiting.ShouldBe(1, "only the event may wait, not the payment");

        // The event stops waiting while the other server still holds its lock, so that the request goes on, and it is kept
        // for the job.
        (await storing).ShouldBeTrue();
        await using var db = services.CreateDbContext();
        (await db.OutboundDeliveries.AsNoTracking().Where(d => d.Id == eventId).Select(d => new { d.Status, d.RequestBody }).SingleAsync())
            .ShouldBe(new { Status = OutboundDeliveryStatus.Pending, RequestBody = (string?)null });
    }

    /// <summary>
    /// Azure SQL turns this database option on, and then READPAST needs another hint next to it.
    /// </summary>
    [SqlServerFact]
    public async Task Queries_WorkWithReadCommittedSnapshot()
    {
        var services = Reset();
        await using var db = services.CreateDbContext();
        var row = CreateRow(OutboundDeliveryType.UcpWebhook, Guid.Empty);
        db.OutboundDeliveries.Add(row);
        await db.SaveChangesAsync();
        await SetSnapshotAsync(db, isOn: true);
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.ReadCommitted);
            (await OutboundDeliveryRows.NotBeingWritten(db).CountAsync()).ShouldBe(1);
            (await OutboundDeliveryRows.ForInvoice(db, row.EntityId!.Value).CountAsync()).ShouldBe(1);
        }
        finally
        {
            await SetSnapshotAsync(db, isOn: false);
        }
    }

    private static async Task SetSnapshotAsync(MerchelloDbContext db, bool isOn)
    {
        // This ends every other connection to the database, so the pool must not hand those out again.
        await db.Database.ExecuteSqlRawAsync(isOn
            ? "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT ON WITH ROLLBACK IMMEDIATE"
            : "ALTER DATABASE CURRENT SET READ_COMMITTED_SNAPSHOT OFF WITH ROLLBACK IMMEDIATE");
        SqlConnection.ClearPool((SqlConnection)db.Database.GetDbConnection());
    }

    private ServiceTestFixture Reset()
    {
        var services = fixture.ResetServices();
        services.GetService<MockHttpMessageHandler>().Reset();
        return services;
    }

    private static OutboundDelivery CreateRow(OutboundDeliveryType type, Guid configurationId) => new()
    {
        DeliveryType = type,
        ConfigurationId = configurationId,
        Topic = Constants.WebhookTopics.OrderCreated,
        EntityType = "Invoice",
        EntityId = Guid.NewGuid(),
        TargetUrl = UcpTestAgent.Url,
        RequestBody = "{}",
        EmailRecipients = "buyer@example.com",
        EmailFrom = "shop@example.com",
        EmailSubject = "Order",
        EmailBody = "<p>Thank you</p>",
        Status = OutboundDeliveryStatus.Pending,
        AttemptNumber = 0,
        DateCreated = DateTime.UtcNow
    };
}
