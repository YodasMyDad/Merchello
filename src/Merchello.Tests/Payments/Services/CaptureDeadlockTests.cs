using System.Data.Common;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;
using Xunit.Abstractions;

namespace Merchello.Tests.Payments.Services;

/// <summary>Staff add a note on the order at the moment that the capture, already taken at the gateway, is being saved.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class CaptureDeadlockTests(SqlServerFixture server, ITestOutputHelper output)
{
    [SqlServerFact]
    public async Task ACaptureThatTheGatewayTook_IsSavedWhenAnotherWriteDeadlocksWithIt()
    {
        var lost = 0;
        for (var round = 0; round < 6; round++)
        {
            var fixture = server.ResetServices();
            var gateway = new SlowCaptureGateway { IsSlow = false };
            CaptureTestDriver.Use(fixture, gateway);
            var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(fixture, 100m);
            Task? note = null;
            var hook = new Hook(async () =>
            {
                using (ExecutionContext.SuppressFlow())
                {
                    note = Task.Run(async () =>
                    {
                        using var other = fixture.CreateScope();
                        await other.ServiceProvider.GetRequiredService<IInvoiceService>().AddNoteAsync(new AddInvoiceNoteParameters { InvoiceId = invoice.Id, Text = "Called the customer" });
                    });
                }

                await Task.Delay(1500);
            });
            using var deadlocks = new SqlServerDeadlockCounter();
            using var scope = fixture.CreateScope();
            var payments = ActivatorUtilities.CreateInstance<PaymentService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, hook));

            var outcome = "";
            try
            {
                var result = await payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });
                outcome = $"success={result.Success} {CaptureTestDriver.Text(result)}";
            }
            catch (Exception ex)
            {
                outcome = "threw " + ex.GetType().Name + ": " + ex.GetBaseException().Message;
            }

            var noteOutcome = "saved";
            try { await note!; } catch (Exception ex) { noteOutcome = "threw " + ex.GetBaseException().Message; }
            await using var db = fixture.CreateDbContext();
            var status = (await db.Payments.AsNoTracking().SingleAsync(p => p.Id == payment.Id)).CaptureStatus;
            output.WriteLine($"round {round}: runs={hook.Runs} deadlocks={deadlocks.Count} taken={gateway.Taken} status={status} capture: {outcome} | note: {noteOutcome}");
            if (gateway.Taken > 0m && status != PaymentCaptureStatus.Captured)
            {
                lost++;
            }
        }

        lost.ShouldBe(0, "the gateway took the money but the capture was not saved");
    }

    private sealed class Hook(Func<Task> action) : DbCommandInterceptor
    {
        public int Runs { get; private set; }

        public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await RunAsync(command);
            return result;
        }

        private async Task RunAsync(DbCommand command)
        {
            if (Runs == 0 && command.CommandText.Contains("[merchelloPayments] SET", StringComparison.Ordinal))
            {
                Runs++;
                await action();
            }
        }
    }
}
