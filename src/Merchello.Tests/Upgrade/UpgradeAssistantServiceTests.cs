using Merchello.Core;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Customers.Models;
using Merchello.Core.Data;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.HealthChecks;
using Merchello.Core.HealthChecks.BuiltIn;
using Merchello.Core.Locality.Models;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Products.Models;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Protocols.Webhooks.Models;
using Merchello.Core.Settings.Dtos;
using Merchello.Core.Settings.Models;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Suppliers.Models;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Models;
using Merchello.Core.Upgrade.Services;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Webhooks.Models;
using Merchello.Core.Webhooks.Models.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Shouldly;
using Umbraco.Cms.Core.Scoping;
using Umbraco.Cms.Core.Services;
using Umbraco.Cms.Persistence.EFCore.Scoping;
using Xunit;

namespace Merchello.Tests.Upgrade;

public class UpgradeAssistantServiceTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly MerchelloDbContext _db;
    private readonly Dictionary<string, string?> _keyValueBag = new(StringComparer.Ordinal);
    private readonly UpgradeStateStore _stateStore;
    private readonly FakeDataProtector _protector = new();
    private Action? _beforeReadingAFlag;
    private bool _canReadFlags = true;
    private bool _canSaveFlags = true;

    public UpgradeAssistantServiceTests()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        var options = new DbContextOptionsBuilder<MerchelloDbContext>()
            .UseSqlite(_connection)
            .Options;

        _db = new MerchelloDbContext(options);
        _db.Database.EnsureCreated();

        var kvMock = new Mock<IKeyValueService>();
        kvMock.Setup(k => k.GetValue(It.IsAny<string>()))
            .Returns((string key) =>
            {
                _beforeReadingAFlag?.Invoke();
                return !_canReadFlags
                    ? throw new InvalidOperationException("The database cannot be read.")
                    : _keyValueBag.GetValueOrDefault(key);
            });
        kvMock.Setup(k => k.SetValue(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string key, string val) => _keyValueBag[key] = _canSaveFlags
                ? val
                : throw new InvalidOperationException("The database is read only."));

        _stateStore = new UpgradeStateStore(kvMock.Object, NullLogger<UpgradeStateStore>.Instance);
    }

    [Fact]
    public async Task GetStatusAsync_WhenTheFlagsCannotBeRead_SaysSoInsteadOfShowingNothing()
    {
        _canReadFlags = false;

        var status = await CreateService().GetStatusAsync();

        status.IsUpgradeStateUnreadable.ShouldBeTrue();
        status.LegacyUnpaidInvoiceExpirationPaused.ShouldBeTrue();
        status.ShouldShowUpgradeBanner.ShouldBeTrue();
        status.ShouldShowUpgradeWizard.ShouldBeFalse();
    }

    /// <summary>A locked row does not fail at once: the database command waits for 30 seconds.</summary>
    [Fact]
    public async Task GetStatusAsync_WhenTheFlagsAreLocked_SaysSoWithoutWaitingForTheDatabase()
    {
        var unlocked = new ManualResetEventSlim();
        _beforeReadingAFlag = unlocked.Wait;
        var service = CreateService(stateReadLimit: TimeSpan.FromMilliseconds(100));

        UpgradeStatusDto status;
        try
        {
            status = await Task.Run(() => service.GetStatusAsync()).WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            unlocked.Set();
        }

        status.IsUpgradeStateUnreadable.ShouldBeTrue();
        status.LegacyUnpaidInvoiceExpirationPaused.ShouldBeTrue();
        status.ShouldShowUpgradeBanner.ShouldBeTrue();
    }

    [Fact]
    public async Task RunAuditAsync_WhenTheFlagsCannotBeRead_TellsStaffWhyItIsPausedAndWhatToDo()
    {
        await SeedSimulatedV1DataAsync();
        _canReadFlags = false;

        var report = await CreateService().RunAuditAsync();

        report.Status.IsUpgradeStateUnreadable.ShouldBeTrue();
        report.Status.ShouldShowUpgradeBanner.ShouldBeTrue();
        var check = report.Checks.Single(x => x.Key == "legacy-unpaid-invoices");
        check.Status.ShouldBe("action_required");
        check.CanAutoFix.ShouldBeFalse();
        check.Description.ShouldContain("no invoice was cancelled");
        check.GuidanceSteps.Count.ShouldBe(3);
    }

    [Fact]
    public async Task GetStatusAsync_WhenAPauseComesFromAV1Upgrade_IsNotReportedAsUnreadable()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);

        var status = await CreateService().GetStatusAsync();

        status.LegacyUnpaidInvoiceExpirationPaused.ShouldBeTrue();
        status.IsUpgradeStateUnreadable.ShouldBeFalse();
    }

    [Theory]
    [InlineData("exempt", "are protected")]
    [InlineData("allow-expiration", "Your decision could not be saved")]
    public async Task HandleLegacyUnpaidInvoicesAsync_WhenTheDecisionIsNotSaved_SaysThatThePauseStays(string action, string expected)
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        await SeedSimulatedV1DataAsync();
        _canSaveFlags = false;

        var result = await CreateService().HandleLegacyUnpaidInvoicesAsync(new HandleLegacyUnpaidInvoicesDto { Action = action });

        result.Success.ShouldBeFalse();
        result.ResultObject.ShouldBeNull();
        var message = result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull();
        message.ShouldContain(expected);
        message.ShouldContain("expiration stays paused");
        _stateStore.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeTrue();
    }

    [Fact]
    public async Task CompleteUpgradeAsync_WhenItIsNotSaved_ReturnsAClearError()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        _canSaveFlags = false;

        var result = await CreateService().CompleteUpgradeAsync();

        result.Success.ShouldBeFalse();
        result.Messages.ShouldHaveSingleItem().Message.ShouldNotBeNull().ShouldContain("could not be marked as completed");
        _stateStore.GetState().UpgradeCompleted.ShouldBeFalse();
    }

    [Fact]
    public async Task RunAuditAsync_OnSimulatedV1Upgrade_DetectsAllExpectedBreakingChanges()
    {
        _stateStore.RecordV1UpgradeDetected(
        [
            "20260220140323_Initial",
            "20260310073228_AddAutoDiscountConfigToProductFeed",
        ]);

        await SeedSimulatedV1DataAsync();

        var sut = CreateService(
            merchelloSettings: new MerchelloSettings { DownloadTokenSecret = "short" },
            configValues: new Dictionary<string, string?>
            {
                ["Merchello:Store:Name"] = "Legacy V1 Shop",
                ["Merchello:StoreCurrencyCode"] = "GBP",
            },
            inspection: new UpgradeEnvironmentInspection
            {
                UmbracoVersion = "17.8.2",
                MerchelloVersion = "2.3.0",
                EnvironmentName = "Production",
                IsDevelopment = false,
                HasPersistentDataProtectionKeys = false,
                CanManageUserGroups = true,
                UserGroups =
                [
                    new UpgradeUserGroupDto
                    {
                        Key = Guid.NewGuid(),
                        Alias = "editor",
                        Name = "Editors",
                        HasContentAccess = true,
                        HasMerchelloAccess = false,
                        RecommendedForAccess = true,
                    },
                ],
                HasCustomCheckoutViews = true,
                CheckoutViewFindings =
                [
                    new UpgradeAffectedItemDto
                    {
                        Id = "deleted:_AddressForm.cshtml",
                        Name = "_AddressForm.cshtml",
                        FilePath = "Views/Checkout/_AddressForm.cshtml",
                        Detail = "Removed in v2",
                    },
                ],
            });

        var report = await sut.RunAuditAsync();

        report.Status.IsV1UpgradeDetected.ShouldBeTrue();
        report.Status.ShouldShowUpgradeWizard.ShouldBeTrue();
        report.Status.LegacyUnpaidInvoiceExpirationPaused.ShouldBeTrue();
        report.Status.BlockerCount.ShouldBeGreaterThanOrEqualTo(5);
        report.Status.WarningCount.ShouldBeGreaterThanOrEqualTo(3);

        report.PlaintextSecrets.TotalPlaintextCount.ShouldBe(5);
        report.LegacyUnpaidInvoices.Count.ShouldBe(1);
        report.ProviderFixes.WorldPayMissingWebhookSecret.ShouldBeTrue();
        report.ProviderFixes.TestModeMismatchedProviders.ShouldContain("Stripe");
        report.ProviderFixes.SftpSuppliersMissingFingerprint.Count.ShouldBe(1);
        report.SettingsMigration.LingeringAppSettingsKeys.ShouldContain("Merchello:Store:Name");
        report.Checks.Single(c => c.Key == "download-token-secret").Severity.ShouldBe("blocker");
        report.Checks.Single(c => c.Key == "custom-checkout-views").Severity.ShouldBe("blocker");
        report.Checks.Single(c => c.Key == "outbound-webhooks-ssrf").Severity.ShouldBe("warning");
    }

    [Fact]
    public async Task EncryptLegacySecretsAsync_ProtectsProvidersWebhooksSuppliersAndSigningKeys()
    {
        await SeedSimulatedV1DataAsync();
        var sut = CreateService();

        var encryptResult = await sut.EncryptLegacySecretsAsync();

        encryptResult.Success.ShouldBeTrue();
        encryptResult.ResultObject.ShouldNotBeNull();
        encryptResult.ResultObject.ProviderConfigsEncrypted.ShouldBe(2);
        encryptResult.ResultObject.WebhookSubscriptionsEncrypted.ShouldBe(1);
        encryptResult.ResultObject.SupplierProfilesEncrypted.ShouldBe(1);
        encryptResult.ResultObject.SigningKeysEncrypted.ShouldBe(1);
        encryptResult.ResultObject.TotalEncrypted.ShouldBe(5);

        var postAudit = await sut.RunAuditAsync();
        postAudit.PlaintextSecrets.TotalPlaintextCount.ShouldBe(0);
        postAudit.Checks.Single(c => c.Key == "plaintext-secrets").Status.ShouldBe("passed");
    }

    [Fact]
    public async Task HandleLegacyUnpaidInvoicesAsync_Exempt_ProtectsInvoicesAndResumesJob()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        await SeedSimulatedV1DataAsync();
        _stateStore.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeTrue();

        var sut = CreateService();
        var result = await sut.HandleLegacyUnpaidInvoicesAsync(new HandleLegacyUnpaidInvoicesDto { Action = "exempt" });

        result.Success.ShouldBeTrue();
        result.ResultObject.ShouldNotBeNull();
        result.ResultObject.ExemptedInvoiceCount.ShouldBe(1);
        result.ResultObject.ExpirationJobResumed.ShouldBeTrue();
        _stateStore.IsLegacyUnpaidInvoiceExpirationPaused().ShouldBeFalse();

        var invoice = await _db.Invoices.AsNoTracking().SingleAsync();
        invoice.ExtendedData.ContainsKey("NotificationsPublished").ShouldBeTrue();
        invoice.Notes.ShouldContain(n => n.Description != null && n.Description.Contains("v1 -> v2 upgrade", StringComparison.OrdinalIgnoreCase));

        var postAudit = await sut.RunAuditAsync();
        postAudit.LegacyUnpaidInvoices.Count.ShouldBe(0);
        postAudit.Checks.Single(c => c.Key == "legacy-unpaid-invoices").Status.ShouldBe("passed");
    }

    [Fact]
    public async Task FixSupplierSftpHostFingerprintAsync_ValidatesAndPinsFingerprint()
    {
        await SeedSimulatedV1DataAsync();
        var supplier = await _db.Suppliers.AsNoTracking().SingleAsync();
        var sut = CreateService();

        var invalidResult = await sut.FixSupplierSftpHostFingerprintAsync(new FixSupplierSftpHostKeyDto
        {
            SupplierId = supplier.Id,
            HostFingerprint = "not-a-valid-fingerprint",
        });
        invalidResult.Success.ShouldBeFalse();

        var validSha256 = "SHA256:" + Convert.ToBase64String(new byte[32]).TrimEnd('=');
        var validResult = await sut.FixSupplierSftpHostFingerprintAsync(new FixSupplierSftpHostKeyDto
        {
            SupplierId = supplier.Id,
            HostFingerprint = validSha256,
        });

        validResult.Success.ShouldBeTrue();

        var postAudit = await sut.RunAuditAsync();
        postAudit.ProviderFixes.SftpSuppliersMissingFingerprint.ShouldBeEmpty();
        postAudit.Checks.Single(c => c.Key == "supplier-sftp-fingerprint").Status.ShouldBe("passed");
    }

    [Fact]
    public void GenerateDownloadTokenSecret_ReturnsStrongSecretAndCommands()
    {
        var sut = CreateService();

        var generated = sut.GenerateDownloadTokenSecret();

        generated.Secret.Length.ShouldBeGreaterThanOrEqualTo(64);
        generated.EnvironmentVariableName.ShouldBe("Merchello__DownloadTokenSecret");
        generated.UserSecretsCommand.ShouldContain(generated.Secret);
    }

    [Fact]
    public async Task CompleteUpgradeAndDismiss_TransitionsDashboardFlagsCleanly()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        var sut = CreateService();

        var initial = await sut.GetStatusAsync();
        initial.ShouldShowUpgradeWizard.ShouldBeTrue();

        var dismissed = await sut.SetDismissedAsync(new DismissUpgradeDto { Dismissed = true });
        dismissed.Success.ShouldBeTrue();
        dismissed.ResultObject!.ShouldShowUpgradeWizard.ShouldBeFalse();
        dismissed.ResultObject.ShouldShowUpgradeBanner.ShouldBeTrue();

        var completed = await sut.CompleteUpgradeAsync();
        completed.Success.ShouldBeTrue();
        completed.ResultObject!.UpgradeCompleted.ShouldBeTrue();
        completed.ResultObject.ShouldShowUpgradeWizard.ShouldBeFalse();
        completed.ResultObject.ShouldShowUpgradeBanner.ShouldBeFalse();
        completed.ResultObject.LegacyUnpaidInvoiceExpirationPaused.ShouldBeFalse();
    }

    [Fact]
    public async Task V1UpgradeReadinessHealthCheck_ReflectsAuditIssues()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        await SeedSimulatedV1DataAsync();

        var sut = CreateService(new MerchelloSettings { DownloadTokenSecret = "" });
        var healthCheck = new V1UpgradeReadinessHealthCheck(sut);

        var result = await healthCheck.ExecuteAsync();
        var details = await healthCheck.GetDetailPageAsync(1, 20);

        result.Status.ShouldBe(HealthCheckStatus.Error);
        result.AffectedCount.ShouldBeGreaterThan(0);
        details.Items.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task RunAuditAndHealthCheck_OnFreshV2InstallWithSeedData_DoesNotShowUpgradePrompts()
    {
        _stateStore.RecordFreshV2Install();
        await SeedSimulatedV1DataAsync();

        var sut = CreateService(new MerchelloSettings { DownloadTokenSecret = "" });
        var report = await sut.RunAuditAsync();
        var healthCheck = new V1UpgradeReadinessHealthCheck(sut);

        report.Status.IsV1UpgradeDetected.ShouldBeFalse();
        report.Status.IsFreshV2Install.ShouldBeTrue();
        report.Status.SourceVersionLabel.ShouldBeNull();
        report.Status.ShouldShowUpgradeWizard.ShouldBeFalse();
        report.Status.ShouldShowUpgradeBanner.ShouldBeFalse();

        var healthResult = await healthCheck.ExecuteAsync();
        var healthDetails = await healthCheck.GetDetailPageAsync(1, 20);
        healthResult.Status.ShouldBe(HealthCheckStatus.Success);
        healthDetails.Items.ShouldBeEmpty();
    }

    [Fact]
    public async Task S01_04_GetStatusAsync_OnFreshInstallOrCompletedUpgrade_SkipsInspectorAndDbScans()
    {
        _stateStore.RecordFreshV2Install();
        await SeedSimulatedV1DataAsync();

        var scopeCount = 0;
        var inspectorCalls = 0;
        var sut = CreateService(
            onCreateScope: () => scopeCount++,
            onInspect: () => inspectorCalls++);

        var freshStatus = await sut.GetStatusAsync();
        freshStatus.IsFreshV2Install.ShouldBeTrue();
        freshStatus.ShouldShowUpgradeWizard.ShouldBeFalse();
        freshStatus.ShouldShowUpgradeBanner.ShouldBeFalse();
        scopeCount.ShouldBe(0);
        inspectorCalls.ShouldBe(0);

        // Completed v1 upgrade must also take the lightweight fast path.
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        _stateStore.MarkUpgradeCompleted();

        var completedStatus = await sut.GetStatusAsync();
        completedStatus.IsV1UpgradeDetected.ShouldBeTrue();
        completedStatus.UpgradeCompleted.ShouldBeTrue();
        completedStatus.ShouldShowUpgradeWizard.ShouldBeFalse();
        completedStatus.ShouldShowUpgradeBanner.ShouldBeFalse();
        scopeCount.ShouldBe(0);
        inspectorCalls.ShouldBe(0);
    }

    [Fact]
    public async Task S01_04_GetStatusAsync_OnActiveV1Upgrade_MatchesRunAuditStatusCounts()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);
        await SeedSimulatedV1DataAsync();

        var sut = CreateService(new MerchelloSettings { DownloadTokenSecret = "short" });

        var lightweightStatus = await sut.GetStatusAsync();
        var fullReport = await sut.RunAuditAsync();

        lightweightStatus.BlockerCount.ShouldBe(fullReport.Status.BlockerCount);
        lightweightStatus.WarningCount.ShouldBe(fullReport.Status.WarningCount);
        lightweightStatus.AutoFixableCount.ShouldBe(fullReport.Status.AutoFixableCount);
        lightweightStatus.PassedCount.ShouldBe(fullReport.Status.PassedCount);
        lightweightStatus.TotalChecks.ShouldBe(fullReport.Status.TotalChecks);
        lightweightStatus.ShouldShowUpgradeWizard.ShouldBe(fullReport.Status.ShouldShowUpgradeWizard);
        lightweightStatus.ShouldShowUpgradeBanner.ShouldBe(fullReport.Status.ShouldShowUpgradeBanner);
    }

    [Fact]
    public async Task S01_04_HandleLegacyUnpaidInvoicesAsync_Exempt_BatchesAcrossMultipleScopes()
    {
        _stateStore.RecordV1UpgradeDetected(["20260220140323_Initial"]);

        var customer = new Customer
        {
            Email = "batch@example.com",
            FirstName = "Batch",
            LastName = "Customer",
        };
        _db.Customers.Add(customer);

        const int eligibleCount = 525;
        var baseTime = DateTime.UtcNow.AddDays(-10);
        for (var i = 0; i < eligibleCount; i++)
        {
            _db.Invoices.Add(new Invoice
            {
                InvoiceNumber = $"INV-BATCH-{i:D4}",
                CustomerId = customer.Id,
                BasketId = Guid.NewGuid(),
                BillingAddress = new Address { Name = "Batch", Email = "batch@example.com", CountryCode = "GB" },
                ShippingAddress = new Address { Name = "Batch", Email = "batch@example.com", CountryCode = "GB" },
                CurrencyCode = "GBP",
                CurrencySymbol = "£",
                StoreCurrencyCode = "GBP",
                Total = 10m,
                TotalInStoreCurrency = 10m,
                DateCreated = baseTime.AddMinutes(i),
            });
        }

        // One already-exempt invoice that must not be double-counted.
        var alreadyExempt = new Invoice
        {
            InvoiceNumber = "INV-BATCH-EXEMPT",
            CustomerId = customer.Id,
            BasketId = Guid.NewGuid(),
            BillingAddress = new Address { Name = "Batch", Email = "batch@example.com", CountryCode = "GB" },
            ShippingAddress = new Address { Name = "Batch", Email = "batch@example.com", CountryCode = "GB" },
            CurrencyCode = "GBP",
            CurrencySymbol = "£",
            StoreCurrencyCode = "GBP",
            Total = 10m,
            TotalInStoreCurrency = 10m,
            DateCreated = baseTime.AddMinutes(-1),
        };
        alreadyExempt.ExtendedData["NotificationsPublished"] = true;
        _db.Invoices.Add(alreadyExempt);
        await _db.SaveChangesAsync();

        var scopeCount = 0;
        var sut = CreateService(onCreateScope: () => scopeCount++);

        var result = await sut.HandleLegacyUnpaidInvoicesAsync(new HandleLegacyUnpaidInvoicesDto { Action = "exempt" });

        result.Success.ShouldBeTrue();
        result.ResultObject!.ExemptedInvoiceCount.ShouldBe(eligibleCount);
        // 526 matching SQL candidates across batch size 500 requires 2 read scopes + 2 write scopes = 4 scopes.
        scopeCount.ShouldBeGreaterThanOrEqualTo(4);

        var allInvoices = await _db.Invoices.AsNoTracking().ToListAsync();
        allInvoices.All(i => i.ExtendedData.ContainsKey("NotificationsPublished")).ShouldBeTrue();
    }

    private async Task SeedSimulatedV1DataAsync()
    {
        var taxGroup = new TaxGroup { Name = "Standard", TaxPercentage = 20m };
        var productType = new ProductType { Name = "Digital", Alias = "digital" };
        _db.TaxGroups.Add(taxGroup);
        _db.ProductTypes.Add(productType);

        _db.RootProducts.Add(new ProductRoot
        {
            RootName = "Digital Guide",
            RootUrl = "digital-guide",
            TaxGroup = taxGroup,
            ProductType = productType,
            IsDigitalProduct = true,
        });

        _db.ProviderConfigurations.Add(new PaymentProviderSetting
        {
            ProviderAlias = "worldpay",
            DisplayName = "WorldPay",
            IsEnabled = true,
            IsTestMode = true,
            SettingsJson = "{\"username\":\"wp-user\"}",
        });

        _db.ProviderConfigurations.Add(new PaymentProviderSetting
        {
            ProviderAlias = Constants.PaymentProviders.Aliases.Stripe,
            DisplayName = "Stripe",
            IsEnabled = true,
            IsTestMode = true,
            SettingsJson = "{\"secretKey\":\"sk_live_12345\"}",
        });

        _db.WebhookSubscriptions.Add(new WebhookSubscription
        {
            Name = "Local ERP Hook",
            Topic = "order.created",
            TargetUrl = "http://localhost:5000/hook",
            Secret = "plaintext-webhook-secret",
            Format = WebhookFormat.FormUrlEncoded,
            IsActive = true,
        });

        var sftpProfile = new SupplierDirectProfile
        {
            DeliveryMethod = SupplierDirectDeliveryMethod.Sftp,
            FtpSettings = new FtpDeliverySettings
            {
                Host = "sftp.supplier.example",
                Port = 22,
                Username = "vendor",
                Password = "plaintext-sftp-password",
                UseSftp = true,
                HostFingerprint = null,
            },
        };

        var supplier = new Supplier
        {
            Name = "Acme SFTP Supplier",
            Code = "ACME",
        };
        supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = sftpProfile.ToJson();
        _db.Suppliers.Add(supplier);

        _db.SigningKeys.Add(new SigningKey
        {
            KeyId = "key-v1-test",
            IsActive = true,
            PrivateKeyPem = "-----BEGIN PRIVATE KEY-----\nPLAINTEXT\n-----END PRIVATE KEY-----",
            PublicKeyX = "x",
            PublicKeyY = "y",
        });

        var customer = new Customer
        {
            Email = "test@example.com",
            FirstName = "Test",
            LastName = "Customer",
        };
        _db.Customers.Add(customer);

        _db.Invoices.Add(new Invoice
        {
            InvoiceNumber = "INV-V1-0001",
            CustomerId = customer.Id,
            BasketId = Guid.NewGuid(),
            BillingAddress = new Address { Name = "Test", Email = "test@example.com", CountryCode = "GB" },
            ShippingAddress = new Address { Name = "Test", Email = "test@example.com", CountryCode = "GB" },
            CurrencyCode = "GBP",
            CurrencySymbol = "£",
            StoreCurrencyCode = "GBP",
            Total = 49.99m,
            TotalInStoreCurrency = 49.99m,
            DateCreated = DateTime.UtcNow.AddDays(-5),
        });

        await _db.SaveChangesAsync();
    }

    private UpgradeAssistantService CreateService(
        MerchelloSettings? merchelloSettings = null,
        Dictionary<string, string?>? configValues = null,
        UpgradeEnvironmentInspection? inspection = null,
        Action? onCreateScope = null,
        Action? onInspect = null,
        TimeSpan? stateReadLimit = null)
    {
        var effectiveSettings = merchelloSettings ?? new MerchelloSettings();
        var checkoutSettings = new CheckoutSettings { UnpaidInvoiceExpirationHours = 24 };

        var merchelloMonitor = new Mock<IOptionsMonitor<MerchelloSettings>>();
        merchelloMonitor.SetupGet(m => m.CurrentValue).Returns(effectiveSettings);

        var checkoutMonitor = new Mock<IOptionsMonitor<CheckoutSettings>>();
        checkoutMonitor.SetupGet(m => m.CurrentValue).Returns(checkoutSettings);

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(configValues ?? new Dictionary<string, string?>())
            .Build();

        var storeSettingsService = new Mock<IMerchelloStoreSettingsService>();
        storeSettingsService.Setup(s => s.GetRuntimeSettingsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MerchelloStoreRuntimeSettings
            {
                StoreMode = StoreMode.Advanced,
                SetupCompleted = true,
                Merchello = effectiveSettings,
                Checkout = checkoutSettings,
            });
        storeSettingsService.Setup(s => s.GetStoreConfigurationAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StoreConfigurationDto());
        storeSettingsService.Setup(s => s.SaveStoreConfigurationAsync(It.IsAny<StoreConfigurationDto>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((StoreConfigurationDto dto, CancellationToken _) => new CrudResult<StoreConfigurationDto> { ResultObject = dto });

        var inspectorMock = new Mock<IUpgradeEnvironmentInspector>();
        inspectorMock.Setup(i => i.InspectAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                onInspect?.Invoke();
                return inspection ?? new UpgradeEnvironmentInspection
                {
                    UmbracoVersion = "17.8.2",
                    MerchelloVersion = "2.3.0",
                    EnvironmentName = "Development",
                    IsDevelopment = true,
                    HasPersistentDataProtectionKeys = true,
                };
            });

        var paymentProviderManager = new Mock<IPaymentProviderManager>();
        var shippingProviderManager = new Mock<IShippingProviderManager>();
        var fulfilmentProviderManager = new Mock<IFulfilmentProviderManager>();
        var signingKeyStore = new Mock<ISigningKeyStore>();
        var cacheService = new Mock<ICacheService>();

        var services = new ServiceCollection().BuildServiceProvider();
        var extensionManager = new ExtensionManager(services.GetRequiredService<IServiceScopeFactory>());

        return new UpgradeAssistantService(
            CreateMockScopeProvider(_db, onCreateScope),
            _stateStore,
            inspectorMock.Object,
            storeSettingsService.Object,
            paymentProviderManager.Object,
            shippingProviderManager.Object,
            fulfilmentProviderManager.Object,
            signingKeyStore.Object,
            cacheService.Object,
            extensionManager,
            merchelloMonitor.Object,
            checkoutMonitor.Object,
            configuration,
            NullLogger<UpgradeAssistantService>.Instance,
            _protector)
        {
            StateReadLimit = stateReadLimit ?? TimeSpan.FromSeconds(30)
        };
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        GC.SuppressFinalize(this);
    }

    private sealed class FakeDataProtector : IProviderSettingsProtector
    {
        private const string Prefix = "dp::v1::";

        public string Protect(string plaintext) =>
            IsProtected(plaintext) ? plaintext : Prefix + plaintext;

        public string Unprotect(string protectedPayload) =>
            IsProtected(protectedPayload) ? protectedPayload[Prefix.Length..] : protectedPayload;

        public bool IsProtected(string payload) =>
            !string.IsNullOrWhiteSpace(payload) && payload.StartsWith(Prefix, StringComparison.Ordinal);
    }

    private static IEFCoreScopeProvider<MerchelloDbContext> CreateMockScopeProvider(
        MerchelloDbContext db,
        Action? onCreateScope = null)
    {
        var scopeProviderMock = new Mock<IEFCoreScopeProvider<MerchelloDbContext>>();
        scopeProviderMock
            .Setup(p => p.CreateScope(It.IsAny<RepositoryCacheMode>(), It.IsAny<bool?>()))
            .Returns(() =>
            {
                onCreateScope?.Invoke();
                var scopeMock = new Mock<IEfCoreScope<MerchelloDbContext>>();
                scopeMock
                    .Setup(s => s.ExecuteWithContextAsync(It.IsAny<Func<MerchelloDbContext, Task<It.IsAnyType>>>()))
                    .Returns(new InvocationFunc(invocation =>
                    {
                        var del = (Delegate)invocation.Arguments[0]!;
                        return del.DynamicInvoke(db)!;
                    }));
                scopeMock.Setup(s => s.Complete()).Returns(true);
                return scopeMock.Object;
            });

        return scopeProviderMock.Object;
    }
}
