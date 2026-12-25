using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Merchello.Authentication;
using Merchello.Authorization;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services.Interfaces;
using Merchello.Core.ApiKeys.Services.Parameters;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.RateLimiting.Models;
using Merchello.Middleware;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security.Authorization;
using Xunit;

namespace Merchello.Tests.ApiKeys;

[Collection("Integration Tests")]
public class CommerceApiKeyTests : IAsyncLifetime
{
    private readonly ServiceTestFixture _fixture;
    private readonly ICommerceApiKeyService _apiKeyService;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IStoreContext _storeContext;

    public CommerceApiKeyTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _apiKeyService = fixture.GetService<ICommerceApiKeyService>();
        _multiStoreService = fixture.GetService<IMerchelloMultiStoreService>();
        _storeContext = fixture.GetService<IStoreContext>();
    }

    public Task InitializeAsync()
    {
        _fixture.ResetDatabase();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public void CryptoHelper_GeneratesSaltedHmacKey_VerifiesConstantTime_AndEnforcesIpAllowlist()
    {
        var (plaintext1, prefix1, salt1, hash1) = CommerceApiKeyCryptoHelper.GenerateKey();
        var (plaintext2, prefix2, salt2, hash2) = CommerceApiKeyCryptoHelper.GenerateKey();

        plaintext1.ShouldStartWith(CommerceApiKeyAuthenticationDefaults.LiveKeyPrefix);
        prefix1.Length.ShouldBe(16);
        plaintext1.ShouldStartWith(prefix1);
        plaintext1.ShouldNotBe(plaintext2);
        salt1.ShouldNotBe(salt2);
        hash1.ShouldNotBe(hash2);

        CommerceApiKeyCryptoHelper.VerifySaltedHash(plaintext1, salt1, hash1).ShouldBeTrue();
        CommerceApiKeyCryptoHelper.VerifySaltedHash(plaintext1 + "x", salt1, hash1).ShouldBeFalse();
        CommerceApiKeyCryptoHelper.VerifySaltedHash(plaintext2, salt1, hash1).ShouldBeFalse();
        CommerceApiKeyCryptoHelper.VerifySaltedHash("", salt1, hash1).ShouldBeFalse();

        // Empty allowlist permits any IP
        CommerceApiKeyCryptoHelper.IsIpAllowed("203.0.113.55", []).ShouldBeTrue();
        CommerceApiKeyCryptoHelper.IsIpAllowed(null, []).ShouldBeTrue();

        // Exact IPv4 + CIDR + IPv6 checks
        string[] rules = ["203.0.113.10", "10.0.0.0/8", "2001:db8::/32"];
        CommerceApiKeyCryptoHelper.IsIpAllowed("203.0.113.10", rules).ShouldBeTrue();
        CommerceApiKeyCryptoHelper.IsIpAllowed("203.0.113.11", rules).ShouldBeFalse();
        CommerceApiKeyCryptoHelper.IsIpAllowed("10.25.44.9", rules).ShouldBeTrue();
        CommerceApiKeyCryptoHelper.IsIpAllowed("192.168.1.5", rules).ShouldBeFalse();
        CommerceApiKeyCryptoHelper.IsIpAllowed("2001:db8::1", rules).ShouldBeTrue();
        CommerceApiKeyCryptoHelper.IsIpAllowed("::ffff:10.1.2.3", rules).ShouldBeTrue();
        CommerceApiKeyCryptoHelper.IsIpAllowed(null, rules).ShouldBeFalse();
    }

    [Fact]
    public async Task CreateAuthenticateRotateRevokeDelete_FullLifecycle_WorksAndWritesAuditRows()
    {
        var admin = CreateMockUser(
            "Admin User",
            "admin@example.com",
            isAdmin: true,
            permissions: MerchelloPermissions.All);

        var createResult = await _apiKeyService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "ERP Order Sync",
            Description = "Nightly order ingestion",
            Permissions = [MerchelloPermissions.Orders.Read, MerchelloPermissions.Catalog.Read],
            RateLimitPerMinute = 240,
            AllowedIpCidrs = ["10.0.0.0/8"],
            ExpiresInDays = 30,
            AuthorizingUser = admin
        });

        createResult.Success.ShouldBeTrue(string.Join("; ", createResult.Messages.Select(m => m.Message)));
        createResult.ResultObject.ShouldNotBeNull();
        var originalPlaintext = createResult.ResultObject.PlaintextKey;
        var createdDto = createResult.ResultObject.ApiKey;
        createdDto.Name.ShouldBe("ERP Order Sync");
        createdDto.IsActive.ShouldBeTrue();
        createdDto.StatusLabel.ShouldBe("Active");
        createdDto.RateLimitPerMinute.ShouldBe(240);
        createdDto.AllowedIpCidrs.ShouldContain("10.0.0.0/8");

        // Authenticate succeeds from allowed IP and fails from disallowed IP / wrong secret
        var authSuccess = await _apiKeyService.AuthenticateAsync(originalPlaintext, "10.12.34.56");
        authSuccess.ShouldNotBeNull();
        authSuccess.Id.ShouldBe(createdDto.Id);
        JsonSerializer.Deserialize<List<string>>(authSuccess.PermissionsJson)!.ShouldContain(MerchelloPermissions.Orders.Read);

        (await _apiKeyService.AuthenticateAsync(originalPlaintext, "198.51.100.7")).ShouldBeNull();
        (await _apiKeyService.AuthenticateAsync(originalPlaintext + "tamper", "10.12.34.56")).ShouldBeNull();

        // Update metadata and clear IP restriction
        var updateResult = await _apiKeyService.UpdateAsync(new UpdateCommerceApiKeyParameters
        {
            Id = createdDto.Id,
            Name = "ERP Order Sync v2",
            Permissions = [MerchelloPermissions.Orders.Read],
            RateLimitPerMinute = 300,
            AllowedIpCidrs = [],
            AuthorizingUser = admin
        });
        updateResult.Success.ShouldBeTrue();
        updateResult.ResultObject!.Name.ShouldBe("ERP Order Sync v2");
        updateResult.ResultObject.RateLimitPerMinute.ShouldBe(300);
        (await _apiKeyService.AuthenticateAsync(originalPlaintext, "198.51.100.7")).ShouldNotBeNull();

        // Rotate immediately invalidates old secret and activates new secret
        var rotateResult = await _apiKeyService.RotateAsync(new RotateCommerceApiKeyParameters
        {
            Id = createdDto.Id,
            AuthorizingUser = admin
        });
        rotateResult.Success.ShouldBeTrue();
        var rotatedPlaintext = rotateResult.ResultObject!.PlaintextKey;
        rotatedPlaintext.ShouldNotBe(originalPlaintext);
        (await _apiKeyService.AuthenticateAsync(originalPlaintext, "198.51.100.7")).ShouldBeNull();
        (await _apiKeyService.AuthenticateAsync(rotatedPlaintext, "198.51.100.7")).ShouldNotBeNull();

        // Deleting an active key is rejected until revoked
        var deleteActiveResult = await _apiKeyService.DeleteAsync(new RevokeCommerceApiKeyParameters
        {
            Id = createdDto.Id,
            AuthorizingUser = admin
        });
        deleteActiveResult.Success.ShouldBeFalse();

        // Revoke permanently invalidates key
        var revokeResult = await _apiKeyService.RevokeAsync(new RevokeCommerceApiKeyParameters
        {
            Id = createdDto.Id,
            AuthorizingUser = admin
        });
        revokeResult.Success.ShouldBeTrue();
        (await _apiKeyService.AuthenticateAsync(rotatedPlaintext, "198.51.100.7")).ShouldBeNull();

        // Delete succeeds once revoked
        var deleteRevokedResult = await _apiKeyService.DeleteAsync(new RevokeCommerceApiKeyParameters
        {
            Id = createdDto.Id,
            AuthorizingUser = admin
        });
        deleteRevokedResult.Success.ShouldBeTrue();
        (await _apiKeyService.GetByIdAsync(createdDto.Id)).ShouldBeNull();

        // Audit trail captured AccessGranted, Updated, AccessRevoked, Deleted without storing plaintext key
        using var verifyDb = _fixture.CreateDbContext();
        var auditRows = await verifyDb.AuditTrailEntries
            .Where(e => e.EntityType == "CommerceApiKey" && e.EntityId == createdDto.Id)
            .OrderBy(e => e.DateCreated)
            .ToListAsync();
        auditRows.Count.ShouldBeGreaterThanOrEqualTo(4);
        auditRows.ShouldContain(a => a.Action == AuditAction.AccessGranted);
        auditRows.ShouldContain(a => a.Action == AuditAction.AccessRevoked);
        auditRows.All(a => !(a.ActionDescription?.Contains(originalPlaintext) ?? false)).ShouldBeTrue();
        auditRows.All(a => !(a.ActionDescription?.Contains(rotatedPlaintext) ?? false)).ShouldBeTrue();
    }

    [Fact]
    public async Task CreateAsync_RejectsRefundPermission_AndBlocksPrivilegeEscalation()
    {
        var admin = CreateMockUser("Admin", "admin@example.com", isAdmin: true, permissions: MerchelloPermissions.All);

        // Even Umbraco Administrators cannot assign Merchello.Payments.Refund to an M2M API key
        var refundAttempt = await _apiKeyService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "Refund Bot",
            Permissions = [MerchelloPermissions.Payments.Refund],
            AuthorizingUser = admin
        });
        refundAttempt.Success.ShouldBeFalse();

        // Non-admin with only Orders.Read + Settings.Write cannot mint a key with Customers.Erase
        var limitedUser = CreateMockUser(
            "Ops Manager",
            "ops@example.com",
            isAdmin: false,
            permissions: [MerchelloPermissions.Orders.Read, MerchelloPermissions.Settings.Write]);

        var escalationAttempt = await _apiKeyService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "Escalated Key",
            Permissions = [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Erase],
            AuthorizingUser = limitedUser
        });
        escalationAttempt.Success.ShouldBeFalse();

        // Assignable permissions omit Merchello.Payments.Refund
        var assignable = _apiKeyService.GetAssignablePermissions(admin);
        assignable.ShouldNotContain(p => p.Verb == MerchelloPermissions.Payments.Refund);
        assignable.ShouldContain(p => p.Verb == MerchelloPermissions.Orders.Read);
        assignable.ShouldContain(p => p.Verb == MerchelloPermissions.GiftCards.Manage);
        assignable.ShouldContain(p => p.Verb == MerchelloPermissions.GiftCards.ViewCodes);
        _apiKeyService.GetAssignablePermissions(limitedUser).ShouldNotContain(p => p.Verb == MerchelloPermissions.GiftCards.ViewCodes);
    }

    [Fact]
    public async Task MiddlewareAndAuthHandler_AcceptXHeaderAndBearerMk_RejectInvalidWith401_AndEnforceRateLimit429()
    {
        var admin = CreateMockUser("Admin", "admin@example.com", isAdmin: true, permissions: MerchelloPermissions.All);
        var created = await _apiKeyService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "Rate Limited Key",
            Permissions = [MerchelloPermissions.Orders.Read],
            RateLimitPerMinute = 2,
            AuthorizingUser = admin
        });
        created.Success.ShouldBeTrue();
        var rawKey = created.ResultObject!.PlaintextKey;

        var rateLimiter = new AtomicRateLimiter();
        var services = new ServiceCollection()
            .AddSingleton(_apiKeyService)
            .AddSingleton<IRateLimiter>(rateLimiter)
            .BuildServiceProvider();

        var nextCalled = 0;
        var middleware = new CommerceApiKeyMiddleware(_ =>
        {
            nextCalled++;
            return Task.CompletedTask;
        });

        // 1) Non-mk Bearer token (normal OpenIddict JWT) is ignored and passes straight through
        var oauthCtx = CreateApiContext("/umbraco/api/v1/orders", services);
        oauthCtx.Request.Headers.Authorization = "Bearer eyJhbGciOiJSUzI1NiJ9.dummy";
        await middleware.InvokeAsync(oauthCtx);
        nextCalled.ShouldBe(1);
        oauthCtx.Items.ContainsKey(CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey).ShouldBeFalse();

        // 2) Invalid X-Merchello-Api-Key returns 401
        var badCtx = CreateApiContext("/umbraco/api/v1/orders", services);
        badCtx.Request.Headers[CommerceApiKeyAuthenticationDefaults.HeaderName] = "mk_live_invalid_secret_key_value";
        await middleware.InvokeAsync(badCtx);
        badCtx.Response.StatusCode.ShouldBe(StatusCodes.Status401Unauthorized);
        nextCalled.ShouldBe(1);

        // 3) Valid X-Merchello-Api-Key succeeds (#1 of 2)
        var okHeaderCtx = CreateApiContext("/umbraco/api/v1/orders", services);
        okHeaderCtx.Request.Headers[CommerceApiKeyAuthenticationDefaults.HeaderName] = rawKey;
        await middleware.InvokeAsync(okHeaderCtx);
        nextCalled.ShouldBe(2);
        okHeaderCtx.Response.Headers["X-RateLimit-Limit"].ToString().ShouldBe("2");
        okHeaderCtx.Response.Headers["X-RateLimit-Remaining"].ToString().ShouldBe("1");

        // Verify CommerceApiKeyAuthenticationHandler builds principal from stashed key
        var authHandler = new CommerceApiKeyAuthenticationHandler(
            Mock.Of<IOptionsMonitor<AuthenticationSchemeOptions>>(m =>
                m.Get(It.IsAny<string>()) == new AuthenticationSchemeOptions()),
            NullLoggerFactory.Instance,
            UrlEncoder.Default,
            _apiKeyService,
            rateLimiter);
        await authHandler.InitializeAsync(
            new AuthenticationScheme(
                CommerceApiKeyAuthenticationDefaults.AuthenticationScheme,
                null,
                typeof(CommerceApiKeyAuthenticationHandler)),
            okHeaderCtx);
        var authResult = await authHandler.AuthenticateAsync();
        authResult.Succeeded.ShouldBeTrue();
        CommerceApiKeyPrincipalHelper.IsApiKeyPrincipal(authResult.Principal).ShouldBeTrue();
        CommerceApiKeyPrincipalHelper.GetPermissions(authResult.Principal).ShouldContain(MerchelloPermissions.Orders.Read);

        // 4) Valid Authorization: Bearer mk_* succeeds (#2 of 2)
        var okBearerCtx = CreateApiContext("/umbraco/api/v1/orders", services);
        okBearerCtx.Request.Headers.Authorization = $"Bearer {rawKey}";
        await middleware.InvokeAsync(okBearerCtx);
        nextCalled.ShouldBe(3);
        okBearerCtx.Response.Headers["X-RateLimit-Remaining"].ToString().ShouldBe("0");

        // 5) Third request within same window hits 429 with Retry-After
        var limitedCtx = CreateApiContext("/umbraco/api/v1/orders", services);
        limitedCtx.Request.Headers[CommerceApiKeyAuthenticationDefaults.HeaderName] = rawKey;
        await middleware.InvokeAsync(limitedCtx);
        limitedCtx.Response.StatusCode.ShouldBe(StatusCodes.Status429TooManyRequests);
        limitedCtx.Response.Headers.RetryAfter.ToString().ShouldNotBeNullOrWhiteSpace();
        nextCalled.ShouldBe(3);
    }

    [Fact]
    public async Task PermissionHandler_EnforcesApiKeyScopesStrictlyEvenInLegacyMode_AndBlocksSelfManagement()
    {
        var key = new CommerceApiKey
        {
            Id = Guid.NewGuid(),
            Name = "Catalog Reader",
            KeyPrefix = "mk_live_12345678",
            PermissionsJson = JsonSerializer.Serialize(new[] { MerchelloPermissions.Catalog.Read })
        };
        var principal = CommerceApiKeyPrincipalHelper.CreatePrincipal(key);

        // Even with EnforcementMode = LegacySectionOnly, API keys MUST obey exact granted scopes
        var legacyOptions = new MerchelloAuthorizationOptions { EnforcementMode = MerchelloAuthorizationEnforcementMode.LegacySectionOnly };
        var permHandler = new MerchelloPermissionAuthorizationHandler(
            Mock.Of<IAuthorizationHelper>(),
            Mock.Of<IMerchelloPermissionEvaluator>(),
            Mock.Of<IOptionsMonitor<MerchelloAuthorizationOptions>>(m => m.CurrentValue == legacyOptions),
            NullLogger<MerchelloPermissionAuthorizationHandler>.Instance);

        var catalogReq = new MerchelloPermissionRequirement(MerchelloPermissions.Catalog.Read);
        var catalogCtx = new AuthorizationHandlerContext([catalogReq], principal, resource: null);
        await permHandler.HandleAsync(catalogCtx);
        catalogCtx.HasSucceeded.ShouldBeTrue();

        var ordersWriteReq = new MerchelloPermissionRequirement(MerchelloPermissions.Orders.Write);
        var ordersWriteCtx = new AuthorizationHandlerContext([ordersWriteReq], principal, resource: null);
        await permHandler.HandleAsync(ordersWriteCtx);
        ordersWriteCtx.HasSucceeded.ShouldBeFalse();

        // ApiKeysApiController rejects M2M API keys with 403 Forbidden (no self-management)
        var controller = new ApiKeysApiController(_apiKeyService)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            }
        };
        var listResult = await controller.ListApiKeys();
        listResult.ShouldBeOfType<ObjectResult>().StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public async Task StoreContextMiddleware_PinsStoreScopedApiKey_AndRejectsCrossStoreRequestsWith403()
    {
        var defaultStore = (await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "UK Store",
            StoreKey = "uk",
            StoreCurrencyCode = "GBP",
            DefaultShippingCountry = "GB"
        })).ResultObject!;
        var secondStoreResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = "EU Store",
            StoreKey = "eu",
            StoreCurrencyCode = "EUR",
            DefaultShippingCountry = "DE"
        });
        secondStoreResult.Success.ShouldBeTrue();
        var euStore = secondStoreResult.ResultObject!;

        var pinnedKey = new CommerceApiKey
        {
            Id = Guid.NewGuid(),
            StoreId = euStore.Id,
            Name = "EU ERP Sync",
            KeyPrefix = "mk_live_eustore1",
            PermissionsJson = JsonSerializer.Serialize(new[] { MerchelloPermissions.Orders.Read })
        };
        var principal = CommerceApiKeyPrincipalHelper.CreatePrincipal(pinnedKey);
        var permissionEvaluator = _fixture.GetService<IMerchelloPermissionEvaluator>();

        Guid? observedStoreId = null;
        var storeMiddleware = new MerchelloStoreContextMiddleware(
            ctx =>
            {
                observedStoreId = _storeContext.CurrentStoreId;
                return Task.CompletedTask;
            },
            NullLogger<MerchelloStoreContextMiddleware>.Instance);

        // No X-Merchello-Store header -> automatically binds to pinned EU store
        var implicitCtx = CreateApiContext("/umbraco/api/v1/orders");
        implicitCtx.User = principal;
        implicitCtx.Items[CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey] = pinnedKey;
        await storeMiddleware.InvokeAsync(implicitCtx, _storeContext, _multiStoreService, permissionEvaluator);
        observedStoreId.ShouldBe(euStore.Id);

        // Requesting another store via X-Merchello-Store -> 403 Forbidden
        var crossStoreCtx = CreateApiContext("/umbraco/api/v1/orders");
        crossStoreCtx.User = principal;
        crossStoreCtx.Items[CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey] = pinnedKey;
        crossStoreCtx.Request.Headers["X-Merchello-Store"] = defaultStore!.Id.ToString("D");
        await storeMiddleware.InvokeAsync(crossStoreCtx, _storeContext, _multiStoreService, permissionEvaluator);
        crossStoreCtx.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);

        // Requesting "all" stores -> 403 Forbidden
        var allStoresCtx = CreateApiContext("/umbraco/api/v1/orders");
        allStoresCtx.User = principal;
        allStoresCtx.Items[CommerceApiKeyAuthenticationDefaults.AuthenticatedKeyItemKey] = pinnedKey;
        allStoresCtx.Request.Headers["X-Merchello-Store"] = "all";
        await storeMiddleware.InvokeAsync(allStoresCtx, _storeContext, _multiStoreService, permissionEvaluator);
        allStoresCtx.Response.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
    }

    [Fact]
    public void AuditUserContext_ResolvesM2MApiKeyActorAndCorrelationId()
    {
        var keyId = Guid.NewGuid();
        var key = new CommerceApiKey
        {
            Id = keyId,
            Name = "Warehouse Sync",
            KeyPrefix = "mk_live_whsync01",
            PermissionsJson = JsonSerializer.Serialize(new[] { MerchelloPermissions.Catalog.Write })
        };

        var httpContext = CreateApiContext("/umbraco/api/v1/inventory");
        httpContext.User = CommerceApiKeyPrincipalHelper.CreatePrincipal(key);
        httpContext.Connection.RemoteIpAddress = IPAddress.Parse("10.20.30.40");
        httpContext.Request.Headers.UserAgent = "ERP-Client/2.1";

        var accessor = new HttpContextAccessor { HttpContext = httpContext };
        var auditUserContext = new AuditUserContext(accessor);

        var actor = auditUserContext.GetCurrentActor();
        actor.UserId.ShouldBeNull();
        actor.UserName.ShouldBe("API Key: Warehouse Sync (mk_live_whsync01)");
        actor.Source.ShouldBe("API");
        actor.IpAddress.ShouldBe("10.20.30.40");
        actor.UserAgent.ShouldBe("ERP-Client/2.1");
        actor.CorrelationId.ShouldNotBeNull();
    }

    [Fact]
    public async Task AuditHardening_DualCredentialsReturn400_UpdateGuardsSupersetKey_AndEmptyDescriptionClears()
    {
        var admin = CreateMockUser("Admin", "admin@example.com", isAdmin: true, permissions: MerchelloPermissions.All);
        var limitedSettingsUser = CreateMockUser(
            "Settings Ops",
            "settings@example.com",
            isAdmin: false,
            permissions: [MerchelloPermissions.Settings.Read, MerchelloPermissions.Settings.Write]);

        var created = await _apiKeyService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "High Privilege Sync",
            Description = "Initial notes",
            Permissions = [MerchelloPermissions.Orders.Read, MerchelloPermissions.Customers.Read],
            AllowedIpCidrs = ["10.0.0.0/8"],
            AuthorizingUser = admin
        });
        created.Success.ShouldBeTrue();
        var keyDto = created.ResultObject!.ApiKey;

        // Non-escalation: caller lacking Customers.Read cannot clear IP allowlist even with Permissions = null
        var escalatedUpdate = await _apiKeyService.UpdateAsync(new UpdateCommerceApiKeyParameters
        {
            Id = keyDto.Id,
            AllowedIpCidrs = [],
            AuthorizingUser = limitedSettingsUser
        });
        escalatedUpdate.Success.ShouldBeFalse();

        // Admin sending empty string Description clears it cleanly to null
        var clearDesc = await _apiKeyService.UpdateAsync(new UpdateCommerceApiKeyParameters
        {
            Id = keyDto.Id,
            Description = "",
            AuthorizingUser = admin
        });
        clearDesc.Success.ShouldBeTrue();
        clearDesc.ResultObject!.Description.ShouldBeNull();

        // Middleware rejects ambiguous dual-credential requests with 400 Bad Request
        var services = new ServiceCollection()
            .AddSingleton(_apiKeyService)
            .AddSingleton<IRateLimiter>(new AtomicRateLimiter())
            .BuildServiceProvider();

        var nextCalled = false;
        var middleware = new CommerceApiKeyMiddleware(_ =>
        {
            nextCalled = true;
            return Task.CompletedTask;
        });

        var dualCtx = CreateApiContext("/umbraco/api/v1/orders", services);
        dualCtx.Request.Headers[CommerceApiKeyAuthenticationDefaults.HeaderName] = created.ResultObject.PlaintextKey;
        dualCtx.Request.Headers.Authorization = "Bearer some_other_token";

        await middleware.InvokeAsync(dualCtx);
        dualCtx.Response.StatusCode.ShouldBe(StatusCodes.Status400BadRequest);
        nextCalled.ShouldBeFalse();
    }

    private static DefaultHttpContext CreateApiContext(string path, IServiceProvider? requestServices = null)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Path = path;
        ctx.Request.Method = "GET";
        ctx.Response.Body = new MemoryStream();
        if (requestServices != null)
        {
            ctx.RequestServices = requestServices;
        }
        return ctx;
    }

    private static IUser CreateMockUser(
        string name,
        string email,
        bool isAdmin,
        IEnumerable<string> permissions)
    {
        var groupMock = new Mock<IReadOnlyUserGroup>();
        groupMock.SetupGet(g => g.Alias).Returns(isAdmin ? "admin" : "ops");
        groupMock.SetupGet(g => g.AllowedSections).Returns([Constants.Sections.Merchello]);
        groupMock.SetupGet(g => g.Permissions).Returns(permissions.ToHashSet(StringComparer.Ordinal));

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Name).Returns(name);
        userMock.SetupGet(u => u.Email).Returns(email);
        userMock.SetupGet(u => u.Username).Returns(email);
        userMock.SetupGet(u => u.IsApproved).Returns(true);
        userMock.SetupGet(u => u.IsLockedOut).Returns(false);
        userMock.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        userMock.SetupGet(u => u.Groups).Returns([groupMock.Object]);
        return userMock.Object;
    }
}
