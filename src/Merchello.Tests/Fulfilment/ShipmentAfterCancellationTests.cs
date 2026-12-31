using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// A parcel can leave the warehouse after the store cancelled the order. The parcel is recorded and staff are told, but
/// the order stays cancelled and the goods reserved for other customers are left alone.
/// </summary>
[Collection("Integration Tests")]
public class ShipmentAfterCancellationTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShipmentAfterCancellationTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ParcelReportedAfterCancellation_IsRecordedAndTheOrderStaysCancelled(bool wholeInvoice)
    {
        var scenario = await CreateCancelledAsync(wholeInvoice);

        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);
        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);
        await scenario.ReportStatusAsync(OrderStatus.Shipped);

        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Cancelled);
        var shipment = order.Shipments.ShouldHaveSingleItem();
        shipment.Status.ShouldBe(ShipmentStatus.Shipped);
        shipment.TrackingNumber.ShouldBe("TRACK-S1");
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("after this order was cancelled");
        var note = order.Invoice!.Notes.Where(n => n.Description?.Contains("after this order was cancelled") == true).ShouldHaveSingleItem();
        note.VisibleToCustomer.ShouldBeFalse();
        note.Description.ShouldNotBeNull().ShouldContain("TRACK-S1");
        await AssertStockUntouchedAsync(scenario);
    }

    [Fact]
    public async Task RecordedParcelIsDeletedOrCancelledLater_NoStockComesBack()
    {
        var scenario = await CreateCancelledAsync(wholeInvoice: true);
        await scenario.ReportShipmentAsync("S1", ShipBobOrderScenario.Ordered);
        var shipmentId = (await scenario.GetOrderAsync()).Shipments!.Single().Id;

        (await _fixture.GetService<IShipmentService>().UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = shipmentId,
            NewStatus = ShipmentStatus.Cancelled
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Cancelled);
        await AssertStockUntouchedAsync(scenario);
    }

    private async Task<ShipBobOrderScenario> CreateCancelledAsync(bool wholeInvoice)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        var invoices = _fixture.GetService<IInvoiceService>();
        if (wholeInvoice)
        {
            (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = scenario.InvoiceId, Reason = "Changed their mind" }))
                .Success.ShouldBeTrue();
        }
        else
        {
            (await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
            {
                OrderId = scenario.OrderId,
                NewStatus = OrderStatus.Cancelled
            })).Success.ShouldBeTrue();
        }

        _fixture.DbContext.ChangeTracker.Clear();
        await AssertStockUntouchedAsync(scenario);
        return scenario;
    }

    private static async Task AssertStockUntouchedAsync(ShipBobOrderScenario scenario)
    {
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 4));
    }
}
