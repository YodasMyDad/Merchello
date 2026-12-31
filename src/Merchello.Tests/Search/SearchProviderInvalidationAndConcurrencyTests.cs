using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Handlers;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Search.Models;
using Merchello.Core.Search.Providers;
using Merchello.Core.Search.Providers.BuiltIn;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services;
using Merchello.Core.Shared.Reflection;
using Merchello.Testing.Host;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Sync;
using Xunit;

namespace Merchello.Tests.Search;

/// <summary>Not at the same time as other tests: some of these change the list of assemblies for the whole process.</summary>
[Collection("Integration Tests")]
public class SearchProviderInvalidationAndConcurrencyTests
{
    [Fact]
    public void ProviderCacheInvalidationHandler_IgnoresSearchTag_RefreshesOnProviderTagsAndClearAll()
    {
        var managerMock = new Mock<ISearchProviderManager>();
        var handler = new MerchelloProviderCacheInvalidationHandler(managerMock.Object);

        // Product index updates broadcast CacheTags.Search and CacheTags.Catalog -> MUST NOT tear down SearchProviderManager
        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = Constants.CacheTags.Search } },
            MessageType.RefreshByPayload));
        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = Constants.CacheTags.Catalog } },
            MessageType.RefreshByPayload));

        managerMock.Verify(m => m.RefreshCache(), Times.Never);

        // Provider configuration updates ("search-providers", "providers", or ClearAll) MUST refresh SearchProviderManager
        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = SearchProviderManager.SearchProvidersCacheTag } },
            MessageType.RefreshByPayload));
        managerMock.Verify(m => m.RefreshCache(), Times.Once);

        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = "providers" } },
            MessageType.RefreshByPayload));
        managerMock.Verify(m => m.RefreshCache(), Times.Exactly(2));

        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { ClearAll = true } },
            MessageType.RefreshAll));
        managerMock.Verify(m => m.RefreshCache(), Times.Exactly(3));
    }

    [Fact]
    public async Task SearchProviderManager_ConcurrentRefreshCacheAndReads_IsSnapshotSafeAndDisposesOldProviders()
    {
        using var host = new InMemoryMerchelloTestHost();
        var services = new ServiceCollection();
        services.AddSingleton(host.ScopeProvider);
        using var serviceProvider = services.BuildServiceProvider();

        var trackingScopeFactory = new TrackingServiceScopeFactory(
            serviceProvider.GetRequiredService<IServiceScopeFactory>());
        var extensionManager = new ExtensionManager(trackingScopeFactory);
        var cacheMock = new Mock<ICacheService>();

        using var manager = new SearchProviderManager(
            extensionManager,
            trackingScopeFactory,
            host.ScopeProvider,
            NullLogger<SearchProviderManager>.Instance,
            cacheService: cacheMock.Object);

        // Activate Lucene and verify provider-settings change broadcasts SearchProvidersCacheTag
        (await manager.SetActiveProviderAsync(LuceneSearchProvider.ProviderKey)).ShouldBeTrue();
        cacheMock.Verify(
            c => c.RemoveByTagAsync(SearchProviderManager.SearchProvidersCacheTag, It.IsAny<CancellationToken>()),
            Times.Once);

        var beforeProvider = (LuceneSearchProvider)await manager.GetActiveProviderAsync();
        beforeProvider.IsDisposed.ShouldBeFalse();

        // RefreshCache disposes the replaced IDisposable provider AND its scope
        manager.RefreshCache();
        beforeProvider.IsDisposed.ShouldBeTrue();
        trackingScopeFactory.DisposedScopeCount.ShouldBeGreaterThanOrEqualTo(1);

        var afterProvider = (LuceneSearchProvider)await manager.GetActiveProviderAsync();
        afterProvider.ShouldNotBeSameAs(beforeProvider);
        afterProvider.IsDisposed.ShouldBeFalse();

        // Concurrent readers racing with repeated RefreshCache calls must NEVER throw NullReferenceException
        var readerTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
            {
                var active = await manager.GetActiveProviderAsync();
                active.ShouldNotBeNull();
                var list = await manager.GetProvidersAsync();
                list.Count.ShouldBeGreaterThanOrEqualTo(2);
            }
        }));

        var refresherTask = Task.Run(async () =>
        {
            for (var i = 0; i < 15; i++)
            {
                manager.RefreshCache();
                await Task.Delay(2);
            }
        });

        await Task.WhenAll(readerTasks.Append(refresherTask));

        // Verify ProductSearchService.IndexProductAsync does NOT broadcast SearchProvidersCacheTag
        var indexCacheMock = new Mock<ICacheService>();
        var productSearchService = new ProductSearchService(manager, indexCacheMock.Object);
        await productSearchService.IndexProductAsync(Guid.NewGuid());
        indexCacheMock.Verify(
            c => c.RemoveByTagAsync(SearchProviderManager.SearchProvidersCacheTag, It.IsAny<CancellationToken>()),
            Times.Never);
        indexCacheMock.Verify(
            c => c.RemoveByTagAsync(Constants.CacheTags.Search, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task LuceneSearchProvider_ConcurrentColdSearches_SingleFlightRebuildsIndexOnce()
    {
        using var host = new InMemoryMerchelloTestHost();
        await host.SeedAsync(db =>
        {
            var taxGroup = new TaxGroup { Id = Guid.NewGuid(), Name = "Standard", TaxPercentage = 20m };
            var productType = new ProductType { Id = Guid.NewGuid(), Name = "Footwear", Alias = "footwear" };
            db.TaxGroups.Add(taxGroup);
            db.ProductTypes.Add(productType);

            for (var i = 1; i <= 3; i++)
            {
                var rootId = Guid.NewGuid();
                var root = new ProductRoot
                {
                    Id = rootId,
                    RootName = $"Merino Trail Runner {i}",
                    TaxGroupId = taxGroup.Id,
                    ProductTypeId = productType.Id,
                    Status = ProductStatus.Active
                };
                db.RootProducts.Add(root);
                db.Products.Add(new Product
                {
                    Id = Guid.NewGuid(),
                    ProductRootId = rootId,
                    Name = $"Merino Trail Runner {i} Standard",
                    Sku = $"MER-{i:00}",
                    Price = 100m + i,
                    Default = true,
                    AvailableForPurchase = true,
                    CanPurchase = true
                });
            }

            return Task.CompletedTask;
        });

        using var lucene = new LuceneSearchProvider(host.ScopeProvider);
        lucene.RebuildCount.ShouldBe(0);

        // Launch concurrent cold-start searches; single-flight semaphore ensures only ONE full rebuild executes
        var searchTasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => lucene.SearchAsync(new SearchQuery { Query = "Merino" })))
            .ToArray();

        var results = await Task.WhenAll(searchTasks);

        lucene.RebuildCount.ShouldBe(1);
        results.ShouldAllBe(r => r.TotalCount == 3);

        // Dispose must be idempotent
        lucene.Dispose();
        lucene.Dispose();
        lucene.IsDisposed.ShouldBeTrue();
    }

    [Fact]
    public async Task S02_04_RefreshCacheAndDispose_DoNotBlockOnInFlightConfigureAsync_AndDisposeStaleProviders()
    {
        var originalAssemblies = AssemblyManager.Assemblies.ToArray();
        try
        {
            AssemblyManager.SetAssemblies(
                originalAssemblies
                    .Concat([typeof(DelayedConfigureSearchProvider).Assembly])
                    .Where(a => a != null)
                    .Distinct()
                    .ToArray());

            using var host = new InMemoryMerchelloTestHost();
            var services = new ServiceCollection();
            services.AddSingleton(host.ScopeProvider);
            using var serviceProvider = services.BuildServiceProvider();

            var trackingScopeFactory = new TrackingServiceScopeFactory(
                serviceProvider.GetRequiredService<IServiceScopeFactory>());
            var extensionManager = new ExtensionManager(trackingScopeFactory);

            using var manager = new SearchProviderManager(
                extensionManager,
                trackingScopeFactory,
                host.ScopeProvider,
                NullLogger<SearchProviderManager>.Instance);

            var enteredFirstConfigure = new TaskCompletionSource<DelayedConfigureSearchProvider>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstConfigure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var configureCalls = 0;

            DelayedConfigureSearchProvider.ConfigureGate.Value = async provider =>
            {
                if (Interlocked.Increment(ref configureCalls) == 1)
                {
                    enteredFirstConfigure.TrySetResult(provider);
                    await releaseFirstConfigure.Task;
                }
            };

            // Start initial load; it will pause inside DelayedConfigureSearchProvider.ConfigureAsync.
            var loadTask = manager.GetProvidersAsync();
            var staleProvider = await enteredFirstConfigure.Task.WaitAsync(TimeSpan.FromSeconds(30));

            // RefreshCache must return promptly without blocking on in-flight ConfigureAsync I/O.
            await Task.Run(() => manager.RefreshCache()).WaitAsync(TimeSpan.FromSeconds(30));

            // Release the stale ConfigureAsync call; EnsureLoadedAsync must dispose the stale snapshot and reload.
            releaseFirstConfigure.TrySetResult();
            var providers = await loadTask.WaitAsync(TimeSpan.FromSeconds(30));

            providers.ShouldContain(p => p.Key == DelayedConfigureSearchProvider.ProviderKey);
            staleProvider.IsDisposed.ShouldBeTrue();
            trackingScopeFactory.DisposedScopeCount.ShouldBeGreaterThanOrEqualTo(1);
            configureCalls.ShouldBeGreaterThanOrEqualTo(2);

            // Also verify Dispose() does not block on in-flight ConfigureAsync and disposes the orphaned candidate cleanly.
            var enteredDisposeConfigure = new TaskCompletionSource<DelayedConfigureSearchProvider>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseDisposeConfigure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var disposePhaseCalls = 0;

            DelayedConfigureSearchProvider.ConfigureGate.Value = async provider =>
            {
                if (Interlocked.Increment(ref disposePhaseCalls) == 1)
                {
                    enteredDisposeConfigure.TrySetResult(provider);
                    await releaseDisposeConfigure.Task;
                }
            };

            manager.RefreshCache();
            var loadDuringDispose = manager.GetProvidersAsync();
            var orphanedProvider = await enteredDisposeConfigure.Task.WaitAsync(TimeSpan.FromSeconds(30));

            await Task.Run(() => manager.Dispose()).WaitAsync(TimeSpan.FromSeconds(30));
            releaseDisposeConfigure.TrySetResult();

            await Should.ThrowAsync<ObjectDisposedException>(async () =>
                await loadDuringDispose.WaitAsync(TimeSpan.FromSeconds(30)));
            orphanedProvider.IsDisposed.ShouldBeTrue();
        }
        finally
        {
            DelayedConfigureSearchProvider.ConfigureGate.Value = null;
            AssemblyManager.SetAssemblies(originalAssemblies);
        }
    }

    private sealed class TrackingServiceScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _disposedScopeCount;
        public int DisposedScopeCount => Volatile.Read(ref _disposedScopeCount);

        public IServiceScope CreateScope() => new TrackingScope(inner.CreateScope(), () => Interlocked.Increment(ref _disposedScopeCount));

        private sealed class TrackingScope(IServiceScope innerScope, Action onDisposed) : IServiceScope
        {
            private int _disposed;
            public IServiceProvider ServiceProvider => innerScope.ServiceProvider;

            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    innerScope.Dispose();
                    onDisposed();
                }
            }
        }
    }
}
