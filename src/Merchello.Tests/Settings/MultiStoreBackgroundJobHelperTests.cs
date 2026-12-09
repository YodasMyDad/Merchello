using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Xunit;

namespace Merchello.Tests.Settings;

public class MultiStoreBackgroundJobHelperTests
{
    [Fact]
    public async Task ForEachActiveStoreAsync_TransientSqliteLockInStoreCallback_RetriesWithFreshScopeAndSucceeds()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "us", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "eu", IsDefault = false, IsActive = true };

        var multiStoreServiceMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreServiceMock
            .Setup(x => x.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MerchelloStore> { storeA, storeB });

        var services = new ServiceCollection();
        services.AddSingleton(multiStoreServiceMock.Object);
        services.AddScoped<IStoreContext, StoreContext>();
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var attemptsByStore = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var completedStores = new List<string>();
        var distinctServiceProviders = new HashSet<IServiceProvider>();

        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            scopeFactory,
            NullLogger.Instance,
            "TestSqliteRetryJob",
            (sp, store, _) =>
            {
                store.ShouldNotBeNull();
                distinctServiceProviders.Add(sp);
                var storeContext = sp.GetRequiredService<IStoreContext>();
                storeContext.CurrentStoreKey.ShouldBe(store!.StoreKey);

                var attempt = attemptsByStore.GetValueOrDefault(store.StoreKey) + 1;
                attemptsByStore[store.StoreKey] = attempt;

                if (store.StoreKey == "us" && attempt == 1)
                {
                    throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
                }

                completedStores.Add(store.StoreKey);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        attemptsByStore["us"].ShouldBe(2);
        attemptsByStore["eu"].ShouldBe(1);
        completedStores.ShouldBe(new[] { "us", "eu" });
        distinctServiceProviders.Count.ShouldBe(3);
    }

    [Fact]
    public async Task ForEachActiveStoreAsync_NonSqliteExceptionInOneStore_DoesNotRetryAndIsolatesOtherStores()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "us", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "eu", IsDefault = false, IsActive = true };

        var multiStoreServiceMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreServiceMock
            .Setup(x => x.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<MerchelloStore> { storeA, storeB });

        var services = new ServiceCollection();
        services.AddSingleton(multiStoreServiceMock.Object);
        services.AddScoped<IStoreContext, StoreContext>();
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var attemptsByStore = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var completedStores = new List<string>();

        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            scopeFactory,
            NullLogger.Instance,
            "TestFaultIsolationJob",
            (_, store, _) =>
            {
                var key = store!.StoreKey;
                attemptsByStore[key] = attemptsByStore.GetValueOrDefault(key) + 1;

                if (key == "us")
                {
                    throw new InvalidOperationException("Non-transient store failure");
                }

                completedStores.Add(key);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        attemptsByStore["us"].ShouldBe(1);
        attemptsByStore["eu"].ShouldBe(1);
        completedStores.ShouldBe(new[] { "eu" });
    }

    [Fact]
    public async Task ForEachActiveStoreAsync_TransientSqliteLockDuringStoreDiscovery_RetriesAndRunsAllActiveStores()
    {
        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "us", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "eu", IsDefault = false, IsActive = true };

        var discoveryAttempts = 0;
        var multiStoreServiceMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreServiceMock
            .Setup(x => x.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                discoveryAttempts++;
                if (discoveryAttempts == 1)
                {
                    throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
                }

                return new List<MerchelloStore> { storeA, storeB };
            });

        var services = new ServiceCollection();
        services.AddSingleton(multiStoreServiceMock.Object);
        services.AddScoped<IStoreContext, StoreContext>();
        using var provider = services.BuildServiceProvider();
        var scopeFactory = provider.GetRequiredService<IServiceScopeFactory>();

        var completedStores = new List<string>();

        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            scopeFactory,
            NullLogger.Instance,
            "TestDiscoveryRetryJob",
            (_, store, _) =>
            {
                completedStores.Add(store!.StoreKey);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        discoveryAttempts.ShouldBe(2);
        completedStores.ShouldBe(new[] { "us", "eu" });
    }
}
