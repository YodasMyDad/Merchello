using Merchello.Core;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Handlers;
using Merchello.Core.Caching.Refreshers;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Email;
using Merchello.Core.ExchangeRates.Models;
using Merchello.Core.ExchangeRates.Providers;
using Merchello.Core.ExchangeRates.Providers.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Notifications.Product;
using Merchello.Core.ProductFeeds.Dtos;
using Merchello.Core.ProductFeeds.Models;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Products.Services;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Search.Providers.Interfaces;
using Merchello.Core.Search.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Models;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Tax.Providers.Models;
using Merchello.Middleware;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Sync;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Caching;

[Collection("Integration Tests")]
public class AuditBatchB36CacheProvidersJobsAndGadTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB36CacheProvidersJobsAndGadTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    private static IOptionsMonitor<T> MonitorOf<T>(T value)
    {
        var mock = new Mock<IOptionsMonitor<T>>();
        mock.SetupGet(x => x.CurrentValue).Returns(value);
        return mock.Object;
    }

    [Fact]
    public async Task S01_08_ProviderCacheInvalidationHandler_ClearsRuntimeSettingsSnapshotAndSigningKeys()
    {
        var multiStore = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStore.EnsureDefaultStoreExistsAsync();

        var cacheMock = new Mock<ICacheService>();
        cacheMock.Setup(x => x.GetOrCreateAsync(
                It.IsAny<string>(),
                It.IsAny<Func<CancellationToken, Task<MerchelloStore>>>(),
                It.IsAny<TimeSpan?>(),
                It.IsAny<IEnumerable<string>?>(),
                It.IsAny<CancellationToken>()))
            .Returns((string _, Func<CancellationToken, Task<MerchelloStore>> factory, TimeSpan? _, IEnumerable<string>? _, CancellationToken ct) => factory(ct));

        var storeSettings = new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            cacheMock.Object,
            MonitorOf(new MerchelloSettings()),
            MonitorOf(new CheckoutSettings()),
            MonitorOf(new AbandonedCheckoutSettings()),
            MonitorOf(new InvoiceReminderSettings()),
            MonitorOf(new EmailSettings()),
            new Mock<IHttpContextAccessor>().Object,
            new Mock<IMediaUrlResolver>().Object,
            new Mock<ILogger<MerchelloStoreSettingsService>>().Object);

        await storeSettings.GetRuntimeSettingsAsync();
        storeSettings.TryGetCachedRuntimeSettings().ShouldNotBeNull();

        var searchManagerMock = new Mock<ISearchProviderManager>();
        var signingKeyStoreMock = new Mock<ISigningKeyStore>();

        var handler = new MerchelloProviderCacheInvalidationHandler(
            searchManagerMock.Object,
            Mock.Of<ILogger<MerchelloProviderCacheInvalidationHandler>>(),
            signingKeyStoreMock.Object);

        // StoreSettings tag clears process-local RuntimeSnapshotCache without touching search providers or signing keys
        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = Merchello.Core.Constants.CacheTags.StoreSettings } },
            MessageType.RefreshByPayload));

        storeSettings.TryGetCachedRuntimeSettings().ShouldBeNull();
        searchManagerMock.Verify(x => x.RefreshCache(), Times.Never);
        signingKeyStoreMock.Verify(x => x.ClearCache(), Times.Never);

        // Protocols tag clears SigningKeyStore cache
        handler.Handle(new MerchelloCacheRefresherNotification(
            new[] { new MerchelloCachePayload { Tag = "protocols" } },
            MessageType.RefreshByPayload));

        signingKeyStoreMock.Verify(x => x.ClearCache(), Times.Once);
        searchManagerMock.Verify(x => x.RefreshCache(), Times.Never);
    }

    [Fact]
    public async Task S03_09_ExchangeRateProviderManager_PreservesPersistedActiveProviderOnLoadFailure()
    {
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = efScopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.ProviderConfigurations.Add(new ExchangeRateProviderSetting
                {
                    ProviderKey = "custom-unavailable-fx",
                    IsEnabled = true,
                    SettingsJson = "{}",
                    CreateDate = DateTime.UtcNow,
                    UpdateDate = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        using var manager = new ExchangeRateProviderManager(
            _fixture.GetService<ExtensionManager>(),
            _fixture.GetService<IServiceScopeFactory>(),
            efScopeProvider,
            Mock.Of<ILogger<ExchangeRateProviderManager>>(),
            new PassthroughProviderSettingsProtector());

        var active = await manager.GetActiveProviderAsync();
        active.ShouldBeNull();

        using (var verifyScope = efScopeProvider.CreateScope())
        {
            var persisted = await verifyScope.ExecuteWithContextAsync(async db =>
                await db.ProviderConfigurations
                    .OfType<ExchangeRateProviderSetting>()
                    .AsNoTracking()
                    .ToListAsync());
            verifyScope.Complete();

            persisted.ShouldContain(s => s.ProviderKey == "custom-unavailable-fx" && s.IsEnabled);
            persisted.ShouldNotContain(s => s.ProviderKey == "frankfurter" && s.IsEnabled);
        }
    }

    [Fact]
    public async Task S03_10_TaxProviderManager_ScopesCacheInvalidationPerStore_AndDefersDisposalOfInFlightProviders()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeContext = new StoreContext();
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        using var manager = new TaxProviderManager(
            _fixture.GetService<ExtensionManager>(),
            _fixture.GetService<IServiceScopeFactory>(),
            efScopeProvider,
            new PassthroughProviderSettingsProtector(),
            Mock.Of<ILogger<TaxProviderManager>>(),
            storeContext);

        IReadOnlyCollection<RegisteredTaxProvider> storeAFirst;
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            storeAFirst = await manager.GetProvidersAsync();
            storeAFirst.ShouldNotBeEmpty();
        }

        IReadOnlyCollection<RegisteredTaxProvider> storeBFirst;
        using (storeContext.BeginScope(storeBId, "store-b", isDefaultStore: false))
        {
            storeBFirst = await manager.GetProvidersAsync();
            storeBFirst.ShouldNotBeEmpty();

            // Mutating Store B settings MUST only evict Store B's slot, leaving Store A's cached list intact
            var saved = await manager.SaveProviderSettingsAsync("manual", new Dictionary<string, string> { ["note"] = "b" });
            saved.ShouldBeTrue();
        }

        // Store A's cached providers remain the exact same reference (never evicted or disposed by Store B write)
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            var storeASecond = await manager.GetProvidersAsync();
            ReferenceEquals(storeAFirst, storeASecond).ShouldBeTrue();
        }

        // Store B gets a fresh reloaded provider list after its own write
        using (storeContext.BeginScope(storeBId, "store-b", isDefaultStore: false))
        {
            var storeBSecond = await manager.GetProvidersAsync();
            ReferenceEquals(storeBFirst, storeBSecond).ShouldBeFalse();
        }
    }

    [Fact]
    public async Task S01_09_CustomUploadCleanupJob_SkipsDbWhenNoCandidateFiles_AndPreservesBasketLineItemTokensInBatches()
    {
        const string validToken = "a1b2c3d4e5f6a1b2c3d4e5f6a1b2c3d4.png";

        // 1. When no candidate files exist on disk, DB scope MUST NOT be opened at all
        var fileServiceNoFiles = new Mock<ICustomLineItemFileService>();
        fileServiceNoFiles.Setup(x => x.HasCandidateOrphanFilesAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>(MockBehavior.Strict);
        var servicesNoFiles = new ServiceCollection()
            .AddSingleton(fileServiceNoFiles.Object)
            .AddSingleton(scopeProviderMock.Object)
            .BuildServiceProvider();

        var jobNoFiles = new CustomUploadCleanupJob(
            servicesNoFiles.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<IServerRoleAccessor>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<ILogger<CustomUploadCleanupJob>>());

        await jobNoFiles.RunCleanupCycleAsync(CancellationToken.None);
        scopeProviderMock.VerifyNoOtherCalls();
        fileServiceNoFiles.Verify(x => x.CleanupOrphanedUploadsAsync(It.IsAny<TimeSpan>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()), Times.Never);

        // 2. When candidate files exist, paginated basket scan preserves token referenced inside Basket.LineItems
        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var basket = new Basket
        {
            Id = Guid.NewGuid(),
            Currency = "USD",
            CurrencySymbol = "$",
            LineItems =
            [
                new LineItem
                {
                    Id = Guid.NewGuid(),
                    Name = "Custom Mug",
                    Sku = "MUG-1",
                    Quantity = 1,
                    Amount = 20m,
                    CustomPropertiesJson = $"{{\"artwork\":\"{validToken}\"}}"
                }
            ]
        };
        using (var seedScope = efScopeProvider.CreateScope())
        {
            await seedScope.ExecuteWithContextAsync(async db =>
            {
                db.Baskets.Add(basket);
                await db.SaveChangesAsync();
                return true;
            });
            seedScope.Complete();
        }

        IReadOnlySet<string>? capturedTokens = null;
        var fileServiceWithFiles = new Mock<ICustomLineItemFileService>();
        fileServiceWithFiles.Setup(x => x.HasCandidateOrphanFilesAsync(It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        fileServiceWithFiles.Setup(x => x.IsValidToken(It.IsAny<string?>()))
            .Returns((string? token) => string.Equals(token?.Trim(), validToken, StringComparison.OrdinalIgnoreCase));
        fileServiceWithFiles.Setup(x => x.CleanupOrphanedUploadsAsync(It.IsAny<TimeSpan>(), It.IsAny<IReadOnlySet<string>>(), It.IsAny<CancellationToken>()))
            .Callback((TimeSpan _, IReadOnlySet<string> tokens, CancellationToken _) => capturedTokens = tokens)
            .ReturnsAsync(0);

        var servicesWithFiles = new ServiceCollection()
            .AddSingleton(fileServiceWithFiles.Object)
            .AddSingleton(efScopeProvider)
            .BuildServiceProvider();

        var jobWithFiles = new CustomUploadCleanupJob(
            servicesWithFiles.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<IServerRoleAccessor>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<ILogger<CustomUploadCleanupJob>>());

        await jobWithFiles.RunCleanupCycleAsync(CancellationToken.None);
        capturedTokens.ShouldNotBeNull();
        capturedTokens.ShouldContain(validToken);
    }

    [Fact]
    public async Task S01_10_ProductPublishingScheduleJob_PublishesProductSavedNotificationForPublishedAndArchivedRoots()
    {
        var builder = _fixture.CreateDataBuilder();
        var productType = builder.CreateProductType("General");
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);

        var toPublish = builder.CreateProductRoot("Scheduled Launch", taxGroup, productType);
        toPublish.Status = ProductStatus.Draft;
        toPublish.PublishAtUtc = DateTime.UtcNow.AddMinutes(-5);

        var toArchive = builder.CreateProductRoot("Scheduled Sunset", taxGroup, productType);
        toArchive.Status = ProductStatus.Active;
        toArchive.UnpublishAtUtc = DateTime.UtcNow.AddMinutes(-5);

        await builder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var publishedNotifications = new List<ProductSavedNotification>();
        var publisherMock = new Mock<IMerchelloNotificationPublisher>();
        publisherMock
            .Setup(x => x.PublishAsync(It.IsAny<ProductSavedNotification>(), It.IsAny<CancellationToken>()))
            .Callback((ProductSavedNotification n, CancellationToken _) => publishedNotifications.Add(n))
            .Returns(Task.CompletedTask);

        var searchMock = new Mock<IProductSearchService>();
        var cacheMock = new Mock<ICacheService>();

        var services = new ServiceCollection()
            .AddSingleton(_fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>())
            .AddSingleton(publisherMock.Object)
            .AddSingleton(searchMock.Object)
            .AddSingleton(cacheMock.Object)
            .BuildServiceProvider();

        var job = new ProductPublishingScheduleJob(
            services.GetRequiredService<IServiceScopeFactory>(),
            Mock.Of<IRuntimeState>(),
            Mock.Of<IServerRoleAccessor>(),
            Mock.Of<ISeedDataInstallationState>(),
            Mock.Of<ILogger<ProductPublishingScheduleJob>>());

        var changed = await job.ProcessScheduledTransitionsAsync(CancellationToken.None);

        changed.ShouldBe(2);
        publishedNotifications.Count.ShouldBe(2);
        publishedNotifications.ShouldContain(n => n.Product.Id == toPublish.Id && n.Product.Status == ProductStatus.Active);
        publishedNotifications.ShouldContain(n => n.Product.Id == toArchive.Id && n.Product.Status == ProductStatus.Archived);
        searchMock.Verify(x => x.IndexProductAsync(toPublish.Id, It.IsAny<CancellationToken>()), Times.Once);
        searchMock.Verify(x => x.RemoveProductAsync(toArchive.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task S01_05_GoogleAutoDiscountMiddleware_PartitionsCookieAndProtectorByStore_PreventingCrossStoreLeak()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeCId = Guid.NewGuid();

        var dataProtection = DataProtectionProvider.Create("Merchello.Tests.GadIsolation");
        var feedServiceMock = new Mock<IProductFeedService>();
        feedServiceMock.Setup(x => x.GetAutoDiscountMerchantIdsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(["merchant-store-b"]);

        var autoDiscountMock = new Mock<IGoogleAutoDiscountService>();
        autoDiscountMock.Setup(x => x.ValidateAndParseAsync("jwt-store-b", "merchant-store-b", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GoogleAutoDiscountResult
            {
                DiscountedPrice = 49.99m,
                DiscountPercentage = 50,
                DiscountCode = "GAD50",
                CurrencyCode = "EUR",
                OfferId = "prod-1",
                ExpiresUtc = DateTime.UtcNow.AddHours(24)
            });

        var middleware = new GoogleAutoDiscountMiddleware(
            _ => Task.CompletedTask,
            dataProtection,
            Mock.Of<ILogger<GoogleAutoDiscountMiddleware>>());

        // 1. Land on Store B with ?pv2=jwt-store-b
        var storeBContext = new StoreContext();
        using var scopeB = storeBContext.BeginScope(storeBId, "store-b", isDefaultStore: false);
        var ctxB = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IStoreContext>(storeBContext).BuildServiceProvider()
        };
        ctxB.Request.Method = HttpMethods.Get;
        ctxB.Request.Path = "/eu/widget";
        ctxB.Request.QueryString = new QueryString("?pv2=jwt-store-b");

        await middleware.InvokeAsync(ctxB, feedServiceMock.Object, autoDiscountMock.Object);

        var setCookieHeader = ctxB.Response.Headers.SetCookie.ToString();
        setCookieHeader.ShouldContain("merchello_gad_store-b=");
        var rawCookieValue = Uri.UnescapeDataString(
            setCookieHeader.Split(';')[0].Split('=', 2)[1]);

        // 2. Store B restores its own partitioned cookie with StoreId == storeBId
        var ctxBFollowUp = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IStoreContext>(storeBContext).BuildServiceProvider()
        };
        ctxBFollowUp.Request.Headers.Cookie = $"merchello_gad_store-b={rawCookieValue}";
        await middleware.InvokeAsync(ctxBFollowUp, feedServiceMock.Object, autoDiscountMock.Object);
        var restoredB = ctxBFollowUp.Items["MerchelloGoogleAutoDiscount"].ShouldBeOfType<GoogleAutoDiscountActiveDto>();
        restoredB.StoreId.ShouldBe(storeBId);
        restoredB.DiscountCode.ShouldBe("GAD50");

        // 3. Store A (default) receiving the same browser cookies MUST NOT receive Store B's discount
        var storeAContext = new StoreContext();
        using var scopeA = storeAContext.BeginScope(storeAId, "default", isDefaultStore: true);
        var ctxA = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IStoreContext>(storeAContext).BuildServiceProvider()
        };
        ctxA.Request.Headers.Cookie = $"merchello_gad_store-b={rawCookieValue}; merchello_gad={rawCookieValue}";
        await middleware.InvokeAsync(ctxA, feedServiceMock.Object, autoDiscountMock.Object);
        ctxA.Items.ContainsKey("MerchelloGoogleAutoDiscount").ShouldBeFalse();

        // 4. Store C (another secondary store) MUST NOT receive Store B's discount even if raw value is copied to its cookie
        var storeCContext = new StoreContext();
        using var scopeC = storeCContext.BeginScope(storeCId, "store-c", isDefaultStore: false);
        var ctxC = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IStoreContext>(storeCContext).BuildServiceProvider()
        };
        ctxC.Request.Headers.Cookie = $"merchello_gad_store-b={rawCookieValue}; merchello_gad_store-c={rawCookieValue}";
        await middleware.InvokeAsync(ctxC, feedServiceMock.Object, autoDiscountMock.Object);
        ctxC.Items.ContainsKey("MerchelloGoogleAutoDiscount").ShouldBeFalse();
    }
}
