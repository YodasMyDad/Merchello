using System.Collections.Immutable;
using System.Reflection;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Payments.Services;

/// <summary>Four servers work on one order: a capture, a payment, a refund and a cancellation.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class PaymentsAllAtOnceTests(SqlServerFixture server, ITestOutputHelper output)
{
    [SqlServerFact]
    public async Task MoneyThatTheGatewayTook_IsAlwaysRecorded()
    {
        var deadlocks = 0;
        EventHandler<System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs> count = (_, e) => { if (e.Exception is SqlException { Number: 1205 }) Interlocked.Increment(ref deadlocks); };
        AppDomain.CurrentDomain.FirstChanceException += count;
        var problems = new List<string>();
        var fixture = server.ResetServices();
        try
        {
            for (var round = 0; round < 25; round++)
            {
                var gateway = new SlowCaptureGateway { IsSlow = false };
                CaptureTestDriver.Use(fixture, gateway);
                var data = fixture.CreateDataBuilder();
                var invoice = data.CreateInvoice($"r{round}@example.com", total: 200m);
                await data.SaveChangesAsync();
                fixture.DbContext.ChangeTracker.Clear();
                var auth = await RecordAsync(fixture, invoice.Id, $"auth{round}", 100m, PaymentCaptureStatus.Authorized, invoice.CurrencyCode);
                var paid = await RecordAsync(fixture, invoice.Id, $"paid{round}", 20m, PaymentCaptureStatus.Captured, invoice.CurrencyCode);

                var results = await Task.WhenAll(
                    RunAsync(fixture, "capture", async s => { var r = await s.GetRequiredService<IPaymentService>().CapturePaymentAsync(new CapturePaymentParameters { PaymentId = auth.Id }); return CaptureTestDriver.Text(r); }),
                    RunAsync(fixture, "payment", async s => { var r = await s.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters { InvoiceId = invoice.Id, ProviderAlias = "slow", TransactionId = $"late{round}", Amount = 30m, CurrencyCode = invoice.CurrencyCode }); return CaptureTestDriver.Text(r); }),
                    RunAsync(fixture, "refund", async s => { var r = await s.GetRequiredService<IPaymentService>().RecordManualRefundAsync(new RecordManualRefundParameters { PaymentId = paid.Id, Amount = 20m, Reason = "Test" }); return CaptureTestDriver.Text(r); }),
                    RunAsync(fixture, "cancel", async s => { var r = await s.GetRequiredService<IInvoiceService>().CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" }); return CaptureTestDriver.Text(r); }));

                await using var db = fixture.CreateDbContext();
                var saved = await db.Payments.AsNoTracking().Where(p => p.InvoiceId == invoice.Id).ToListAsync();
                var captured = saved.Where(p => p.Id == auth.Id && p.CaptureStatus == PaymentCaptureStatus.Captured).Sum(p => p.Amount);
                var line = $"{round}: taken={gateway.Taken} saved={captured} late={saved.Any(p => p.TransactionId == $"late{round}")} | {string.Join(" | ", results)}";
                output.WriteLine(line);
                if (captured != gateway.Taken || results.Any(r => r.Contains("THREW")) || !saved.Any(p => p.TransactionId == $"late{round}"))
                {
                    problems.Add(line);
                }
            }
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= count;
            output.WriteLine($"deadlocks={deadlocks}");
        }

        problems.ShouldBeEmpty();
    }

    private static async Task<Payment> RecordAsync(ServiceTestFixture fixture, Guid invoiceId, string id, decimal amount, PaymentCaptureStatus status, string currency)
    {
        var result = await fixture.GetService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters { InvoiceId = invoiceId, ProviderAlias = "slow", TransactionId = id, Amount = amount, CurrencyCode = currency, CaptureStatus = status });
        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        return result.ResultObject!;
    }

    private static Task<string> RunAsync(ServiceTestFixture fixture, string name, Func<IServiceProvider, Task<string>> work)
    {
        using (ExecutionContext.SuppressFlow())
        {
            return Task.Run(async () =>
            {
                // The locks of this process do not exist on another server
                var held = typeof(InvoicePaymentLocks).GetField("HeldStripes", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
                ((AsyncLocal<ImmutableHashSet<int>?>)held).Value = [.. Enumerable.Range(0, 256)];
                using var scope = fixture.CreateScope();
                try
                {
                    return $"{name}: {await work(scope.ServiceProvider)}";
                }
                catch (Exception ex)
                {
                    return $"{name}: THREW {ex.GetBaseException().Message}";
                }
            });
        }
    }
}
