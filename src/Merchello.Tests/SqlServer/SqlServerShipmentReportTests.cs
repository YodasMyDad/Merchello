using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Email.Models;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Tests.Fulfilment;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Xunit;

namespace Merchello.Tests.SqlServer;

/// <summary>
/// A provider's webhooks and the polling job report the same parcel at the same moment. SQLite lets one of them write
/// at a time, so only SQL Server can show goods that leave or return twice.
/// </summary>
[Collection(SqlServerTestCollection.Name)]
[Trait("Category", SqlServerTestCollection.Category)]
public class SqlServerShipmentReportTests(SqlServerFixture fixture)
{
    [SqlServerFact]
    public async Task StatusAndShipmentReportedTogether_BundleComponentsLeaveOnce()
    {
        for (var round = 0; round < 10; round++)
        {
            var services = fixture.ResetServices();
            var scenario = await ShipBobOrderScenario.CreateBundleAsync(services);
            var status = new FulfilmentStatusUpdate
            {
                ProviderReference = ShipBobOrderScenario.Reference,
                ProviderStatus = "Completed",
                MappedStatus = OrderStatus.Shipped,
                StatusDate = DateTime.UtcNow,
                ProviderConfigurationId = scenario.ConfigurationId,
                ProviderKey = "shipbob"
            };
            var shipment = scenario.CreateShipmentUpdate("S1", ("COMP", 2), ("PART", 1));

            await Task.WhenAll(
                Report(services, s => s.ProcessStatusUpdateAsync(status)),
                Report(services, s => s.ProcessShipmentUpdateAsync(shipment)),
                Report(services, s => s.ProcessShipmentUpdateAsync(shipment)),
                Report(services, s => s.ProcessStatusUpdateAsync(status)));

            (await scenario.GetStockAsync("COMP")).ShouldBe((8, 4), $"round {round}");
            (await scenario.GetStockAsync("PART")).ShouldBe((9, 4), $"round {round}");
            (await scenario.GetOrderAsync()).Shipments!.Count.ShouldBe(1);
        }
    }

    [SqlServerFact]
    public async Task ParcelCancellationReportedTwiceTogether_GoodsComeBackOnce()
    {
        for (var round = 0; round < 10; round++)
        {
            var services = fixture.ResetServices();
            var scenario = await ShipBobOrderScenario.CreateAsync(services);
            await scenario.ReportShipmentAsync("1", ("SKU-A", 3));
            await scenario.ReportShipmentAsync("2", ("SKU-B", 2));
            var cancelled = scenario.CreateShipmentUpdate("2") with { IsCancelled = true };

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Report(services, s => s.ProcessShipmentUpdateAsync(cancelled))));

            (await scenario.GetStockAsync("SKU-B")).ShouldBe((10, 6), $"round {round}");
            (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4), $"round {round}");
            var order = await scenario.GetOrderAsync();
            order.Status.ShouldBe(OrderStatus.PartiallyShipped);
            order.Shipments!.Count(s => s.Status == ShipmentStatus.Cancelled).ShouldBe(1);
        }
    }

    [SqlServerFact]
    public async Task ParcelReplacedWhileTwoServersReportIt_GoodsLeaveOnce()
    {
        for (var round = 0; round < 10; round++)
        {
            var services = fixture.ResetServices();
            var scenario = await ShipBobOrderScenario.CreateAsync(services);
            await scenario.ReportShipmentAsync("1", ("SKU-A", 3));
            await scenario.ReportShipmentAsync("2", ("SKU-B", 2));
            var cancelled = scenario.CreateShipmentUpdate("2") with { IsCancelled = true };
            var replacement = scenario.CreateShipmentUpdate("3", ("SKU-B", 2));
            var status = new FulfilmentStatusUpdate
            {
                ProviderReference = ShipBobOrderScenario.Reference,
                ProviderStatus = "Fulfilled",
                MappedStatus = OrderStatus.Shipped,
                StatusDate = DateTime.UtcNow,
                ProviderConfigurationId = scenario.ConfigurationId,
                ProviderKey = "shipbob"
            };

            // One server hears of both parcels at once, the others of one after the other; polling runs as well.
            await Task.WhenAll(
                Report(services, s => s.ProcessShipmentUpdateAsync(replacement with { OtherShipments = [cancelled] })),
                Report(services, async s =>
                {
                    await s.ProcessShipmentUpdateAsync(cancelled);
                    return await s.ProcessShipmentUpdateAsync(replacement);
                }),
                Report(services, async s =>
                {
                    await s.ProcessShipmentUpdateAsync(replacement);
                    return await s.ProcessShipmentUpdateAsync(cancelled);
                }),
                Report(services, s => s.ProcessStatusUpdateAsync(status)));

            (await scenario.GetStockAsync("SKU-A")).ShouldBe((7, 4), $"round {round}");
            (await scenario.GetStockAsync("SKU-B")).ShouldBe((8, 4), $"round {round}");
            var order = await scenario.GetOrderAsync();
            order.Status.ShouldBe(OrderStatus.Shipped, $"round {round}");
            order.Shipments!.Count.ShouldBe(3, $"round {round}");
        }
    }

    [SqlServerTheory]
    [InlineData(false, 1)]
    [InlineData(true, 0)]
    public async Task ParcelsReportedByTwoServersWhilePolling_EachParcelIsEmailedOnce(bool sentByEarlierVersion, int expected)
    {
        for (var round = 0; round < 5; round++)
        {
            var services = fixture.ResetServices();
            var scenario = await ShipBobOrderScenario.CreateAsync(services);
            if (sentByEarlierVersion)
            {
                await scenario.SendByEarlierVersionAsync(OrderStatus.Shipped);
            }

            services.DbContext.EmailConfigurations.Add(new EmailConfiguration
            {
                Id = Guid.NewGuid(),
                Name = "Shipment",
                Topic = Constants.EmailTopics.ShipmentCreated,
                Enabled = true,
                TemplatePath = "TestTemplate.cshtml",
                ToExpression = "buyer@example.com",
                SubjectExpression = "Subject"
            });
            await services.DbContext.SaveChangesAsync();
            services.DbContext.ChangeTracker.Clear();
            var first = scenario.CreateShipmentUpdate("1", ("SKU-A", 3));
            var second = scenario.CreateShipmentUpdate("2", ("SKU-B", 2));
            var status = new FulfilmentStatusUpdate
            {
                ProviderReference = ShipBobOrderScenario.Reference,
                ProviderStatus = "Fulfilled",
                MappedStatus = OrderStatus.Shipped,
                StatusDate = DateTime.UtcNow,
                ProviderConfigurationId = scenario.ConfigurationId,
                ProviderKey = "shipbob"
            };

            await Task.WhenAll(
                Report(services, s => s.ProcessStatusUpdateAsync(status)),
                Report(services, s => s.ProcessShipmentUpdateAsync(first with { OtherShipments = [second] })),
                Report(services, s => s.ProcessShipmentUpdateAsync(second with { OtherShipments = [first] })),
                Report(services, s => s.ProcessShipmentUpdateAsync(second)),
                Report(services, s => s.ProcessStatusUpdateAsync(status)));

            await using var db = services.CreateDbContext();
            (await db.Shipments.CountAsync()).ShouldBe(2, $"round {round}");
            (await db.OutboundDeliveries.CountAsync(d => d.Topic == Constants.EmailTopics.ShipmentCreated))
                .ShouldBe(2 * expected, $"round {round}");
        }
    }

    private static Task Report<T>(ServiceTestFixture services, Func<IFulfilmentService, Task<T>> report) => Task.Run(async () =>
    {
        using var scope = services.CreateScope();
        await report(scope.ServiceProvider.GetRequiredService<IFulfilmentService>());
    });
}
