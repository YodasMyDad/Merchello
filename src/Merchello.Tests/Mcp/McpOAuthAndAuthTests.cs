using System.Text.Json;
using System.Web;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Models.Membership.Permissions;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class McpOAuthAndAuthTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public McpOAuthAndAuthTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task FullOAuth21Flow_DcrConsentPkceRefreshRotationAndReuseDetection_WorksEndToEnd()
    {
        var userKey = Guid.NewGuid();
        var activeUser = CreateUser(
            userKey,
            "merchant-admin",
            hasMerchelloSection: true,
            isApproved: true,
            isLockedOut: false,
            MerchelloPermissions.Settings.Read,
            MerchelloPermissions.Settings.Write,
            MerchelloPermissions.Catalog.Read);

        var harness = CreateHarness(
            mcpEnabled: true,
            allowWriteProposals: true,
            hostAllowEnable: true,
            userLookup: _ => activeUser);

        // 1. Dynamic Client Registration (RFC 7591)
        const string redirectUri = "https://claude.ai/api/mcp/auth_callback";
        var dcrResult = await harness.OAuthService.RegisterClientAsync(new RegisterMcpOAuthClientParameters
        {
            ClientName = "Claude.ai",
            RedirectUris = [redirectUri],
            TokenEndpointAuthMethod = "none",
            ClientIpAddress = "203.0.113.10"
        });
        dcrResult.Success.ShouldBeTrue();
        var client = dcrResult.ResultObject!;
        client.ClientId.ShouldStartWith(McpCryptoHelper.ClientIdPrefix);
        client.ClientSecret.ShouldBeNull();

        // 2. Authorize Request (PKCE S256)
        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-extra123";
        var challenge = McpCryptoHelper.ComputePkceS256Challenge(verifier);
        var authReqResult = await harness.OAuthService.CreateAuthorizeRequestAsync(new ValidateMcpOAuthAuthorizeParameters
        {
            ClientId = client.ClientId,
            RedirectUri = redirectUri,
            ResponseType = "code",
            CodeChallenge = challenge,
            CodeChallengeMethod = "S256",
            Scope = "mcp:read setup:read setup:stage catalog:read",
            State = "csrf-state-123"
        });
        authReqResult.Success.ShouldBeTrue();
        var authReq = authReqResult.ResultObject!;

        // 3. Backoffice Consent Inspection
        var consentResult = await harness.OAuthService.GetAuthorizeRequestForConsentAsync(authReq.Id, activeUser);
        consentResult.Success.ShouldBeTrue();
        consentResult.ResultObject!.ClientName.ShouldBe("Claude.ai");
        consentResult.ResultObject.Scopes.ShouldAllBe(s => s.UserCanGrant);

        // 4. Backoffice Approve
        var approveResult = await harness.OAuthService.ApproveAuthorizeRequestAsync(
            authReq.Id,
            ["setup:read", "setup:stage", "catalog:read"],
            activeUser);
        approveResult.Success.ShouldBeTrue();
        var callbackUri = new Uri(approveResult.ResultObject!.RedirectUrl);
        var query = HttpUtility.ParseQueryString(callbackUri.Query);
        query["state"].ShouldBe("csrf-state-123");
        var authCode = query["code"];
        authCode.ShouldNotBeNullOrWhiteSpace();
        authCode!.ShouldStartWith(McpCryptoHelper.AuthCodePrefix);

        // 5. Tampered PKCE verifier fails without burning the code
        var badPkce = await harness.OAuthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "authorization_code",
            Code = authCode,
            RedirectUri = redirectUri,
            CodeVerifier = "wrong-verifier-with-sufficient-length-000000000000000",
            ClientId = client.ClientId
        });
        badPkce.Success.ShouldBeFalse();
        badPkce.Error.ShouldBe("invalid_grant");

        // 6. Valid PKCE token exchange succeeds
        var tokenResult = await harness.OAuthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "authorization_code",
            Code = authCode,
            RedirectUri = redirectUri,
            CodeVerifier = verifier,
            ClientId = client.ClientId,
            ClientIpAddress = "203.0.113.10"
        });
        tokenResult.Success.ShouldBeTrue();
        var token1 = tokenResult.Response!;
        token1.AccessToken.ShouldStartWith(McpCryptoHelper.AccessTokenPrefix);
        token1.RefreshToken.ShouldStartWith(McpCryptoHelper.RefreshTokenPrefix);

        // 7. Replaying the same authorization code fails (single-use atomic CAS)
        var replayCode = await harness.OAuthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "authorization_code",
            Code = authCode,
            RedirectUri = redirectUri,
            CodeVerifier = verifier,
            ClientId = client.ClientId
        });
        replayCode.Success.ShouldBeFalse();
        replayCode.Error.ShouldBe("invalid_grant");

        // 8. Authenticate with issued access token
        var authOutcome = await harness.Authenticator.AuthenticateAsync($"Bearer {token1.AccessToken}", "203.0.113.10");
        authOutcome.IsAuthenticated.ShouldBeTrue();
        authOutcome.Context!.CredentialKind.ShouldBe("oauth");
        authOutcome.Context.HasScope(McpScopes.SetupRead).ShouldBeTrue();
        authOutcome.Context.HasScope(McpScopes.SetupStage).ShouldBeTrue();
        authOutcome.Context.HasScope(McpScopes.OrdersRead).ShouldBeFalse();

        // 9. Rotate refresh token
        var refreshResult = await harness.OAuthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = token1.RefreshToken,
            ClientId = client.ClientId,
            ClientIpAddress = "203.0.113.10"
        });
        refreshResult.Success.ShouldBeTrue();
        var token2 = refreshResult.Response!;
        token2.AccessToken.ShouldNotBe(token1.AccessToken);
        token2.RefreshToken.ShouldNotBe(token1.RefreshToken);

        // Old access token is immediately invalidated; new access token authenticates cleanly
        (await harness.Authenticator.AuthenticateAsync($"Bearer {token1.AccessToken}", "203.0.113.10"))
            .IsAuthenticated.ShouldBeFalse();
        (await harness.Authenticator.AuthenticateAsync($"Bearer {token2.AccessToken}", "203.0.113.10"))
            .IsAuthenticated.ShouldBeTrue();

        // 10. REPLAYING OLD REFRESH TOKEN revokes the ENTIRE grant family & writes security audit event!
        var replayRefresh = await harness.OAuthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = token1.RefreshToken,
            ClientId = client.ClientId,
            ClientIpAddress = "198.51.100.77"
        });
        replayRefresh.Success.ShouldBeFalse();
        replayRefresh.Error.ShouldBe("invalid_grant");

        // Even the newer valid token2 must now be revoked!
        var postReuseAuth = await harness.Authenticator.AuthenticateAsync($"Bearer {token2.AccessToken}", "203.0.113.10");
        postReuseAuth.IsAuthenticated.ShouldBeFalse();

        _fixture.DbContext.ChangeTracker.Clear();
        var securityAudit = await _fixture.DbContext.AuditTrailEntries
            .AsNoTracking()
            .FirstOrDefaultAsync(a => a.ActionDescription == "mcp.oauth.refresh_token_reuse_detected");
        securityAudit.ShouldNotBeNull();
        securityAudit.Source.ShouldBe("mcp");
    }

    [Fact]
    public async Task ApiKeyCreation_FailsWhenUserLacksUnderlyingPermissions()
    {
        var limitedUser = CreateUser(
            Guid.NewGuid(),
            "catalog-viewer",
            hasMerchelloSection: true,
            isApproved: true,
            isLockedOut: false,
            MerchelloPermissions.Catalog.Read);

        var harness = CreateHarness(
            mcpEnabled: true,
            allowWriteProposals: true,
            hostAllowEnable: true,
            userLookup: _ => limitedUser);

        // Requesting catalog:stage without Catalog.Write must fail
        var escalationAttempt = await harness.ApiKeyService.CreateApiKeyAsync(new CreateMcpApiKeyParameters
        {
            Name = "Escalated Key",
            Scopes = [McpScopes.CatalogStage],
            AuthorizingUser = limitedUser
        });
        escalationAttempt.Success.ShouldBeFalse();

        // Requesting orders:read without Orders.Read must fail
        var crossDomainAttempt = await harness.ApiKeyService.CreateApiKeyAsync(new CreateMcpApiKeyParameters
        {
            Name = "Cross Domain Key",
            Scopes = [McpScopes.OrdersRead],
            AuthorizingUser = limitedUser
        });
        crossDomainAttempt.Success.ShouldBeFalse();

        // Requesting catalog:read succeeds
        var validResult = await harness.ApiKeyService.CreateApiKeyAsync(new CreateMcpApiKeyParameters
        {
            Name = "Catalog Reader Key",
            Scopes = [McpScopes.CatalogRead],
            AuthorizingUser = limitedUser
        });
        validResult.Success.ShouldBeTrue();
        validResult.ResultObject!.PlaintextKey.ShouldStartWith(McpCryptoHelper.ApiKeyPrefix);
        validResult.ResultObject.ApiKey.Scopes.ShouldContain(McpScopes.CatalogRead);
        validResult.ResultObject.ApiKey.Scopes.ShouldContain(McpScopes.McpRead);
    }

    [Fact]
    public async Task DisablingOrRemovingUserPermissions_ImmediatelyBlocksSubsequentMcpCalls()
    {
        var userKey = Guid.NewGuid();
        var currentUser = CreateUser(
            userKey,
            "ops-user",
            hasMerchelloSection: true,
            isApproved: true,
            isLockedOut: false,
            MerchelloPermissions.Catalog.Read,
            MerchelloPermissions.Orders.Read);

        var harness = CreateHarness(
            mcpEnabled: true,
            allowWriteProposals: false,
            hostAllowEnable: true,
            userLookup: _ => currentUser);

        var created = await harness.ApiKeyService.CreateApiKeyAsync(new CreateMcpApiKeyParameters
        {
            Name = "Ops Key",
            Scopes = [McpScopes.CatalogRead, McpScopes.OrdersRead],
            AuthorizingUser = currentUser
        });
        created.Success.ShouldBeTrue();
        var rawKey = created.ResultObject!.PlaintextKey;

        // Works while user has both permissions
        var ok1 = await harness.Authenticator.AuthenticateAsync($"Bearer {rawKey}", "127.0.0.1");
        ok1.IsAuthenticated.ShouldBeTrue();
        ok1.Context!.HasScope(McpScopes.CatalogRead).ShouldBeTrue();
        ok1.Context.HasScope(McpScopes.OrdersRead).ShouldBeTrue();

        // Admin removes Orders.Read from user -> immediately dropped from effective scopes!
        currentUser = CreateUser(
            userKey,
            "ops-user",
            hasMerchelloSection: true,
            isApproved: true,
            isLockedOut: false,
            MerchelloPermissions.Catalog.Read);

        var narrowed = await harness.Authenticator.AuthenticateAsync($"Bearer {rawKey}", "127.0.0.1");
        narrowed.IsAuthenticated.ShouldBeTrue();
        narrowed.Context!.HasScope(McpScopes.CatalogRead).ShouldBeTrue();
        narrowed.Context.HasScope(McpScopes.OrdersRead).ShouldBeFalse();

        // Admin removes remaining Catalog.Read -> all functional scopes gone -> immediately blocked!
        currentUser = CreateUser(
            userKey,
            "ops-user",
            hasMerchelloSection: true,
            isApproved: true,
            isLockedOut: false);

        var noPerms = await harness.Authenticator.AuthenticateAsync($"Bearer {rawKey}", "127.0.0.1");
        noPerms.IsAuthenticated.ShouldBeFalse();
        noPerms.Status.ShouldBe(McpAuthStatus.UserUnavailable);

        // Restoring permissions but locking out user -> immediately blocked!
        currentUser = CreateUser(
            userKey,
            "ops-user",
            hasMerchelloSection: true,
            isApproved: true,
            isLockedOut: true,
            MerchelloPermissions.Catalog.Read);

        var lockedOut = await harness.Authenticator.AuthenticateAsync($"Bearer {rawKey}", "127.0.0.1");
        lockedOut.IsAuthenticated.ShouldBeFalse();
        lockedOut.Status.ShouldBe(McpAuthStatus.UserUnavailable);
    }

    [Theory]
    [InlineData(false, true)]  // DB toggle off, host allows
    [InlineData(true, false)]  // DB toggle on, host kill-switch off
    [InlineData(false, false)] // Both off
    public async Task KillSwitches_Return404AcrossWellKnownOAuthAndAuthenticator(bool storeEnabled, bool hostAllowEnable)
    {
        var harness = CreateHarness(
            mcpEnabled: storeEnabled,
            allowWriteProposals: true,
            hostAllowEnable: hostAllowEnable,
            userLookup: _ => null);

        var wellKnown = new McpWellKnownController(harness.OAuthService, harness.StoreSettingsService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var oauthController = new McpOAuthController(harness.OAuthService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await wellKnown.GetProtectedResourceMetadata()).ShouldBeOfType<NotFoundResult>();
        (await wellKnown.GetAuthorizationServerMetadata()).ShouldBeOfType<NotFoundResult>();
        (await oauthController.RegisterClient(new McpOAuthClientRegistrationRequestDto
        {
            ClientName = "Test",
            RedirectUris = ["https://claude.ai/api/mcp/auth_callback"]
        })).ShouldBeOfType<NotFoundResult>();
        (await oauthController.Authorize("cid", "https://claude.ai/api/mcp/auth_callback", "code", "challenge", "S256", null, null))
            .ShouldBeOfType<NotFoundResult>();
        (await oauthController.ExchangeToken()).ShouldBeOfType<NotFoundResult>();
        (await oauthController.RevokeToken()).ShouldBeOfType<NotFoundResult>();

        var authOutcome = await harness.Authenticator.AuthenticateAsync("Bearer mch_live_anything", "127.0.0.1");
        authOutcome.Status.ShouldBe(McpAuthStatus.Disabled);
    }

    [Fact]
    public async Task WellKnownController_McpRoutesReturnValidRfc9728AndRfc8414MetadataWhenEnabled()
    {
        var harness = CreateHarness(
            mcpEnabled: true,
            allowWriteProposals: false,
            hostAllowEnable: true,
            userLookup: _ => null,
            publicBaseUrl: "https://shop.example.com");

        var controller = new McpWellKnownController(harness.OAuthService, harness.StoreSettingsService)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        var resourceResult = (await controller.GetProtectedResourceMetadata()).ShouldBeOfType<OkObjectResult>();
        var resourceJson = JsonSerializer.Serialize(resourceResult.Value);
        using var resourceDoc = JsonDocument.Parse(resourceJson);
        resourceDoc.RootElement.GetProperty("resource").GetString().ShouldBe("https://shop.example.com/merchello/mcp");
        resourceDoc.RootElement.GetProperty("authorization_servers")[0].GetString().ShouldBe("https://shop.example.com/merchello/oauth");

        var authServerResult = (await controller.GetAuthorizationServerMetadata()).ShouldBeOfType<OkObjectResult>();
        var authJson = JsonSerializer.Serialize(authServerResult.Value);
        using var authDoc = JsonDocument.Parse(authJson);
        authDoc.RootElement.GetProperty("issuer").GetString().ShouldBe("https://shop.example.com/merchello/oauth");
        authDoc.RootElement.GetProperty("registration_endpoint").GetString().ShouldBe("https://shop.example.com/merchello/oauth/register");
        authDoc.RootElement.GetProperty("code_challenge_methods_supported")[0].GetString().ShouldBe("S256");

        // Write scopes must NOT be advertised while AllowWriteProposals = false
        var scopes = authDoc.RootElement.GetProperty("scopes_supported")
            .EnumerateArray()
            .Select(e => e.GetString()!)
            .ToList();
        scopes.ShouldContain(McpScopes.McpRead);
        scopes.ShouldContain(McpScopes.SetupRead);
        scopes.ShouldNotContain(McpScopes.SetupStage);
    }

    [Fact]
    public async Task McpMaintenanceService_ExpiresProposalsScrubsOldPayloadsAndPurgesStaleRecords()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var maintenance = new McpMaintenanceService(scopeProvider);
        var now = DateTime.UtcNow;

        var proposalFactory = _fixture.GetService<McpActionProposalFactory>();
        var authReqFactory = _fixture.GetService<McpOAuthAuthorizeRequestFactory>();
        var authCodeFactory = _fixture.GetService<McpOAuthAuthorizationCodeFactory>();
        var grantFactory = _fixture.GetService<McpOAuthGrantFactory>();

        // 1. Overdue pending proposal -> should transition to Expired
        var overduePending = proposalFactory.Create(new CreateMcpActionProposalParameters
        {
            ActionKind = McpActionKind.UpdateStoreSettings,
            Title = "Overdue",
            Summary = "Expired pending",
            PayloadJson = "{\"a\":1}",
            PreviewJson = "{\"changes\":[]}",
            SnapshotHash = "h1",
            ReviewPath = "/umbraco",
            CredentialKind = "oauth",
            CredentialId = "g1",
            ExpiresAtUtc = now.AddMinutes(-5)
        });

        // 2. Old executed proposal (>90d) -> PayloadJson & PreviewJson should be nulled
        var oldExecuted = proposalFactory.Create(new CreateMcpActionProposalParameters
        {
            ActionKind = McpActionKind.UpdateStoreSettings,
            Title = "Old Executed",
            Summary = "Completed 100 days ago",
            PayloadJson = "{\"sensitive\":false}",
            PreviewJson = "{\"changes\":[]}",
            SnapshotHash = "h2",
            ReviewPath = "/umbraco",
            CredentialKind = "oauth",
            CredentialId = "g1",
            ExpiresAtUtc = now.AddDays(-100)
        });
        oldExecuted.Status = McpProposalStatus.Executed;
        oldExecuted.DateUpdatedUtc = now.AddDays(-100);

        // 3. Stale authorize request (>24h expired) -> deleted
        var oldAuthReq = authReqFactory.Create(new CreateMcpOAuthAuthorizeRequestParameters
        {
            ClientId = "cid",
            ClientName = "Old",
            RedirectUri = "https://claude.ai/api/mcp/auth_callback",
            CodeChallenge = McpCryptoHelper.ComputePkceS256Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"),
            RequestedScopesJson = "[\"mcp:read\"]",
            ExpiresAtUtc = now.AddHours(-30)
        });

        // 4. Stale auth code (>24h expired) -> deleted
        var oldAuthCode = authCodeFactory.Create(new CreateMcpOAuthAuthorizationCodeParameters
        {
            CodeHash = McpCryptoHelper.ComputeSha256Hex("old-code"),
            ClientId = "cid",
            UserKey = Guid.NewGuid(),
            UserName = "admin",
            RedirectUri = "https://claude.ai/api/mcp/auth_callback",
            CodeChallenge = McpCryptoHelper.ComputePkceS256Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"),
            ScopesJson = "[\"mcp:read\"]",
            ExpiresAtUtc = now.AddHours(-30)
        });

        // 5. Old revoked grant (>90d) -> deleted
        var oldRevokedGrant = grantFactory.Create(new CreateMcpOAuthGrantParameters
        {
            ClientId = "cid",
            ClientName = "Old",
            UserKey = Guid.NewGuid(),
            UserName = "admin",
            ScopesJson = "[\"mcp:read\"]",
            AccessTokenPrefix = "mch_mcp_old",
            AccessTokenHash = McpCryptoHelper.ComputeSha256Hex("old-at"),
            AccessTokenExpiresAtUtc = now.AddDays(-100),
            RefreshTokenHash = McpCryptoHelper.ComputeSha256Hex("old-rt"),
            RefreshTokenExpiresAtUtc = now.AddDays(-10)
        });
        oldRevokedGrant.RevokedAtUtc = now.AddDays(-95);

        _fixture.DbContext.McpActionProposals.AddRange(overduePending, oldExecuted);
        _fixture.DbContext.McpOAuthAuthorizeRequests.Add(oldAuthReq);
        _fixture.DbContext.McpOAuthAuthorizationCodes.Add(oldAuthCode);
        _fixture.DbContext.McpOAuthGrants.Add(oldRevokedGrant);
        await _fixture.DbContext.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var result = await maintenance.RunCleanupAsync();

        result.ExpiredProposalsCount.ShouldBe(1);
        result.ScrubbedProposalPayloadsCount.ShouldBe(1);
        result.DeletedAuthorizeRequestsCount.ShouldBe(1);
        result.DeletedAuthCodesCount.ShouldBe(1);
        result.PurgedGrantsCount.ShouldBe(1);

        var reloadedOverdue = await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(x => x.Id == overduePending.Id);
        reloadedOverdue.Status.ShouldBe(McpProposalStatus.Expired);

        var reloadedOld = await _fixture.DbContext.McpActionProposals.AsNoTracking().SingleAsync(x => x.Id == oldExecuted.Id);
        reloadedOld.PayloadJson.ShouldBeNull();
        reloadedOld.PreviewJson.ShouldBeNull();
    }

    private (
        McpOAuthService OAuthService,
        McpApiKeyService ApiKeyService,
        McpRequestAuthenticator Authenticator,
        IMerchelloStoreSettingsService StoreSettingsService) CreateHarness(
        bool mcpEnabled,
        bool allowWriteProposals,
        bool hostAllowEnable,
        Func<Guid, IUser?> userLookup,
        string? publicBaseUrl = null)
    {
        var runtimeSettings = new MerchelloStoreRuntimeSettings
        {
            Mcp = new MerchelloStoreMcpSettings
            {
                Enabled = mcpEnabled,
                AllowWriteProposals = allowWriteProposals,
                PublicBaseUrl = publicBaseUrl,
                DailyToolCallQuota = 2000,
                DefaultRateLimitPerMinute = 60
            }
        };

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettings()).Returns(runtimeSettings);
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(runtimeSettings);

        var mcpOptionsMonitor = new Mock<IOptionsMonitor<McpOptions>>();
        mcpOptionsMonitor.SetupGet(m => m.CurrentValue).Returns(new McpOptions
        {
            AllowEnable = hostAllowEnable
        });

        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(It.IsAny<Guid>()))
            .ReturnsAsync((Guid key) => userLookup(key));

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var permissionEvaluator = _fixture.GetService<IMerchelloPermissionEvaluator>();
        var auditService = _fixture.GetService<IMcpAuditService>();
        var rateLimiter = new AtomicRateLimiter();

        var apiKeyService = new McpApiKeyService(
            scopeProvider,
            _fixture.GetService<McpApiKeyFactory>(),
            storeSettingsMock.Object,
            permissionEvaluator,
            auditService);

        var oauthService = new McpOAuthService(
            scopeProvider,
            _fixture.GetService<McpOAuthClientFactory>(),
            _fixture.GetService<McpOAuthAuthorizeRequestFactory>(),
            _fixture.GetService<McpOAuthAuthorizationCodeFactory>(),
            _fixture.GetService<McpOAuthGrantFactory>(),
            storeSettingsMock.Object,
            permissionEvaluator,
            userServiceMock.Object,
            rateLimiter,
            auditService,
            mcpOptionsMonitor.Object);

        var authenticator = new McpRequestAuthenticator(
            scopeProvider,
            apiKeyService,
            storeSettingsMock.Object,
            permissionEvaluator,
            userServiceMock.Object,
            rateLimiter,
            mcpOptionsMonitor.Object);

        return (oauthService, apiKeyService, authenticator, storeSettingsMock.Object);
    }

    private static IUser CreateUser(
        Guid key,
        string username,
        bool hasMerchelloSection,
        bool isApproved,
        bool isLockedOut,
        params string[] permissions)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Alias).Returns("merchello-editors");
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(key);
        user.SetupGet(u => u.Username).Returns(username);
        user.SetupGet(u => u.Name).Returns(username);
        user.SetupGet(u => u.IsApproved).Returns(isApproved);
        user.SetupGet(u => u.IsLockedOut).Returns(isLockedOut);
        user.SetupGet(u => u.AllowedSections).Returns(hasMerchelloSection ? [Constants.Sections.Merchello] : ["content"]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }
}
