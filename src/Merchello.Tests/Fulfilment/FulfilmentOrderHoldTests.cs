using Merchello.Core.Accounting.Extensions;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// What a fulfilment provider reports about a held order is always recorded, but only a hold the provider placed
/// itself may end because of it.
/// </summary>
[Collection("Integration Tests")]
public class FulfilmentOrderHoldTests : IClassFixture<ServiceTestFixture>
{
    private const string Reference = "3PL-HELD-1";

    private readonly ServiceTestFixture _fixture;
    private readonly IFulfilmentService _fulfilment;
    private readonly IInvoiceService _invoices;

    public FulfilmentOrderHoldTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _fulfilment = fixture.GetService<IFulfilmentService>();
        _invoices = fixture.GetService<IInvoiceService>();
    }

    [Theory]
    [InlineData(OrderStatus.Processing)]
    [InlineData(OrderStatus.PartiallyShipped)]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    [InlineData(OrderStatus.FulfilmentFailed)]
    public async Task StatusUpdate_OrderHeldByStaff_IsRecordedAndOrderStaysOnHold(OrderStatus reported)
    {
        var order = await CreateSubmittedOrderAsync();
        await SetStatusAsync(order.Id, OrderStatus.OnHold);

        await ReportStatusAsync(reported);

        var updated = await GetOrderAsync(order.Id);
        updated.Status.ShouldBe(OrderStatus.OnHold);
        updated.ExtendedData["Fulfilment:ProviderStatus"].ToString().ShouldBe(reported.ToString());
        updated.CompletedDate.ShouldBeNull();
        updated.ShippedDate.HasValue.ShouldBe(reported is OrderStatus.Shipped or OrderStatus.Completed);
    }

    [Fact]
    public async Task ShipmentUpdate_OrderHeldByStaff_IsRecordedAndOrderStaysOnHold()
    {
        var order = await CreateSubmittedOrderAsync();
        await SetStatusAsync(order.Id, OrderStatus.OnHold);

        await ReportShipmentAsync();

        var updated = await GetOrderAsync(order.Id);
        updated.Status.ShouldBe(OrderStatus.OnHold);
        updated.ShippedDate.ShouldNotBeNull();
        var shipment = updated.Shipments!.ShouldHaveSingleItem();
        shipment.Status.ShouldBe(ShipmentStatus.Shipped);
        shipment.TrackingNumber.ShouldBe("TRACK-1");
        (await GetStockAsync()).ShouldBe((8, 0));
    }

    [Fact]
    public async Task StatusUpdate_ShippedTwiceWhileHeld_TakesStockOnce()
    {
        var order = await CreateSubmittedOrderAsync();
        await SetStatusAsync(order.Id, OrderStatus.OnHold);

        await ReportStatusAsync(OrderStatus.Shipped);
        await ReportStatusAsync(OrderStatus.Shipped);

        (await GetStockAsync()).ShouldBe((8, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderEndsItsOwnHold_OrderContinues(bool viaShipment)
    {
        var order = await CreateSubmittedOrderAsync();
        await ReportStatusAsync(OrderStatus.OnHold);
        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);

        await ReportProgressAsync(viaShipment);

        var updated = await GetOrderAsync(order.Id);
        updated.Status.ShouldBe(OrderStatus.Shipped);
        updated.GetProtectedExtendedData().Keys.ShouldNotContain("HoldPlacedBy");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderHoldTakenOverByStaff_StaysOnHold(bool viaShipment)
    {
        var order = await CreateSubmittedOrderAsync();
        await ReportStatusAsync(OrderStatus.OnHold);
        await SetStatusAsync(order.Id, OrderStatus.OnHold);
        await ReportStatusAsync(OrderStatus.OnHold);

        await ReportProgressAsync(viaShipment);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderHoldWithStaffCustomHoldStatus_StaysOnHold(bool viaShipment)
    {
        var order = await CreateSubmittedOrderAsync();
        await ReportStatusAsync(OrderStatus.OnHold);
        var customStatuses = _fixture.GetService<ICustomOrderStatusService>();
        var fraudReview = await customStatuses.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "fraud-review",
            Name = "Fraud review",
            MappedOrderStatus = OrderStatus.OnHold
        });
        (await customStatuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = order.Id,
            CustomOrderStatusId = fraudReview.ResultObject!.Id,
            SyncMappedOrderStatus = true
        })).Success.ShouldBeTrue();

        await ReportProgressAsync(viaShipment);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProviderHoldWithDisputedPayment_StaysOnHold(bool viaShipment)
    {
        var order = await CreateSubmittedOrderAsync();
        await ReportStatusAsync(OrderStatus.OnHold);
        var payments = _fixture.GetService<IPaymentService>();
        (await payments.RecordPaymentAsync(new RecordPaymentParameters
        {
            InvoiceId = order.InvoiceId,
            ProviderAlias = "manual",
            TransactionId = "txn_disputed",
            Amount = 10m
        })).Success.ShouldBeTrue();
        (await payments.RecordPaymentDisputeAsync(new RecordPaymentDisputeParameters
        {
            ProviderAlias = "manual",
            DisputeId = "dp_1",
            OriginalTransactionId = "txn_disputed",
            InvoiceId = order.InvoiceId
        })).Success.ShouldBeTrue();

        await ReportProgressAsync(viaShipment);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.OnHold);
    }

    [Fact]
    public async Task StatusUpdate_ProviderCancelsHeldOrder_CancelsTheOrder()
    {
        var order = await CreateSubmittedOrderAsync();
        await SetStatusAsync(order.Id, OrderStatus.OnHold);

        await ReportStatusAsync(OrderStatus.Cancelled);

        (await GetOrderAsync(order.Id)).Status.ShouldBe(OrderStatus.Cancelled);
    }

    private Task ReportProgressAsync(bool viaShipment) =>
        viaShipment ? ReportShipmentAsync() : ReportStatusAsync(OrderStatus.Shipped);

    private async Task ReportStatusAsync(OrderStatus status)
    {
        var result = await _fulfilment.ProcessStatusUpdateAsync(new FulfilmentStatusUpdate
        {
            ProviderReference = Reference,
            ProviderStatus = status.ToString(),
            MappedStatus = status,
            StatusDate = DateTime.UtcNow
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task ReportShipmentAsync()
    {
        var result = await _fulfilment.ProcessShipmentUpdateAsync(new FulfilmentShipmentUpdate
        {
            ProviderReference = Reference,
            ProviderShipmentId = "SHIP-1",
            TrackingNumber = "TRACK-1",
            ShippedDate = DateTime.UtcNow
        });
        result.Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Order> CreateSubmittedOrderAsync()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("3PL Warehouse", "GB");
        var root = builder.CreateProductRoot("Held Product");
        var product = builder.CreateProduct("Held Variant", root, price: 10m);
        var stock = builder.CreateProductWarehouse(product, warehouse, stock: 10);
        stock.ReservedStock = 2;
        var config = builder.CreateFulfilmentProviderConfiguration();
        var invoice = builder.CreateInvoice(total: 20m);
        var order = builder.CreateOrder(invoice, warehouse, status: OrderStatus.Processing);
        order.FulfilmentProviderConfigurationId = config.Id;
        order.FulfilmentProviderReference = Reference;
        builder.CreateLineItem(order, product: product, name: "Held Product", quantity: 2, amount: 10m);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order;
    }

    private async Task SetStatusAsync(Guid orderId, OrderStatus status)
    {
        (await _invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters { OrderId = orderId, NewStatus = status }))
            .Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Order> GetOrderAsync(Guid orderId) =>
        await _fixture.DbContext.Orders.AsNoTracking().Include(o => o.Shipments).SingleAsync(o => o.Id == orderId);

    private async Task<(int Stock, int Reserved)> GetStockAsync()
    {
        var row = await _fixture.DbContext.ProductWarehouses.AsNoTracking().SingleAsync();
        return (row.Stock, row.ReservedStock);
    }
}
