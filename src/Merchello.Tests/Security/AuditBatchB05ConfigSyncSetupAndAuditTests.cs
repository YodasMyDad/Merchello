using System.Security.Claims;
using Merchello.Controllers;
using Merchello.Core.Accounting.Services.Interfaces;
using Merchello.Core.ApiKeys.Models;
using Merchello.Core.ApiKeys.Security;
using Merchello.Core.Auditing.Factories;
using Merchello.Core.Auditing.Models;
using Merchello.Core.Auditing.Services;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.ConfigSync.Dtos;
using Merchello.Core.ConfigSync.Services;
using Merchello.Core.ConfigSync.Services.Interfaces;
using Merchello.Core.Locality.Services.Interfaces;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Services.Interfaces;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shared.Services.Interfaces;
using Merchello.Core.Suppliers.Services.Interfaces;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Warehouses.Services.Interfaces;
using Merchello.Testing.Builders;
using Merchello.Testing.Host;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Security;
using Xunit;

namespace Merchello.Tests.Security;

public class AuditBatchB05ConfigSyncSetupAndAuditTests
{
    [Fact]
    public async Task S02_01_ConfigSyncApiController_ImportConfig_NonAdminAndApiKey_ForbiddenWhenChangingCustomScriptUrl_AdminAllowed()
    {
        var syncMock = new Mock<IStoreConfigSyncService>();
        syncMock
            .Setup(s => s.ImportAsync(It.IsAny<ConfigSyncImportRequestDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<ConfigSyncDiffResultDto> { ResultObject = new ConfigSyncDiffResultDto() });

        var storeSettingsMock = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsMock
            .Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreConfigurationDto
            {
                Checkout = new StoreConfigurationCheckoutDto { CustomScriptUrl = null }
            });

        var importRequest = new ConfigSyncImportRequestDto
        {
            DryRun = false,
            IncludeStoreSettings = true,
            Snapshot = new StoreConfigSnapshotDto
            {
                StoreKey = "default",
                StoreSettings = new StoreConfigSettingsSnapshotDto
                {
                    StoreKey = "default",
                    Checkout = new MerchelloStoreCheckoutSettings
                    {
                        CustomScriptUrl = "/js/custom.js"
                    }
                }
            }
        };

        // 1. Non-admin Settings.Write user -> Forbid
        var nonAdminUser = Mock.Of<IUser>();
        var nonAdminEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        nonAdminEvaluator.Setup(e => e.IsAdministrator(nonAdminUser)).Returns(false);
        var nonAdminSecurity = CreateBackOfficeSecurity(nonAdminUser);
        var nonAdminController = new ConfigSyncApiController(
            syncMock.Object,
            permissionEvaluator: nonAdminEvaluator.Object,
            backOfficeSecurityAccessor: nonAdminSecurity,
            storeSettingsService: storeSettingsMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await nonAdminController.ImportConfig(importRequest)).ShouldBeOfType<ForbidResult>();

        // 2. M2M API Key with Settings.Write -> Forbid (even if unrestricted)
        var apiKeyPrincipal = CommerceApiKeyPrincipalHelper.CreatePrincipal(new CommerceApiKey
        {
            Id = Guid.NewGuid(),
            Name = "CI Key",
            KeyPrefix = "mk_live_test",
            PermissionsJson = $"[\"{MerchelloPermissions.Settings.Write}\"]"
        });
        var apiKeyController = new ConfigSyncApiController(
            syncMock.Object,
            permissionEvaluator: nonAdminEvaluator.Object,
            backOfficeSecurityAccessor: CreateBackOfficeSecurity(null),
            storeSettingsService: storeSettingsMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = apiKeyPrincipal }
            }
        };

        (await apiKeyController.ImportConfig(importRequest)).ShouldBeOfType<ForbidResult>();

        // 3. Human Umbraco Administrator -> Allowed
        var adminUser = Mock.Of<IUser>();
        var adminEvaluator = new Mock<IMerchelloPermissionEvaluator>();
        adminEvaluator.Setup(e => e.IsAdministrator(adminUser)).Returns(true);
        var adminController = new ConfigSyncApiController(
            syncMock.Object,
            permissionEvaluator: adminEvaluator.Object,
            backOfficeSecurityAccessor: CreateBackOfficeSecurity(adminUser),
            storeSettingsService: storeSettingsMock.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await adminController.ImportConfig(importRequest)).ShouldBeOfType<OkObjectResult>();
        syncMock.Verify(s => s.ImportAsync(It.IsAny<ConfigSyncImportRequestDto>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task S02_01_StoreConfigSyncService_ImportAsync_RejectsExternalCheckoutUrls_AllowsRelativeAndStoreDomain()
    {
        using var host = new InMemoryMerchelloTestHost(storeCurrencyCode: "USD", defaultShippingCountry: "US");
        var storeContext = new StoreContext();
        var defaultStore = new StoreBuilder()
            .WithStoreKey("default")
            .WithDisplayName("Default Store")
            .WithCurrency("USD")
            .WithDefaultCountry("US")
            .AsDefault(true)
            .Build();
        defaultStore.StoreWebsiteUrl = "https://shop.example.com";

        await host.SeedAsync(db =>
        {
            db.MerchelloStores.Add(defaultStore);
            db.MerchelloStoreDomains.Add(new MerchelloStoreDomain
            {
                Id = GuidExtensions.NewSequentialGuid,
                StoreId = defaultStore.Id,
                Hostname = "cdn.shop.example.com"
            });
            return Task.CompletedTask;
        });

        var configSyncService = new StoreConfigSyncService(host.ScopeProvider, storeContext);

        using (storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true))
        {
            // External CustomScriptUrl must be rejected (blocks PCI skimming across API, uSync, and Deploy)
            var evilScriptResult = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                IncludeStoreSettings = true,
                Snapshot = new StoreConfigSnapshotDto
                {
                    StoreKey = "default",
                    StoreSettings = new StoreConfigSettingsSnapshotDto
                    {
                        StoreKey = "default",
                        StoreCurrencyCode = "USD",
                        DefaultShippingCountry = "US",
                        Checkout = new MerchelloStoreCheckoutSettings
                        {
                            CustomScriptUrl = "https://evil.example/skimmer.js"
                        }
                    }
                }
            });
            evilScriptResult.Success.ShouldBeFalse();
            evilScriptResult.Messages.ShouldContain(m => m.Message != null && m.Message.Contains("configured store domain", StringComparison.OrdinalIgnoreCase));

            // External ConfirmationRedirectUrl must also be rejected
            var evilRedirectResult = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                IncludeStoreSettings = true,
                Snapshot = new StoreConfigSnapshotDto
                {
                    StoreKey = "default",
                    StoreSettings = new StoreConfigSettingsSnapshotDto
                    {
                        StoreKey = "default",
                        StoreCurrencyCode = "USD",
                        DefaultShippingCountry = "US",
                        Checkout = new MerchelloStoreCheckoutSettings
                        {
                            ConfirmationRedirectUrl = "https://evil.example/phish"
                        }
                    }
                }
            });
            evilRedirectResult.Success.ShouldBeFalse();

            // Same-origin relative path & configured store domain HTTPS URL are allowed
            var allowedResult = await configSyncService.ImportAsync(new ConfigSyncImportRequestDto
            {
                DryRun = false,
                IncludeStoreSettings = true,
                Snapshot = new StoreConfigSnapshotDto
                {
                    StoreKey = "default",
                    StoreSettings = new StoreConfigSettingsSnapshotDto
                    {
                        StoreKey = "default",
                        StoreCurrencyCode = "USD",
                        DefaultShippingCountry = "US",
                        Checkout = new MerchelloStoreCheckoutSettings
                        {
                            CustomScriptUrl = "https://cdn.shop.example.com/analytics.js",
                            ConfirmationRedirectUrl = "/thank-you"
                        }
                    }
                }
            });
            allowedResult.Success.ShouldBeTrue(string.Join("; ", allowedResult.Messages.Select(m => m.Message)));
        }
    }

    [Fact]
    public async Task S02_03_StoreSetupService_And_SetupApiController_BlockAllStoresTaxMutationAndEnforceCapabilities()
    {
        var storeContext = new StoreContext();
        var taxProviderManagerMock = new Mock<ITaxProviderManager>();

        var setupService = new StoreSetupService(
            Mock.Of<IMerchelloStoreSettingsService>(),
            Mock.Of<ITaxService>(),
            taxProviderManagerMock.Object,
            Mock.Of<IProductTypeService>(),
            Mock.Of<IProductService>(),
            Mock.Of<IWarehouseService>(),
            Mock.Of<ISupplierService>(),
            Mock.Of<IPaymentProviderManager>(),
            Mock.Of<ILocalityCatalog>(),
            null!,
            Mock.Of<ISeedDataInstallationState>(),
            Options.Create(new MerchelloSettings()),
            NullLogger<StoreSetupService>.Instance,
            storeContext: storeContext);

        var setupDto = new CompleteStoreSetupDto
        {
            StoreName = "Test Store",
            StoreCurrencyCode = "USD",
            DefaultShippingCountry = "US",
            ConfigureTax = true,
            IsShippingTaxable = false
        };

        // 1. StoreSetupService.CompleteSetupAsync rejects AllStoresScope BEFORE mutating tax provider
        using (storeContext.BeginAllStoresScope())
        {
            var svcResult = await setupService.CompleteSetupAsync(setupDto);
            svcResult.Success.ShouldBeFalse();
            taxProviderManagerMock.Verify(
                t => t.SaveProviderSettingsAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<CancellationToken>()),
                Times.Never);
            taxProviderManagerMock.Verify(
                t => t.SetActiveProviderAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()),
                Times.Never);

            // Controller also returns 409 Conflict under AllStoresScope
            var setupServiceMock = new Mock<IStoreSetupService>();
            var conflictController = new SetupApiController(setupServiceMock.Object, storeContext: storeContext);
            (await conflictController.CompleteSetup(setupDto, CancellationToken.None)).ShouldBeOfType<ConflictObjectResult>();
            setupServiceMock.Verify(s => s.CompleteSetupAsync(It.IsAny<CompleteStoreSetupDto>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        // 2. Non-admin user with Settings.Write but WITHOUT Providers.Manage cannot ConfigureTax
        var limitedUser = Mock.Of<IUser>();
        var evaluatorMock = new Mock<IMerchelloPermissionEvaluator>();
        evaluatorMock.Setup(e => e.IsAdministrator(limitedUser)).Returns(false);
        evaluatorMock.Setup(e => e.HasPermission(limitedUser, MerchelloPermissions.Providers.Manage)).Returns(false);

        var setupSvcMock = new Mock<IStoreSetupService>();
        var limitedController = new SetupApiController(
            setupSvcMock.Object,
            permissionEvaluator: evaluatorMock.Object,
            backOfficeSecurityAccessor: CreateBackOfficeSecurity(limitedUser),
            storeContext: storeContext)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };

        (await limitedController.CompleteSetup(setupDto, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await limitedController.InstallStarterKit(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        setupSvcMock.Verify(s => s.CompleteSetupAsync(It.IsAny<CompleteStoreSetupDto>(), It.IsAny<CancellationToken>()), Times.Never);
        setupSvcMock.Verify(s => s.InstallStarterKitAsync(It.IsAny<CancellationToken>()), Times.Never);

        // 3. M2M API key cannot call InstallStarterKit
        var apiKeyPrincipal = CommerceApiKeyPrincipalHelper.CreatePrincipal(new CommerceApiKey
        {
            Id = Guid.NewGuid(),
            Name = "Setup Key",
            KeyPrefix = "mk_live_setup",
            PermissionsJson = $"[\"{MerchelloPermissions.Settings.Write}\"]"
        });
        var apiKeyController = new SetupApiController(
            setupSvcMock.Object,
            permissionEvaluator: evaluatorMock.Object,
            backOfficeSecurityAccessor: CreateBackOfficeSecurity(null),
            storeContext: storeContext)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = apiKeyPrincipal }
            }
        };

        (await apiKeyController.InstallStarterKit(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
    }

    [Fact]
    public async Task S02_08_ConfigSyncApiController_PreviewImport_ForwardsIncludeReturnReasonsFalse()
    {
        ConfigSyncImportRequestDto? captured = null;
        var syncMock = new Mock<IStoreConfigSyncService>();
        syncMock
            .Setup(s => s.ImportAsync(It.IsAny<ConfigSyncImportRequestDto>(), It.IsAny<CancellationToken>()))
            .Callback<ConfigSyncImportRequestDto, CancellationToken>((req, _) => captured = req)
            .ReturnsAsync(new CrudResult<ConfigSyncDiffResultDto> { ResultObject = new ConfigSyncDiffResultDto { DryRun = true } });

        var controller = new ConfigSyncApiController(syncMock.Object);
        var result = await controller.PreviewImport(new ConfigSyncImportRequestDto
        {
            Snapshot = new StoreConfigSnapshotDto { StoreKey = "default" },
            DryRun = false,
            IncludeReturnReasons = false
        });

        result.ShouldBeOfType<OkObjectResult>();
        captured.ShouldNotBeNull();
        captured.DryRun.ShouldBeTrue();
        captured.IncludeReturnReasons.ShouldBeFalse();
    }

    [Fact]
    public void S02_08_AuditTrailEntryFactory_And_AuditChangeDetector_RedactPascalCaseMalformedAndNestedSecrets()
    {
        var factory = new AuditTrailEntryFactory();

        // 1. PascalCase pre-serialized ChangesJson must bind and redact sensitive fields
        var pascalEntry = factory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Provider",
            EntityId = Guid.NewGuid(),
            Action = AuditAction.Updated,
            ChangesJson = """[{"FieldName":"ApiSecret","OldValue":"sk_live_old","NewValue":"sk_live_new"}]"""
        });
        pascalEntry.ChangesJson.ShouldNotBeNull();
        pascalEntry.ChangesJson.ShouldNotContain("sk_live_old");
        pascalEntry.ChangesJson.ShouldNotContain("sk_live_new");
        pascalEntry.ChangesJson.ShouldContain(AuditTrailEntryFactory.RedactedValue);

        // 2. Malformed pre-serialized ChangesJson must fail closed (never persist raw secret payload)
        var malformedEntry = factory.Create(new CreateAuditTrailEntryParameters
        {
            EntityType = "Provider",
            EntityId = Guid.NewGuid(),
            Action = AuditAction.Updated,
            ChangesJson = """[{"fieldName":"apiKey","newValue":"secret=hunter2"""
        });
        malformedEntry.ChangesJson.ShouldBe(AuditTrailEntryFactory.RedactedValue);
        malformedEntry.ChangesJson!.ShouldNotContain("hunter2");

        // 3. AuditChangeDetector must recursively redact nested sensitive fields inside non-sensitive complex objects
        var detector = new AuditChangeDetector();
        var before = new SampleSettingsEnvelope
        {
            Settings = new SampleNestedSettings
            {
                Host = "smtp.example.com",
                SmtpPassword = "old-smtp-password",
                ApiKey = "sk_old_123"
            }
        };
        var after = new SampleSettingsEnvelope
        {
            Settings = new SampleNestedSettings
            {
                Host = "smtp2.example.com",
                SmtpPassword = "new-smtp-password",
                ApiKey = "sk_new_456"
            }
        };

        var changes = detector.DetectChanges(before, after);
        var settingsChange = changes.ShouldHaveSingleItem();
        settingsChange.FieldName.ShouldBe(nameof(SampleSettingsEnvelope.Settings));
        settingsChange.OldValue.ShouldNotBeNull();
        settingsChange.NewValue.ShouldNotBeNull();
        settingsChange.OldValue.ShouldContain("smtp.example.com");
        settingsChange.NewValue.ShouldContain("smtp2.example.com");
        settingsChange.OldValue.ShouldNotContain("old-smtp-password");
        settingsChange.NewValue.ShouldNotContain("new-smtp-password");
        settingsChange.OldValue.ShouldNotContain("sk_old_123");
        settingsChange.NewValue.ShouldNotContain("sk_new_456");
        settingsChange.NewValue.ShouldContain(AuditTrailEntryFactory.RedactedValue);
    }

    private static IBackOfficeSecurityAccessor CreateBackOfficeSecurity(IUser? user)
    {
        var securityMock = new Mock<IBackOfficeSecurity>();
        securityMock.SetupGet(s => s.CurrentUser).Returns(user);
        var accessorMock = new Mock<IBackOfficeSecurityAccessor>();
        accessorMock.SetupGet(a => a.BackOfficeSecurity).Returns(securityMock.Object);
        return accessorMock.Object;
    }

    private sealed class SampleSettingsEnvelope
    {
        public SampleNestedSettings Settings { get; set; } = new();
    }

    private sealed class SampleNestedSettings
    {
        public string Host { get; set; } = string.Empty;
        public string SmtpPassword { get; set; } = string.Empty;
        public string ApiKey { get; set; } = string.Empty;
    }
}
