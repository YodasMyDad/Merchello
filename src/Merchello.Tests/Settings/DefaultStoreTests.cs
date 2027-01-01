using System.Text.Json;
using Merchello.Core.Payments.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Factories;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// The store that an administrator chose as the default stays the only default store, whatever is saved afterwards.
/// </summary>
[Collection("Integration Tests")]
public class DefaultStoreTests : IClassFixture<ServiceTestFixture>
{
    private const string UnknownHost = "somewhere.example";

    private readonly ServiceTestFixture _fixture;
    private readonly MerchelloMultiStoreService _stores;
    private readonly MerchelloStore _first = NewStore("default", isDefault: true, sortOrder: 0);
    private readonly MerchelloStore _uk = NewStore("uk", isDefault: false, sortOrder: 1);

    public DefaultStoreTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.DbContext.MerchelloStores.AddRange(_first, _uk);
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
        _stores = new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(_fixture),
            new MerchelloStoreFactory(),
            new StoreSettingsTestServer(_fixture, "unused").Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance);
    }

    [Fact]
    public async Task SavingASettingOfTheOldDefaultStore_LeavesTheChosenOneAlone()
    {
        await ShouldSucceed(MakeDefaultAsync(_uk));

        await ShouldSucceed(SettingsOf(_first).ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            Changes = [new StoreSettingChangeDto { Field = "store.phone", Value = JsonSerializer.SerializeToElement("0123") }]
        }));

        (await LoadStoreAsync(_first)).StorePhone.ShouldBe("0123");
        await ShouldHaveOneDefaultAsync(_uk);
    }

    [Fact]
    public async Task ReplacingAllSettingsOfTheOldDefaultStore_LeavesTheChosenOneAlone()
    {
        await ShouldSucceed(MakeDefaultAsync(_uk));

        var settings = SettingsOf(_first);
        var configuration = await settings.GetStoreConfigurationAsync();
        configuration.Store.Phone = "0123";
        await ShouldSucceed(settings.SaveStoreConfigurationAsync(configuration));

        (await LoadStoreAsync(_first)).StorePhone.ShouldBe("0123");
        await ShouldHaveOneDefaultAsync(_uk);
    }

    [Fact]
    public async Task SettingsSavedForAStoreRowThatIsMissing_DoNotAddASecondDefault()
    {
        await ShouldSucceed(MakeDefaultAsync(_uk));
        await _fixture.DbContext.MerchelloStores.Where(s => s.Id == _first.Id).ExecuteDeleteAsync();

        await ShouldSucceed(SettingsOf(_first).ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            Changes = [new StoreSettingChangeDto { Field = "store.phone", Value = JsonSerializer.SerializeToElement("0123") }]
        }));

        (await _fixture.DbContext.MerchelloStores.AsNoTracking().CountAsync()).ShouldBe(2);
        await ShouldHaveOneDefaultAsync(_uk);
    }

    [Fact]
    public async Task SavingASettingWithoutAnyDefaultStore_MakesTheFirstStoreTheDefault()
    {
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, false));

        await ShouldSucceed(SettingsOf(_first).ChangeStoreConfigurationAsync(new ChangeStoreConfigurationParameters
        {
            Changes = [new StoreSettingChangeDto { Field = "store.phone", Value = JsonSerializer.SerializeToElement("0123") }]
        }));

        await ShouldHaveOneDefaultAsync(_first);
    }

    [Theory]
    [InlineData("default")]
    [InlineData("uk")]
    public async Task ChoosingTheDefaultAgain_RepairsAShopWithTwo(string storeKey)
    {
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, true));
        var chosen = storeKey == _uk.StoreKey ? _uk : _first;

        await ShouldSucceed(MakeDefaultAsync(chosen));

        await ShouldHaveOneDefaultAsync(chosen);
    }

    [Fact]
    public async Task SavingOtherDetailsOfADefaultStore_DoesNotChooseBetweenTwo()
    {
        await _fixture.DbContext.MerchelloStores.ExecuteUpdateAsync(s => s.SetProperty(x => x.IsDefault, true));

        await ShouldSucceed(_stores.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = _uk.Id,
            Changes = [new StoreSettingChangeDto { Field = "displayName", Value = JsonSerializer.SerializeToElement("UK shop") }],
            CanChangeAdministratorFields = false
        }));

        (await _fixture.DbContext.MerchelloStores.AsNoTracking().CountAsync(s => s.IsDefault)).ShouldBe(2);
    }

    /// <summary>
    /// The default store uses the global provider accounts, so a store with its own would suddenly take payments on others.
    /// </summary>
    [Fact]
    public async Task StoreWithItsOwnProviderAccounts_CannotBecomeTheDefault_UntilTheyAreReverted()
    {
        await AddProvidersAsync((null, "stripe", "Stripe"), (_uk.Id, "stripe", "Stripe"), (_uk.Id, "royal-mail", "royal-mail"));

        var refused = await MakeDefaultAsync(_uk);

        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("(Royal Mail, Stripe)");
        await ShouldHaveOneDefaultAsync(_first);
        (await _stores.GetStoreProviderOverridesAsync(_uk.Id)).ShouldAllBe(p => p.HasStoreOverride && !p.IsStoreOverrideUnused);

        await _fixture.DbContext.ProviderConfigurations.Where(c => c.StoreId == _uk.Id).ExecuteDeleteAsync();
        await ShouldSucceed(MakeDefaultAsync(_uk));
        await ShouldHaveOneDefaultAsync(_uk);
    }

    /// <summary>Earlier versions let such a store become the default. It must not go back to its old accounts unnoticed.</summary>
    [Fact]
    public async Task DefaultStoreWithUnusedAccounts_IsShownWithTheGlobalOnes_AndStaysTheDefaultUntilTheyAreReverted()
    {
        await AddProvidersAsync((null, "stripe", "Shop account"), (_first.Id, "stripe", "Old account"), (_first.Id, "klarna", "Klarna"));

        var shown = await _stores.GetStoreProviderOverridesAsync(_first.Id);

        shown.Select(p => (p.ProviderKey, p.DisplayName, p.HasStoreOverride, p.IsStoreOverrideUnused, p.EffectiveIsEnabled))
            .ShouldBe([("klarna", "Klarna", true, true, false), ("stripe", "Shop account", true, true, true)]);
        var refused = await MakeDefaultAsync(_uk);
        refused.Success.ShouldBeFalse();
        refused.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("Provider Overrides tab of '" + _first.DisplayName + "'");
        await ShouldHaveOneDefaultAsync(_first);
        // Nothing changes for a store that is the default already
        await ShouldSucceed(MakeDefaultAsync(_first));
    }

    private async Task AddProvidersAsync(params (Guid? StoreId, string Key, string Name)[] providers)
    {
        _fixture.DbContext.ProviderConfigurations.AddRange(providers.Select(p => new PaymentProviderSetting
        {
            StoreId = p.StoreId,
            ProviderAlias = p.Key,
            DisplayName = p.Name,
            IsEnabled = true
        }));
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    private Task<CrudResult<MerchelloStore>> MakeDefaultAsync(MerchelloStore store) =>
        _stores.ChangeStoreMetadataAsync(new ChangeStoreMetadataParameters
        {
            StoreId = store.Id,
            Changes = [new StoreSettingChangeDto { Field = "isDefault", Value = JsonSerializer.SerializeToElement(true) }],
            CanChangeAdministratorFields = true
        });

    private MerchelloStoreSettingsService SettingsOf(MerchelloStore store) => new StoreSettingsTestServer(_fixture, store.StoreKey).Service;

    private async Task ShouldHaveOneDefaultAsync(MerchelloStore expected)
    {
        var defaults = await _fixture.DbContext.MerchelloStores.AsNoTracking().Where(s => s.IsDefault).Select(s => s.StoreKey).ToListAsync();
        defaults.ShouldBe([expected.StoreKey]);

        // A new service with an empty cache, as on another server
        var (store, _) = await new MerchelloMultiStoreService(
            InterceptedScopeProviderFactory.Create(_fixture),
            new MerchelloStoreFactory(),
            new StoreSettingsTestServer(_fixture, "unused").Cache,
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(x => x.CurrentValue == new MerchelloSettings()),
            NullLogger<MerchelloMultiStoreService>.Instance).ResolveStoreAsync(null, null, UnknownHost, "/");
        store!.StoreKey.ShouldBe(expected.StoreKey);
    }

    private Task<MerchelloStore> LoadStoreAsync(MerchelloStore store) =>
        _fixture.DbContext.MerchelloStores.AsNoTracking().SingleAsync(s => s.Id == store.Id);

    private static async Task ShouldSucceed<T>(Task<CrudResult<T>> save)
    {
        var result = await save;
        result.Success.ShouldBeTrue(string.Join("; ", result.Messages.Select(m => m.Message)));
    }

    private static MerchelloStore NewStore(string key, bool isDefault, int sortOrder)
    {
        var store = new MerchelloStoreFactory().CreateStore(key, key, "GBP", "GB", isDefault: isDefault, sortOrder: sortOrder);
        store.SetupCompleted = true;
        return store;
    }
}
