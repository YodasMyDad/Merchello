using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// ShipBob cancels a recorded parcel and sends another one instead. The lines, the stock and the order status follow from
/// the parcels that are left, so it makes no difference how ShipBob lists them, what it reports first or how often.
/// </summary>
[Collection("Integration Tests")]
public class ShipBobParcelReplacementTests : IClassFixture<ServiceTestFixture>
{
    private static readonly object PlainParcel = Parcel(1, "Completed", [("SKU-A", 3)]);
    private static readonly object SentParcel = Parcel(2, "Completed", [("SKU-B", 2)]);
    private static readonly object CancelledParcel = Parcel(2, "Cancelled", [("SKU-B", 2)]);
    private static readonly object NewParcel = Parcel(3, "Completed", [("SKU-B", 2)]);

    private readonly ServiceTestFixture _fixture;

    public ShipBobParcelReplacementTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false, "3")]
    [InlineData(true, "3")]
    [InlineData(false, "2,3,3")]
    [InlineData(true, "2,3,3")]
    [InlineData(false, "poll,3,poll,2")]
    [InlineData(true, "poll,3,poll,2")]
    public async Task ReplacedInOneStep_GoodsLeaveOnce(bool newParcelFirst, string reports)
    {
        var scenario = await CreateShippedAsync();
        SetOrder(scenario, "Fulfilled", newParcelFirst
            ? [NewParcel, CancelledParcel, PlainParcel]
            : [PlainParcel, CancelledParcel, NewParcel]);

        await ReportAsync(scenario, reports);

        await AssertReplacedAsync(scenario);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ReplacedInTwoSteps_GoodsLeaveOnce(bool newParcelFirst, bool withPollingAndRepeats)
    {
        var scenario = await CreateShippedAsync();

        if (newParcelFirst)
        {
            SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel, NewParcel);
            await ReportAsync(scenario, withPollingAndRepeats ? "3,poll,3" : "3");
            (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4), "two parcels cannot hold more than was ordered");
            var parcels = (await scenario.GetOrderAsync()).Shipments!;
            parcels.Single(s => s.ProviderShipmentId == "2").LineItems.ShouldHaveSingleItem().Quantity.ShouldBe(2);
            parcels.Single(s => s.ProviderShipmentId == "3").LineItems.ShouldBeEmpty();
        }
        else
        {
            SetOrder(scenario, "PartiallyFulfilled", PlainParcel, CancelledParcel);
            await ReportAsync(scenario, withPollingAndRepeats ? "poll,2,poll,2" : "2");
            (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.PartiallyShipped);
            (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));
        }

        SetOrder(scenario, "Fulfilled", PlainParcel, CancelledParcel, NewParcel);
        await ReportAsync(scenario, withPollingAndRepeats ? "poll,2,3,poll,3" : newParcelFirst ? "2" : "3");

        await AssertReplacedAsync(scenario);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PollingSawTheOrderShippedFirst_ReplacedParcelTakesTheGoodsOnce(bool inOneStep)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
        await ReportAsync(scenario, "poll,1,2,poll");
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));

        if (!inOneStep)
        {
            SetOrder(scenario, "PartiallyFulfilled", PlainParcel, CancelledParcel);
            await ReportAsync(scenario, "2,poll,2");
            (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.PartiallyShipped);
            (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));
        }

        SetOrder(scenario, "Fulfilled", NewParcel, PlainParcel, CancelledParcel);
        await ReportAsync(scenario, "poll,3,2,poll");

        await AssertReplacedAsync(scenario);
    }

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(1, false, true)]
    [InlineData(1, true, false)]
    [InlineData(1, true, true)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(2, true, false)]
    [InlineData(2, true, true)]
    public async Task BundleInTwoParcels_OneReplaced_ComponentsLeaveOnce(int cancelledParcel, bool newParcelFirst, bool withPollingAndRepeats)
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);
        (string, int) goods = cancelledParcel == 1 ? ("COMP", 2) : ("PART", 1);
        await scenario.ReportShipmentAsync("1", ("COMP", 2));
        await scenario.ReportShipmentAsync("2", ("PART", 1));
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        await AssertBundleTakenAsync(scenario);

        if (newParcelFirst)
        {
            await scenario.ReportShipmentAsync("3", goods);
            await AssertBundleTakenAsync(scenario);
        }

        for (var i = 0; i < (withPollingAndRepeats ? 2 : 1); i++)
        {
            await CancelAsync(scenario, cancelledParcel);
        }

        if (!newParcelFirst)
        {
            // Half a bundle is out, so the order is not shipped until the rest has left too.
            (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.PartiallyShipped);
            (await scenario.GetStockAsync("COMP")).ShouldBe(cancelledParcel == 1 ? (10, 6) : (8, 4));
            (await scenario.GetStockAsync("PART")).ShouldBe(cancelledParcel == 2 ? (10, 5) : (9, 4));
            if (withPollingAndRepeats)
            {
                await scenario.ReportStatusAsync(OrderStatus.PartiallyShipped);
            }

            await scenario.ReportShipmentAsync("3", goods);
        }

        if (withPollingAndRepeats)
        {
            await scenario.ReportStatusAsync(OrderStatus.Shipped);
            await scenario.ReportShipmentAsync("3", goods);
        }

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Shipped);
        order.Shipments!.Where(s => s.Status == ShipmentStatus.Shipped).SelectMany(s => s.LineItems).Sum(li => li.Quantity).ShouldBe(1);
        await AssertBundleTakenAsync(scenario);
    }

    [Theory]
    [InlineData("2")]
    [InlineData("2,2,poll")]
    public async Task ParcelOfACompletedOrderCancelled_OrderStaysCompletedAndNothingStaysReserved(string reports)
    {
        var scenario = await CreateDeliveredAsync();
        SetOrder(scenario, "PartiallyFulfilled", Delivered(1, "SKU-A", 3), CancelledParcel);

        await ReportAsync(scenario, reports);

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Completed);
        order.Shipments!.Single(s => s.ProviderShipmentId == "2").Status.ShouldBe(ShipmentStatus.Cancelled);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 4));
        GetStaffNotes(order).ShouldHaveSingleItem().ShouldContain("the goods are back in stock");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ParcelOfACompletedOrderReplacedLater_NewParcelTakesFreeStockOnly(bool inOneStep)
    {
        var scenario = await CreateDeliveredAsync();
        if (!inOneStep)
        {
            SetOrder(scenario, "PartiallyFulfilled", Delivered(1, "SKU-A", 3), CancelledParcel);
            await ReportAsync(scenario, "2");
        }

        SetOrder(scenario, "Fulfilled", NewParcel, Delivered(1, "SKU-A", 3), CancelledParcel);
        await ReportAsync(scenario, "3,3");

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Completed);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    /// <summary>
    /// Control: cancelling a whole order already worked, and still does now that parcels are cancelled one by one.
    /// </summary>
    [Fact]
    public async Task EveryRecordedParcelCancelled_OrderIsCancelledAndNothingStaysReserved()
    {
        var scenario = await CreateShippedAsync();
        SetOrder(scenario, "Cancelled", Parcel(1, "Cancelled", [("SKU-A", 3)]), CancelledParcel);

        await ReportAsync(scenario, "1,2,poll");

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Cancelled);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 4));
    }

    [Fact]
    public async Task ParcelCancelled_OrderGoesBackOnceAndStaffHaveTheLastWord()
    {
        var scenario = await CreateShippedAsync();
        SetOrder(scenario, "PartiallyFulfilled", PlainParcel, CancelledParcel);
        await ReportAsync(scenario, "2,2,poll");
        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.PartiallyShipped);
        GetStaffNotes(order).ShouldHaveSingleItem().ShouldContain("went back from Shipped to PartiallyShipped");

        (await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = scenario.OrderId,
            NewStatus = OrderStatus.Shipped
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
        await ReportAsync(scenario, "poll,2,1,poll");

        order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Shipped);
        GetStaffNotes(order).Count.ShouldBe(1);
    }

    private async Task<ShipBobOrderScenario> CreateShippedAsync()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled", PlainParcel, SentParcel);
        await ReportAsync(scenario, "1");
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        return scenario;
    }

    private async Task<ShipBobOrderScenario> CreateDeliveredAsync()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled", Delivered(1, "SKU-A", 3), Delivered(2, "SKU-B", 2));
        await ReportAsync(scenario, "1");
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Completed);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
        return scenario;
    }

    private static async Task ReportAsync(ShipBobOrderScenario scenario, string reports)
    {
        foreach (var report in reports.Split(','))
        {
            if (report == "poll")
            {
                await scenario.PollAsync();
                continue;
            }

            (await scenario.SendEventAsync("order.shipped", int.Parse(report))).ShouldBe(200);
        }
    }

    private async Task CancelAsync(ShipBobOrderScenario scenario, int parcelId)
    {
        (await _fixture.GetService<IFulfilmentService>().ProcessShipmentUpdateAsync(
            scenario.CreateShipmentUpdate(parcelId.ToString()) with { IsCancelled = true })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private static async Task AssertReplacedAsync(ShipBobOrderScenario scenario)
    {
        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Shipped);
        order.Shipments!.Count.ShouldBe(3);
        order.Shipments!.Single(s => s.ProviderShipmentId == "2").Status.ShouldBe(ShipmentStatus.Cancelled);
        order.Shipments!.Single(s => s.ProviderShipmentId == "3").LineItems.ShouldHaveSingleItem().Quantity.ShouldBe(2);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    private static async Task AssertBundleTakenAsync(ShipBobOrderScenario scenario)
    {
        (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));
    }

    private static List<string> GetStaffNotes(Order order) => order.Invoice!.Notes
        .Where(note => !note.VisibleToCustomer && note.Description?.StartsWith("The fulfilment provider cancelled", StringComparison.Ordinal) == true)
        .Select(note => note.Description!)
        .ToList();

    private static object Delivered(int id, string sku, int quantity) => Parcel(id, "Completed", [(sku, quantity)], 203, "Delivered");

    private static void SetOrder(ShipBobOrderScenario scenario, string status, params object[] parcels) =>
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, status, ShipBobOrderScenario.Ordered, parcels);
}
