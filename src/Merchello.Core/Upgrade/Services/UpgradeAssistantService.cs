using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Merchello.Core.Accounting.Models;
using Merchello.Core.Caching.Services.Interfaces;
using Merchello.Core.Checkout.Models;
using Merchello.Core.Checkout.Strategies;
using Merchello.Core.Checkout.Strategies.Interfaces;
using Merchello.Core.Data;
using Merchello.Core.Data.Extensions;
using Merchello.Core.Fulfilment.Providers.Interfaces;
using Merchello.Core.Fulfilment.Providers.SupplierDirect;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Models;
using Merchello.Core.Fulfilment.Providers.SupplierDirect.Transport;
using Merchello.Core.Payments.Models;
using Merchello.Core.Payments.Providers;
using Merchello.Core.Payments.Providers.Interfaces;
using Merchello.Core.Protocols.Webhooks;
using Merchello.Core.Protocols.Webhooks.Interfaces;
using Merchello.Core.Settings.Services;
using Merchello.Core.Settings.Services.Interfaces;
using Merchello.Core.Shared.Extensions;
using Merchello.Core.Shared.Models;
using Merchello.Core.Shared.Providers;
using Merchello.Core.Shared.Reflection;
using Merchello.Core.Shared.Security;
using Merchello.Core.Shared.Services;
using Merchello.Core.Shipping.Providers.Interfaces;
using Merchello.Core.Tax.Providers;
using Merchello.Core.Tax.Providers.Interfaces;
using Merchello.Core.Upgrade.Dtos;
using Merchello.Core.Upgrade.Models;
using Merchello.Core.Upgrade.Services.Interfaces;
using Merchello.Core.Webhooks.Models.Enums;
using Merchello.Core.Webhooks.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Renci.SshNet;
using Umbraco.Cms.Persistence.EFCore.Scoping;

namespace Merchello.Core.Upgrade.Services;

/// <summary>
/// Site-specific v1.x-to-v2.x upgrade auditor and 1-click remediation service.
/// Inspects database state, configuration, providers, webhooks, and host filesystem overrides,
/// then applies safe automated fixes for DB-backed and Umbraco-backed breaking changes.
/// </summary>
public sealed class UpgradeAssistantService(
    IEFCoreScopeProvider<MerchelloDbContext> efCoreScopeProvider,
    IUpgradeStateStore upgradeStateStore,
    IUpgradeEnvironmentInspector environmentInspector,
    IMerchelloStoreSettingsService storeSettingsService,
    IPaymentProviderManager paymentProviderManager,
    IShippingProviderManager shippingProviderManager,
    IFulfilmentProviderManager fulfilmentProviderManager,
    ISigningKeyStore signingKeyStore,
    ICacheService cacheService,
    ExtensionManager extensionManager,
    IOptionsMonitor<MerchelloSettings> merchelloOptions,
    IOptionsMonitor<CheckoutSettings> checkoutOptions,
    IConfiguration configuration,
    ILogger<UpgradeAssistantService> logger,
    IProviderSettingsProtector? providerSettingsProtector = null,
    IStoreContext? storeContext = null) : IUpgradeAssistantService
{
    private const int MinDownloadSecretLength = 32;
    private const string NotificationsPublishedKey = "NotificationsPublished";
    private const int MaxProtectedAuthHeaderValueLength = 1_000;
    private const int MaxProtectedHeadersJsonLength = 4_000;
    private const int LegacyUnpaidStatusProbePageSize = 250;
    private const int LegacyUnpaidExemptBatchSize = 500;
    private static readonly TimeSpan SftpProbeTimeout = TimeSpan.FromSeconds(10);

    private readonly IProviderSettingsProtector _settingsProtector =
        providerSettingsProtector ?? new PassthroughProviderSettingsProtector();

    /// <summary>How long the dashboard waits for the saved flags before it says that they cannot be read.</summary>
    internal TimeSpan StateReadLimit { get; init; } = TimeSpan.FromSeconds(5);

    public async Task<UpgradeStatusDto> GetStatusAsync(CancellationToken ct = default)
    {
        var (state, isJobPaused) = await ReadStateAsync(ct);
        var isFreshV2Install = !state.IsV1UpgradeDetected && state.IsFreshV2Install;

        // Without an audit, because that reads the same database.
        if (IsStateUnreadable(state, isJobPaused))
        {
            return new UpgradeStatusDto
            {
                TargetVersionLabel = GetMerchelloAssemblyVersion(),
                LegacyUnpaidInvoiceExpirationPaused = true,
                IsUpgradeStateUnreadable = true,
                ShouldShowUpgradeBanner = true,
            };
        }

        // Fast path: fresh v2 installs and completed upgrades never show the wizard or banner,
        // so return status directly without scanning database tables or host views.
        if (isFreshV2Install || state.UpgradeCompleted)
        {
            return new UpgradeStatusDto
            {
                IsV1UpgradeDetected = state.IsV1UpgradeDetected,
                IsFreshV2Install = isFreshV2Install,
                SourceVersionLabel = state.SourceVersionLabel,
                TargetVersionLabel = GetMerchelloAssemblyVersion(),
                DetectedUtc = state.DetectedUtc,
                UpgradeCompleted = state.UpgradeCompleted,
                CompletedUtc = state.CompletedUtc,
                UpgradeDismissed = state.UpgradeDismissed,
                LegacyUnpaidInvoiceExpirationPaused = isJobPaused,
                ShouldShowUpgradeWizard = false,
                ShouldShowUpgradeBanner = false,
            };
        }

        if (!state.IsV1UpgradeDetected)
        {
            var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
            if (runtime.SetupCompleted)
            {
                return new UpgradeStatusDto
                {
                    IsV1UpgradeDetected = false,
                    IsFreshV2Install = false,
                    SourceVersionLabel = state.SourceVersionLabel,
                    TargetVersionLabel = GetMerchelloAssemblyVersion(),
                    DetectedUtc = state.DetectedUtc,
                    UpgradeCompleted = false,
                    CompletedUtc = state.CompletedUtc,
                    UpgradeDismissed = state.UpgradeDismissed,
                    LegacyUnpaidInvoiceExpirationPaused = isJobPaused,
                    ShouldShowUpgradeWizard = false,
                    ShouldShowUpgradeBanner = false,
                };
            }

            bool hasExistingStoreData;
            using (var scope = efCoreScopeProvider.CreateScope())
            {
                hasExistingStoreData = await scope.ExecuteWithContextAsync(async db =>
                    await db.RootProducts.AsNoTracking().AnyAsync(ct) ||
                    await db.Warehouses.AsNoTracking().AnyAsync(ct) ||
                    await db.Suppliers.AsNoTracking().AnyAsync(ct));
                scope.Complete();
            }

            if (!hasExistingStoreData)
            {
                return new UpgradeStatusDto
                {
                    IsV1UpgradeDetected = false,
                    IsFreshV2Install = false,
                    SourceVersionLabel = state.SourceVersionLabel,
                    TargetVersionLabel = GetMerchelloAssemblyVersion(),
                    DetectedUtc = state.DetectedUtc,
                    UpgradeCompleted = false,
                    CompletedUtc = state.CompletedUtc,
                    UpgradeDismissed = state.UpgradeDismissed,
                    LegacyUnpaidInvoiceExpirationPaused = isJobPaused,
                    ShouldShowUpgradeWizard = false,
                    ShouldShowUpgradeBanner = false,
                };
            }
        }

        var audit = await RunAuditCoreAsync(hydrateAllLegacyUnpaidInvoices: false, ct);
        return audit.Status;
    }

    /// <summary>
    /// Only an upgrade from v1 pauses the job. So a pause without such an upgrade means that the store could not read its flags.
    /// </summary>
    private static bool IsStateUnreadable(UpgradeStateSnapshot state, bool isJobPaused) =>
        isJobPaused && !state.IsV1UpgradeDetected;

    /// <summary>
    /// Umbraco's key-value service has no time limit of its own: a locked row makes it wait for the 30 seconds of the
    /// database command. So the flags are read next to this request, and without them the answer is "cannot be read".
    /// </summary>
    private async Task<(UpgradeStateSnapshot State, bool IsJobPaused)> ReadStateAsync(CancellationToken ct)
    {
        var unreadable = (State: new UpgradeStateSnapshot(), IsJobPaused: true);
        var limit = StateReadLimit;
        var elapsed = Stopwatch.StartNew();
        var result = unreadable;

        // Isolated, so that the read does not join a database scope of this request.
        var read = HostedServiceRuntimeGate.RunIsolatedAsync(
            _ =>
            {
                var state = upgradeStateStore.GetState();
                if (elapsed.Elapsed < limit)
                {
                    result = (state, upgradeStateStore.IsLegacyUnpaidInvoiceExpirationPaused());
                }

                return Task.CompletedTask;
            },
            CancellationToken.None);

        try
        {
            await read.WaitAsync(limit, ct);
            return result;
        }
        catch (TimeoutException)
        {
            logger.LogWarning(
                "The saved state of the v1-to-v2 upgrade could not be read within {Seconds} seconds. The umbracoKeyValue table is probably locked.",
                limit.TotalSeconds);
            return unreadable;
        }
    }

    public Task<UpgradeAuditReportDto> RunAuditAsync(CancellationToken ct = default) =>
        RunAuditCoreAsync(hydrateAllLegacyUnpaidInvoices: true, ct);

    private async Task<UpgradeAuditReportDto> RunAuditCoreAsync(
        bool hydrateAllLegacyUnpaidInvoices,
        CancellationToken ct)
    {
        var (state, isJobPaused) = await ReadStateAsync(ct);
        var runtime = await storeSettingsService.GetRuntimeSettingsAsync(ct);
        var inspection = await environmentInspector.InspectAsync(ct);
        var merchelloSettings = merchelloOptions.CurrentValue;
        var effectiveCheckoutSettings = runtime.Checkout;
        var dataProtectionAvailable = IsRealDataProtectionConfigured();

        int warehouseCount;
        int supplierCount;
        int productCount;
        bool hasPersistedStore;
        bool hasDigitalProducts;
        List<string> invoiceCurrencies;
        List<LegacyUnpaidInvoiceProjection> legacyUnpaidInvoices;
        bool hasAnyLegacyUnpaidInvoices;
        List<ProviderConfigProjection> providerConfigs;
        List<PaymentProviderSetting> paymentProviderSettings;
        List<WebhookProjection> webhooks;
        List<SupplierProjection> suppliers;
        int plaintextSigningKeysCount;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            (hasPersistedStore,
                warehouseCount,
                supplierCount,
                productCount,
                hasDigitalProducts,
                invoiceCurrencies,
                legacyUnpaidInvoices,
                hasAnyLegacyUnpaidInvoices,
                providerConfigs,
                paymentProviderSettings,
                webhooks,
                suppliers,
                plaintextSigningKeysCount) = await scope.ExecuteWithContextAsync(async db =>
            {
                var persistedStore = await db.MerchelloStores.AsNoTracking().AnyAsync(ct);
                var warehouses = await db.Warehouses.AsNoTracking().CountAsync(ct);
                var supplierCnt = await db.Suppliers.AsNoTracking().CountAsync(ct);
                var products = await db.RootProducts.AsNoTracking().CountAsync(ct);
                var digitalProducts = await db.RootProducts.AsNoTracking().AnyAsync(pr => pr.IsDigitalProduct, ct);

                var currencies = await db.Invoices
                    .AsNoTracking()
                    .Where(i => !i.IsDeleted && i.CurrencyCode != null && i.CurrencyCode != "")
                    .Select(i => i.CurrencyCode)
                    .Distinct()
                    .OrderBy(c => c)
                    .Take(25)
                    .ToListAsync(ct);

                List<LegacyUnpaidInvoiceProjection> eligibleUnpaid;
                bool anyEligibleUnpaid;
                if (hydrateAllLegacyUnpaidInvoices)
                {
                    var rawUnpaidCandidates = await QueryLegacyUnpaidCandidates(db)
                        .OrderBy(i => i.DateCreated)
                        .Select(i => new LegacyUnpaidInvoiceProjection
                        {
                            Id = i.Id,
                            InvoiceNumber = i.InvoiceNumber,
                            DateCreated = i.DateCreated,
                            TotalInStoreCurrency = i.TotalInStoreCurrency ?? i.Total,
                            ExtendedData = i.ExtendedData,
                        })
                        .ToListAsync(ct);

                    eligibleUnpaid = rawUnpaidCandidates
                        .Where(IsEligibleForUnpaidExpiration)
                        .ToList();
                    anyEligibleUnpaid = eligibleUnpaid.Count > 0;
                }
                else
                {
                    eligibleUnpaid = [];
                    anyEligibleUnpaid = await HasAnyEligibleLegacyUnpaidInvoiceAsync(db, ct);
                }

                var providers = await db.ProviderConfigurations
                    .AsNoTracking()
                    .Select(c => new ProviderConfigProjection
                    {
                        Id = c.Id,
                        ProviderKey = c.ProviderKey,
                        DisplayName = c.DisplayName,
                        IsEnabled = c.IsEnabled,
                        SettingsJson = c.SettingsJson,
                    })
                    .ToListAsync(ct);

                var paymentSettings = await db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .AsNoTracking()
                    .ToListAsync(ct);

                var webhookRows = await db.WebhookSubscriptions
                    .AsNoTracking()
                    .Select(w => new WebhookProjection
                    {
                        Id = w.Id,
                        Name = w.Name,
                        TargetUrl = w.TargetUrl,
                        IsActive = w.IsActive,
                        Format = w.Format,
                        Secret = w.Secret,
                        AuthHeaderValue = w.AuthHeaderValue,
                        Headers = w.Headers,
                        FilterExpression = w.FilterExpression,
                    })
                    .ToListAsync(ct);

                var supplierRows = await db.Suppliers
                    .AsNoTracking()
                    .Select(s => new SupplierProjection
                    {
                        Id = s.Id,
                        Name = s.Name,
                        ExtendedData = s.ExtendedData,
                    })
                    .ToListAsync(ct);

                var signingKeyPems = await db.SigningKeys
                    .AsNoTracking()
                    .Select(k => k.PrivateKeyPem)
                    .ToListAsync(ct);

                var plaintextKeys = signingKeyPems.Count(pem =>
                    !string.IsNullOrWhiteSpace(pem) && !_settingsProtector.IsProtected(pem));

                return (
                    persistedStore,
                    warehouses,
                    supplierCnt,
                    products,
                    digitalProducts,
                    currencies,
                    eligibleUnpaid,
                    anyEligibleUnpaid,
                    providers,
                    paymentSettings,
                    webhookRows,
                    supplierRows,
                    plaintextKeys);
            });

            scope.Complete();
        }

        // 1. Settings migration summary
        var lingeringKeys = StoreConfigurationDiagnostics.FindConfiguredMerchantSettingKeys(configuration).ToList();
        var previewValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in lingeringKeys.Take(20))
        {
            var rawVal = configuration[key];
            if (!string.IsNullOrWhiteSpace(rawVal))
            {
                previewValues[key] = rawVal.Length > 80 ? rawVal[..77] + "..." : rawVal;
            }
        }

        var settingsMigration = new UpgradeSettingsMigrationSummaryDto
        {
            HasPersistedStoreRow = hasPersistedStore,
            LingeringAppSettingsKeys = lingeringKeys,
            PreviewValues = previewValues,
        };

        // 2. Plaintext secrets summary
        var plaintextProviders = providerConfigs
            .Where(c => !string.IsNullOrWhiteSpace(c.SettingsJson) && !_settingsProtector.IsProtected(c.SettingsJson))
            .ToList();

        var plaintextWebhooks = webhooks
            .Where(HasPlaintextWebhookSecrets)
            .ToList();

        var plaintextSuppliers = suppliers
            .Where(HasPlaintextSupplierPassword)
            .ToList();

        var plaintextSecrets = new UpgradePlaintextSecretsSummaryDto
        {
            DataProtectionAvailable = dataProtectionAvailable,
            ProviderConfigCount = plaintextProviders.Count,
            WebhookSubscriptionCount = plaintextWebhooks.Count,
            SupplierProfileCount = plaintextSuppliers.Count,
            SigningKeyCount = plaintextSigningKeysCount,
            TotalPlaintextCount = plaintextProviders.Count + plaintextWebhooks.Count + plaintextSuppliers.Count + plaintextSigningKeysCount,
            ProviderNames = plaintextProviders.Select(p => p.DisplayName ?? p.ProviderKey).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            WebhookNames = plaintextWebhooks.Select(w => string.IsNullOrWhiteSpace(w.Name) ? w.TargetUrl : w.Name).ToList(),
            SupplierNames = plaintextSuppliers.Select(s => s.Name).ToList(),
        };

        // 3. Legacy unpaid checkout invoices summary
        var isStateUnreadable = IsStateUnreadable(state, isJobPaused);
        var legacyUnpaidSummary = new UpgradeLegacyUnpaidInvoicesSummaryDto
        {
            Count = hydrateAllLegacyUnpaidInvoices
                ? legacyUnpaidInvoices.Count
                : (hasAnyLegacyUnpaidInvoices ? 1 : 0),
            OldestDateUtc = legacyUnpaidInvoices.Count > 0 ? legacyUnpaidInvoices.Min(i => i.DateCreated) : null,
            TotalAmount = legacyUnpaidInvoices.Sum(i => i.TotalInStoreCurrency),
            CurrencyCode = runtime.Merchello.StoreCurrencyCode,
            CurrencySymbol = runtime.Merchello.CurrencySymbol,
            IsJobPaused = isJobPaused,
            ConfiguredExpirationHours = effectiveCheckoutSettings.UnpaidInvoiceExpirationHours,
            SampleInvoiceNumbers = legacyUnpaidInvoices.Take(5).Select(i => i.InvoiceNumber).ToList(),
        };

        // 4. Provider checks (WorldPay, Stripe/Mollie test-mode guard, Braintree currencies, Supplier Direct SFTP)
        var providerFixes = InspectProviders(
            paymentProviderSettings,
            suppliers,
            invoiceCurrencies,
            runtime.Merchello.StoreCurrencyCode,
            out var testModeMismatchDetails);

        // 5. Build all categorized upgrade checks
        var checks = new List<UpgradeCheckItemDto>();

        // --- Step 1: Permissions & Store Mode ---
        var nonAdminGroupsNeedingAccess = inspection.UserGroups
            .Where(g => !g.IsAdminGroup && g.HasContentAccess && !g.HasMerchelloAccess)
            .ToList();

        checks.Add(BuildUserGroupsCheck(nonAdminGroupsNeedingAccess));
        checks.Add(BuildStoreModeCheck(runtime.IsSimpleMode, warehouseCount, supplierCount, productCount));

        // --- Step 2: Settings, Secrets & Unpaid Invoices ---
        checks.Add(BuildAppSettingsMigrationCheck(settingsMigration));
        checks.Add(BuildPlaintextSecretsCheck(plaintextSecrets));
        checks.Add(isStateUnreadable
            ? BuildUnreadableStateCheck()
            : BuildLegacyUnpaidInvoicesCheck(legacyUnpaidSummary, state.IsV1UpgradeDetected && !state.UpgradeCompleted));

        // --- Step 3: Security & Providers ---
        checks.Add(BuildDownloadTokenSecretCheck(hasDigitalProducts, merchelloSettings.DownloadTokenSecret));
        checks.Add(BuildWorldPayCheck(providerFixes.WorldPayMissingWebhookSecret));
        checks.Add(BuildPaymentTestModeKeysCheck(testModeMismatchDetails));
        checks.Add(BuildBraintreeCurrencyCheck(providerFixes));
        checks.Add(BuildSupplierSftpCheck(providerFixes.SftpSuppliersMissingFingerprint));
        checks.Add(BuildOutboundWebhooksCheck(webhooks));
        checks.Add(BuildDataProtectionCheck(inspection.IsDevelopment, inspection.HasPersistentDataProtectionKeys, inspection.DataProtectionSummary));

        // --- Step 4: Custom Views & Extensions ---
        checks.Add(BuildCustomCheckoutViewsCheck(inspection.HasCustomCheckoutViews, inspection.CheckoutViewFindings));
        checks.Add(BuildCustomPaymentAdaptersCheck(inspection.CustomAdapterJsFindings));
        checks.Add(BuildCustomEmailViewsCheck(inspection.HasCustomEmailViews, inspection.EmailViewFindings));
        checks.Add(BuildCustomOrderGroupingCheck());

        var blockerCount = checks.Count(c => c.Severity == "blocker");
        var warningCount = checks.Count(c => c.Severity == "warning");
        var autoFixableCount = checks.Count(c => c.CanAutoFix && c.Status != "passed");
        var passedCount = checks.Count(c => c.Status == "passed");

        var hasExistingStoreData = productCount > 0 || warehouseCount > 0 || supplierCount > 0;
        var isFreshV2Install = !state.IsV1UpgradeDetected && state.IsFreshV2Install;
        var isPotentialLegacyUpgrade = !isFreshV2Install && !runtime.SetupCompleted && hasExistingStoreData;
        var shouldShowWizard = state.IsV1UpgradeDetected && !state.UpgradeCompleted && !state.UpgradeDismissed;
        var shouldShowBanner = !shouldShowWizard &&
                               !state.UpgradeCompleted &&
                               !isFreshV2Install &&
                               (isStateUnreadable ||
                                (state.IsV1UpgradeDetected && (blockerCount > 0 || warningCount > 0 || isJobPaused || state.UpgradeDismissed)) ||
                                (isPotentialLegacyUpgrade && blockerCount > 0 && !state.UpgradeDismissed));

        var status = new UpgradeStatusDto
        {
            IsV1UpgradeDetected = state.IsV1UpgradeDetected,
            IsFreshV2Install = isFreshV2Install,
            SourceVersionLabel = state.SourceVersionLabel ?? (isPotentialLegacyUpgrade ? "v1.x" : null),
            TargetVersionLabel = inspection.MerchelloVersion,
            DetectedUtc = state.DetectedUtc,
            UpgradeCompleted = state.UpgradeCompleted,
            CompletedUtc = state.CompletedUtc,
            UpgradeDismissed = state.UpgradeDismissed,
            LegacyUnpaidInvoiceExpirationPaused = isJobPaused,
            IsUpgradeStateUnreadable = isStateUnreadable,
            BlockerCount = blockerCount,
            WarningCount = warningCount,
            AutoFixableCount = autoFixableCount,
            PassedCount = passedCount,
            TotalChecks = checks.Count,
            ShouldShowUpgradeWizard = shouldShowWizard,
            ShouldShowUpgradeBanner = shouldShowBanner,
        };

        return new UpgradeAuditReportDto
        {
            Status = status,
            AuditedAtUtc = DateTime.UtcNow,
            UmbracoVersion = inspection.UmbracoVersion,
            MerchelloVersion = inspection.MerchelloVersion,
            EnvironmentName = inspection.EnvironmentName,
            StoreMode = runtime.IsSimpleMode ? "simple" : "advanced",
            WarehouseCount = warehouseCount,
            SupplierCount = supplierCount,
            ProductCount = productCount,
            HasDigitalProducts = hasDigitalProducts,
            CanManageUserGroups = inspection.CanManageUserGroups,
            UserGroups = inspection.UserGroups,
            SettingsMigration = settingsMigration,
            PlaintextSecrets = plaintextSecrets,
            LegacyUnpaidInvoices = legacyUnpaidSummary,
            ProviderFixes = providerFixes,
            Checks = checks,
        };
    }

    public Task<UpgradeUserGroupsResponseDto> GetUserGroupsAsync(CancellationToken ct = default) =>
        environmentInspector.GetUserGroupsAsync(ct);

    public Task<CrudResult<GrantUserGroupsAccessResultDto>> GrantUserGroupsAccessAsync(
        GrantUserGroupsAccessDto request,
        CancellationToken ct = default) =>
        environmentInspector.GrantUserGroupsAccessAsync(request, ct);

    public async Task<CrudResult<ImportAppSettingsResultDto>> ImportAppSettingsAsync(
        ImportAppSettingsDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ImportAppSettingsResultDto>();
        var lingeringKeys = StoreConfigurationDiagnostics.FindConfiguredMerchantSettingKeys(configuration).ToList();

        bool hasPersistedStore;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            hasPersistedStore = await scope.ExecuteWithContextAsync(async db =>
                await db.MerchelloStores.AsNoTracking().AnyAsync(ct));
            scope.Complete();
        }

        if (hasPersistedStore && !(request?.OverwriteExisting ?? false))
        {
            result.ResultObject = new ImportAppSettingsResultDto
            {
                ImportedToDatabase = false,
                ImportedKeyCount = 0,
                ImportedKeys = [],
                RemovableAppSettingsKeys = lingeringKeys,
                Message = lingeringKeys.Count > 0
                    ? "Backoffice store settings already exist in the database. You can safely delete the listed keys from appsettings.json."
                    : "Backoffice store settings are already persisted and no redundant merchant keys remain in appsettings.json.",
            };
            return result;
        }

        var configToSave = await storeSettingsService.GetStoreConfigurationAsync(ct);
        if (hasPersistedStore && (request?.OverwriteExisting ?? false))
        {
            ApplyAppSettingsOverridesOntoDto(configToSave);
        }

        var saveResult = await storeSettingsService.SaveStoreConfigurationAsync(configToSave, ct);
        if (!saveResult.Success)
        {
            foreach (var message in saveResult.Messages)
            {
                result.Messages.Add(message);
            }

            return result;
        }

        logger.LogInformation(
            "Imported {Count} v1 merchant appsettings.json key(s) into MerchelloStore.",
            lingeringKeys.Count);

        result.ResultObject = new ImportAppSettingsResultDto
        {
            ImportedToDatabase = true,
            ImportedKeyCount = lingeringKeys.Count,
            ImportedKeys = lingeringKeys,
            RemovableAppSettingsKeys = lingeringKeys,
            Message = lingeringKeys.Count > 0
                ? $"Imported {lingeringKeys.Count} setting(s) into Merchello > Settings. You can now remove those keys from appsettings.json."
                : "Persisted current store settings to the database.",
        };

        return result;
    }

    public async Task<CrudResult<EncryptLegacySecretsResultDto>> EncryptLegacySecretsAsync(
        CancellationToken ct = default)
    {
        var result = new CrudResult<EncryptLegacySecretsResultDto>();
        if (!IsRealDataProtectionConfigured())
        {
            result.AddErrorMessage("ASP.NET Core Data Protection is not active in this environment. Cannot encrypt secrets at rest.");
            return result;
        }

        var warnings = new List<string>();
        var providersEncrypted = 0;
        var webhooksEncrypted = 0;
        var suppliersEncrypted = 0;
        var signingKeysEncrypted = 0;

        using (var scope = efCoreScopeProvider.CreateScope())
        {
            await scope.ExecuteWriteWithContextAsync<bool>(async db =>
            {
                var providerConfigs = await db.ProviderConfigurations.ToListAsync(ct);
                foreach (var config in providerConfigs)
                {
                    if (!string.IsNullOrWhiteSpace(config.SettingsJson) && !_settingsProtector.IsProtected(config.SettingsJson))
                    {
                        config.SettingsJson = _settingsProtector.Protect(config.SettingsJson);
                        config.UpdateDate = DateTime.UtcNow;
                        providersEncrypted++;
                    }
                }

                var webhookSubs = await db.WebhookSubscriptions.ToListAsync(ct);
                foreach (var sub in webhookSubs)
                {
                    var changed = false;
                    if (!string.IsNullOrWhiteSpace(sub.Secret) && !_settingsProtector.IsProtected(sub.Secret))
                    {
                        sub.Secret = _settingsProtector.Protect(sub.Secret);
                        changed = true;
                    }

                    if (!string.IsNullOrWhiteSpace(sub.AuthHeaderValue) && !_settingsProtector.IsProtected(sub.AuthHeaderValue))
                    {
                        var protectedAuth = _settingsProtector.Protect(sub.AuthHeaderValue);
                        if (protectedAuth.Length <= MaxProtectedAuthHeaderValueLength)
                        {
                            sub.AuthHeaderValue = protectedAuth;
                            changed = true;
                        }
                        else
                        {
                            warnings.Add($"Webhook '{sub.Name}' auth header exceeded max encrypted length and was skipped.");
                        }
                    }

                    if (sub.Headers is { Count: > 0 } &&
                        sub.Headers.Values.Any(v => !string.IsNullOrWhiteSpace(v) && !_settingsProtector.IsProtected(v)))
                    {
                        var protectedHeaders = new Dictionary<string, string>(sub.Headers.Count, StringComparer.OrdinalIgnoreCase);
                        foreach (var kvp in sub.Headers)
                        {
                            protectedHeaders[kvp.Key] = !string.IsNullOrWhiteSpace(kvp.Value) && !_settingsProtector.IsProtected(kvp.Value)
                                ? _settingsProtector.Protect(kvp.Value)
                                : kvp.Value;
                        }

                        if (JsonSerializer.Serialize(protectedHeaders).Length <= MaxProtectedHeadersJsonLength)
                        {
                            sub.Headers = protectedHeaders;
                            changed = true;
                        }
                        else
                        {
                            warnings.Add($"Webhook '{sub.Name}' custom headers exceeded max encrypted length and were skipped.");
                        }
                    }

                    if (changed)
                    {
                        sub.DateUpdated = DateTime.UtcNow;
                        webhooksEncrypted++;
                    }
                }

                var suppliers = await db.Suppliers.ToListAsync(ct);
                foreach (var supplier in suppliers)
                {
                    if (ProtectSupplierSecrets(supplier.ExtendedData))
                    {
                        supplier.DateUpdated = DateTime.UtcNow;
                        suppliersEncrypted++;
                    }
                }

                var signingKeys = await db.SigningKeys.ToListAsync(ct);
                foreach (var key in signingKeys)
                {
                    if (!string.IsNullOrWhiteSpace(key.PrivateKeyPem) && !_settingsProtector.IsProtected(key.PrivateKeyPem))
                    {
                        key.PrivateKeyPem = _settingsProtector.Protect(key.PrivateKeyPem);
                        signingKeysEncrypted++;
                    }
                }

                if (providersEncrypted + webhooksEncrypted + suppliersEncrypted + signingKeysEncrypted > 0)
                {
                    await db.SaveChangesAsync(ct);
                }

                return true;
            });

            scope.Complete();
        }

        if (providersEncrypted > 0)
        {
            await paymentProviderManager.RefreshCacheAsync(CancellationToken.None);
            shippingProviderManager.ClearCache();
            fulfilmentProviderManager.ClearCache();
        }

        if (signingKeysEncrypted > 0)
        {
            if (signingKeyStore is SigningKeyStore concreteSigningKeyStore)
            {
                concreteSigningKeyStore.ClearCache();
            }

            await cacheService.RemoveByTagAsync("protocols", ct);
        }

        var total = providersEncrypted + webhooksEncrypted + suppliersEncrypted + signingKeysEncrypted;
        logger.LogInformation(
            "Encrypted {Total} legacy secret payload(s) (Providers={Providers}, Webhooks={Webhooks}, Suppliers={Suppliers}, SigningKeys={SigningKeys}).",
            total,
            providersEncrypted,
            webhooksEncrypted,
            suppliersEncrypted,
            signingKeysEncrypted);

        result.ResultObject = new EncryptLegacySecretsResultDto
        {
            ProviderConfigsEncrypted = providersEncrypted,
            WebhookSubscriptionsEncrypted = webhooksEncrypted,
            SupplierProfilesEncrypted = suppliersEncrypted,
            SigningKeysEncrypted = signingKeysEncrypted,
            TotalEncrypted = total,
            Warnings = warnings,
        };

        return result;
    }

    public async Task<CrudResult<HandleLegacyUnpaidInvoicesResultDto>> HandleLegacyUnpaidInvoicesAsync(
        HandleLegacyUnpaidInvoicesDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<HandleLegacyUnpaidInvoicesResultDto>();
        var action = (request?.Action ?? string.Empty).Trim().ToLowerInvariant();
        if (action is not ("exempt" or "allow-expiration"))
        {
            result.AddErrorMessage("Action must be 'exempt' or 'allow-expiration'.");
            return result;
        }

        var exemptedCount = 0;

        if (action == "exempt")
        {
            var now = DateTime.UtcNow;
            var offset = 0;

            while (true)
            {
                List<(Guid Id, Dictionary<string, object> ExtendedData)> page;
                using (var readScope = efCoreScopeProvider.CreateScope())
                {
                    page = await readScope.ExecuteWithContextAsync(async db =>
                    {
                        var rows = await QueryLegacyUnpaidCandidates(db)
                            .OrderBy(i => i.DateCreated)
                            .ThenBy(i => i.Id)
                            .Skip(offset)
                            .Take(LegacyUnpaidExemptBatchSize)
                            .Select(i => new { i.Id, i.ExtendedData })
                            .ToListAsync(ct);

                        return rows.Select(r => (r.Id, r.ExtendedData)).ToList();
                    });
                    readScope.Complete();
                }

                if (page.Count == 0)
                {
                    break;
                }

                offset += page.Count;

                var batchIds = page
                    .Where(r => !r.ExtendedData.ContainsKey(NotificationsPublishedKey))
                    .Select(r => r.Id)
                    .ToList();

                if (batchIds.Count > 0)
                {
                    using var writeScope = efCoreScopeProvider.CreateScope();
                    var batchUpdated = await writeScope.ExecuteWriteWithContextAsync(async db =>
                    {
                        var invoices = await db.Invoices
                            .Where(i => batchIds.Contains(i.Id))
                            .ToListAsync(ct);

                        var updated = 0;
                        foreach (var invoice in invoices)
                        {
                            if (invoice.ExtendedData.ContainsKey(NotificationsPublishedKey))
                            {
                                continue;
                            }

                            invoice.ExtendedData[NotificationsPublishedKey] = true;
                            invoice.DateUpdated = now;
                            invoice.Notes.Add(new InvoiceNote
                            {
                                DateCreated = now,
                                Author = "System",
                                VisibleToCustomer = false,
                                Description = "Exempted from automatic unpaid checkout invoice expiration during v1 -> v2 upgrade.",
                            });
                            updated++;
                        }

                        if (updated > 0)
                        {
                            await db.SaveChangesAsync(ct);
                        }

                        return updated;
                    });
                    writeScope.Complete();

                    exemptedCount += batchUpdated;
                }

                if (page.Count < LegacyUnpaidExemptBatchSize)
                {
                    break;
                }
            }
        }

        try
        {
            upgradeStateStore.MarkLegacyUnpaidInvoicesAcknowledged();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The decision about legacy unpaid invoices ('{Action}', Exempted={ExemptedCount}) was not saved.", action, exemptedCount);
            result.AddErrorMessage(exemptedCount > 0
                ? $"{exemptedCount} legacy unpaid invoice(s) are protected, but your decision could not be saved in the database. Automatic expiration stays paused and no invoice was cancelled. Check the database and the log, and then try again."
                : "Your decision could not be saved in the database. Automatic expiration stays paused and no invoice was cancelled. Check the database and the log, and then try again.");
            return result;
        }

        logger.LogInformation(
            "Handled legacy unpaid checkout invoices with action '{Action}' (Exempted={ExemptedCount}); UnpaidInvoiceExpirationJob resumed.",
            action,
            exemptedCount);

        result.ResultObject = new HandleLegacyUnpaidInvoicesResultDto
        {
            ActionTaken = action,
            ExemptedInvoiceCount = exemptedCount,
            ExpirationJobResumed = true,
            Message = action == "exempt"
                ? exemptedCount > 0
                    ? $"Protected {exemptedCount} legacy unpaid invoice(s) from auto-cancellation and resumed automatic expiration for new v2 checkouts."
                    : "No legacy unpaid invoices required exemption. Automatic expiration is now active for new v2 checkouts."
                : "Automatic unpaid checkout invoice expiration has been resumed and will clean up stale unpaid ghost invoices on its next cycle.",
        };

        return result;
    }

    public async Task<CrudResult<bool>> FixWorldPayWebhookSecretAsync(
        FixWorldPayWebhookSecretDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        var secret = request?.WebhookSecret?.Trim();
        if (string.IsNullOrWhiteSpace(secret))
        {
            result.AddErrorMessage("WorldPay webhook secret is required.");
            return result;
        }

        var targetStoreId = ProviderStoreScopeHelper.ResolveTargetStoreId(storeContext);
        var explicitSettingId = request?.ProviderSettingId is { } settingId && settingId != Guid.Empty
            ? settingId
            : (Guid?)null;

        PaymentProviderSetting? worldPaySetting;
        var isAmbiguousAllStores = false;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            worldPaySetting = await scope.ExecuteWithContextAsync(async db =>
            {
                var query = db.ProviderConfigurations
                    .OfType<PaymentProviderSetting>()
                    .AsNoTracking()
                    .Where(p => p.ProviderKey.ToLower() == "worldpay");

                if (explicitSettingId.HasValue)
                {
                    var candidate = await query.FirstOrDefaultAsync(p => p.Id == explicitSettingId.Value, ct);
                    if (candidate == null)
                    {
                        return null;
                    }

                    if (targetStoreId.HasValue)
                    {
                        // Secondary store scope may only target its own store override row (never global or another store's row).
                        return candidate.StoreId == targetStoreId.Value ? candidate : null;
                    }

                    if (storeContext != null && !storeContext.IsAllStoresScope)
                    {
                        return candidate.StoreId == null || candidate.StoreId == storeContext.CurrentStoreId
                            ? candidate
                            : null;
                    }

                    return candidate;
                }

                if (targetStoreId.HasValue)
                {
                    // Never fall back to StoreId == null (Global) from a secondary store scope, which would copy Global credentials into a store override.
                    return await query.FirstOrDefaultAsync(p => p.StoreId == targetStoreId.Value, ct);
                }

                if (storeContext is { IsAllStoresScope: true })
                {
                    var allRows = await query.ToListAsync(ct);
                    if (allRows.Count > 1)
                    {
                        isAmbiguousAllStores = true;
                        return null;
                    }

                    return allRows.FirstOrDefault();
                }

                return await query.FirstOrDefaultAsync(p => p.StoreId == null, ct);
            });
            scope.Complete();
        }

        if (isAmbiguousAllStores)
        {
            result.AddErrorMessage("Multiple WorldPay provider configurations exist across stores. Select a specific store or specify ProviderSettingId.");
            return result;
        }

        if (worldPaySetting == null)
        {
            result.AddErrorMessage("WorldPay payment provider configuration was not found for the active store.");
            return result;
        }

        if (!TryUnprotectAndParseSettingsDictionary(worldPaySetting.SettingsJson, out var configDict, out var parseError))
        {
            result.AddErrorMessage(parseError!);
            return result;
        }

        configDict["webhookSecret"] = secret;

        worldPaySetting.SettingsJson = JsonSerializer.Serialize(configDict);
        var saveResult = await paymentProviderManager.SaveProviderSettingAsync(worldPaySetting, ct);
        if (!saveResult.Success)
        {
            foreach (var message in saveResult.Messages)
            {
                result.Messages.Add(message);
            }

            return result;
        }

        logger.LogInformation("Updated WorldPay webhookSecret for provider setting {ProviderSettingId} from Upgrade Assistant.", worldPaySetting.Id);
        result.ResultObject = true;
        return result;
    }

    public async Task<CrudResult<ProbeSftpFingerprintResultDto>> ProbeSupplierSftpFingerprintAsync(
        ProbeSftpFingerprintDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<ProbeSftpFingerprintResultDto>();
        if (request == null || request.SupplierId == Guid.Empty)
        {
            result.AddErrorMessage("Supplier ID is required.");
            return result;
        }

        SupplierProjection? supplier;
        using (var scope = efCoreScopeProvider.CreateScope())
        {
            supplier = await scope.ExecuteWithContextAsync(async db =>
                await db.Suppliers
                    .AsNoTracking()
                    .Where(s => s.Id == request.SupplierId)
                    .Select(s => new SupplierProjection
                    {
                        Id = s.Id,
                        Name = s.Name,
                        ExtendedData = s.ExtendedData,
                    })
                    .FirstOrDefaultAsync(ct));
            scope.Complete();
        }

        if (supplier == null)
        {
            result.AddErrorMessage("Supplier was not found.");
            return result;
        }

        if (!TryResolveSftpEndpoint(supplier, out var host, out var port, out _))
        {
            result.AddErrorMessage($"Supplier '{supplier.Name}' does not have an SFTP host configured.");
            return result;
        }

        var (isHostValid, resolvedAddress, hostValidationError) =
            await UrlSecurityValidator.TryResolveAndValidatePublicHostAsync(host, port, ct);
        if (!isHostValid || resolvedAddress == null)
        {
            logger.LogWarning(
                "Blocked SFTP fingerprint probe for supplier {SupplierId} ({Host}:{Port}): {Reason}",
                supplier.Id,
                host,
                port,
                hostValidationError);
            result.AddErrorMessage("SFTP host is not allowed for security reasons.");
            return result;
        }

        string? sha256 = null;
        string? md5 = null;
        string? algorithm = null;

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(SftpProbeTimeout);

            // Connect directly to the validated IP address to prevent DNS rebinding between check and handshake
            var connectionInfo = new ConnectionInfo(
                resolvedAddress.ToString(),
                port,
                "probe",
                new NoneAuthenticationMethod("probe"))
            {
                Timeout = SftpProbeTimeout,
            };

            using var client = new SftpClient(connectionInfo);
            client.HostKeyReceived += (_, e) =>
            {
                sha256 = SftpClientWrapper.FormatSha256Fingerprint(e.HostKey);
                md5 = SftpClientWrapper.FormatMd5Fingerprint(e.FingerPrint);
                algorithm = e.HostKeyName;
                // Always reject trust so we abort cleanly right after capturing the server's public host key.
                e.CanTrust = false;
            };

            try
            {
                await client.ConnectAsync(timeoutCts.Token);
            }
            catch (Exception) when (!string.IsNullOrWhiteSpace(sha256))
            {
                // Expected: ConnectAsync throws after HostKeyReceived sets e.CanTrust = false.
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result.AddErrorMessage("Timed out connecting to SFTP server. Check application logs for details.");
            return result;
        }
        catch (Exception ex) when (string.IsNullOrWhiteSpace(sha256))
        {
            logger.LogWarning(ex, "Failed to probe SFTP host key fingerprint for supplier {SupplierId} ({Host}:{Port}).", supplier.Id, host, port);
            result.AddErrorMessage("Could not connect to SFTP server or retrieve host key fingerprint. Check application logs for details.");
            return result;
        }

        if (string.IsNullOrWhiteSpace(sha256))
        {
            result.AddErrorMessage($"SFTP server '{host}:{port}' did not present a host key fingerprint.");
            return result;
        }

        result.ResultObject = new ProbeSftpFingerprintResultDto
        {
            SupplierId = supplier.Id,
            Host = host,
            Port = port,
            Sha256Fingerprint = sha256,
            Md5Fingerprint = md5 ?? string.Empty,
            KeyAlgorithm = algorithm ?? string.Empty,
        };
        return result;
    }

    public async Task<CrudResult<bool>> FixSupplierSftpHostFingerprintAsync(
        FixSupplierSftpHostKeyDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<bool>();
        if (request == null || request.SupplierId == Guid.Empty)
        {
            result.AddErrorMessage("Supplier ID is required.");
            return result;
        }

        var fingerprint = request.HostFingerprint?.Trim();
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            result.AddErrorMessage("A valid SHA256: or MD5: host key fingerprint is required.");
            return result;
        }

        if (!IsValidFingerprintSyntax(fingerprint))
        {
            result.AddErrorMessage("Host fingerprint must be in 'SHA256:<base64>' or 'MD5:<hex>' format.");
            return result;
        }

        using var scope = efCoreScopeProvider.CreateScope();
        var updated = await scope.ExecuteWriteWithContextAsync(async db =>
        {
            var supplier = await db.Suppliers.FirstOrDefaultAsync(s => s.Id == request.SupplierId, ct);
            if (supplier == null)
            {
                return false;
            }

            if (supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var rawProfile))
            {
                var profile = SupplierDirectProfile.FromJson(rawProfile?.UnwrapJsonElement()?.ToString());
                if (profile != null)
                {
                    var existingFtp = profile.FtpSettings ?? new FtpDeliverySettings { UseSftp = true };
                    var updatedProfile = profile with
                    {
                        FtpSettings = existingFtp with { HostFingerprint = fingerprint },
                    };
                    supplier.ExtendedData[SupplierDirectExtendedDataKeys.Profile] = updatedProfile.ToJson();
                }
            }

            if (supplier.ExtendedData.ContainsKey(SupplierDirectExtendedDataKeys.SftpHostFingerprint) ||
                !supplier.ExtendedData.ContainsKey(SupplierDirectExtendedDataKeys.Profile))
            {
                supplier.ExtendedData[SupplierDirectExtendedDataKeys.SftpHostFingerprint] = fingerprint;
            }

            supplier.DateUpdated = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return true;
        });
        scope.Complete();

        if (!updated)
        {
            result.AddErrorMessage("Supplier was not found.");
            return result;
        }

        logger.LogInformation("Pinned SFTP HostFingerprint for supplier {SupplierId} via Upgrade Assistant.", request.SupplierId);
        result.ResultObject = true;
        return result;
    }

    public GenerateDownloadSecretResultDto GenerateDownloadTokenSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(48);
        var secret = Convert.ToBase64String(bytes)
            .Replace('+', '-')
            .Replace('/', '_')
            .TrimEnd('=');

        return new GenerateDownloadSecretResultDto
        {
            Secret = secret,
            EnvironmentVariableName = "Merchello__DownloadTokenSecret",
            UserSecretsCommand = $"dotnet user-secrets set \"Merchello:DownloadTokenSecret\" \"{secret}\"",
            AppSettingsSnippet = $"{{\n  \"Merchello\": {{\n    \"DownloadTokenSecret\": \"{secret}\"\n  }}\n}}",
        };
    }

    public async Task<CrudResult<UpgradeStatusDto>> CompleteUpgradeAsync(CancellationToken ct = default)
    {
        var result = new CrudResult<UpgradeStatusDto>();
        try
        {
            upgradeStateStore.MarkUpgradeCompleted();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The completion of the Merchello v1 -> v2 upgrade review was not saved.");
            result.AddErrorMessage("The upgrade could not be marked as completed, because the database did not save it. No invoice was cancelled. Check the database and the log, and then try again.");
            return result;
        }

        logger.LogInformation("Marked Merchello v1 -> v2 upgrade review as completed.");
        result.ResultObject = await GetStatusAsync(ct);
        return result;
    }

    public async Task<CrudResult<UpgradeStatusDto>> SetDismissedAsync(
        DismissUpgradeDto request,
        CancellationToken ct = default)
    {
        var result = new CrudResult<UpgradeStatusDto>();
        upgradeStateStore.SetUpgradeDismissed(request?.Dismissed ?? true);
        result.ResultObject = await GetStatusAsync(ct);
        return result;
    }

    // =====================================================
    // Audit Check Builders
    // =====================================================

    private static UpgradeCheckItemDto BuildUserGroupsCheck(List<UpgradeUserGroupDto> groupsNeedingAccess)
    {
        if (groupsNeedingAccess.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "user-groups-access",
                Category = "permissions",
                Title = "Backoffice & SignalR Section Permissions",
                Description = "All Content user groups either already have Merchello section access or only Administrators manage the store.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#1-backoffice-signalr-authorization-policy",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "user-groups-access",
            Category = "permissions",
            Title = "Non-Admin User Groups Need Merchello Section Access",
            Description = $"v2 enforces a dedicated SectionAccessMerchello policy instead of SectionAccessContent. {groupsNeedingAccess.Count} Content user group(s) will receive 403 Forbidden in Merchello until granted access.",
            Severity = "warning",
            Status = "action_required",
            CanAutoFix = true,
            AutoFixAction = "grant-user-groups",
            AffectedCount = groupsNeedingAccess.Count,
            AffectedItems = groupsNeedingAccess.Select(g => new UpgradeAffectedItemDto
            {
                Id = g.Key.ToString(),
                Name = g.Name,
                Detail = $"Alias '{g.Alias}' has Content access but lacks Merchello section access.",
            }).ToList(),
            GuidanceSteps =
            [
                "Select any user groups below that should continue managing Merchello in v2.",
                "Pick a granular permission preset (Full Access, Store Manager, Catalog Editor, Order Fulfilment, or Read-Only).",
                "Click Grant Selected Access to update Umbraco User Groups immediately.",
            ],
            DocAnchor = "#1-backoffice-signalr-authorization-policy",
        };
    }

    private static UpgradeCheckItemDto BuildStoreModeCheck(bool isSimpleMode, int warehouseCount, int supplierCount, int productCount)
    {
        var modeLabel = isSimpleMode ? "Simple Mode" : "Enterprise (Advanced) Mode";
        return new UpgradeCheckItemDto
        {
            Key = "store-mode-review",
            Category = "permissions",
            Title = $"Store Mode: {modeLabel}",
            Description = isSimpleMode
                ? $"Running in Simple Mode ({productCount} products, {warehouseCount} warehouse). You can switch to Enterprise Mode anytime in Merchello > Settings."
                : $"Preserved in Enterprise (Advanced) Mode ({productCount} products, {warehouseCount} warehouse(s), {supplierCount} supplier(s)) so Warehouses, Suppliers, and Fulfilment Providers stay visible.",
            Severity = "passed",
            Status = "passed",
            ActionLabel = "Store Settings",
            ActionTarget = "settings",
            DocAnchor = "#4-store-mode-simple-vs-advanced",
        };
    }

    private static UpgradeCheckItemDto BuildAppSettingsMigrationCheck(UpgradeSettingsMigrationSummaryDto summary)
    {
        if (summary.LingeringAppSettingsKeys.Count == 0 && summary.HasPersistedStoreRow)
        {
            return new UpgradeCheckItemDto
            {
                Key = "appsettings-migration",
                Category = "settings",
                Title = "Store Settings Ownership (Merchello > Settings)",
                Description = "Store settings are persisted in the database and no redundant merchant keys remain in appsettings.json.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        if (!summary.HasPersistedStoreRow && summary.LingeringAppSettingsKeys.Count > 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "appsettings-migration",
                Category = "settings",
                Title = "Import v1 Store Settings from appsettings.json",
                Description = $"Found {summary.LingeringAppSettingsKeys.Count} merchant setting key(s) in appsettings.json that have not yet been persisted to Backoffice Store Settings (MerchelloStore).",
                Severity = "warning",
                Status = "action_required",
                CanAutoFix = true,
                AutoFixAction = "import-appsettings",
                AffectedCount = summary.LingeringAppSettingsKeys.Count,
                AffectedItems = summary.LingeringAppSettingsKeys.Select(k => new UpgradeAffectedItemDto
                {
                    Id = k,
                    Name = k,
                    Detail = summary.PreviewValues.TryGetValue(k, out var val) ? $"Current value: {val}" : "Configured in appsettings.json",
                }).ToList(),
                GuidanceSteps =
                [
                    "Click 'Import to Backoffice Settings' to persist your existing v1 values into the database.",
                    "After importing, remove the listed merchant keys from appsettings.json so there is one source of truth.",
                ],
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        if (summary.LingeringAppSettingsKeys.Count > 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "appsettings-migration",
                Category = "settings",
                Title = "Redundant Merchant Keys Remain in appsettings.json",
                Description = $"Backoffice Store Settings exist in the database, so {summary.LingeringAppSettingsKeys.Count} merchant key(s) in appsettings.json are now ignored.",
                Severity = "warning",
                Status = "manual_review",
                CanAutoFix = false,
                AffectedCount = summary.LingeringAppSettingsKeys.Count,
                AffectedItems = summary.LingeringAppSettingsKeys.Select(k => new UpgradeAffectedItemDto
                {
                    Id = k,
                    Name = k,
                    Detail = summary.PreviewValues.TryGetValue(k, out var val) ? $"Ignored appsettings value: {val}" : "Ignored in favor of Backoffice settings",
                }).ToList(),
                GuidanceSteps =
                [
                    "Remove these merchant keys from appsettings.json and keep only infrastructure/routing/secret keys.",
                    "Manage store name, currency, branding, email theme, and reminder schedules under Merchello > Settings.",
                ],
                ActionLabel = "Open Store Settings",
                ActionTarget = "settings",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "appsettings-migration",
            Category = "settings",
            Title = "Store Settings Ownership (Merchello > Settings)",
            Description = "No conflicting merchant keys detected in appsettings.json.",
            Severity = "passed",
            Status = "passed",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildPlaintextSecretsCheck(UpgradePlaintextSecretsSummaryDto summary)
    {
        if (summary.TotalPlaintextCount == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "plaintext-secrets",
                Category = "settings",
                Title = "Secrets Encrypted at Rest (Data Protection)",
                Description = "All stored provider configurations, webhook credentials, supplier FTP passwords, and UCP signing keys are encrypted.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        var items = new List<UpgradeAffectedItemDto>();
        foreach (var name in summary.ProviderNames)
        {
            items.Add(new UpgradeAffectedItemDto { Id = $"provider:{name}", Name = name, Detail = "Provider configuration JSON is still stored in plaintext." });
        }

        foreach (var name in summary.WebhookNames)
        {
            items.Add(new UpgradeAffectedItemDto { Id = $"webhook:{name}", Name = name, Detail = "Webhook secret/auth credential is still stored in plaintext." });
        }

        foreach (var name in summary.SupplierNames)
        {
            items.Add(new UpgradeAffectedItemDto { Id = $"supplier:{name}", Name = name, Detail = "Supplier Direct FTP/SFTP password is still stored in plaintext." });
        }

        if (summary.SigningKeyCount > 0)
        {
            items.Add(new UpgradeAffectedItemDto
            {
                Id = "ucp-signing-keys",
                Name = $"{summary.SigningKeyCount} UCP Signing Key(s)",
                Detail = "Private key PEM is still stored in plaintext.",
            });
        }

        return new UpgradeCheckItemDto
        {
            Key = "plaintext-secrets",
            Category = "settings",
            Title = "Encrypt Legacy v1 Plaintext Secrets",
            Description = $"Found {summary.TotalPlaintextCount} legacy plaintext secret record(s) from v1.x. v2 encrypts them with ASP.NET Core Data Protection (dp::v1::) on save.",
            Severity = "warning",
            Status = "action_required",
            CanAutoFix = summary.DataProtectionAvailable,
            AutoFixAction = "encrypt-secrets",
            AffectedCount = summary.TotalPlaintextCount,
            AffectedItems = items,
            GuidanceSteps =
            [
                "Click 'Encrypt All Secrets Now' to protect all legacy credentials immediately without changing their values.",
                "If hosting on multiple servers or containers, ensure ASP.NET Core Data Protection keys are persisted to shared storage first.",
            ],
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildUnreadableStateCheck() => new()
    {
        Key = "legacy-unpaid-invoices",
        Category = "settings",
        Title = "Upgrade Status Cannot Be Read",
        Description = "Merchello could not read from the database whether this site was upgraded from v1. As a precaution, automatic expiration of unpaid invoices is paused. Nothing was changed and no invoice was cancelled.",
        Severity = "warning",
        Status = "action_required",
        GuidanceSteps =
        [
            "Check that the database is running and that the site can read it.",
            "Restart the site if the message stays. The pause ends by itself when the status can be read again.",
            "Look at the log for \"Could not read\" and the error with it.",
        ],
        DocAnchor = "#step-by-step-upgrade-checklist-v10x-v200",
    };

    private static UpgradeCheckItemDto BuildLegacyUnpaidInvoicesCheck(
        UpgradeLegacyUnpaidInvoicesSummaryDto summary,
        bool upgradeStillPending)
    {
        if (summary.Count == 0 && !summary.IsJobPaused)
        {
            return new UpgradeCheckItemDto
            {
                Key = "legacy-unpaid-invoices",
                Category = "settings",
                Title = "Unpaid Checkout Invoice Expiration",
                Description = "No legacy unpaid checkout invoices are at risk of unexpected auto-cancellation.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#step-by-step-upgrade-checklist-v10x-v200",
            };
        }

        if (summary.Count == 0 && summary.IsJobPaused)
        {
            return new UpgradeCheckItemDto
            {
                Key = "legacy-unpaid-invoices",
                Category = "settings",
                Title = "Resume Unpaid Invoice Expiration Job",
                Description = "0 legacy unpaid checkout invoices were found. UnpaidInvoiceExpirationJob was paused during upgrade detection and is safe to resume.",
                Severity = "info",
                Status = "action_required",
                CanAutoFix = true,
                AutoFixAction = "handle-unpaid-invoices",
                GuidanceSteps =
                [
                    "Click 'Resume Job' (or finish the Upgrade Assistant) to enable automatic expiration of future abandoned checkout invoices.",
                ],
                DocAnchor = "#step-by-step-upgrade-checklist-v10x-v200",
            };
        }

        var severity = summary.IsJobPaused || upgradeStillPending ? "blocker" : "warning";
        return new UpgradeCheckItemDto
        {
            Key = "legacy-unpaid-invoices",
            Category = "settings",
            Title = $"{summary.Count} Legacy Unpaid Checkout Invoice(s) Detected",
            Description = summary.IsJobPaused
                ? $"v2 enables UnpaidInvoiceExpirationJob ({summary.ConfiguredExpirationHours}h) by default. Merchello paused it automatically so {summary.Count} pre-upgrade unpaid invoice(s) aren't cancelled before you decide."
                : $"Found {summary.Count} unpaid checkout invoice(s) without a PurchaseOrder or NotificationsPublished marker that match automatic expiration rules.",
            Severity = severity,
            Status = "action_required",
            CanAutoFix = true,
            AutoFixAction = "handle-unpaid-invoices",
            AffectedCount = summary.Count,
            AffectedItems = summary.SampleInvoiceNumbers.Select(n => new UpgradeAffectedItemDto
            {
                Id = n,
                Name = n,
                Detail = "Legacy unpaid checkout invoice without payment or PO.",
            }).ToList(),
            GuidanceSteps =
            [
                "Choose 'Protect Legacy Invoices & Resume Job' to keep these existing invoices open while enabling auto-cleanup for future v2 orders.",
                "Or choose 'Allow Auto-Expiration' if these are stale abandoned payment attempts whose reserved stock should be released.",
            ],
            DocAnchor = "#step-by-step-upgrade-checklist-v10x-v200",
        };
    }

    private static UpgradeCheckItemDto BuildDownloadTokenSecretCheck(bool hasDigitalProducts, string? secret)
    {
        var isValid = !string.IsNullOrWhiteSpace(secret) && secret.Length >= MinDownloadSecretLength;
        if (!hasDigitalProducts || isValid)
        {
            return new UpgradeCheckItemDto
            {
                Key = "download-token-secret",
                Category = "security",
                Title = "Digital Product Download Signing Secret",
                Description = hasDigitalProducts
                    ? "Merchello:DownloadTokenSecret is configured with at least 32 characters."
                    : "No digital products exist in your catalog; DownloadTokenSecret is not currently required.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "download-token-secret",
            Category = "security",
            Title = "Missing Digital Download Signing Secret (Fail-Closed)",
            Description = $"Digital products exist in your catalog, but Merchello:DownloadTokenSecret is unset or shorter than {MinDownloadSecretLength} characters. v2 fails closed and throws when generating download links.",
            Severity = "blocker",
            Status = "action_required",
            CanAutoFix = false,
            AutoFixAction = "generate-download-secret",
            AffectedCount = 1,
            GuidanceSteps =
            [
                "Click 'Generate Secure Secret' below to create a 64-character cryptographic secret.",
                "Store it in Environment Variables (Merchello__DownloadTokenSecret), Azure Key Vault, or dotnet user-secrets (never commit secrets to Git).",
                "Restart the application and re-run the audit to confirm this check passes.",
            ],
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildWorldPayCheck(bool missingWebhookSecret)
    {
        if (!missingWebhookSecret)
        {
            return new UpgradeCheckItemDto
            {
                Key = "worldpay-webhook-secret",
                Category = "security",
                Title = "WorldPay Webhook Authentication",
                Description = "WorldPay is either not enabled or already has a webhookSecret configured.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "worldpay-webhook-secret",
            Category = "security",
            Title = "WorldPay Enabled Without webhookSecret",
            Description = "v2 fails closed on incoming WorldPay webhooks when webhookSecret is empty, rejecting payment notifications.",
            Severity = "blocker",
            Status = "action_required",
            CanAutoFix = true,
            AutoFixAction = "fix-worldpay-secret",
            AffectedCount = 1,
            GuidanceSteps =
            [
                "Copy your WorldPay webhook secret from the WorldPay merchant portal.",
                "Enter it below and click 'Save WorldPay Secret' (stored encrypted via Data Protection).",
            ],
            ActionLabel = "Payment Providers",
            ActionTarget = "providers-payments",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildPaymentTestModeKeysCheck(List<UpgradeAffectedItemDto> mismatches)
    {
        if (mismatches.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "payment-test-mode-keys",
                Category = "security",
                Title = "Payment Provider Test/Live Key Consistency",
                Description = "Enabled Stripe and Mollie API keys match their Test Mode toggles.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "payment-test-mode-keys",
            Category = "security",
            Title = "Payment Provider Key / Mode Mismatch Detected",
            Description = "v2 blocks saving mismatched Stripe or Mollie live/test keys against IsTestMode. Existing v1 credentials are mismatched.",
            Severity = "blocker",
            Status = "manual_review",
            CanAutoFix = false,
            AffectedCount = mismatches.Count,
            AffectedItems = mismatches,
            GuidanceSteps =
            [
                "Open Payment Providers and verify each flagged provider's Test Mode toggle matches its API keys.",
            ],
            ActionLabel = "Open Payment Providers",
            ActionTarget = "providers-payments",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildBraintreeCurrencyCheck(UpgradeProviderFixSummaryDto providerFixes)
    {
        if (!providerFixes.BraintreeNeedsCurrencyMapping)
        {
            return new UpgradeCheckItemDto
            {
                Key = "braintree-currency-mapping",
                Category = "security",
                Title = "Braintree Multi-Currency Merchant Accounts",
                Description = "Braintree is either not enabled, single-currency, or already has currency merchant account mappings.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "braintree-currency-mapping",
            Category = "security",
            Title = "Braintree Multi-Currency Mapping Required",
            Description = $"Braintree is enabled and your store has orders in non-default currencies ({string.Join(", ", providerFixes.BraintreeObservedCurrencies)}), but merchantAccountIdsByCurrency is empty. v2 now rejects unmapped currencies with unsupported_currency.",
            Severity = "warning",
            Status = "manual_review",
            CanAutoFix = false,
            AffectedCount = providerFixes.BraintreeObservedCurrencies.Count,
            AffectedItems = providerFixes.BraintreeObservedCurrencies.Select(c => new UpgradeAffectedItemDto
            {
                Id = c,
                Name = c,
                Detail = $"Configure a Braintree Merchant Account ID for {c}.",
            }).ToList(),
            GuidanceSteps =
            [
                "Open Merchello > Providers > Payments > Braintree.",
                "Map each non-default currency to its Braintree Merchant Account ID in merchantAccountIdsByCurrency.",
            ],
            ActionLabel = "Configure Braintree",
            ActionTarget = "providers-payments",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildSupplierSftpCheck(List<UpgradeSftpSupplierItemDto> missingSuppliers)
    {
        if (missingSuppliers.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "supplier-sftp-fingerprint",
                Category = "security",
                Title = "Supplier Direct SFTP Host Key Verification",
                Description = "All Supplier Direct SFTP profiles have pinned host key fingerprints (or no SFTP suppliers are configured).",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "supplier-sftp-fingerprint",
            Category = "security",
            Title = $"{missingSuppliers.Count} SFTP Supplier(s) Missing HostFingerprint",
            Description = "v2 fails closed on SFTP connections without a pinned SHA-256 or MD5 HostFingerprint to prevent MITM attacks.",
            Severity = "blocker",
            Status = "action_required",
            CanAutoFix = true,
            AutoFixAction = "fix-sftp-fingerprint",
            AffectedCount = missingSuppliers.Count,
            AffectedItems = missingSuppliers.Select(s => new UpgradeAffectedItemDto
            {
                Id = s.SupplierId.ToString(),
                Name = s.SupplierName,
                Detail = $"SFTP host {s.Host}:{s.Port} has no HostFingerprint configured.",
                EditPath = $"section/merchello/workspace/merchello-suppliers/edit/suppliers/{s.SupplierId}",
            }).ToList(),
            GuidanceSteps =
            [
                "Click 'Fetch Fingerprint' next to each supplier to inspect the server's SSH host key without authenticating.",
                "Verify the SHA-256 fingerprint matches your supplier's documented key, then click 'Pin Fingerprint'.",
            ],
            ActionLabel = "Open Suppliers",
            ActionTarget = "suppliers",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildOutboundWebhooksCheck(List<WebhookProjection> webhooks)
    {
        var flagged = new List<UpgradeAffectedItemDto>();

        foreach (var sub in webhooks.Where(w => w.IsActive))
        {
            var issues = new List<string>();
            if (!UrlSecurityValidator.TryValidatePublicHttpUrl(sub.TargetUrl, requireHttps: false, out var uri, out var error))
            {
                issues.Add($"Blocked by SSRF protection: {error}");
            }
            else if (uri != null && string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                issues.Add("Uses plain http:// — v2 disables auto-redirects (AllowAutoRedirect = false), so HTTP->HTTPS 301/302 redirects will fail.");
            }

            if (sub.Format == WebhookFormat.FormUrlEncoded)
            {
                issues.Add("Uses FormUrlEncoded — v2 computes HMAC signatures over the serialized form body rather than raw JSON.");
            }

            if (!WebhookFilterExpressionEvaluator.TryParse(sub.FilterExpression, out _, out var filterError))
            {
                issues.Add($"Filter expression cannot be parsed ({filterError}) — v2 evaluates filters on every dispatch, so this subscription's events are logged as failed deliveries instead of being sent until the filter is fixed or cleared.");
            }

            if (issues.Count > 0)
            {
                flagged.Add(new UpgradeAffectedItemDto
                {
                    Id = sub.Id.ToString(),
                    Name = string.IsNullOrWhiteSpace(sub.Name) ? sub.TargetUrl : sub.Name,
                    Detail = string.Join(" ", issues),
                    EditPath = $"section/merchello/workspace/merchello-webhooks/edit/webhooks/{sub.Id}",
                });
            }
        }

        if (flagged.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "outbound-webhooks-ssrf",
                Category = "security",
                Title = "Outbound Webhooks (SSRF, Redirects & HMAC Signing)",
                Description = "All active webhook subscriptions use public HTTPS endpoints and JSON payloads.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "outbound-webhooks-ssrf",
            Category = "security",
            Title = $"{flagged.Count} Webhook Subscription(s) Affected by v2 Hardening",
            Description = "v2 blocks loopback/private/local IPs, disables HTTP 301/302 auto-redirects, signs FormUrlEncoded webhooks over the form body, and evaluates filter expressions on every dispatch.",
            Severity = "warning",
            Status = "manual_review",
            CanAutoFix = false,
            AffectedCount = flagged.Count,
            AffectedItems = flagged,
            GuidanceSteps =
            [
                "Update any http:// webhook URL to its final https:// destination (no redirects).",
                "Replace localhost/private LAN webhook targets with public HTTPS endpoints.",
                "If using FormUrlEncoded webhooks, verify the receiver computes HMAC over the exact form-encoded body.",
                "Fix or clear filter expressions that no longer parse (syntax: path == 'value' clauses joined with &&).",
            ],
            ActionLabel = "Open Webhooks",
            ActionTarget = "webhooks",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildDataProtectionCheck(
        bool isDevelopment,
        bool hasPersistentKeys,
        string? summary)
    {
        if (hasPersistentKeys)
        {
            return new UpgradeCheckItemDto
            {
                Key = "data-protection-keys",
                Category = "security",
                Title = "ASP.NET Core Data Protection Key Persistence",
                Description = summary ?? "Data Protection key storage is configured.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "data-protection-keys",
            Category = "security",
            Title = isDevelopment
                ? "Configure Shared Data Protection Keys Before Multi-Node Production"
                : "Verify Persistent Data Protection Key Storage",
            Description = "v2 encrypts provider secrets, webhook credentials, supplier FTP passwords, UCP signing keys, and checkout confirmation cookies with ASP.NET Core Data Protection. Ephemeral container/slot keys will break decryption after restarts.",
            Severity = isDevelopment ? "info" : "warning",
            Status = isDevelopment ? "passed" : "manual_review",
            GuidanceSteps =
            [
                "In Program.cs, call builder.Services.AddDataProtection().PersistKeysToFileSystem(...) / PersistKeysToAzureBlobStorage(...) / PersistKeysToDbContext<...>() for containers or load-balanced hosting.",
            ],
            CodeSnippet = "builder.Services.AddDataProtection()\n    .SetApplicationName(\"MyStore\")\n    .PersistKeysToFileSystem(new DirectoryInfo(\"/var/keys\"));",
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private static UpgradeCheckItemDto BuildCustomCheckoutViewsCheck(
        bool hasCustomCheckoutViews,
        List<UpgradeAffectedItemDto> findings)
    {
        if (!hasCustomCheckoutViews)
        {
            return new UpgradeCheckItemDto
            {
                Key = "custom-checkout-views",
                Category = "views",
                Title = "Checkout Frontend (Light-DOM Lit Upgrade)",
                Description = "No custom ~/Views/Checkout overrides detected. Your store uses Merchello's built-in checkout and upgraded from Alpine.js to self-hosted Light-DOM Lit automatically.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit",
            };
        }

        if (findings.Count > 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "custom-checkout-views",
                Category = "views",
                Title = $"Custom Checkout Views Need v2 Light-DOM Lit Migration ({findings.Count} finding(s))",
                Description = "v2 replaced Alpine.js and CDN import maps with self-hosted Light-DOM Lit (/App_Plugins/Merchello/js/checkout/checkout-app.js). Detected v1 patterns in your ~/Views/Checkout/ overrides.",
                Severity = "blocker",
                Status = "manual_review",
                CanAutoFix = false,
                AffectedCount = findings.Count,
                AffectedItems = findings,
                GuidanceSteps =
                [
                    "Delete unused or obsolete overrides (especially _AddressForm.cshtml and _ExpressCheckout.cshtml) so Merchello's embedded RCL views take over automatically.",
                    "In custom _Layout.cshtml, load /App_Plugins/Merchello/js/checkout/checkout-app.js and define --color-primary-rgb, --color-accent-rgb, and --color-error-rgb in :root.",
                    "In SinglePage.cshtml, render <merchello-checkout data-script-id=\"checkout-initial-data\"> and use data-checkout-slot attributes for custom Razor markup.",
                    "Update _OrderSummary.cshtml if overridden: it now renders confirmation-only (ViewData[\"Confirmation\"] as OrderConfirmationDto).",
                ],
                CodeSnippet = "<merchello-checkout data-script-id=\"checkout-initial-data\">\n  <div data-checkout-slot=\"before-contact\">\n    <!-- Custom Razor content -->\n  </div>\n</merchello-checkout>",
                DocAnchor = "#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "custom-checkout-views",
            Category = "views",
            Title = "Custom ~/Views/Checkout Overrides Detected (Verify Manually)",
            Description = "Custom files exist under ~/Views/Checkout/ without obvious Alpine.js markers. Smoke-test /checkout and remove any overrides you no longer need.",
            Severity = "warning",
            Status = "manual_review",
            CanAutoFix = false,
            GuidanceSteps =
            [
                "Verify /checkout, /checkout/return, and /checkout/confirmation render cleanly in your browser.",
                "Delete any unmodified copied views from ~/Views/Checkout/ so you automatically receive future RCL updates.",
            ],
            DocAnchor = "#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit",
        };
    }

    private UpgradeCheckItemDto BuildCustomPaymentAdaptersCheck(List<UpgradeAffectedItemDto> jsFindings)
    {
        var items = new List<UpgradeAffectedItemDto>(jsFindings);
        try
        {
            var merchelloCoreAssembly = typeof(UpgradeAssistantService).Assembly;
            var customProviders = extensionManager.GetInstances<IPaymentProvider>(useCaching: true)
                .Where(p => p != null && p.GetType().Assembly != merchelloCoreAssembly)
                .ToList();

            foreach (var provider in customProviders)
            {
                items.Add(new UpgradeAffectedItemDto
                {
                    Id = $"custom-provider:{provider!.Metadata.Alias}",
                    Name = $"{provider.Metadata.DisplayName} ({provider.GetType().Name})",
                    Detail = $"Custom payment provider from assembly '{provider.GetType().Assembly.GetName().Name}'. Verify its JS adapter registers on window.MerchelloPaymentAdapters (not adapter-interface.js or Alpine.store).",
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Skipped custom IPaymentProvider discovery during upgrade audit.");
        }

        if (items.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "custom-payment-adapters",
                Category = "views",
                Title = "Checkout Payment Adapters & Client JS Globals",
                Description = "No custom payment providers or legacy v1 checkout JS references (adapter-interface.js, MerchelloSinglePageAnalytics, Alpine.store) were detected.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit",
            };
        }

        var hasJsBreak = jsFindings.Count > 0;
        return new UpgradeCheckItemDto
        {
            Key = "custom-payment-adapters",
            Category = "views",
            Title = hasJsBreak
                ? $"Legacy v1 Checkout JS References Detected ({items.Count})"
                : $"Custom Payment Provider(s) Detected ({items.Count})",
            Description = "v2 removed 22 legacy checkout JS modules, window.MerchelloSinglePageAnalytics, and legacy MerchelloPayment orchestration methods.",
            Severity = hasJsBreak ? "blocker" : "warning",
            Status = "manual_review",
            AffectedCount = items.Count,
            AffectedItems = items,
            GuidanceSteps =
            [
                "Register custom payment adapters via window.MerchelloPaymentAdapters['alias'] = ... or window.MerchelloCheckout.registerAdapter(...).",
                "Replace window.MerchelloSinglePageAnalytics with window.MerchelloCheckout.on(eventName, handler).",
                "Update any MerchelloPayment.safeRedirect(url, fallback) calls to pass an options object: safeRedirect(url, { fallback }).",
            ],
            CodeSnippet = "window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};\nwindow.MerchelloPaymentAdapters['my-provider'] = { mount(ctx) { /* ... */ } };",
            DocAnchor = "#2-checkout-frontend-rewrite-alpinejs-removed-light-dom-lit",
        };
    }

    private static UpgradeCheckItemDto BuildCustomEmailViewsCheck(
        bool hasCustomEmailViews,
        List<UpgradeAffectedItemDto> findings)
    {
        if (!hasCustomEmailViews || findings.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "custom-email-views",
                Category = "views",
                Title = "Email Template Isolation (~/Views/Emails/*)",
                Description = hasCustomEmailViews
                    ? "Custom ~/Views/Emails/ templates detected with no unsafe Context.Request / TempData usage."
                    : "No custom ~/Views/Emails/ template overrides detected.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#3-fail-closed-security-operational-hardening",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "custom-email-views",
            Category = "views",
            Title = $"Custom Email Templates Reference Active Request State ({findings.Count})",
            Description = "v2 renders email views in an isolated DefaultHttpContext. References to Context.Request, cookies, or TempData will be empty.",
            Severity = "warning",
            Status = "manual_review",
            AffectedCount = findings.Count,
            AffectedItems = findings,
            GuidanceSteps =
            [
                "Replace Context.Request.Host / Scheme with Store.WebsiteUrl from the email view model.",
                "Remove TempData and request cookie reads from Razor email templates.",
            ],
            DocAnchor = "#3-fail-closed-security-operational-hardening",
        };
    }

    private UpgradeCheckItemDto BuildCustomOrderGroupingCheck()
    {
        var customStrategies = new List<UpgradeAffectedItemDto>();
        try
        {
            var merchelloCoreAssembly = typeof(UpgradeAssistantService).Assembly;
            var instances = extensionManager.GetInstances<IOrderGroupingStrategy>(useCaching: true)
                .Where(s => s != null &&
                            s.GetType() != typeof(DefaultOrderGroupingStrategy) &&
                            s.GetType().Assembly != merchelloCoreAssembly)
                .ToList();

            foreach (var strategy in instances)
            {
                customStrategies.Add(new UpgradeAffectedItemDto
                {
                    Id = strategy!.GetType().FullName ?? strategy.GetType().Name,
                    Name = strategy.GetType().Name,
                    Detail = $"Custom IOrderGroupingStrategy in '{strategy.GetType().Assembly.GetName().Name}'. Verify it does not duplicate OrderGroupingModifyingNotification / OrderGroupingNotification.",
                });
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Skipped custom IOrderGroupingStrategy discovery during upgrade audit.");
        }

        if (customStrategies.Count == 0)
        {
            return new UpgradeCheckItemDto
            {
                Key = "custom-order-grouping",
                Category = "views",
                Title = "Order Grouping Strategy Notifications",
                Description = "Using Merchello's built-in order grouping strategy.",
                Severity = "passed",
                Status = "passed",
                DocAnchor = "#6-c-public-api-interfaces-behavioral-changes",
            };
        }

        return new UpgradeCheckItemDto
        {
            Key = "custom-order-grouping",
            Category = "views",
            Title = $"Custom Order Grouping Strategy Detected ({customStrategies.Count})",
            Description = "v2 publishes OrderGroupingModifyingNotification and OrderGroupingNotification centrally from ShippingService and CheckoutService.",
            Severity = "warning",
            Status = "manual_review",
            AffectedCount = customStrategies.Count,
            AffectedItems = customStrategies,
            GuidanceSteps =
            [
                "Remove manual publication of OrderGroupingModifyingNotification and OrderGroupingNotification inside your custom IOrderGroupingStrategy so handlers don't fire twice.",
            ],
            DocAnchor = "#6-c-public-api-interfaces-behavioral-changes",
        };
    }

    // =====================================================
    // Internal Inspection & Helpers
    // =====================================================

    private UpgradeProviderFixSummaryDto InspectProviders(
        List<PaymentProviderSetting> paymentSettings,
        List<SupplierProjection> suppliers,
        List<string> invoiceCurrencies,
        string storeCurrencyCode,
        out List<UpgradeAffectedItemDto> testModeMismatchDetails)
    {
        testModeMismatchDetails = [];
        var worldPayMissingSecret = false;
        var testModeMismatchedNames = new List<string>();
        var braintreeNeedsMapping = false;
        var braintreeNonDefaultCurrencies = new List<string>();

        foreach (var setting in paymentSettings.Where(s => s.IsEnabled))
        {
            var unprotectedJson = UnprotectSettingsJson(setting.SettingsJson);
            var dict = ParseSettingsDictionary(unprotectedJson);

            if (string.Equals(setting.ProviderKey, "worldpay", StringComparison.OrdinalIgnoreCase))
            {
                if (!dict.TryGetValue("webhookSecret", out var webhookSecret) || string.IsNullOrWhiteSpace(webhookSecret))
                {
                    worldPayMissingSecret = true;
                }
            }

            var mismatchError = PaymentProviderManager.ValidateTestModeKeyConsistency(
                setting.ProviderKey,
                setting.IsTestMode,
                unprotectedJson);
            if (!string.IsNullOrWhiteSpace(mismatchError))
            {
                var displayName = setting.DisplayName ?? setting.ProviderKey;
                testModeMismatchedNames.Add(displayName);
                testModeMismatchDetails.Add(new UpgradeAffectedItemDto
                {
                    Id = setting.Id.ToString(),
                    Name = displayName,
                    Detail = mismatchError,
                });
            }

            if (string.Equals(setting.ProviderKey, "braintree", StringComparison.OrdinalIgnoreCase))
            {
                var nonDefaultCurrencies = invoiceCurrencies
                    .Where(c => !string.Equals(c, storeCurrencyCode, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var hasCurrencyMap = dict.TryGetValue("merchantAccountIdsByCurrency", out var mapRaw) &&
                                     !string.IsNullOrWhiteSpace(mapRaw);

                if (nonDefaultCurrencies.Count > 0 && !hasCurrencyMap)
                {
                    braintreeNeedsMapping = true;
                    braintreeNonDefaultCurrencies = nonDefaultCurrencies;
                }
            }
        }

        var sftpMissing = new List<UpgradeSftpSupplierItemDto>();
        foreach (var supplier in suppliers)
        {
            if (TryResolveSftpEndpoint(supplier, out var host, out var port, out var fingerprint) &&
                string.IsNullOrWhiteSpace(fingerprint))
            {
                sftpMissing.Add(new UpgradeSftpSupplierItemDto
                {
                    SupplierId = supplier.Id,
                    SupplierName = supplier.Name,
                    Host = host,
                    Port = port,
                });
            }
        }

        return new UpgradeProviderFixSummaryDto
        {
            WorldPayMissingWebhookSecret = worldPayMissingSecret,
            TestModeMismatchedProviders = testModeMismatchedNames,
            BraintreeNeedsCurrencyMapping = braintreeNeedsMapping,
            BraintreeObservedCurrencies = braintreeNonDefaultCurrencies,
            SftpSuppliersMissingFingerprint = sftpMissing,
        };
    }

    private void ApplyAppSettingsOverridesOntoDto(Settings.Dtos.StoreConfigurationDto dto)
    {
        var merchello = merchelloOptions.CurrentValue;
        var checkout = checkoutOptions.CurrentValue;

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:StoreCurrencyCode"]))
        {
            dto.Store.StoreCurrencyCode = merchello.StoreCurrencyCode;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:DefaultShippingCountry"]))
        {
            dto.Store.DefaultShippingCountry = merchello.DefaultShippingCountry;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:InvoiceNumberPrefix"]))
        {
            dto.Store.InvoiceNumberPrefix = merchello.InvoiceNumberPrefix;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:DisplayPricesIncTax"]))
        {
            dto.Store.DisplayPricesIncTax = merchello.DisplayPricesIncTax;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:ShowStockLevels"]))
        {
            dto.Store.ShowStockLevels = merchello.ShowStockLevels;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:LowStockThreshold"]))
        {
            dto.Store.LowStockThreshold = merchello.LowStockThreshold;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Store:Name"]))
        {
            dto.Store.Name = merchello.Store.Name ?? string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Store:Email"]))
        {
            dto.Store.Email = merchello.Store.Email;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Store:Phone"]))
        {
            dto.Store.Phone = merchello.Store.Phone;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Store:WebsiteUrl"]))
        {
            dto.Store.WebsiteUrl = merchello.Store.WebsiteUrl;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Store:Address"]))
        {
            dto.Store.Address = merchello.Store.Address ?? string.Empty;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Checkout:PrimaryColor"]))
        {
            dto.Checkout.PrimaryColor = checkout.PrimaryColor;
        }

        if (!string.IsNullOrWhiteSpace(configuration["Merchello:Checkout:AccentColor"]))
        {
            dto.Checkout.AccentColor = checkout.AccentColor;
        }
    }

    private bool IsRealDataProtectionConfigured()
    {
        if (_settingsProtector is PassthroughProviderSettingsProtector)
        {
            return false;
        }

        try
        {
            var probe = _settingsProtector.Protect("merchello-dp-probe");
            return _settingsProtector.IsProtected(probe);
        }
        catch
        {
            return false;
        }
    }

    private bool HasPlaintextWebhookSecrets(WebhookProjection webhook)
    {
        if (!string.IsNullOrWhiteSpace(webhook.Secret) && !_settingsProtector.IsProtected(webhook.Secret))
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(webhook.AuthHeaderValue) && !_settingsProtector.IsProtected(webhook.AuthHeaderValue))
        {
            return true;
        }

        if (webhook.Headers is { Count: > 0 } &&
            webhook.Headers.Values.Any(v => !string.IsNullOrWhiteSpace(v) && !_settingsProtector.IsProtected(v)))
        {
            return true;
        }

        return false;
    }

    private bool HasPlaintextSupplierPassword(SupplierProjection supplier)
    {
        if (supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var rawProfile))
        {
            var profile = SupplierDirectProfile.FromJson(rawProfile?.UnwrapJsonElement()?.ToString());
            if (!string.IsNullOrWhiteSpace(profile?.FtpSettings?.Password) &&
                !_settingsProtector.IsProtected(profile.FtpSettings.Password))
            {
                return true;
            }
        }

        if (supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.FtpPassword, out var rawPassword))
        {
            var password = rawPassword?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(password) && !_settingsProtector.IsProtected(password))
            {
                return true;
            }
        }

        return false;
    }

    private bool ProtectSupplierSecrets(Dictionary<string, object> extendedData)
    {
        var changed = false;

        if (extendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var rawProfile))
        {
            var profile = SupplierDirectProfile.FromJson(rawProfile?.UnwrapJsonElement()?.ToString());
            if (!string.IsNullOrWhiteSpace(profile?.FtpSettings?.Password) &&
                !_settingsProtector.IsProtected(profile.FtpSettings.Password))
            {
                var updatedProfile = profile with
                {
                    FtpSettings = profile.FtpSettings with
                    {
                        Password = _settingsProtector.Protect(profile.FtpSettings.Password),
                    },
                };
                extendedData[SupplierDirectExtendedDataKeys.Profile] = updatedProfile.ToJson();
                changed = true;
            }
        }

        if (extendedData.TryGetValue(SupplierDirectExtendedDataKeys.FtpPassword, out var rawPassword))
        {
            var password = rawPassword?.UnwrapJsonElement()?.ToString();
            if (!string.IsNullOrWhiteSpace(password) && !_settingsProtector.IsProtected(password))
            {
                extendedData[SupplierDirectExtendedDataKeys.FtpPassword] = _settingsProtector.Protect(password);
                changed = true;
            }
        }

        return changed;
    }

    private string? UnprotectSettingsJson(string? rawSettingsJson)
    {
        if (string.IsNullOrWhiteSpace(rawSettingsJson))
        {
            return rawSettingsJson;
        }

        try
        {
            return _settingsProtector.IsProtected(rawSettingsJson)
                ? _settingsProtector.Unprotect(rawSettingsJson)
                : rawSettingsJson;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not decrypt provider settings JSON during upgrade audit.");
            return null;
        }
    }

    private bool TryUnprotectAndParseSettingsDictionary(
        string? rawSettingsJson,
        out Dictionary<string, string> settings,
        out string? errorMessage)
    {
        settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawSettingsJson))
        {
            return true;
        }

        string unprotected;
        try
        {
            unprotected = _settingsProtector.IsProtected(rawSettingsJson)
                ? _settingsProtector.Unprotect(rawSettingsJson)
                : rawSettingsJson;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not decrypt existing WorldPay provider settings JSON; aborting webhook secret update to protect existing credentials.");
            errorMessage = "Existing WorldPay credentials could not be decrypted with the current Data Protection keys. Re-enter your WorldPay credentials in Payment Providers so existing settings are not overwritten.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(unprotected))
        {
            return true;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(unprotected);
            if (parsed == null)
            {
                errorMessage = "Existing WorldPay settings JSON could not be parsed. Re-enter your WorldPay credentials in Payment Providers so existing settings are not overwritten.";
                return false;
            }

            settings = new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not parse existing WorldPay provider settings JSON; aborting webhook secret update to protect existing credentials.");
            errorMessage = "Existing WorldPay settings JSON is invalid and could not be parsed. Re-enter your WorldPay credentials in Payment Providers so existing settings are not overwritten.";
            return false;
        }
    }

    private Dictionary<string, string> ParseUnprotectedSettingsDictionary(string? rawSettingsJson) =>
        ParseSettingsDictionary(UnprotectSettingsJson(rawSettingsJson));

    private Dictionary<string, string> ParseSettingsDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return parsed != null
                ? new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not parse provider settings JSON during upgrade audit.");
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static bool TryResolveSftpEndpoint(
        SupplierProjection supplier,
        out string host,
        out int port,
        out string? fingerprint)
    {
        host = string.Empty;
        port = SupplierDirectProviderDefaults.DefaultSftpPort;
        fingerprint = null;

        SupplierDirectProfile? profile = null;
        if (supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.Profile, out var rawProfile))
        {
            profile = SupplierDirectProfile.FromJson(rawProfile?.UnwrapJsonElement()?.ToString());
        }

        var overrideMethod = supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.DeliveryMethod, out var rawMethod)
            ? rawMethod?.UnwrapJsonElement()?.ToString()
            : null;

        var isSftp = string.Equals(overrideMethod, "Sftp", StringComparison.OrdinalIgnoreCase) ||
                     (string.IsNullOrWhiteSpace(overrideMethod) &&
                      (profile?.DeliveryMethod == SupplierDirectDeliveryMethod.Sftp ||
                       (profile?.DeliveryMethod == SupplierDirectDeliveryMethod.Ftp && (profile.FtpSettings?.UseSftp ?? false))));

        if (!isSftp)
        {
            return false;
        }

        var overrideHost = supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.FtpHost, out var rawHost)
            ? rawHost?.UnwrapJsonElement()?.ToString()
            : null;

        host = !string.IsNullOrWhiteSpace(overrideHost)
            ? overrideHost.Trim()
            : profile?.FtpSettings?.Host?.Trim() ?? string.Empty;

        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        if (supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.FtpPort, out var rawPort))
        {
            var unwrappedPort = rawPort?.UnwrapJsonElement();
            if (unwrappedPort is int intPort && intPort > 0)
            {
                port = intPort;
            }
            else if (int.TryParse(unwrappedPort?.ToString(), out var parsedPort) && parsedPort > 0)
            {
                port = parsedPort;
            }
        }
        else if (profile?.FtpSettings?.Port is > 0)
        {
            port = profile.FtpSettings.Port.Value;
        }

        var overrideFingerprint = supplier.ExtendedData.TryGetValue(SupplierDirectExtendedDataKeys.SftpHostFingerprint, out var rawFp)
            ? rawFp?.UnwrapJsonElement()?.ToString()
            : null;

        fingerprint = !string.IsNullOrWhiteSpace(overrideFingerprint)
            ? overrideFingerprint.Trim()
            : profile?.FtpSettings?.HostFingerprint?.Trim();

        return true;
    }

    private static IQueryable<Invoice> QueryLegacyUnpaidCandidates(MerchelloDbContext db) =>
        db.Invoices
            .AsNoTracking()
            .Where(i => i.BasketId != null &&
                        !i.IsDeleted &&
                        !i.IsCancelled &&
                        (i.PurchaseOrder == null || i.PurchaseOrder == "") &&
                        !i.Payments!.Any() &&
                        !i.Orders!.Any(o =>
                            o.Status == OrderStatus.Shipped ||
                            o.Status == OrderStatus.PartiallyShipped ||
                            o.Status == OrderStatus.Completed));

    private static async Task<bool> HasAnyEligibleLegacyUnpaidInvoiceAsync(
        MerchelloDbContext db,
        CancellationToken ct)
    {
        var offset = 0;
        while (true)
        {
            var page = await QueryLegacyUnpaidCandidates(db)
                .OrderBy(i => i.DateCreated)
                .ThenBy(i => i.Id)
                .Skip(offset)
                .Take(LegacyUnpaidStatusProbePageSize)
                .Select(i => i.ExtendedData)
                .ToListAsync(ct);

            if (page.Count == 0)
            {
                return false;
            }

            if (page.Any(data => !data.ContainsKey(NotificationsPublishedKey)))
            {
                return true;
            }

            if (page.Count < LegacyUnpaidStatusProbePageSize)
            {
                return false;
            }

            offset += page.Count;
        }
    }

    private static string GetMerchelloAssemblyVersion() =>
        typeof(UpgradeAssistantService).Assembly.GetName().Version?.ToString(3) ?? "2.0.0";

    private static bool IsEligibleForUnpaidExpiration(LegacyUnpaidInvoiceProjection invoice) =>
        !invoice.ExtendedData.ContainsKey(NotificationsPublishedKey);

    private static bool IsValidFingerprintSyntax(string fingerprint)
    {
        var trimmed = fingerprint.Trim();
        if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            var b64 = trimmed["SHA256:".Length..].Trim();
            if (string.IsNullOrWhiteSpace(b64))
            {
                return false;
            }

            var padded = (b64.Length % 4) switch
            {
                2 => b64 + "==",
                3 => b64 + "=",
                _ => b64,
            };

            try
            {
                var bytes = Convert.FromBase64String(padded);
                return bytes.Length == 32;
            }
            catch (FormatException)
            {
                return false;
            }
        }

        var hexPart = trimmed.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase)
            ? trimmed["MD5:".Length..]
            : trimmed;
        var normalizedHex = hexPart.Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Trim();

        if (normalizedHex.Length != 32)
        {
            return false;
        }

        try
        {
            _ = Convert.FromHexString(normalizedHex);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed class LegacyUnpaidInvoiceProjection
    {
        public Guid Id { get; init; }
        public string InvoiceNumber { get; init; } = string.Empty;
        public DateTime DateCreated { get; init; }
        public decimal TotalInStoreCurrency { get; init; }
        public Dictionary<string, object> ExtendedData { get; init; } = [];
    }

    private sealed class ProviderConfigProjection
    {
        public Guid Id { get; init; }
        public string ProviderKey { get; init; } = string.Empty;
        public string? DisplayName { get; init; }
        public bool IsEnabled { get; init; }
        public string? SettingsJson { get; init; }
    }

    private sealed class WebhookProjection
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public string TargetUrl { get; init; } = string.Empty;
        public bool IsActive { get; init; }
        public WebhookFormat Format { get; init; }
        public string Secret { get; init; } = string.Empty;
        public string? AuthHeaderValue { get; init; }
        public Dictionary<string, string> Headers { get; init; } = [];
        public string? FilterExpression { get; init; }
    }

    private sealed class SupplierProjection
    {
        public Guid Id { get; init; }
        public string Name { get; init; } = string.Empty;
        public Dictionary<string, object> ExtendedData { get; init; } = [];
    }
}
