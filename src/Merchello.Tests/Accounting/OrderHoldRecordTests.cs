using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Accounting;

/// <summary>
/// The record of who placed a hold lives next to data other features keep on the order. It must go away with the hold
/// and must never damage that data.
/// </summary>
[Collection("Integration Tests")]
public class OrderHoldRecordTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public OrderHoldRecordTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("""{"poNumber":"42"}""")]
    [InlineData("""{"limits":{"max":[1,2.50]},"approved":true,"note":" kept "}""")]
    public void HoldPlacedAndEnded_OtherDataIsUnchanged(string? stored)
    {
        var order = new Order { ProtectedExtendedDataJson = stored };

        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.PostPurchase);
        order.ProtectedExtendedDataJson!.ShouldContain("\"HoldPlacedBy\":\"PostPurchase\"");
        OrderHoldState.IsTemporaryHold(order).ShouldBeTrue();
        OrderHoldState.SetStatus(order, OrderStatus.Processing);

        order.ProtectedExtendedDataJson.ShouldBe(stored);
    }

    [Theory]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    [InlineData("""{"a":1,"a":2}""")]
    public void HoldPlacedAndEnded_DataHasNoRoomForARecord_IsUntouchedAndTheHoldIsStaffs(string stored)
    {
        var order = new Order { ProtectedExtendedDataJson = stored };

        OrderHoldState.SetStatus(order, OrderStatus.OnHold, OrderHoldOwner.PostPurchase);
        order.ProtectedExtendedDataJson.ShouldBe(stored);
        OrderHoldState.IsTemporaryHold(order).ShouldBeFalse();
        OrderHoldState.SetStatus(order, OrderStatus.Processing);

        order.ProtectedExtendedDataJson.ShouldBe(stored);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelled_WhileOnHold_ClearsTheRecord(bool wholeInvoice)
    {
        var builder = _fixture.CreateDataBuilder();
        var invoice = builder.CreateInvoice(total: 20m);
        var order = builder.CreateOrder(invoice, builder.CreateWarehouse("Warehouse", "GB"), status: OrderStatus.Processing);
        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        var invoices = _fixture.GetService<IInvoiceService>();
        (await invoices.UpdateOrderStatusAsync(new UpdateOrderStatusParameters
        {
            OrderId = order.Id,
            NewStatus = OrderStatus.OnHold,
            RequestedBy = OrderHoldOwner.FulfilmentProvider
        })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        if (wholeInvoice)
            (await invoices.CancelInvoiceAsync(new CancelInvoiceParameters { InvoiceId = invoice.Id, Reason = "Changed mind" })).Success.ShouldBeTrue();
        else
            (await invoices.CancelOrderAsync(order.Id, "Changed mind")).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        var cancelled = await _fixture.DbContext.Orders.AsNoTracking().SingleAsync();
        cancelled.Status.ShouldBe(OrderStatus.Cancelled);
        cancelled.ProtectedExtendedDataJson.ShouldBeNull();
    }
}
