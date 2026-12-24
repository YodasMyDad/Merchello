using System.Text.Json;
using Merchello.Core.Products.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Warehouses.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// A save on the Stores page changes what the user changed, and keeps what a colleague did in the meantime.
/// </summary>
[Collection("Integration Tests")]
public class StoreAssignmentChangesTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloMultiStoreService _service;
    private readonly MerchelloStore _store = NewStore("b");
    private readonly MerchelloStore _otherStore = NewStore("c");
    private readonly List<ProductRoot> _products;
    private readonly List<Warehouse> _warehouses;

    public StoreAssignmentChangesTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        var data = _fixture.CreateDataBuilder();
        var type = data.CreateProductType("Shoes");
        var tax = data.CreateTaxGroup("Standard", 20m);
        _products = Enumerable.Range(1, 6).Select(i => data.CreateProductRoot($"Product {i}", tax, type)).ToList();
        _warehouses = Enumerable.Range(1, 4).Select(i => data.CreateWarehouse($"Warehouse {i}")).ToList();
        _fixture.DbContext.MerchelloStores.AddRange(_store, _otherStore);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
        _service = new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(_fixture),
            new MerchelloStoreFactory(),
            new StoreSettingsTestServer(_fixture, "unused").Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance);
    }

    [Fact]
    public async Task SavingWarehouses_KeepsProductsAColleagueAdded()
    {
        await ShouldSucceed(_service.SetStoreProductsAsync(_store.Id, true, [Product(0)]));
        await ShouldSucceed(_service.AssignProductToStoreAsync(_store.Id, Product(1)));

        await ShouldSucceed(_service.ChangeStoreWarehousesAsync(new ChangeStoreWarehousesParameters
        {
            StoreId = _store.Id,
            AddWarehouseIds = [_warehouses[0].Id]
        }));

        (await _service.GetStoreProductIdsAsync(_store.Id)).ShouldBe([Product(0), Product(1)], ignoreOrder: true);
        (await _service.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_warehouses[0].Id]);
        var store = (await _service.GetStoreByIdAsync(_store.Id))!;
        store.RestrictCatalogToAssignedProducts.ShouldBeTrue();
        store.RestrictWarehousesToAssigned.ShouldBeFalse();
    }

    [Fact]
    public async Task ChangingProducts_KeepsProductsAColleagueAddedOrRemoved()
    {
        await ShouldSucceed(_service.SetStoreProductsAsync(_store.Id, true, [Product(0), Product(1), Product(2)]));
        // A colleague adds product 3 and removes product 2 while this page is open
        await ShouldSucceed(_service.ChangeStoreProductsAsync(new ChangeStoreProductsParameters
        {
            StoreId = _store.Id, AddProductRootIds = [Product(3)], RemoveProductRootIds = [Product(2)]
        }));

        await ShouldSucceed(_service.ChangeStoreProductsAsync(new ChangeStoreProductsParameters
        {
            StoreId = _store.Id, AddProductRootIds = [Product(4)], RemoveProductRootIds = [Product(1)]
        }));

        (await _service.GetStoreProductIdsAsync(_store.Id)).ShouldBe([Product(0), Product(3), Product(4)], ignoreOrder: true);
    }

    [Fact]
    public async Task ProductsAndWarehousesAddedAndRemovedAtTheSameTime_AllStay()
    {
        await ShouldSucceed(_service.SetStoreProductsAsync(_store.Id, true, [Product(5)]));

        await Task.WhenAll(
            Task.Run(() => ShouldSucceed(_service.AssignProductToStoreAsync(_store.Id, Product(0)))),
            Task.Run(() => ShouldSucceed(AddProductAsync(Product(0)))),
            Task.Run(() => ShouldSucceed(AddProductAsync(Product(1)))),
            Task.Run(() => ShouldSucceed(AddProductAsync(Product(1)))),
            Task.Run(() => ShouldSucceed(_service.ChangeStoreProductsAsync(new ChangeStoreProductsParameters { StoreId = _store.Id, RemoveProductRootIds = [Product(5)] }))),
            Task.Run(() => ShouldSucceed(_service.ChangeProductStoresAsync(new ChangeProductStoresParameters { ProductRootId = Product(5), AddStoreIds = [_otherStore.Id], RemoveStoreIds = [_store.Id] }))),
            Task.Run(() => ShouldSucceed(AddWarehouseAsync(0))),
            Task.Run(() => ShouldSucceed(AddWarehouseAsync(1))),
            Task.Run(() => ShouldSucceed(AddWarehouseAsync(1))));

        (await _service.GetStoreProductIdsAsync(_store.Id)).ShouldBe([Product(0), Product(1)], ignoreOrder: true);
        (await _service.GetStoreProductIdsAsync(_otherStore.Id)).ShouldBe([Product(5)]);
        (await _service.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_warehouses[0].Id, _warehouses[1].Id], ignoreOrder: true);
    }

    [Fact]
    public async Task WholeLists_ReplaceEverythingAndKeepTheGivenOrder()
    {
        await ShouldSucceed(_service.SetStoreWarehousesAsync(_store.Id, true, [_warehouses[0].Id, _warehouses[1].Id]));
        await ShouldSucceed(_service.SetStoreWarehousesAsync(_store.Id, true, [_warehouses[2].Id, _warehouses[1].Id]));
        (await _service.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_warehouses[2].Id, _warehouses[1].Id]);

        await ShouldSucceed(AddWarehouseAsync(3));
        (await _service.GetStoreWarehouseIdsAsync(_store.Id)).ShouldBe([_warehouses[2].Id, _warehouses[1].Id, _warehouses[3].Id]);

        await ShouldSucceed(_service.SetStoreProductsAsync(_store.Id, true, [Product(0), Product(1)]));
        await ShouldSucceed(_service.SetStoreProductsAsync(_store.Id, false, [Product(1), Product(2)]));
        (await _service.GetStoreProductIdsAsync(_store.Id)).ShouldBe([Product(1), Product(2)], ignoreOrder: true);

        await ShouldSucceed(_service.SetProductStoreAssignmentsAsync(Product(1), [_otherStore.Id]));
        (await _service.GetProductStoreIdsAsync(Product(1))).ShouldBe([_otherStore.Id]);
    }

    [Fact]
    public async Task ChangingTheStoresOfAProduct_LeavesOtherStoresAlone()
    {
        await ShouldSucceed(_service.SetProductStoreAssignmentsAsync(Product(0), [_otherStore.Id]));

        await ShouldSucceed(_service.ChangeProductStoresAsync(new ChangeProductStoresParameters
        {
            ProductRootId = Product(0), AddStoreIds = [_store.Id]
        }));

        (await _service.GetProductStoreIdsAsync(Product(0))).ShouldBe([_store.Id, _otherStore.Id], ignoreOrder: true);
    }

    [Fact]
    public async Task AssignmentThatNoLongerExists_IsRefusedAndSavesNothing()
    {
        (await AddProductAsync(Guid.NewGuid())).Success.ShouldBeFalse();
        (await _service.ChangeStoreWarehousesAsync(new ChangeStoreWarehousesParameters
        {
            StoreId = _store.Id, RestrictWarehousesToAssigned = true, AddWarehouseIds = [Guid.NewGuid()]
        })).Success.ShouldBeFalse();
        (await _service.ChangeProductStoresAsync(new ChangeProductStoresParameters
        {
            ProductRootId = Product(0), AddStoreIds = [Guid.NewGuid()]
        })).Success.ShouldBeFalse();
        (await _service.ChangeProductStoresAsync(new ChangeProductStoresParameters
        {
            ProductRootId = Guid.NewGuid(), AddStoreIds = [_store.Id]
        })).Success.ShouldBeFalse();

        (await _service.GetStoreByIdAsync(_store.Id))!.RestrictWarehousesToAssigned.ShouldBeFalse();
    }

    [Fact]
    public async Task DifferentStoreDetails_BothStay()
    {
        await ShouldSucceed(ChangeDetailsAsync(Change("displayName", "New name", "b")));
        await ShouldSucceed(ChangeDetailsAsync(Change("sortOrder", 7, 0)));

        var store = await LoadStoreAsync();
        store.DisplayName.ShouldBe("New name");
        store.SortOrder.ShouldBe(7);
        store.IsActive.ShouldBeTrue();
    }

    [Fact]
    public async Task SameStoreDetailAtTheSameTime_OneIsRefused()
    {
        var results = await Task.WhenAll(new[] { "Anna", "Ben" }.Select(name =>
            Task.Run(() => ChangeDetailsAsync(Change("displayName", name, "b")))));

        var winner = results.Single(x => x.Success).ResultObject!.DisplayName;
        results.Single(x => !x.Success).Messages.OfType<StoreSettingConflictMessage>().Single()
            .Conflict.CurrentValue.GetString().ShouldBe(winner);
        (await LoadStoreAsync()).DisplayName.ShouldBe(winner);
    }

    /// <summary>On SQL Server these saves could each wait for a store that the other one had locked.</summary>
    [Fact]
    public async Task TwoAdministratorsChooseAnotherDefaultStoreAtTheSameTime_OneStoreIsTheDefault()
    {
        for (var round = 0; round < 25; round++)
        {
            await Task.WhenAll(new[] { _store, _otherStore }.Select(store => Task.Run(() => ShouldSucceed(
                _service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
                {
                    StoreId = store.Id,
                    Changes = [new StoreSettingChangeDto { Field = "isDefault", Value = JsonSerializer.SerializeToElement(true) }],
                    CanChangeAdministratorFields = true
                })))));

            (await _fixture.DbContext.MerchelloStores.AsNoTracking().CountAsync(s => s.IsDefault)).ShouldBe(1);
        }
    }

    [Fact]
    public async Task UserGroupsAddedByTwoAdministrators_BothStay()
    {
        var groups = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        await ShouldSucceed(ChangeGroupsAsync(add: [groups[0]]));
        await ShouldSucceed(ChangeGroupsAsync(add: [groups[1]]));
        await ShouldSucceed(ChangeGroupsAsync(add: [groups[2]], remove: [groups[0]]));

        (await LoadStoreAsync()).AllowedUserGroupKeys.ShouldBe([groups[1], groups[2]], ignoreOrder: true);
    }

    [Theory]
    [InlineData("isActive", false, true)]
    [InlineData("isDefault", true, false)]
    public async Task AdministratorDetails_NeedAnAdministrator(string field, bool value, bool current)
    {
        var refused = await ChangeDetailsAsync(false, Change(field, value, current));
        refused.Messages.OfType<AdministratorRequiredMessage>().Count().ShouldBe(1);
        (await _service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters { StoreId = _store.Id, AddAllowedUserGroupKeys = [Guid.NewGuid()] }))
            .Messages.OfType<AdministratorRequiredMessage>().Count().ShouldBe(1);
        (await _service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters { StoreId = _store.Id, RemoveAllowedUserGroupKeys = [Guid.NewGuid()] }))
            .Messages.OfType<AdministratorRequiredMessage>().Count().ShouldBe(1);

        var store = await LoadStoreAsync();
        store.IsActive.ShouldBeTrue();
        store.IsDefault.ShouldBeFalse();
        store.AllowedUserGroupKeys.ShouldBeEmpty();
        await ShouldSucceed(ChangeDetailsAsync(false, Change("displayName", "Allowed", "b")));
        await ShouldSucceed(ChangeDetailsAsync(Change(field, value, current)));
    }

    [Theory]
    [InlineData("displayName", "\" \"")]
    [InlineData("storeKey", "\"x\"")]
    [InlineData("allowedUserGroupKeys", "[]")]
    [InlineData("sortOrder", "\"first\"")]
    public async Task StoreDetailThatCannotBeSaved_IsRefused(string field, string value)
    {
        var result = await ChangeDetailsAsync(new StoreSettingChangeDto { Field = field, Value = JsonDocument.Parse(value).RootElement });
        result.Success.ShouldBeFalse();
        result.Messages.OfType<StoreSettingConflictMessage>().ShouldBeEmpty();
    }

    [Fact]
    public async Task StoreWithoutADisplayName_CanBeRenamedFromTheNameThePageShows()
    {
        var store = NewStore("nameless");
        store.DisplayName = string.Empty;
        store.StoreName = "Shown name";
        _fixture.DbContext.MerchelloStores.Add(store);
        await _fixture.DbContext.SaveChangesAsync();

        await ShouldSucceed(_service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = store.Id, Changes = [Change("displayName", "New", "Shown name")]
        }));
    }

    [Fact]
    public async Task DomainsAddedByTwoPeople_BothStay()
    {
        var first = (await ChangeDomainsAsync(Add("a.example", true))).ResultObject!.Single();
        await ShouldSucceed(ChangeDomainsAsync(Add("b.example")));
        // Same request again, as after a lost answer
        await ShouldSucceed(ChangeDomainsAsync(Add("b.example")));

        var domains = await LoadDomainsAsync();
        domains.Select(d => d.Hostname).ShouldBe(["a.example", "b.example"], ignoreOrder: true);
        domains.Single(d => d.IsPrimary).Id.ShouldBe(first.Id);
    }

    [Fact]
    public async Task DomainChangedBySomebodyElse_IsRefusedAndSavesNothing()
    {
        var domain = (await ChangeDomainsAsync(Add("a.example", true))).ResultObject!.Single();
        await ShouldSucceed(ChangeDomainsAsync(Edit(domain.Id, "anna.example", "a.example")));

        var edited = await ChangeDomainsAsync(Add("extra.example"), Edit(domain.Id, "ben.example", "a.example"));
        var removed = await ChangeDomainsAsync(new StoreDomainChange { Id = domain.Id, ExpectedValue = Domain("a.example", true) });

        edited.Messages.OfType<StoreSettingConflictMessage>().Single().Conflict.CurrentValue.EnumerateArray().Single()
            .GetProperty("hostname").GetString().ShouldBe("anna.example");
        removed.Messages.OfType<StoreSettingConflictMessage>().Count().ShouldBe(1);
        (await LoadDomainsAsync()).Single().Hostname.ShouldBe("anna.example");
    }

    [Fact]
    public async Task DomainRemovedBySomebodyElse_IsNotAddedAgain()
    {
        var domain = (await ChangeDomainsAsync(Add("a.example", true), Add("b.example"))).ResultObject!.Single(d => d.Hostname == "b.example");
        var remove = new StoreDomainChange { Id = domain.Id, ExpectedValue = Domain("b.example") };
        await ShouldSucceed(ChangeDomainsAsync(remove));

        await ShouldSucceed(ChangeDomainsAsync(remove));
        (await ChangeDomainsAsync(new StoreDomainChange { Id = domain.Id, Value = Domain("c.example"), ExpectedValue = Domain("b.example") }))
            .Messages.OfType<StoreSettingConflictMessage>().Count().ShouldBe(1);
        (await LoadDomainsAsync()).Single().Hostname.ShouldBe("a.example");
    }

    [Fact]
    public async Task TwoPeopleChooseAnotherPrimaryDomain_SecondIsRefused()
    {
        var domains = (await ChangeDomainsAsync(Add("a.example", true), Add("b.example"), Add("c.example"))).ResultObject!;
        StoreDomainChange[] MakePrimary(string host) =>
        [
            new() { Id = Id("a.example"), Value = Domain("a.example"), ExpectedValue = Domain("a.example", true) },
            new() { Id = Id(host), Value = Domain(host, true), ExpectedValue = Domain(host) }
        ];
        Guid Id(string host) => domains.Single(d => d.Hostname == host).Id;

        await ShouldSucceed(ChangeDomainsAsync(MakePrimary("b.example")));
        (await ChangeDomainsAsync(MakePrimary("c.example"))).Messages.OfType<StoreSettingConflictMessage>().Count().ShouldBe(1);

        (await LoadDomainsAsync()).Single(d => d.IsPrimary).Hostname.ShouldBe("b.example");
    }

    [Fact]
    public async Task RemovingThePrimaryDomain_MakesAnotherOnePrimary()
    {
        var primary = (await ChangeDomainsAsync(Add("a.example", true), Add("b.example"))).ResultObject!.Single(d => d.IsPrimary);
        await ShouldSucceed(ChangeDomainsAsync(new StoreDomainChange { Id = primary.Id, ExpectedValue = Domain("a.example", true) }));

        var domain = (await LoadDomainsAsync()).Single();
        domain.Hostname.ShouldBe("b.example");
        domain.IsPrimary.ShouldBeTrue();
    }

    [Fact]
    public async Task DomainOfAnotherStoreAndEmptyDomain_AreRefused()
    {
        await ShouldSucceed(_service.SetStoreDomainsAsync(_otherStore.Id, [Domain("taken.example", true)]));

        (await ChangeDomainsAsync(Add("taken.example"))).Success.ShouldBeFalse();
        (await ChangeDomainsAsync(Add(" "))).Success.ShouldBeFalse();
        (await LoadDomainsAsync()).ShouldBeEmpty();
    }

    private static MerchelloStore NewStore(string key) => new()
    {
        StoreKey = $"{key}-{Guid.NewGuid():N}", DisplayName = key, StoreName = key, StoreCurrencyCode = "GBP", SetupCompleted = true, IsActive = true
    };

    private Guid Product(int index) => _products[index].Id;

    private Task<CrudResult<bool>> AddProductAsync(Guid id) =>
        _service.ChangeStoreProductsAsync(new ChangeStoreProductsParameters { StoreId = _store.Id, AddProductRootIds = [id] });

    private Task<CrudResult<bool>> AddWarehouseAsync(int index) =>
        _service.ChangeStoreWarehousesAsync(new ChangeStoreWarehousesParameters { StoreId = _store.Id, AddWarehouseIds = [_warehouses[index].Id] });

    private Task<CrudResult<MerchelloStore>> ChangeDetailsAsync(params StoreSettingChangeDto[] changes) => ChangeDetailsAsync(true, changes);

    private Task<CrudResult<MerchelloStore>> ChangeDetailsAsync(bool isAdministrator, params StoreSettingChangeDto[] changes) =>
        _service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = _store.Id, Changes = changes, CanChangeAdministratorFields = isAdministrator
        });

    private Task<CrudResult<MerchelloStore>> ChangeGroupsAsync(Guid[]? add = null, Guid[]? remove = null) =>
        _service.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = _store.Id,
            AddAllowedUserGroupKeys = add ?? [],
            RemoveAllowedUserGroupKeys = remove ?? [],
            CanChangeAdministratorFields = true
        });

    private Task<CrudResult<List<MerchelloStoreDomain>>> ChangeDomainsAsync(params StoreDomainChange[] changes) =>
        _service.ChangeStoreDomainsAsync(new ChangeStoreDomainsParameters { StoreId = _store.Id, Changes = changes });

    private static StoreDomainInput Domain(string host, bool isPrimary = false) => new() { Hostname = host, IsPrimary = isPrimary };

    private static StoreDomainChange Add(string host, bool isPrimary = false) => new() { Value = Domain(host, isPrimary) };

    private static StoreDomainChange Edit(Guid id, string host, string expectedHost) =>
        new() { Id = id, Value = Domain(host, true), ExpectedValue = Domain(expectedHost, true) };

    private Task<MerchelloStore> LoadStoreAsync() =>
        _fixture.DbContext.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == _store.Id);

    private Task<List<MerchelloStoreDomain>> LoadDomainsAsync() =>
        _fixture.DbContext.MerchelloStoreDomains.AsNoTracking().Where(d => d.StoreId == _store.Id).ToListAsync();

    private static StoreSettingChangeDto Change(string field, object? value, object? expected) => new()
    {
        Field = field,
        Value = JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web),
        ExpectedValue = JsonSerializer.SerializeToElement(expected, JsonSerializerOptions.Web)
    };

    private static async Task ShouldSucceed<T>(Task<CrudResult<T>> save)
    {
        var result = await save;
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(x => x.Message)));
    }
}
