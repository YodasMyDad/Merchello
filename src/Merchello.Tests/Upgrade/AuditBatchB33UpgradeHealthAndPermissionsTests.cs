using System.Security.Claims;
using Merchello.Composers;
using Merchello.Controllers;
using Merchello.Core;
using Merchello.Core.Authorization;
using Merchello.Core.Authorization.Services.Interfaces;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Data;
using Merchello.Core.Data.Handlers;
using Merchello.Core.Data.Interfaces;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.HealthChecks;
using Merchello.Core.HealthChecks.BuiltIn;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Settings.Services.Parameters;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Sqlite;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Tests.TestInfrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core;
using Umbraco.Cms.Core.Configuration.Models;
using Umbraco.Cms.Core.Models;
using Umbraco.Cms.Core.Models.Membership;
using Umbraco.Cms.Core.Notifications;
using Umbraco.Cms.Core.Security;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Core.Services.OperationStatus;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Upgrade;

[Collection("Integration Tests")]
public class AuditBatchB33UpgradeHealthAndPermissionsTests : IClassFixture<ServiceTestFixture>
{
    private readonly ServiceTestFixture _fixture;
    private readonly IMerchelloMultiStoreService _multiStoreService;
    private readonly IStoreContext _storeContext;

    public AuditBatchB33UpgradeHealthAndPermissionsTests(ServiceTestFixture fixture)
    {
        _fixture = fixture;
        _fixture.ResetDatabase();
        _fixture.ResetMocks();
        _multiStoreService = _fixture.GetService<IMerchelloMultiStoreService>();
        _storeContext = _fixture.GetService<IStoreContext>();
    }

    [Fact]
    public async Task S01_03_FixWorldPayWebhookSecretAsync_FailsClosedOnDecryptionOrJsonFailure_AndScopesByStore()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "b33-store-b",
            DisplayName = "B33 Store B"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;

        var globalWorldPay = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            StoreId = null,
            ProviderKey = "worldpay",
            DisplayName = "WorldPay Global",
            IsEnabled = true,
            SettingsJson = "dp::v1::CORRUPT_CIPHERTEXT"
        };
        _fixture.DbContext.ProviderConfigurations.Add(globalWorldPay);
        await _fixture.DbContext.SaveChangesAsync();

        var failingProtector = new Mock<IProviderSettingsProtector>();
        failingProtector.Setup(p => p.IsProtected(It.IsAny<string>()))
            .Returns((string s) => s.StartsWith("dp::v1::", StringComparison.Ordinal));
        failingProtector.Setup(p => p.Unprotect("dp::v1::CORRUPT_CIPHERTEXT"))
            .Throws(new System.Security.Cryptography.CryptographicException("Key ring rotated."));

        var paymentManagerMock = new Mock<IPaymentProviderManager>();
        paymentManagerMock.Setup(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PaymentProviderSetting s, CancellationToken _) => new CrudResult<PaymentProviderSetting> { ResultObject = s });

        var upgradeService = CreateUpgradeService(paymentManagerMock.Object, failingProtector.Object);

        // 1. Decryption failure in Default Store MUST fail closed without saving/wiping credentials
        using (_storeContext.BeginScope(defaultStore.Id, defaultStore.StoreKey, isDefaultStore: true, isMultiStoreActive: true))
        {
            var decryptFailResult = await upgradeService.FixWorldPayWebhookSecretAsync(new FixWorldPayWebhookSecretDto
            {
                WebhookSecret = "whsec_new_secret"
            });

            decryptFailResult.Success.ShouldBeFalse();
            decryptFailResult.Messages.ShouldContain(m => m.Message!.Contains("could not be decrypted", StringComparison.OrdinalIgnoreCase));
            paymentManagerMock.Verify(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        // 2. Store B without its own override MUST NOT fall back to Global WorldPay row or copy Global credentials
        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var noOverrideResult = await upgradeService.FixWorldPayWebhookSecretAsync(new FixWorldPayWebhookSecretDto
            {
                WebhookSecret = "whsec_store_b"
            });
            noOverrideResult.Success.ShouldBeFalse();
            noOverrideResult.Messages.ShouldContain(m => m.Message!.Contains("not found", StringComparison.OrdinalIgnoreCase));

            // Explicitly passing Global's ProviderSettingId from Store B scope MUST also fail
            var crossStoreExplicit = await upgradeService.FixWorldPayWebhookSecretAsync(new FixWorldPayWebhookSecretDto
            {
                WebhookSecret = "whsec_store_b",
                ProviderSettingId = globalWorldPay.Id
            });
            crossStoreExplicit.Success.ShouldBeFalse();
            paymentManagerMock.Verify(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        // 3. Add a Store B override row with valid JSON; Store B updates ONLY its own row and preserves existing credentials
        var storeBWorldPay = new PaymentProviderSetting
        {
            Id = Guid.NewGuid(),
            StoreId = storeB.Id,
            ProviderKey = "worldpay",
            DisplayName = "WorldPay Store B",
            IsEnabled = true,
            SettingsJson = """{"username":"store-b-user","entityId":"ent-b"}"""
        };
        _fixture.DbContext.ProviderConfigurations.Add(storeBWorldPay);
        await _fixture.DbContext.SaveChangesAsync();

        PaymentProviderSetting? savedSetting = null;
        paymentManagerMock.Setup(m => m.SaveProviderSettingAsync(It.IsAny<PaymentProviderSetting>(), It.IsAny<CancellationToken>()))
            .Callback<PaymentProviderSetting, CancellationToken>((s, _) => savedSetting = s)
            .ReturnsAsync((PaymentProviderSetting s, CancellationToken _) => new CrudResult<PaymentProviderSetting> { ResultObject = s });

        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            var okResult = await upgradeService.FixWorldPayWebhookSecretAsync(new FixWorldPayWebhookSecretDto
            {
                WebhookSecret = "whsec_store_b_valid"
            });
            okResult.Success.ShouldBeTrue();
            savedSetting.ShouldNotBeNull();
            savedSetting.Id.ShouldBe(storeBWorldPay.Id);
            savedSetting.StoreId.ShouldBe(storeB.Id);
            savedSetting.SettingsJson.ShouldNotBeNull();
            savedSetting.SettingsJson.ShouldContain("store-b-user");
            savedSetting.SettingsJson.ShouldContain("whsec_store_b_valid");
        }

        // 4. All Stores scope with multiple WorldPay rows and no ProviderSettingId MUST fail closed as ambiguous
        using (_storeContext.BeginAllStoresScope())
        {
            var ambiguousResult = await upgradeService.FixWorldPayWebhookSecretAsync(new FixWorldPayWebhookSecretDto
            {
                WebhookSecret = "whsec_ambiguous"
            });
            ambiguousResult.Success.ShouldBeFalse();
            ambiguousResult.Messages.ShouldContain(m => m.Message!.Contains("ProviderSettingId", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task S01_04_UpgradeApiController_RequiresAdministratorForMutations_AndBlocksRestrictedMultiStoreReads()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "b33-upgrade-ctrl-b",
            DisplayName = "B33 Upgrade Ctrl B"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;

        var upgradeServiceMock = new Mock<IUpgradeAssistantService>();
        upgradeServiceMock.Setup(s => s.GetStatusAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpgradeStatusDto());
        upgradeServiceMock.Setup(s => s.RunAuditAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpgradeAuditReportDto());
        upgradeServiceMock.Setup(s => s.GetUserGroupsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UpgradeUserGroupsResponseDto());
        upgradeServiceMock.Setup(s => s.CompleteUpgradeAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CrudResult<UpgradeStatusDto> { ResultObject = new UpgradeStatusDto() });

        var nonAdminUser = new Mock<IUser>();
        nonAdminUser.SetupGet(u => u.Key).Returns(Guid.NewGuid());
        var adminUser = new Mock<IUser>();
        adminUser.SetupGet(u => u.Key).Returns(Guid.NewGuid());

        var perms = new Mock<IMerchelloPermissionEvaluator>();
        perms.Setup(p => p.IsAdministrator(nonAdminUser.Object)).Returns(false);
        perms.Setup(p => p.IsAdministrator(adminUser.Object)).Returns(true);
        perms.Setup(p => p.FilterAccessibleStores(nonAdminUser.Object, It.IsAny<IEnumerable<MerchelloStore>>()))
            .Returns([storeB]);

        var nonAdminSec = new Mock<IBackOfficeSecurity>();
        nonAdminSec.SetupGet(s => s.CurrentUser).Returns(nonAdminUser.Object);
        var nonAdminAccessor = new Mock<IBackOfficeSecurityAccessor>();
        nonAdminAccessor.SetupGet(a => a.BackOfficeSecurity).Returns(nonAdminSec.Object);

        var nonAdminController = new UpgradeApiController(
            upgradeServiceMock.Object,
            perms.Object,
            nonAdminAccessor.Object,
            _multiStoreService);

        // Restricted non-admin user MUST be forbidden from both global reads & all global mutations
        (await nonAdminController.GetStatus(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.RunAudit(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.GetUserGroups(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.GrantUserGroupsAccess(new GrantUserGroupsAccessDto(), CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.ImportAppSettings(new ImportAppSettingsDto(), CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.EncryptLegacySecrets(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.HandleLegacyUnpaidInvoices(new HandleLegacyUnpaidInvoicesDto { Action = "exempt" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.FixWorldPayWebhookSecret(new FixWorldPayWebhookSecretDto { WebhookSecret = "sec" }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.ProbeSupplierSftpFingerprint(new ProbeSftpFingerprintDto(), CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.FixSupplierSftpHostFingerprint(new FixSupplierSftpHostKeyDto(), CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.CompleteUpgrade(CancellationToken.None)).ShouldBeOfType<ForbidResult>();
        (await nonAdminController.SetDismissed(new DismissUpgradeDto { Dismissed = true }, CancellationToken.None)).ShouldBeOfType<ForbidResult>();

        // Administrator MUST succeed
        var adminSec = new Mock<IBackOfficeSecurity>();
        adminSec.SetupGet(s => s.CurrentUser).Returns(adminUser.Object);
        var adminAccessor = new Mock<IBackOfficeSecurityAccessor>();
        adminAccessor.SetupGet(a => a.BackOfficeSecurity).Returns(adminSec.Object);

        var adminController = new UpgradeApiController(
            upgradeServiceMock.Object,
            perms.Object,
            adminAccessor.Object,
            _multiStoreService);

        (await adminController.RunAudit(CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
        (await adminController.CompleteUpgrade(CancellationToken.None)).ShouldBeOfType<OkObjectResult>();
    }

    [Fact]
    public async Task S01_04_AllFiveBuiltInHealthChecks_ScopeToActiveStoreCatalogWarehousesAndProviders()
    {
        var storeBResult = await _multiStoreService.CreateStoreAsync(new CreateStoreParameters
        {
            StoreKey = "b33-hc-store-b",
            DisplayName = "B33 HealthCheck Store B"
        });
        storeBResult.Success.ShouldBeTrue();
        var storeB = storeBResult.ResultObject!;
        var defaultStore = (await _multiStoreService.GetDefaultStoreAsync())!;

        var builder = _fixture.CreateDataBuilder();
        var taxGroup = builder.CreateTaxGroup("Standard", 20m);
        var whA = builder.CreateWarehouse("Warehouse A", "US");
        var whB = builder.CreateWarehouse("Warehouse B", "GB");

        // Store A exclusive broken product: missing images, missing warehouse, unpublished, missing image option media, digital
        var rootA = builder.CreateProductRoot("Store A Broken Product", taxGroup);
        rootA.RootImages = [];
        rootA.IsDigitalProduct = true;
        rootA.ProductOptions =
        [
            new ProductOption
            {
                Id = Guid.NewGuid(),
                Name = "Color",
                OptionUiAlias = "image",
                ProductOptionValues = [new ProductOptionValue { Id = Guid.NewGuid(), Name = "Red", MediaKey = null }]
            }
        ];
        var variantA = builder.CreateProduct("SKU-A-BROKEN", rootA, price: 20m);
        variantA.AvailableForPurchase = false;
        variantA.CanPurchase = false;
        variantA.Images = [];

        // Store A exclusive physical product with no warehouse
        var rootAPhysical = builder.CreateProductRoot("Store A Physical No WH", taxGroup);
        rootAPhysical.RootImages = ["img-a.jpg"];
        rootAPhysical.IsDigitalProduct = false;
        var variantAPhysical = builder.CreateProduct("SKU-A-PHYS", rootAPhysical, price: 15m);
        variantAPhysical.AvailableForPurchase = true;
        variantAPhysical.CanPurchase = true;

        // Store B physical product: HAS image, published, valid option media, linked ONLY to Warehouse A (so missing Store B's Warehouse B!)
        var rootB = builder.CreateProductRoot("Store B Healthy Except WH", taxGroup);
        rootB.RootImages = ["img-b.jpg"];
        rootB.IsDigitalProduct = false;
        builder.AddWarehouseToProductRoot(rootB, whA);
        var variantB = builder.CreateProduct("SKU-B-OK", rootB, price: 30m);
        variantB.AvailableForPurchase = true;
        variantB.CanPurchase = true;
        await builder.SaveChangesAsync();

        // Store A-only test-mode payment provider + Global test-mode Stripe overridden to Live mode on Store B
        _fixture.DbContext.ProviderConfigurations.AddRange(
            new PaymentProviderSetting
            {
                Id = Guid.NewGuid(),
                StoreId = defaultStore.Id,
                ProviderKey = "braintree",
                DisplayName = "Store A Braintree",
                IsEnabled = true,
                IsTestMode = true
            },
            new PaymentProviderSetting
            {
                Id = Guid.NewGuid(),
                StoreId = null,
                ProviderKey = "stripe",
                DisplayName = "Global Stripe",
                IsEnabled = true,
                IsTestMode = true
            },
            new PaymentProviderSetting
            {
                Id = Guid.NewGuid(),
                StoreId = storeB.Id,
                ProviderKey = "stripe",
                DisplayName = "Store B Stripe Live",
                IsEnabled = true,
                IsTestMode = false,
                // Without credentials of its own, the store would use the global test credentials.
                SettingsJson = """{"secretKey":"made-up-live-key"}"""
            });
        await _fixture.DbContext.SaveChangesAsync();

        (await _multiStoreService.SetStoreProductsAsync(storeB.Id, restrictCatalogToAssignedProducts: true, [rootB.Id])).Success.ShouldBeTrue();
        (await _multiStoreService.SetStoreWarehousesAsync(storeB.Id, restrictWarehousesToAssigned: true, [whB.Id])).Success.ShouldBeTrue();

        var efScopeProvider = _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>();
        var imagesCheck = new ProductsMissingImagesHealthCheck(efScopeProvider, _storeContext, _multiStoreService);
        var warehousesCheck = new ProductsMissingWarehousesHealthCheck(efScopeProvider, storeSettingsService: null, _storeContext, _multiStoreService);
        var unpublishedCheck = new UnpublishedProductsHealthCheck(efScopeProvider, _storeContext, _multiStoreService);
        var optionMediaCheck = new OptionValuesMissingMediaHealthCheck(efScopeProvider, _storeContext, _multiStoreService);

        var prodEnv = new Mock<IHostEnvironment>();
        prodEnv.SetupGet(e => e.EnvironmentName).Returns(Environments.Production);
        var storeConfigCheck = new StoreConfigurationHealthCheck(
            efScopeProvider,
            Options.Create(new MerchelloSettings { DownloadTokenSecret = string.Empty, InstallSeedData = false }),
            configuration: new ConfigurationBuilder().Build(),
            hostEnvironment: prodEnv.Object,
            storeContext: _storeContext,
            multiStoreService: _multiStoreService);

        using (_storeContext.BeginScope(storeB.Id, storeB.StoreKey, isDefaultStore: false, isMultiStoreActive: true))
        {
            // 1. ProductsMissingImages excludes Store A's imageless product
            (await imagesCheck.ExecuteAsync()).Status.ShouldBe(HealthCheckStatus.Success);
            (await imagesCheck.GetDetailPageAsync(1, 25)).Items.ShouldBeEmpty();

            // 2. ProductsMissingWarehouses excludes Store A's product, and detects Store B's product missing Store B's allowed warehouse
            var whExec = await warehousesCheck.ExecuteAsync();
            whExec.Status.ShouldBe(HealthCheckStatus.Error);
            whExec.AffectedCount.ShouldBe(1);
            var whDetails = await warehousesCheck.GetDetailPageAsync(1, 25);
            whDetails.Items.Select(i => Guid.Parse(i.Id)).ShouldBe([rootB.Id]);

            // 3. UnpublishedProducts excludes Store A's unpublished variant
            (await unpublishedCheck.ExecuteAsync()).Status.ShouldBe(HealthCheckStatus.Success);
            (await unpublishedCheck.GetDetailPageAsync(1, 25)).Items.ShouldBeEmpty();

            // 4. OptionValuesMissingMedia excludes Store A's missing option media
            (await optionMediaCheck.ExecuteAsync()).Status.ShouldBe(HealthCheckStatus.Success);
            (await optionMediaCheck.GetDetailPageAsync(1, 25)).Items.ShouldBeEmpty();

            // 5. StoreConfiguration excludes Store A's digital product (no missing DownloadTokenSecret warning)
            //    and excludes Store A's Braintree test provider + honors Store B's Live Stripe override!
            var cfgExec = await storeConfigCheck.ExecuteAsync();
            cfgExec.Status.ShouldBe(HealthCheckStatus.Success);
            (await storeConfigCheck.GetDetailPageAsync(1, 25)).Items.ShouldBeEmpty();
        }
    }

    [Fact]
    public async Task S01_06_SqliteMigrationProvider_PropagatesErrors_AndRunMerchMigration_DoesNotRecordFreshInstallOnInspectionFailure()
    {
        // 1. Brand-new empty SQLite database (no __EFMigrationsHistory table) returns empty cleanly
        var tempDbPath = Path.Combine(Path.GetTempPath(), $"merchello-b33-empty-{Guid.NewGuid():N}.db");
        try
        {
            var emptyConnMonitor = Mock.Of<IOptionsMonitor<ConnectionStrings>>(m =>
                m.CurrentValue == new ConnectionStrings
                {
                    ConnectionString = $"Data Source={tempDbPath};Cache=Shared",
                    ProviderName = "Microsoft.Data.Sqlite"
                });
            var sqliteProvider = new SqliteMigrationProvider(emptyConnMonitor, NullLogger<SqliteMigrationProvider>.Instance);
            var appliedOnEmpty = await sqliteProvider.GetAppliedMigrationsAsync();
            appliedOnEmpty.ShouldBeEmpty();
        }
        finally
        {
            if (System.IO.File.Exists(tempDbPath))
            {
                try { System.IO.File.Delete(tempDbPath); } catch { /* ignore temp cleanup */ }
            }
        }

        // 2. Empty connection string throws (never returns [] silently)
        var blankConnMonitor = Mock.Of<IOptionsMonitor<ConnectionStrings>>(m =>
            m.CurrentValue == new ConnectionStrings { ConnectionString = "", ProviderName = "Microsoft.Data.Sqlite" });
        var blankProvider = new SqliteMigrationProvider(blankConnMonitor, NullLogger<SqliteMigrationProvider>.Instance);
        await Should.ThrowAsync<InvalidOperationException>(() => blankProvider.GetAppliedMigrationsAsync());

        // 3. Existing corrupt SQLite database file throws (never returns [] silently and masks a DB failure as fresh install)
        var corruptDbPath = Path.Combine(Path.GetTempPath(), $"merchello-b33-corrupt-{Guid.NewGuid():N}.db");
        try
        {
            await System.IO.File.WriteAllTextAsync(corruptDbPath, "this-is-not-a-valid-sqlite-database-file");
            var corruptMonitor = Mock.Of<IOptionsMonitor<ConnectionStrings>>(m =>
                m.CurrentValue == new ConnectionStrings
                {
                    ConnectionString = $"Data Source={corruptDbPath};Mode=ReadOnly",
                    ProviderName = "Microsoft.Data.Sqlite"
                });
            var corruptProvider = new SqliteMigrationProvider(corruptMonitor, NullLogger<SqliteMigrationProvider>.Instance);
            await Should.ThrowAsync<Exception>(() => corruptProvider.GetAppliedMigrationsAsync());
        }
        finally
        {
            if (System.IO.File.Exists(corruptDbPath))
            {
                try { System.IO.File.Delete(corruptDbPath); } catch { /* ignore temp cleanup */ }
            }
        }

        // 4. RunMerchMigration catches the inspection error, does not migrate (that would remove the proof of a v1 site), and NEVER calls RecordFreshV2Install()
        var throwingProvider = new Mock<IMerchelloMigrationProvider>();
        throwingProvider.SetupGet(p => p.ProviderName).Returns("Microsoft.Data.Sqlite");
        throwingProvider.Setup(p => p.GetAppliedMigrationsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("SQLITE_BUSY transient lock"));
        throwingProvider.Setup(p => p.MigrateAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var upgradeStateStore = new Mock<IUpgradeStateStore>();
        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(r => r.Level).Returns(RuntimeLevel.Run);

        var handler = new RunMerchMigration(
            [throwingProvider.Object],
            Mock.Of<IOptionsMonitor<ConnectionStrings>>(m => m.CurrentValue == new ConnectionStrings { ProviderName = "Microsoft.Data.Sqlite" }),
            runtimeState.Object,
            NullLogger<RunMerchMigration>.Instance,
            upgradeStateStore.Object);

        await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);

        throwingProvider.Verify(p => p.MigrateAsync(It.IsAny<CancellationToken>()), Times.Never);
        upgradeStateStore.Verify(s => s.RecordV1UpgradeDetected(It.IsAny<IReadOnlyList<string>>()), Times.Never);
        upgradeStateStore.Verify(s => s.RecordFreshV2Install(), Times.Never);
    }

    [Fact]
    public async Task S01_12_EnsureMerchelloPermissionsHandler_PersistsMarkerAndRetriesOnlyFailedGroupsWhenAnyGroupUpdateFails()
    {
        var group1 = CreateMockUserGroup("staff-1", [Merchello.Core.Constants.Sections.Merchello], ["A"]);
        var group2 = CreateMockUserGroup("staff-2", [Merchello.Core.Constants.Sections.Merchello], ["A"]);
        group1.SetupGet(g => g.Key).Returns(Guid.NewGuid());
        var group2Key = Guid.NewGuid();
        group2.SetupGet(g => g.Key).Returns(group2Key);

        var failGroup2 = true;
        var userGroupService = new Mock<IUserGroupService>();
        userGroupService.Setup(s => s.GetAllAsync(0, 200))
            .ReturnsAsync(new PagedModel<IUserGroup>(2, [group1.Object, group2.Object]));
        userGroupService.Setup(s => s.GetAsync(group2Key)).ReturnsAsync(group2.Object);
        userGroupService.Setup(s => s.UpdateAsync(group1.Object, It.IsAny<Guid>()))
            .ReturnsAsync((IUserGroup g, Guid _) => Attempt<IUserGroup, UserGroupOperationStatus>.Succeed(UserGroupOperationStatus.Success, g));
        userGroupService.Setup(s => s.UpdateAsync(group2.Object, It.IsAny<Guid>()))
            .ReturnsAsync((IUserGroup g, Guid _) => failGroup2
                ? Attempt<IUserGroup, UserGroupOperationStatus>.Fail(UserGroupOperationStatus.DuplicateAlias, g)
                : Attempt<IUserGroup, UserGroupOperationStatus>.Succeed(UserGroupOperationStatus.Success, g));

        var storedValues = new Dictionary<string, string?>(StringComparer.Ordinal);
        var keyValueService = new Mock<IKeyValueService>();
        keyValueService.Setup(k => k.GetValue(It.IsAny<string>()))
            .Returns((string key) => storedValues.GetValueOrDefault(key));
        keyValueService.Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((k, v) => storedValues[k] = v);

        var runtimeState = new Mock<IRuntimeState>();
        runtimeState.SetupGet(r => r.Level).Returns(RuntimeLevel.Run);

        var handler = new EnsureMerchelloPermissionsHandler(
            userGroupService.Object,
            keyValueService.Object,
            runtimeState.Object,
            NullLogger<EnsureMerchelloPermissionsHandler>.Instance);

        // First run: group2 fails -> the one-time sweep is marked done, and ONLY group2 is remembered for retry
        await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
        storedValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.KeyValueKey).ShouldBe("true");
        storedValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.PendingKeyValueKey).ShouldBe(group2Key.ToString());

        // Simulate group2 still having zero Merchello permissions (because DB save failed) and succeeding on next startup
        group2.Object.Permissions.Clear();
        group2.Object.Permissions.Add("A");
        failGroup2 = false;

        // Second run: only the pending group2 key is retried (no full re-sweep), then the pending key is cleared
        await handler.HandleAsync(new UmbracoApplicationStartedNotification(false), CancellationToken.None);
        storedValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.KeyValueKey).ShouldBe("true");
        group2.Object.Permissions.Count(MerchelloPermissions.IsMerchelloPermission).ShouldBe(MerchelloPermissions.All.Count);
        storedValues.GetValueOrDefault(EnsureMerchelloPermissionsHandler.PendingKeyValueKey).ShouldBeNullOrEmpty();
        userGroupService.Verify(s => s.GetAllAsync(It.IsAny<int>(), It.IsAny<int>()), Times.Once);
        userGroupService.Verify(s => s.UpdateAsync(group1.Object, It.IsAny<Guid>()), Times.Once);
        userGroupService.Verify(s => s.UpdateAsync(group2.Object, It.IsAny<Guid>()), Times.Exactly(2));
    }

    private UpgradeAssistantService CreateUpgradeService(
        IPaymentProviderManager paymentProviderManager,
        IProviderSettingsProtector protector) =>
        new(
            _fixture.GetService<IEFCoreScopeProvider<MerchelloDbContext>>(),
            Mock.Of<IUpgradeStateStore>(),
            Mock.Of<IUpgradeEnvironmentInspector>(),
            _fixture.GetService<IMerchelloStoreSettingsService>(),
            paymentProviderManager,
            Mock.Of<IShippingProviderManager>(),
            Mock.Of<IFulfilmentProviderManager>(),
            Mock.Of<ISigningKeyStore>(),
            _fixture.GetService<ICacheService>(),
            _fixture.GetService<ExtensionManager>(),
            Mock.Of<IOptionsMonitor<MerchelloSettings>>(m => m.CurrentValue == new MerchelloSettings()),
            Mock.Of<IOptionsMonitor<CheckoutSettings>>(m => m.CurrentValue == new CheckoutSettings()),
            new ConfigurationBuilder().Build(),
            NullLogger<UpgradeAssistantService>.Instance,
            providerSettingsProtector: protector,
            storeContext: _storeContext);

    private static Mock<IUserGroup> CreateMockUserGroup(string alias, IEnumerable<string> sections, IEnumerable<string> permissions)
    {
        var group = new Mock<IUserGroup>();
        group.SetupGet(g => g.Alias).Returns(alias);
        group.SetupGet(g => g.AllowedSections).Returns(sections.ToList());
        var permSet = new HashSet<string>(permissions, StringComparer.OrdinalIgnoreCase);
        group.SetupGet(g => g.Permissions).Returns(permSet);
        return group;
    }
}
