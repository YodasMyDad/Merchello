using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Shipping.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Fulfilment;

/// <summary>
/// The provider sent some parts of a bundle (2 x COMP and 1 x PART), and staff act on the rest. Other customers have
/// reserved four of each part, and must keep them.
/// </summary>
[Collection("Integration Tests")]
public class HalfSentBundleStockTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public HalfSentBundleStockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task StaffSendAWholeBundle_UsesNothingThatOthersReserved_AndDeletingTheParcelGivesItBack()
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);
        await scenario.ReportShipmentAsync("1", ("COMP", 1));
        (await scenario.GetStockAsync("COMP")).ShouldBe((9, 5));
        (await scenario.GetStockAsync("PART")).ShouldBe((10, 5));

        var shipments = _fixture.GetService<IShipmentService>();
        var lineId = await _fixture.DbContext.LineItems.Where(li => li.OrderId == scenario.OrderId).Select(li => li.Id).SingleAsync();
        var created = await shipments.CreateShipmentAsync(new CreateShipmentParameters
        {
            OrderId = scenario.OrderId,
            LineItems = new Dictionary<Guid, int> { [lineId] = 1 }
        });
        _fixture.DbContext.ChangeTracker.Clear();

        created.Success.ShouldBeTrue();
        (await scenario.GetStockAsync("COMP")).ShouldBe((7, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((9, 4));

        (await shipments.DeleteShipmentAsync(created.ResultObject!.Id)).ShouldBeTrue();
        _fixture.DbContext.ChangeTracker.Clear();

        (await scenario.GetStockAsync("COMP")).ShouldBe((9, 5));
        (await scenario.GetStockAsync("PART")).ShouldBe((10, 5));
    }

    [Fact]
    public async Task BundleEditedAfterwards_CancellingTheOrder_FreesWhatItReserved()
    {
        var scenario = await ShipBobOrderScenario.CreateBundleAsync(_fixture);
        await scenario.ReportShipmentAsync("1", ("PART", 1));
        await scenario.EditCatalogueAsync("quantity");
        await _fixture.GetService<IShipmentService>().DeleteShipmentAsync((await scenario.GetOrderAsync()).Shipments!.Single().Id);
        _fixture.DbContext.ChangeTracker.Clear();

        await _fixture.GetService<IInvoiceService>().CancelOrderAsync(scenario.OrderId, "test");
        _fixture.DbContext.ChangeTracker.Clear();

        (await scenario.GetStockAsync("COMP")).ShouldBe((10, 4));
        (await scenario.GetStockAsync("PART")).ShouldBe((10, 4));
    }
}
