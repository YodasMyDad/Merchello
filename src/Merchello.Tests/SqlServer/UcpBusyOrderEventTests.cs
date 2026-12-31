using System.Diagnostics;
using Merchello.Core.Protocols.UCP.Handlers;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Another server stores events of an order for longer than an event may hold up its caller.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class UcpBusyOrderEventTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task EventOfABusyOrder_IsKeptAndSentLater()
    {
        var services = fixture.ResetServices();
        services.GetService<MockHttpMessageHandler>().Reset();
        var builder = services.CreateDataBuilder();
        var invoice = builder.CreateInvoiceWithOrders();
        UcpTestAgent.MakeUcp(invoice);
        await builder.SaveChangesAsync();
        await using var db = services.CreateDbContext();
        var eventId = Guid.NewGuid();
        var watch = new Stopwatch();
        await using (var otherServer = new SqlConnection(db.Database.GetConnectionString()))
        {
            await otherServer.OpenAsync();
            await using var transaction = (SqlTransaction)await otherServer.BeginTransactionAsync();
            await using var command = new SqlCommand("EXEC sp_getapplock @Resource = @name, @LockMode = 'Exclusive', @LockOwner = 'Transaction'", otherServer, transaction);
            command.Parameters.AddWithValue("@name", $"merchello:ucp-events:{invoice.Id:N}");
            await command.ExecuteNonQueryAsync();

            using var scope = services.CreateScope();
            watch.Start();
            (await scope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>()
                .QueueAsync(eventId, invoice, "order.updated", UcpTestAgent.Url, "{}")).ShouldBeTrue();
            watch.Stop();
        }

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));
        var kept = await db.OutboundDeliveries.AsNoTracking().SingleAsync();
        (kept.Id, kept.Status, kept.RequestBody).ShouldBe((eventId, OutboundDeliveryStatus.Pending, null));

        using (var job = services.CreateScope())
        {
            await ActivatorUtilities.CreateInstance<UcpOrderWebhookHandler>(job.ServiceProvider)
                .CompleteKeptEventsAsync(TimeSpan.FromMinutes(1), CancellationToken.None);
        }

        var sent = await db.OutboundDeliveries.AsNoTracking().SingleAsync();
        (sent.Id, sent.Status, sent.Topic).ShouldBe((eventId, OutboundDeliveryStatus.Succeeded, "order.updated"));
        sent.RequestBody.ShouldNotBeNull().ShouldContain(invoice.Id.ToString());
    }
}
