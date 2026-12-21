using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Merchello.Authorization.Services.Interfaces;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Accounting.Dtos;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Accounting.Services;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.Accounting.Services.Parameters;
using Merchello.Core.AddressLookup.Dtos;
using Merchello.Core.AddressLookup.Models;
using Merchello.Core.AddressLookup.Providers;
using Merchello.Core.AddressLookup.Providers.BuiltIn;
using Merchello.Core.AddressLookup.Providers.Interfaces;
using Merchello.Core.AddressLookup.Providers.Models;
using Merchello.Core.AddressLookup.Services.Interfaces;
using Merchello.Core.ApiKeys.Factories;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.ApiKeys.Services;
using Merchello.Core.ApiKeys.Services.Parameters;
using Merchello.Core.Auditing.Dtos;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Auditing.Services.Interfaces;
using Merchello.Core.Auditing.Services.Parameters;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Models;
using Merchello.Core.Authorization.Services;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Services.Interfaces;
using Merchello.Core.Customers.Dtos;
using Merchello.Core.Customers.Factories;
using Merchello.Core.Customers.Services;
using Merchello.Core.Customers.Services.Interfaces;
using Merchello.Core.Customers.Services.Parameters;
using Merchello.Core.Data;
using Merchello.Core.DraftOrders.Services.Interfaces;
using Merchello.Core.Email.Services.Interfaces;
using Merchello.Core.Email.Services.Parameters;
using Merchello.Core.ExchangeRates.Services.Interfaces;
using Merchello.Core.Fulfilment.Services.Interfaces;
using Merchello.Core.Locality.Factories;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Notifications.Interfaces;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Services.Interfaces;
using Merchello.Core.Payments.Services.Parameters;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Reporting.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.RateLimiting;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Shipping.Models;
using Merchello.Core.Shipping.Services.Interfaces;
using Merchello.Middleware;
using Merchello.Routing;
using Merchello.Services;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;
using CoreConstants = Merchello.Core.Constants;

namespace Merchello.Tests.Security;

/// <summary>
/// Adversarial security, RBAC, multi-store governance, and platform hardening regression tests
/// covering Wave 1A findings (P0-1, P0-2, P1-1/P3-2, P1-2, P2-1/P2-2/P3-5, P2-3/P2-4/P2-5,
/// P3-1/P3-3/P3-4/P3-6/P3-8, and Address Lookup multi-store override &amp; activation guards).
/// </summary>
[Collection("Integration Tests")]
public class AdversarialAuditSecurityGovernanceTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;

    public AdversarialAuditSecurityGovernanceTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
    }

    // =====================================================
    // P0-1: Guard MCP configuration changes in SettingsApiController.SaveStoreConfiguration
    // =====================================================

    [Fact]
    public async Task P0_1_SettingsApiController_NonAdminAndApiKey_ForbiddenFromChangingMcpSettings()
    {
        var existingConfig = new StoreConfigurationDto
        {
            StoreKey = "default",
            Mcp = new StoreConfigurationMcpDto
            {
                Enabled = false,
                AllowWriteProposals = false,
                PublicBaseUrl = null,
                DailyToolCallQuota = 2000,
                DefaultRateLimitPerMinute = 60,
                AllowedScopes = ["catalog:read"]
            }
        };

        var settingsServiceMock = new Mock<IMerchelloStoreSettingsService>();
        settingsServiceMock
            .Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(existingConfig);
        settingsServiceMock
            .Setup(s => s.SaveStoreConfigurationAsync(It.IsAny<StoreConfigurationDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoreConfigurationDto dto, CancellationToken _) => new CrudResult<StoreConfigurationDto> { ResultObject = dto });

        var nonAdminUser = CreateBackOfficeUser(
            "merchandiser",
            isAdmin: false,
            permissions: [MerchelloPermissions.Settings.Write]);
        var nonAdminController = CreateSettingsController(settingsServiceMock.Object, nonAdminUser);

        // Every individual MCP field change must be rejected for non-admins
        var mutatedPayloads = new[]
        {
            BuildMcpConfig(enabled: true),
            BuildMcpConfig(allowWriteProposals: true),
            BuildMcpConfig(publicBaseUrl: "https://mcp.example.com"),
            BuildMcpConfig(dailyToolCallQuota: 5000),
            BuildMcpConfig(defaultRateLimitPerMinute: 120),
            BuildMcpConfig(allowedScopes: ["catalog:read", "orders:write"])
        };

        foreach (var payload in mutatedPayloads)
        {
            var res = await nonAdminController.SaveStoreConfiguration(payload, CancellationToken.None);
            res.ShouldBeOfType<ForbidResult>();
        }

        // M2M API key must also be forbidden from changing MCP settings
        var apiKeyController = CreateSettingsController(
            settingsServiceMock.Object,
            currentUser: null,
            principal: CreateApiKeyPrincipal(Guid.NewGuid(), storeId: null));
        (await apiKeyController.SaveStoreConfiguration(BuildMcpConfig(enabled: true), CancellationToken.None))
            .ShouldBeOfType<ForbidResult>();

        settingsServiceMock.Verify(
            s => s.SaveStoreConfigurationAsync(It.IsAny<StoreConfigurationDto>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Non-admin saving non-MCP settings with equivalent MCP values (normalized scope whitespace/casing) succeeds
        var unchangedMcpPayload = BuildMcpConfig(allowedScopes: ["  CATALOG:READ  "]);
        unchangedMcpPayload.Store.Name = "Renamed Store";
        (await nonAdminController.SaveStoreConfiguration(unchangedMcpPayload, CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();

        // Umbraco Administrator CAN mutate MCP settings
        var adminUser = CreateBackOfficeUser("admin", isAdmin: true, permissions: [MerchelloPermissions.Settings.Write]);
        var adminController = CreateSettingsController(settingsServiceMock.Object, adminUser);
        (await adminController.SaveStoreConfiguration(BuildMcpConfig(enabled: true, allowWriteProposals: true), CancellationToken.None))
            .ShouldBeOfType<OkObjectResult>();

        settingsServiceMock.Verify(
            s => s.SaveStoreConfigurationAsync(It.IsAny<StoreConfigurationDto>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    // =====================================================
    // P0-2: Multi-Store isolation on Customer Privacy & Merge
    // =====================================================

    [Fact]
    public async Task P0_2_CustomersApiController_RestrictedStoreUserAndPinnedApiKey_ForbiddenOnPrivacyAndMergeEndpoints()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStoreGroupKey = Guid.NewGuid();
        var storeBGroupKey = Guid.NewGuid();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        (await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = defaultStore.Id,
            DisplayName = defaultStore.DisplayName,
            IsActive = true,
            IsDefault = true,
            SortOrder = defaultStore.SortOrder,
            AllowedUserGroupKeys = [defaultStoreGroupKey]
        })).Success.ShouldBeTrue();
        var storeB = await CreateSecondaryStoreAsync(multiStoreService, "store-b", storeBGroupKey);

        var customerId = Guid.NewGuid();
        var targetCustomerId = Guid.NewGuid();

        var customerServiceMock = new Mock<ICustomerService>();
        var mergeServiceMock = new Mock<ICustomerMergeService>();
        var privacyServiceMock = new Mock<ICustomerPrivacyService>();
        privacyServiceMock
            .Setup(s => s.GetPrivacySummaryAsync(customerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<CustomerPrivacySummaryDto> { ResultObject = new CustomerPrivacySummaryDto { CustomerId = customerId } });
        mergeServiceMock
            .Setup(s => s.PreviewMergeAsync(customerId, targetCustomerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<CustomerMergePreviewDto>
            {
                ResultObject = new CustomerMergePreviewDto
                {
                    SourceCustomer = new CustomerListItemDto { Id = customerId, Email = "src@example.com" },
                    TargetCustomer = new CustomerListItemDto { Id = targetCustomerId, Email = "tgt@example.com" }
                }
            });

        // 1. Restricted-store user (can only access storeB, not default store) -> Forbid on all 6 endpoints
        var restrictedUser = CreateBackOfficeUser(
            "store-b-user",
            isAdmin: false,
            groupKeys: [storeBGroupKey],
            permissions:
            [
                MerchelloPermissions.Customers.Read,
                MerchelloPermissions.Customers.Write,
                MerchelloPermissions.Customers.Export,
                MerchelloPermissions.Customers.Erase
            ]);

        var restrictedController = CreateCustomersController(
            customerServiceMock.Object,
            mergeServiceMock.Object,
            privacyServiceMock.Object,
            multiStoreService,
            restrictedUser);

        (await restrictedController.DeleteCustomer(customerId, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await restrictedController.PreviewMergeCustomers(
            new MergeCustomersPreviewRequestDto { SourceCustomerId = customerId, TargetCustomerId = targetCustomerId },
            CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await restrictedController.MergeCustomers(
            new MergeCustomersDto { SourceCustomerId = customerId, TargetCustomerId = targetCustomerId },
            CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await restrictedController.GetPrivacySummary(customerId, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await restrictedController.DownloadDsarExport(customerId, ct: CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await restrictedController.EraseCustomer(
            customerId,
            new EraseCustomerDto { Reason = "GDPR test" },
            CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        // 2. Store-pinned M2M API key -> Forbid on all 6 endpoints
        var pinnedApiKeyController = CreateCustomersController(
            customerServiceMock.Object,
            mergeServiceMock.Object,
            privacyServiceMock.Object,
            multiStoreService,
            currentUser: null,
            principal: CreateApiKeyPrincipal(Guid.NewGuid(), storeId: storeB.Id));

        (await pinnedApiKeyController.DeleteCustomer(customerId, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await pinnedApiKeyController.PreviewMergeCustomers(
            new MergeCustomersPreviewRequestDto { SourceCustomerId = customerId, TargetCustomerId = targetCustomerId },
            CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await pinnedApiKeyController.MergeCustomers(
            new MergeCustomersDto { SourceCustomerId = customerId, TargetCustomerId = targetCustomerId },
            CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await pinnedApiKeyController.GetPrivacySummary(customerId, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await pinnedApiKeyController.DownloadDsarExport(customerId, ct: CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await pinnedApiKeyController.EraseCustomer(
            customerId,
            new EraseCustomerDto { Reason = "GDPR test" },
            CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        customerServiceMock.Verify(s => s.DeleteAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        privacyServiceMock.Verify(s => s.ExportCustomerDataAsync(It.IsAny<ExportCustomerDataParameters>(), It.IsAny<CancellationToken>()), Times.Never);
        privacyServiceMock.Verify(s => s.EraseCustomerAsync(It.IsAny<EraseCustomerParameters>(), It.IsAny<CancellationToken>()), Times.Never);

        // 3. Umbraco Administrator in multi-store mode is still allowed
        var adminUser = CreateBackOfficeUser("admin", isAdmin: true);
        var adminController = CreateCustomersController(
            customerServiceMock.Object,
            mergeServiceMock.Object,
            privacyServiceMock.Object,
            multiStoreService,
            adminUser);

        (await adminController.GetPrivacySummary(customerId, CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        (await adminController.PreviewMergeCustomers(
            new MergeCustomersPreviewRequestDto { SourceCustomerId = customerId, TargetCustomerId = targetCustomerId },
            CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task P0_2_CustomerPrivacyAndMergeServices_RejectRestrictedStoreSubsetScope()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var source = dataBuilder.CreateCustomer("src-restricted@example.com");
        var target = dataBuilder.CreateCustomer("tgt-restricted@example.com");
        await dataBuilder.SaveChangesAsync();

        var restrictedContext = new StoreContext();
        restrictedContext.SetStore(Guid.Empty, "all", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: true);
        restrictedContext.SetAllowedStores([Guid.NewGuid()], includesDefaultStore: false);

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var privacyService = new CustomerPrivacyService(
            scopeProvider,
            new AddressFactory(),
            new AuditTrailEntryFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            NullLogger<CustomerPrivacyService>.Instance,
            storeContext: restrictedContext);

        var mergeService = new CustomerMergeService(
            scopeProvider,
            new Merchello.Core.DigitalProducts.Factories.DownloadLinkFactory(Options.Create(new MerchelloSettings())),
            new AuditTrailEntryFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            NullLogger<CustomerMergeService>.Instance,
            storeContext: restrictedContext);

        var summaryResult = await privacyService.GetPrivacySummaryAsync(source.Id);
        summaryResult.Success.ShouldBeFalse();
        summaryResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("Administrator", StringComparison.OrdinalIgnoreCase));

        var exportResult = await privacyService.ExportCustomerDataAsync(new ExportCustomerDataParameters { CustomerId = source.Id });
        exportResult.Success.ShouldBeFalse();

        var eraseResult = await privacyService.EraseCustomerAsync(new EraseCustomerParameters { CustomerId = source.Id, Reason = "test" });
        eraseResult.Success.ShouldBeFalse();

        var previewResult = await mergeService.PreviewMergeAsync(source.Id, target.Id);
        previewResult.Success.ShouldBeFalse();

        var mergeResult = await mergeService.MergeAsync(new MergeCustomersParameters
        {
            SourceCustomerId = source.Id,
            TargetCustomerId = target.Id
        });
        mergeResult.Success.ShouldBeFalse();
    }

    // =====================================================
    // P1-1 & P3-2: CommerceApiKeyService explicit-grant non-escalation & TOCTOU re-check
    // =====================================================

    [Theory]
    [InlineData(MerchelloAuthorizationEnforcementMode.AuditOnly)]
    [InlineData(MerchelloAuthorizationEnforcementMode.LegacySectionOnly)]
    public async Task P1_1_CommerceApiKeyService_PermissiveEnforcementModes_NeverEscalateAssignableOrMintablePermissions(
        MerchelloAuthorizationEnforcementMode mode)
    {
        var evaluator = CreatePermissionEvaluator(mode);
        var service = new CommerceApiKeyService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new CommerceApiKeyFactory(),
            new AuditTrailEntryFactory(),
            evaluator,
            NullLogger<CommerceApiKeyService>.Instance);

        var limitedUser = CreateBackOfficeUser(
            "catalog-viewer",
            isAdmin: false,
            permissions: [MerchelloPermissions.Catalog.Read]);

        var assignable = service.GetAssignablePermissions(limitedUser);
        assignable.Select(p => p.Verb).ShouldBe([MerchelloPermissions.Catalog.Read]);

        // Attempting to mint a higher-privilege key MUST fail even in AuditOnly / LegacySectionOnly
        var escalatedCreate = await service.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "Escalated Key",
            Permissions = [MerchelloPermissions.Settings.Write],
            AuthorizingUser = limitedUser
        });
        escalatedCreate.Success.ShouldBeFalse();
        escalatedCreate.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("lacks this permission", StringComparison.OrdinalIgnoreCase));

        // Minting a key with the user's explicit permission succeeds
        var validCreate = await service.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "Valid Catalog Read Key",
            Permissions = [MerchelloPermissions.Catalog.Read],
            AuthorizingUser = limitedUser
        });
        validCreate.Success.ShouldBeTrue();

        // Administrators still see all assignable permissions
        var adminUser = CreateBackOfficeUser("admin", isAdmin: true);
        service.GetAssignablePermissions(adminUser).Count.ShouldBeGreaterThan(10);
    }

    [Fact]
    public async Task P3_2_CommerceApiKeyService_UpdateAndRotate_ReverifyTrackedPermissionsInsideWriteTransaction()
    {
        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var realEvaluator = CreatePermissionEvaluator();
        var adminUser = CreateBackOfficeUser("admin", isAdmin: true);

        var setupService = new CommerceApiKeyService(
            scopeProvider,
            new CommerceApiKeyFactory(),
            new AuditTrailEntryFactory(),
            realEvaluator,
            NullLogger<CommerceApiKeyService>.Instance);

        var created = await setupService.CreateAsync(new CreateCommerceApiKeyParameters
        {
            Name = "High-Priv Key",
            Permissions = [MerchelloPermissions.Catalog.Read, MerchelloPermissions.Orders.Write],
            AuthorizingUser = adminUser
        });
        created.Success.ShouldBeTrue();
        var keyId = created.ResultObject!.ApiKey.Id;
        var originalPrefix = created.ResultObject.ApiKey.KeyPrefix;

        // Simulate TOCTOU: caller passes pre-read check (1st evaluation returns true) but loses permission
        // before write transaction evaluates trackedPermissions (2nd evaluation returns false).
        var operatorUser = CreateBackOfficeUser(
            "operator",
            isAdmin: false,
            permissions: [MerchelloPermissions.Catalog.Read, MerchelloPermissions.Orders.Write]);

        var updateCallCount = 0;
        var toctouEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        toctouEvaluator.Setup(e => e.HasSectionAccess(operatorUser)).Returns(true);
        toctouEvaluator.Setup(e => e.IsAdministrator(operatorUser)).Returns(false);
        toctouEvaluator.Setup(e => e.HasExplicitPermission(operatorUser, MerchelloPermissions.Catalog.Read)).Returns(true);
        toctouEvaluator.Setup(e => e.HasExplicitPermission(operatorUser, MerchelloPermissions.Orders.Write))
            .Returns(() => ++updateCallCount == 1);

        var toctouService = new CommerceApiKeyService(
            scopeProvider,
            new CommerceApiKeyFactory(),
            new AuditTrailEntryFactory(),
            toctouEvaluator.Object,
            NullLogger<CommerceApiKeyService>.Instance);

        var updateResult = await toctouService.UpdateAsync(new UpdateCommerceApiKeyParameters
        {
            Id = keyId,
            Name = "Should Not Persist",
            AuthorizingUser = operatorUser
        });
        updateResult.Success.ShouldBeFalse();
        updateCallCount.ShouldBeGreaterThanOrEqualTo(2);

        // Same TOCTOU check for RotateAsync
        var rotateCallCount = 0;
        toctouEvaluator.Setup(e => e.HasExplicitPermission(operatorUser, MerchelloPermissions.Orders.Write))
            .Returns(() => ++rotateCallCount == 1);

        var rotateResult = await toctouService.RotateAsync(new RotateCommerceApiKeyParameters
        {
            Id = keyId,
            AuthorizingUser = operatorUser
        });
        rotateResult.Success.ShouldBeFalse();
        rotateCallCount.ShouldBeGreaterThanOrEqualTo(2);

        // Verify persisted key was not modified or rotated
        var unchanged = await setupService.GetByIdAsync(keyId);
        unchanged.ShouldNotBeNull();
        unchanged!.Name.ShouldBe("High-Priv Key");
        unchanged.KeyPrefix.ShouldBe(originalPrefix);
    }

    // =====================================================
    // P1-2: DocumentHtmlToPdfRenderer recursion, page, and block invocation DoS guards
    // =====================================================

    [Fact]
    public void P1_2_DocumentHtmlToPdfRenderer_EnforcesRecursionDepth_MaxPages_AndMaxBlockInvocations()
    {
        var pdfService = new PdfService();
        var renderer = new DocumentHtmlToPdfRenderer(pdfService);

        // 1. Deeply nested divs + spans (depth 150 > MaxRecursionDepth=64) must not overflow stack
        var nestedHtml = new StringBuilder();
        for (var i = 0; i < 150; i++) nestedHtml.Append("<div>");
        nestedHtml.Append("<p>");
        for (var i = 0; i < 150; i++) nestedHtml.Append("<span>");
        nestedHtml.Append("Deep payload");
        for (var i = 0; i < 150; i++) nestedHtml.Append("</span>");
        nestedHtml.Append("</p>");
        for (var i = 0; i < 150; i++) nestedHtml.Append("</div>");

        using (var deepDoc = pdfService.CreateDocument("Deep HTML"))
        {
            renderer.AppendHtmlPages(deepDoc, new DocumentHtmlToPdfRequest
            {
                DocumentTitle = "Deep HTML",
                HeaderTitle = "Test",
                CompanyName = "Acme",
                HtmlContent = nestedHtml.ToString()
            });
            deepDoc.PageCount.ShouldBeGreaterThanOrEqualTo(1);
            deepDoc.PageCount.ShouldBeLessThanOrEqualTo(DocumentHtmlToPdfRenderer.MaxPages);
        }

        // 2. Massive paragraph payload must cap cleanly at MaxPages (100)
        var hugeHtml = new StringBuilder();
        for (var i = 0; i < 6000; i++)
        {
            hugeHtml.Append("<p>Line ").Append(i).Append(" - pagination cap stress paragraph content for PDF DoS guard verification.</p>");
        }

        using (var cappedDoc = pdfService.CreateDocument("Capped Pages"))
        {
            renderer.AppendHtmlPages(cappedDoc, new DocumentHtmlToPdfRequest
            {
                DocumentTitle = "Capped Pages",
                HeaderTitle = "Test",
                CompanyName = "Acme",
                HtmlContent = hugeHtml.ToString()
            });
            cappedDoc.PageCount.ShouldBe(DocumentHtmlToPdfRenderer.MaxPages);
        }

        // 3. Repeated native block placeholders must cap at MaxBlockInvocations (20)
        var blockHtml = string.Concat(Enumerable.Repeat("<p>{{block:totals}}</p>", 35));
        var invocations = 0;
        using (var blockDoc = pdfService.CreateDocument("Capped Blocks"))
        {
            renderer.AppendHtmlPages(blockDoc, new DocumentHtmlToPdfRequest
            {
                DocumentTitle = "Capped Blocks",
                HeaderTitle = "Test",
                CompanyName = "Acme",
                HtmlContent = blockHtml,
                RenderNativeBlock = (_, _, page, graphics, y) =>
                {
                    invocations++;
                    return (page, graphics, y + 8);
                }
            });
            invocations.ShouldBe(DocumentHtmlToPdfRenderer.MaxBlockInvocations);
        }
    }

    // =====================================================
    // P2-1, P2-2 & P3-5: Audit Trail PII/Email Oracle, Multi-Store Global API Key Isolation, & Deep Truncation
    // =====================================================

    [Fact]
    public async Task P2_1_AuditTrail_BlocksEmailSearchOracle_AndRedactsUserNameAndNestedExtendedData()
    {
        var auditService = _fixture.GetService<IAuditTrailService>();
        using var jsonDoc = JsonDocument.Parse("""{"nestedJsonEmail":"json-victim@example.com","items":["arr-victim@example.com"]}""");

        var logged = await auditService.LogAsync(new LogAuditEntryParameters
        {
            EntityType = "Customer",
            EntityId = Guid.NewGuid(),
            EntityReference = "alice@example.com",
            Action = AuditAction.Updated,
            ActionDescription = "Updated profile for alice@example.com",
            UserName = "alice@example.com",
            UserEmail = "alice@example.com",
            Source = "Backoffice",
            ExtendedData = new Dictionary<string, object>
            {
                ["directEmail"] = "direct-victim@example.com",
                ["nestedDict"] = new Dictionary<string, object>
                {
                    ["contact"] = "dict-victim@example.com"
                },
                ["listValues"] = new List<object> { "list-victim@example.com" },
                ["jsonBlob"] = jsonDoc.RootElement.Clone()
            }
        });
        logged.Success.ShouldBeTrue();
        var entryId = logged.ResultObject!.Id;

        var noPiiPerms = new Mock<IMerchelloCurrentUserPermissionService>();
        noPiiPerms.Setup(p => p.HasPermission(MerchelloPermissions.Customers.Read)).Returns(false);
        var restrictedController = new AuditTrailApiController(auditService, noPiiPerms.Object);

        // Email-existence oracle must return 0 matches without Customers.Read
        var oraclePage = await restrictedController.Query(searchTerm: "alice@example.com");
        oraclePage.Items.ShouldBeEmpty();

        // Unfiltered query redacts UserName, UserEmail, EntityReference, and ActionDescription
        var listPage = await restrictedController.Query();
        var listItem = listPage.Items.Single(i => i.Id == entryId);
        listItem.UserEmail.ShouldBeNull();
        listItem.UserName.ShouldBe("[redacted-email]");
        listItem.EntityReference.ShouldBe("[redacted-email]");
        listItem.ActionDescription!.ShouldContain("[redacted-email]");
        listItem.ActionDescription!.ShouldNotContain("alice@example.com");

        // Detail endpoint recursively redacts UserName and all string values in ExtendedData
        var detailOk = (await restrictedController.GetEntry(entryId)).ShouldBeOfType<OkObjectResult>();
        var detail = detailOk.Value.ShouldBeOfType<AuditTrailEntryDto>();
        detail.UserName.ShouldBe("[redacted-email]");
        detail.UserEmail.ShouldBeNull();

        var serializedExtended = JsonSerializer.Serialize(detail.ExtendedData);
        serializedExtended.ShouldNotContain("direct-victim@example.com");
        serializedExtended.ShouldNotContain("dict-victim@example.com");
        serializedExtended.ShouldNotContain("list-victim@example.com");
        serializedExtended.ShouldNotContain("json-victim@example.com");
        serializedExtended.ShouldNotContain("arr-victim@example.com");
        serializedExtended.ShouldContain("[redacted-email]");

        // Caller WITH Customers.Read can search and view unredacted emails
        var withPiiPerms = new Mock<IMerchelloCurrentUserPermissionService>();
        withPiiPerms.Setup(p => p.HasPermission(MerchelloPermissions.Customers.Read)).Returns(true);
        var privilegedController = new AuditTrailApiController(auditService, withPiiPerms.Object);

        var allowedPage = await privilegedController.Query(searchTerm: "alice@example.com");
        allowedPage.Items.Count().ShouldBe(1);
        allowedPage.Items.First().UserName.ShouldBe("alice@example.com");
    }

    [Fact]
    public async Task P2_2_AuditTrailService_RestrictedMultiStoreScope_ExcludesGlobalCommerceApiKeysAcrossAllReadPaths()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        var storeB = await CreateSecondaryStoreAsync(multiStoreService, "store-b-audit", Guid.NewGuid());

        var correlationId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var globalKeyEntityId = Guid.NewGuid();
        var defaultStoreKeyEntityId = Guid.NewGuid();

        var scopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var optionsMonitor = Mock.Of<IOptionsMonitor<AuditTrailOptions>>(o => o.CurrentValue == new AuditTrailOptions { Enabled = true });

        // Log one Global (StoreId = null) CommerceApiKey entry and one Default-Store (StoreId = defaultStore.Id) entry
        var unrestrictedService = new AuditTrailService(
            scopeProvider,
            new AuditTrailEntryFactory(),
            optionsMonitor,
            NullLogger<AuditTrailService>.Instance,
            multiStoreService: multiStoreService);

        var globalLog = await unrestrictedService.LogAsync(new LogAuditEntryParameters
        {
            StoreId = null,
            EntityType = "CommerceApiKey",
            EntityId = globalKeyEntityId,
            EntityReference = "mk_live_global",
            Action = AuditAction.AccessGranted,
            ActionDescription = "Created global M2M key",
            UserId = actorUserId,
            CorrelationId = correlationId,
            Source = "Backoffice"
        });
        globalLog.Success.ShouldBeTrue();
        var globalAuditId = globalLog.ResultObject!.Id;

        var defaultStoreLog = await unrestrictedService.LogAsync(new LogAuditEntryParameters
        {
            StoreId = defaultStore.Id,
            EntityType = "CommerceApiKey",
            EntityId = defaultStoreKeyEntityId,
            EntityReference = "mk_live_default",
            Action = AuditAction.AccessGranted,
            ActionDescription = "Created store-scoped M2M key",
            UserId = actorUserId,
            CorrelationId = correlationId,
            Source = "Backoffice"
        });
        defaultStoreLog.Success.ShouldBeTrue();
        var defaultStoreAuditId = defaultStoreLog.ResultObject!.Id;

        // Scoped to Default Store in a multi-store deployment (normally matches StoreId == null for legacy rows,
        // so without P2-2 it WOULD have leaked global CommerceApiKey audit entries!)
        var restrictedStoreContext = new StoreContext();
        restrictedStoreContext.SetStore(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true, isAllStoresScope: false);

        var scopedAuditService = new AuditTrailService(
            scopeProvider,
            new AuditTrailEntryFactory(),
            optionsMonitor,
            NullLogger<AuditTrailService>.Instance,
            storeContext: restrictedStoreContext,
            multiStoreService: multiStoreService);

        // Verify ALL read/export paths exclude StoreId == null CommerceApiKey
        var queried = await scopedAuditService.QueryAsync(new AuditTrailQueryParameters { Page = 1, PageSize = 50 });
        queried.Items.Select(e => e.Id).ShouldNotContain(globalAuditId);
        queried.Items.Select(e => e.Id).ShouldContain(defaultStoreAuditId);

        (await scopedAuditService.GetByIdAsync(globalAuditId)).ShouldBeNull();
        (await scopedAuditService.GetByIdAsync(defaultStoreAuditId)).ShouldNotBeNull();

        (await scopedAuditService.GetEntityHistoryAsync("CommerceApiKey", globalKeyEntityId)).ShouldBeEmpty();
        (await scopedAuditService.GetEntityHistoryAsync("CommerceApiKey", defaultStoreKeyEntityId)).Count.ShouldBe(1);

        var userActivity = await scopedAuditService.GetUserActivityAsync(actorUserId);
        userActivity.Select(e => e.Id).ShouldNotContain(globalAuditId);
        userActivity.Select(e => e.Id).ShouldContain(defaultStoreAuditId);

        var byCorrelation = await scopedAuditService.GetByCorrelationIdAsync(correlationId);
        byCorrelation.Select(e => e.Id).ShouldNotContain(globalAuditId);
        byCorrelation.Select(e => e.Id).ShouldContain(defaultStoreAuditId);

        using var exportStream = await scopedAuditService.ExportAsync(new AuditTrailExportParameters { Format = ExportFormat.Json });
        using var reader = new StreamReader(exportStream, Encoding.UTF8);
        var exportedJson = await reader.ReadToEndAsync();
        exportedJson.ShouldNotContain("mk_live_global");
        exportedJson.ShouldContain("mk_live_default");

        // Ensure unused variable warning avoided for storeB
        storeB.Id.ShouldNotBe(Guid.Empty);
    }

    [Fact]
    public void P3_5_AuditTrailEntryFactory_DeeplyNestedExtendedData_TruncatesNonPrimitivesInsteadOfLeakingSecrets()
    {
        var factory = new AuditTrailEntryFactory();

        // Depth 0 -> 1 -> 2 -> 3 -> 4 (dict at depth 4 must be replaced by "[Truncated]")
        var deepDict = new Dictionary<string, object>
        {
            ["lvl1"] = new Dictionary<string, object>
            {
                ["lvl2"] = new Dictionary<string, object>
                {
                    ["lvl3"] = new Dictionary<string, object>
                    {
                        ["lvl4"] = new Dictionary<string, object>
                        {
                            ["apiSecret"] = "super-secret-value-must-not-leak"
                        }
                    }
                }
            }
        };

        using var deepJson = JsonDocument.Parse(
            """{"a":{"b":{"c":{"d":{"e":{"password":"json-secret-must-not-leak"}}}}}}""");
        deepDict["deepJson"] = deepJson.RootElement.Clone();

        var entry = factory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Setting",
            EntityId = Guid.NewGuid(),
            Action = AuditAction.Updated,
            ExtendedData = deepDict
        });

        var serialized = JsonSerializer.Serialize(entry.ExtendedData);
        serialized.ShouldContain("[Truncated]");
        serialized.ShouldNotContain("super-secret-value-must-not-leak");
        serialized.ShouldNotContain("json-secret-must-not-leak");
    }

    // =====================================================
    // P2-3, P2-4, P2-5: Email Preview caps, Orders batch caps, Duplicate Order FX & mixed-pickup
    // =====================================================

    [Fact]
    public async Task P2_3_EmailService_PreviewDraftAsync_EnforcesFieldLengthCaps()
    {
        var emailService = _fixture.GetService<IEmailService>();

        var oversizedBody = await emailService.PreviewDraftAsync(new PreviewEmailDraftParameters
        {
            Topic = CoreConstants.EmailTopics.OrderCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{order.customerEmail}}",
            SubjectExpression = "Order Confirmation",
            UseCustomCopy = true,
            BodyContent = new string('x', 65_537)
        });
        oversizedBody.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        oversizedBody.ErrorMessage!.ShouldContain("65536");

        var oversizedSubject = await emailService.PreviewDraftAsync(new PreviewEmailDraftParameters
        {
            Topic = CoreConstants.EmailTopics.OrderCreated,
            TemplatePath = "OrderConfirmation.cshtml",
            ToExpression = "{{order.customerEmail}}",
            SubjectExpression = new string('s', 501)
        });
        oversizedSubject.ErrorMessage.ShouldNotBeNullOrWhiteSpace();
        oversizedSubject.ErrorMessage!.ShouldContain("500");
    }

    [Fact]
    public async Task P2_4_OrdersApiController_BatchPrintAndBatchExport_EnforceInvoiceIdCaps()
    {
        var printRendererMock = new Mock<IOrderDocumentRenderer>();
        var exportRendererMock = new Mock<IOrderExportRenderer>();
        var controller = new OrdersApiController(
            Mock.Of<IPaymentService>(),
            Mock.Of<IInvoiceService>(),
            Mock.Of<IInvoiceEditService>(),
            Mock.Of<ICustomerService>(),
            Mock.Of<IFulfilmentSubmissionService>(),
            Mock.Of<IShipmentService>(),
            Mock.Of<IReportingService>(),
            Mock.Of<IStatementService>(),
            Mock.Of<IProductService>(),
            Mock.Of<IAddressLookupService>(),
            Mock.Of<IOrdersDtoMapper>(),
            Mock.Of<IOrdersRequestMapper>(),
            Mock.Of<IBackOfficeSecurityAccessor>(),
            orderDocumentRenderer: printRendererMock.Object,
            orderExportRenderer: exportRendererMock.Object);

        var tooManyPrintIds = Enumerable.Range(0, OrdersApiController.MaxBatchPrintInvoiceIds + 1)
            .Select(_ => Guid.NewGuid())
            .ToList();
        var printResult = await controller.BatchPrintOrders(new BatchPrintOrdersDto { InvoiceIds = tooManyPrintIds });
        printResult.ShouldBeOfType<BadRequestObjectResult>();
        printRendererMock.Verify(r => r.RenderBatchPrintAsync(It.IsAny<RenderOrderDocumentParameters>(), It.IsAny<CancellationToken>()), Times.Never);

        var tooManyExportIds = Enumerable.Range(0, OrdersApiController.MaxBatchExportInvoiceIds + 1)
            .Select(_ => Guid.NewGuid())
            .ToList();
        var exportResult = await controller.BatchExportOrders(new BatchExportOrdersDto { InvoiceIds = tooManyExportIds });
        exportResult.ShouldBeOfType<BadRequestObjectResult>();
        exportRendererMock.Verify(r => r.RenderExportAsync(It.IsAny<RenderOrderExportParameters>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task P2_5_OrderOpsService_DuplicateOrderToDraftAsync_ConvertsMultiCurrencyFallbackPrices_AndPreservesMixedPickupDelivery()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var warehouse = dataBuilder.CreateWarehouse("Main Hub");
        var deliveryOption = dataBuilder.CreateShippingOption("DHL Express", warehouse, fixedCost: 12m);
        var pickupOption = dataBuilder.CreateShippingOption("Store Pickup", warehouse, fixedCost: 0m);
        var customer = dataBuilder.CreateCustomer("multi-fx@example.com");

        // Live product priced in store currency (USD 50.00)
        var productRoot = dataBuilder.CreateProductRoot("Coffee Box");
        var product = dataBuilder.CreateProduct("Coffee Box Monthly", productRoot, price: 50.00m);

        var invoice = dataBuilder.CreateInvoice(customer.Email, total: 12m, customer: customer);
        invoice.StoreCurrencyCode = "USD";
        invoice.CurrencyCode = "GBP";
        invoice.CurrencySymbol = "£";
        invoice.PricingExchangeRate = 1.25m; // 1 GBP = 1.25 USD -> USD / 1.25 = GBP
        invoice.BillingAddress.AddressOne = "10 Billing Street";
        invoice.ShippingAddress.AddressOne = "20 Delivery Avenue";

        // Order 1: Parcel delivery with $0 trial subscription line carrying store-currency recurring amount USD 100.00
        var deliveryOrder = dataBuilder.CreateOrder(invoice, warehouse, deliveryOption, OrderStatus.Completed);
        deliveryOrder.FulfillmentType = ShipmentType.Parcel;
        deliveryOrder.ShippingCost = 12.00m;
        deliveryOrder.ShippingServiceName = "DHL Express";

        var recurringTrialLine = dataBuilder.CreateLineItem(
            deliveryOrder,
            name: "Starter Kit Trial",
            quantity: 1,
            amount: 0m,
            taxRate: 0m,
            extendedData: new Dictionary<string, object>
            {
                [CoreConstants.ExtendedDataKeys.IsSubscription] = true,
                [CoreConstants.ExtendedDataKeys.SubscriptionTrialDays] = 14,
                [CoreConstants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial] = true,
                [CoreConstants.ExtendedDataKeys.SubscriptionRecurringUnitAmount] = 100.00m
            });
        recurringTrialLine.Amount = 0m;

        // Order 2: Local pickup with $0 trial subscription line falling back to live product price USD 50.00
        var pickupOrder = dataBuilder.CreateOrder(invoice, warehouse, pickupOption, OrderStatus.Completed);
        pickupOrder.FulfillmentType = ShipmentType.LocalPickup;
        pickupOrder.ShippingCost = 5.00m; // Should be excluded since this order is local pickup

        var liveFallbackLine = dataBuilder.CreateLineItem(
            pickupOrder,
            product: product,
            name: "Coffee Box Trial",
            quantity: 1,
            amount: 0m,
            taxRate: 0m);
        liveFallbackLine.Amount = 0m;
        liveFallbackLine.ExtendedData[CoreConstants.ExtendedDataKeys.IsSubscription] = true;
        liveFallbackLine.ExtendedData[CoreConstants.ExtendedDataKeys.SubscriptionTrialDays] = 7;
        liveFallbackLine.ExtendedData[CoreConstants.ExtendedDataKeys.SubscriptionIsZeroUpfrontTrial] = true;

        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var orderOpsService = _fixture.GetService<IOrderOpsService>();
        var duplicateResult = await orderOpsService.DuplicateOrderToDraftAsync(new DuplicateOrderToDraftParameters
        {
            InvoiceId = invoice.Id,
            AuthorName = "tester"
        });

        duplicateResult.Success.ShouldBeTrue(string.Join("; ", duplicateResult.Messages.Select(m => m.Message)));
        var draft = duplicateResult.ResultObject.ShouldNotBeNull();
        draft.CurrencyCode.ShouldBe("GBP");

        // Store-currency USD fallback prices must be converted to GBP (100/1.25 = 80.00, 50/1.25 = 40.00)
        draft.LineItems.Single(li => li.Name == "Starter Kit Trial").UnitPrice.ShouldBe(80.00m);
        draft.LineItems.Single(li => li.Name == "Coffee Box Monthly").UnitPrice.ShouldBe(40.00m);

        // Mixed pickup + delivery MUST keep the buyer's delivery shipping address & non-pickup shipping cost only
        draft.ShippingSameAsBilling.ShouldBeFalse();
        draft.ShippingAddress.AddressOne.ShouldBe("20 Delivery Avenue");
        draft.ShippingAmount.ShouldBe(12.00m);
        draft.ShippingName.ShouldBe("DHL Express");
    }

    // =====================================================
    // P3-1, P3-3, P3-4, P3-6, P3-8: Hardening
    // =====================================================

    [Fact]
    public async Task P3_1_StoreContextMiddleware_StorePinnedApiKey_ReturnsUniform403ForUnknownInactiveAndOtherStores()
    {
        var multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        await multiStoreService.EnsureDefaultStoreExistsAsync();
        var defaultStore = (await multiStoreService.GetDefaultStoreAsync())!;
        var storeB = await CreateSecondaryStoreAsync(multiStoreService, "store-b-mw", Guid.NewGuid());
        var inactiveStore = await CreateSecondaryStoreAsync(multiStoreService, "store-c-inactive", Guid.NewGuid());
        (await multiStoreService.ArchiveStoreAsync(inactiveStore.Id)).Success.ShouldBeTrue();

        var permissionEvaluator = CreatePermissionEvaluator();
        var pinnedPrincipal = CreateApiKeyPrincipal(Guid.NewGuid(), storeId: storeB.Id);

        async Task<(int StatusCode, bool NextCalled)> InvokeWithStoreHeaderAsync(string storeHeaderValue)
        {
            var nextCalled = false;
            var middleware = new MerchelloStoreContextMiddleware(
                _ =>
                {
                    nextCalled = true;
                    return Task.CompletedTask;
                },
                NullLogger<MerchelloStoreContextMiddleware>.Instance);

            var context = new DefaultHttpContext
            {
                User = pinnedPrincipal
            };
            context.Request.Path = "/umbraco/api/v1/merchello/orders";
            context.Request.Headers[CoreConstants.MultiStore.StoreHeaderName] = storeHeaderValue;

            var storeContext = new StoreContext();
            await middleware.InvokeAsync(context, storeContext, multiStoreService, permissionEvaluator);
            return (context.Response.StatusCode, nextCalled);
        }

        // Other existing store -> 403
        var otherStore = await InvokeWithStoreHeaderAsync(defaultStore.StoreKey);
        otherStore.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        otherStore.NextCalled.ShouldBeFalse();

        // Nonexistent store -> uniform 403 (NOT 404 store-existence oracle)
        var unknownStore = await InvokeWithStoreHeaderAsync("does-not-exist-999");
        unknownStore.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        unknownStore.NextCalled.ShouldBeFalse();

        // Inactive/archived store -> uniform 403 (NOT 404)
        var archivedStore = await InvokeWithStoreHeaderAsync(inactiveStore.StoreKey);
        archivedStore.StatusCode.ShouldBe(StatusCodes.Status403Forbidden);
        archivedStore.NextCalled.ShouldBeFalse();

        // Own pinned store -> succeeds (200) and invokes next
        var ownStore = await InvokeWithStoreHeaderAsync(storeB.StoreKey);
        ownStore.StatusCode.ShouldBe(StatusCodes.Status200OK);
        ownStore.NextCalled.ShouldBeTrue();
    }

    [Fact]
    public async Task P3_3_CustomerService_MarketingConfirmationWarningLog_OmitsSignedTokenAndConfirmationUrl()
    {
        var capturingLogger = new CapturingLogger<CustomerService>();
        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                Checkout = new CheckoutSettings { RequireMarketingDoubleOptIn = true },
                Merchello = new MerchelloSettings
                {
                    Store = new StoreSettings { WebsiteUrl = "not-a-valid-url" }
                }
            });

        var customerService = new CustomerService(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            new CustomerFactory(),
            Mock.Of<IMerchelloNotificationPublisher>(),
            capturingLogger,
            dataProtectionProvider: new EphemeralDataProtectionProvider(),
            storeSettingsService: storeSettingsMock.Object);

        var customer = await customerService.GetOrCreateByEmailAsync(new GetOrCreateCustomerParameters
        {
            Email = "double-optin-log@example.com",
            AcceptsMarketing = true,
            HonorDoubleOptIn = true
        });

        var warningLogs = capturingLogger.Messages
            .Where(m => m.Level == LogLevel.Warning)
            .Select(m => m.Message)
            .ToList();

        warningLogs.ShouldContain(m => m.Contains(customer.Id.ToString(), StringComparison.OrdinalIgnoreCase) &&
                                       m.Contains("not-a-valid-url", StringComparison.Ordinal));
        foreach (var msg in warningLogs)
        {
            msg.ShouldNotContain("token=");
            msg.ShouldNotContain("/marketing/confirm");
        }
    }

    [Fact]
    public async Task P3_4_StorefrontControllers_MismatchedStorePrefix_ReturnsNotFound()
    {
        ControllerContext BuildMismatchedContext(string stashedPrefix, string? singlePrefix = null, string? seg1 = null, string? seg2 = null)
        {
            var httpContext = new DefaultHttpContext();
            httpContext.Items[StoreRoutingHelper.StashedPathPrefixItemKey] = stashedPrefix;
            var routeData = new RouteData();
            if (singlePrefix != null) routeData.Values["storePrefix"] = singlePrefix;
            if (seg1 != null) routeData.Values["storePrefix1"] = seg1;
            if (seg2 != null) routeData.Values["storePrefix2"] = seg2;
            return new ControllerContext { HttpContext = httpContext, RouteData = routeData };
        }

        // 1. CustomerAccountActivationController (single-segment & multi-segment mismatch)
        var activationController = new CustomerAccountActivationController(
            Mock.Of<ICustomerAccountActivationService>(),
            Mock.Of<IAntiforgery>())
        {
            ControllerContext = BuildMismatchedContext("/uk", singlePrefix: "fr")
        };
        (await activationController.Index("tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await activationController.Complete(new CompleteAccountActivationDto { Token = "tok", NewPassword = "Password123!" }, CancellationToken.None))
            .ShouldBeOfType<NotFoundResult>();

        activationController.ControllerContext = BuildMismatchedContext("/eu/de", seg1: "eu", seg2: "fr");
        (await activationController.Index("tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();

        // 2. CustomerMarketingConsentController
        var marketingController = new CustomerMarketingConsentController(
            Mock.Of<ICustomerService>(),
            Options.Create(new CheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<CustomerMarketingConsentController>.Instance)
        {
            ControllerContext = BuildMismatchedContext("/uk", singlePrefix: "fr")
        };
        (await marketingController.Index("tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await marketingController.Confirm("tok", "tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();

        // 3. CheckoutRecoveryUnsubscribeController
        var unsubscribeController = new CheckoutRecoveryUnsubscribeController(
            Mock.Of<IAbandonedCheckoutService>(),
            Options.Create(new CheckoutSettings()),
            Options.Create(new MerchelloSettings()),
            NullLogger<CheckoutRecoveryUnsubscribeController>.Instance)
        {
            ControllerContext = BuildMismatchedContext("/uk", seg1: "eu", seg2: "fr")
        };
        (await unsubscribeController.Index("tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
        (await unsubscribeController.Confirm("tok", "tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();

        // 4. DraftOrderCheckoutController
        var draftController = new DraftOrderCheckoutController(
            Mock.Of<IDraftOrderService>(),
            Mock.Of<ICheckoutService>(),
            Mock.Of<ICheckoutSessionService>(),
            new Merchello.Core.Accounting.Factories.LineItemFactory(_fixture.GetService<ICurrencyService>()),
            _fixture.GetService<ICurrencyService>(),
            Options.Create(new MerchelloSettings { EnableCheckout = true }))
        {
            ControllerContext = BuildMismatchedContext("/uk", seg1: "eu", seg2: "fr")
        };
        (await draftController.HostedDraftLanding("tok", CancellationToken.None)).ShouldBeOfType<NotFoundResult>();
    }

    [Fact]
    public void P3_6_RateLimitBucket_WeightedSlidingWindow_BlocksBoundaryBurst()
    {
        var window = TimeSpan.FromMinutes(1);
        const int maxAttempts = 10;
        var t0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        var bucket = new RateLimitBucket(t0, window, maxAttempts);

        // Fill remaining 9 attempts near the end of window 1 (t0 + 55s)
        var tNearEnd = t0.AddSeconds(55);
        for (var i = 0; i < 9; i++)
        {
            bucket.TryIncrementAndGet(tNearEnd, window, maxAttempts, out var count, out _).ShouldBeTrue();
            count.ShouldBeLessThanOrEqualTo(maxAttempts);
        }

        // 1 second into window 2 (t0 + 61s): weighted previous = 10 * (59/60) = 9.833 -> +1 = 10.833 > 10 => BLOCKED!
        var tJustAfterBoundary = t0.AddSeconds(61);
        bucket.TryIncrementAndGet(tJustAfterBoundary, window, maxAttempts, out var burstCount, out _).ShouldBeTrue();
        burstCount.ShouldBeGreaterThan(maxAttempts);

        // After half the window has elapsed (t0 + 91s): weighted previous = 10 * (29/60) = 4.833 -> +1 = 5.833 <= 10 => ALLOWED!
        var tMidWindow2 = t0.AddSeconds(91);
        bucket.TryIncrementAndGet(tMidWindow2, window, maxAttempts, out var recoveredCount, out _).ShouldBeTrue();
        recoveredCount.ShouldBeLessThanOrEqualTo(maxAttempts);
    }

    [Fact]
    public async Task P3_8_DefaultOrderExportRenderer_EscapesFormulaPayloadsAndSanitizesPreviewFilename()
    {
        var dataBuilder = _fixture.CreateDataBuilder();
        var invoice = dataBuilder.CreateInvoice("csv-formula@example.com", total: 50m);
        invoice.BillingAddress.Name = "  =CMD|' /C calc'!A0";
        await dataBuilder.SaveChangesAsync();
        _fixture.DbContext.ChangeTracker.Clear();

        var paymentServiceMock = new Mock<IPaymentService>();
        paymentServiceMock
            .Setup(p => p.CalculatePaymentStatus(It.IsAny<CalculatePaymentStatusParameters>()))
            .Returns(new PaymentStatusDetails { Status = InvoicePaymentStatus.Paid });

        var razorRendererMock = new Mock<IDocumentRazorViewRenderer>();
        razorRendererMock
            .Setup(r => r.RenderAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("ok");

        var renderer = new DefaultOrderExportRenderer(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Mock.Of<IDocumentTemplateService>(),
            paymentServiceMock.Object,
            razorRendererMock.Object);

        // 1. Leading-whitespace formula payload must be neutralized via CsvSanitizer.EscapeCsvField
        var export = await renderer.RenderExportAsync(new RenderOrderExportParameters
        {
            InvoiceIds = [invoice.Id],
            FormatOverride = DocumentOutputFormat.Csv
        });
        export.ShouldNotBeNull();
        var csv = Encoding.UTF8.GetString(export!.Content);
        csv.ShouldContain("'=CMD|' /C calc'!A0");

        // 2. Preview filename alias must be sanitized via CsvSanitizer.SanitizeFileName
        var preview = await renderer.RenderSamplePreviewAsync(new DocumentTemplate
        {
            Alias = "../../evil\r\nheader:name",
            ViewPath = "~/Views/Merchello/Export/Custom.cshtml",
            OutputFormat = DocumentOutputFormat.Csv
        });
        preview.ShouldNotBeNull();
        preview!.FileName.ShouldNotContain("..");
        preview.FileName.ShouldNotContain("/");
        preview.FileName.ShouldNotContain("\r");
        preview.FileName.ShouldNotContain("\n");
        preview.FileName.ShouldNotContain(":");
        preview.FileName.ShouldStartWith("Preview-");
        preview.FileName.ShouldEndWith(".csv");
    }

    // =====================================================
    // Item 8: Address Lookup Provider Multi-Store Override, Activation Guards & ISO-2 Validation
    // =====================================================

    [Fact]
    public async Task Item8_AddressLookupProvidersApiController_PopulatesFlags_RejectsBlankOverrideSecret_AndGuardsActivation()
    {
        var storeBId = Guid.NewGuid();
        var storeBContext = new StoreContext();
        storeBContext.SetStore(storeBId, "store-b", isDefaultStore: false, isMultiStoreActive: true, isAllStoresScope: false);

        using var httpClient = new HttpClient();
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var googleProvider = new GooglePlacesAddressLookupProvider(
            httpFactoryMock.Object,
            NullLogger<GooglePlacesAddressLookupProvider>.Instance);

        var globalSetting = new AddressLookupProviderSetting
        {
            ProviderKey = "google-places",
            StoreId = null,
            IsEnabled = true,
            SettingsJson = """{"apiKey":"AIzaSyGlobalSecretKey"}"""
        };

        var managerMock = new Mock<IAddressLookupProviderManager>();
        managerMock
            .Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredAddressLookupProvider(googleProvider, globalSetting)]);
        managerMock
            .Setup(m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        managerMock
            .Setup(m => m.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var controller = new AddressLookupProvidersApiController(managerMock.Object, storeContext: storeBContext);

        // 1. DTO flags when Store B inherits global config
        var inheritedDtos = await controller.GetProviders();
        var inherited = inheritedDtos.Single();
        inherited.IsStoreOverride.ShouldBeFalse();
        inherited.InheritsGlobal.ShouldBeTrue();
        inherited.IsConfigured.ShouldBeTrue();

        // 2. Saving a Store B override with blank required sensitive apiKey MUST return 400 BadRequest
        var blankOverrideRes = await controller.SaveProviderSettings(
            "google-places",
            new SaveAddressLookupProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiKey"] = "",
                    ["language"] = "en"
                }
            });
        blankOverrideRes.ShouldBeOfType<BadRequestObjectResult>();
        managerMock.Verify(
            m => m.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // 3. Activating when crossing from global without store-specific credentials MUST return 400 BadRequest
        var crossingActivateRes = await controller.ActivateProvider("google-places");
        var crossingBadReq = crossingActivateRes.ShouldBeOfType<BadRequestObjectResult>();
        crossingBadReq.Value!.ToString()!.ShouldContain("Configure required credentials before activating this provider.");
        managerMock.Verify(m => m.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // 4. Activating an unconfigured provider in global context MUST return 400 BadRequest
        var unconfiguredManager = new Mock<IAddressLookupProviderManager>();
        unconfiguredManager
            .Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredAddressLookupProvider(googleProvider, setting: null)]);
        var globalController = new AddressLookupProvidersApiController(unconfiguredManager.Object);

        var unconfiguredDtos = await globalController.GetProviders();
        unconfiguredDtos.Single().IsConfigured.ShouldBeFalse();

        var unconfiguredActivate = await globalController.ActivateProvider("google-places");
        var unconfiguredBadReq = unconfiguredActivate.ShouldBeOfType<BadRequestObjectResult>();
        unconfiguredBadReq.Value!.ToString()!.ShouldContain("Configure required credentials before activating this provider.");

        // 5. Store B with its own configured override reports IsStoreOverride=true, InheritsGlobal=false, IsConfigured=true, and activates cleanly
        var storeOverrideSetting = new AddressLookupProviderSetting
        {
            ProviderKey = "google-places",
            StoreId = storeBId,
            IsEnabled = false,
            SettingsJson = """{"apiKey":"AIzaSyStoreBKey"}"""
        };
        managerMock
            .Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredAddressLookupProvider(googleProvider, storeOverrideSetting)]);

        var overrideDto = (await controller.GetProviders()).Single();
        overrideDto.IsStoreOverride.ShouldBeTrue();
        overrideDto.InheritsGlobal.ShouldBeFalse();
        overrideDto.IsConfigured.ShouldBeTrue();

        (await controller.ActivateProvider("google-places")).ShouldBeOfType<OkObjectResult>();
        managerMock.Verify(m => m.SetActiveProviderAsync("google-places", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Item8_GooglePlacesAddressLookupProvider_ValidatesIso2AllowedCountries_RejectsUkWithGbHint()
    {
        GooglePlacesAddressLookupProvider.TryValidateAllowedCountries("UK", out _, out var ukError).ShouldBeFalse();
        ukError.ShouldNotBeNull();
        ukError!.ShouldContain("UK");
        ukError.ShouldContain("GB");

        GooglePlacesAddressLookupProvider.TryValidateAllowedCountries("EL", out _, out var elError).ShouldBeFalse();
        elError.ShouldNotBeNull();
        elError!.ShouldContain("GR");

        GooglePlacesAddressLookupProvider.TryValidateAllowedCountries("USA, 12", out _, out var invalidError).ShouldBeFalse();
        invalidError.ShouldNotBeNull();

        GooglePlacesAddressLookupProvider.TryValidateAllowedCountries("gb, us; ca, GB", out var normalized, out var validError).ShouldBeTrue();
        validError.ShouldBeNull();
        normalized.ShouldBe("GB, US, CA");

        // Controller rejects invalid allowedCountries on SaveProviderSettings
        using var httpClient = new HttpClient();
        var httpFactoryMock = new Mock<IHttpClientFactory>();
        httpFactoryMock.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(httpClient);

        var googleProvider = new GooglePlacesAddressLookupProvider(
            httpFactoryMock.Object,
            NullLogger<GooglePlacesAddressLookupProvider>.Instance);
        var managerMock = new Mock<IAddressLookupProviderManager>();
        managerMock
            .Setup(m => m.GetProvidersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([new RegisteredAddressLookupProvider(googleProvider, setting: null)]);

        var controller = new AddressLookupProvidersApiController(managerMock.Object);
        var badCountryRes = await controller.SaveProviderSettings(
            "google-places",
            new SaveAddressLookupProviderSettingsDto
            {
                Configuration = new Dictionary<string, string>
                {
                    ["apiKey"] = "AIzaSyValidKey",
                    ["allowedCountries"] = "UK"
                }
            });
        var badReq = badCountryRes.ShouldBeOfType<BadRequestObjectResult>();
        badReq.Value!.ToString()!.ShouldContain("GB");
    }

    // =====================================================
    // Helpers
    // =====================================================

    private static StoreConfigurationDto BuildMcpConfig(
        bool enabled = false,
        bool allowWriteProposals = false,
        string? publicBaseUrl = null,
        int dailyToolCallQuota = 2000,
        int defaultRateLimitPerMinute = 60,
        List<string>? allowedScopes = null) => new()
    {
        StoreKey = "default",
        Mcp = new StoreConfigurationMcpDto
        {
            Enabled = enabled,
            AllowWriteProposals = allowWriteProposals,
            PublicBaseUrl = publicBaseUrl,
            DailyToolCallQuota = dailyToolCallQuota,
            DefaultRateLimitPerMinute = defaultRateLimitPerMinute,
            AllowedScopes = allowedScopes ?? ["catalog:read"]
        }
    };

    private static MerchelloPermissionEvaluator CreatePermissionEvaluator(
        MerchelloAuthorizationEnforcementMode mode = MerchelloAuthorizationEnforcementMode.Enforce) =>
        new(Mock.Of<IOptionsMonitor<MerchelloAuthorizationOptions>>(o => o.CurrentValue == new MerchelloAuthorizationOptions
        {
            EnforcementMode = mode
        }));

    private static IUser CreateBackOfficeUser(
        string username,
        bool isAdmin,
        Guid[]? groupKeys = null,
        string[]? permissions = null)
    {
        var keys = groupKeys is { Length: > 0 } ? groupKeys : [Guid.NewGuid()];
        var groups = keys.Select((k, idx) =>
        {
            var groupMock = new Mock<IReadOnlyUserGroup>();
            groupMock.SetupGet(g => g.Key).Returns(k);
            groupMock.SetupGet(g => g.Alias).Returns(isAdmin && idx == 0 ? Umbraco.Cms.Core.Constants.Security.AdminGroupAlias : $"group-{idx}");
            groupMock.SetupGet(g => g.AllowedSections).Returns([CoreConstants.Sections.Merchello]);
            groupMock.SetupGet(g => g.Permissions).Returns(new HashSet<string>(permissions ?? [], StringComparer.OrdinalIgnoreCase));
            return groupMock.Object;
        }).ToArray();

        var userMock = new Mock<IUser>();
        userMock.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        userMock.SetupGet(u => u.Username).Returns(username);
        userMock.SetupGet(u => u.Name).Returns(username);
        userMock.SetupGet(u => u.Email).Returns($"{username}@example.com");
        userMock.SetupGet(u => u.IsApproved).Returns(true);
        userMock.SetupGet(u => u.IsLockedOut).Returns(false);
        userMock.SetupGet(u => u.AllowedSections).Returns([CoreConstants.Sections.Merchello]);
        userMock.SetupGet(u => u.Groups).Returns(groups);
        return userMock.Object;
    }

    private static IBackOfficeSecurityAccessor CreateSecurityAccessor(IUser? user)
    {
        var security = new Mock<IBackOfficeSecurity>();
        security.SetupGet(s => s.CurrentUser).Returns(user);
        var accessor = new Mock<IBackOfficeSecurityAccessor>();
        accessor.SetupGet(a => a.BackOfficeSecurity).Returns(security.Object);
        return accessor.Object;
    }

    private static ClaimsPrincipal CreateApiKeyPrincipal(Guid keyId, Guid? storeId)
    {
        List<Claim> claims =
        [
            new(CommerceApiKeyClaimTypes.KeyId, keyId.ToString("D")),
            new(CommerceApiKeyClaimTypes.KeyName, "Test M2M Key"),
            new(CommerceApiKeyClaimTypes.Permission, MerchelloPermissions.Settings.Write),
            new(CommerceApiKeyClaimTypes.Permission, MerchelloPermissions.Customers.Read),
            new(CommerceApiKeyClaimTypes.Permission, MerchelloPermissions.Customers.Write),
            new(CommerceApiKeyClaimTypes.Permission, MerchelloPermissions.Customers.Export),
            new(CommerceApiKeyClaimTypes.Permission, MerchelloPermissions.Customers.Erase)
        ];

        if (storeId.HasValue)
        {
            claims.Add(new Claim(CommerceApiKeyClaimTypes.StoreId, storeId.Value.ToString("D")));
        }

        return new ClaimsPrincipal(new ClaimsIdentity(claims, CommerceApiKeyAuthenticationDefaults.AuthenticationScheme));
    }

    private static SettingsApiController CreateSettingsController(
        IMerchelloStoreSettingsService storeSettingsService,
        IUser? currentUser,
        ClaimsPrincipal? principal = null)
    {
        var controller = new SettingsApiController(
            Options.Create(new MerchelloSettings()),
            new ConfigurationBuilder().Build(),
            Mock.Of<ILocalityCatalog>(),
            null!,
            storeSettingsService,
            NullLogger<SettingsApiController>.Instance,
            permissionEvaluator: CreatePermissionEvaluator(),
            backOfficeSecurityAccessor: CreateSecurityAccessor(currentUser));

        if (principal != null)
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            };
        }

        return controller;
    }

    private static CustomersApiController CreateCustomersController(
        ICustomerService customerService,
        ICustomerMergeService mergeService,
        ICustomerPrivacyService privacyService,
        IMerchelloMultiStoreService multiStoreService,
        IUser? currentUser,
        ClaimsPrincipal? principal = null)
    {
        var controller = new CustomersApiController(
            customerService,
            Mock.Of<ICustomerSegmentService>(),
            Mock.Of<IStatementService>(),
            Options.Create(new MerchelloSettings()),
            customerMergeService: mergeService,
            customerPrivacyService: privacyService,
            backOfficeSecurityAccessor: CreateSecurityAccessor(currentUser),
            multiStoreService: multiStoreService,
            permissionEvaluator: CreatePermissionEvaluator());

        if (principal != null)
        {
            controller.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = principal }
            };
        }

        return controller;
    }

    private static async Task<MerchelloStore> CreateSecondaryStoreAsync(
        IMerchelloMultiStoreService multiStoreService,
        string storeKey,
        Guid allowedUserGroupKey)
    {
        var created = await multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            DisplayName = $"Store {storeKey}",
            StoreKey = storeKey,
            StoreCurrencyCode = "USD",
            Hostname = $"{storeKey}.example.com"
        });
        created.Success.ShouldBeTrue(string.Join("; ", created.Messages.Select(m => m.Message)));
        var store = created.ResultObject!;
        var updated = await multiStoreService.UpdateStoreMetadataAsync(new UpdateStoreMetadataParameters
        {
            StoreId = store.Id,
            DisplayName = store.DisplayName,
            IsActive = true,
            IsDefault = false,
            SortOrder = store.SortOrder,
            AllowedUserGroupKeys = [allowedUserGroupKey]
        });
        updated.Success.ShouldBeTrue(string.Join("; ", updated.Messages.Select(m => m.Message)));
        return updated.ResultObject!;
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add((logLevel, formatter(state, exception)));
        }
    }
}
