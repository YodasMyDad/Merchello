using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Tests.TestInfrastructure;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

[Collection("Integration Tests")]
public class B24ReviewStaleSettingsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly string _storeKey = $"store-{Guid.NewGuid():N}";

    public B24ReviewStaleSettingsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.DbContext.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = _storeKey, DisplayName = "UK", StoreName = "UK", StoreCurrencyCode = "GBP", SetupCompleted = true
        });
        _fixture.DbContext.SaveChanges();
        _fixture.DbContext.ChangeTracker.Clear();
    }

    /// <summary>The database is fine. Another server saved, and this server was told so.</summary>
    [Fact]
    public async Task SyncRead_AfterAnotherServerSaved_UsesTheNewSettings()
    {
        var server = new StoreSettingsTestServer(_fixture, _storeKey);
        (await server.Service.GetRuntimeSettingsAsync()).Merchello.PricesIncludeTax.ShouldBeFalse();

        var other = new StoreSettingsTestServer(_fixture, _storeKey);
        var configuration = await other.Service.GetStoreConfigurationAsync();
        configuration.Store.PricesIncludeTax = true;
        (await other.Service.SaveStoreConfigurationAsync(configuration)).Success.ShouldBeTrue();
        await server.Cache.RemoveByTagAsync(Merchello.Core.Constants.CacheTags.StoreSettings);
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();

        server.Service.GetCachedOrReadRuntimeSettings().Merchello.PricesIncludeTax.ShouldBeTrue();
    }

    /// <summary>One change of any store must not make each parallel request read the database again and again.</summary>
    [Fact]
    public async Task ManyRequestsAfterAChange_ReadTheDatabaseOnlyAFewTimes()
    {
        var counter = new CountingInterceptor();
        var server = new StoreSettingsTestServer(_fixture, _storeKey, counter);
        await server.Service.GetRuntimeSettingsAsync();
        counter.Count = 0;
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache("another-store");
        MerchelloStoreSettingsService.ClearRuntimeSnapshotCache(_storeKey);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(_ => Task.Run(() => server.Service.GetRuntimeSettingsAsync())));
        counter.Count.ShouldBeLessThan(30);
    }

    private sealed class CountingInterceptor : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public int Count;
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("merchelloStores")) Interlocked.Increment(ref Count);
            return ValueTask.FromResult(result);
        }
    }
}
