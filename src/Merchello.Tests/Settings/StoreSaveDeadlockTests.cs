using System.Data.Common;
using System.Text.Json;
using Merchello.Core.Caching.Models;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Models.Enums;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// A store save that SQL Server chose as a deadlock victim is done again from the start. It saves once, and tells the
/// search index once.
/// </summary>
[Collection("Integration Tests")]
public class StoreSaveDeadlockTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloStore _store = new()
    {
        StoreKey = $"b-{Guid.NewGuid():N}", DisplayName = "b", StoreName = "b", StoreCurrencyCode = "GBP", IsActive = true, RestrictCatalogToAssignedProducts = true
    };
    private readonly ProductRoot _product;
    private readonly Warehouse _warehouse;
    private readonly Mock<IProductSearchService> _search = new();

    public StoreSaveDeadlockTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        var data = _fixture.CreateDataBuilder();
        _product = data.CreateProductRoot("Product", data.CreateTaxGroup("Standard", 20m), data.CreateProductType("Shoes"));
        _warehouse = data.CreateWarehouse("Warehouse");
        _fixture.DbContext.MerchelloStores.Add(_store);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    [Theory]
    [InlineData("SetProducts")]
    [InlineData("ChangeProducts")]
    [InlineData("AssignProduct")]
    [InlineData("SetProductStores")]
    [InlineData("ChangeProductStores")]
    public async Task ProductAssignment(string save)
    {
        var deadlock = new DeadlockAfterWrite("merchelloStoreProducts");
        var service = CreateService(deadlock);

        await ShouldSucceed(save switch
        {
            "SetProducts" => service.SetStoreProductsAsync(_store.Id, true, [_product.Id]),
            "ChangeProducts" => service.ChangeStoreProductsAsync(new ChangeStoreProductsParameters { StoreId = _store.Id, AddProductRootIds = [_product.Id] }),
            "AssignProduct" => service.AssignProductToStoreAsync(_store.Id, _product.Id),
            "SetProductStores" => service.SetProductStoreAssignmentsAsync(_product.Id, [_store.Id]),
            _ => service.ChangeProductStoresAsync(new ChangeProductStoresParameters { ProductRootId = _product.Id, AddStoreIds = [_store.Id] })
        });

        deadlock.Writes.ShouldBe(2);
        (await service.GetStoreProductIdsAsync(_store.Id)).ShouldBe([_product.Id]);
        _search.Verify(x => x.IndexProductAsync(_product.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WarehouseAssignment(bool isWholeList)
    {
        var deadlock = new DeadlockAfterWrite("merchelloStoreWarehouses");
        var service = CreateService(deadlock);

        await ShouldSucceed(isWholeList
            ? service.SetStoreWarehousesAsync(_store.Id, true, [_warehouse.Id])
            : service.ChangeStoreWarehousesAsync(new ChangeStoreWarehousesParameters { StoreId = _store.Id, AddWarehouseIds = [_warehouse.Id] }));

        deadlock.Writes.ShouldBe(2);
        (await service.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_warehouse.Id]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Domains(bool isWholeList)
    {
        var deadlock = new DeadlockAfterWrite("merchelloStoreDomains");
        var service = CreateService(deadlock);
        var domain = new StoreDomainInput { Hostname = "b.example", IsPrimary = true };

        var result = isWholeList
            ? await service.SetStoreDomainsAsync(_store.Id, [domain])
            : await service.ChangeStoreDomainsAsync(new ChangeStoreDomainsParameters { StoreId = _store.Id, Changes = [new StoreDomainChange { Value = domain }] });

        deadlock.Writes.ShouldBe(2);
        var saved = await _fixture.DbContext.MerchelloStoreDomains.AsNoTracking().SingleAsync(x => x.StoreId == _store.Id);
        result.ResultObject!.Single().Id.ShouldBe(saved.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Details(bool isWholeList)
    {
        var deadlock = new DeadlockAfterWrite("merchelloStores");
        var service = CreateService(deadlock);

        await ShouldSucceed(isWholeList
            ? service.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters { StoreId = _store.Id, DisplayName = "New", IsActive = true })
            : service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters { StoreId = _store.Id, Changes = [Change("displayName", "New", "b")] }));

        deadlock.Writes.ShouldBe(2);
        (await LoadStoreAsync()).DisplayName.ShouldBe("New");
    }

    [Theory]
    [InlineData("Change")]
    [InlineData("Save")]
    [InlineData("SwitchMode")]
    [InlineData("Setup")]
    [InlineData("SkipSetup")]
    [InlineData("Dismiss")]
    public async Task Settings(string save)
    {
        var deadlock = new DeadlockAfterWrite("merchelloStores");
        var service = new StoreSettingsTestServer(_fixture, _store.StoreKey, deadlock).Service;
        var configuration = await service.GetStoreConfigurationAsync();

        switch (save)
        {
            case "Change":
                await ShouldSucceed(service.ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters { Changes = [Change("store.phone", "123", null)] }));
                (await LoadStoreAsync()).StorePhone.ShouldBe("123");
                break;
            case "Save":
                configuration.Store.Phone = "123";
                await ShouldSucceed(service.SaveStoreConfigurationAsync(configuration));
                (await LoadStoreAsync()).StorePhone.ShouldBe("123");
                break;
            case "SwitchMode":
                await ShouldSucceed(service.SwitchStoreModeAsync(StoreMode.Advanced));
                (await LoadStoreAsync()).StoreMode.ShouldBe(StoreMode.Advanced);
                break;
            case "Setup":
                await ShouldSucceed(service.ApplySetupStateAsync(new ApplyStoreSetupParameters
                {
                    StoreName = "New", StoreEmail = "shop@example.com", StoreAddress = "1 High Street", StoreCurrencyCode = "GBP", DefaultShippingCountry = "GB"
                }));
                (await LoadStoreAsync()).StoreName.ShouldBe("New");
                break;
            case "SkipSetup":
                await ShouldSucceed(service.MarkSetupSkippedAsync());
                (await LoadStoreAsync()).DefaultWarehouseId.ShouldBe(_warehouse.Id);
                break;
            default:
                await ShouldSucceed(service.SetGettingStartedDismissedAsync(true));
                (await LoadStoreAsync()).GettingStartedDismissed.ShouldBeTrue();
                break;
        }

        deadlock.Writes.ShouldBe(2);
    }

    [Fact]
    public async Task DeadlockThatDoesNotEnd_FailsAndSavesNothing()
    {
        var deadlock = new DeadlockAfterWrite("merchelloStoreProducts", deadlocks: int.MaxValue);
        var service = CreateService(deadlock);

        await Should.ThrowAsync<Exception>(() => service.AssignProductToStoreAsync(_store.Id, _product.Id));

        deadlock.Writes.ShouldBe(5);
        (await service.GetStoreProductIdsAsync(_store.Id)).ShouldBeEmpty();
        _search.Verify(x => x.IndexProductAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private MerchelloMultiStoreService CreateService(IInterceptor interceptor) => new(
        InterceptedScopeProviderFactory.Create(_fixture, interceptor),
        new MerchelloStoreFactory(),
        new StoreSettingsTestServer(_fixture, "unused").Cache,
        Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
        NullLogger<MerchelloMultiStoreService>.Instance,
        new ServiceCollection().AddSingleton(_search.Object).BuildServiceProvider());

    private Task<MerchelloStore> LoadStoreAsync() =>
        _fixture.DbContext.MerchelloStores.AsNoTracking().SingleAsync(x => x.Id == _store.Id);

    private static StoreSettingChangeDto Change(string field, string value, string? expected) => new()
    {
        Field = field, Value = JsonSerializer.SerializeToElement(value), ExpectedValue = JsonSerializer.SerializeToElement(expected)
    };

    private static async Task ShouldSucceed<T>(Task<CrudResult<T>> save)
    {
        var result = await save;
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(x => x.Message)));
    }

    /// <summary>
    /// Fails the first saves of a table with the error of a deadlock victim, after the rows were written.
    /// </summary>
    private sealed class DeadlockAfterWrite(string table, int deadlocks = 1) : DbCommandInterceptor
    {
        /// <summary>How often the table was written.</summary>
        public int Writes { get; private set; }

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(
            DbCommand command, CommandExecutedEventData eventData, DbDataReader result, CancellationToken cancellationToken = default)
        {
            // Not the statement that only locks the store
            var sql = command.CommandText.Replace('[', '"').Replace(']', '"');
            if (eventData.CommandSource == CommandSource.SaveChanges &&
                (sql.Contains($"INSERT INTO \"{table}\"") || sql.Contains($"UPDATE \"{table}\"")) &&
                ++Writes <= deadlocks)
            {
                await result.DisposeAsync();
                throw SqlServerDeadlock.CreateException();
            }

            return result;
        }
    }
}
