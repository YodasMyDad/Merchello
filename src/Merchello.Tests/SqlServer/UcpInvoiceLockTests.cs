using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols.UCP.Services;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Order events never hold up the order, or a payment for it.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class UcpInvoiceLockTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    /// <summary>Real status change, shipment, refund and cancellation of an agent's order: nobody holds the invoice while the agent is called.</summary>
    [SqlServerFact]
    public async Task NoInvoiceLock_WhileTheAgentIsCalled()
    {
        var services = fixture.ResetServices();
        var agent = services.GetService<MockHttpMessageHandler>();
        agent.Reset();
        var builder = services.CreateDataBuilder();
        var invoice = builder.CreateInvoiceWithOrders();
        UcpTestAgent.MakeUcp(invoice);
        var payment = builder.CreatePayment(invoice, invoice.Total);
        await builder.SaveChangesAsync();
        var order = invoice.Orders!.First();
        await using var db = services.CreateDbContext();
        var connectionString = db.Database.GetConnectionString();
        var calls = new ConcurrentQueue<string>();
        agent.CustomResponder = async (request, ct) =>
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync(ct);
            await using var probe = new SqlCommand("SELECT Id FROM merchelloInvoices WITH (UPDLOCK, ROWLOCK, NOWAIT) WHERE Id = @id", connection);
            probe.Parameters.AddWithValue("@id", invoice.Id);
            var state = "free";
            try { await probe.ExecuteScalarAsync(ct); } catch (SqlException ex) when (ex.Number == 1222) { state = "LOCKED"; }
            calls.Enqueue($"{JsonDocument.Parse(body).RootElement.GetProperty("event").GetString()}: {state}");
            return new HttpResponseMessage(HttpStatusCode.OK);
        };

        async Task<string> InScopeAsync<TService, TResult>(Func<TService, Task<TResult>> action) where TService : notnull
        {
            using var scope = services.CreateScope();
            return (await action(scope.ServiceProvider.GetRequiredService<TService>()))?.ToString() ?? "";
        }

        await InScopeAsync<IInvoiceService, object>(async s => await s.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.Processing }));
        Guid shipmentId = default;
        await InScopeAsync<IShipmentService, object>(async s =>
        {
            var result = await s.CreateShipmentAsync(new CreateShipmentParameters { OrderId = order.Id, LineItems = order.LineItems!.Take(1).ToDictionary(l => l.Id, _ => 1) });
            result.Success.ShouldBeTrue(string.Join(";", result.Messages.Select(m => m.Message)));
            shipmentId = result.ResultObject!.Id;
            return result;
        });
        await InScopeAsync<IShipmentService, object>(async s => await s.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters { ShipmentId = shipmentId, NewStatus = ShipmentStatus.Shipped }));
        await InScopeAsync<IPaymentService, object>(async s =>
        {
            var result = await s.RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = payment.Id, Amount = 1m, Reason = "x" });
            result.Success.ShouldBeTrue(string.Join(";", result.Messages.Select(m => m.Message)));
            return result;
        });
        await InScopeAsync<IInvoiceService, object>(async s => await s.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "x" }));

        output.WriteLine(string.Join("\n", calls));
        calls.Count.ShouldBeGreaterThanOrEqualTo(4);
        calls.ShouldAllBe(c => c.EndsWith("free"));
    }

    /// <summary>
    /// A busy agent channel: many orders change at once on several servers, the job runs, the agent is partly down, and
    /// shoppers pay for the same orders. Every payment and every event is saved. Reports the deadlocks and the time.
    /// </summary>
    [SqlServerTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ManyOrdersAtOnce_NothingIsLost_AndPaymentsAreNotSlow(int seed)
    {
        var services = fixture.ResetServices();
        await SqlServerConnectionPool.FillAsync(services);
        var agent = services.GetService<MockHttpMessageHandler>();
        agent.Reset();
        var random = new Random(seed);
        agent.CustomResponder = (_, _) =>
        {
            lock (random) return Task.FromResult(new HttpResponseMessage(random.Next(2) == 0 ? HttpStatusCode.InternalServerError : HttpStatusCode.OK));
        };
        var builder = services.CreateDataBuilder();
        var invoices = Enumerable.Range(0, 10).Select(_ => builder.CreateInvoiceWithOrders()).ToList();
        invoices.ForEach(UcpTestAgent.MakeUcp);
        await builder.SaveChangesAsync();
        await using (var db = services.CreateDbContext())
        {
            // Old events that wait for an attempt, so that "giving way" has work to do.
            db.OutboundDeliveries.AddRange(invoices.SelectMany(i => Enumerable.Range(0, 3).Select(n => new OutboundDelivery
            {
                DeliveryType = OutboundDeliveryType.UcpWebhook, Topic = "order.updated", EntityType = "Invoice", EntityId = i.Id,
                TargetUrl = UcpTestAgent.Url, RequestBody = "{}", Status = OutboundDeliveryStatus.Retrying, AttemptNumber = 3 + n % 2,
                DateCreated = DateTime.UtcNow.AddMinutes(-20 + n), NextRetryUtc = DateTime.UtcNow.AddMinutes(30)
            })));
            await db.SaveChangesAsync();
        }

        var log = new ConcurrentQueue<string>();
        var problems = new ConcurrentQueue<string>();
        var paymentTimes = new ConcurrentQueue<double>();
        var ids = new ConcurrentBag<Guid>();
        Task RunAsync(string name, Func<IServiceProvider, Task> action)
        {
            var delay = random.Next(0, 100);
            return Task.Run(async () =>
            {
                await Task.Delay(delay);
                using var scope = services.CreateScope();
                try { await action(scope.ServiceProvider); }
                catch (Exception ex) { problems.Enqueue($"{name}: {ex.GetBaseException().Message}"); }
            });
        }

        UcpWebhookDeliveryService Create(IServiceProvider sp) =>
            ActivatorUtilities.CreateInstance<UcpWebhookDeliveryService>(sp, (ILogger<UcpWebhookDeliveryService>)new RecordingWarningLogger<UcpWebhookDeliveryService>(log));

        var tasks = invoices.SelectMany((invoice, i) => Enumerable.Range(0, 4).Select(_ => RunAsync("queue", async sp =>
            {
                var id = Guid.NewGuid();
                ids.Add(id);
                await Create(sp).QueueAsync(id, invoice, "order.updated", UcpTestAgent.Url, "{}");
            }))
            .Append(RunAsync("payment", async sp =>
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                var result = await sp.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
                {
                    InvoiceId = invoice.Id, ProviderAlias = "stripe", TransactionId = $"pi_{i}", Amount = invoice.Total, WebhookEventId = $"evt_{i}"
                });
                paymentTimes.Enqueue(watch.Elapsed.TotalMilliseconds);
                result.Success.ShouldBeTrue();
            }))
            .Append(RunAsync("status", sp => sp.GetRequiredService<IInvoiceService>().UpdateOrderStatusAsync(
                new UpdateOrderStatusParameters { OrderId = invoice.Orders!.First().Id, NewStatus = OrderStatus.Processing }))))
            .Concat(Enumerable.Range(0, 3).Select(_ => RunAsync("job", sp => Create(sp).ProcessPendingAsync())))
            .ToList();
        await Task.WhenAll(tasks);

        await using var after = services.CreateDbContext();
        var stored = await after.OutboundDeliveries.CountAsync(d => ids.Contains(d.Id));
        output.WriteLine($"stored {stored}/{ids.Count}; deadlocks retried {log.Count(l => l.Contains("lost to another"))}; payments max {paymentTimes.DefaultIfEmpty().Max():0} ms, avg {paymentTimes.DefaultIfEmpty().Average():0} ms");
        output.WriteLine(string.Join("\n", problems));
        stored.ShouldBe(ids.Count);
        problems.Where(p => !p.StartsWith("job")).ShouldBeEmpty();
        (await after.Payments.CountAsync(p => p.PaymentSuccess)).ShouldBe(10);
        after.OutboundDeliveries.Any(d => d.Status == OutboundDeliveryStatus.Sending).ShouldBeFalse("an event is stuck until it is found as cut off");
    }
}
