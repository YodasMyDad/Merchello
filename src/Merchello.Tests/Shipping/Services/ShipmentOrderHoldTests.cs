using Merchello.Core.Accounting.Models;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Shipping.Services;

/// <summary>
/// Shipment changes must never take an order off hold (or out of the backorder queue), and stock for a
/// held order must not leave the building.
/// </summary>
[Collection("Integration Tests")]
public class ShipmentOrderHoldTests
{
    private readonly ServiceTestFixture _fixture;
    private readonly IShipmentService _shipmentService;

    public ShipmentOrderHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _shipmentService = fixture.GetService<IShipmentService>();
    }

    [Theory]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.AwaitingStock)]
    public async Task CancelPreparedShipment_BlockedOrder_KeepsStatusAndRestoresStock(OrderStatus blockedStatus)
    {
        var (order, shipment, productId, warehouseId) = await SeedPreparedShipmentAsync();
        await SetOrderStatusAsync(order.Id, blockedStatus);

        var result = await SetShipmentStatusAsync(shipment.Id, ShipmentStatus.Cancelled);

        result.Success.ShouldBeTrue();
        result.ResultObject!.Status.ShouldBe(ShipmentStatus.Cancelled);
        (await GetOrderStatusAsync(order.Id)).ShouldBe(blockedStatus);
        await ShouldHaveStockAsync(productId, warehouseId, 100);
    }

    [Theory]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.AwaitingStock)]
    public async Task DeletePreparedShipment_BlockedOrder_KeepsStatusAndRestoresStock(OrderStatus blockedStatus)
    {
        var (order, shipment, productId, warehouseId) = await SeedPreparedShipmentAsync();
        await SetOrderStatusAsync(order.Id, blockedStatus);

        (await _shipmentService.DeleteShipmentAsync(shipment.Id)).ShouldBeTrue();

        (await GetOrderStatusAsync(order.Id)).ShouldBe(blockedStatus);
        await ShouldHaveStockAsync(productId, warehouseId, 100);
    }

    [Theory]
    [InlineData(OrderStatus.OnHold)]
    [InlineData(OrderStatus.AwaitingStock)]
    public async Task DispatchPreparedShipment_BlockedOrder_IsRejected(OrderStatus blockedStatus)
    {
        var (order, shipment, _, _) = await SeedPreparedShipmentAsync();
        await SetOrderStatusAsync(order.Id, blockedStatus);

        var result = await SetShipmentStatusAsync(shipment.Id, ShipmentStatus.Shipped);

        result.Success.ShouldBeFalse();
        (await GetOrderStatusAsync(order.Id)).ShouldBe(blockedStatus);
        (await GetShipmentAsync(shipment.Id)).Status.ShouldBe(ShipmentStatus.Preparing);
    }

    [Theory]
    [InlineData(ShipmentStatus.Preparing, ShipmentStatus.ReadyForPickup)]
    [InlineData(ShipmentStatus.ReadyForPickup, ShipmentStatus.PickedUp)]
    public async Task HandOverPickupShipment_OrderOnHold_IsRejected(ShipmentStatus current, ShipmentStatus target)
    {
        var (order, shipment, _, _) = await SeedPreparedShipmentAsync();
        await _fixture.DbContext.Shipments
            .Where(s => s.Id == shipment.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.ShipmentType, ShipmentType.LocalPickup)
                .SetProperty(x => x.Status, current));
        await SetOrderStatusAsync(order.Id, OrderStatus.OnHold);

        var result = await SetShipmentStatusAsync(shipment.Id, target);

        result.Success.ShouldBeFalse();
        (await GetOrderStatusAsync(order.Id)).ShouldBe(OrderStatus.OnHold);
        (await GetShipmentAsync(shipment.Id)).Status.ShouldBe(current);
    }

    [Fact]
    public async Task DeliverShipmentThatLeftBeforeTheHold_IsRecordedAndOrderStaysOnHold()
    {
        var (order, shipment, _, _) = await SeedPreparedShipmentAsync();
        (await SetShipmentStatusAsync(shipment.Id, ShipmentStatus.Shipped)).Success.ShouldBeTrue();
        await SetOrderStatusAsync(order.Id, OrderStatus.OnHold);

        (await SetShipmentStatusAsync(shipment.Id, ShipmentStatus.Delivered)).Success.ShouldBeTrue();

        (await GetShipmentAsync(shipment.Id)).Status.ShouldBe(ShipmentStatus.Delivered);
        (await GetOrderStatusAsync(order.Id)).ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task CancelPreparedShipment_OrderNotHeld_RevertsToReadyToFulfill()
    {
        var (order, shipment, _, _) = await SeedPreparedShipmentAsync();
        (await GetOrderStatusAsync(order.Id)).ShouldBe(OrderStatus.Processing);

        (await SetShipmentStatusAsync(shipment.Id, ShipmentStatus.Cancelled)).Success.ShouldBeTrue();

        (await GetOrderStatusAsync(order.Id)).ShouldBe(OrderStatus.ReadyToFulfill);
    }

    private async Task<Merchello.Core.Shared.Models.CrudResult<Shipment>> SetShipmentStatusAsync(
        Guid shipmentId,
        ShipmentStatus status)
    {
        var result = await _shipmentService.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = shipmentId,
            NewStatus = status
        });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task<(Order Order, Shipment Shipment, Guid ProductId, Guid WarehouseId)> SeedPreparedShipmentAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Hold Warehouse", "GB");
        var shippingOption = builder.CreateShippingOption("Standard Delivery", warehouse, fixedCost: 5m);
        var productRoot = builder.CreateProductRoot("Held Product", builder.CreateTaxGroup("Standard VAT", 20m));
        var product = builder.CreateProduct("Held Product Variant", productRoot, price: 25m);
        builder.AddWarehouseToProductRoot(productRoot, warehouse);
        builder.CreateProductWarehouse(product, warehouse, stock: 100);
        var invoice = builder.CreateInvoice(total: 60m);
        var order = builder.CreateOrder(invoice, warehouse, shippingOption, OrderStatus.ReadyToFulfill);
        var lineItem = builder.CreateLineItem(order, product, quantity: 2, amount: 25m, taxRate: 20m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var inventory = _fixture.GetService<IInventoryService>();
        (await inventory.ReserveStockAsync(product.Id, warehouse.Id, 2)).ResultObject.ShouldBeTrue();
        var created = await _shipmentService.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = order.Id,
            LineItems = new Dictionary<Guid, int> { { lineItem.Id, 2 } }
        });
        created.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await ShouldHaveStockAsync(product.Id, warehouse.Id, 98);

        return (order, created.ResultObject!, product.Id, warehouse.Id);
    }

    private async Task SetOrderStatusAsync(Guid orderId, OrderStatus status)
    {
        await _fixture.DbContext.Orders
            .Where(o => o.Id == orderId)
            .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<OrderStatus> GetOrderStatusAsync(Guid orderId) =>
        (await _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).Status;

    private async Task<Shipment> GetShipmentAsync(Guid shipmentId) =>
        await _fixture.DbContext.Shipments.AsNoTracking().SingleAsync(s => s.Id == shipmentId);

    private async Task ShouldHaveStockAsync(Guid productId, Guid warehouseId, int expected)
    {
        var stock = await _fixture.DbContext.ProductWarehouses
            .AsNoTracking()
            .SingleAsync(pw => pw.ProductId == productId && pw.WarehouseId == warehouseId);
        stock.Stock.ShouldBe(expected);
    }
}
