using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// A ShipBob order is sent in one or more parcels. Cancelling one of them cancels that parcel only.
/// </summary>
[Collection("Integration Tests")]
public class ShipBobParcelCancellationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShipBobParcelCancellationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task OneOfTwoParcelsCancelledBeforeItLeft_OrderAndReservationStay()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Processing",
            Parcel(1, "Processing", [("SKU-A", 3)]),
            Parcel(2, "Cancelled", [("SKU-B", 2)]));

        (await scenario.SendEventAsync("order.shipment.cancelled", 2)).ShouldBe(200);

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Processing);
        order.Invoice!.IsCancelled.ShouldBeFalse();
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("parcel 2 was cancelled");
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 7));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShippedParcelCancelled_OnlyItsGoodsAreReservedAgain(bool sentTwice)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled",
            Parcel(1, "Completed", [("SKU-A", 3)], trackingNumber: "T1"),
            Parcel(2, "Completed", [("SKU-B", 2)], trackingNumber: "T2"));
        (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(200);
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));

        SetOrder(scenario, "PartiallyFulfilled",
            Parcel(1, "Completed", [("SKU-A", 3)], trackingNumber: "T1"),
            Parcel(2, "Cancelled", [("SKU-B", 2)], trackingNumber: "T2"));
        for (var i = 0; i < (sentTwice ? 2 : 1); i++)
        {
            (await scenario.SendEventAsync("order.shipment.cancelled", 2)).ShouldBe(200);
        }

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.PartiallyShipped);
        order.Shipments!.Single(s => s.ProviderShipmentId == "1").Status.ShouldBe(ShipmentStatus.Shipped);
        order.Shipments!.Single(s => s.ProviderShipmentId == "2").Status.ShouldBe(ShipmentStatus.Cancelled);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));
    }

    [Fact]
    public async Task CancelledParcelIsReplaced_NewParcelTakesTheGoodsOnce()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Fulfilled",
            Parcel(1, "Completed", [("SKU-A", 3)]),
            Parcel(2, "Completed", [("SKU-B", 2)]));
        await scenario.SendEventAsync("order.shipped", 1);

        SetOrder(scenario, "Fulfilled",
            Parcel(1, "Completed", [("SKU-A", 3)]),
            Parcel(2, "Cancelled", [("SKU-B", 2)]),
            Parcel(3, "Completed", [("SKU-B", 2)]));
        (await scenario.SendEventAsync("order.shipped", 3)).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    [Fact]
    public async Task EveryParcelCancelled_OrderIsCancelledAndItsReservationReleased()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "Cancelled",
            Parcel(1, "Cancelled", [("SKU-A", 3)]),
            Parcel(2, "Cancelled", [("SKU-B", 2)]));

        (await scenario.SendEventAsync("order.shipment.cancelled", 2)).ShouldBe(200);
        (await scenario.SendEventAsync("order.shipment.cancelled", 1)).ShouldBe(200);

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Cancelled);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 4));
    }

    [Fact]
    public async Task PollingSeesACancelledParcel_OrderIsNotCancelled()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetOrder(scenario, "PartiallyFulfilled",
            Parcel(1, "Completed", [("SKU-A", 3)]),
            Parcel(2, "Cancelled", [("SKU-B", 2)]));
        await scenario.SendEventAsync("order.shipped", 1);

        await scenario.PollAsync();

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.PartiallyShipped);
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));
    }

    [Fact]
    public async Task SimulatedParcelCancellation_LeavesTheOrderAlone()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        using var provider = await scenario.Api.CreateProviderAsync(ShipBobOrderScenario.Secret);
        var (payload, headers) = await provider.GenerateTestWebhookPayloadAsync(new()
        {
            EventType = "order.shipment.cancelled",
            ProviderReference = ShipBobOrderScenario.Reference,
            ProviderShipmentId = "2"
        });

        var result = await provider.ProcessWebhookAsync(ShipBobRequests.Create(payload, headers));

        result.Success.ShouldBeTrue();
        result.StatusUpdates.ShouldBeEmpty();
        result.ShipmentUpdates.ShouldHaveSingleItem().IsCancelled.ShouldBeTrue();
        scenario.Api.Calls.ShouldBeEmpty();
    }

    private static void SetOrder(ShipBobOrderScenario scenario, string status, params object[] parcels) =>
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, status, ShipBobOrderScenario.Ordered, parcels);
}
