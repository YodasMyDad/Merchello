using System.Data.Common;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>A cancellation can lose a deadlock on SQL Server to a payment or a refund of the same order.</summary>
[Collection("Integration Tests")]
public class InvoiceCancelDeadlockTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("merchelloOrders")]
    [InlineData("merchelloInvoices")]
    public async Task ACancellationThatLosesADeadlock_IsDoneAgain_AndGivesTheStockBackOnce(string table)
    {
        fixture.ResetDatabase();
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 5);
        var invoice = data.CreateInvoice("cancel@example.com", total: 20m);
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Pending);
        data.CreateLineItem(order, product, quantity: 2);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        var deadlock = new DeadlockOnce(table);
        using var scope = fixture.CreateScope();
        var invoices = ActivatorUtilities.CreateInstance<InvoiceService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, deadlock));

        var result = await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" });

        deadlock.Count.ShouldBe(1);
        result.Messages.ShouldBeEmpty();
        result.ResultObject.ShouldBe(1);
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().Include(i => i.Orders).SingleAsync(i => i.Id == invoice.Id);
        saved.IsCancelled.ShouldBeTrue();
        saved.Orders!.Single().Status.ShouldBe(OrderStatus.Cancelled);
        saved.Notes.Count(n => n.Description!.StartsWith("Invoice cancelled", StringComparison.Ordinal)).ShouldBe(1);
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(w => w.ProductId == product.Id)).ReservedStock.ShouldBe(3);
    }

    /// <summary>The first update of a table fails as SQL Server fails the victim of a deadlock.</summary>
    private sealed class DeadlockOnce(string table) : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            FailOnce(command);
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            FailOnce(command);
            return ValueTask.FromResult(result);
        }

        private void FailOnce(DbCommand command)
        {
            if (Count == 0 && command.CommandText.Contains("UPDATE") && command.CommandText.Contains(table))
            {
                Count++;
                throw SqlServerDeadlock.CreateException();
            }
        }
    }
}
