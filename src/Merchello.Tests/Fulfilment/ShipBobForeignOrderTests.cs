using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;
using static Merchello.Tests.Fulfilment.Providers.ShipBob.FakeShipBobApi;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// One ShipBob account can serve several stores and sites, and ShipBob sends each of them every event. An event about an
/// order that is certainly not ours is accepted, because ShipBob switches off a webhook that keeps failing. An event about
/// an order of ours that is not saved in full yet is refused, so that ShipBob sends it again.
/// </summary>
[Collection("Integration Tests")]
public class ShipBobForeignOrderTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public ShipBobForeignOrderTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task OrderOfAnotherSite_IsAccepted()
    {
        var scenario = await CreateAsync(reference: "888");
        SetOrder(scenario, Guid.NewGuid());

        (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(200);

        await AssertUntouchedAsync(scenario);
    }

    /// <summary>
    /// Control: this was already so. It shows that accepting foreign orders does not lose an event of ours.
    /// </summary>
    [Fact]
    public async Task OurOrderWithoutItsReferenceYet_IsSentAgainAndThenRecorded()
    {
        var scenario = await CreateAsync(reference: null);
        SetOrder(scenario, scenario.OrderId);

        (await scenario.SendEventAsync("order.shipped", 1, messageId: "msg_early")).ShouldBe(500);
        await AssertUntouchedAsync(scenario);

        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s =>
            s.SetProperty(o => o.FulfilmentProviderReference, ShipBobOrderScenario.Reference));
        (await scenario.SendEventAsync("order.shipped", 1, messageId: "msg_early")).ShouldBe(200);
        (await scenario.GetOrderAsync()).Status.ShouldBe(OrderStatus.Shipped);
    }

    [Theory]
    [InlineData(true, 200)]
    [InlineData(false, 500)]
    public async Task OrderOfAnotherStoreOnThisSite_IsAcceptedOnceThatStoreCanPollIt(bool hasReference, int expected)
    {
        var scenario = await CreateAsync(hasReference ? ShipBobOrderScenario.Reference : null);
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.StoreId, Guid.NewGuid()));
        SetOrder(scenario, scenario.OrderId);

        using (_fixture.GetService<IStoreContext>().BeginScope(Guid.NewGuid(), "other", isDefaultStore: false, isMultiStoreActive: true))
        {
            (await scenario.SendEventAsync("order.shipped", 1)).ShouldBe(expected);
        }

        await AssertUntouchedAsync(scenario);
    }

    private async Task<ShipBobOrderScenario> CreateAsync(string? reference)
    {
        var scenario = await ShipBobOrderScenario.CreateAsync(_fixture);
        await _fixture.DbContext.Orders.ExecuteUpdateAsync(s => s.SetProperty(o => o.FulfilmentProviderReference, reference));
        return scenario;
    }

    private static async Task AssertUntouchedAsync(ShipBobOrderScenario scenario)
    {
        var order = await scenario.GetOrderAsync();
        order.Status.ShouldBe(OrderStatus.Processing);
        order.Shipments!.ShouldBeEmpty();
        (await scenario.GetStockAsync("SKU-A")).ShouldBe((10, 7));
    }

    private static void SetOrder(ShipBobOrderScenario scenario, Guid referenceId) => scenario.Api.SetOrder(
        ShipBobOrderScenario.ShipBobOrderId, referenceId, "Fulfilled", ShipBobOrderScenario.Ordered,
        Parcel(1, "Completed", ShipBobOrderScenario.Ordered));
}
