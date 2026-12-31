using System.Collections.Concurrent;
using Merchello.Controllers;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment;
using Merchello.Core.Fulfilment.Dtos;
using Merchello.Core.Fulfilment.Models;
using Merchello.Core.Fulfilment.Providers;
using Merchello.Core.Fulfilment.Services;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Suppliers.Factories;
using Merchello.Core.Suppliers.Services;
using Merchello.Core.Suppliers.Services.Parameters;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Parameters;
using Merchello.Services;
using Merchello.Tests.Fulfilment.Providers;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Xunit;

namespace Merchello.Tests.MultiStore;

/// <summary>
/// Warehouses and suppliers are shared by all stores, and a store can have its own account at a 3PL. The provider on a
/// warehouse says which 3PL sends its orders, and the store of an order says through which account.
/// </summary>
[Collection("Integration Tests")]
public class SharedWarehouseFulfilmentTests : IClassFixture<ServiceTestFixture>, IDisposable
{
    private const string GlobalReference = "GLOBAL-apiKey";
    private const string UkReference = "UK-apiKey";

    private readonly ServiceTestFixture _fixture;
    private readonly OtherPackage _package = new(typeof(OtherPackageFulfilmentProvider));
    private readonly StoreProviderHarness _harness;
    private readonly List<string> _calls = [];

    public SharedWarehouseFulfilmentTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _harness = new StoreProviderHarness(_fixture, StoreProviderHarness.Fulfilment, OtherPackageFulfilmentProvider.Alias);
        OtherPackageFulfilmentProvider.Answer = account =>
        {
            _calls.Add(account);
            return FulfilmentOrderResult.Succeeded(account);
        };
    }

    public void Dispose()
    {
        OtherPackageFulfilmentProvider.Answer = FulfilmentOrderResult.Succeeded;
        _package.Dispose();
    }

    [Theory]
    [InlineData("warehouse", true)]
    [InlineData("supplier", true)]
    [InlineData("warehouse", false)] // Saved by an older version
    [InlineData("supplier", false)]
    public async Task ProviderChosenInOneStore_SendsEachOrderThroughTheAccountOfItsOwnStore(string place, bool isSavedNow)
    {
        var (uk, _, ukRowId) = await CreateStoresAsync();
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        if (isSavedNow)
        {
            await SaveLinkAsync(uk, place, warehouseId, supplierId, ukRowId);
        }
        else
        {
            await StoreLinkAsync(place, warehouseId, supplierId, ukRowId);
        }

        var ofDefault = await CreatePaidOrderAsync(await GetDefaultStoreIdAsync(), warehouseId);
        var ofUk = await CreatePaidOrderAsync(uk.Id, warehouseId);
        var ofAnotherStore = await CreatePaidOrderAsync((await _harness.CreateStoreAsync("de")).Id, warehouseId);

        (await SubmitAsync(ofDefault)).Success.ShouldBeTrue();
        (await SubmitAsync(ofUk)).Success.ShouldBeTrue();
        (await SubmitAsync(ofAnotherStore)).Success.ShouldBeTrue();

        (await ReadAsync(ofDefault)).FulfilmentProviderReference.ShouldBe(GlobalReference);
        (await ReadAsync(ofUk)).FulfilmentProviderReference.ShouldBe(UkReference);
        (await ReadAsync(ofAnotherStore)).FulfilmentProviderReference.ShouldBe(GlobalReference);
    }

    [Theory]
    [InlineData("warehouse")]
    [InlineData("supplier")]
    public async Task ProviderChosenInOneStore_IsShownInEveryStore(string place)
    {
        var (uk, globalId, ukRowId) = await CreateStoresAsync();
        var (warehouseId, supplierId) = await CreateWarehouseAsync();

        FulfilmentProviderOptionDto offered;
        using (_harness.Enter(uk))
        {
            offered = await GetOptionAsync();
        }

        (offered.ConfigurationId, offered.SharedConfigurationId).ShouldBe((ukRowId, globalId));
        var offeredByDefault = await GetOptionAsync();
        (offeredByDefault.ConfigurationId, offeredByDefault.SharedConfigurationId).ShouldBe((globalId, globalId));

        await SaveLinkAsync(uk, place, warehouseId, supplierId, ukRowId);
        (await ReadStoredLinkAsync(place, warehouseId, supplierId)).ShouldBe(globalId);

        // Saved by an older version: shown as the same choice, and corrected by the next save.
        await StoreLinkAsync(place, warehouseId, supplierId, ukRowId);
        (await ReadShownLinkAsync(place, warehouseId, supplierId)).ShouldBe(globalId);
        await SaveLinkAsync(uk, place, warehouseId, supplierId, link: null);
        (await ReadStoredLinkAsync(place, warehouseId, supplierId)).ShouldBe(globalId);
    }

    [Fact]
    public async Task ProviderThatOnlyOneStoreHas_KeepsTheLinkToItsRow()
    {
        var (uk, _, ukRowId) = await CreateStoresAsync(hasGlobalRow: false);
        var (warehouseId, supplierId) = await CreateWarehouseAsync();

        await SaveLinkAsync(uk, "warehouse", warehouseId, supplierId, ukRowId);

        (await ReadStoredLinkAsync("warehouse", warehouseId, supplierId)).ShouldBe(ukRowId);
        (await ReadShownLinkAsync("warehouse", warehouseId, supplierId)).ShouldBe(ukRowId);
        using var scope = _harness.Enter(uk);
        (await GetOptionAsync()).SharedConfigurationId.ShouldBe(ukRowId);
    }

    [Theory]
    [InlineData("delete", true)]
    [InlineData("delete", false)]
    [InlineData("use global settings", true)]
    [InlineData("use global settings", false)]
    public async Task RemovingAStoresRow_LeavesTheWarehouseAndSupplierWithTheProvider(string way, bool hasOwnAccount)
    {
        var (uk, globalId, ukRowId) = await CreateStoresAsync(hasOwnAccount: hasOwnAccount);
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        var (otherWarehouseId, otherSupplierId) = await CreateWarehouseAsync();
        await StoreLinkAsync("warehouse", warehouseId, supplierId, ukRowId);
        await StoreLinkAsync("supplier", otherWarehouseId, otherSupplierId, ukRowId);

        (await RemoveRowAsync(uk, ukRowId, way)).ShouldBeNull();

        (await ReadStoredLinkAsync("warehouse", warehouseId, supplierId)).ShouldBe(globalId);
        (await ReadStoredLinkAsync("supplier", otherWarehouseId, otherSupplierId)).ShouldBe(globalId);
        foreach (var storeId in new[] { uk.Id, await GetDefaultStoreIdAsync() })
        {
            var orderId = await CreatePaidOrderAsync(storeId, warehouseId);
            (await SubmitAsync(orderId)).Success.ShouldBeTrue();
            (await ReadAsync(orderId)).FulfilmentProviderReference.ShouldBe(GlobalReference);
        }
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("use global settings")]
    public async Task RemovingTheLastRow_IsRefusedWhileAWarehouseOrSupplierUsesIt(string way)
    {
        var (uk, _, ukRowId) = await CreateStoresAsync(hasGlobalRow: false);
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        await StoreLinkAsync("warehouse", warehouseId, supplierId, ukRowId);
        await StoreLinkAsync("supplier", warehouseId, supplierId, ukRowId);

        var message = await RemoveRowAsync(uk, ukRowId, way);

        message.ShouldNotBeNull().ShouldContain("Shared warehouse");
        message.ShouldContain("Shared supplier");
        (await ReadStoredLinkAsync("warehouse", warehouseId, supplierId)).ShouldBe(ukRowId);

        await StoreLinkAsync("warehouse", warehouseId, supplierId, link: null);
        await StoreLinkAsync("supplier", warehouseId, supplierId, link: null);
        (await RemoveRowAsync(uk, ukRowId, way)).ShouldBeNull();
    }

    /// <summary>The other store still sends its orders from this warehouse.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RemovingARow_KeepsTheProviderForAStoreWithItsOwnAccount(bool isGlobalRow)
    {
        var (uk, globalId, ukRowId) = await CreateStoresAsync(hasGlobalRow: isGlobalRow);
        var de = await _harness.CreateStoreAsync("de");
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        if (isGlobalRow)
        {
            await StoreLinkAsync("warehouse", warehouseId, supplierId, globalId);
            (await _harness.UseFulfilmentManagerAsync(m => m.DeleteConfigurationAsync(globalId))).ShouldBeTrue();
        }
        else
        {
            var deRowId = await _harness.SeedRowAsync(de.Id, await _harness.CreateValuesAsync("DE"));
            await StoreLinkAsync("warehouse", warehouseId, supplierId, deRowId);
            (await RemoveRowAsync(de, deRowId, "delete")).ShouldBeNull();
        }

        (await ReadStoredLinkAsync("warehouse", warehouseId, supplierId)).ShouldBe(ukRowId);
        var orderId = await CreatePaidOrderAsync(uk.Id, warehouseId);
        (await SubmitAsync(orderId)).Success.ShouldBeTrue();
        (await ReadAsync(orderId)).FulfilmentProviderReference.ShouldBe(UkReference);
    }

    [Fact]
    public async Task OrderOfAStoreWithoutTheProvider_IsShownToStaff_AndSentOnceTheProviderIsSetUp()
    {
        var (_, _, ukRowId) = await CreateStoresAsync(hasGlobalRow: false);
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        await StoreLinkAsync("warehouse", warehouseId, supplierId, ukRowId);
        var orderId = await CreatePaidOrderAsync(await GetDefaultStoreIdAsync(), warehouseId);

        (await SubmitAsync(orderId)).Success.ShouldBeFalse();

        _calls.ShouldBeEmpty();
        var order = await ReadAsync(orderId);
        order.Status.ShouldBe(OrderStatus.ReadyToFulfill);
        order.FulfilmentProviderConfigurationId.ShouldBeNull();
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("not set up for the store of this order");
        order.FulfilmentRetryCount.ShouldBe(1);
        order.ExtendedData.ShouldNotContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);

        (await RetryAsync(orderId)).Success.ShouldBeFalse();
        (await ReadAsync(orderId)).FulfilmentRetryCount.ShouldBe(2, "one attempt counts once");

        await _harness.SeedRowAsync(null, await _harness.CreateValuesAsync("GLOBAL"));
        (await RetryAsync(orderId)).Success.ShouldBeTrue();
        var sent = await ReadAsync(orderId);
        sent.FulfilmentProviderReference.ShouldBe(GlobalReference);
        sent.FulfilmentErrorMessage.ShouldBeNull();
    }

    [Fact]
    public async Task OrderThatWaitedForAStoresOwnAccount_IsSentAfterTheAccountIsSwitchedOnAgain()
    {
        var (uk, globalId, ukRowId) = await CreateStoresAsync();
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        await StoreLinkAsync("warehouse", warehouseId, supplierId, globalId);
        await SwitchAsync(uk, ukRowId, isOn: false);
        var orderId = await CreatePaidOrderAsync(uk.Id, warehouseId);
        (await SubmitAsync(orderId)).Success.ShouldBeFalse();
        (await ReadAsync(orderId)).ExtendedData.ShouldContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);

        await RunWaitingOrdersAsync();
        _calls.ShouldBeEmpty();
        (await ReadAsync(orderId)).ExtendedData.ShouldContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);

        await SwitchAsync(uk, ukRowId, isOn: true);
        await RunWaitingOrdersAsync();
        await RunWaitingOrdersAsync();

        _calls.ShouldBe([UkReference]);
        var sent = await ReadAsync(orderId);
        sent.FulfilmentProviderReference.ShouldBe(UkReference);
        sent.ExtendedData.ShouldNotContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
    }

    [Fact]
    public async Task OrderThatWaitsForAProviderThatIsGone_IsShownToStaff()
    {
        var (uk, globalId, ukRowId) = await CreateStoresAsync();
        var (warehouseId, supplierId) = await CreateWarehouseAsync();
        await StoreLinkAsync("warehouse", warehouseId, supplierId, globalId);
        await SwitchAsync(uk, ukRowId, isOn: false);
        var orderId = await CreatePaidOrderAsync(uk.Id, warehouseId);
        await SubmitAsync(orderId);

        _package.Dispose(); // The package of the provider was removed from the site.
        await RunWaitingOrdersAsync();

        var order = await ReadAsync(orderId);
        order.ExtendedData.ShouldNotContainKey(FulfilmentSubmissionService.WaitingForEnabledProviderKey);
        order.FulfilmentErrorMessage.ShouldNotBeNull().ShouldContain("was not sent");
        (await RetryAsync(orderId)).Messages.ShouldNotContain(m => m.Message!.Contains("retryable state"));
    }

    private async Task<(MerchelloStore Uk, Guid GlobalId, Guid UkRowId)> CreateStoresAsync(bool hasGlobalRow = true, bool hasOwnAccount = true)
    {
        var uk = await _harness.CreateStoreAsync("uk");
        var globalId = hasGlobalRow ? await _harness.SeedRowAsync(null, new() { ["apiKey"] = GlobalReference }) : Guid.Empty;
        var ukRowId = await _harness.SeedRowAsync(uk.Id, hasOwnAccount ? new() { ["apiKey"] = UkReference } : null);
        return (uk, globalId, ukRowId);
    }

    private async Task<Guid> GetDefaultStoreIdAsync() =>
        (await _fixture.GetService<IMerchelloMultiStoreService>().GetDefaultStoreAsync())!.Id;

    private async Task<(Guid WarehouseId, Guid SupplierId)> CreateWarehouseAsync()
    {
        var data = _fixture.CreateDataBuilder();
        var supplier = data.CreateSupplier("Shared supplier");
        var warehouse = data.CreateWarehouse("Shared warehouse", supplier: supplier);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return (warehouse.Id, supplier.Id);
    }

    /// <summary>Saves the warehouse or supplier page while the store is selected. Null leaves the provider as it is.</summary>
    private async Task SaveLinkAsync(MerchelloStore store, string place, Guid warehouseId, Guid supplierId, Guid? link)
    {
        using var scope = _harness.Enter(store);
        if (place == "warehouse")
        {
            var saved = await _fixture.GetService<IWarehouseService>().UpdateWarehouse(
                new UpdateWarehouseParameters { WarehouseId = warehouseId, Name = "Shared warehouse", FulfilmentProviderConfigurationId = link });
            saved.Success.ShouldBeTrue();
        }
        else
        {
            var saved = await Suppliers().UpdateSupplierAsync(
                new UpdateSupplierParameters { SupplierId = supplierId, Name = "Shared supplier", DefaultFulfilmentProviderConfigurationId = link });
            saved.Success.ShouldBeTrue();
        }
    }

    private async Task StoreLinkAsync(string place, Guid warehouseId, Guid supplierId, Guid? link)
    {
        await using var db = _fixture.CreateDbContext();
        if (place == "warehouse")
        {
            (await db.Warehouses.SingleAsync(w => w.Id == warehouseId)).FulfilmentProviderConfigurationId = link;
        }
        else
        {
            (await db.Suppliers.SingleAsync(s => s.Id == supplierId)).DefaultFulfilmentProviderConfigurationId = link;
        }

        await db.SaveChangesAsync();
    }

    private async Task<Guid?> ReadStoredLinkAsync(string place, Guid warehouseId, Guid supplierId)
    {
        await using var db = _fixture.CreateDbContext();
        return place == "warehouse"
            ? (await db.Warehouses.AsNoTracking().SingleAsync(w => w.Id == warehouseId)).FulfilmentProviderConfigurationId
            : (await db.Suppliers.AsNoTracking().SingleAsync(s => s.Id == supplierId)).DefaultFulfilmentProviderConfigurationId;
    }

    private async Task<Guid?> ReadShownLinkAsync(string place, Guid warehouseId, Guid supplierId)
    {
        if (place == "warehouse")
        {
            return (await _fixture.GetService<IWarehouseService>().GetWarehouseDetailAsync(warehouseId))!.FulfilmentProviderConfigurationId;
        }

        var inList = (await Suppliers().GetSuppliersAsync()).Single(s => s.Id == supplierId);
        var single = (await Suppliers().GetSupplierByIdAsync(supplierId))!;
        inList.DefaultFulfilmentProviderConfiguration!.Id.ShouldBe(inList.DefaultFulfilmentProviderConfigurationId!.Value);
        single.DefaultFulfilmentProviderConfigurationId.ShouldBe(inList.DefaultFulfilmentProviderConfigurationId);
        return single.DefaultFulfilmentProviderConfigurationId;
    }

    private SupplierService Suppliers() => ActivatorUtilities.CreateInstance<SupplierService>(_fixture.ServiceProvider, new SupplierFactory());

    private Task<FulfilmentProviderOptionDto> GetOptionAsync() => _harness.UseFulfilmentManagerAsync(async m =>
        (await new FulfilmentProvidersApiController(m, Mock.Of<IFulfilmentService>(), Mock.Of<IFulfilmentSyncService>()).GetProviderOptions())
            .Single(o => o.ProviderKey == OtherPackageFulfilmentProvider.Alias));

    private async Task<Guid> CreatePaidOrderAsync(Guid storeId, Guid warehouseId)
    {
        var data = _fixture.CreateDataBuilder();
        var warehouse = await _fixture.DbContext.Warehouses.SingleAsync(w => w.Id == warehouseId);
        var invoice = data.CreateInvoice(total: 40m);
        invoice.StoreId = storeId;
        var order = data.CreateOrder(invoice, warehouse, data.CreateShippingOption(warehouse: warehouse), OrderStatus.ReadyToFulfill);
        order.StoreId = storeId;
        data.CreateLineItem(order, name: "Belt", amount: 40m);
        data.CreatePayment(invoice, amount: 40m);
        await data.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
        return order.Id;
    }

    private Task<Order> ReadAsync(Guid orderId) => _fixture.DbContext.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId);

    private Task<CrudResult<Order>> SubmitAsync(Guid orderId) => UseSubmissionsAsync((_, _, s) => s.SubmitOrderAsync(
        new SubmitFulfilmentOrderParameters
        {
            OrderId = orderId,
            Source = FulfilmentSubmissionSource.PaymentCreated,
            RequirePaidInvoice = true
        }));

    private Task<CrudResult<Order>> RetryAsync(Guid orderId) => UseSubmissionsAsync((_, _, s) => s.RetryOrderAsync(orderId));

    private async Task SwitchAsync(MerchelloStore store, Guid rowId, bool isOn)
    {
        using var scope = _harness.Enter(store);
        (await _harness.UseFulfilmentManagerAsync(m => m.SetProviderEnabledAsync(rowId, isOn))).ShouldBeTrue();
    }

    /// <summary>Returns the reason when the removal is refused.</summary>
    private async Task<string?> RemoveRowAsync(MerchelloStore store, Guid rowId, string way)
    {
        if (way == "delete")
        {
            using var scope = _harness.Enter(store);
            return await _harness.UseFulfilmentManagerAsync(async m =>
            {
                try
                {
                    (await m.DeleteConfigurationAsync(rowId)).ShouldBeTrue();
                    return null;
                }
                catch (FulfilmentAccountInUseException ex)
                {
                    return ex.Message;
                }
            });
        }

        return await _harness.UseServicesAsync(async services =>
        {
            var stores = ActivatorUtilities.CreateInstance<MerchelloMultiStoreService>(_fixture.ServiceProvider, services);
            var result = await stores.RevertProviderOverrideAsync(
                store.Id, ProviderConfigurationTypes.Fulfilment, OtherPackageFulfilmentProvider.Alias);
            return result.Success ? null : string.Join(" ", result.Messages.Select(m => m.Message));
        });
    }

    /// <summary>The job goes on after an error, so without this a failure only shows in what the order looks like.</summary>
    private Task RunWaitingOrdersAsync() => UseSubmissionsAsync(async (manager, fulfilment, submissions) =>
    {
        var warnings = new ConcurrentQueue<string>();
        await using var services = new ServiceCollection()
            .AddSingleton(_fixture.GetService<Umbraco.Cms.Persistence.EFCore.Scoping.IEFCoreScopeProvider<MerchelloDbContext>>())
            .AddSingleton<IFulfilmentService>(fulfilment)
            .AddSingleton<IFulfilmentSubmissionService>(submissions)
            .AddSingleton<Merchello.Core.Fulfilment.Providers.Interfaces.IFulfilmentProviderManager>(manager)
            .AddSingleton(_fixture.GetService<Merchello.Core.Payments.Services.Interfaces.IPaymentService>())
            .AddSingleton(_fixture.GetService<IStoreContext>())
            .AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>())
            .BuildServiceProvider();
        var job = new FulfilmentRetryJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new FulfilmentSettings()),
            Mock.Of<IRuntimeState>(),
            new RecordingWarningLogger<FulfilmentRetryJob>(warnings));
        await job.ProcessWaitingForEnabledProviderOrdersAsync(CancellationToken.None);
        warnings.ShouldBeEmpty();
        return true;
    });

    private Task<T> UseSubmissionsAsync<T>(Func<FulfilmentProviderManager, FulfilmentService, FulfilmentSubmissionService, Task<T>> action) =>
        _harness.UseFulfilmentManagerAsync(manager =>
        {
            var fulfilment = ActivatorUtilities.CreateInstance<FulfilmentService>(_fixture.ServiceProvider, manager);
            return action(manager, fulfilment, ActivatorUtilities.CreateInstance<FulfilmentSubmissionService>(_fixture.ServiceProvider, fulfilment));
        });
}
