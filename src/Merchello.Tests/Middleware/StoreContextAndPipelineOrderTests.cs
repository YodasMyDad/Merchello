using System.Net;
using System.Security.Claims;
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
using Merchello.Core.Shared.RateLimiting;
using Merchello.DependencyInjection;
using Merchello.Middleware;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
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
    public async Task StoreContextMiddleware_StorefrontRequestDuringTheFirstStart_FallsBackAndInvokesNext()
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
            .ThrowsAsync(new Microsoft.Data.Sqlite.SqliteException("SQLite Error 1: 'no such table: merchelloStores'.", 1));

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

    [Fact]
    public async Task AddMerchelloHostIntegration_DownloadsRateLimiterRunsAfterAuthentication_PartitionsByUser()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder().Build();
        var builderMock = new Mock<IUmbracoBuilder>();
        builderMock.SetupGet(b => b.Services).Returns(services);
        builderMock.SetupGet(b => b.Config).Returns(config);

        builderMock.Object.AddMerchelloHostIntegration();

        services.AddLogging();
        services.AddRouting();
        services.AddDataProtection();
        services.AddSingleton<IStoreContext>(new StoreContext());
        services.AddSingleton(Mock.Of<IMerchelloMultiStoreService>());
        services.AddSingleton(Mock.Of<IMerchelloPermissionEvaluator>());
        services.AddSingleton(Mock.Of<IBackOfficeSecurityAccessor>());
        services.AddSingleton(Mock.Of<Umbraco.Cms.Core.Web.IUmbracoContextAccessor>());
        services.AddSingleton(Mock.Of<Umbraco.Cms.Core.Security.Authorization.IAuthorizationHelper>());
        services.AddSingleton(Mock.Of<IProductFeedService>());
        services.AddSingleton(Mock.Of<IGoogleAutoDiscountService>());
        services.AddSingleton(Mock.Of<IMerchelloNotificationPublisher>());
        services.AddSingleton<IEnumerable<IAgentAuthenticator>>(Array.Empty<IAgentAuthenticator>());
        services.AddSingleton(Mock.Of<IMerchelloStoreSettingsService>());
        services.AddSingleton(Mock.Of<Core.Protocols.Services.Interfaces.IUcpIdempotencyStore>());
        services.AddSingleton(Mock.Of<Core.Protocols.Webhooks.Interfaces.IUcpHttpMessageSigner>());

        using var sp = services.BuildServiceProvider();
        var pipelineOptions = sp.GetRequiredService<IOptions<UmbracoPipelineOptions>>().Value;
        var merchelloFilter = pipelineOptions.PipelineFilters.Single(f => f.Name == "Merchello");

        // Build full Umbraco-equivalent pipeline ordering:
        // UseRouting -> PostRouting -> Authentication -> PostPipeline (UseRateLimiter -> StoreContext -> ...) -> Endpoint
        var appBuilder = new ApplicationBuilder(sp);
        var downloadEndpoint = new Endpoint(
            ctx =>
            {
                ctx.Response.StatusCode = StatusCodes.Status200OK;
                return Task.CompletedTask;
            },
            new EndpointMetadataCollection(new EnableRateLimitingAttribute("downloads")),
            "TestDownloadEndpoint");

        // 1. Routing attaches endpoint metadata
        appBuilder.Use(async (ctx, next) =>
        {
            ctx.SetEndpoint(downloadEndpoint);
            await next();
        });

        // 2. PostRouting (must NOT run UseRateLimiter before authentication)
        merchelloFilter.OnPostRouting(appBuilder);

        // 3. Authentication populates HttpContext.User
        appBuilder.Use(async (ctx, next) =>
        {
            var userHeader = ctx.Request.Headers["X-Test-User"].ToString();
            if (!string.IsNullOrWhiteSpace(userHeader))
            {
                var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, userHeader)], "TestAuth");
                ctx.User = new ClaimsPrincipal(identity);
            }
            await next();
        });

        // 4. PostPipeline (runs UseRateLimiter first, after Authentication)
        merchelloFilter.OnPostPipeline(appBuilder);

        // 5. Endpoint execution
        appBuilder.Run(ctx => ctx.GetEndpoint()!.RequestDelegate!(ctx));
        var pipeline = appBuilder.Build();

        var sharedIp = IPAddress.Parse("198.51.100.10");
        var rotatedIp = IPAddress.Parse("203.0.113.20");

        // Exhaust Alice's 30 per-minute permits from sharedIp
        for (var i = 0; i < 30; i++)
        {
            var ctx = CreatePipelineContext(sp, sharedIp, "alice@example.com");
            await pipeline(ctx);
            ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        }

        // Fill Alice's 5 queue slots using cancellable concurrent requests, then verify a 6th request
        // from a DIFFERENT IP (rotatedIp) is STILL immediately rejected with 429 under user:alice@example.com!
        using var queueCts = new CancellationTokenSource();
        var queuedTasks = new List<Task>(5);
        for (var q = 0; q < 5; q++)
        {
            var queuedCtx = CreatePipelineContext(sp, sharedIp, "alice@example.com", queueCts.Token);
            queuedTasks.Add(pipeline(queuedCtx));
        }

        // Wait briefly for the 5 queue slots to be entered synchronously inside FixedWindowRateLimiter
        var aliceRotatedCtx = CreatePipelineContext(sp, rotatedIp, "alice@example.com");
        await pipeline(aliceRotatedCtx);
        aliceRotatedCtx.Response.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);

        // Bob on the EXACT SAME sharedIp MUST still succeed immediately (independent per-user bucket!)
        var bobCtx = CreatePipelineContext(sp, sharedIp, "bob@example.com");
        await pipeline(bobCtx);
        bobCtx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);

        // Clean up queued tasks cleanly
        queueCts.Cancel();
        try
        {
            await Task.WhenAll(queuedTasks);
        }
        catch (OperationCanceledException)
        {
            // Expected for cancelled queued requests
        }
    }

    [Fact]
    public async Task AddMerchelloHostIntegration_ReverseProxyEnabled_HonorsTrustedProxyAndBlocksSpoofing()
    {
        var services = new ServiceCollection();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Merchello:ReverseProxy:Enabled"] = "true",
                ["Merchello:ReverseProxy:ForwardLimit"] = "1",
                ["Merchello:ReverseProxy:ClearDefaultKnownProxies"] = "true",
                ["Merchello:ReverseProxy:KnownProxies:0"] = "10.0.0.5"
            })
            .Build();

        var builderMock = new Mock<IUmbracoBuilder>();
        builderMock.SetupGet(b => b.Services).Returns(services);
        builderMock.SetupGet(b => b.Config).Returns(config);
        builderMock.Object.AddMerchelloHostIntegration();
        services.AddLogging();

        using var sp = services.BuildServiceProvider();
        var pipelineOptions = sp.GetRequiredService<IOptions<UmbracoPipelineOptions>>().Value;
        var merchelloFilter = pipelineOptions.PipelineFilters.Single(f => f.Name == "Merchello");

        var rateLimiter = new AtomicRateLimiter();
        var appBuilder = new ApplicationBuilder(sp);
        merchelloFilter.OnPreRouting(appBuilder);
        appBuilder.Run(ctx =>
        {
            var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            var attempt = rateLimiter.TryAcquire($"proxy-test:{ip}", maxAttempts: 2, window: TimeSpan.FromMinutes(1));
            ctx.Response.StatusCode = attempt.IsAllowed ? StatusCodes.Status200OK : StatusCodes.Status429TooManyRequests;
            return Task.CompletedTask;
        });
        var pipeline = appBuilder.Build();

        var trustedProxyIp = IPAddress.Parse("10.0.0.5");
        var untrustedCallerIp = IPAddress.Parse("198.51.100.99");

        // 1. Trusted proxy forwarding Client A (203.0.113.10): 2 succeed, 3rd returns 429
        for (var i = 0; i < 2; i++)
        {
            var ctx = new DefaultHttpContext { RequestServices = sp };
            ctx.Connection.RemoteIpAddress = trustedProxyIp;
            ctx.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
            await pipeline(ctx);
            ctx.Connection.RemoteIpAddress!.ToString().ShouldBe("203.0.113.10");
            ctx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        }

        var clientAThrottled = new DefaultHttpContext { RequestServices = sp };
        clientAThrottled.Connection.RemoteIpAddress = trustedProxyIp;
        clientAThrottled.Request.Headers["X-Forwarded-For"] = "203.0.113.10";
        await pipeline(clientAThrottled);
        clientAThrottled.Response.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);

        // 2. Trusted proxy forwarding Client B (203.0.113.20): independent bucket -> succeeds!
        var clientB = new DefaultHttpContext { RequestServices = sp };
        clientB.Connection.RemoteIpAddress = trustedProxyIp;
        clientB.Request.Headers["X-Forwarded-For"] = "203.0.113.20";
        await pipeline(clientB);
        clientB.Connection.RemoteIpAddress!.ToString().ShouldBe("203.0.113.20");
        clientB.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);

        // 3. Untrusted direct caller spoofing X-Forwarded-For MUST keep its real RemoteIpAddress
        var spoofCtx = new DefaultHttpContext { RequestServices = sp };
        spoofCtx.Connection.RemoteIpAddress = untrustedCallerIp;
        spoofCtx.Request.Headers["X-Forwarded-For"] = "1.2.3.4";
        await pipeline(spoofCtx);
        spoofCtx.Connection.RemoteIpAddress!.ToString().ShouldBe("198.51.100.99");
        spoofCtx.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);

        // 4. Default (ReverseProxy:Enabled omitted/false) does NOT apply X-Forwarded-For
        var defaultServices = new ServiceCollection();
        var defaultBuilderMock = new Mock<IUmbracoBuilder>();
        defaultBuilderMock.SetupGet(b => b.Services).Returns(defaultServices);
        defaultBuilderMock.SetupGet(b => b.Config).Returns(new ConfigurationBuilder().Build());
        defaultBuilderMock.Object.AddMerchelloHostIntegration();
        defaultServices.AddLogging();

        using var defaultSp = defaultServices.BuildServiceProvider();
        var defaultFilter = defaultSp.GetRequiredService<IOptions<UmbracoPipelineOptions>>().Value
            .PipelineFilters.Single(f => f.Name == "Merchello");
        var defaultApp = new ApplicationBuilder(defaultSp);
        defaultFilter.OnPreRouting(defaultApp);
        defaultApp.Run(_ => Task.CompletedTask);
        var defaultPipeline = defaultApp.Build();

        var disabledCtx = new DefaultHttpContext { RequestServices = defaultSp };
        disabledCtx.Connection.RemoteIpAddress = IPAddress.Loopback;
        disabledCtx.Request.Headers["X-Forwarded-For"] = "203.0.113.77";
        await defaultPipeline(disabledCtx);
        disabledCtx.Connection.RemoteIpAddress!.ToString().ShouldBe("127.0.0.1");
    }

    private static DefaultHttpContext CreatePipelineContext(
        IServiceProvider sp,
        IPAddress remoteIp,
        string userName,
        CancellationToken requestAborted = default)
    {
        var ctx = new DefaultHttpContext
        {
            RequestServices = sp,
            RequestAborted = requestAborted
        };
        ctx.Connection.RemoteIpAddress = remoteIp;
        ctx.Request.Method = HttpMethods.Get;
        ctx.Request.Path = "/test-download";
        ctx.Request.Headers["X-Test-User"] = userName;
        return ctx;
    }
}
