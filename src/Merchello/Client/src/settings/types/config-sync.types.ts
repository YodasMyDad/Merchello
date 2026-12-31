import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export interface StoreConfigSettingsSnapshotDto {
  storeKey: string;
  displayName?: string | null;
  storeCurrencyCode: string | null;
  defaultShippingCountry: string | null;
  displayPricesIncTax: boolean;
  pricesIncludeTax: boolean;
  shippingPricesIncludeTax: boolean;
  freezeBasketPrices: boolean;
  priceFreezeDurationMinutes?: number | null;
  enableCrossBorderDynamicVat?: boolean | null;
  homeTaxCountryCode?: string | null;
  showStockLevels: boolean;
  lowStockThreshold: number;
  invoiceNumberPrefix: string;
  invoiceNumberTemplate?: string | null;
  orderRoundingMode: string;
  taxCalculationSource: string;
  measurementSystem: string;
  discountSelectionMode?: string | null;
  storeMode?: string | null;
  headlessCatalogRequireApiKey?: boolean | null;
  checkout?: Record<string, unknown> | null;
  policies?: Record<string, unknown> | null;
  abandonedCheckout?: Record<string, unknown> | null;
  invoiceReminders?: Record<string, unknown> | null;
  reviews?: Record<string, unknown> | null;
  returns?: Record<string, unknown> | null;
  backInStock?: Record<string, unknown> | null;
  emailBranding?: Record<string, unknown> | null;
}

export interface StoreConfigSnapshotDto {
  schemaVersion: string;
  exportedAtUtc: string;
  storeKey: string;
  storeSettings?: StoreConfigSettingsSnapshotDto | null;
  taxGroups: unknown[];
  markets: unknown[];
  customOrderStatuses: unknown[];
  returnReasons?: unknown[];
  documentTemplates: unknown[];
  emailTemplates: unknown[];
  providerMetadata: Array<{
    providerType: string;
    providerKey: string;
    displayName: string;
    isEnabled: boolean;
    isTestMode: boolean;
    sortOrder: number;
  }>;
  /** Sections that the person who exported the file may not see, such as "markets". */
  leftOut?: string[] | null;
}

export interface ConfigSyncDiffItemDto {
  entityType: string;
  entityKey: string;
  displayName: string;
  changeType: "Create" | "Update" | "Unchanged" | string;
  summary?: string | null;
}

export interface ConfigSyncDiffResultDto {
  dryRun: boolean;
  createCount: number;
  updateCount: number;
  unchangedCount: number;
  items: ConfigSyncDiffItemDto[];
  warnings?: string[];
  errors?: string[];
}

export interface ConfigSyncImportRequestDto {
  snapshot: StoreConfigSnapshotDto;
  dryRun?: boolean;
  includeStoreSettings?: boolean;
  includeTaxGroups?: boolean;
  includeMarkets?: boolean;
  includeCustomOrderStatuses?: boolean;
  includeDocumentTemplates?: boolean;
  includeEmailTemplates?: boolean;
  includeReturnReasons?: boolean;
}

export function getDiffBadgeColor(changeType: string): "positive" | "warning" | "default" {
  switch (changeType) {
    case "Create":
      return "positive";
    case "Update":
      return "warning";
    default:
      return "default";
  }
}

export function formatDiffSummaryText(diff: ConfigSyncDiffResultDto): string {
  const mode = diff.dryRun
    ? (lookupLocalizedTerm("merchelloSettings_configSyncDiffDryRunMode") ?? "Dry-run preview")
    : (lookupLocalizedTerm("merchelloSettings_configSyncDiffAppliedMode") ?? "Applied");
  return (
    lookupLocalizedTerm(
      "merchelloSettings_configSyncDiffSummary",
      mode,
      diff.createCount,
      diff.updateCount,
      diff.unchangedCount,
    ) ??
    `${mode}: ${diff.createCount} to create, ${diff.updateCount} to update, ${diff.unchangedCount} unchanged.`
  );
}
