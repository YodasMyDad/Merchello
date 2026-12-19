import { lookupLocalizedTerm } from "@localization/utils/localize.js";

export type StoreModeNumericOrString = 0 | 1 | "Simple" | "Advanced" | "simple" | "advanced";

export interface StoreSummaryDto {
  id: string;
  storeKey: string;
  displayName: string;
  storeCurrencyCode: string;
  storeCurrencySymbol: string;
  defaultShippingCountry: string | null;
  storeMode: StoreModeNumericOrString;
  isDefault: boolean;
  isActive: boolean;
  sortOrder: number;
  domainCount: number;
  domainSummaries?: string[];
  restrictCatalogToAssignedProducts: boolean;
  restrictWarehousesToAssigned: boolean;
  allowedUserGroupKeys: string[];
  dateCreatedUtc: string;
  dateUpdatedUtc: string;
}

export interface StoreDomainDto {
  id: string;
  storeId: string;
  umbracoRootKey: string | null;
  hostname: string | null;
  pathPrefix: string | null;
  culture: string | null;
  isPrimary: boolean;
}

export interface StoreProviderOverrideSummaryDto {
  providerType: string;
  providerKey: string;
  displayName: string;
  hasGlobalConfiguration: boolean;
  hasStoreOverride: boolean;
  globalConfigurationId: string | null;
  storeOverrideConfigurationId: string | null;
  effectiveIsEnabled: boolean;
  storeWebhookPath: string | null;
}

export interface StoreAssignedProductSummaryDto {
  productRootId: string;
  name: string;
  sku?: string | null;
  productTypeName?: string | null;
}

export interface StoreDetailDto extends StoreSummaryDto {
  storeName: string;
  storeEmail: string | null;
  storeWebsiteUrl: string | null;
  domains: StoreDomainDto[];
  assignedProductRootIds: string[];
  assignedProducts?: StoreAssignedProductSummaryDto[];
  assignedWarehouseIds: string[];
  providerOverrides: StoreProviderOverrideSummaryDto[];
}

export interface AccessibleStoresResponseDto {
  isMultiStore: boolean;
  canSwitchStores: boolean;
  canViewAllStores: boolean;
  hasAccessToAllActiveStores?: boolean;
  defaultStoreId: string | null;
  stores: StoreSummaryDto[];
}

export interface CreateStoreDto {
  displayName: string;
  storeKey: string;
  storeCurrencyCode?: string | null;
  defaultShippingCountry?: string | null;
  storeMode?: 0 | 1;
  cloneFromStoreId?: string | null;
  umbracoRootKey?: string | null;
  hostname?: string | null;
  pathPrefix?: string | null;
  culture?: string | null;
}

export interface UpdateStoreMetadataDto {
  displayName: string;
  isActive: boolean;
  isDefault: boolean;
  sortOrder: number;
  storeMode?: 0 | 1 | null;
  allowedUserGroupKeys?: string[] | null;
}

export interface StoreDomainInputDto {
  umbracoRootKey?: string | null;
  hostname?: string | null;
  pathPrefix?: string | null;
  culture?: string | null;
  isPrimary: boolean;
}

export interface UpdateStoreCatalogDto {
  restrictCatalogToAssignedProducts: boolean;
  productRootIds: string[];
}

export interface UpdateStoreWarehousesDto {
  restrictWarehousesToAssigned: boolean;
  warehouseIds: string[];
}

export interface UpdateProductStoresDto {
  storeIds: string[];
}

export interface StoreUserGroupOptionDto {
  key: string;
  alias: string;
  name: string;
}

export interface StoreUmbracoRootOptionDto {
  key: string;
  name: string;
  url: string | null;
}

export interface StoreManagementOptionsDto {
  userGroups: StoreUserGroupOptionDto[];
  umbracoRoots: StoreUmbracoRootOptionDto[];
}

export function isAdvancedStoreMode(mode: StoreModeNumericOrString | null | undefined): boolean {
  if (mode === 1) return true;
  if (typeof mode === "string") {
    return mode.toLowerCase() === "advanced";
  }
  return false;
}

export function formatStoreModeLabel(mode: StoreModeNumericOrString | null | undefined): string {
  return isAdvancedStoreMode(mode)
    ? (lookupLocalizedTerm("merchelloStores_modeEnterprise") ?? "Enterprise")
    : (lookupLocalizedTerm("merchelloStores_modeSimple") ?? "Simple");
}

export function toNumericStoreMode(mode: StoreModeNumericOrString | null | undefined): 0 | 1 {
  return isAdvancedStoreMode(mode) ? 1 : 0;
}
