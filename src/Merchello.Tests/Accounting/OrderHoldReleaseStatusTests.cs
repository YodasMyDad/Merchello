using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Shipping.Models;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// The status an order returns to when its hold ends follows from what really happened to it.
/// </summary>
public class OrderHoldReleaseStatusTests
{
    [Theory]
    [InlineData(OrderStatus.Pending, OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.ReadyToFulfill, OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.AwaitingStock, OrderStatus.AwaitingStock)]
    [InlineData(OrderStatus.Processing, OrderStatus.Processing)]
    [InlineData(OrderStatus.FulfilmentFailed, OrderStatus.ReadyToFulfill)]
    [InlineData(OrderStatus.PartiallyShipped, OrderStatus.PartiallyShipped)]
    [InlineData(OrderStatus.Shipped, OrderStatus.Shipped)]
    public void NothingHappenedDuringTheHold_FollowsTheEarlierStatus(OrderStatus before, OrderStatus expected) =>
        Release(before).ShouldBe(expected);

    [Theory]
    [InlineData(2, ShipmentStatus.Shipped, OrderStatus.Shipped)]
    [InlineData(2, ShipmentStatus.Delivered, OrderStatus.Completed)]
    [InlineData(2, ShipmentStatus.PickedUp, OrderStatus.Completed)]
    [InlineData(1, ShipmentStatus.Shipped, OrderStatus.PartiallyShipped)]
    [InlineData(1, ShipmentStatus.Delivered, OrderStatus.PartiallyShipped)]
    [InlineData(2, ShipmentStatus.Preparing, OrderStatus.Processing)]
    [InlineData(2, ShipmentStatus.ReadyForPickup, OrderStatus.Processing)]
    [InlineData(2, ShipmentStatus.Cancelled, OrderStatus.ReadyToFulfill)]
    public void ShipmentsDecide(int quantity, ShipmentStatus shipment, OrderStatus expected) =>
        Release(OrderStatus.ReadyToFulfill, order => order.Shipments =
            [new Shipment { Status = shipment, LineItems = [Line(quantity)] }]).ShouldBe(expected);

    [Fact]
    public void ShipmentCancelledDuringTheHold_OrderIsNoLongerShipped() =>
        Release(OrderStatus.Shipped, order =>
        {
            order.ShippedDate = DateTime.UtcNow;
            order.Shipments = [new Shipment { Status = ShipmentStatus.Cancelled, LineItems = [Line(2)] }];
        }).ShouldBe(OrderStatus.ReadyToFulfill);

    [Fact]
    public void ProviderReportedShippedWithoutAShipment_IsShipped() =>
        Release(OrderStatus.Processing, order =>
        {
            order.FulfilmentProviderReference = "3PL-1";
            order.ShippedDate = DateTime.UtcNow;
        }).ShouldBe(OrderStatus.Shipped);

    /// <summary>ReadyToFulfill would send the order to the provider a second time.</summary>
    [Fact]
    public void ProviderAlreadyHasTheOrder_IsProcessing() =>
        Release(OrderStatus.ReadyToFulfill, order => order.FulfilmentProviderReference = "3PL-1").ShouldBe(OrderStatus.Processing);

    [Theory]
    [InlineData(null, OrderStatus.Processing)] // the submission may still be running
    [InlineData("Bad address", OrderStatus.ReadyToFulfill)]
    public void HeldDuringASubmission_IsOnlySentAgainWhenItFailed(string? error, OrderStatus expected) =>
        Release(OrderStatus.Processing, order =>
        {
            order.FulfilmentProviderConfigurationId = Guid.NewGuid();
            order.FulfilmentErrorMessage = error;
        }).ShouldBe(expected);

    [Theory]
    [InlineData(false, OrderStatus.ReadyToFulfill)]
    [InlineData(true, OrderStatus.AwaitingStock)]
    public void HoldFromBeforeTheUpgrade_WaitsForStockWhenALineWasBackordered(bool isBackordered, OrderStatus expected)
    {
        var order = CreateOrder(OrderStatus.OnHold);
        if (isBackordered)
        {
            order.LineItems!.First().ExtendedData[Constants.ExtendedDataKeys.IsBackorder] = true;
        }

        OrderHoldState.GetReleaseStatus(order).ShouldBe(expected);
    }

    [Fact]
    public void HoldReportedAgainByItsOwner_IsStillTheSameHold()
    {
        var order = CreateOrder(OrderStatus.Processing);
        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.FulfilmentProvider);
        var version = OrderHoldState.GetVersion(order);

        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.FulfilmentProvider);
        OrderHoldState.GetVersion(order).ShouldBe(version);

        OrderHoldState.SetStatus(order, OrderStatus.OnHold, details: new OrderHoldDetails("Fraud", "Sam"));
        OrderHoldState.GetVersion(order).ShouldNotBe(version);
        OrderHoldState.GetReleaseStatus(order).ShouldBe(OrderStatus.Processing);
    }

    private static OrderStatus Release(OrderStatus before, Action<Order>? duringTheHold = null)
    {
        var order = CreateOrder(before);
        OrderHoldState.SetStatus(order, OrderStatus.OnHold);
        duringTheHold?.Invoke(order);
        return OrderHoldState.GetReleaseStatus(order);
    }

    private static Order CreateOrder(OrderStatus status) => new() { Status = status, LineItems = [Line(2)] };

    private static LineItem Line(int quantity) => new() { LineItemType = LineItemType.Product, Quantity = quantity };
}
