using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Subscriptions;

/// <summary>
/// A paid renewal without stock is held. The order says why, and what it never reserved is never given back.
/// </summary>
[Collection("Integration Tests")]
public class SubscriptionRenewalStockTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public SubscriptionRenewalStockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ARenewalWithoutStock_IsHeldWithAReason_AndCancelledWithoutReturningStock(bool wholeInvoice)
    {
        var site = new SubscriptionRenewalTestHost(_fixture, inventoryService: _fixture.GetService<IInventoryService>());
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(quantity: 3));
        await SetStockAsync(stock: 5, reserved: 4); // Only one is free, another order holds four

        var order = (await site.RenewAsync(subscription, amount: null)).Orders!.Single();

        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNullOrWhiteSpace();
        UnreservedStock.Get(order).ShouldBe(new Dictionary<Guid, int> { [order.LineItems!.Single().Id] = 3 });

        var invoices = _fixture.GetService<IInvoiceService>();
        if (wholeInvoice)
        {
            (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = order.InvoiceId, Reason = "No stock" })).Success.ShouldBeTrue();
        }
        else
        {
            (await invoices.CancelOrderAsync(order.Id, "No stock")).Success.ShouldBeTrue();
        }

        (await ReadStockAsync()).ShouldBe((5, 4));
    }

    [Fact]
    public async Task ARenewalWithoutStock_ReservesItWhenStaffReleaseIt()
    {
        var site = new SubscriptionRenewalTestHost(_fixture, inventoryService: _fixture.GetService<IInventoryService>());
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(quantity: 3));
        await SetStockAsync(stock: 1, reserved: 0);
        var order = (await site.RenewAsync(subscription, amount: null)).Orders!.Single();
        await SetStockAsync(stock: 10, reserved: 0);

        var released = await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = order.Id,
            NewStatus = OrderStatus.ReadyToFulfill
        });

        released.Success.ShouldBeTrue(string.Join("; ", released.Messages.Select(m => m.Message)));
        (await ReadStockAsync()).ShouldBe((10, 3));
    }

    [Fact]
    public async Task StockThatCannotBeChecked_HoldsTheRenewalToo()
    {
        var inventory = new Mock<IInventoryService>();
        inventory
            .Setup(i => i.ReserveStockDetailedAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException());
        var site = new SubscriptionRenewalTestHost(_fixture, inventoryService: inventory.Object);
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync());

        var order = (await site.RenewAsync(subscription, amount: null)).Orders!.Single();

        order.Status.ShouldBe(OrderStatus.OnHold);
        OrderHoldState.GetDetails(order).Reason.ShouldNotBeNullOrWhiteSpace();
        UnreservedStock.Has(order).ShouldBeTrue();
    }

    /// <summary>
    /// The customer has paid and nothing is made to deliver, so staff must read it on the invoice.
    /// </summary>
    [Fact]
    public async Task ARenewalWithoutAnyWarehouse_TellsStaffThatThereIsNoOrder()
    {
        var site = new SubscriptionRenewalTestHost(_fixture, inventoryService: _fixture.GetService<IInventoryService>());
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync());
        await using (var db = _fixture.CreateDbContext())
        {
            db.Warehouses.RemoveRange(await db.Warehouses.Include(w => w.ShippingOptions).ToListAsync());
            await db.SaveChangesAsync();
        }

        var renewal = await site.RenewAsync(subscription, amount: null);

        (renewal.Orders ?? []).ShouldBeEmpty();
        renewal.Notes.ShouldContain(note => !note.VisibleToCustomer && note.Description!.Contains("no order was made"));
    }

    /// <summary>
    /// Two boxes of three mugs are renewed. Then staff put plates in the box instead, and the order is cancelled.
    /// </summary>
    [Fact]
    public async Task ARenewedBundleThatIsChangedLater_GivesBackWhatItReserved()
    {
        var site = new SubscriptionRenewalTestHost(_fixture, inventoryService: _fixture.GetService<IInventoryService>());
        var subscription = await site.SubscribeAsync(await site.CreateOrderAsync(quantity: 2));
        await SetStockAsync(stock: 0, reserved: 0); // Of the box itself, which is packed for each order
        var catalog = new BundleTestCatalog(_fixture);
        var mug = await catalog.CreateProductAsync("Mug");
        var plate = await catalog.CreateProductAsync("Plate");
        var box = await _fixture.DbContext.Products.AsNoTracking().SingleAsync(p => p.Id == subscription.ProductId);
        // The first box is sent before it becomes a bundle
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(set => set.SetProperty(order => order.Status, OrderStatus.Completed));
        await catalog.SaveBundleAsync(box, (mug, 3));
        var warehouseId = await _fixture.DbContext.ProductWarehouses.Select(row => row.WarehouseId).SingleAsync();
        await using (var db = _fixture.CreateDbContext())
        {
            db.ProductWarehouses.AddRange(new[] { mug, plate }.Select(part =>
                new ProductWarehouse { ProductId = part.Id, WarehouseId = warehouseId, Stock = 10, ReservedStock = 1, TrackStock = true }));
            await db.SaveChangesAsync();
        }

        var order = (await site.RenewAsync(subscription, amount: null)).Orders!.Single();
        (await ReadReservedAsync(mug, plate)).ShouldBe([7, 1]);
        await catalog.SaveBundleAsync(box, (plate, 1));
        _fixture.DbContext.ChangeTracker.Clear();

        (await _fixture.GetService<IInvoiceService>().CancelOrderAsync(order.Id, "Not needed")).Success.ShouldBeTrue();

        (await ReadReservedAsync(mug, plate)).ShouldBe([1, 1]);
    }

    private async Task<List<int>> ReadReservedAsync(params Product[] products)
    {
        await using var db = _fixture.CreateDbContext();
        var rows = await db.ProductWarehouses.AsNoTracking().ToDictionaryAsync(row => row.ProductId, row => row.ReservedStock);
        return products.Select(product => rows[product.Id]).ToList();
    }

    private async Task SetStockAsync(int stock, int reserved)
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.SingleAsync();
        (row.Stock, row.ReservedStock) = (stock, reserved);
        await db.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<(int Stock, int Reserved)> ReadStockAsync()
    {
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync();
        return (row.Stock, row.ReservedStock);
    }
}
