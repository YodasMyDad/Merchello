using Merchello.Core.Accounting.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// A provider tells the same departure twice: as an order status and as a shipment. The components of a bundle leave
/// stock once, whichever comes first and however often each is repeated.
/// </summary>
[Collection("Integration Tests")]
public class BundleStockAllocationOrderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public BundleStockAllocationOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("status,shipment", true)]
    [InlineData("shipment,status", true)]
    [InlineData("status,shipment", false)]
    [InlineData("shipment,status", false)]
    [InlineData("status,status,shipment,shipment,status", true)]
    [InlineData("shipment,shipment,status,shipment", false)]
    public async Task StatusAndShipment_InAnyOrder_TakeTheComponentsOnce(string reports, bool byComponent)
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);
        (string, int)[] items = byComponent ? [("COMP", 2), ("PART", 1)] : [("KIT", 1)];

        foreach (var report in reports.Split(','))
        {
            await (report == "status" ? scenario.ReportStatusAsync(OrderStatus.Shipped) : scenario.ReportShipmentAsync("S1", items));
        }

        await AssertTakenOnceAsync(scenario);
    }

    [Fact]
    public async Task ComponentsInTwoParcelsAroundTheStatus_AreTakenOnce()
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);

        await scenario.ReportShipmentAsync("S1", ("COMP", 2));
        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((10, 5));
        await scenario.ReportStatusAsync(OrderStatus.Shipped);
        await scenario.ReportShipmentAsync("S2", ("PART", 1));
        await scenario.ReportStatusAsync(OrderStatus.Completed);

        await AssertTakenOnceAsync(scenario);
    }

    [Fact]
    public async Task StatusRecordedByAnEarlierVersion_LaterShipmentStillTakesNothing()
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);
        await scenario.ReportStatusAsync(OrderStatus.Shipped);

        // Earlier versions recorded one bundle under its own product instead of its components.
        var order = await _fixture.DbContext.Orders.Include(o => o.LineItems).SingleAsync(o => o.Id == scenario.OrderId);
        var line = order.LineItems!.Single();
        order.ExtendedData["Fulfilment:StatusAllocatedQuantities"] = $$"""{"{{line.Id:N}}:{{line.ProductId:N}}":1}""";
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        await scenario.ReportShipmentAsync("S1", ("COMP", 2), ("PART", 1));

        await AssertTakenOnceAsync(scenario);
    }

    [Fact]
    public async Task PlainProduct_PartlyShippedThenCompletedThenTheRest_IsTakenOnce()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);

        await scenario.ReportShipmentAsync("S1", ("SKU-A", 1));
        await scenario.ReportStatusAsync(OrderStatus.Completed);
        await scenario.ReportShipmentAsync("S2", ("SKU-A", 2), ("SKU-B", 2));

        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    private static async Task AssertTakenOnceAsync(ShipBobOrderScenario scenario)
    {
        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
    }
}
