using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Checkout.Services.Parameters;
using Merchello.Core.Locality.Dtos;
using Merchello.Core.Notifications.Invoice;
using Merchello.Tests.Checkout;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting.Services;

/// <summary>An order is made or cancelled, and one of its reads or writes loses a deadlock on the way.</summary>
[Collection("Integration Tests")]
public class OrderAfterDeadlockTests : IClassFixture<SiteHandlersFixture>
{
    private readonly SiteHandlersFixture _fixture;

    public OrderAfterDeadlockTests(SiteHandlersFixture fixture)
    {
        _fixture = fixture;
        fixture.ResetDatabase();
        fixture.ResetMocks();
    }

    /// <summary>A number that a site chose is only replaced when it is taken. A deadlock takes no number.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ANumberThatTheSiteChose_IsKept(bool isCheckout)
    {
        (await MakeOrderAsync(isCheckout, new DeadlockOnce("merchelloInvoices", "INSERT"), "OWN-1")).ShouldBe("OWN-1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheOrderIsMade_WhenReadingTheNextNumberFails(bool isCheckout)
    {
        var isSqlServer = _fixture.DbContext.Database.ProviderName!.Contains("SqlServer");

        (await MakeOrderAsync(isCheckout, new DeadlockOnce(isSqlServer ? "LEN([m].[InvoiceNumber])" : "length(\"m\".\"InvoiceNumber\")", "SELECT")))
            .ShouldNotBeNullOrEmpty();
    }

    /// <summary>The first read finds the invoice of the order, the second reads what a handler gets.</summary>
    [Theory]
    [InlineData("order", 1)]
    [InlineData("order", 2)]
    [InlineData("invoice", 1)]
    [InlineData("status", 1)]
    [InlineData("status", 2)]
    public async Task ACancellationIsDone_WhenOneOfItsFirstReadsFails(string cancelled, int read)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var invoice = data.CreateInvoice(total: 10m);
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Pending);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var deadlock = new DeadlockOnce("merchelloOrders", "SELECT", read);
        using var scope = _fixture.CreateScope();
        var invoices = CreateInvoices(scope, deadlock);

        var isDone = cancelled switch
        {
            "order" => (await invoices.CancelOrderAsync(order.Id, "Test")).ResultObject,
            "invoice" => (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Test" })).ResultObject == 1,
            _ => (await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.Cancelled })).ResultObject
        };

        deadlock.Count.ShouldBe(1);
        isDone.ShouldBeTrue();
    }

    /// <summary>The goods leave with the try that was saved, and not with the one before it as well.</summary>
    [Fact]
    public async Task AShippedStatus_TakesTheStockOnce_WhenSavingItLosesADeadlock()
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse("Main", "GB");
        var root = data.CreateProductRoot("Mug");
        var product = data.CreateProduct("Mug", root, price: 10m);
        data.AddWarehouseToProductRoot(root, warehouse);
        data.CreateProductWarehouse(product, warehouse, stock: 9, reservedStock: 2);
        var order = data.CreateOrder(
            data.CreateInvoice(total: 20m), warehouse, data.CreateShippingOption("Free", warehouse, fixedCost: 0m), OrderStatus.Processing);
        data.CreateLineItem(order, product: product, name: "Mug", quantity: 2, amount: 10m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var deadlock = new DeadlockOnce("merchelloOrders");
        using var scope = _fixture.CreateScope();

        var result = await CreateInvoices(scope, deadlock).UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = order.Id, NewStatus = OrderStatus.Shipped });

        deadlock.Count.ShouldBe(1);
        result.ResultObject.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        await using var db = _fixture.CreateDbContext();
        var stock = await db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == product.Id);
        (stock.Stock, stock.ReservedStock).ShouldBe((7, 0));
    }

    /// <summary>Two orders are deleted while another request keeps one of them busy for longer than the limit.</summary>
    [Fact]
    public async Task DeletingAnOrderThatStaysBusy_SaysSo_AndDeletesNothing()
    {
        var data = _fixture.CreateDataBuilder();
        List<Guid> ids = [data.CreateInvoice(total: 10m).Id];
        while (ids.Select(IndexOf).Distinct().Count() < 2) // Two that do not share a lock
        {
            ids.Add(data.CreateInvoice(total: 10m).Id);
        }

        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        // The lock that is taken second: only that wait has a limit
        var second = ids.OrderByDescending(IndexOf).First();
        var isReleased = new TaskCompletionSource<bool>();
        var isBusy = new TaskCompletionSource();
        var other = Together.StartRequest(() => Core.Payments.Services.InvoicePaymentLocks.ExecuteLockedAsync(second, () =>
        {
            isBusy.SetResult();
            return isReleased.Task;
        }));
        await isBusy.Task;
        using var scope = _fixture.CreateScope();

        InvoiceDeletionResult result;
        try
        {
            result = await ActivatorUtilities.CreateInstance<InvoiceService>(scope.ServiceProvider).DeleteInvoicesAsync(ids);
        }
        finally
        {
            isReleased.SetResult(true);
        }

        await other;
        result.DeletedCount.ShouldBe(0);
        result.Refused.Select(r => r.InvoiceId).ShouldBe(ids, ignoreOrder: true);
        result.Refused.ShouldAllBe(r => r.Reason.Contains("try again") && r.InvoiceNumber != "");
        await using var db = _fixture.CreateDbContext();
        (await db.Invoices.CountAsync(i => i.IsDeleted)).ShouldBe(0);

        static int IndexOf(Guid id) => Core.Payments.Services.InvoicePaymentLocks.Locks.Stripes
            .ToList().IndexOf(Core.Payments.Services.InvoicePaymentLocks.Locks.GetStripe(id));
    }

    private async Task<string?> MakeOrderAsync(bool isCheckout, DeadlockOnce deadlock, string? numberOfTheSite = null)
    {
        using var scope = _fixture.CreateScope();
        var invoices = CreateInvoices(scope, deadlock);
        if (isCheckout)
        {
            var driver = new CheckoutPaymentTestDriver(_fixture);
            await driver.StartCheckoutAsync();
            ChooseNumber();
            var basket = await _fixture.GetService<ICheckoutService>().GetBasket(new GetBasketParameters());
            var made = await invoices.CreateOrderFromBasketAsync(basket!, await driver.Sessions.GetSessionAsync(driver.BasketId));
            made.Success.ShouldBeTrue(string.Join("; ", made.Messages.Select(m => m.Message)));
        }
        else
        {
            var data = _fixture.CreateDataBuilder();
            data.CreateShippingOption("Post", data.CreateWarehouse("Main", "GB"), fixedCost: 0m);
            await data.SaveChangesAsync();
            _fixture.DbContext.ChangeTracker.Clear();
            ChooseNumber();
            var address = new AddressDto { Name = "A", Email = "a@example.com", AddressOne = "1", TownCity = "London", PostalCode = "E1 1AA", CountryCode = "GB" };
            var made = await invoices.CreateManualOrderAsync(
                new CreateManualOrderDto { BillingAddress = address, ShippingAddress = address }, authorId: null, authorName: "Sam");
            made.Success.ShouldBeTrue(made.ErrorMessage);
        }

        deadlock.Count.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        return await db.Invoices.Select(i => i.InvoiceNumber).SingleAsync();

        void ChooseNumber()
        {
            if (numberOfTheSite != null)
            {
                _fixture.Handlers.On<InvoiceSavingNotification>(n => { n.Invoice.InvoiceNumber = numberOfTheSite; return Task.CompletedTask; });
            }
        }
    }

    private InvoiceService CreateInvoices(IServiceScope scope, DeadlockOnce deadlock) =>
        ActivatorUtilities.CreateInstance<InvoiceService>(scope.ServiceProvider, InterceptedScopeProviderFactory.Create(_fixture, deadlock));
}
