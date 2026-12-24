using System.Data.Common;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Payments.Services;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Payments.Services;

/// <summary>Two servers on SQL Server: the change of the other one is saved between a read and a write.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class PaymentTwoServerTests(SqlServerFixture server)
{
    /// <summary>
    /// Control: this also holds without any of the row locks, and held before a capture was saved on the invoice.
    /// </summary>
    [SqlServerFact]
    public async Task Control_SavingACapture_KeepsWhatAnotherServerSavedOnTheInvoice()
    {
        var fixture = server.ResetServices();
        var gateway = new SlowCaptureGateway { IsSlow = false };
        CaptureTestDriver.Use(fixture, gateway);
        var (invoice, payment) = await CaptureTestDriver.AuthorizeAsync(fixture, 100m);
        var hook = new BeforeCommand("[merchelloPayments] SET", () => ChangeAsync(fixture, invoice.Id, i => i.ExtendedData["OtherServer"] = "kept"));
        using var scope = fixture.CreateScope();
        var payments = ActivatorUtilities.CreateInstance<PaymentService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, hook));

        var result = await payments.CapturePaymentAsync(new CapturePaymentParameters { PaymentId = payment.Id });

        result.Success.ShouldBeTrue(CaptureTestDriver.Text(result));
        hook.Runs.ShouldBe(1);
        await hook.Other.WaitAsync(TimeSpan.FromSeconds(60));
        await using var db = fixture.CreateDbContext();
        (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).ExtendedData.ShouldContainKey("OtherServer");
    }

    [SqlServerFact]
    public async Task ALinkIsNotKeptOnAnOrderThatAnotherServerDeletes()
    {
        var fixture = server.ResetServices();
        var driver = new PaymentLinkTestDriver(fixture);
        var invoice = await driver.CreateInvoiceAsync();
        var deletion = (IInvoiceDeletionService)fixture.GetService<IInvoiceService>();
        InvoiceDeletionResult? deleted = null;
        var hook = new BeforeCommand("[merchelloInvoices] SET", async () => deleted = await deletion.DeleteInvoicesAsync([invoice.Id]));

        var result = await CreateLinkAsync(fixture, invoice, hook);

        hook.Runs.ShouldBe(1);
        await hook.Other.WaitAsync(TimeSpan.FromSeconds(60));
        deleted!.DeletedCount.ShouldBe(1);
        var saved = await driver.ReadAsync(invoice);
        (saved.IsDeleted && driver.Live.Count > 0).ShouldBeFalse($"deleted={saved.IsDeleted} live={driver.Live.Count} link reported as made={result.Success}");
    }

    /// <summary>Control: this also held before the link was saved with a lock on the invoice.</summary>
    [SqlServerFact]
    public async Task Control_ALinkDoesNotWipeAPaymentThatStartedOnAnotherServer()
    {
        var fixture = server.ResetServices();
        var driver = new PaymentLinkTestDriver(fixture);
        var invoice = await driver.CreateInvoiceAsync();
        var hook = new BeforeCommand("[merchelloInvoices] SET", async () => await driver.PayAsync(invoice, PaymentResult.TransientFailure("No answer.")));

        var result = await CreateLinkAsync(fixture, invoice, hook);

        hook.Runs.ShouldBe(1);
        await hook.Other.WaitAsync(TimeSpan.FromSeconds(60));
        var saved = await driver.ReadAsync(invoice);
        PaymentAttempts.HasUnresolved(saved).ShouldBeTrue($"the unclear payment is forgotten; link made={result.Success}, live={driver.Live.Count}");
    }

    private static async Task<CrudResult<PaymentLinkInfo>> CreateLinkAsync(ServiceTestFixture fixture, Invoice invoice, BeforeCommand hook)
    {
        using var scope = fixture.CreateScope();
        var links = ActivatorUtilities.CreateInstance<Merchello.Core.Payments.Services.PaymentLinkService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, hook));
        return await links.CreatePaymentLinkAsync(invoice.Id, PaymentLinkTestDriver.Alias, "Sam");
    }

    private static async Task ChangeAsync(ServiceTestFixture fixture, Guid invoiceId, Action<Invoice> change)
    {
        await using var db = fixture.CreateDbContext();
        change(await db.Invoices.SingleAsync(i => i.Id == invoiceId));
        await db.SaveChangesAsync();
    }

    private sealed class BeforeCommand(string text, Func<Task> action) : DbCommandInterceptor
    {
        public int Runs { get; private set; }
        public Task Other { get; private set; } = Task.CompletedTask;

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
            if (Runs == 0 && command.CommandText.Contains("UPDATE", StringComparison.Ordinal) && command.CommandText.Contains(text, StringComparison.Ordinal))
            {
                Runs++;
                Other = OtherServer.RunAsync(action);
                await Task.WhenAny(Other, Task.Delay(1500)); // it may have to wait for this scope
            }
        }
    }
}
