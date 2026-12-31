using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Processors;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Core.Warehouses.Services;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Tests.Settings;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Warehouses;

/// <summary>
/// A new warehouse joins the store it was made in, and a warehouse that a colleague just assigned on another server
/// stays assigned.
/// </summary>
[Collection("Integration Tests")]
public class NewWarehouseInRestrictedStoreTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloMultiStoreService _stores;
    private readonly MerchelloStore _store;
    private readonly Warehouse _first;
    private readonly Warehouse _colleagues;

    public NewWarehouseInRestrictedStoreTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        var data = _fixture.CreateDataBuilder();
        _first = data.CreateWarehouse("First", "GB");
        _colleagues = data.CreateWarehouse("Colleague's", "GB");
        _store = new MerchelloStore { StoreKey = "b", DisplayName = "B", StoreName = "B", RestrictWarehousesToAssigned = true };
        _fixture.DbContext.MerchelloStores.Add(_store);
        _fixture.DbContext.SaveChanges();
        Assign(_first);
        // A cache of its own, so that this server does not see what the colleague's server saves
        _stores = new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(_fixture),
            new MerchelloStoreFactory(),
            new StoreSettingsTestServer(_fixture, "unused").Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MadeInTheBackoffice(bool isOldStoreService) => ShouldKeepTheColleaguesWarehouseAsync(async () =>
        (await Create<WarehouseService>(isOldStoreService).CreateWarehouse(new CreateWarehouseParameters { Name = "New" })).Success.ShouldBeTrue());

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task MadeByAShippingImport(bool isOldStoreService) => ShouldKeepTheColleaguesWarehouseAsync(() =>
        Create<ShippingDataSyncProcessor>(isOldStoreService).ImportAsync(new DataSyncProcessingContext
        {
            Run = new DataSyncRun { Id = Guid.NewGuid() },
            Document = new DataSyncTableDocument
            {
                Rows = [new DataSyncTableRow(1, new() { ["OptionName"] = "Standard", ["Location"] = "New", ["Countries"] = "GB", ["Cost"] = "5" })]
            },
            TargetToSourceMap = new Dictionary<string, string>
            {
                ["OptionName"] = "OptionName", ["Location"] = "Location", ["Countries"] = "Countries", ["Cost"] = "Cost"
            },
            Options = new DataSyncImportOptionsDto { CreateMissingWarehouses = true }
        }));

    private async Task ShouldKeepTheColleaguesWarehouseAsync(Func<Task> createWarehouse)
    {
        (await _stores.GetAllowedWarehouseIdsAsync(_store.Id)).ShouldBe([_first.Id]);
        Assign(_colleagues);

        using (_fixture.GetService<IStoreContext>().BeginScope(_store.Id, _store.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            await createWarehouse();
        }

        var created = await _fixture.DbContext.Warehouses.AsNoTracking().SingleAsync(x => x.Name == "New");
        (await _stores.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_first.Id, _colleagues.Id, created.Id], ignoreOrder: true);
    }

    private void Assign(Warehouse warehouse)
    {
        _fixture.DbContext.MerchelloStoreWarehouses.Add(new MerchelloStoreFactory().CreateStoreWarehouse(_store.Id, warehouse.Id, 0));
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private T Create<T>(bool isOldStoreService) => ActivatorUtilities.CreateInstance<T>(
        _fixture.GetService<IServiceProvider>(),
        isOldStoreService ? new OldMultiStoreService(_stores) : _stores);
}
