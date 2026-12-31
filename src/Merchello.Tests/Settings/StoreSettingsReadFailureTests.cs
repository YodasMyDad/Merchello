using Merchello.Core.Accounting.Models;
using Merchello.Core.Settings.Extensions;
using Merchello.Core.Settings.Models;
using Merchello.Tests.TestInfrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

/// <summary>
/// A store never goes on with the wrong currency or tax because its settings could not be read.
/// </summary>
[Collection("Integration Tests")]
public class StoreSettingsReadFailureTests : IClassFixture<ServiceTestFixture>
{
    private static readonly Func<Exception> Timeout = () => new TimeoutException("Execution Timeout Expired.");
    private static readonly Func<Exception> Locked = () => new SqliteException("SQLite Error 5: 'database is locked'.", 5);

    private readonly ServiceTestFixture _fixture;
    private readonly string _storeKey = $"store-{Guid.NewGuid():N}";
    private readonly FailingReadInterceptor _settingsTable = new("merchelloStores");

    public StoreSettingsReadFailureTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task SettingsReadBefore_AreUsedWhileTheDatabaseFails()
    {
        await SeedStoreAsync();
        var server = CreateServer();
        (await server.Service.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode.ShouldBe("GBP");

        await ExpireCacheAsync(server);
        _settingsTable.Error = Timeout;

        var runtime = await server.Service.GetRuntimeSettingsAsync();
        runtime.Merchello.StoreCurrencyCode.ShouldBe("GBP");
        runtime.Merchello.PricesIncludeTax.ShouldBeTrue();
        server.Service.GetRuntimeSettings().Merchello.StoreCurrencyCode.ShouldBe("GBP");
        server.Service.GetCachedOrReadRuntimeSettings().Merchello.StoreCurrencyCode.ShouldBe("GBP");
        (await server.Service.GetStoreConfigurationAsync()).Store.StoreCurrencyCode.ShouldBe("GBP");
    }

    [Fact]
    public async Task SettingsNeverRead_FailWithAClearErrorAndAreReadAgainAfterwards()
    {
        await SeedStoreAsync();
        var server = CreateServer();
        _settingsTable.Error = Timeout;

        var error = await Should.ThrowAsync<StoreSettingsUnavailableException>(() => server.Service.GetRuntimeSettingsAsync());
        error.Message.ShouldContain(_storeKey);
        error.GetBaseException().ShouldBeOfType<TimeoutException>();
        Should.Throw<StoreSettingsUnavailableException>(() => server.Service.GetRuntimeSettings());
        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => server.Service.GetStoreConfigurationAsync());
        server.Service.TryGetCachedRuntimeSettings().ShouldBeNull();

        _settingsTable.Error = null;
        (await server.Service.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode.ShouldBe("GBP");
    }

    [Fact]
    public async Task AnotherMissingTable_IsAFailureAndNotANewSite()
    {
        var server = CreateServer();
        _settingsTable.Error = () => new SqliteException("SQLite Error 1: 'no such table: merchelloWarehouses'.", 1);

        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => server.Service.GetRuntimeSettingsAsync());
    }

    [Fact]
    public async Task NewSiteWithoutSettings_StartsWithTheDefaultsFromAppSettings()
    {
        var runtime = await CreateServer().Service.GetRuntimeSettingsAsync();

        runtime.Merchello.StoreCurrencyCode.ShouldBe("USD");
        runtime.SetupCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task NewSiteWithoutSettings_KeepsRunningWhileTheDatabaseFails()
    {
        var server = CreateServer();
        await server.Service.GetRuntimeSettingsAsync();
        await ExpireCacheAsync(server);
        _settingsTable.Error = Timeout;

        (await server.Service.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode.ShouldBe("USD");
    }

    [Fact]
    public async Task ShortDatabaseLock_IsTriedAgain()
    {
        await SeedStoreAsync();
        var server = CreateServer();
        _settingsTable.Error = Locked;
        _settingsTable.Remaining = 2;

        (await server.Service.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode.ShouldBe("GBP");
        _settingsTable.Failures.ShouldBe(2);
    }

    [Fact]
    public async Task LongDatabaseLock_UsesTheSettingsReadBeforeOrFails()
    {
        await SeedStoreAsync();
        var warm = CreateServer();
        await warm.Service.GetRuntimeSettingsAsync();
        await ExpireCacheAsync(warm);
        _settingsTable.Error = Locked;

        (await warm.Service.GetRuntimeSettingsAsync()).Merchello.StoreCurrencyCode.ShouldBe("GBP");
        await Should.ThrowAsync<StoreSettingsUnavailableException>(() => CreateServer().Service.GetRuntimeSettingsAsync());
    }

    [Fact]
    public async Task AbortedRequest_IsCancelledInsteadOfGettingOtherSettings()
    {
        await SeedStoreAsync();
        using var aborted = new CancellationTokenSource();
        await aborted.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => CreateServer().Service.GetRuntimeSettingsAsync(aborted.Token));
    }

    [Fact]
    public async Task Currency_StaysLockedWhenTheInvoiceCheckFails()
    {
        await SeedStoreAsync();
        var invoices = new FailingReadInterceptor("merchelloInvoices") { Error = Timeout };
        var server = CreateServer(invoices);
        var configuration = await server.Service.GetStoreConfigurationAsync();
        configuration.Store.IsCurrencyLocked.ShouldBeTrue();

        configuration.Store.StoreCurrencyCode = "EUR";
        var result = await server.Service.SaveStoreConfigurationAsync(configuration);

        result.Success.ShouldBeFalse();
        result.Messages.Single().Message!.ShouldContain("currency cannot be changed");
    }

    [Fact]
    public async Task ReadThatBeganBeforeASave_DoesNotStayInTheCache()
    {
        await SeedStoreAsync();
        var gate = new PausedReadInterceptor("merchelloStores");
        var server = CreateServer(gate);
        var other = CreateServer();
        gate.PauseNext();
        var slowRead = Task.Run(() => server.Service.GetRuntimeSettingsAsync());
        await gate.Paused;

        var configuration = await other.Service.GetStoreConfigurationAsync();
        configuration.Store.PricesIncludeTax = false;
        (await other.Service.SaveStoreConfigurationAsync(configuration)).Success.ShouldBeTrue();
        gate.Resume();
        await slowRead;

        (await server.Service.GetRuntimeSettingsAsync()).Merchello.PricesIncludeTax.ShouldBeFalse();
        server.Service.TryGetCachedRuntimeSettings()!.Merchello.PricesIncludeTax.ShouldBeFalse();
    }

    private StoreSettingsTestServer CreateServer(params IInterceptor[] interceptors) =>
        new(_fixture, _storeKey, [_settingsTable, .. interceptors]);

    private static async Task ExpireCacheAsync(StoreSettingsTestServer server)
    {
        await server.Cache.RemoveByTagAsync(Merchello.Core.Constants.CacheTags.StoreSettings);
        Merchello.Core.Settings.Services.MerchelloStoreSettingsService.ClearRuntimeSnapshotCache();
    }

    private async Task SeedStoreAsync()
    {
        _fixture.DbContext.MerchelloStores.Add(new MerchelloStore
        {
            StoreKey = _storeKey,
            DisplayName = "UK",
            StoreName = "UK",
            StoreCurrencyCode = "GBP",
            PricesIncludeTax = true,
            SetupCompleted = true
        });
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();
    }
}
