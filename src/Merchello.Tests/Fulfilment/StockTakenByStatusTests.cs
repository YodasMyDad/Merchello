using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.Email.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// The provider says "shipped" without naming parcels, which takes the goods from stock. What staff do with the order after
/// that must neither take nor give back the same goods a second time. The order has 3 x SKU-A and 2 x SKU-B, 10 of each are
/// in stock and other orders have 4 of each reserved.
/// </summary>
[Collection("Integration Tests")]
public class StockTakenByStatusTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public StockTakenByStatusTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StaffCancelAParcel_ItsReplacementTakesTheGoodsOnce(bool isPolledFirst)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        var first = Parcel(1, "Completed", [("SKU-A", 3)]);
        scenario.Api.SetOrder(777, scenario.OrderId, "Fulfilled", ShipBobOrderScenario.Ordered, first, Parcel(2, "Completed", [("SKU-B", 2)]));
        if (isPolledFirst)
        {
            await scenario.PollAsync();
        }

        await scenario.SendEventAsync("order.shipped", 1);
        await CancelParcelAsync("2");
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));

        scenario.Api.SetOrder(777, scenario.OrderId, "Fulfilled", ShipBobOrderScenario.Ordered, first,
            Parcel(2, "Cancelled", [("SKU-B", 2)]), Parcel(3, "Completed", [("SKU-B", 2)]));
        await scenario.SendEventAsync("order.shipped", 3);

        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    [Fact]
    public async Task StaffMakeTheParcel_NothingLeavesTwice_AndCancellingItGivesTheGoodsBack()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.ReportStatusAsync(OrderStatus.Shipped);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        await SetStatusAsync(scenario, OrderStatus.OnHold);
        await SetStatusAsync(scenario, OrderStatus.Processing);

        var parcel = await CreateParcelAsync(scenario);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));

        await CancelParcelAsync(parcel);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 7));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6));

        await CreateParcelAsync(scenario);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    [Fact]
    public async Task StaffCancelTheOrder_ReservationsOfOthersStay()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.ReportStatusAsync(OrderStatus.Shipped);
        await SetStatusAsync(scenario, OrderStatus.OnHold);

        (await _fixture.GetService<IInvoiceService>().CancelOrderAsync(scenario.OrderId, "Lost")).ResultObject.ShouldBeTrue();

        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4));
    }

    /// <summary>
    /// Nobody gets a "your parcel is on its way" email about a parcel that arrived before the shop was upgraded.
    /// </summary>
    [Theory]
    [InlineData(OrderStatus.Processing, true)]
    [InlineData(OrderStatus.Processing, false)]
    [InlineData(OrderStatus.Shipped, true)]
    public async Task OrderSentByAnEarlierVersion_HeldAndReleasedByStaff_ItsParcelsStaySilent(OrderStatus next, bool isPolled)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await scenario.SendByEarlierVersionAsync(OrderStatus.Shipped);
        await SetStatusAsync(scenario, OrderStatus.OnHold);
        await SetStatusAsync(scenario, next);
        _fixture.DbContext.EmailConfigurations.Add(new EmailConfiguration
        {
            Id = Guid.NewGuid(),
            Name = "Shipped",
            Topic = Constants.EmailTopics.ShipmentShipped,
            Enabled = true,
            TemplatePath = "TestTemplate.cshtml",
            ToExpression = "buyer@example.com",
            SubjectExpression = "Subject"
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        scenario.Api.SetOrder(777, scenario.OrderId, "Fulfilled", ShipBobOrderScenario.Ordered,
            Parcel(1, "Completed", [("SKU-A", 3)]), Parcel(2, "Completed", [("SKU-B", 2)]));
        if (isPolled)
        {
            await scenario.PollAsync();
        }

        (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(200);

        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
        (await _fixture.DbContext.OutboundDeliveries.CountAsync(d =>
            d.DeliveryType == OutboundDeliveryType.Email && d.Topic == Constants.EmailTopics.ShipmentShipped)).ShouldBe(0);
    }

    private async Task SetStatusAsync(ShipBobOrderScenario scenario, OrderStatus status)
    {
        var result = await _fixture.GetService<IInvoiceService>().UpdateOrderStatusAsync(
            new UpdateOrderStatusParameters { OrderId = scenario.OrderId, NewStatus = status });
        result.ResultObject.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private async Task<Guid> CreateParcelAsync(ShipBobOrderScenario scenario)
    {
        var lines = await _fixture.DbContext.LineItems.AsNoTracking()
            .Where(li => li.OrderId == scenario.OrderId)
            .ToDictionaryAsync(li => li.Id, li => li.Quantity);
        var result = await Shipments.CreateShipmentAsync(new CreateShipmentParameters { OrderId = scenario.OrderId, LineItems = lines });
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
        _fixture.DbContext.ChangeTracker.Clear();
        return result.ResultObject!.Id;
    }

    private async Task CancelParcelAsync(string providerShipmentId) =>
        await CancelParcelAsync(await _fixture.DbContext.Shipments
            .Where(s => s.ProviderShipmentId == providerShipmentId)
            .Select(s => s.Id)
            .SingleAsync());

    private async Task CancelParcelAsync(Guid parcelId)
    {
        (await Shipments.UpdateShipmentStatusAsync(new UpdateShipmentStatusParameters
        {
            ShipmentId = parcelId,
            NewStatus = ShipmentStatus.Cancelled
        })).Success.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private IShipmentService Shipments => _fixture.GetService<IShipmentService>();
}
