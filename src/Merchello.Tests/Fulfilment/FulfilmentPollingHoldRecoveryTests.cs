using Merchello.Core.Accounting.Models;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// An order that the provider put on hold must still be polled: a store without webhooks has no other way to hear that
/// the hold is over.
/// </summary>
[Collection("Integration Tests")]
public class FulfilmentPollingHoldRecoveryTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public FulfilmentPollingHoldRecoveryTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task ProviderEndsItsHold_PollingMovesTheOrderOn()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetParcel(scenario, "Exception", 304, "OutOfStock");
        await scenario.PollAsync();
        var held = await scenario.GetOrderAsync();
        held.Status.ShouldBe(OrderStatus.OnHold);
        held.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("OutOfStock");

        SetParcel(scenario, "Processing", 100, "Picked");
        await scenario.PollAsync();

        var recovered = await scenario.GetOrderAsync();
        recovered.Status.ShouldBe(OrderStatus.Processing);
        recovered.FulfilmentErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task HoldEndsWithTheParcelLeaving_PollingShipsTheOrder()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        SetParcel(scenario, "OnHold", 402, "InvalidAddress");
        await scenario.PollAsync();
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);

        SetParcel(scenario, "Completed", 201, "InTransit");
        await scenario.PollAsync();

        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4));
    }

    [Fact]
    public async Task StaffHeldTheOrder_PollingKeepsTheirHold()
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        (await _fixture.GetService<Core.Accounting.Services.Interfaces.IInvoiceService>().UpdateOrderStatusAsync(
            new Core.Accounting.Services.Parameters.UpdateOrderStatusParameters
            {
                OrderId = scenario.OrderId,
                NewStatus = OrderStatus.OnHold
            })).ResultObject.ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        SetParcel(scenario, "Processing", 100, "Picked");
        await scenario.PollAsync();

        scenario.Api.Calls.Count.ShouldBe(1);
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.OnHold);
    }

    private static void SetParcel(ShipBobOrderScenario scenario, string status, int detail, string detailName) =>
        scenario.Api.SetOrder(ShipBobOrderScenario.ShipBobOrderId, scenario.OrderId, status, ShipBobOrderScenario.Ordered,
            Parcel(1, status, ShipBobOrderScenario.Ordered, detail, detailName));
}
