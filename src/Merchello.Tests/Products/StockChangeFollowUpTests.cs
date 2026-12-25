using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Products.Services;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Products;

/// <summary>
/// A stock change that is saved is reported as done, whatever happens to the work that follows it. A caller that sees an
/// error takes the change for not made and makes it again.
/// </summary>
[Collection("Integration Tests")]
public class StockChangeFollowUpTests
{
    private readonly ServiceTestFixture _fixture;

    public StockChangeFollowUpTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Theory]
    [InlineData("reserve", 10, 5)]
    [InlineData("release", 10, 1)]
    [InlineData("allocate", 8, 1)]
    [InlineData("reverse", 12, 3)]
    [InlineData("restore", 12, 5)]
    public async Task ASavedChange_IsReportedAsDone_WhenItsListenersFail(string change, int stock, int reserved)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = data.CreateWarehouse();
        var product = data.CreateProduct();
        data.CreateProductWarehouse(product, warehouse, stock: 10, reservedStock: 3, trackStock: true);
        await data.SaveChangesAsync();

        var publisher = new FailingPublisher();
        var inventory = new InventoryService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            publisher,
            _fixture.GetService<IProductService>(),
            NullLogger<InventoryService>.Instance);

        var result = change switch
        {
            "reserve" => await inventory.ReserveStockAsync(product.Id, warehouse.Id, 2),
            "release" => await inventory.ReleaseReservationAsync(product.Id, warehouse.Id, 2),
            "allocate" => await inventory.AllocateStockAsync(product.Id, warehouse.Id, 2),
            "reverse" => await inventory.ReverseAllocationAsync(product.Id, warehouse.Id, 2),
            _ => await inventory.RestoreAllocationToReservationAsync(product.Id, warehouse.Id, 2)
        };

        result.ResultObject.ShouldBeTrue();
        publisher.Published.ShouldBe(1);
        await using var db = _fixture.CreateDbContext();
        var row = await db.ProductWarehouses.AsNoTracking().SingleAsync(pw => pw.ProductId == product.Id);
        (row.Stock, row.ReservedStock).ShouldBe((stock, reserved));
    }

    private sealed class FailingPublisher : IMerchelloNotificationPublisher
    {
        public int Published { get; private set; }

        public Task PublishAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : INotification
        {
            Published++;
            throw new InvalidOperationException("The listener failed.");
        }

        public Task<bool> PublishCancelableAsync<TNotification>(TNotification notification, CancellationToken cancellationToken = default)
            where TNotification : ICancelableNotification => Task.FromResult(false);
    }
}
