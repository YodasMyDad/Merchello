using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.DataSync;

/// <summary>
/// The presets table has no store column: the store is in the stored name. The preset actions rely on this and do not
/// ask for permission over every store.
/// </summary>
[Collection("Integration Tests")]
public class MappingPresetStoreOwnershipTests
{
    private readonly ServiceTestFixture _fixture;

    public MappingPresetStoreOwnershipTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PresetOfAnotherStore_CannotBeSeenOverwrittenOrDeleted(bool ownerIsDefaultStore)
    {
        var service = _fixture.GetService<IDataSyncService>();
        var storeContext = _fixture.GetService<IStoreContext>();
        var stores = _fixture.GetService<IMerchelloMultiStoreService>();
        await stores.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await stores.GetDefaultStoreAsync())!;
        var secondStore = (await stores.CreateStoreAsync(new CreateStoreParameters { StoreKey = "preset-b", DisplayName = "B" })).ResultObject!;
        var (owner, other) = ownerIsDefaultStore ? (defaultStore, secondStore) : (secondStore, defaultStore);

        Guid presetId;
        using (Enter(owner))
        {
            presetId = (await service.SaveMappingPresetAsync(CreatePreset("shopify"))).ResultObject!.Id;
        }

        using (Enter(other))
        {
            (await service.GetMappingPresetsAsync(DataSyncEntityType.Products)).ShouldBeEmpty();
            (await service.SaveMappingPresetAsync(CreatePreset("woocommerce"))).ResultObject!.Id.ShouldNotBe(presetId);
            (await service.DeleteMappingPresetAsync(presetId)).Success.ShouldBeFalse();
        }

        using (Enter(owner))
        {
            var preset = (await service.GetMappingPresetsAsync(DataSyncEntityType.Products)).ShouldHaveSingleItem();
            preset.Id.ShouldBe(presetId);
            preset.SourceAdapterAlias.ShouldBe("shopify");
        }

        IDisposable Enter(MerchelloStore store) => storeContext.BeginScope(store.Id, store.StoreKey, store.IsDefault, isMultiStoreActive: true);
    }

    private static SaveDataSyncMappingPresetDto CreatePreset(string adapter) => new()
    {
        Name = "Weekly import",
        EntityType = DataSyncEntityType.Products,
        SourceAdapterAlias = adapter,
        ColumnMappings = []
    };
}
