using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// The Backoffice pages save single changes. A project whose own store and settings services do not know those can still
/// save, because the interfaces read, change and save everything for it.
/// </summary>
[Collection("Integration Tests")]
public class OldStoreServicesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloMultiStoreService _stores;
    private readonly IMerchelloStoreSettingsService _settings;
    private readonly MerchelloStore _store;
    private readonly MerchelloStore _otherStore;
    private readonly List<ProductRoot> _products;
    private readonly List<Warehouse> _warehouses;

    public OldStoreServicesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        var data = _fixture.CreateDataBuilder();
        var tax = data.CreateTaxGroup("Standard", 20m);
        var type = data.CreateProductType("Shoes");
        _products = Enumerable.Range(1, 3).Select(i => data.CreateProductRoot($"Product {i}", tax, type)).ToList();
        _warehouses = Enumerable.Range(1, 3).Select(i => data.CreateWarehouse($"Warehouse {i}")).ToList();
        _store = NewStore("Shop");
        _otherStore = NewStore("Other");
        _fixture.DbContext.MerchelloStores.AddRange(_store, _otherStore);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
        var server = new StoreSettingsTestServer(_fixture, _store.StoreKey);
        _settings = new OldStoreSettingsService(server.Service);
        _stores = new OldMultiStoreService(new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(_fixture),
            new MerchelloStoreFactory(),
            server.Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance));
    }

    [Fact]
    public async Task StorePage_SavesDetails()
    {
        var group = Guid.NewGuid();
        (await Controller().ChangeStoreMetadata(_store.Id, new ChangeStoreMetadataDto
        {
            Changes = [Change("displayName", "New name", "Shop"), Change("sortOrder", 7, 0)], AddAllowedUserGroupKeys = [group]
        })).ShouldBeOfType<OkObjectResult>();

        var store = await LoadAsync();
        store.DisplayName.ShouldBe("New name");
        store.SortOrder.ShouldBe(7);
        store.IsActive.ShouldBeTrue();
        store.AllowedUserGroupKeys.ShouldBe([group]);

        (await Controller().ChangeStoreMetadata(_store.Id, new ChangeStoreMetadataDto { Changes = [Change("displayName", "Mine", "Shop")] }))
            .ShouldBeOfType<ConflictObjectResult>();
        (await Controller(isAdministrator: false).ChangeStoreMetadata(_store.Id, new ChangeStoreMetadataDto { Changes = [Change("isActive", false, true)] }))
            .ShouldBeOfType<ForbidResult>();
        (await LoadAsync()).DisplayName.ShouldBe("New name");
    }

    [Fact]
    public async Task StorePage_SavesDomains()
    {
        (await ChangeDomainsAsync(Add("a.example", true), Add("b.example"))).ShouldBeOfType<OkObjectResult>();
        var domain = (await LoadAsync()).Domains!.Single(d => d.Hostname == "a.example");
        (await ChangeDomainsAsync(new StoreDomainChangeDto
        {
            Id = domain.Id, Value = Domain("c.example", true), ExpectedValue = Domain("a.example", true)
        })).ShouldBeOfType<OkObjectResult>();
        (await LoadAsync()).Domains!.Select(d => d.Hostname).ShouldBe(["b.example", "c.example"], ignoreOrder: true);

        domain = (await LoadAsync()).Domains!.Single(d => d.Hostname == "c.example");
        (await ChangeDomainsAsync(new StoreDomainChangeDto { Id = domain.Id, ExpectedValue = Domain("a.example", true) }))
            .ShouldBeOfType<ConflictObjectResult>();
        await _stores.SetStoreDomainsAsync(_otherStore.Id, [new StoreDomainInput { Hostname = "taken.example" }]);
        (await ChangeDomainsAsync(Add("taken.example"))).ShouldBeOfType<BadRequestObjectResult>();

        var kept = (await LoadAsync()).Domains!;
        kept.Select(d => d.Hostname).ShouldBe(["b.example", "c.example"], ignoreOrder: true);
        kept.Single(d => d.IsPrimary).Hostname.ShouldBe("c.example");
    }

    [Fact]
    public async Task StorePage_AddsAndRemovesProductsAndWarehouses()
    {
        await _stores.SetStoreProductsAsync(_store.Id, true, [_products[0].Id, _products[1].Id]);
        await _stores.SetStoreWarehousesAsync(_store.Id, true, [_warehouses[0].Id, _warehouses[1].Id]);

        (await Controller().ChangeStoreCatalog(_store.Id, new ChangeStoreCatalogDto
        {
            AddProductRootIds = [_products[2].Id], RemoveProductRootIds = [_products[0].Id]
        })).ShouldBeOfType<NoContentResult>();
        (await Controller().ChangeStoreWarehouses(_store.Id, new ChangeStoreWarehousesDto
        {
            RestrictWarehousesToAssigned = false, AddWarehouseIds = [_warehouses[2].Id], RemoveWarehouseIds = [_warehouses[0].Id]
        })).ShouldBeOfType<NoContentResult>();
        (await Controller().ChangeProductStores(_products[1].Id, new ChangeProductStoresDto { AddStoreIds = [_otherStore.Id] }))
            .ShouldBeOfType<NoContentResult>();

        (await _stores.GetStoreProductIdsAsync(_store.Id)).ShouldBe([_products[1].Id, _products[2].Id], ignoreOrder: true);
        (await _stores.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_warehouses[1].Id, _warehouses[2].Id]);
        (await _stores.GetProductStoreIdsAsync(_products[1].Id)).ShouldBe([_store.Id, _otherStore.Id], ignoreOrder: true);
        var store = await LoadAsync();
        store.RestrictCatalogToAssignedProducts.ShouldBeTrue();
        store.RestrictWarehousesToAssigned.ShouldBeFalse();
    }

    [Fact]
    public async Task SettingsPage_SavesSettings()
    {
        (await SaveSettingsAsync(true, Change("store.phone", "123", null))).ShouldBeOfType<OkObjectResult>();
        (await SaveSettingsAsync(true, Change("store.phone", "456", null))).ShouldBeOfType<ConflictObjectResult>();
        (await SaveSettingsAsync(false, Change("mcp.enabled", true, false))).ShouldBeOfType<ForbidResult>();
        (await _settings.ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            StoreKey = "another-store", Changes = [Change("store.phone", "789", "123")]
        })).Success.ShouldBeFalse();

        var saved = await _settings.GetStoreConfigurationAsync();
        saved.Store.Phone.ShouldBe("123");
        saved.Store.Name.ShouldBe("Shop");
        saved.Store.StoreCurrencyCode.ShouldBe("GBP");
        saved.Mcp.Enabled.ShouldBeFalse();
    }

    [Fact]
    public async Task UnknownStore_IsRefused()
    {
        var id = Guid.NewGuid();
        (await _stores.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters { StoreId = id })).Success.ShouldBeFalse();
        (await _stores.ChangeStoreDomainsAsync(new ChangeStoreDomainsParameters { StoreId = id, Changes = [] })).Success.ShouldBeFalse();
        (await _stores.ChangeStoreProductsAsync(new ChangeStoreProductsParameters { StoreId = id })).Success.ShouldBeFalse();
        (await _stores.ChangeStoreWarehousesAsync(new ChangeStoreWarehousesParameters { StoreId = id })).Success.ShouldBeFalse();
    }

    private static MerchelloStore NewStore(string name) => new()
    {
        StoreKey = $"store-{Guid.NewGuid():N}", DisplayName = name, StoreName = name, StoreCurrencyCode = "GBP", SetupCompleted = true, IsActive = true
    };

    private async Task<MerchelloStore> LoadAsync() => (await _stores.GetStoreByIdAsync(_store.Id)).ShouldNotBeNull();

    private Task<IActionResult> ChangeDomainsAsync(params StoreDomainChangeDto[] changes) =>
        Controller().ChangeStoreDomains(_store.Id, new ChangeStoreDomainsDto { Changes = [.. changes] });

    private static StoreDomainInputDto Domain(string host, bool isPrimary = false) => new() { Hostname = host, IsPrimary = isPrimary };

    private static StoreDomainChangeDto Add(string host, bool isPrimary = false) => new() { Value = Domain(host, isPrimary) };

    private static StoreSettingChangeDto Change(string field, object? value, object? expected) => new()
    {
        Field = field,
        Value = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web),
        ExpectedValue = JsonSerializer.SerializeToElement(expected, JsonSerializerOptions.Web)
    };

    private StoresApiController Controller(bool isAdministrator = true) => new(
        _stores,
        Permissions(isAdministrator),
        User(),
        _fixture.GetService<ICurrencyService>())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    };

    private Task<IActionResult> SaveSettingsAsync(bool isAdministrator, params StoreSettingChangeDto[] changes) => new SettingsApiController(
        Options.Create(new MerchelloSettings()),
        new ConfigurationBuilder().Build(),
        Mock.Of<ILocalityCatalog>(),
        null!,
        _settings,
        NullLogger<SettingsApiController>.Instance,
        permissionEvaluator: Permissions(isAdministrator),
        backOfficeSecurityAccessor: User())
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
    }.ChangeStoreConfiguration(new ChangeStoreConfigurationDto { Changes = [.. changes] }, CancellationToken.None);

    private static IMerchelloPermissionEvaluator Permissions(bool isAdministrator) => Mock.Of<IMerchelloPermissionEvaluator>(x =>
        x.IsAdministrator(It.IsAny<IUser>()) == isAdministrator && x.HasStoreAccess(It.IsAny<IUser>(), It.IsAny<MerchelloStore>()));

    private static IBackOfficeSecurityAccessor User() => Mock.Of<IBackOfficeSecurityAccessor>(x =>
        x.BackOfficeSecurity == Mock.Of<IBackOfficeSecurity>(s => s.CurrentUser == Mock.Of<IUser>()));
}
