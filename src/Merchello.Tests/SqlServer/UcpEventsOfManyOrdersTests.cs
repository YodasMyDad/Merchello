using System.Collections.Concurrent;
using System.Diagnostics;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Protocols.UCP.Services.Interfaces;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Webhooks.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// Many UCP orders change at the same moment. With the default locking of SQL Server, storing and sending the event of one
/// order must not wait for, or deadlock with, the events of other orders.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class UcpEventsOfManyOrdersTests(SqlServerFixture fixture, ITestOutputHelper output)
{
    /// <summary>
    /// More would need more than the 100 connections of the pool, and wait for a connection instead of a lock.
    /// </summary>
    private const int MaxPayments = 20;

    [SqlServerTheory]
    [InlineData(2, 0)]
    [InlineData(5, 0)]
    [InlineData(10, 0)]
    [InlineData(20, 0)]
    [InlineData(50, 0)]
    [InlineData(5, 3000)]
    [InlineData(20, 3000)]
    public async Task EventsOfDifferentOrders_AreAllStoredAndSent_WithoutDeadlocks(int orders, int finishedRows)
    {
        var rounds = finishedRows == 0 ? 5 : 2;
        int lost = 0, leftForTheJob = 0;
        double slowestEvent = 0, slowestPayment = 0, slowestOrdinaryPayment = 0;
        await SqlServerConnectionPool.FillAsync(fixture.Services);
        using var deadlocks = new SqlServerDeadlockCounter();
        var failures = new ConcurrentQueue<string>();
        for (var round = 0; round < rounds; round++)
        {
            var services = fixture.ResetServices();
            services.GetService<MockHttpMessageHandler>().Reset();
            services.MockHttpContext.HasRequest = false;
            var builder = services.CreateDataBuilder();
            var invoices = Enumerable.Range(0, orders).Select(_ => builder.CreateInvoice()).ToList();
            var ordinary = Enumerable.Range(0, orders).Select(_ => builder.CreateInvoice()).ToList();
            await builder.SaveChangesAsync();
            await AddFinishedRowsAsync(services, finishedRows);

            var eventTimes = new ConcurrentQueue<double>();
            var paymentTimes = new ConcurrentQueue<double>();
            var ordinaryPaymentTimes = new ConcurrentQueue<double>();
            await Task.WhenAll(invoices.SelectMany((invoice, i) => new[]
            {
                Task.Run(async () =>
                {
                    using var scope = services.CreateScope();
                    var service = scope.ServiceProvider.GetRequiredService<IUcpWebhookDeliveryService>();
                    var watch = Stopwatch.StartNew();
                    try
                    {
                        await service.QueueAsync(Guid.NewGuid(), invoice, "order.updated", UcpTestAgent.Url, "{}");
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue(ex.GetBaseException().Message);
                    }

                    eventTimes.Enqueue(watch.Elapsed.TotalMilliseconds);
                }),
                Task.Run(() => i < MaxPayments ? PayAsync(services, invoice, $"agent{i}", paymentTimes) : Task.CompletedTask),
                Task.Run(() => i < MaxPayments ? PayAsync(services, ordinary[i], $"ordinary{i}", ordinaryPaymentTimes) : Task.CompletedTask)
            }));

            await using var after = services.CreateDbContext();
            var events = after.OutboundDeliveries.AsNoTracking().Where(d => d.TargetUrl == UcpTestAgent.Url);
            lost += orders - await events.CountAsync();
            leftForTheJob += await events.CountAsync(d => d.Status == OutboundDeliveryStatus.Pending);

            // On a busy computer an event can take longer than the time limit of its request. Then one run of the job sends it.
            await services.GetService<IUcpWebhookDeliveryService>().ProcessPendingAsync();
            for (var i = 0; i < 100 && await events.AnyAsync(d => d.Status != OutboundDeliveryStatus.Succeeded); i++)
            {
                await Task.Delay(100);
            }

            (await events.CountAsync(d => d.Status != OutboundDeliveryStatus.Succeeded)).ShouldBe(0);
            slowestEvent = Math.Max(slowestEvent, eventTimes.Max());
            slowestPayment = Math.Max(slowestPayment, paymentTimes.Max());
            slowestOrdinaryPayment = Math.Max(slowestOrdinaryPayment, ordinaryPaymentTimes.Max());
        }

        output.WriteLine(
            $"{orders} orders, {finishedRows} finished rows: lost {lost}/{orders * rounds}, left for the job {leftForTheJob}, deadlocks {deadlocks.Count}, " +
            $"slowest event {slowestEvent:0} ms, payment {slowestPayment:0} ms, ordinary payment {slowestOrdinaryPayment:0} ms");
        failures.ShouldBeEmpty();
        lost.ShouldBe(0);
        deadlocks.Count.ShouldBe(0);
    }

    private static async Task PayAsync(ServiceTestFixture services, Invoice invoice, string id, ConcurrentQueue<double> times)
    {
        await Task.Delay(10);
        using var scope = services.CreateScope();
        var watch = Stopwatch.StartNew();
        var result = await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoice.Id,
            ProviderAlias = "stripe",
            TransactionId = $"pi_{id}",
            Amount = invoice.Total,
            WebhookEventId = $"evt_{id}"
        });
        times.Enqueue(watch.Elapsed.TotalMilliseconds);
        result.Success.ShouldBeTrue();
    }

    private static async Task AddFinishedRowsAsync(ServiceTestFixture services, int count)
    {
        await using var db = services.CreateDbContext();
        db.OutboundDeliveries.AddRange(Enumerable.Range(0, count).Select(n => new OutboundDelivery
        {
            DeliveryType = n % 3 == 0 ? OutboundDeliveryType.UcpWebhook : OutboundDeliveryType.Email,
            Topic = "order.updated",
            EntityType = "Invoice",
            EntityId = Guid.NewGuid(),
            RequestBody = new string('x', 2000),
            Status = OutboundDeliveryStatus.Succeeded,
            DateCreated = DateTime.UtcNow.AddMinutes(-n - 1)
        }));
        await db.SaveChangesAsync();
    }
}
