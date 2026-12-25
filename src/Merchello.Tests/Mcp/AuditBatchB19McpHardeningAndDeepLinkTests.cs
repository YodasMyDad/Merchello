using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Web;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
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
public class AuditBatchB19McpHardeningAndDeepLinkTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB19McpHardeningAndDeepLinkTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S11_05_ExecuteAsync_ConcurrentDistinctProposals_EnforcesMaxAffectedRecordsPerDay()
    {
        var user = CreateAdminUser("admin-velocity");
        var barrier = new SemaphoreSlim(0, 3);
        var executedCount = 0;

        var handlerMock = new Mock<IMcpProposalHandler>();
        handlerMock.SetupGet(h => h.ActionKind).Returns(McpActionKind.BulkCatalogUpdate);
        handlerMock.SetupGet(h => h.RequiredPermissions).Returns([MerchelloPermissions.Catalog.Write]);
        handlerMock.SetupGet(h => h.RequiresTypedConfirm).Returns(false);
        handlerMock.SetupGet(h => h.RequiresAdministrator).Returns(false);
        handlerMock.Setup(h => h.RequiresGlobalResourceAuthorization(It.IsAny<JsonElement>(), It.IsAny<IStoreContext?>()))
            .Returns(false);
        handlerMock.Setup(h => h.ReadCurrentStateAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(McpProposalState.ForNew("Test"));
        handlerMock.Setup(h => h.ComputeSnapshotHashAsync(It.IsAny<JsonElement>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("snap-1");
        handlerMock.Setup(h => h.ExecuteAsync(It.IsAny<McpActionProposal>(), It.IsAny<McpProposalExecuteContext>(), It.IsAny<CancellationToken>()))
            .Returns(async () =>
            {
                Interlocked.Increment(ref executedCount);
                await Task.Delay(50);
                return new CrudResult<object> { ResultObject = new { ok = true } };
            });

        var options = CreateOptions(maxExecutionsPerHour: 20, maxAffectedRecordsPerDay: 150);
        var proposalService = CreateProposalService(
            [handlerMock.Object],
            options,
            storeSettings: CreateRuntimeSettings(mcpEnabled: true, allowWriteProposals: true));

        // Seed 3 distinct pending proposals each affecting 100 records (cap is 150/day -> only 1 may execute)
        var proposalIds = new List<Guid>();
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var factory = _fixture.GetService<McpActionProposalFactory>();
        var now = DateTime.UtcNow;

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                for (var i = 0; i < 3; i++)
                {
                    var p = factory.Create(new CreateMcpActionProposalParameters
                    {
                        ActionKind = McpActionKind.BulkCatalogUpdate,
                        Mode = McpProposalMode.DirectExecute,
                        Title = $"Bulk Update {i}",
                        Summary = "Test",
                        PayloadJson = "{}",
                        PreviewJson = """{"formatVersion":2}""",
                        TargetIdsJson = "[]",
                        AffectedCount = 100,
                        SnapshotHash = "snap-1",
                        RequiredPermissionsJson = JsonSerializer.Serialize(new[] { MerchelloPermissions.Catalog.Write }),
                        ReviewPath = "/umbraco",
                        CredentialKind = "oauth",
                        CredentialId = Guid.NewGuid().ToString("D"),
                        CreatedByUserKey = user.Key,
                        CreatedByUserName = user.Username,
                        ExpiresAtUtc = now.AddMinutes(30)
                    });
                    db.McpActionProposals.Add(p);
                    proposalIds.Add(p.Id);
                }

                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var tasks = proposalIds.Select(id => Task.Run(async () =>
        {
            await barrier.WaitAsync();
            return await proposalService.ExecuteAsync(id, null, user, "https://shop.example.com");
        })).ToArray();

        barrier.Release(3);
        var outcomes = await Task.WhenAll(tasks);

        outcomes.Count(o => o.Succeeded).ShouldBe(1);
        outcomes.Count(o => !o.Succeeded && o.StatusCode == 429 && o.ErrorCode == "blast_radius_cap_exceeded").ShouldBe(2);
        executedCount.ShouldBe(1);
    }

    [Fact]
    public async Task S11_06_McpProposalService_ArchivedAndOrphanedStores_FailClosed()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-archived",
            DisplayName = "Store B Archived",
            StoreCurrencyCode = "GBP"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        // Archive Store B
        var archiveRes = await multiStoreService.ArchiveStoreAsync(storeB.Id);
        archiveRes.Success.ShouldBeTrue();

        var user = CreateAdminUser("admin-archived");
        var handlerMock = new Mock<IMcpProposalHandler>();
        handlerMock.SetupGet(h => h.ActionKind).Returns(McpActionKind.UpdateProduct);
        handlerMock.SetupGet(h => h.RequiredPermissions).Returns([MerchelloPermissions.Catalog.Write]);

        var storeContext = new StoreContext();
        var proposalService = CreateProposalService(
            [handlerMock.Object],
            CreateOptions(),
            storeSettings: CreateRuntimeSettings(mcpEnabled: true, allowWriteProposals: true),
            storeContext: storeContext,
            multiStoreService: multiStoreService);

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var factory = _fixture.GetService<McpActionProposalFactory>();

        var archivedProposal = factory.Create(new CreateMcpActionProposalParameters
        {
            StoreId = storeB.Id,
            ActionKind = McpActionKind.UpdateProduct,
            Mode = McpProposalMode.DirectExecute,
            Title = "Update archived store product",
            Summary = "Test",
            PayloadJson = "{}",
            PreviewJson = """{"formatVersion":2}""",
            TargetIdsJson = "[]",
            AffectedCount = 1,
            SnapshotHash = "s1",
            RequiredPermissionsJson = "[]",
            ReviewPath = "/umbraco",
            CredentialKind = "oauth",
            CredentialId = "cred-1",
            CreatedByUserKey = user.Key,
            CreatedByUserName = user.Username,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30)
        });

        var orphanedProposal = factory.Create(new CreateMcpActionProposalParameters
        {
            StoreId = Guid.NewGuid(), // Non-existent store ID
            ActionKind = McpActionKind.UpdateProduct,
            Mode = McpProposalMode.DirectExecute,
            Title = "Update orphaned store product",
            Summary = "Test",
            PayloadJson = "{}",
            PreviewJson = """{"formatVersion":2}""",
            TargetIdsJson = "[]",
            AffectedCount = 1,
            SnapshotHash = "s2",
            RequiredPermissionsJson = "[]",
            ReviewPath = "/umbraco",
            CredentialKind = "oauth",
            CredentialId = "cred-2",
            CreatedByUserKey = user.Key,
            CreatedByUserName = user.Username,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30)
        });

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.McpActionProposals.Add(archivedProposal);
                db.McpActionProposals.Add(orphanedProposal);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // Archived store must reject Execute, Cancel, and GetProposalForUser
        var execArchived = await proposalService.ExecuteAsync(archivedProposal.Id, null, user, "https://shop.example.com");
        execArchived.Succeeded.ShouldBeFalse();
        execArchived.StatusCode.ShouldBe(409);
        execArchived.ErrorCode.ShouldBe("store_archived");

        var cancelArchived = await proposalService.CancelAsync(archivedProposal.Id, user);
        cancelArchived.Succeeded.ShouldBeFalse();
        cancelArchived.StatusCode.ShouldBe(409);
        cancelArchived.ErrorCode.ShouldBe("store_archived");

        (await proposalService.GetProposalForUserAsync(archivedProposal.Id, user)).ShouldBeNull();

        // Orphaned non-null StoreId must fail closed (never fall through to Default Store)
        var execOrphaned = await proposalService.ExecuteAsync(orphanedProposal.Id, null, user, "https://shop.example.com");
        execOrphaned.Succeeded.ShouldBeFalse();
        execOrphaned.StatusCode.ShouldBe(404);
        execOrphaned.ErrorCode.ShouldBe("store_not_found");

        handlerMock.Verify(
            h => h.ExecuteAsync(It.IsAny<McpActionProposal>(), It.IsAny<McpProposalExecuteContext>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task S11_06_And_S11_09_McpOAuthService_ArchivedStoreRefreshBlocked_And_MultiStepRefreshReplayRevokesFamily()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-oauth",
            DisplayName = "Store B OAuth",
            StoreCurrencyCode = "EUR"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var user = CreateAdminUser("admin-oauth");
        var storeContext = new StoreContext();
        var oauthService = CreateOAuthService(user, storeContext, multiStoreService);

        // Issue grant on Store B via full DCR + Authorize + Approve + Exchange
        using var scopeB = storeContext.BeginScope(storeB.Id, storeB.StoreKey, false);
        const string redirectUri = "https://claude.ai/api/mcp/auth_callback";
        var client = (await oauthService.RegisterClientAsync(new RegisterMcpOAuthClientParameters
        {
            ClientName = "Test MCP Client",
            RedirectUris = [redirectUri],
            TokenEndpointAuthMethod = "none",
            ClientIpAddress = "198.51.100.10"
        })).ResultObject!;

        const string verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk-b19test";
        var authReq = (await oauthService.CreateAuthorizeRequestAsync(new ValidateMcpOAuthAuthorizeParameters
        {
            ClientId = client.ClientId,
            RedirectUri = redirectUri,
            ResponseType = "code",
            CodeChallenge = McpCryptoHelper.ComputePkceS256Challenge(verifier),
            CodeChallengeMethod = "S256",
            Scope = "mcp:read",
            State = "st-1"
        })).ResultObject!;

        var approval = (await oauthService.ApproveAuthorizeRequestAsync(authReq.Id, ["mcp:read"], user)).ResultObject!;
        var rawCode = HttpUtility.ParseQueryString(new Uri(approval.RedirectUrl).Query)["code"]!;

        var token1 = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "authorization_code",
            Code = rawCode,
            RedirectUri = redirectUri,
            ClientId = client.ClientId,
            CodeVerifier = verifier
        });
        token1.Success.ShouldBeTrue();
        var rt1 = token1.Response!.RefreshToken!;

        // S11-09: Rotate RT1 -> RT2 -> RT3
        var token2 = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = rt1,
            ClientId = client.ClientId
        });
        token2.Success.ShouldBeTrue();
        var rt2 = token2.Response!.RefreshToken!;

        var token3 = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = rt2,
            ClientId = client.ClientId
        });
        token3.Success.ShouldBeTrue();
        var rt3 = token3.Response!.RefreshToken!;

        // Replaying RT1 (2 rotations ago!) must detect reuse and revoke RT3's entire grant family
        var replayRt1 = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = rt1,
            ClientId = client.ClientId
        });
        replayRt1.Success.ShouldBeFalse();
        replayRt1.Error.ShouldBe("invalid_grant");

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var verifyScope = scopeProvider.CreateScope())
        {
            var grants = await verifyScope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthGrants.AsNoTracking().Where(g => g.ClientId == client.ClientId).ToListAsync());
            verifyScope.Complete();

            grants.ShouldNotBeEmpty();
            grants.ShouldAllBe(g => g.RevokedAtUtc != null && g.RevokedReason == "refresh_token_reuse_detected");
        }

        // RT3 must now be rejected too
        var useRt3 = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = rt3,
            ClientId = client.ClientId
        });
        useRt3.Success.ShouldBeFalse();

        // S11-06: Issue a fresh grant on Store B, archive Store B, and assert refresh fails closed
        var authReq2 = (await oauthService.CreateAuthorizeRequestAsync(new ValidateMcpOAuthAuthorizeParameters
        {
            ClientId = client.ClientId,
            RedirectUri = redirectUri,
            ResponseType = "code",
            CodeChallenge = McpCryptoHelper.ComputePkceS256Challenge(verifier),
            CodeChallengeMethod = "S256",
            Scope = "mcp:read",
            State = "st-2"
        })).ResultObject!;
        var approval2 = (await oauthService.ApproveAuthorizeRequestAsync(authReq2.Id, ["mcp:read"], user)).ResultObject!;
        var rawCode2 = HttpUtility.ParseQueryString(new Uri(approval2.RedirectUrl).Query)["code"]!;
        var tokenFresh = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "authorization_code",
            Code = rawCode2,
            RedirectUri = redirectUri,
            ClientId = client.ClientId,
            CodeVerifier = verifier
        });
        tokenFresh.Success.ShouldBeTrue();

        (await multiStoreService.ArchiveStoreAsync(storeB.Id)).Success.ShouldBeTrue();

        var refreshAfterArchive = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = tokenFresh.Response!.RefreshToken!,
            ClientId = client.ClientId
        });
        refreshAfterArchive.Success.ShouldBeFalse();
        refreshAfterArchive.Error.ShouldBe("invalid_grant");
    }

    [Fact]
    public async Task S11_07_McpAuthAndOAuth_InvalidAndRecentlyUsedTokens_TakeZeroWriteLocks()
    {
        var realScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var trackingProvider = ScopeCallTrackingProxy.Create(realScopeProvider, out var tracker);
        var user = CreateAdminUser("admin-read-only-auth");

        var runtimeSettings = CreateRuntimeSettings(mcpEnabled: true, allowWriteProposals: true);
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettings()).Returns(runtimeSettings);
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtimeSettings);

        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(user.Key)).ReturnsAsync(user);

        var permissionEvaluator = _fixture.GetService<IMerchelloPermissionEvaluator>();
        var auditService = _fixture.GetService<IMcpAuditService>();
        var rateLimiter = new AtomicRateLimiter();

        var apiKeyService = new McpApiKeyService(
            trackingProvider,
            _fixture.GetService<McpApiKeyFactory>(),
            storeSettingsMock.Object,
            permissionEvaluator,
            auditService);

        var authenticator = new McpRequestAuthenticator(
            trackingProvider,
            apiKeyService,
            storeSettingsMock.Object,
            permissionEvaluator,
            userServiceMock.Object,
            rateLimiter,
            CreateOptions());

        var oauthService = new McpOAuthService(
            trackingProvider,
            _fixture.GetService<McpOAuthClientFactory>(),
            _fixture.GetService<McpOAuthAuthorizeRequestFactory>(),
            _fixture.GetService<McpOAuthAuthorizationCodeFactory>(),
            _fixture.GetService<McpOAuthGrantFactory>(),
            storeSettingsMock.Object,
            permissionEvaluator,
            userServiceMock.Object,
            rateLimiter,
            auditService,
            CreateOptions());

        // Seed a valid API key with fresh LastUsedAtUtc (5 seconds ago -> within 1-minute debounce)
        var rawApiKey = McpCryptoHelper.GenerateToken(McpCryptoHelper.ApiKeyPrefix);
        var rawAccessToken = McpCryptoHelper.GenerateToken(McpCryptoHelper.AccessTokenPrefix);
        var now = DateTime.UtcNow;

        using (var seedScope = realScopeProvider.CreateScope())
        {
            await seedScope.ExecuteWithContextAsync(async db =>
            {
                var key = _fixture.GetService<McpApiKeyFactory>().Create(new CreateMcpApiKeyEntityParameters
                {
                    Name = "Fresh Key",
                    KeyPrefix = McpCryptoHelper.ExtractPrefix(rawApiKey, 14),
                    KeyHash = McpCryptoHelper.ComputeSha256Hex(rawApiKey),
                    UserKey = user.Key,
                    UserName = user.Username!,
                    ScopesJson = JsonSerializer.Serialize(new[] { McpScopes.McpRead }),
                    RateLimitPerMinute = 60
                });
                key.LastUsedAtUtc = now.AddSeconds(-5);
                db.McpApiKeys.Add(key);

                var grant = _fixture.GetService<McpOAuthGrantFactory>().Create(new CreateMcpOAuthGrantParameters
                {
                    ClientId = "cli_fresh",
                    ClientName = "Fresh Client",
                    UserKey = user.Key,
                    UserName = user.Username!,
                    ScopesJson = JsonSerializer.Serialize(new[] { McpScopes.McpRead }),
                    AccessTokenPrefix = McpCryptoHelper.ExtractPrefix(rawAccessToken, 14),
                    AccessTokenHash = McpCryptoHelper.ComputeSha256Hex(rawAccessToken),
                    AccessTokenExpiresAtUtc = now.AddMinutes(30),
                    RefreshTokenHash = McpCryptoHelper.ComputeSha256Hex("rt_fresh"),
                    RefreshTokenExpiresAtUtc = now.AddDays(10),
                    RateLimitPerMinute = 60
                });
                grant.LastUsedAtUtc = now.AddSeconds(-5);
                db.McpOAuthGrants.Add(grant);

                await db.SaveChangesAsync();
                return true;
            });
            seedScope.Complete();
        }

        tracker.Reset();

        // 1. Invalid OAuth token, invalid API key, invalid refresh token, invalid revoke token -> 1 read-only scope each, zero write scopes
        (await authenticator.AuthenticateAsync($"Bearer {McpCryptoHelper.AccessTokenPrefix}invalid", "127.0.0.1")).IsAuthenticated.ShouldBeFalse();
        (await authenticator.AuthenticateAsync($"Bearer {McpCryptoHelper.ApiKeyPrefix}invalid", "127.0.0.1")).IsAuthenticated.ShouldBeFalse();
        (await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
        {
            GrantType = "refresh_token",
            RefreshToken = "mch_rt_does_not_exist"
        })).Success.ShouldBeFalse();
        (await oauthService.RevokeTokenAsync("mch_rt_does_not_exist", null)).ShouldBeTrue();

        // 2. Valid recently-used API key & OAuth access token -> succeed with 1 read-only scope each, zero write scopes
        (await authenticator.AuthenticateAsync($"Bearer {rawApiKey}", "127.0.0.1")).IsAuthenticated.ShouldBeTrue();
        (await authenticator.AuthenticateAsync($"Bearer {rawAccessToken}", "127.0.0.1")).IsAuthenticated.ShouldBeTrue();

        // Exactly 6 read-only CreateScope calls across 6 operations (no second write scope opened!)
        tracker.CreateScopeCount.ShouldBe(6);

        // Verify LastUsedAtUtc was untouched for both fresh credentials
        using (var checkScope = realScopeProvider.CreateScope())
        {
            var keyRow = await checkScope.ExecuteWithContextAsync(async db =>
                await db.McpApiKeys.AsNoTracking().SingleAsync(k => k.KeyHash == McpCryptoHelper.ComputeSha256Hex(rawApiKey)));
            var grantRow = await checkScope.ExecuteWithContextAsync(async db =>
                await db.McpOAuthGrants.AsNoTracking().SingleAsync(g => g.AccessTokenHash == McpCryptoHelper.ComputeSha256Hex(rawAccessToken)));
            checkScope.Complete();

            keyRow.LastUsedAtUtc.ShouldBe(now.AddSeconds(-5));
            grantRow.LastUsedAtUtc.ShouldBe(now.AddSeconds(-5));
        }

        // 3. Stale LastUsedAtUtc (> 1 min old) opens the second write scope and refreshes LastUsedAtUtc
        using (var staleScope = realScopeProvider.CreateScope())
        {
            await staleScope.ExecuteWithContextAsync(async db =>
                await db.McpApiKeys
                    .Where(k => k.KeyHash == McpCryptoHelper.ComputeSha256Hex(rawApiKey))
                    .ExecuteUpdateAsync(s => s.SetProperty(k => k.LastUsedAtUtc, now.AddMinutes(-5))));
            staleScope.Complete();
        }

        tracker.Reset();
        (await authenticator.AuthenticateAsync($"Bearer {rawApiKey}", "127.0.0.1")).IsAuthenticated.ShouldBeTrue();
        tracker.CreateScopeCount.ShouldBe(2);
    }

    [Fact]
    public async Task XB_05_McpProposalsApiController_ExecuteAndHandoff_ResolveStoreBBaseUrlAndExposeStoreMetadata()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;

        var storeBRes = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "store-b-eu",
            DisplayName = "Store B Europe",
            StoreCurrencyCode = "EUR"
        });
        storeBRes.Success.ShouldBeTrue();
        var storeB = storeBRes.ResultObject!;

        var user = CreateAdminUser("admin-xb05");
        var storeContext = new StoreContext();

        // Store settings return Store A domain when scoped to Store A, and Store B domain when scoped to Store B!
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var isStoreB = storeContext.CurrentStoreId == storeB.Id;
                return new MerchelloStoreRuntimeSettings
                {
                    Merchello = new MerchelloSettings
                    {
                        Store = new StoreSettings
                        {
                            WebsiteUrl = isStoreB ? "https://store-b.example.com" : "https://store-a.example.com"
                        }
                    },
                    Mcp = new MerchelloStoreMcpSettings
                    {
                        Enabled = true,
                        AllowWriteProposals = true,
                        PublicBaseUrl = isStoreB ? "https://store-b.example.com" : "https://store-a.example.com"
                    }
                };
            });

        string? capturedExecuteBaseUrl = null;
        var executeHandler = new Mock<IMcpProposalHandler>();
        executeHandler.SetupGet(h => h.ActionKind).Returns(McpActionKind.UpdateProduct);
        executeHandler.SetupGet(h => h.RequiredPermissions).Returns([MerchelloPermissions.Catalog.Write]);
        executeHandler.Setup(h => h.ReadCurrentStateAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(McpProposalState.ForNew("Test"));
        executeHandler.Setup(h => h.ComputeSnapshotHashAsync(It.IsAny<JsonElement>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("snap-xb05");
        executeHandler.Setup(h => h.ExecuteAsync(It.IsAny<McpActionProposal>(), It.IsAny<McpProposalExecuteContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((McpActionProposal _, McpProposalExecuteContext ctx, CancellationToken _) =>
            {
                capturedExecuteBaseUrl = ctx.BaseUrl;
                return new CrudResult<object> { ResultObject = new { applied = true } };
            });

        var proposalService = new McpProposalService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<McpActionProposalFactory>(),
            [executeHandler.Object],
            storeSettingsMock.Object,
            _fixture.GetService<IMerchelloPermissionEvaluator>(),
            _fixture.GetService<IMcpAuditService>(),
            CreateOptions(),
            NullLogger<McpProposalService>.Instance,
            storeContext,
            multiStoreService);

        // Seed proposal owned by Store B
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var proposal = _fixture.GetService<McpActionProposalFactory>().Create(new CreateMcpActionProposalParameters
        {
            StoreId = storeB.Id,
            ActionKind = McpActionKind.UpdateProduct,
            Mode = McpProposalMode.DirectExecute,
            Title = "Store B price update",
            Summary = "Test",
            PayloadJson = "{}",
            PreviewJson = """{"formatVersion":2}""",
            TargetIdsJson = "[]",
            AffectedCount = 1,
            SnapshotHash = "snap-xb05",
            RequiredPermissionsJson = JsonSerializer.Serialize(new[] { MerchelloPermissions.Catalog.Write }),
            ReviewPath = "/umbraco?mcpProposal={proposalId}&storeId=store-b-eu",
            CredentialKind = "oauth",
            CredentialId = "cred-xb05",
            CreatedByUserKey = user.Key,
            CreatedByUserName = user.Username,
            ExpiresAtUtc = DateTime.UtcNow.AddMinutes(30)
        });

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.McpActionProposals.Add(proposal);
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // Ambient Backoffice context is Store A (Default Store) when admin opens/executes the Store B deep-link!
        using var ambientStoreA = storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, true);

        var currentUserPermMock = new Mock<IMerchelloCurrentUserPermissionService>();
        currentUserPermMock.Setup(s => s.GetCurrentUser()).Returns(user);

        var controller = new McpProposalsApiController(
            proposalService,
            storeSettingsMock.Object,
            currentUserPermMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin-xb05")], "BackOffice")),
                    Request = { Scheme = "https", Host = new HostString("backoffice.example.com") }
                }
            }
        };

        // 1. GetProposal exposes Store B metadata (StoreId, StoreKey, StoreDisplayName)
        var detailResult = (await controller.GetProposal(proposal.Id))
            .ShouldBeOfType<OkObjectResult>()
            .Value.ShouldBeOfType<McpProposalDetailDto>();
        detailResult.StoreId.ShouldBe(storeB.Id);
        detailResult.StoreKey.ShouldBe("store-b-eu");
        detailResult.StoreDisplayName.ShouldBe("Store B Europe");

        // 2. ExecuteProposal resolves Store B's PublicBaseUrl (not Store A's!)
        var execResult = await controller.ExecuteProposal(proposal.Id, new ExecuteMcpProposalDto());
        execResult.ShouldBeOfType<OkObjectResult>();
        capturedExecuteBaseUrl.ShouldBe("https://store-b.example.com");
    }

    private McpProposalService CreateProposalService(
        IEnumerable<IMcpProposalHandler> handlers,
        IOptionsMonitor<McpOptions> options,
        MerchelloStoreRuntimeSettings storeSettings,
        IStoreContext? storeContext = null,
        IMerchelloMultiStoreService? multiStoreService = null)
    {
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettings()).Returns(storeSettings);
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeSettings);

        return new McpProposalService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<McpActionProposalFactory>(),
            handlers,
            storeSettingsMock.Object,
            _fixture.GetService<IMerchelloPermissionEvaluator>(),
            _fixture.GetService<IMcpAuditService>(),
            options,
            NullLogger<McpProposalService>.Instance,
            storeContext,
            multiStoreService);
    }

    private McpOAuthService CreateOAuthService(
        IUser user,
        IStoreContext storeContext,
        IMerchelloMultiStoreService multiStoreService)
    {
        var runtimeSettings = CreateRuntimeSettings(mcpEnabled: true, allowWriteProposals: true);
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock.Setup(s => s.GetRuntimeSettings()).Returns(runtimeSettings);
        storeSettingsMock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(runtimeSettings);

        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(user.Key)).ReturnsAsync(user);

        return new McpOAuthService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<McpOAuthClientFactory>(),
            _fixture.GetService<McpOAuthAuthorizeRequestFactory>(),
            _fixture.GetService<McpOAuthAuthorizationCodeFactory>(),
            _fixture.GetService<McpOAuthGrantFactory>(),
            storeSettingsMock.Object,
            _fixture.GetService<IMerchelloPermissionEvaluator>(),
            userServiceMock.Object,
            new AtomicRateLimiter(),
            _fixture.GetService<IMcpAuditService>(),
            CreateOptions(),
            storeContext,
            multiStoreService);
    }

    private static IOptionsMonitor<McpOptions> CreateOptions(
        int maxExecutionsPerHour = 20,
        int maxAffectedRecordsPerDay = 500)
    {
        var mock = new Mock<IOptionsMonitor<McpOptions>>();
        mock.SetupGet(m => m.CurrentValue).Returns(new McpOptions
        {
            AllowEnable = true,
            MaxExecutionsPerHour = maxExecutionsPerHour,
            MaxAffectedRecordsPerDay = maxAffectedRecordsPerDay
        });
        return mock.Object;
    }

    private static MerchelloStoreRuntimeSettings CreateRuntimeSettings(bool mcpEnabled, bool allowWriteProposals) => new()
    {
        Mcp = new MerchelloStoreMcpSettings
        {
            Enabled = mcpEnabled,
            AllowWriteProposals = allowWriteProposals,
            DailyToolCallQuota = 2000,
            DefaultRateLimitPerMinute = 60
        }
    };

    private static IUser CreateAdminUser(string username)
    {
        var group = new Mock<IReadOnlyUserGroup>();
        group.SetupGet(g => g.Key).Returns(Guid.NewGuid());
        group.SetupGet(g => g.Alias).Returns("admin");
        group.SetupGet(g => g.AllowedSections).Returns([Constants.Sections.Merchello]);
        group.SetupGet(g => g.Permissions).Returns(new HashSet<string>(
            [MerchelloPermissions.Catalog.Write, MerchelloPermissions.Providers.Manage],
            StringComparer.OrdinalIgnoreCase));
        group.SetupGet(g => g.GranularPermissions).Returns(new HashSet<IGranularPermission>());

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(username);
        user.SetupGet(u => u.Name).Returns(username);
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns([Constants.Sections.Merchello]);
        user.SetupGet(u => u.Groups).Returns([group.Object]);
        return user.Object;
    }

    public sealed class ScopeCallTracker
    {
        private int _createScopeCount;
        public int CreateScopeCount => Volatile.Read(ref _createScopeCount);
        public void Increment() => Interlocked.Increment(ref _createScopeCount);
        public void Reset() => Interlocked.Exchange(ref _createScopeCount, 0);
    }

    public class ScopeCallTrackingProxy : DispatchProxy
    {
        private IEFCoreScopeProvider<MerchelloDbContext>? _inner;
        private ScopeCallTracker? _tracker;

        public static IEFCoreScopeProvider<MerchelloDbContext> Create(
            IEFCoreScopeProvider<MerchelloDbContext> inner,
            out ScopeCallTracker tracker)
        {
            tracker = new ScopeCallTracker();
            var proxy = DispatchProxy.Create<IEFCoreScopeProvider<MerchelloDbContext>, ScopeCallTrackingProxy>();
            var instance = (ScopeCallTrackingProxy)(object)proxy;
            instance._inner = inner;
            instance._tracker = tracker;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null || _inner == null)
            {
                return null;
            }

            if (targetMethod.Name == nameof(IEFCoreScopeProvider<MerchelloDbContext>.CreateScope))
            {
                _tracker?.Increment();
            }

            return targetMethod.Invoke(_inner, args);
        }
    }
}
