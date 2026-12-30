using System.Collections.Concurrent;
using System.Data.Common;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// A promotion reads many orders while others change them, so on SQL Server it can end in a deadlock. Nobody starts it again,
/// so the order would wait for stock that is there.
/// </summary>
[Collection("Integration Tests")]
public class BackorderPromotionDeadlockTests(ServiceTestFixture fixture) : IClassFixture<ServiceTestFixture>
{
    [Theory]
    [InlineData("merchelloLineItems")] // Which products do the waiting orders need?
    [InlineData("merchelloPayments")] // Which order is next?
    public async Task AnOrderThatIsInStock_GoesOn_WhenReadingItLosesADeadlock(string text)
    {
        var deadlock = new DeadlockOnce(text, "SELECT");

        await PromoteOneOrderAsync(deadlock);

        deadlock.Count.ShouldBe(1);
    }

    /// <summary>Such a query holds an order while it waits for its invoice. A cancellation has the invoice and wants the order.</summary>
    [Fact]
    public async Task NoQueryOfAPromotion_ReadsOrdersAndInvoicesTogether()
    {
        var queries = new Queries();

        await PromoteOneOrderAsync(queries);

        queries.Texts.ShouldContain(q => q.Contains("merchelloOrders"));
        queries.Texts.ShouldContain(q => q.Contains("merchelloInvoices"));
        queries.Texts.Where(q => q.Contains("merchelloOrders") && q.Contains("merchelloInvoices")).ShouldBeEmpty();
    }

    private async Task PromoteOneOrderAsync(DbCommandInterceptor interceptor)
    {
        fixture.ResetDatabase();
        fixture.ResetMocks();
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var shipping = data.CreateShippingOption("Post", warehouse, fixedCost: 0m);
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 5, reservedStock: 2).AllowBackorder = true;
        var order = CreateOrder(OrderStatus.AwaitingStock);
        CreateOrder(OrderStatus.OnHold);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        using var scope = fixture.CreateScope();
        var promotion = ActivatorUtilities.CreateInstance<BackorderPromotionService>(
            scope.ServiceProvider, InterceptedScopeProviderFactory.Create(fixture, interceptor));

        (await promotion.PromoteAwaitingStockOrdersAsync(product.Id, warehouse.Id)).ShouldBe(1);

        await using var db = fixture.CreateDbContext();
        (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id)).Status.ShouldBe(OrderStatus.ReadyToFulfill);

        Order CreateOrder(OrderStatus status)
        {
            var invoice = data.CreateInvoice(total: 10m);
            invoice.DueDate = DateTime.UtcNow.AddDays(30); // Goes on without a payment
            var created = data.CreateOrder(invoice, warehouse, shipping, status);
            data.CreateLineItem(created, product, quantity: 1);
            return created;
        }
    }

    private sealed class Queries : DbCommandInterceptor
    {
        public ConcurrentQueue<string> Texts { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Texts.Enqueue(command.CommandText);
            return ValueTask.FromResult(result);
        }
    }
}
