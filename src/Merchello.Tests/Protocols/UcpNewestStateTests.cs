using System.Collections.Concurrent;
using System.Net;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Payment;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Protocols;

/// <summary>
/// The newest state of an order always reaches the agent, and arrives last.
/// </summary>
[Collection("Integration Tests")]
public class UcpNewestStateTests(ServiceTestFixture fixture, ITestOutputHelper output)
{
    /// <summary>
    /// Several servers change one order at the same moment (each change raises the total) and report it, while the job
    /// runs. The last event the agent accepts must hold the final total, and no event may go back.
    /// </summary>
    [Theory]
    [InlineData(2, false)]
    [InlineData(4, false)]
    [InlineData(4, true)]
    [InlineData(12, false)]
    [InlineData(12, true)]
    public async Task ChangesAtTheSameMoment_TheAgentEndsWithTheFinalState(int changes, bool agentIsFlaky)
    {
        for (var round = 0; round < 5; round++)
        {
            fixture.ResetDatabase();
            var agent = fixture.GetService<MockHttpMessageHandler>();
            agent.Reset();
            var accepted = new ConcurrentQueue<long>();
            var random = new Random(round);
            agent.CustomResponder = async (request, ct) =>
            {
                var total = UcpTestAgent.TotalIn(await request.Content!.ReadAsStringAsync(ct));
                bool fail;
                lock (random) fail = agentIsFlaky && random.Next(3) == 0;
                await Task.Delay(5, ct);
                if (!fail) accepted.Enqueue(total);
                return new HttpResponseMessage(fail ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
            };
            var builder = fixture.CreateDataBuilder();
            var invoice = builder.CreateInvoice(total: 100m);
            UcpTestAgent.MakeUcp(invoice);
            await builder.SaveChangesAsync();

            var isDone = false;
            var job = Task.Run(async () =>
            {
                while (!Volatile.Read(ref isDone)) { await RunJobAsync(); await Task.Delay(15); }
            });
            await Task.WhenAll(Enumerable.Range(0, changes).Select(_ => Task.Run(async () =>
            {
                await using (var db = fixture.CreateDbContext())
                {
                    await db.Invoices.Where(i => i.Id == invoice.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.Total, i => i.Total + 1).SetProperty(i => i.SubTotal, i => i.SubTotal + 1));
                }

                using var scope = fixture.CreateScope();
                var payment = new Payment { InvoiceId = invoice.Id };
                await scope.ServiceProvider.GetRequiredService<IMerchelloNotificationPublisher>()
                    .PublishAsync(new PaymentRefundedNotification(payment, payment), CancellationToken.None);
            })));
            Volatile.Write(ref isDone, true);
            await job;
            for (var i = 0; i < 40; i++)
            {
                await using var db = fixture.CreateDbContext();
                if (!await db.OutboundDeliveries.AnyAsync(d => d.Status != OutboundDeliveryStatus.Succeeded && d.Status != OutboundDeliveryStatus.Abandoned)) break;
                await db.OutboundDeliveries.Where(d => d.Status == OutboundDeliveryStatus.Retrying)
                    .ExecuteUpdateAsync(s => s.SetProperty(d => d.NextRetryUtc, DateTime.UtcNow.AddMinutes(-1)));
                await RunJobAsync();
            }

            await using var after = fixture.CreateDbContext();
            var rows = await after.OutboundDeliveries.AsNoTracking().OrderBy(d => d.DateCreated).ToListAsync();
            var stored = rows.Select(r => UcpTestAgent.TotalIn(r.RequestBody!)).ToList();
            output.WriteLine($"round {round}: stored {string.Join(" ", stored)} | accepted {string.Join(" ", accepted)}");
            rows.Count.ShouldBe(changes);
            stored.Last().ShouldBe((100 + changes) * 100);
            accepted.ToList().ShouldBe(accepted.Order().ToList(), "an older state arrived after a newer one");
            accepted.Last().ShouldBe((100 + changes) * 100);
        }
    }

    private async Task RunJobAsync()
    {
        using var scope = fixture.CreateScope();
        try { await scope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>().ProcessPendingAsync(); }
        catch (Exception ex) { output.WriteLine($"job: {ex.GetBaseException().Message}"); }
    }
}
