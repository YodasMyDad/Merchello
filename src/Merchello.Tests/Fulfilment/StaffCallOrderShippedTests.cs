using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// Staff call an order shipped or completed without making parcels. The goods have left: they are taken from stock once and
/// are no longer reserved. The order has 3 x SKU-A and 2 x SKU-B, 10 of each are in stock and others have reserved 4 of each.
/// </summary>
[Collection("Integration Tests")]
public class StaffCallOrderShippedTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StaffCallOrderShippedTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public async Task GoodsLeaveStockOnce(OrderStatus status)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);

        await SetStatusAsync(scenario, status);
        await AssertStockAsync(scenario, a: (7, 4), b: (8, 4));

        if (status == OrderStatus.Shipped)
        {
            await SetStatusAsync(scenario, OrderStatus.Completed);
        }

        await scenario.ReportStatusAsync(OrderStatus.Completed);
        await scenario.ReportShipmentAsync("1", ("SKU-A", 3), ("SKU-B", 2));
        await AssertStockAsync(scenario, a: (7, 4), b: (8, 4));
    }

    [Fact]
    public async Task ParcelMadeAfterwards_TakesNothing_AndCancellingItGivesTheGoodsBack()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await SetStatusAsync(scenario, OrderStatus.Shipped);
        await SetStatusAsync(scenario, OrderStatus.OnHold);
        await SetStatusAsync(scenario, OrderStatus.Processing);

        var parcel = await CreateParcelAsync(scenario, a: 3, b: 2);
        await AssertStockAsync(scenario, a: (7, 4), b: (8, 4));

        (await Shipments.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = parcel,
            NewStatus = ShipmentStatus.Cancelled
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await AssertStockAsync(scenario, a: (10, 7), b: (10, 6));

        await SetStatusAsync(scenario, OrderStatus.Shipped);
        await AssertStockAsync(scenario, a: (7, 4), b: (8, 4));
    }

    [Fact]
    public async Task PartlySentOrder_TakesOnlyTheRest()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await CreateParcelAsync(scenario, a: 2, b: 0);
        await AssertStockAsync(scenario, a: (8, 5), b: (10, 6));

        await SetStatusAsync(scenario, OrderStatus.Shipped);

        await AssertStockAsync(scenario, a: (7, 4), b: (8, 4));
    }

    [Fact]
    public async Task Bundle_TakesItsParts()
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);

        await SetStatusAsync(scenario, OrderStatus.Shipped);

        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
    }

    [Fact]
    public async Task TooLittleStock_IsRefused_AndNothingChanges()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await _fixture.DbContext.ProductWarehouses
            .Where(pw => pw.Product.Name == "SKU-B")
            .ExecuteUpdateAsync(set => set.SetProperty(pw => pw.Stock, 1));

        var result = await UpdateStatusAsync(scenario, OrderStatus.Shipped);

        result.ResultObject.ShouldBeFalse();
        result.Messages.ShouldHaveSingleItem().Message.ShouldBe(
            "The warehouse does not have enough stock of SKU-B to send this order. Correct the stock first.");
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Processing);
        await AssertStockAsync(scenario, a: (10, 7), b: (1, 6));
    }

    [Fact]
    public async Task UntrackedStock_IsNotCounted()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await _fixture.DbContext.ProductWarehouses
            .Where(pw => pw.Product.Name == "SKU-B")
            .ExecuteUpdateAsync(set => set.SetProperty(pw => pw.Stock, 0).SetProperty(pw => pw.TrackStock, false));

        await SetStatusAsync(scenario, OrderStatus.Shipped);

        await AssertStockAsync(scenario, a: (7, 4), b: (0, 6));
    }

    [Theory]
    [InlineData(OrderStatus.Shipped, true, true)]
    [InlineData(OrderStatus.Shipped, false, false)]
    [InlineData(OrderStatus.Processing, true, false)]
    public async Task CustomStatusNamedShipped_TakesStockOnlyWhenItMakesTheOrderShipped(OrderStatus mapped, bool isSynced, bool leaves)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        var statuses = _fixture.GetService<ICustomOrderStatusService>();
        var created = await statuses.CreateAsync(new CreateCustomOrderStatusParameters
        {
            Alias = "shipped-by-courier",
            Name = "Shipped",
            ColorHex = "#8b5cf6",
            MappedOrderStatus = mapped,
            IsActive = true
        });
        created.Success.ShouldBeTrue();

        (await statuses.AssignToOrderAsync(new AssignCustomOrderStatusParameters
        {
            OrderId = scenario.OrderId,
            CustomOrderStatusId = created.ResultObject!.Id,
            SyncMappedOrderStatus = isSynced
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await scenario.GetOrderAsync()).Status.ShouldBe(leaves ? OrderStatus.Shipped : OrderStatus.Processing);
        await AssertStockAsync(scenario, leaves ? (7, 4) : (10, 7), leaves ? (8, 4) : (10, 6));
    }

    private IShipmentService Shipments => _fixture.GetService<IShipmentService>();

    private async Task<CrudResult<bool>> UpdateStatusAsync(ShipBobOrderScenario scenario, OrderStatus status)
    {
        var result = await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = scenario.OrderId, NewStatus = status });
        _fixture.DbContext.ChangeTracker.Clear();
        return result;
    }

    private async Task SetStatusAsync(ShipBobOrderScenario scenario, OrderStatus status)
    {
        var result = await UpdateStatusAsync(scenario, status);
        result.ResultObject.ShouldBeTrue();
        result.Messages.ShouldBeEmpty();
    }

    private async Task<Guid> CreateParcelAsync(ShipBobOrderScenario scenario, int a, int b)
    {
        var lines = await _fixture.DbContext.LineItems.AsNoTracking()
            .Where(li => li.OrderId == scenario.OrderId)
            .ToDictionaryAsync(li => li.Id, li => li.Sku == "SKU-A" ? a : b);
        var created = await Shipments.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = scenario.OrderId,
            LineItems = lines.Where(line => line.Value > 0).ToDictionary()
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return created.ResultObject!.Id;
    }

    private static async Task AssertStockAsync(ShipBobOrderScenario scenario, (int Stock, int Reserved) a, (int Stock, int Reserved) b)
    {
        (await scenario.GetStockAsync("SKU-A")).ShouldBe(a);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe(b);
    }
}
