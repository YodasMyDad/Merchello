using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// Goods that have left are history. What a parcel took from stock is recorded with it, so nothing that happens to the
/// catalogue or to other parcels afterwards changes it.
/// </summary>
[Collection("Integration Tests")]
public class ParcelStockHistoryTests : IClassFixture<ServiceTestFixture>
{
    private static readonly (string Sku, int Quantity)[] Kit = [("COMP", 2), ("PART", 1)];

    private readonly ServiceTestFixture _fixture;

    public ParcelStockHistoryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData("sku", false)]
    [InlineData("sku", true)]
    [InlineData("removed", false)]
    [InlineData("removed", true)]
    [InlineData("quantity", false)]
    [InlineData("quantity", true)]
    [InlineData("no bundle", false)]
    [InlineData("no bundle", true)]
    public async Task BundleEditedAfterItShipped_LaterReportsChangeNothing(string edit, bool pollFirst)
    {
        var scenario = await CreateShippedKitAsync(pollFirst);
        await scenario.EditCatalogueAsync(edit);

        SetOrder(scenario, "Fulfilled", Parcel(1, "Completed", Kit, 203, "Delivered"));
        (await scenario.SendEventAsync("order.shipment.delivered", 1)).ShouldBe(200);
        await scenario.ReportShipmentAsync("1", Kit);
        await scenario.PollAsync();

        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
        (await scenario.GetOrderAsync()).Shipments!.Single().LineItems.ShouldHaveSingleItem().Quantity.ShouldBe(1);
    }

    [Theory]
    [InlineData("sku")]
    [InlineData("removed")]
    [InlineData("quantity")]
    [InlineData("no bundle")]
    public async Task BundleEditedAfterItShipped_CancelledParcelGivesBackWhatItTook_ReplacementTakesTheSame(string edit)
    {
        var scenario = await CreateShippedKitAsync(pollFirst: false);
        await scenario.EditCatalogueAsync(edit);

        SetOrder(scenario, "PartiallyFulfilled", Parcel(1, "Cancelled", Kit), Parcel(2, "Processing", Kit));
        (await scenario.SendEventAsync("order.shipment.cancelled", 1)).ShouldBe(200);

        (await scenario.GetStockAsync("COMP")).ShouldBe((10, 6));
        (await scenario.GetStockAsync("PART")).ShouldBe((10, 5));

        // ShipBob still knows the goods by the SKU they were ordered with.
        SetOrder(scenario, "Fulfilled", Parcel(1, "Cancelled", Kit), Parcel(2, "Completed", Kit));
        (await scenario.SendEventAsync("order.shipped", 2)).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
    }

    /// <summary>
    /// The version before this one kept the components of a bundle, but not the goods as a whole. For a parcel that staff
    /// or an even older version made, only the lines are known.
    /// </summary>
    [Theory]
    [InlineData("sku", false)]
    [InlineData("removed", false)]
    [InlineData("quantity", false)]
    [InlineData("sku", true)]
    [InlineData("removed", true)]
    [InlineData("quantity", true)]
    public async Task ParcelOfAnEarlierVersion_BundleEdited_StockIsLeftAlone(string edit, bool onlyLinesKnown)
    {
        var scenario = await CreateShippedKitAsync(pollFirst: false);
        await scenario.ForgetRecordsAsync(withBundleComponents: onlyLinesKnown);
        await scenario.EditCatalogueAsync(edit);

        SetOrder(scenario, "Fulfilled", Parcel(1, "Completed", Kit, 203, "Delivered"));
        (await scenario.SendEventAsync("order.shipment.delivered", 1)).ShouldBe(200);
        await scenario.PollAsync();

        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
        (await scenario.GetOrderAsync()).Shipments!.Single().LineItems.ShouldHaveSingleItem().Quantity.ShouldBe(1);
    }

    [Theory]
    [InlineData(false, "sku")]
    [InlineData(false, "removed")]
    [InlineData(false, "quantity")]
    [InlineData(true, "sku")]
    public async Task ParcelOfAnEarlierVersionIsCancelled_GivesBackWhatItsLinesSay(bool onlyLinesKnown, string edit)
    {
        var scenario = await CreateShippedKitAsync(pollFirst: false);
        await scenario.ForgetRecordsAsync(withBundleComponents: onlyLinesKnown);
        await scenario.EditCatalogueAsync(edit);

        (await _fixture.GetService<IFulfilmentService>().ProcessShipmentUpdateAsync(
            scenario.CreateShipmentUpdate("1") with { IsCancelled = true })).Success.ShouldBeTrue();

        (await scenario.GetStockAsync("COMP")).ShouldBe((10, 6));
        (await scenario.GetStockAsync("PART")).ShouldBe((10, 5));
    }

    [Fact]
    public async Task PlainParcelOfAnEarlierVersion_IsKeptWhenAnotherParcelIsReplaced()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.ReportShipmentAsync("1", ("SKU-A", 3));
        await scenario.ReportShipmentAsync("2", ("SKU-B", 2));
        await scenario.ForgetRecordsAsync();

        (await _fixture.GetService<IFulfilmentService>().ProcessShipmentUpdateAsync(
            scenario.CreateShipmentUpdate("3", ("SKU-B", 2)) with
            {
                OtherShipments = [scenario.CreateShipmentUpdate("1", ("SKU-A", 3)), scenario.CreateShipmentUpdate("2") with { IsCancelled = true }]
            })).Success.ShouldBeTrue();

        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
        (await scenario.GetOrderAsync()).Shipments!.Single(s => s.ProviderShipmentId == "3").LineItems.ShouldHaveSingleItem().Quantity.ShouldBe(2);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    [InlineData(true, 2)]
    public async Task SameProductOnTwoLines_CancelledAndReplacedParcel_CountsOnce(bool pollFirst, int cancelled)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.AddLineAsync("SKU-A", 1);
        (string, int)[] ordered = [("SKU-A", 4), ("SKU-B", 2)];
        (string, int)[][] goods = [[("SKU-A", 3), ("SKU-B", 2)], [("SKU-A", 1)]];
        void Set(params object[] parcels) =>
            scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, "Fulfilled", ordered, parcels);

        Set(Parcel(1, "Completed", goods[0]), Parcel(2, "Completed", goods[1]));
        if (pollFirst)
        {
            await scenario.PollAsync();
        }

        await scenario.SendEventAsync("order.shipped", 1);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((6, 4));

        object Current(int id) => Parcel(id, id == cancelled ? "Cancelled" : "Completed", goods[id - 1]);
        Set(Current(1), Current(2));
        await scenario.SendEventAsync("order.shipment.cancelled", cancelled);
        await scenario.PollAsync();
        (await scenario.GetStockAsync("SKU-A")).ShouldBe(cancelled == 1 ? (9, 7) : (7, 5));

        Set(Parcel(3, "Completed", goods[cancelled - 1]), Current(1), Current(2));
        await scenario.SendEventAsync("order.shipped", 3);
        await scenario.PollAsync();
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((6, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
    }

    private async Task<ShipBobOrderScenario> CreateShippedKitAsync(bool pollFirst)
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);
        SetOrder(scenario, "Fulfilled", Parcel(1, "Completed", Kit));
        if (pollFirst)
        {
            await scenario.PollAsync();
        }

        (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(200);
        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
        return scenario;
    }

    private static void SetOrder(ShipBobOrderScenario scenario, string status, params object[] parcels) =>
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, status, Kit, parcels);
}
