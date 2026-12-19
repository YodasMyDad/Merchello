import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export interface StoreConfigSettingsSnapshotDto {
  storeKey: string;
  displayName?: string | null;
  storeCurrencyCode: string;
  defaultShippingCountry: string;
  displayPricesIncTax: boolean;
  pricesIncludeTax: boolean;
  shippingPricesIncludeTax: boolean;
  freezeBasketPrices: boolean;
  showStockLevels: boolean;
  lowStockThreshold: number;
  invoiceNumberPrefix: string;
  invoiceNumberTemplate?: string | null;
  orderRoundingMode: string;
  taxCalculationSource: string;
  measurementSystem: string;
  discountSelectionMode?: string;
  headlessCatalogRequireApiKey: boolean;
}

export interface StoreConfigSnapshotDto {
  schemaVersion: string;
  exportedAtUtc: string;
  storeKey: string;
  storeSettings?: StoreConfigSettingsSnapshotDto | null;
  taxGroups: unknown[];
  markets: unknown[];
  customOrderStatuses: unknown[];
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
