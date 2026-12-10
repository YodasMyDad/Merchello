using Merchello.Composers;
using Merchello.Core;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.ProductFeeds.Services.Interfaces;
using Merchello.Core.Protocols;
using Merchello.Core.Protocols.Authentication.Interfaces;
using Merchello.Core.Protocols.Models;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Providers;
using Merchello.DependencyInjection;
using Merchello.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.DependencyInjection;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Web.Common.ApplicationBuilder;
using Xunit;

namespace Merchello.Tests.Middleware;

public class StoreContextAndPipelineOrderTests
{
    [Fact]
    public async Task AddMerchelloHostIntegration_RegistersGoogleAutoDiscountAndAgentAuthInPostPipelineAfterStoreContext()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var builderMock = new Mock<IUmbracoBuilder>();
        builderMock.SetupGet(b => b.Services).Returns(services);
        builderMock.SetupGet(b => b.Config).Returns(config);

        builderMock.Object.AddMerchelloHostIntegration();

        // MerchelloStartupFilter must not be registered ahead of Umbraco's pipeline
        services.ShouldNotContain(sd =>
            sd.ServiceType == typeof(IStartupFilter) &&
            sd.ImplementationType == typeof(MerchelloStartupFilter));

        // Inspect the UmbracoPipelineOptions filter registered by AddMerchelloHostIntegration
        // by building and executing the actual ASP.NET Core PostPipeline delegate!
        var storeB = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "store-b",
            DisplayName = "Store B",
            IsDefault = false,
            IsActive = true
        };
        var storeContext = new StoreContext();
        Guid observedGadStoreId = Guid.Empty;

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(s => s.ResolveStoreAsync("store-b", It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((storeB, true));

        var feedServiceMock = new Mock<IProductFeedService>();
        feedServiceMock
            .Setup(f => f.GetAutoDiscountMerchantIdsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => observedGadStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync([]);

        services.AddLogging();
        services.AddDataProtection();
        services.AddSingleton<IStoreContext>(storeContext);
        services.AddSingleton(multiStoreMock.Object);
        services.AddSingleton(Mock.Of<IMerchelloPermissionEvaluator>());
        services.AddSingleton(Mock.Of<IBackOfficeSecurityAccessor>());
        services.AddSingleton(Mock.Of<Umbraco.Cms.Core.Web.IUmbracoContextAccessor>());
        services.AddSingleton(Mock.Of<Umbraco.Cms.Core.Security.Authorization.IAuthorizationHelper>());
        services.AddSingleton(feedServiceMock.Object);
        services.AddSingleton(Mock.Of<IGoogleAutoDiscountService>());
        services.AddSingleton(Mock.Of<IMerchelloNotificationPublisher>());
        services.AddSingleton<IEnumerable<IAgentAuthenticator>>(Array.Empty<IAgentAuthenticator>());
        services.AddSingleton(Mock.Of<IMerchelloStoreSettingsService>());
        services.AddSingleton(Mock.Of<Core.Protocols.Services.Interfaces.IUcpIdempotencyStore>());
        services.AddSingleton(Mock.Of<Core.Protocols.Webhooks.Interfaces.IUcpHttpMessageSigner>());

        using var sp = services.BuildServiceProvider();
        var pipelineOptions = sp.GetRequiredService<IOptions<UmbracoPipelineOptions>>().Value;
        var merchelloFilter = pipelineOptions.PipelineFilters.Single(f => f.Name == "Merchello");

        var appBuilder = new ApplicationBuilder(sp);
        merchelloFilter.OnPostPipeline(appBuilder);
        var terminalReached = false;
        appBuilder.Run(_ =>
        {
            terminalReached = true;
            return Task.CompletedTask;
        });

        var pipeline = appBuilder.Build();
        var httpContext = new DefaultHttpContext { RequestServices = sp };
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Request.Path = "/eu/widget";
        httpContext.Request.QueryString = new QueryString("?pv2=test-jwt&storeId=store-b");

        await pipeline(httpContext);

        observedGadStoreId.ShouldBe(storeB.Id);
        terminalReached.ShouldBeTrue();
    }

    [Fact]
    public async Task ChainedMiddlewares_ResolveSecondaryStoreBeforeGoogleAutoDiscountAndAgentAuth()
    {
        var storeB = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "store-b",
            DisplayName = "Store B",
            IsDefault = false,
            IsActive = true
        };

        var storeContext = new StoreContext();
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(s => s.ResolveStoreAsync(
                "store-b",
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((storeB, true));

        var permissionEvaluator = new Mock<IMerchelloPermissionEvaluator>();

        // 1. Verify GoogleAutoDiscountMiddleware sees Store B context
        Guid observedGadStoreId = Guid.Empty;
        var feedServiceMock = new Mock<IProductFeedService>();
        feedServiceMock
            .Setup(f => f.GetAutoDiscountMerchantIdsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => observedGadStoreId = storeContext.CurrentStoreId)
            .ReturnsAsync([]);

        var autoDiscountService = new Mock<IGoogleAutoDiscountService>();
        var gadMiddleware = new GoogleAutoDiscountMiddleware(
            _ => Task.CompletedTask,
            DataProtectionProvider.Create("StoreOrderTest"),
            NullLogger<GoogleAutoDiscountMiddleware>.Instance);

        var storeMiddlewareForGad = new MerchelloStoreContextMiddleware(
            ctx => gadMiddleware.InvokeAsync(ctx, feedServiceMock.Object, autoDiscountService.Object),
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var gadContext = new DefaultHttpContext();
        gadContext.Request.Method = HttpMethods.Get;
        gadContext.Request.Path = "/eu/widget";
        gadContext.Request.QueryString = new QueryString("?pv2=test-jwt&storeId=store-b");

        await storeMiddlewareForGad.InvokeAsync(
            gadContext,
            storeContext,
            multiStoreMock.Object,
            permissionEvaluator.Object);

        observedGadStoreId.ShouldBe(storeB.Id);

        // 2. Verify AgentAuthenticationMiddleware enforces Store B's AllowedAgents instead of Default Store's
        var ucpStoreContext = new StoreContext();
        string? observedUcpStoreKey = null;
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                observedUcpStoreKey = ucpStoreContext.CurrentStoreKey;
                var allowed = string.Equals(ucpStoreContext.CurrentStoreKey, "store-b", StringComparison.OrdinalIgnoreCase)
                    ? new List<string> { "https://store-b-only-agent.example/profile.json" }
                    : new List<string> { "*" };
                return new MerchelloStoreRuntimeSettings
                {
                    Ucp = new MerchelloStoreUcpSettings { AllowedAgents = allowed }
                };
            });

        var notificationsMock = new Mock<IMerchelloNotificationPublisher>();
        notificationsMock
            .Setup(n => n.PublishCancelableAsync(It.IsAny<Core.Protocols.Notifications.AgentAuthenticatingNotification>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var agentNextCalled = false;
        var agentMiddleware = new AgentAuthenticationMiddleware(
            _ =>
            {
                agentNextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<AgentAuthenticationMiddleware>.Instance,
            Options.Create(new ProtocolSettings { RequireHttps = false }));

        var storeMiddlewareForAgent = new MerchelloStoreContextMiddleware(
            ctx => agentMiddleware.InvokeAsync(
                ctx,
                notificationsMock.Object,
                Array.Empty<IAgentAuthenticator>(),
                storeSettingsMock.Object),
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var agentContext = new DefaultHttpContext();
        agentContext.Request.Method = HttpMethods.Get;
        agentContext.Request.Path = "/.well-known/ucp";
        agentContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = "store-b";
        agentContext.Request.Headers[ProtocolHeaders.UcpAgent] = "profile=\"https://default-only-agent.example/profile.json\"";
        agentContext.Response.Body = new MemoryStream();

        await storeMiddlewareForAgent.InvokeAsync(
            agentContext,
            ucpStoreContext,
            multiStoreMock.Object,
            permissionEvaluator.Object);

        observedUcpStoreKey.ShouldBe("store-b");
        agentContext.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        agentNextCalled.ShouldBeFalse();
    }

    [Theory]
    [InlineData("/umbraco/api/v1/orders")]
    [InlineData("/umbraco/merchello/presenceHub")]
    [InlineData("/umbraco/merchello/dataSyncHub")]
    public async Task StoreContextMiddleware_BackofficeApiException_FailsClosedWith503AndDoesNotInvokeNext(string path)
    {
        var nextInvoked = false;
        var middleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                nextInvoked = true;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated SQLite lock failure"));

        var context = new DefaultHttpContext();
        context.Request.Path = path;
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = "store-b";
        context.Response.Body = new MemoryStream();

        await middleware.InvokeAsync(
            context,
            new StoreContext(),
            multiStoreMock.Object,
            Mock.Of<IMerchelloPermissionEvaluator>());

        nextInvoked.ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
    }

    [Fact]
    public async Task StoreContextMiddleware_StorefrontException_FallsBackAndInvokesNext()
    {
        var nextInvoked = false;
        var middleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                nextInvoked = true;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Initial startup migration running"));

        var context = new DefaultHttpContext();
        context.Request.Path = "/products/blue-shirt";

        await middleware.InvokeAsync(
            context,
            new StoreContext(),
            multiStoreMock.Object,
            Mock.Of<IMerchelloPermissionEvaluator>());

        nextInvoked.ShouldBeTrue();
    }

    [Fact]
    public void ProviderStoreScopeHelper_WhenAllStoresScopeWithNonDefaultAnchor_ResolvesGlobalDefaults()
    {
        var storeBId = Guid.NewGuid();
        var storeContext = new StoreContext();
        storeContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);

        ProviderStoreScopeHelper.ResolveCacheKey(storeContext).ShouldBe(Guid.Empty);
        ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext).ShouldBeNull();
    }

    [Fact]
    public async Task StoreContextMiddleware_RestrictedNonDefaultAllStoresUser_BlockedOnProviderMutationAndScopedGlobalOnRead()
    {
        var defaultStore = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", IsDefault = true, IsActive = true };
        var storeB = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-b", IsDefault = false, IsActive = true };
        var storeC = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "store-c", IsDefault = false, IsActive = true };

        var userMock = new Mock<IUser>();
        var backOfficeSecurityMock = new Mock<IBackOfficeSecurity>();
        backOfficeSecurityMock.SetupGet(s => s.CurrentUser).Returns(userMock.Object);
        var accessorMock = new Mock<IBackOfficeSecurityAccessor>();
        accessorMock.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurityMock.Object);

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(s => s.ResolveStoreAsync(null, It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((defaultStore, true));
        multiStoreMock
            .Setup(s => s.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([defaultStore, storeB, storeC]);

        var permEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        permEvaluator.Setup(p => p.IsAdministrator(userMock.Object)).Returns(false);
        permEvaluator.Setup(p => p.FilterAccessibleStores(userMock.Object, It.IsAny<IReadOnlyList<MerchelloStore>>()))
            .Returns([storeB, storeC]);

        // 1. Mutating provider endpoint MUST fail closed with 403
        var mutationNextCalled = false;
        var mutationMiddleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                mutationNextCalled = true;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var mutationContext = new DefaultHttpContext();
        mutationContext.Request.Method = HttpMethods.Put;
        mutationContext.Request.Path = $"/umbraco/api/v1/payment-providers/{Guid.NewGuid()}";
        mutationContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = Constants.MultiStore.AllStoresScopeToken;
        mutationContext.Response.Body = new MemoryStream();

        await mutationMiddleware.InvokeAsync(
            mutationContext,
            new StoreContext(),
            multiStoreMock.Object,
            permEvaluator.Object,
            accessorMock.Object);

        mutationNextCalled.ShouldBeFalse();
        mutationContext.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // 2. Read provider endpoint resolves Global cache key (NOT Store B anchor)
        var readStoreContext = new StoreContext();
        Guid observedCacheKey = storeB.Id;
        var readMiddleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                observedCacheKey = ProviderStoreScopeHelper.ResolveCacheKey(readStoreContext);
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var readContext = new DefaultHttpContext();
        readContext.Request.Method = HttpMethods.Get;
        readContext.Request.Path = "/umbraco/api/v1/payment-providers";
        readContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = Constants.MultiStore.AllStoresScopeToken;

        await readMiddleware.InvokeAsync(
            readContext,
            readStoreContext,
            multiStoreMock.Object,
            permEvaluator.Object,
            accessorMock.Object);

        readStoreContext.IsAllStoresScope.ShouldBeTrue();
        observedCacheKey.ShouldBe(Guid.Empty);

        // 3. Downstream controller exception in AllStoresScope propagates once (not caught by middleware)
        var invocationCount = 0;
        var throwingMiddleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                invocationCount++;
                throw new ApplicationException("Downstream failure");
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        var throwingContext = new DefaultHttpContext();
        throwingContext.Request.Method = HttpMethods.Get;
        throwingContext.Request.Path = "/umbraco/api/v1/orders";
        throwingContext.Request.Headers[Constants.MultiStore.StoreHeaderName] = Constants.MultiStore.AllStoresScopeToken;

        await Should.ThrowAsync<ApplicationException>(() => throwingMiddleware.InvokeAsync(
            throwingContext,
            new StoreContext(),
            multiStoreMock.Object,
            permEvaluator.Object,
            accessorMock.Object));
        invocationCount.ShouldBe(1);
    }
}
