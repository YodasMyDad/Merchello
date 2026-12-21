using System.Reflection;
using Merchello.Core;
using Merchello.Core.BackInStock.Factories;
using Merchello.Core.BackInStock.Models;
using Merchello.Core.BackInStock.Services;
using Merchello.Core.BackInStock.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Inventory;
using Merchello.Core.Notifications.Product;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Settings;

[Collection("Integration Tests")]
public class AuditBatchB21BackgroundJobResilienceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB21BackgroundJobResilienceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    [Fact]
    public async Task S01_04_ProductPublishingScheduleJob_Step3SqliteLockRetry_PreservesCommittedTransitionsAndSideEffects()
    {
        var builder = _fixture.CreateDataBuilder();
        var productType = builder.CreateProductType("General");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);

        var toPublish = builder.CreateProductRoot("Scheduled Publish B21", taxGroup, productType);
        toPublish.Status = ProductStatus.Draft;
        toPublish.PublishAtUtc = DateTime.UtcNow.AddMinutes(-5);

        var toArchive = builder.CreateProductRoot("Scheduled Archive B21", taxGroup, productType);
        toArchive.Status = ProductStatus.Active;
        toArchive.UnpublishAtUtc = DateTime.UtcNow.AddMinutes(-5);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        // Scope #1 = checkScope, Scope #2 = writeScope (commits transitions!), Scope #3 = Step 3 readScope (inject 1 SQLITE_BUSY!).
        var realScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var faultInjectingProvider = ScopeFaultInjectionProxy.Create(
            realScopeProvider,
            throwOnCreateScopeCallNumber: 3,
            exceptionFactory: () => new SqliteException("SQLite Error 5: 'database is locked'.", 5));

        var publishedNotifications = new List<ProductSavedNotification>();
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(x => x.PublishAsync(It.IsAny<ProductSavedNotification>(), It.IsAny<CancellationToken>()))
            .Callback((ProductSavedNotification n, CancellationToken _) => publishedNotifications.Add(n))
            .Returns(Task.CompletedTask);

        var searchMock = new Mock<IProductSearchService>();
        var cacheMock = new Mock<ICacheService>();

        var services = new ServiceCollection()
            .AddSingleton<IEFCoreScopeProvider<MerchelloDbContext>>(faultInjectingProvider)
            .AddSingleton(publisherMock.Object)
            .AddSingleton(searchMock.Object)
            .AddSingleton(cacheMock.Object)
            .BuildServiceProvider();

        var job = new ProductPublishingScheduleJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<IServerRoleAccessor>(),
            Mock.Of<ISeedDataInstallationState>(),
            NullLogger<ProductPublishingScheduleJob>.Instance);

        var changed = await job.ProcessScheduledTransitionsAsync(CancellationToken.None);

        changed.ShouldBe(2);
        publishedNotifications.Count.ShouldBe(2);
        publishedNotifications.ShouldContain(n => n.Product.Id == toPublish.Id && n.Product.Status == ProductStatus.Active);
        publishedNotifications.ShouldContain(n => n.Product.Id == toArchive.Id && n.Product.Status == ProductStatus.Archived);
        searchMock.Verify(x => x.IndexProductAsync(toPublish.Id, It.IsAny<CancellationToken>()), Times.Once);
        searchMock.Verify(x => x.RemoveProductAsync(toArchive.Id, It.IsAny<CancellationToken>()), Times.Once);
        cacheMock.Verify(x => x.RemoveByTagAsync(Constants.CacheTags.Catalog, It.IsAny<CancellationToken>()), Times.Once);
        cacheMock.Verify(x => x.RemoveByTagAsync(Constants.CacheTags.Search, It.IsAny<CancellationToken>()), Times.Once);
        cacheMock.Verify(x => x.RemoveByTagAsync(Constants.CacheTags.Sitemap, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task S01_05_BackInStockNotificationJob_PreClaimsStatusBeforeDispatch_NeverDuplicateEmailsOnPostDispatchFailure()
    {
        var builder = _fixture.CreateDataBuilder();
        var warehouse = builder.CreateWarehouse("Main WH", "US");
        var taxGroup = builder.CreateTaxGroup("Standard", 10m);
        var root = builder.CreateProductRoot("Restocked Mug", taxGroup);
        var variant = builder.CreateProduct("Restocked Mug - White", root, 20m);
        builder.AddWarehouseToProductRoot(root, warehouse);
        builder.CreateProductWarehouse(variant, warehouse, stock: 15, trackStock: true);
        await builder.SaveChangesAsync();

        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var subscriptionId = Guid.NewGuid();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.BackInStockSubscriptions.Add(new BackInStockSubscription
                {
                    Id = subscriptionId,
                    ProductRootId = root.Id,
                    ProductId = variant.Id,
                    Email = "buyer-b21@example.com",
                    NormalizedEmail = "buyer-b21@example.com",
                    Status = BackInStockSubscriptionStatus.Active,
                    UnsubscribeNonce = "nonce-b21",
                    DateCreatedUtc = DateTime.UtcNow.AddMinutes(-10)
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // Simulate a publisher where email delivery succeeds (sets EmailsQueued = 1) AND then a secondary
        // handler throws a SqliteException("database is locked", 5) — must NOT trigger duplicate emails!
        var publishCalls = 0;
        var statusSeenDuringPublish = BackInStockSubscriptionStatus.Active;
        var notifierMock = new Mock<IMerchelloNotificationPublisher>();
        notifierMock
            .Setup(n => n.PublishAsync(It.IsAny<BackInStockNotification>(), It.IsAny<CancellationToken>()))
            .Returns(async (BackInStockNotification notification, CancellationToken _) =>
            {
                publishCalls++;
                using (var checkScope = scopeProvider.CreateScope())
                {
                    statusSeenDuringPublish = await checkScope.ExecuteWithContextAsync(async db =>
                        await db.BackInStockSubscriptions.AsNoTracking()
                            .Where(s => s.Id == subscriptionId)
                            .Select(s => s.Status)
                            .FirstAsync());
                    checkScope.Complete();
                }

                notification.State["EmailsQueued"] = 1;
                throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
            });

        var bisService = new BackInStockService(
            scopeProvider,
            _fixture.GetService<BackInStockSubscriptionFactory>(),
            storeSettingsService,
            notifierMock.Object,
            _fixture.GetService<ICurrencyService>(),
            _fixture.GetService<IDataProtectionProvider>(),
            NullLogger<BackInStockService>.Instance);

        var services = new ServiceCollection()
            .AddSingleton<IBackInStockService>(bisService)
            .AddSingleton(_fixture.GetService<IMerchelloMultiStoreService>())
            .AddScoped<IStoreContext, StoreContext>()
            .BuildServiceProvider();

        var job = new BackInStockNotificationJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IBackInStockNotificationTrigger>(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<IServerRoleAccessor>(),
            Mock.Of<ISeedDataInstallationState>(),
            NullLogger<BackInStockNotificationJob>.Instance);

        // Run the job twice — subscriber must be emailed AT MOST ONCE and already Notified during publish!
        var firstNotified = await job.ProcessAllStoresAsync(CancellationToken.None);
        var secondNotified = await job.ProcessAllStoresAsync(CancellationToken.None);

        statusSeenDuringPublish.ShouldBe(BackInStockSubscriptionStatus.Notified);
        publishCalls.ShouldBe(1);
        firstNotified.ShouldBe(1);
        secondNotified.ShouldBe(0);

        using (var verifyScope = scopeProvider.CreateScope())
        {
            var sub = await verifyScope.ExecuteWithContextAsync(async db =>
                await db.BackInStockSubscriptions.AsNoTracking().FirstAsync(s => s.Id == subscriptionId));
            verifyScope.Complete();
            sub.Status.ShouldBe(BackInStockSubscriptionStatus.Notified);
            sub.NotificationAttempts.ShouldBe(1);
        }
    }

    [Fact]
    public async Task S01_08_MultiStoreBackgroundJobHelper_LogsWarningAndAbortsOnDiscoveryError_RetriesFallback_AndSetsIsMultiStoreActive()
    {
        // 1. Operational error during store discovery -> logs Warning and aborts (does NOT silently run only default store)
        var failingMultiStore = new Mock<IMerchelloMultiStoreService>();
        failingMultiStore
            .Setup(x => x.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Transient DB outage"));

        var warningLogger = new RecordingLogger();
        var failingServices = new ServiceCollection()
            .AddSingleton(failingMultiStore.Object)
            .AddScoped<IStoreContext, StoreContext>()
            .BuildServiceProvider();

        var fallbackInvokedOnError = false;
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            failingServices.GetRequiredService<IServiceScopeFactory>(),
            warningLogger,
            "DiscoveryFailureJob",
            (_, _, _) =>
            {
                fallbackInvokedOnError = true;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        fallbackInvokedOnError.ShouldBeFalse();
        warningLogger.Entries.ShouldContain(e => e.Level == LogLevel.Warning && e.Message.Contains("DiscoveryFailureJob"));

        // 2. Genuine 0-store single-store fallback retries transient SQLite lock
        var emptyMultiStore = new Mock<IMerchelloMultiStoreService>();
        emptyMultiStore
            .Setup(x => x.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var singleServices = new ServiceCollection()
            .AddSingleton(emptyMultiStore.Object)
            .AddScoped<IStoreContext, StoreContext>()
            .BuildServiceProvider();

        var singleAttempts = 0;
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            singleServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger.Instance,
            "SingleStoreRetryJob",
            (_, store, _) =>
            {
                store.ShouldBeNull();
                singleAttempts++;
                if (singleAttempts == 1)
                {
                    throw new SqliteException("SQLite Error 5: 'database is locked'.", 5);
                }

                return Task.CompletedTask;
            },
            CancellationToken.None);

        singleAttempts.ShouldBe(2);

        // 3. Multi-store iteration sets IsMultiStoreActive = true even for the default store
        var storeDefault = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true, IsActive = true };
        var storeEu = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "eu", IsDefault = false, IsActive = true };
        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore
            .Setup(x => x.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([storeDefault, storeEu]);

        var multiServices = new ServiceCollection()
            .AddSingleton(multiStore.Object)
            .AddScoped<IStoreContext, StoreContext>()
            .BuildServiceProvider();

        var multiStoreFlagsByKey = new Dictionary<string, bool>();
        await MultiStoreBackgroundJobHelper.ForEachActiveStoreAsync(
            multiServices.GetRequiredService<IServiceScopeFactory>(),
            NullLogger.Instance,
            "MultiStoreFlagJob",
            (sp, store, _) =>
            {
                var ctx = sp.GetRequiredService<IStoreContext>();
                multiStoreFlagsByKey[store!.StoreKey] = ctx.IsMultiStoreActive;
                return Task.CompletedTask;
            },
            CancellationToken.None);

        multiStoreFlagsByKey["default"].ShouldBeTrue();
        multiStoreFlagsByKey["eu"].ShouldBeTrue();
    }

    private sealed class RecordingLogger : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }

    public class ScopeFaultInjectionProxy : DispatchProxy
    {
        private IEFCoreScopeProvider<MerchelloDbContext> _inner = null!;
        private int _throwOnCallNumber;
        private Func<Exception> _exceptionFactory = null!;
        private int _createScopeCalls;

        public static IEFCoreScopeProvider<MerchelloDbContext> Create(
            IEFCoreScopeProvider<MerchelloDbContext> inner,
            int throwOnCreateScopeCallNumber,
            Func<Exception> exceptionFactory)
        {
            var proxy = Create<IEFCoreScopeProvider<MerchelloDbContext>, ScopeFaultInjectionProxy>();
            var impl = (ScopeFaultInjectionProxy)(object)proxy;
            impl._inner = inner;
            impl._throwOnCallNumber = throwOnCreateScopeCallNumber;
            impl._exceptionFactory = exceptionFactory;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IEFCoreScopeProvider<MerchelloDbContext>.CreateScope))
            {
                var callNum = Interlocked.Increment(ref _createScopeCalls);
                if (callNum == _throwOnCallNumber)
                {
                    throw _exceptionFactory();
                }
            }

            try
            {
                return targetMethod!.Invoke(_inner, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }
    }
}
