using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Merchello.Controllers;
using Merchello.Core.Accounting;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout;
using Merchello.Core.Data;
using Merchello.Core.DataSync.Dtos;
using Merchello.Core.DataSync.Models;
using Merchello.Core.DataSync.Services.Interfaces;
using Merchello.Core.Email;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Mcp.Factories;
using Merchello.Core.Mcp.Models;
using Merchello.Core.Mcp.Proposals;
using Merchello.Core.Mcp.Proposals.Handlers;
using Merchello.Core.Mcp.Protocol;
using Merchello.Core.Mcp.Resources;
using Merchello.Core.Mcp.Security;
using Merchello.Core.Mcp.Services;
using Merchello.Core.Mcp.Services.Interfaces;
using Merchello.Core.Mcp.Services.Parameters;
using Merchello.Core.Mcp.Tools.Read;
using Merchello.Core.Mcp.Tools.Stage;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.RateLimiting.Interfaces;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Mcp;

[Collection("Integration Tests")]
public class AuditBatchB30McpGuardrailsOAuthAndPciTests : IClassFixture<ServiceTestFixture>
{
    private const string MerchelloSection = "Merchello.Section";
    private readonly ServiceTestFixture _fixture;

    public AuditBatchB30McpGuardrailsOAuthAndPciTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
    }

    [Fact]
    public async Task S11_05_ProductProposalHandlers_RestrictedStore_RejectOtherStoreProductAndWarehouseWithoutLeakingOldValues()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouseA = dataBuilder.CreateWarehouse("Warehouse A", "US");
        var warehouseB = dataBuilder.CreateWarehouse("Warehouse B", "US");
        var storeAOnlyProduct = dataBuilder.CreateProduct("Secret Luxury Item", price: 999m);
        var storeBProduct = dataBuilder.CreateProduct("Public Outlet Item", price: 19m);
        dataBuilder.AddWarehouseToProductRoot(storeAOnlyProduct.ProductRoot!, warehouseA);
        dataBuilder.AddWarehouseToProductRoot(storeBProduct.ProductRoot!, warehouseB);
        dataBuilder.CreateProductWarehouse(storeAOnlyProduct, warehouseA, stock: 10);
        dataBuilder.CreateProductWarehouse(storeBProduct, warehouseB, stock: 25);
        await dataBuilder.SaveChangesAsync();

        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        var storeBResult = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "outlet-b30",
            DisplayName = "Outlet B30"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;

        await multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [storeBProduct.ProductRootId]);
        await multiStoreService.SetStoreWarehousesAsync(storeB.Id, restrictWarehousesToAssigned: true, [warehouseB.Id]);

        var storeContext = new StoreContext(new HttpContextAccessor());
        var productService = _fixture.GetService<IProductService>();
        var taxService = _fixture.GetService<ITaxService>();

        var updateHandler = new UpdateProductProposalHandler(productService, storeContext, multiStoreService);
        var bulkHandler = new BulkCatalogUpdateProposalHandler(productService, taxService, storeContext, multiStoreService);

        using (storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var stageCtx = CreateStageContext();

            // 1. UpdateProduct staging targeting Store A's product MUST fail without leaking OldValue
            var crossProductArgs = JsonDocument.Parse($$"""
            {
                "productRootId": "{{storeAOnlyProduct.ProductRootId:D}}",
                "rootUpdates": { "rootName": "Probe" }
            }
            """).RootElement;
            var crossProductResult = await updateHandler.StageAsync(stageCtx, crossProductArgs);
            crossProductResult.Success.ShouldBeFalse();
            crossProductResult.ResultObject.ShouldBeNull();

            // 2. UpdateProduct staging targeting Store B's product but Warehouse A stock MUST fail
            var crossWarehouseArgs = JsonDocument.Parse($$"""
            {
                "productRootId": "{{storeBProduct.ProductRootId:D}}",
                "variantUpdates": [{
                    "variantId": "{{storeBProduct.Id:D}}",
                    "stockUpdates": [{ "warehouseId": "{{warehouseA.Id:D}}", "stock": 5, "trackStock": true }]
                }]
            }
            """).RootElement;
            var crossWarehouseResult = await updateHandler.StageAsync(stageCtx, crossWarehouseArgs);
            crossWarehouseResult.Success.ShouldBeFalse();

            // 3. BulkCatalogUpdate staging targeting Store A's variant MUST skip without leaking OldValue
            var bulkCrossProductArgs = JsonDocument.Parse($$"""
            {
                "productIds": ["{{storeAOnlyProduct.Id:D}}"],
                "priceAdjustment": { "mode": "percent", "value": 10 }
            }
            """).RootElement;
            var bulkCrossProductResult = await bulkHandler.StageAsync(stageCtx, bulkCrossProductArgs);
            bulkCrossProductResult.Success.ShouldBeFalse();
            bulkCrossProductResult.ResultObject.ShouldBeNull();

            // 4. BulkCatalogUpdate staging targeting Store B's variant with Warehouse A stockAdjustment MUST fail
            var bulkCrossWarehouseArgs = JsonDocument.Parse($$"""
            {
                "productIds": ["{{storeBProduct.Id:D}}"],
                "stockAdjustment": { "warehouseId": "{{warehouseA.Id:D}}", "mode": "set", "quantity": 50 }
            }
            """).RootElement;
            var bulkCrossWarehouseResult = await bulkHandler.StageAsync(stageCtx, bulkCrossWarehouseArgs);
            bulkCrossWarehouseResult.Success.ShouldBeFalse();
        }
    }

    [Fact]
    public async Task S11_06_TaxSetupToolAndHandler_WithManualProviderSettings_RequireProvidersManagePermission()
    {
        var taxService = _fixture.GetService<ITaxService>();
        var taxProviderManager = new Mock<ITaxProviderManager>();
        var permEvaluator = CreatePermissionEvaluator();

        var handler = new TaxSetupProposalHandler(taxService, taxProviderManager.Object, permEvaluator);
        var stageTool = new StageTaxSetupMcpTool(Mock.Of<IMcpProposalService>());

        var settingsWriteOnlyExecCtx = CreateExecutionContext(
            scopes: [McpScopes.McpRead, McpScopes.SetupStage],
            permissions: [MerchelloPermissions.Settings.Write]);

        var manualProviderArgs = JsonDocument.Parse("""
        {
            "manualProviderSettings": {
                "activateManualProvider": true,
                "isShippingTaxable": false
            }
        }
        """).RootElement;

        // 1. StageTaxSetupMcpTool MUST block Settings.Write-only callers when manualProviderSettings is supplied
        var toolResult = await stageTool.ExecuteAsync(settingsWriteOnlyExecCtx, manualProviderArgs);
        toolResult.IsError.ShouldBeTrue();
        JsonSerializer.Serialize(toolResult.Data).ShouldContain("\"forbidden\"");

        // 2. TaxSetupProposalHandler.StageAsync MUST record Providers.Manage in RequiredPermissions
        var staged = await handler.StageAsync(CreateStageContext(), manualProviderArgs);
        staged.Success.ShouldBeTrue();
        staged.ResultObject!.RequiredPermissions.ShouldContain(MerchelloPermissions.Settings.Write);
        staged.ResultObject!.RequiredPermissions.ShouldContain(MerchelloPermissions.Providers.Manage);

        // 3. Defense-in-depth: ExecuteAsync MUST also reject Settings.Write-only users
        var settingsOnlyUser = CreateUser("settings-only", [MerchelloSection], [MerchelloPermissions.Settings.Write]);
        var execRes = await handler.ExecuteAsync(
            new McpActionProposal { Id = Guid.NewGuid(), PayloadJson = staged.ResultObject.PayloadJson },
            new McpProposalExecuteContext { UserKey = settingsOnlyUser.Key, UserName = "settings-only", BaseUrl = "https://shop.example.com", CurrentUser = settingsOnlyUser });
        execRes.Success.ShouldBeFalse();
        taxProviderManager.Verify(m => m.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // 4. Tax groups WITHOUT manualProviderSettings still require ONLY Settings.Write
        var groupOnlyArgs = JsonDocument.Parse("""
        {
            "taxGroups": [{ "name": "Standard VAT", "taxPercentage": 20 }]
        }
        """).RootElement;
        var groupStaged = await handler.StageAsync(CreateStageContext(), groupOnlyArgs);
        groupStaged.Success.ShouldBeTrue();
        groupStaged.ResultObject!.RequiredPermissions.ShouldContain(MerchelloPermissions.Settings.Write);
        groupStaged.ResultObject!.RequiredPermissions.ShouldNotContain(MerchelloPermissions.Providers.Manage);
    }

    [Fact]
    public async Task S11_07_CatalogSummaryResourceAndDataSyncOverviewTool_EnforceStoreScopeAndEntityRbac()
    {
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.DataSyncRuns.AddRange(
                    new DataSyncRun
                    {
                        Id = Guid.NewGuid(),
                        StoreId = storeAId,
                        Direction = DataSyncDirection.Import,
                        EntityType = DataSyncEntityType.Products,
                        Status = DataSyncRunStatus.Completed,
                        InputFileName = "store-a-secret-products.csv",
                        DateCreatedUtc = DateTime.UtcNow.AddMinutes(-5)
                    },
                    new DataSyncRun
                    {
                        Id = Guid.NewGuid(),
                        StoreId = storeBId,
                        Direction = DataSyncDirection.Import,
                        EntityType = DataSyncEntityType.Customers,
                        Status = DataSyncRunStatus.Completed,
                        InputFileName = "store-b-vip-customers.csv",
                        DateCreatedUtc = DateTime.UtcNow.AddMinutes(-4)
                    },
                    new DataSyncRun
                    {
                        Id = Guid.NewGuid(),
                        StoreId = storeBId,
                        Direction = DataSyncDirection.Import,
                        EntityType = DataSyncEntityType.Products,
                        Status = DataSyncRunStatus.Completed,
                        InputFileName = "store-b-products.csv",
                        DateCreatedUtc = DateTime.UtcNow.AddMinutes(-3)
                    });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // 1. merchello://store/catalog-summary pinned to Store B with Catalog.Read only
        var storeContext = new StoreContext(new HttpContextAccessor());
        var resourceProvider = new McpResourceProvider(
            scopeProvider,
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            _fixture.GetService<IServiceProvider>(),
            storeContext: storeContext);

        var catalogOnlyExecCtx = CreateExecutionContext(
            scopes: [McpScopes.McpRead, McpScopes.CatalogRead],
            permissions: [MerchelloPermissions.Catalog.Read]);

        using (storeContext.BeginScope(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true))
        {
            var res = await resourceProvider.ReadResourceAsync("merchello://store/catalog-summary", catalogOnlyExecCtx.Auth, "https://shop.example.com");
            res.Found.ShouldBeTrue();
            res.Authorized.ShouldBeTrue();
            res.Text.ShouldNotBeNullOrWhiteSpace();
            res.Text!.ShouldContain("store-b-products.csv");
            res.Text!.ShouldNotContain("store-a-secret-products.csv");
            res.Text!.ShouldNotContain("store-b-vip-customers.csv");
        }

        // 2. GetDataSyncOverviewMcpTool MUST leave Customer & Order counts empty and omit their runs and runs when caller holds Catalog.Read only
        var dataSyncMock = new Mock<IDataSyncService>();
        dataSyncMock.Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new DataSyncMigrationOverviewDto
        {
            ProductRootCount = 12,
            VariantCount = 30,
            WarehouseCount = 2,
            CustomerCount = 500,
            CustomerAddressCount = 650,
            TotalInvoiceCount = 1200,
            ImportedInvoiceCount = 80,
            ActiveRun = new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Customers, InputFileName = "customers.csv" },
            RecentRuns =
            [
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Products, InputFileName = "products.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Customers, InputFileName = "customers.csv" },
                new DataSyncRunDto { Id = Guid.NewGuid(), EntityType = DataSyncEntityType.Orders, InputFileName = "orders.csv" }
            ]
        });

        var overviewTool = new GetDataSyncOverviewMcpTool(dataSyncMock.Object);
        var toolRes = await overviewTool.ExecuteAsync(catalogOnlyExecCtx, JsonDocument.Parse("{}").RootElement);

        toolRes.IsError.ShouldBeFalse();
        var filtered = JsonSerializer.SerializeToElement(toolRes.Data);
        filtered.GetProperty("ProductRootCount").GetInt32().ShouldBe(12);
        // Empty, because a zero would tell the assistant that the store has no customers and orders
        foreach (var name in new[] { "CustomerCount", "CustomerAddressCount", "TotalInvoiceCount", "ImportedInvoiceCount", "ActiveRun" })
        {
            filtered.GetProperty(name).ValueKind.ShouldBe(JsonValueKind.Null, name);
        }

        filtered.GetProperty("withheld").GetString()!.ShouldContain(MerchelloPermissions.Customers.Read);
        filtered.GetProperty("withheld").GetString()!.ShouldContain(MerchelloPermissions.Orders.Read);
        filtered.GetProperty("RecentRuns").Deserialize<List<DataSyncRunDto>>()!
            .ShouldHaveSingleItem().EntityType.ShouldBe(DataSyncEntityType.Products);
    }

    [Fact]
    public async Task S11_08_McpOAuthKillSwitch_ApiKeyAllowEnable_AndMaintenanceClientPruning()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();

        // 1. McpApiKeyService MUST reject key creation when AllowEnable = false
        var disabledOpts = new Mock<IOptionsMonitor<McpOptions>>();
        disabledOpts.Setup(o => o.CurrentValue).Returns(new McpOptions { AllowEnable = false });
        var apiKeyService = new McpApiKeyService(
            scopeProvider,
            new McpApiKeyFactory(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            CreatePermissionEvaluator(),
            Mock.Of<IMcpAuditService>(),
            mcpOptions: disabledOpts.Object);

        var admin = CreateUser("admin", [MerchelloSection], [MerchelloPermissions.Settings.Write], isAdmin: true);
        var keyRes = await apiKeyService.CreateApiKeyAsync(new CreateMcpApiKeyParameters
        {
            Name = "Blocked Key",
            Scopes = [McpScopes.McpRead],
            AuthorizingUser = admin
        });
        keyRes.Success.ShouldBeFalse();

        // 2. McpMaintenanceService MUST prune orphaned DCR clients older than 90 days AND reconcile stale Executing proposals
        var oldOrphanClientId = "mch_client_orphan_old";
        var activeClientId = "mch_client_active_old";
        var staleExecutingId = Guid.NewGuid();
        var now = DateTime.UtcNow;

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.McpOAuthClients.AddRange(
                    new McpOAuthClient
                    {
                        Id = Guid.NewGuid(),
                        ClientId = oldOrphanClientId,
                        ClientName = "Orphan DCR",
                        RedirectUrisJson = "[\"http://127.0.0.1/cb\"]",
                        TokenEndpointAuthMethod = "none",
                        DateCreatedUtc = now.AddDays(-120)
                    },
                    new McpOAuthClient
                    {
                        Id = Guid.NewGuid(),
                        ClientId = activeClientId,
                        ClientName = "Active DCR",
                        RedirectUrisJson = "[\"http://127.0.0.1/cb\"]",
                        TokenEndpointAuthMethod = "none",
                        DateCreatedUtc = now.AddDays(-120)
                    });
                db.McpOAuthGrants.Add(new McpOAuthGrant
                {
                    Id = Guid.NewGuid(),
                    ClientId = activeClientId,
                    ClientName = "Active DCR",
                    UserKey = admin.Key,
                    UserName = "admin",
                    ScopesJson = "[\"mcp:read\"]",
                    AccessTokenPrefix = "mch_mcp_test",
                    AccessTokenHash = McpCryptoHelper.ComputeSha256Hex("at-active"),
                    AccessTokenExpiresAtUtc = now.AddHours(1),
                    RefreshTokenHash = McpCryptoHelper.ComputeSha256Hex("rt-active"),
                    RefreshTokenExpiresAtUtc = now.AddDays(30),
                    DateCreatedUtc = now.AddDays(-5),
                    DateUpdatedUtc = now.AddDays(-5)
                });
                db.McpActionProposals.Add(new McpActionProposal
                {
                    Id = staleExecutingId,
                    ActionKind = McpActionKind.UpdateStoreSettings,
                    Mode = McpProposalMode.DirectExecute,
                    Status = McpProposalStatus.Executing,
                    Title = "Stale Executing",
                    Summary = "Stale",
                    SnapshotHash = "abc",
                    CredentialKind = "api_key",
                    CredentialId = "k1",
                    ExpiresAtUtc = now.AddHours(1),
                    DateCreatedUtc = now.AddHours(-3),
                    DateUpdatedUtc = now.AddHours(-2)
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var maintenanceService = new McpMaintenanceService(scopeProvider);
        var cleanup = await maintenanceService.RunCleanupAsync();
        cleanup.PurgedClientsCount.ShouldBe(1);
        cleanup.AbandonedExecutingProposalsCount.ShouldBe(1);

        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                (await db.McpOAuthClients.AnyAsync(c => c.ClientId == oldOrphanClientId)).ShouldBeFalse();
                (await db.McpOAuthClients.AnyAsync(c => c.ClientId == activeClientId)).ShouldBeTrue();
                var reconciled = await db.McpActionProposals.FirstAsync(p => p.Id == staleExecutingId);
                reconciled.Status.ShouldBe(McpProposalStatus.Failed);
                reconciled.ErrorCode.ShouldBe("execution_abandoned");
                return true;
            });
            scope.Complete();
        }
    }

    [Fact]
    public async Task S11_08_McpOAuthService_StateTooLong_AndDisabledConsentedStoreOnTokenExchange_Rejected()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var storeAId = Guid.NewGuid();
        var storeBId = Guid.NewGuid();
        var storeA = new MerchelloStore { Id = storeAId, StoreKey = "store-a", DisplayName = "Store A", IsDefault = true };
        var storeB = new MerchelloStore { Id = storeBId, StoreKey = "store-b", DisplayName = "Store B", IsDefault = false };

        var multiStoreMock = new Mock<IMerchelloMultiStoreService>();
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeAId, It.IsAny<CancellationToken>())).ReturnsAsync(storeA);
        multiStoreMock.Setup(m => m.GetStoreByIdAsync(storeBId, It.IsAny<CancellationToken>())).ReturnsAsync(storeB);
        multiStoreMock.Setup(m => m.GetDefaultStoreAsync(It.IsAny<CancellationToken>())).ReturnsAsync(storeA);
        multiStoreMock.Setup(m => m.GetAllStoresAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>())).ReturnsAsync([storeA, storeB]);

        var storeContext = new StoreContext(new HttpContextAccessor());
        // Store A has MCP enabled; Store B has MCP DISABLED!
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MerchelloStoreRuntimeSettings
            {
                Mcp = new MerchelloStoreMcpSettings { Enabled = storeContext.CurrentStoreId != storeBId }
            });

        var admin = CreateUser("admin", [MerchelloSection], [MerchelloPermissions.Settings.Write], isAdmin: true);
        var userServiceMock = new Mock<IUserService>();
        userServiceMock.Setup(u => u.GetAsync(admin.Key)).ReturnsAsync(admin);

        var optsMonitor = new Mock<IOptionsMonitor<McpOptions>>();
        optsMonitor.Setup(o => o.CurrentValue).Returns(new McpOptions { AllowEnable = true });

        var oauthService = new McpOAuthService(
            scopeProvider,
            new McpOAuthClientFactory(),
            new McpOAuthAuthorizeRequestFactory(),
            new McpOAuthAuthorizationCodeFactory(),
            new McpOAuthGrantFactory(),
            storeSettingsMock.Object,
            CreatePermissionEvaluator(),
            userServiceMock.Object,
            Mock.Of<IRateLimiter>(),
            Mock.Of<IMcpAuditService>(),
            optsMonitor.Object,
            storeContext: storeContext,
            multiStoreService: multiStoreMock.Object);

        // Seed client + auth code bound to Store B
        var rawVerifier = new string('a', 64);
        var codeChallenge = McpCryptoHelper.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(rawVerifier)));
        var rawCode = "mch_code_storeb_test";
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.McpOAuthClients.Add(new McpOAuthClient
                {
                    Id = Guid.NewGuid(),
                    ClientId = "cli-b30",
                    ClientName = "CLI B30",
                    RedirectUrisJson = "[\"http://127.0.0.1/cb\"]",
                    TokenEndpointAuthMethod = "none",
                    DateCreatedUtc = DateTime.UtcNow
                });
                db.McpOAuthAuthorizationCodes.Add(new McpOAuthAuthorizationCode
                {
                    Id = Guid.NewGuid(),
                    CodeHash = McpCryptoHelper.ComputeSha256Hex(rawCode),
                    ClientId = "cli-b30",
                    RedirectUri = "http://127.0.0.1/cb",
                    CodeChallenge = codeChallenge,
                    CodeChallengeMethod = "S256",
                    UserKey = admin.Key,
                    UserName = "admin",
                    ScopesJson = JsonSerializer.Serialize(new { scopes = new[] { McpScopes.McpRead }, storeId = storeBId }),
                    ExpiresAtUtc = DateTime.UtcNow.AddMinutes(5),
                    DateCreatedUtc = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        // 1. Over-long state (>1024 chars) MUST be rejected with validation error
        using (storeContext.BeginScope(storeAId, "store-a", isDefaultStore: true, isMultiStoreActive: true))
        {
            var authReqRes = await oauthService.CreateAuthorizeRequestAsync(new ValidateMcpOAuthAuthorizeParameters
            {
                ResponseType = "code",
                ClientId = "cli-b30",
                RedirectUri = "http://127.0.0.1/cb",
                CodeChallenge = codeChallenge,
                CodeChallengeMethod = "S256",
                State = new string('s', 1200)
            });
            authReqRes.Success.ShouldBeFalse();

            // 2. Redeeming Store B's code on Store A's enabled host MUST fail because Store B disabled MCP!
            var exchangeRes = await oauthService.ExchangeTokenAsync(new McpOAuthTokenRequest
            {
                GrantType = "authorization_code",
                ClientId = "cli-b30",
                Code = rawCode,
                RedirectUri = "http://127.0.0.1/cb",
                CodeVerifier = rawVerifier
            });
            exchangeRes.Success.ShouldBeFalse();
            exchangeRes.Error.ShouldBe("invalid_grant");
        }
    }

    [Fact]
    public async Task S11_10_McpProposalService_CancelledExecution_FinalizesAsFailedAndVelocityCapsCountExecuting()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var storeContext = new StoreContext(new HttpContextAccessor());
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Mcp = new MerchelloStoreMcpSettings { Enabled = true, AllowWriteProposals = true }
            });
        var optsMonitor = new Mock<IOptionsMonitor<McpOptions>>();
        optsMonitor.Setup(o => o.CurrentValue).Returns(new McpOptions
        {
            AllowEnable = true,
            MaxExecutionsPerHour = 10,
            MaxAffectedRecordsPerDay = 100
        });

        var auditService = new Mock<IMcpAuditService>();
        auditService.Setup(a => a.TryRecordAsync(It.IsAny<RecordMcpAuditParameters>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        using var cts = new CancellationTokenSource();
        var cancellingHandler = new Mock<IMcpProposalHandler>();
        cancellingHandler.SetupGet(h => h.ActionKind).Returns(McpActionKind.UpdateProduct);
        cancellingHandler.SetupGet(h => h.Mode).Returns(McpProposalMode.DirectExecute);
        cancellingHandler.SetupGet(h => h.RequiredPermissions).Returns([MerchelloPermissions.Catalog.Write]);
        cancellingHandler.Setup(h => h.StageAsync(It.IsAny<McpProposalStageContext>(), It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<McpStagedProposalData>
            {
                ResultObject = new McpStagedProposalData
                {
                    ActionKind = McpActionKind.UpdateProduct,
                    Mode = McpProposalMode.DirectExecute,
                    Title = "Cancel Test",
                    Summary = "Test",
                    PayloadJson = "{}",
                    Preview = new McpProposalPreview { AffectedCount = 10 },
                    TargetIds = ["product:1"],
                    SnapshotHash = "hash-1",
                    RequiredPermissions = [MerchelloPermissions.Catalog.Write]
                }
            });
        cancellingHandler.Setup(h => h.ReadCurrentStateAsync(It.IsAny<JsonElement>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(McpProposalState.ForNew("Test", [new McpProposalChangeItem { Entity = "Test", Field = "Name", NewValue = "New" }]));
        cancellingHandler.Setup(h => h.ComputeSnapshotHashAsync(It.IsAny<JsonElement>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("hash-1");
        cancellingHandler.Setup(h => h.ExecuteAsync(It.IsAny<McpActionProposal>(), It.IsAny<McpProposalExecuteContext>(), It.IsAny<CancellationToken>()))
            .Returns<McpActionProposal, McpProposalExecuteContext, CancellationToken>((_, _, token) =>
            {
                cts.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.FromResult(new CrudResult<object>());
            });

        var service = new McpProposalService(
            scopeProvider,
            new McpActionProposalFactory(),
            [cancellingHandler.Object],
            storeSettingsMock.Object,
            CreatePermissionEvaluator(),
            auditService.Object,
            optsMonitor.Object,
            NullLogger<McpProposalService>.Instance,
            storeContext: storeContext);

        var admin = CreateUser("admin", [MerchelloSection], [MerchelloPermissions.Catalog.Write], isAdmin: true);
        var staged = await service.StageAsync(McpActionKind.UpdateProduct, CreateStageContext(), JsonDocument.Parse("{}").RootElement);
        staged.Success.ShouldBeTrue();
        var proposalId = staged.ResultObject!.Id;

        var execRes = await service.ExecuteAsync(proposalId, typedConfirmation: null, currentUser: admin, baseUrl: "https://shop.example.com", ct: cts.Token);
        execRes.Succeeded.ShouldBeFalse();
        execRes.ErrorCode.ShouldBe("execution_cancelled");

        // Proposal MUST be Failed (never stuck in Executing!)
        var loaded = await service.GetProposalAsync(proposalId);
        loaded.ShouldNotBeNull();
        loaded!.Status.ShouldBe(McpProposalStatus.Failed.ToString());
        loaded.ErrorCode.ShouldBe("execution_cancelled");

        // Seed an in-flight Executing proposal consuming 95 of 100 daily affected records; another 10-record proposal MUST hit blast_radius_cap_exceeded
        using (var scope = scopeProvider.CreateScope())
        {
            await scope.ExecuteWithContextAsync(async db =>
            {
                db.McpActionProposals.Add(new McpActionProposal
                {
                    Id = Guid.NewGuid(),
                    ActionKind = McpActionKind.BulkCatalogUpdate,
                    Mode = McpProposalMode.DirectExecute,
                    Status = McpProposalStatus.Executing,
                    Title = "In-Flight Bulk",
                    Summary = "Bulk",
                    AffectedCount = 95,
                    SnapshotHash = "h",
                    CredentialKind = "api_key",
                    CredentialId = "k",
                    ConfirmedAtUtc = DateTime.UtcNow,
                    ExpiresAtUtc = DateTime.UtcNow.AddHours(1),
                    DateCreatedUtc = DateTime.UtcNow,
                    DateUpdatedUtc = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
                return true;
            });
            scope.Complete();
        }

        var staged2 = await service.StageAsync(McpActionKind.UpdateProduct, CreateStageContext(), JsonDocument.Parse("{}").RootElement);
        staged2.Success.ShouldBeTrue();
        var capBlocked = await service.ExecuteAsync(staged2.ResultObject!.Id, typedConfirmation: null, currentUser: admin, baseUrl: "https://shop.example.com");
        capBlocked.Succeeded.ShouldBeFalse();
        capBlocked.ErrorCode.ShouldBe("blast_radius_cap_exceeded");
    }

    [Fact]
    public async Task XB_08_CustomScriptUrlAndConfirmationRedirectUrl_HardenedAcrossSettingsServiceControllerAndMcp()
    {
        // 1. UpdateStoreSettingsProposalHandler MUST reject checkout.customScriptUrl & checkout.confirmationRedirectUrl via MCP
        var storeSettingsService = _fixture.GetService<IMerchelloStoreSettingsService>();
        var handler = new UpdateStoreSettingsProposalHandler(storeSettingsService);

        var mcpScriptRes = await handler.StageAsync(
            CreateStageContext(),
            JsonDocument.Parse("""{"checkout":{"customScriptUrl":"/js/x.js"}}""").RootElement);
        mcpScriptRes.Success.ShouldBeFalse();

        var mcpRedirectRes = await handler.StageAsync(
            CreateStageContext(),
            JsonDocument.Parse("""{"checkout":{"confirmationRedirectUrl":"/thank-you"}}""").RootElement);
        mcpRedirectRes.Success.ShouldBeFalse();

        // 2. Real MerchelloStoreSettingsService MUST reject external/HTTP CustomScriptUrl and off-site ConfirmationRedirectUrl
        var realSettingsService = new MerchelloStoreSettingsService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            _fixture.GetService<ICacheService>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<Core.Checkout.Models.CheckoutSettings>>(m => m.CurrentValue == new Core.Checkout.Models.CheckoutSettings()),
            Mock.Of<IOptionsMonitor<AbandonedCheckoutSettings>>(m => m.CurrentValue == new AbandonedCheckoutSettings()),
            Mock.Of<IOptionsMonitor<InvoiceReminderSettings>>(m => m.CurrentValue == new InvoiceReminderSettings()),
            Mock.Of<IOptionsMonitor<EmailSettings>>(m => m.CurrentValue == new EmailSettings()),
            new HttpContextAccessor(),
            Mock.Of<IMediaUrlResolver>(),
            NullLogger<MerchelloStoreSettingsService>.Instance);

        var config = await realSettingsService.GetStoreConfigurationAsync();
        config.Store.WebsiteUrl = "https://shop.example.com";

        // Reject plaintext HTTP custom script even on same host
        config.Checkout.CustomScriptUrl = "http://shop.example.com/script.js";
        (await realSettingsService.SaveStoreConfigurationAsync(config)).Success.ShouldBeFalse();

        // Reject external third-party HTTPS custom script
        config.Checkout.CustomScriptUrl = "https://evil.example/skim.js";
        (await realSettingsService.SaveStoreConfigurationAsync(config)).Success.ShouldBeFalse();

        // Reject external third-party ConfirmationRedirectUrl
        config.Checkout.CustomScriptUrl = null;
        config.Checkout.ConfirmationRedirectUrl = "https://phish.example/steal";
        (await realSettingsService.SaveStoreConfigurationAsync(config)).Success.ShouldBeFalse();

        // Allow same-origin relative paths
        config.Checkout.CustomScriptUrl = "/js/checkout-analytics.js";
        config.Checkout.ConfirmationRedirectUrl = "/thank-you";
        var okRelative = await realSettingsService.SaveStoreConfigurationAsync(config);
        okRelative.Success.ShouldBeTrue();

        // Allow HTTPS on store's own configured WebsiteUrl host
        config.Checkout.CustomScriptUrl = "https://shop.example.com/js/checkout.js";
        config.Checkout.ConfirmationRedirectUrl = "https://shop.example.com/order-complete";
        var okSameHost = await realSettingsService.SaveStoreConfigurationAsync(config);
        okSameHost.Success.ShouldBeTrue();

        // 3. SettingsApiController MUST require Umbraco Administrator to modify Checkout.CustomScriptUrl
        var nonAdmin = CreateUser("merchandiser", [MerchelloSection], [MerchelloPermissions.Settings.Write], isAdmin: false);
        var backOfficeSecurity = new Mock<IBackOfficeSecurity>();
        backOfficeSecurity.SetupGet(s => s.CurrentUser).Returns(nonAdmin);
        var backOfficeAccessor = new Mock<IBackOfficeSecurityAccessor>();
        backOfficeAccessor.SetupGet(a => a.BackOfficeSecurity).Returns(backOfficeSecurity.Object);

        var settingsServiceMock = new Mock<IMerchelloStoreSettingsService>();
        settingsServiceMock.Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreConfigurationDto { Checkout = new StoreConfigurationCheckoutDto { CustomScriptUrl = null } });

        var controller = new SettingsApiController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            Mock.Of<ILocalityCatalog>(),
            null!,
            settingsServiceMock.Object,
            NullLogger<SettingsApiController>.Instance,
            permissionEvaluator: CreatePermissionEvaluator(),
            backOfficeSecurityAccessor: backOfficeAccessor.Object);

        var forbidRes = await controller.SaveStoreConfiguration(
            new StoreConfigurationDto { Checkout = new StoreConfigurationCheckoutDto { CustomScriptUrl = "/js/injected.js" } },
            CancellationToken.None);
        forbidRes.ShouldBeOfType<ForbidResult>();
        settingsServiceMock.Verify(s => s.SaveStoreConfigurationAsync(It.IsAny<StoreConfigurationDto>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static MerchelloPermissionEvaluator CreatePermissionEvaluator() =>
        new(Mock.Of<IOptionsMonitor<MerchelloAuthorizationOptions>>(o => o.CurrentValue == new MerchelloAuthorizationOptions()));

    private static McpProposalStageContext CreateStageContext() => new()
    {
        CredentialKind = "api_key",
        CredentialId = "k-test",
        UserKey = Guid.NewGuid(),
        UserName = "tester",
        BaseUrl = "https://shop.example.com"
    };

    private static McpToolExecutionContext CreateExecutionContext(
        IReadOnlyCollection<string> scopes,
        IReadOnlyCollection<string> permissions)
    {
        var scopeSet = new HashSet<string>(scopes, StringComparer.OrdinalIgnoreCase);
        return new McpToolExecutionContext
        {
            RequestId = "req-b30",
            Auth = new AuthenticatedMcpContext
            {
                CredentialKind = "oauth",
                CredentialId = "cred-b30",
                CredentialPrefix = "mch_mcp_b30",
                UserKey = Guid.NewGuid(),
                UserName = "tester",
                GrantedScopes = scopeSet,
                EffectiveScopes = scopeSet,
                EffectivePermissions = new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase),
                AllowWriteProposals = true
            },
            BaseUrl = "https://shop.example.com"
        };
    }

    private static IUser CreateUser(string username, string[] sections, string[] permissions, bool isAdmin = false)
    {
        var groupMock = new Mock<IReadOnlyUserGroup>();
        groupMock.SetupGet(g => g.Key).Returns(Guid.NewGuid());
        groupMock.SetupGet(g => g.Alias).Returns(isAdmin ? "admin" : "editor");
        groupMock.SetupGet(g => g.AllowedSections).Returns(sections);
        groupMock.SetupGet(g => g.Permissions).Returns(new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase));

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Username).Returns(username);
        userMock.SetupGet(u => u.Name).Returns(username);
        userMock.SetupGet(u => u.IsApproved).Returns(true);
        userMock.SetupGet(u => u.IsLockedOut).Returns(false);
        userMock.SetupGet(u => u.AllowedSections).Returns(sections);
        userMock.SetupGet(u => u.Groups).Returns([groupMock.Object]);
        return userMock.Object;
    }
}
