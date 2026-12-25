using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Handlers;
using Merchello.Core.Notifications.Order;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.Payments.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>Two servers, or two requests, that change the same or neighbouring orders on SQL Server at the same moment.</summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class InvoiceTwoServerTests(SqlServerFixture server)
{
    private const string InvoiceUpdate = "[merchelloInvoices] SET";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>The payment is saved before the job takes the row lock, or while it writes.</summary>
    [SqlServerTheory]
    [InlineData("[merchelloInvoices] WITH", "UPDLOCK")]
    [InlineData(InvoiceUpdate, "UPDATE")]
    public async Task APaymentSavedWhileTheOrderExpires_LeavesAPaidAndOpenOrder(string text, string verb)
    {
        var fixture = server.ResetServices();
        var invoice = await CreateInvoiceAsync(fixture, isAbandonedCheckout: true);
        var hook = new BeforeCommand(text, () => PayAsync(fixture, invoice.Id), verb);

        await RunAsync<UnpaidInvoiceExpirationService, int>(fixture, hook, expiry => expiry.ExpireUnpaidCheckoutInvoicesAsync(TimeSpan.FromHours(24)));

        await ShouldBePaidAndOpenAsync(fixture, invoice.Id, hook);
    }

    [SqlServerFact]
    public async Task APaymentSavedWhileStaffCancel_IsNeverHiddenByTheCancellation()
    {
        var fixture = server.ResetServices();
        var invoice = await CreateInvoiceAsync(fixture);
        var hook = new BeforeCommand(InvoiceUpdate, () => PayAsync(fixture, invoice.Id));

        await RunAsync<InvoiceService, CrudResult<int>>(fixture, hook, invoices => invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" }));

        await hook.Other.WaitAsync(Limit);
        hook.Runs.ShouldBe(1);
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().Include(i => i.Payments).SingleAsync(i => i.Id == invoice.Id);
        saved.Payments!.Count.ShouldBe(1);
        // Staff cancelled first, and the payment that came after it says so in the notes
        saved.IsCancelled.ShouldBeTrue();
        saved.Notes.Count.ShouldBeGreaterThan(1);
    }

    [SqlServerFact]
    public async Task ATimelineEntry_KeepsTheNoteOfAnotherServer()
    {
        var fixture = server.ResetServices();
        var invoice = await CreateInvoiceAsync(fixture);
        var order = invoice.Orders!.Single();
        order.Invoice = null!;
        var hook = new BeforeCommand(InvoiceUpdate, () => AddNoteAsync(fixture, invoice.Id));

        await RunAsync<InvoiceTimelineHandler, bool>(fixture, hook, async timeline =>
        {
            await timeline.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.OnHold), default);
            return true;
        });

        await ShouldHaveBothNotesAsync(fixture, invoice.Id, hook);
    }

    [SqlServerFact]
    public async Task AStaffNote_KeepsTheTimelineEntryOfAnotherServer()
    {
        var fixture = server.ResetServices();
        var invoice = await CreateInvoiceAsync(fixture);
        var order = invoice.Orders!.Single();
        order.Invoice = null!;
        var hook = new BeforeCommand(InvoiceUpdate, () => RunAsync<InvoiceTimelineHandler, bool>(fixture, null, async timeline =>
        {
            await timeline.HandleAsync(new OrderStatusChangedNotification(order, OrderStatus.Pending, OrderStatus.OnHold), default);
            return true;
        }));

        await RunAsync<InvoiceService, CrudResult<InvoiceNote>>(fixture, hook, invoices => invoices.AddNoteAsync(new AddInvoiceNoteParameters { InvoiceId = invoice.Id, Text = "By staff" }));

        await ShouldHaveBothNotesAsync(fixture, invoice.Id, hook);
    }

    [SqlServerFact]
    public async Task ManyCancellationsAtOnce_DoNotDeadlock()
    {
        var fixture = server.ResetServices();
        var orders = new List<Guid>();
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var shipping = data.CreateShippingOption("Free", warehouse, fixedCost: 0m);
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 100, reservedStock: 40);
        for (var i = 0; i < 40; i++)
        {
            var order = data.CreateOrder(data.CreateInvoice($"c{i}@example.com", total: 10m), warehouse, shipping, OrderStatus.Pending);
            data.CreateLineItem(order, product, quantity: 1);
            orders.Add(order.Id);
        }

        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        using var deadlocks = new SqlServerDeadlockCounter();

        var results = await Task.WhenAll(orders.Chunk(8).Select(some => Together.StartRequest(async () =>
        {
            var done = await Task.WhenAll(some.Select(id => Together.StartRequest(async () =>
            {
                using var scope = fixture.CreateScope();
                return (await scope.ServiceProvider.GetRequiredService<IInvoiceService>().CancelOrderAsync(id, "Test")).ResultObject;
            })));
            return done.Count(isDone => isDone);
        }))).WaitAsync(TimeSpan.FromSeconds(120));

        results.Sum().ShouldBe(40);
        await using var db = fixture.CreateDbContext();
        (await db.Orders.CountAsync(o => o.Status == OrderStatus.Cancelled)).ShouldBe(40);
        (await db.ProductWarehouses.AsNoTracking().SingleAsync(w => w.ProductId == product.Id)).ReservedStock.ShouldBe(0);
        deadlocks.Count.ShouldBe(0);
    }

    /// <summary>
    /// Somebody opens an invoice with its orders while staff cancel it. The reader has the invoice and wants the order,
    /// so the cancellation must not have the order and still want the invoice.
    /// </summary>
    [SqlServerTheory]
    [InlineData("invoice")]
    [InlineData("order")]
    [InlineData("status")]
    public async Task AnInvoiceThatIsReadWhileItIsCancelled_DoesNotDeadlock(string cancelled)
    {
        var fixture = server.ResetServices();
        var invoice = await CreateInvoiceAsync(fixture);
        var neighbour = await CreateInvoiceAsync(fixture);
        var orderId = invoice.Orders!.Single().Id;
        var hook = new BeforeCommand("merchelloInvoices", async () =>
        {
            await using var db = fixture.CreateDbContext();
            // On a page that nobody has changed, SQL Server reads without a lock. A busy shop has no such page.
            await db.Invoices.Where(i => i.Id == neighbour.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.DateUpdated, DateTime.UtcNow));
            await db.Invoices.AsNoTracking().Include(i => i.Orders).AsSingleQuery().SingleAsync(i => i.Id == invoice.Id);
        });
        using var deadlocks = new SqlServerDeadlockCounter();

        await RunAsync<InvoiceService, bool>(fixture, hook, async invoices => cancelled switch
        {
            "invoice" => (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" })).ResultObject == 1,
            "order" => (await invoices.CancelOrderAsync(orderId, "Test")).ResultObject,
            _ => (await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = orderId,
                NewStatus = OrderStatus.Cancelled,
                InternalReason = "Test"
            })).ResultObject
        });

        await hook.Other.WaitAsync(Limit);
        hook.Runs.ShouldBe(1);
        deadlocks.Count.ShouldBe(0);
        await using var after = fixture.CreateDbContext();
        (await after.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status.ShouldBe(OrderStatus.Cancelled);
    }

    /// <summary>
    /// Two tabs add a basket again that a finished order removed. The one that comes second gets the error for a basket
    /// that changed in the meantime, which callers know how to handle.
    /// </summary>
    [SqlServerFact]
    public async Task ABasketThatAnotherTabAddsFirst_IsReportedAsChanged()
    {
        var fixture = server.ResetServices();
        var basket = fixture.GetService<ICheckoutService>().CreateBasket("USD", "$");
        var hook = new BeforeCommand("[merchelloBaskets]", async () =>
        {
            await using var db = fixture.CreateDbContext();
            var other = fixture.GetService<ICheckoutService>().CreateBasket("USD", "$");
            other.Id = basket.Id;
            db.Baskets.Add(other);
            await db.SaveChangesAsync();
        }, "INSERT");

        await Should.ThrowAsync<DbUpdateConcurrencyException>(() => RunAsync<CheckoutService, bool>(fixture, hook, async checkout =>
        {
            await checkout.SaveBasketAsync(new SaveBasketParameters { Basket = basket });
            return true;
        }));

        await hook.Other.WaitAsync(Limit);
        hook.Runs.ShouldBe(1);
    }

    private static async Task ShouldBePaidAndOpenAsync(ServiceTestFixture fixture, Guid invoiceId, BeforeCommand hook)
    {
        await hook.Other.WaitAsync(Limit);
        hook.Runs.ShouldBe(1);
        await using var db = fixture.CreateDbContext();
        var saved = await db.Invoices.AsNoTracking().Include(i => i.Payments).Include(i => i.Orders).SingleAsync(i => i.Id == invoiceId);
        saved.Payments!.Count.ShouldBe(1);
        saved.IsCancelled.ShouldBeFalse();
        saved.Orders!.Single().Status.ShouldNotBe(OrderStatus.Cancelled);
    }

    private static async Task ShouldHaveBothNotesAsync(ServiceTestFixture fixture, Guid invoiceId, BeforeCommand hook)
    {
        await hook.Other.WaitAsync(Limit);
        hook.Runs.ShouldBe(1);
        await using var db = fixture.CreateDbContext();
        var notes = (await db.Invoices.AsNoTracking().SingleAsync(i => i.Id == invoiceId)).Notes.Select(n => n.Description).ToList();
        notes.ShouldContain("By staff");
        notes.ShouldContain("Order status changed from Pending to OnHold");
    }

    private static Task AddNoteAsync(ServiceTestFixture fixture, Guid invoiceId) => RunAsync<InvoiceService, CrudResult<InvoiceNote>>(
        fixture, null, invoices => invoices.AddNoteAsync(new AddInvoiceNoteParameters { InvoiceId = invoiceId, Text = "By staff" }));

    private static async Task PayAsync(ServiceTestFixture fixture, Guid invoiceId)
    {
        using var scope = fixture.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IPaymentService>().RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = invoiceId,
            ProviderAlias = "stripe",
            TransactionId = Guid.NewGuid().ToString("N"),
            Amount = 10m
        });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    /// <summary>Runs work in a service of its own scope, whose database commands the hook sees.</summary>
    private static async Task<T> RunAsync<TService, T>(ServiceTestFixture fixture, IInterceptor? hook, Func<TService, Task<T>> work)
        where TService : notnull
    {
        using var scope = fixture.CreateScope();
        var scopes = hook == null ? fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>() : InterceptedScopeProviderFactory.Create(fixture, hook);
        return await work(ActivatorUtilities.CreateInstance<TService>(scope.ServiceProvider, scopes));
    }

    private static async Task<Invoice> CreateInvoiceAsync(ServiceTestFixture fixture, bool isAbandonedCheckout = false)
    {
        var data = fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var invoice = data.CreateInvoice(total: 10m);
        if (isAbandonedCheckout)
        {
            invoice.BasketId = Guid.NewGuid();
            invoice.DateCreated = DateTime.UtcNow.AddDays(-3);
        }

        data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Pending);
        await data.SaveChangesAsync();
        fixture.DbContext.ChangeTracker.Clear();
        return invoice;
    }
}
