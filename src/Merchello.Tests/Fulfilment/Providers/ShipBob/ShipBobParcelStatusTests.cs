using Merchello.Core.Accounting.Models;
using Merchello.Core.Fulfilment.Providers.ShipBob;
using Merchello.Core.Fulfilment.Providers.ShipBob.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment.Providers.ShipBob;

/// <summary>
/// The status of an order follows from all of its parcels, as in the "Order status" table of
/// https://developer.shipbob.com/2026-01/status-reference.
/// </summary>
public class ShipBobParcelStatusTests
{
    [Theory]
    [InlineData("Processing", OrderStatus.Processing)]
    [InlineData("Processing,Processing", OrderStatus.Processing)]
    [InlineData("Completed", OrderStatus.Shipped)]
    [InlineData("Completed,Completed", OrderStatus.Shipped)]
    [InlineData("Completed,Processing", OrderStatus.PartiallyShipped)]
    [InlineData("Completed,Exception", OrderStatus.PartiallyShipped)]
    [InlineData("Completed,OnHold", OrderStatus.PartiallyShipped)]
    [InlineData("Completed,Cancelled", OrderStatus.PartiallyShipped)]
    [InlineData("Cancelled", OrderStatus.Cancelled)]
    [InlineData("Cancelled,Cancelled", OrderStatus.Cancelled)]
    [InlineData("Cancelled,Processing", OrderStatus.Processing)]
    [InlineData("Exception", OrderStatus.OnHold)]
    [InlineData("OnHold,Cancelled", OrderStatus.OnHold)]
    // ShipBob calls this order Processing. Merchello shows the hold, so that staff see that a parcel needs attention.
    [InlineData("Processing,Exception", OrderStatus.OnHold)]
    public void OrderStatus_FollowsFromEveryParcel(string parcels, OrderStatus expected)
    {
        var order = new ShipBobOrderResponse
        {
            Status = "PartiallyFulfilled",
            Products = [.. parcels.Split(',').Select((_, i) => new ShipBobOrderProductResponse { Sku = $"P{i}", Quantity = 1 })],
            Shipments = [.. parcels.Split(',').Select((status, i) => new ShipBobShipment
            {
                Id = i + 1,
                Status = status,
                Products = [CreateProduct($"P{i}", 1)]
            })]
        };

        ShipBobOrderMapper.MapStatus(order, "1").MappedStatus.ShouldBe(expected);
    }

    [Fact]
    public void EveryParcelDelivered_OrderIsCompletedEvenWhenAnotherParcelWasReplaced()
    {
        var order = new ShipBobOrderResponse
        {
            Status = "Fulfilled",
            Products = [new ShipBobOrderProductResponse { Sku = "A", Quantity = 2 }],
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Cancelled", Products = [CreateProduct("A", 2)] },
                CreateDelivered(2, 1),
                CreateDelivered(3, 1)
            ]
        };

        ShipBobOrderMapper.MapStatus(order, "1").MappedStatus.ShouldBe(OrderStatus.Completed);
        ShipBobOrderMapper.MapShipments(order, "1").Select(s => (s.ProviderShipmentId, s.IsCancelled))
            .ShouldBe([("1", true), ("2", false), ("3", false)]);
    }

    /// <summary>
    /// A two-pack is one product but two units of the inventory item in it.
    /// </summary>
    [Fact]
    public void PackOfTwo_InTwoParcels_IsCountedInProductsNotInventoryUnits()
    {
        var order = new ShipBobOrderResponse
        {
            Status = "PartiallyFulfilled",
            Products = [new ShipBobOrderProductResponse { Sku = "TWO-PACK", Quantity = 3 }],
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Completed", Products = [CreateProduct("TWO-PACK", 4)] },
                new ShipBobShipment { Id = 2, Status = "Processing", Products = [CreateProduct("TWO-PACK", 2)] }
            ]
        };

        var item = ShipBobOrderMapper.MapShipments(order, "1").ShouldHaveSingleItem().Items.ShouldNotBeNull().ShouldHaveSingleItem();
        (item.Sku, item.QuantityShipped).ShouldBe(("TWO-PACK", 2));
    }

    [Fact]
    public void OneOfSeveralParcelsWithoutItems_IsNotTakenForTheWholeOrder()
    {
        var order = new ShipBobOrderResponse
        {
            Status = "PartiallyFulfilled",
            Shipments =
            [
                new ShipBobShipment { Id = 1, Status = "Completed" },
                new ShipBobShipment { Id = 2, Status = "Processing" }
            ]
        };

        ShipBobOrderMapper.MapShipments(order, "1").ShouldBeEmpty();
        ShipBobOrderMapper.MapStatus(order, "1").MappedStatus.ShouldBe(OrderStatus.PartiallyShipped);
    }

    [Theory]
    [InlineData("Cancelled", 201, OrderStatus.Cancelled)]
    [InlineData("Completed", 204, OrderStatus.Shipped)]
    [InlineData("Completed", 100, OrderStatus.Shipped)]
    [InlineData("Processing", 102, OrderStatus.Shipped)]
    public void StatusDetail_NeverTakesBackACancellationOrADeparture(string status, int detail, OrderStatus expected) =>
        ShipBobStatusMapper.MapShipmentStatus(status, detail).ShouldBe(expected);

    [Fact]
    public void DeliveryProblem_IsShownToStaffWithoutHoldingTheOrder()
    {
        var order = new ShipBobOrderResponse
        {
            Status = "Fulfilled",
            Shipments = [new ShipBobShipment { Id = 9, Status = "Completed", StatusDetails = [new ShipBobStatusDetail { Id = 204, Name = "DeliveryException" }] }]
        };

        var status = ShipBobOrderMapper.MapStatus(order, "1");

        status.MappedStatus.ShouldBe(OrderStatus.Shipped);
        status.ErrorMessage.ShouldBe("ShipBob parcel 9 has a delivery problem.");
    }

    private static ShipBobShipment CreateDelivered(int id, int quantity) => new()
    {
        Id = id,
        Status = "Completed",
        StatusDetails = [new ShipBobStatusDetail { Id = 203, Name = "Delivered" }],
        Products = [CreateProduct("A", quantity)]
    };

    private static ShipBobShipmentProduct CreateProduct(string sku, int inventoryUnits) => new()
    {
        Sku = sku,
        InventoryItems = [new ShipBobInventoryItem { Id = 70, Quantity = inventoryUnits }]
    };
}
