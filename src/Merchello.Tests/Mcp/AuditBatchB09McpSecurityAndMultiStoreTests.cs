using System.Text.Json;
using System.Web;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Data;
using Merchello.Core.Mcp.Dtos;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class AuditBatchB09McpSecurityAndMultiStoreTests : IClassFixture<ServiceTestFixture>
{
    private const string MerchelloSection = "Merchello.Section";
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB09McpSecurityAndMultiStoreTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S11_01_And_XB_06_McpProposalsApiAndService_EnforceGranularPermissionsAndCrossStoreDeepLinks()
    {
        var storeAGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var reportsGroupKey = Guid.NewGuid();
        var adminGroupKey = Guid.NewGuid();

        var storeA = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "default",
            DisplayName = "Store A",
            IsDefault = true,
            AllowedUserGroupKeys = [storeAGroupKey]
        };
        var storeB = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "store-b",
            DisplayName = "Store B",
            IsDefault = false,
            AllowedUserGroupKeys = [storeBGroupKey]
        };

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeA.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeA);
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeA);

        var storeContext = new StoreContext(new HttpContextAccessor());
        var storeSettingsMock = CreateMcpEnabledStoreSettingsMock();
        var permEvaluator = CreatePermissionEvaluator();
        var proposalService = CreateProposalService(storeContext, multiStoreMock.Object, storeSettingsMock.Object, permEvaluator);

        var admin = CreateUser(
            "admin",
            allowedSections: [MerchelloSection],
            permissions: [MerchelloPermissions.Settings.Write, MerchelloPermissions.Reports.Read],
            groups: [(adminGroupKey, "admin")]);

        var reportsOnlyUser = CreateUser(
            "reports-viewer",
            allowedSections: [MerchelloSection],
            permissions: [MerchelloPermissions.Reports.Read],
            groups: [(reportsGroupKey, "reportsOnly")]);

        var storeAOnlySettingsUser = CreateUser(
            "store-a-manager",
            allowedSections: [MerchelloSection],
            permissions: [MerchelloPermissions.Settings.Write],
            groups: [(storeAGroupKey, "storeAManagers")]);

        // Stage a Settings.Write proposal on Store B
        McpProposalDetailDto stagedStoreB;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var stageRes = await proposalService.StageAsync(
                McpActionKind.UpdateStoreSettings,
                CreateStageContext(admin),
                JsonDocument.Parse("""{"name":"Store B Update"}""").RootElement);
            stageRes.Success.ShouldBeTrue();
            stagedStoreB = stageRes.ResultObject!;
        }

        // XB-06: ReviewPath for non-default Store B includes storeId=store-b
        stagedStoreB.ReviewPath.ShouldContain("storeId=store-b");

        // Switch Backoffice ambient store to Store A (simulating ?mcpProposal= deep link clicked while on Store A)
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            // XB-06: Admin (authorized for Store B) opens Store B proposal even when Backoffice is on Store A
            var adminController = CreateProposalsController(proposalService, storeSettingsMock.Object, admin);
            var adminGet = await adminController.GetProposal(stagedStoreB.Id);
            adminGet.ShouldBeOfType<OkObjectResult>();

            // XB-06: Store-A-only user (with Settings.Write but no Store B access) gets 404 on Store B proposal
            var storeAController = CreateProposalsController(proposalService, storeSettingsMock.Object, storeAOnlySettingsUser);
            (await storeAController.GetProposal(stagedStoreB.Id)).ShouldBeOfType<NotFoundResult>();
        }

        // S11-01: Reports-only user in Store B cannot view, list, or cancel a Settings.Write proposal
        storeB.AllowedUserGroupKeys = []; // allow reports-only user into Store B so we isolate permission check
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var reportsController = CreateProposalsController(proposalService, storeSettingsMock.Object, reportsOnlyUser);

            var queryAction = await reportsController.QueryProposals();
            var page = queryAction.ShouldBeOfType<OkObjectResult>().Value.ShouldBeOfType<McpProposalPageDto>();
            page.Items.ShouldBeEmpty();

            (await reportsController.GetProposal(stagedStoreB.Id)).ShouldBeOfType<NotFoundResult>();

            var cancelAction = await reportsController.CancelProposal(stagedStoreB.Id);
            var statusResult = cancelAction.ShouldBeOfType<ObjectResult>();
            statusResult.StatusCode.ShouldBe(403);

            // Proposal must remain Pending in DB
            await using var verifyDb = _fixture.CreateDbContext();
            var persisted = await verifyDb.McpActionProposals.AsNoTracking().FirstAsync(p => p.Id == stagedStoreB.Id);
            persisted.Status.ShouldBe(McpProposalStatus.Pending);
        }
    }

    [Fact]
    public async Task S11_02_McpReadTools_EnforceMultiStoreProductAndWarehouseAllowlists()
    {
        var storeAId = Guid.NewGuid();

        var dataBuilder = _fixture.CreateDataBuilder();
        var whA = dataBuilder.CreateWarehouse("Warehouse A");
        var whB = dataBuilder.CreateWarehouse("Warehouse B");
        var shipA = dataBuilder.CreateShippingOption("Store A Shipping", whA, fixedCost: 5m);
        var shipB = dataBuilder.CreateShippingOption("Store B Shipping", whB, fixedCost: 9m);

        var rootA = dataBuilder.CreateProductRoot("Store A Product");
        var prodA = dataBuilder.CreateProduct("SKU-A", rootA, price: 20m);
        dataBuilder.AddWarehouseToProductRoot(rootA, whA);
        dataBuilder.CreateProductWarehouse(prodA, whA, stock: 1, trackStock: true, reorderPoint: 5);

        var rootB = dataBuilder.CreateProductRoot("Store B Product");
        var prodB = dataBuilder.CreateProduct("SKU-B", rootB, price: 30m);
        dataBuilder.AddWarehouseToProductRoot(rootB, whB);
        dataBuilder.CreateProductWarehouse(prodB, whB, stock: 1, trackStock: true, reorderPoint: 5);

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var storeContext = new StoreContext(new HttpContextAccessor());
        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock
            .Setup(m => m.GetAllowedProductRootIdsAsync(storeAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { rootA.Id });
        multiStoreMock
            .Setup(m => m.GetAllowedWarehouseIdsAsync(storeAId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<Guid> { whA.Id });

        var execCtx = CreateExecutionContext();
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: false))
        {
            // get_product blocks Store B product and allows Store A product
            var getProductTool = new GetProductMcpTool(
                _fixture.GetService<IProductService>(),
                storeContext,
                multiStoreMock.Object);

            var deniedProduct = await getProductTool.ExecuteAsync(
                execCtx,
                JsonDocument.Parse($$"""{"productRootId":"{{rootB.Id}}"}""").RootElement);
            deniedProduct.IsError.ShouldBeTrue();
            ExtractErrorCode(deniedProduct).ShouldBe("not_found");

            var allowedProduct = await getProductTool.ExecuteAsync(
                execCtx,
                JsonDocument.Parse($$"""{"productRootId":"{{rootA.Id}}"}""").RootElement);
            allowedProduct.IsError.ShouldBeFalse();

            // list_warehouses returns only Warehouse A
            var listWhTool = new ListWarehousesMcpTool(
                _fixture.GetService<IWarehouseService>(),
                storeContext,
                multiStoreMock.Object);
            var whRes = await listWhTool.ExecuteAsync(execCtx, JsonDocument.Parse("{}").RootElement);
            whRes.IsError.ShouldBeFalse();
            var whJson = JsonSerializer.Serialize(whRes.Data);
            whJson.ShouldContain(whA.Id.ToString());
            whJson.ShouldNotContain(whB.Id.ToString());

            // list_shipping_options returns only Store A Shipping
            var listShipTool = new ListShippingOptionsMcpTool(
                _fixture.GetService<IShippingOptionService>(),
                storeContext,
                multiStoreMock.Object);
            var shipRes = await listShipTool.ExecuteAsync(execCtx, JsonDocument.Parse("{}").RootElement);
            shipRes.IsError.ShouldBeFalse();
            var shipJson = JsonSerializer.Serialize(shipRes.Data);
            shipJson.ShouldContain(shipA.Id.ToString());
            shipJson.ShouldNotContain(shipB.Id.ToString());

            // get_stock_alerts excludes Store B warehouse/product (both unfiltered and when explicitly requesting whB)
            var alertsTool = new GetStockAlertsMcpTool(
                _fixture.GetService<IWarehouseService>(),
                _fixture.GetService<IMerchelloStoreSettingsService>(),
                storeContext,
                multiStoreMock.Object,
                _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>());

            var alertsAll = await alertsTool.ExecuteAsync(execCtx, JsonDocument.Parse("{}").RootElement);
            alertsAll.IsError.ShouldBeFalse();
            var alertsJson = JsonSerializer.Serialize(alertsAll.Data);
            alertsJson.ShouldContain(prodA.Id.ToString());
            alertsJson.ShouldNotContain(prodB.Id.ToString());

            var alertsWhB = await alertsTool.ExecuteAsync(
                execCtx,
                JsonDocument.Parse($$"""{"warehouseId":"{{whB.Id}}"}""").RootElement);
            alertsWhB.IsError.ShouldBeFalse();
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(alertsWhB.Data));
            doc.RootElement.GetProperty("totalAlerts").GetInt32().ShouldBe(0);
        }
    }

    [Fact]
    public async Task S11_05_McpOAuth_PreservesInitiatingStoreAcrossConsent_GuardsDeny_AndChecksStoreAccessAndEnablementOnRefresh()
    {
        var storeBGroupKey = Guid.NewGuid();
        var storeAGroupKey = Guid.NewGuid();
        var otherGroupKey = Guid.NewGuid();

        var storeA = new MerchelloStore { Id = Guid.NewGuid(), StoreKey = "default", DisplayName = "Store A", IsDefault = true };
        var storeB = new MerchelloStore
        {
            Id = Guid.NewGuid(),
            StoreKey = "store-b",
            DisplayName = "Store B",
            IsDefault = false,
            AllowedUserGroupKeys = [storeBGroupKey]
        };

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeA.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeA);
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeB.Id, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeA);

        var storeContext = new StoreContext(new HttpContextAccessor());
        var storeBMcpEnabled = true;
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings(),
                Mcp = new MerchelloStoreMcpSettings
                {
                    Enabled = storeContext.CurrentStoreId == storeB.Id ? storeBMcpEnabled : true,
                    AllowWriteProposals = true
                }
            });

        var storeBUser = CreateUser(
            "store-b-user",
            allowedSections: [MerchelloSection],
            permissions: [MerchelloPermissions.Catalog.Read],
            groups: [(storeBGroupKey, "storeBUsers")]);
        var storeAOnlyUser = CreateUser(
            "store-a-only",
            allowedSections: [MerchelloSection],
            permissions: [MerchelloPermissions.Catalog.Read],
            groups: [(storeAGroupKey, "storeAOnly")]);

        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(storeBUser.Key)).ReturnsAsync(storeBUser);

        var mcpOptsMock = new Mock<IOptionsMonitor<McpOptions>>();
        mcpOptsMock.SetupGet(o => o.CurrentValue).Returns(new McpOptions { AllowEnable = true });

        var oauthService = new McpOAuthService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new McpOAuthClientFactory(),
            new McpOAuthAuthorizeRequestFactory(),
            new McpOAuthAuthorizationCodeFactory(),
            new McpOAuthGrantFactory(),
            storeSettingsMock.Object,
            CreatePermissionEvaluator(),
            userServiceMock.Object,
            _fixture.GetService<IRateLimiter>(),
            WorkingAuditService(),
            mcpOptsMock.Object,
            storeContext,
            multiStoreMock.Object);

        const string callback = "https://client.example.com/oauth/callback";
        var dcr = await oauthService.RegisterClientAsync(new RegisterMcpOAuthClientParameters
        {
            ClientName = "Store B Client",
            RedirectUris = [callback],
            TokenEndpointAuthMethod = "none"
        });
        dcr.Success.ShouldBeTrue();

        const string verifier = "s11_05_pkce_verifier_0123456789_abcdefghijklmnop";
        var challenge = McpCryptoHelper.ComputePkceS256Challenge(verifier);

        // Initiate /authorize on Store B
        McpOAuthAuthorizeRequest authorizeRequest;
        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false))
        {
            var reqRes = await oauthService.CreateAuthorizeRequestAsync(new ValidateMcpOAuthAuthorizeParameters
            {
                ClientId = dcr.ResultObject!.ClientId,
                RedirectUri = callback,
                ResponseType = "code",
                CodeChallenge = challenge,
                CodeChallengeMethod = "S256",
                Scope = "mcp:read catalog:read"
            });
            reqRes.Success.ShouldBeTrue();
            authorizeRequest = reqRes.ResultObject!;
        }

        // Switch Backoffice context to Store A (simulating Backoffice SPA anchored on Default Store)
        using (storeContext.BeginScope(storeA.Id, storeA.StoreKey, isDefaultStore: true))
        {
            // Store-A-only user MUST NOT be able to deny or approve Store B's authorize request
            var unauthorizedDeny = await oauthService.DenyAuthorizeRequestAsync(authorizeRequest.Id, storeAOnlyUser);
            unauthorizedDeny.Success.ShouldBeFalse();

            var unauthorizedApprove = await oauthService.ApproveAuthorizeRequestAsync(authorizeRequest.Id, [McpScopes.CatalogRead], storeAOnlyUser);
            unauthorizedApprove.Success.ShouldBeFalse();

            // Store B user approves while Backoffice header says Store A -> grant MUST still be stamped with Store B!
            var approved = await oauthService.ApproveAuthorizeRequestAsync(authorizeRequest.Id, [McpScopes.CatalogRead], storeBUser);
            approved.Success.ShouldBeTrue();
            var authCode = HttpUtility.ParseQueryString(new Uri(approved.ResultObject!.RedirectUrl).Query)["code"]!;

            var tokenRes = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
            {
                GrantType = "authorization_code",
                Code = authCode,
                RedirectUri = callback,
                CodeVerifier = verifier,
                ClientId = dcr.ResultObject!.ClientId
            });
            tokenRes.Success.ShouldBeTrue();
            var refreshToken = tokenRes.Response!.RefreshToken;

            var accessHash = McpCryptoHelper.ComputeSha256Hex(tokenRes.Response.AccessToken);
            await using var db = _fixture.CreateDbContext();
            var grant = await db.McpOAuthGrants.AsNoTracking().SingleAsync(g => g.AccessTokenHash == accessHash);
            grant.StoreId.ShouldBe(storeB.Id);

            // Revoking user's access to Store B must block refresh token exchange
            storeB.AllowedUserGroupKeys = [otherGroupKey];
            var revokedRefresh = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
            {
                GrantType = "refresh_token",
                RefreshToken = refreshToken,
                ClientId = dcr.ResultObject.ClientId
            });
            revokedRefresh.Success.ShouldBeFalse();
            revokedRefresh.Error.ShouldBe("invalid_grant");

            // Restoring access but disabling MCP on Store B must also block refresh token exchange
            storeB.AllowedUserGroupKeys = [storeBGroupKey];
            storeBMcpEnabled = false;
            var disabledRefresh = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
            {
                GrantType = "refresh_token",
                RefreshToken = refreshToken,
                ClientId = dcr.ResultObject.ClientId
            });
            disabledRefresh.Success.ShouldBeFalse();
            disabledRefresh.Error.ShouldBe("invalid_grant");
        }
    }

    [Fact]
    public async Task S11_06_GetProposalMcpTool_ReturnsUniformNotFound_ForMissingAndUnauthorizedProposals()
    {
        var storeContext = new StoreContext(new HttpContextAccessor());
        var storeSettingsMock = CreateMcpEnabledStoreSettingsMock();
        var permEvaluator = CreatePermissionEvaluator();
        var proposalService = CreateProposalService(storeContext, multiStoreService: null, storeSettingsMock.Object, permEvaluator);

        var admin = CreateUser(
            "admin",
            allowedSections: [MerchelloSection],
            permissions: [MerchelloPermissions.Settings.Write],
            groups: [(Guid.NewGuid(), "admin")]);

        var staged = await proposalService.StageAsync(
            McpActionKind.UpdateStoreSettings,
            CreateStageContext(admin),
            JsonDocument.Parse("""{"name":"Secret Proposal"}""").RootElement);
        staged.Success.ShouldBeTrue();

        var catalogOnlyCtx = CreateExecutionContext(
            scopes: [McpScopes.McpRead, McpScopes.CatalogRead],
            permissions: [MerchelloPermissions.Catalog.Read]);

        var tool = new GetProposalMcpTool(proposalService);
        var missingRes = await tool.ExecuteAsync(
            catalogOnlyCtx,
            JsonDocument.Parse($$"""{"proposalId":"{{Guid.NewGuid()}}"}""").RootElement);
        var unauthorizedRes = await tool.ExecuteAsync(
            catalogOnlyCtx,
            JsonDocument.Parse($$"""{"proposalId":"{{staged.ResultObject!.Id}}"}""").RootElement);

        missingRes.IsError.ShouldBeTrue();
        unauthorizedRes.IsError.ShouldBeTrue();
        ExtractErrorCode(unauthorizedRes).ShouldBe("not_found");
        ExtractErrorCode(unauthorizedRes).ShouldBe(ExtractErrorCode(missingRes));
    }

    private static string ExtractErrorCode(McpToolResult result)
    {
        using var doc = JsonDocument.Parse(JsonSerializer.Serialize(result.Data));
        return doc.RootElement.GetProperty("error").GetString() ?? string.Empty;
    }

    private static MerchelloPermissionEvaluator CreatePermissionEvaluator()
    {
        var authOpts = new Mock<IOptionsMonitor<MerchelloAuthorizationOptions>>();
        authOpts.SetupGet(o => o.CurrentValue).Returns(new MerchelloAuthorizationOptions
        {
            AdministratorsBypassGranularPermissions = true
        });
        return new MerchelloPermissionEvaluator(authOpts.Object);
    }

    private McpProposalService CreateProposalService(
        IStoreContext storeContext,
        IMerchelloMultiStoreService? multiStoreService,
        IMerchelloStoreSettingsService storeSettingsService,
        MerchelloPermissionEvaluator permEvaluator)
    {
        var mcpOptsMock = new Mock<IOptionsMonitor<McpOptions>>();
        mcpOptsMock.SetupGet(o => o.CurrentValue).Returns(new McpOptions { AllowEnable = true });

        return new McpProposalService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new McpActionProposalFactory(),
            [new StubSettingsProposalHandler()],
            storeSettingsService,
            permEvaluator,
            WorkingAuditService(),
            mcpOptsMock.Object,
            NullLogger<McpProposalService>.Instance,
            storeContext,
            multiStoreService);
    }

    private static McpProposalsApiController CreateProposalsController(
        IMcpProposalService proposalService,
        IMerchelloStoreSettingsService storeSettingsService,
        IUser currentUser)
    {
        var currentUserPermMock = new Mock<IMerchelloCurrentUserPermissionService>();
        currentUserPermMock.Setup(s => s.GetCurrentUser()).Returns(currentUser);

        return new McpProposalsApiController(proposalService, storeSettingsService, currentUserPermMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private static Mock<IMerchelloStoreSettingsService> CreateMcpEnabledStoreSettingsMock()
    {
        var mock = new Mock<IMerchelloStoreSettingsService>();
        mock.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Merchello = new MerchelloSettings(),
                Mcp = new MerchelloStoreMcpSettings { Enabled = true, AllowWriteProposals = true }
            });
        return mock;
    }

    private static IUser CreateUser(
        string username,
        IReadOnlyCollection<string> allowedSections,
        IReadOnlyCollection<string> permissions,
        IReadOnlyCollection<(Guid Key, string Alias)> groups)
    {
        var groupMocks = groups.Select(item =>
        {
            var g = new Mock<IReadOnlyUserGroup>();
            g.SetupGet(x => x.Key).Returns(item.Key);
            g.SetupGet(x => x.Alias).Returns(item.Alias);
            g.SetupGet(x => x.AllowedSections).Returns(allowedSections);
            g.SetupGet(x => x.Permissions).Returns(permissions.ToHashSet(StringComparer.OrdinalIgnoreCase));
            return g.Object;
        }).ToArray();

        var user = new Mock<IUser>();
        user.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        user.SetupGet(u => u.Username).Returns(username);
        user.SetupGet(u => u.Name).Returns(username);
        user.SetupGet(u => u.IsApproved).Returns(true);
        user.SetupGet(u => u.IsLockedOut).Returns(false);
        user.SetupGet(u => u.AllowedSections).Returns(allowedSections);
        user.SetupGet(u => u.Groups).Returns(groupMocks);
        return user.Object;
    }

    private static McpProposalStageContext CreateStageContext(IUser user) => new()
    {
        CredentialKind = "oauth",
        CredentialId = "cred-b09",
        UserKey = user.Key,
        UserName = user.Username ?? "admin",
        BaseUrl = "https://shop.example.com"
    };

    private static McpToolExecutionContext CreateExecutionContext(
        IReadOnlyCollection<string>? scopes = null,
        IReadOnlyCollection<string>? permissions = null)
    {
        var scopeSet = new HashSet<string>(
            scopes ?? [McpScopes.McpRead, McpScopes.CatalogRead, McpScopes.SetupRead],
            StringComparer.OrdinalIgnoreCase);

        return new McpToolExecutionContext
        {
            RequestId = "req-b09",
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "oauth",
                CredentialId = "cred-b09",
                CredentialPrefix = "mch_mcp_test",
                UserKey = Guid.NewGuid(),
                UserName = "tester",
                GrantedScopes = scopeSet,
                EffectiveScopes = scopeSet,
                EffectivePermissions = new HashSet<string>(
                    permissions ?? [MerchelloPermissions.Catalog.Read, MerchelloPermissions.Settings.Read],
                    StringComparer.OrdinalIgnoreCase),
                AllowWriteProposals = true
            },
            BaseUrl = "https://shop.example.com"
        };
    }

    private static IMcpAuditService WorkingAuditService()
    {
        var audit = new Mock<IMcpAuditService>();
        audit.Setup(a => a.TryRecordAsync(It.IsAny<RecordMcpAuditParameters>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return audit.Object;
    }

    private sealed class StubSettingsProposalHandler : IMcpProposalHandler
    {
        public McpActionKind ActionKind => McpActionKind.UpdateStoreSettings;
        public McpProposalMode Mode => McpProposalMode.DirectExecute;
        public IReadOnlyList<string> RequiredPermissions => [MerchelloPermissions.Settings.Write];
        public bool RequiresTypedConfirm => false;
        public string? BuildConfirmationPhrase(McpProposalPreview preview) => null;

        public Task<McpProposalState?> ReadCurrentStateAsync(JsonElement payload, CancellationToken ct = default) =>
            Task.FromResult<McpProposalState?>(McpProposalState.ForNew(
                "Store",
                [new McpProposalChangeItem { Entity = "Store", Field = "Name", OldValue = "Old", NewValue = "New" }]));

        public Task<CrudResult<McpStagedProposalData>> StageAsync(
            McpProposalStageContext context,
            JsonElement arguments,
            CancellationToken ct = default)
        {
            var res = new CrudResult<McpStagedProposalData>
            {
                ResultObject = new McpStagedProposalData
                {
                    ActionKind = McpActionKind.UpdateStoreSettings,
                    Mode = McpProposalMode.DirectExecute,
                    Title = "Update Store Settings",
                    Summary = "Change store display name",
                    PayloadJson = arguments.GetRawText(),
                    TargetIds = ["store-settings"],
                    SnapshotHash = "hash-1",
                    ReviewPath = "/umbraco/section/merchello/workspace/merchello-settings?mcpProposal={proposalId}",
                    Preview = new McpProposalPreview
                    {
                        AffectedCount = 1,
                        Changes = []
                    }
                }
            };
            return Task.FromResult(res);
        }

        public Task<string> ComputeSnapshotHashAsync(
            JsonElement payload,
            IReadOnlyList<string> targetIds,
            CancellationToken ct = default) =>
            Task.FromResult("hash-1");

        public Task<CrudResult<object>> ExecuteAsync(
            McpActionProposal proposal,
            McpProposalExecuteContext context,
            CancellationToken ct = default) =>
            Task.FromResult(new CrudResult<object> { ResultObject = new { ok = true } });
    }
}
