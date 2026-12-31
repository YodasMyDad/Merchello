using System.Reflection;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Middleware;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Middleware;

/// <summary>
/// Post-audit regressions for <see cref="MerchelloStoreContextMiddleware"/>:
/// BO-1 (API-version aliases such as <c>v01</c>/<c>v1.0</c> must be classified as backoffice API) and
/// C-01 (<c>/umbraco/ai/</c> is a soft backoffice path that must not 403/503 users without Merchello store access).
/// </summary>
public class PostAuditStoreContextMiddlewareTests
{
    private static readonly Guid DefaultGroupKey = Guid.NewGuid();
    private static readonly Guid StoreBGroupKey = Guid.NewGuid();
    private static readonly Guid StoreCGroupKey = Guid.NewGuid();

    private readonly MerchelloStore _defaultStore = new()
    {
        Id = Guid.NewGuid(),
        StoreKey = "default",
        DisplayName = "Default",
        IsDefault = true,
        IsActive = true,
        AllowedUserGroupKeys = [DefaultGroupKey]
    };

    private readonly MerchelloStore _storeB = new()
    {
        Id = Guid.NewGuid(),
        StoreKey = "store-b",
        DisplayName = "Store B",
        IsDefault = false,
        IsActive = true,
        AllowedUserGroupKeys = [StoreBGroupKey]
    };

    private readonly MerchelloStore _storeC = new()
    {
        Id = Guid.NewGuid(),
        StoreKey = "store-c",
        DisplayName = "Store C",
        IsDefault = false,
        IsActive = true,
        AllowedUserGroupKeys = [StoreCGroupKey]
    };

    // =====================================================
    // BO-1: API version aliases
    // =====================================================

    [Theory]
    [InlineData("/umbraco/api/v01/orders", true)]
    [InlineData("/umbraco/api/v001/orders", true)]
    [InlineData("/umbraco/api/v1.0/orders", true)]
    [InlineData("/umbraco/api/v01.0/orders", true)]
    [InlineData("/umbraco/api/v01/orders", false)]
    [InlineData("/umbraco/api/v001/orders", false)]
    [InlineData("/umbraco/api/v1.0/orders", false)]
    [InlineData("/umbraco/api/v01.0/orders", false)]
    [InlineData("/UMBRACO/API/V01/orders", false)]
    public async Task BO1_AliasedApiVersion_ExplicitTokenForInaccessibleStore_Returns403AndDoesNotInvokeNext(
        string path,
        bool withMatchedEndpoint)
    {
        var storeBOnlyUser = CreateUser("store-b-only", [(StoreBGroupKey, "storeB")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Get, path);
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _defaultStore.Id.ToString();
        if (withMatchedEndpoint)
        {
            SetMatchedController<OrdersApiController>(context);
        }

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(storeBOnlyUser));

        run.NextInvoked().ShouldBeFalse("an aliased API version must not bypass per-store RBAC");
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        storeContext.CurrentStoreId.ShouldNotBe(_defaultStore.Id);
    }

    [Fact]
    public async Task BO1_MatchedMerchelloApiController_IsClassifiedAsBackofficeApiRegardlessOfPath()
    {
        var storeBOnlyUser = CreateUser("store-b-only", [(StoreBGroupKey, "storeB")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Get, "/some/rewritten/route/orders");
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _defaultStore.StoreKey;
        SetMatchedController<OrdersApiController>(context);

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(storeBOnlyUser));

        run.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [InlineData("/umbraco/api/v1/payment-providers/")]
    [InlineData("/umbraco/api/v1.0/payment-providers/")]
    [InlineData("/umbraco/api/v01/payment-providers/")]
    [InlineData("/umbraco/api/v01.0/tax-groups/")]
    public async Task BO1_AliasedApiVersion_RestrictedNonDefaultAllStoresUser_ProviderMutation_Returns403(string pathPrefix)
    {
        var storeBAndCUser = CreateUser("store-b-and-c", [(StoreBGroupKey, "storeB"), (StoreCGroupKey, "storeC")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Put, pathPrefix + Guid.NewGuid());
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = Constants.MultiStore.AllStoresScopeToken;

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(storeBAndCUser));

        run.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        ReadBody(context).ShouldContain("Modifying global provider defaults requires access to all active stores or Administrator privileges.");
    }

    [Theory]
    [InlineData("/umbraco/api/v1.0/payment-providers/")]
    [InlineData("/umbraco/api/v01/payment-providers/")]
    public async Task BO1_AliasedApiVersion_NonDefaultStoreUserWithoutToken_NeverRunsInTheDefaultStore(string pathPrefix)
    {
        var storeBOnlyUser = CreateUser("store-b-only", [(StoreBGroupKey, "storeB")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Put, pathPrefix + Guid.NewGuid());

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(storeBOnlyUser));

        // The implicit default (Global provider scope) is restricted for this user, so the request must be
        // transparently switched to their own store exactly like the canonical /v1/ spelling.
        run.NextInvoked().ShouldBeTrue();
        run.ObservedStoreId().ShouldBe(_storeB.Id);
    }

    [Theory]
    [InlineData("/umbraco/api/v01/orders")]
    [InlineData("/umbraco/api/v1.0/orders")]
    [InlineData("/umbraco/api/v01.0/orders")]
    public async Task BO1_AliasedApiVersion_ResolutionException_FailsClosedWith503(string path)
    {
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated SQLite lock failure"));

        var context = CreateContext(HttpMethods.Get, path);
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _storeB.StoreKey;

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            multiStore.Object,
            CreateEvaluator(),
            CreateAccessor(CreateUser("store-b-only", [(StoreBGroupKey, "storeB")])));

        run.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
    }

    [Theory]
    [InlineData("/umbraco/api/v1/stores/accessible")]
    [InlineData("/umbraco/api/v1.0/stores/accessible")]
    [InlineData("/umbraco/api/v01/stores/accessible")]
    public async Task BO1_AliasedApiVersion_AccessibleStoresBootstrap_RecoversFromStaleStoreToken(string path)
    {
        var defaultStoreUser = CreateUser("default-store-user", [(DefaultGroupKey, "defaultStore")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Get, path);
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = "archived-store-from-session-storage";

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(defaultStoreUser));

        run.NextInvoked().ShouldBeTrue();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        run.ObservedStoreId().ShouldBe(_defaultStore.Id);
    }

    [Fact]
    public async Task BO1_NonVersionedUmbracoApiPath_StaysAStorefrontRequest()
    {
        // "/umbraco/api/vouchers/..." is a site-owned route, not "/umbraco/api/v{version}/": it must not be
        // dragged into backoffice classification (which would 503 it on a transient store-resolution error).
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Initial startup migration running"));

        var context = CreateContext(HttpMethods.Get, "/umbraco/api/vouchers/redeem");

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            multiStore.Object,
            CreateEvaluator(),
            CreateAccessor(CreateUser("content-editor", [], sections: ["content"])));

        run.NextInvoked().ShouldBeTrue();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
    }

    // =====================================================
    // C-01: /umbraco/ai/ is a soft backoffice path
    // =====================================================

    [Fact]
    public async Task C01_UmbracoAiPath_UserWithoutMerchelloSection_ReachesNextWithout403()
    {
        var contentEditor = CreateUser("content-editor", [(Guid.NewGuid(), "editor")], sections: ["content"]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Post, "/umbraco/ai/management/api/v1/chat");

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(contentEditor));

        run.NextInvoked().ShouldBeTrue("Umbraco.AI's own endpoints must stay usable without Merchello section access");
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        // No store the user cannot access is ever applied as the ambient store.
        run.ObservedStoreId().ShouldBe(Guid.Empty);
    }

    [Fact]
    public async Task C01_MerchelloBackofficeApi_UserWithoutMerchelloSection_StillReturns403()
    {
        var contentEditor = CreateUser("content-editor", [(Guid.NewGuid(), "editor")], sections: ["content"]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Get, "/umbraco/api/v1/orders");

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(contentEditor));

        run.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task C01_UmbracoAiPath_StoreBOnlyUser_IsStillSwitchedToStoreB()
    {
        var storeBOnlyUser = CreateUser("store-b-only", [(StoreBGroupKey, "storeB")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Post, "/umbraco/ai/management/api/v1/chat");

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(storeBOnlyUser));

        run.NextInvoked().ShouldBeTrue();
        run.ObservedStoreId().ShouldBe(_storeB.Id);
    }

    [Fact]
    public async Task C01_UmbracoAiPath_ImplicitStoreResolutionException_ReachesNextWithout503()
    {
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated SQLite lock failure"));

        var context = CreateContext(HttpMethods.Post, "/umbraco/ai/management/api/v1/chat");

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            multiStore.Object,
            CreateEvaluator(),
            CreateAccessor(CreateUser("content-editor", [(Guid.NewGuid(), "editor")], sections: ["content"])));

        run.NextInvoked().ShouldBeTrue();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status200OK);
        run.ObservedStoreId().ShouldBe(Guid.Empty);
    }

    [Fact]
    public async Task C01_UmbracoAiPath_ExplicitTokenForInaccessibleStore_StillReturns403()
    {
        var storeBOnlyUser = CreateUser("store-b-only", [(StoreBGroupKey, "storeB")]);
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var context = CreateContext(HttpMethods.Post, "/umbraco/ai/management/api/v1/chat");
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _defaultStore.StoreKey;

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            CreateMultiStoreService().Object,
            CreateEvaluator(),
            CreateAccessor(storeBOnlyUser));

        run.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task C01_UmbracoAiPath_ExplicitTokenAndResolutionException_StillFailsClosedWith503()
    {
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Simulated SQLite lock failure"));

        var context = CreateContext(HttpMethods.Post, "/umbraco/ai/management/api/v1/chat");
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _storeB.StoreKey;

        await run.Middleware.InvokeAsync(
            context,
            storeContext,
            multiStore.Object,
            CreateEvaluator(),
            CreateAccessor(CreateUser("store-b-only", [(StoreBGroupKey, "storeB")])));

        run.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status503ServiceUnavailable);
    }

    // =====================================================
    // Harness
    // =====================================================

    // =====================================================
    // API requests whose last segment looks like a file
    // =====================================================

    [Theory]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b.png")]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b.PNG")]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b.jpg")]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b.css")]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b.png/")]
    [InlineData("/umbraco/api/v1/orders/custom-uploads/0f8fad5b")]
    public async Task ApiPathThatLooksLikeAFile_RunsInTheRequestedStoreAndChecksAccess(string path)
    {
        var storeContext = new StoreContext();
        var allowed = CreateRun(storeContext);
        var context = CreateContext(HttpMethods.Get, path);
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _storeB.Id.ToString();
        await allowed.Middleware.InvokeAsync(
            context, storeContext, CreateMultiStoreService().Object, CreateEvaluator(),
            CreateAccessor(CreateUser("store-b-only", [(StoreBGroupKey, "storeB")])));
        allowed.NextInvoked().ShouldBeTrue();
        allowed.ObservedStoreId().ShouldBe(_storeB.Id);

        var otherContext = new StoreContext();
        var refused = CreateRun(otherContext);
        context = CreateContext(HttpMethods.Get, path);
        context.Request.Headers[Constants.MultiStore.StoreHeaderName] = _storeB.Id.ToString();
        await refused.Middleware.InvokeAsync(
            context, otherContext, CreateMultiStoreService().Object, CreateEvaluator(),
            CreateAccessor(CreateUser("store-c-only", [(StoreCGroupKey, "storeC")])));
        refused.NextInvoked().ShouldBeFalse();
        context.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Theory]
    [InlineData("/api/merchello/storefront/reviews/photos/0f8fad5b.jpg", true)]
    [InlineData("/uk/checkout/order-status/token.png", true)]
    [InlineData("/theme.css", true)]
    [InlineData("/theme.css", false)]
    [InlineData("/media/logo.PNG", false)]
    [InlineData("/App_Plugins/Merchello/anything", false)]
    public async Task MatchedRoute_DecidesWhetherAStoreIsResolved(string path, bool isRouted)
    {
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);
        var stores = CreateMultiStoreService();
        var context = CreateContext(HttpMethods.Get, path);
        if (isRouted)
        {
            context.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "storefront"));
        }

        await run.Middleware.InvokeAsync(context, storeContext, stores.Object, CreateEvaluator());

        run.NextInvoked().ShouldBeTrue();
        (stores.Invocations.Count > 0).ShouldBe(isRouted);
        (run.ObservedStoreId() == _defaultStore.Id).ShouldBe(isRouted);
    }

    [Fact]
    public async Task StaticFileServedThroughAnEndpoint_DoesNotResolveAStore()
    {
        var storeContext = new StoreContext();
        var run = CreateRun(storeContext);
        var stores = CreateMultiStoreService();
        var context = CreateContext(HttpMethods.Get, "/site/theme");
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(new StaticAssetDescriptor { Route = "site/theme", AssetPath = "theme.css" }),
            "asset"));

        await run.Middleware.InvokeAsync(context, storeContext, stores.Object, CreateEvaluator());

        run.NextInvoked().ShouldBeTrue();
        stores.Invocations.ShouldBeEmpty();
    }

    private sealed record MiddlewareRun(
        MerchelloStoreContextMiddleware Middleware,
        Func<bool> NextInvoked,
        Func<Guid> ObservedStoreId);

    private static MiddlewareRun CreateRun(StoreContext storeContext)
    {
        var nextInvoked = false;
        var observedStoreId = Guid.Empty;
        var middleware = new MerchelloStoreContextMiddleware(
            _ =>
            {
                nextInvoked = true;
                observedStoreId = storeContext.CurrentStoreId;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        return new MiddlewareRun(middleware, () => nextInvoked, () => observedStoreId);
    }

    /// <summary>
    /// Mirrors <c>MerchelloMultiStoreService.ResolveStoreAsync</c>: an explicit GUID/StoreKey token wins,
    /// anything else (including an unknown token) falls back to the default store.
    /// </summary>
    private Mock<IMerchelloMultiStoreService> CreateMultiStoreService()
    {
        MerchelloStore[] stores = [_defaultStore, _storeB, _storeC];

        var multiStore = new Mock<IMerchelloMultiStoreService>();
        multiStore
            .Setup(s => s.GetAllStoresAsync(false, It.IsAny<CancellationToken>()))
            .ReturnsAsync([.. stores]);
        multiStore
            .Setup(s => s.ResolveStoreAsync(
                It.IsAny<string?>(),
                It.IsAny<Guid?>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string? token, Guid? _, string? _, string? _, CancellationToken _) =>
            {
                var match = stores.FirstOrDefault(s =>
                    (Guid.TryParse(token, out var id) && s.Id == id) ||
                    string.Equals(s.StoreKey, token, StringComparison.OrdinalIgnoreCase));
                return (match ?? _defaultStore, true);
            });
        return multiStore;
    }

    private static MerchelloPermissionEvaluator CreateEvaluator() =>
        new(Mock.Of<IOptionsMonitor<MerchelloAuthorizationOptions>>(o => o.CurrentValue == new MerchelloAuthorizationOptions()));

    private static IBackOfficeSecurityAccessor CreateAccessor(IUser user)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);
        return accessor.Object;
    }

    private static IUser CreateUser(
        string username,
        IReadOnlyCollection<(Guid Key, string Alias)> groups,
        string[]? sections = null)
    {
        string[] allowedSections = sections ?? [Constants.Sections.Merchello];
        var groupMocks = groups.Select(g =>
        {
            var mock = new Mock<IReadOnlyUserGroup>();
            mock.SetupGet(x => x.Key).Returns(g.Key);
            mock.SetupGet(x => x.Alias).Returns(g.Alias);
            mock.SetupGet(x => x.AllowedSections).Returns(allowedSections);
            mock.SetupGet(x => x.Permissions).Returns(new HashSet<string>(StringComparer.OrdinalIgnoreCase));
            return mock.Object;
        }).ToArray();

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(username);
        user.SetupGet(u => u.Name).Returns(username);
        user.SetupGet(u => u.AllowedSections).Returns(allowedSections);
        user.SetupGet(u => u.Groups).Returns(groupMocks);
        return user.Object;
    }

    private static DefaultHttpContext CreateContext(string method, string path)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static void SetMatchedController<TController>(HttpContext context)
        where TController : MerchelloApiControllerBase
    {
        var descriptor = new ControllerActionDescriptor
        {
            ControllerTypeInfo = typeof(TController).GetTypeInfo(),
            ControllerName = typeof(TController).Name,
            ActionName = "Action"
        };
        context.SetEndpoint(new Endpoint(
            _ => Task.CompletedTask,
            new EndpointMetadataCollection(descriptor),
            typeof(TController).Name));
    }

    private static string ReadBody(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var reader = new StreamReader(context.Response.Body, leaveOpen: true);
        return reader.ReadToEnd();
    }
}
