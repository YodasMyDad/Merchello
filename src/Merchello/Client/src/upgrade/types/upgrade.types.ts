export type UpgradeSeverity = "blocker" | "warning" | "info" | "passed";
export type UpgradeCheckStatus = "action_required" | "manual_review" | "passed";
export type UpgradeCategory = "permissions" | "settings" | "security" | "views";
export type PermissionPreset =
  | "full"
  | "store-manager"
  | "catalog-editor"
  | "order-fulfilment"
  | "read-only";

export interface UpgradeStatusDto {
  isV1UpgradeDetected: boolean;
  isFreshV2Install?: boolean;
  sourceVersionLabel: string | null;
  targetVersionLabel: string;
  detectedUtc: string | null;
  upgradeCompleted: boolean;
  completedUtc: string | null;
  upgradeDismissed: boolean;
  legacyUnpaidInvoiceExpirationPaused: boolean;
  isUpgradeStateUnreadable?: boolean;
  blockerCount: number;
  warningCount: number;
  autoFixableCount: number;
  passedCount: number;
  totalChecks: number;
  shouldShowUpgradeWizard: boolean;
  shouldShowUpgradeBanner: boolean;
}

export interface UpgradeAffectedItemDto {
  id: string;
  name: string;
  detail: string;
  filePath: string | null;
  lineNumber: number | null;
  matchedPattern: string | null;
  editPath: string | null;
}

export interface UpgradeCheckItemDto {
  key: string;
  category: UpgradeCategory | string;
  title: string;
  description: string;
  severity: UpgradeSeverity;
  status: UpgradeCheckStatus;
  canAutoFix: boolean;
  autoFixAction: string | null;
  affectedCount: number;
  affectedItems: UpgradeAffectedItemDto[];
  guidanceSteps: string[];
  codeSnippet: string | null;
  actionLabel: string | null;
  actionTarget: string | null;
  docAnchor: string | null;
}

export interface UpgradeUserGroupDto {
  key: string;
  alias: string;
  name: string;
  hasContentAccess: boolean;
  hasMerchelloAccess: boolean;
  merchelloPermissionCount: number;
  isAdminGroup: boolean;
  recommendedForAccess: boolean;
}

export interface UpgradeUserGroupsResponseDto {
  canManageUserGroups: boolean;
  groups: UpgradeUserGroupDto[];
}

export interface GrantUserGroupsAccessDto {
  userGroupKeys: string[];
  permissionPreset: PermissionPreset;
}

export interface GrantUserGroupsAccessResultDto {
  updatedCount: number;
  updatedGroupNames: string[];
  skippedGroupNames: string[];
}

export interface UpgradeSettingsMigrationSummaryDto {
  hasPersistedStoreRow: boolean;
  lingeringAppSettingsKeys: string[];
  previewValues: Record<string, string>;
}

export interface ImportAppSettingsDto {
  overwriteExisting: boolean;
}

export interface ImportAppSettingsResultDto {
  importedToDatabase: boolean;
  importedKeyCount: number;
  importedKeys: string[];
  removableAppSettingsKeys: string[];
  message: string;
}

export interface UpgradePlaintextSecretsSummaryDto {
  dataProtectionAvailable: boolean;
  totalPlaintextCount: number;
  providerConfigCount: number;
  webhookSubscriptionCount: number;
  supplierProfileCount: number;
  signingKeyCount: number;
  providerNames: string[];
  webhookNames: string[];
  supplierNames: string[];
}

export interface EncryptLegacySecretsResultDto {
  providerConfigsEncrypted: number;
  webhookSubscriptionsEncrypted: number;
  supplierProfilesEncrypted: number;
  signingKeysEncrypted: number;
  totalEncrypted: number;
  warnings: string[];
}

export interface UpgradeLegacyUnpaidInvoicesSummaryDto {
  count: number;
  oldestDateUtc: string | null;
  totalAmount: number;
  currencyCode: string;
  currencySymbol: string;
  isJobPaused: boolean;
  configuredExpirationHours: number;
  sampleInvoiceNumbers: string[];
}

export interface HandleLegacyUnpaidInvoicesDto {
  action: "exempt" | "allow-expiration";
}

export interface HandleLegacyUnpaidInvoicesResultDto {
  actionTaken: string;
  exemptedInvoiceCount: number;
  expirationJobResumed: boolean;
  message: string;
}

export interface UpgradeSftpSupplierItemDto {
  supplierId: string;
  supplierName: string;
  host: string;
  port: number;
}

export interface UpgradeProviderFixSummaryDto {
  worldPayMissingWebhookSecret: boolean;
  testModeMismatchedProviders: string[];
  braintreeNeedsCurrencyMapping: boolean;
  braintreeObservedCurrencies: string[];
  sftpSuppliersMissingFingerprint: UpgradeSftpSupplierItemDto[];
}

export interface FixWorldPayWebhookSecretDto {
  webhookSecret: string;
  /** Targets one WorldPay configuration; required when several stores have one and no single store is in scope. */
  providerSettingId?: string | null;
}

export interface ProbeSftpFingerprintDto {
  supplierId: string;
}

export interface ProbeSftpFingerprintResultDto {
  supplierId: string;
  host: string;
  port: number;
  sha256Fingerprint: string;
  md5Fingerprint: string;
  keyAlgorithm: string;
}

export interface FixSupplierSftpHostKeyDto {
  supplierId: string;
  hostFingerprint: string;
}

export interface GenerateDownloadSecretResultDto {
  secret: string;
  environmentVariableName: string;
  userSecretsCommand: string;
  appSettingsSnippet: string;
}

export interface UpgradeAuditReportDto {
  status: UpgradeStatusDto;
  auditedAtUtc: string;
  umbracoVersion: string;
  merchelloVersion: string;
  environmentName: string;
  storeMode: string;
  warehouseCount: number;
  supplierCount: number;
  productCount: number;
  hasDigitalProducts: boolean;
  canManageUserGroups: boolean;
  userGroups: UpgradeUserGroupDto[];
  settingsMigration: UpgradeSettingsMigrationSummaryDto;
  plaintextSecrets: UpgradePlaintextSecretsSummaryDto;
  legacyUnpaidInvoices: UpgradeLegacyUnpaidInvoicesSummaryDto;
  providerFixes: UpgradeProviderFixSummaryDto;
  checks: UpgradeCheckItemDto[];
}
