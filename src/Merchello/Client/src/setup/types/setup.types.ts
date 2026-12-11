import type { StoreSettingsDto } from "@api/merchello-api.js";

export type StoreModeValue = "simple" | "advanced";

export type ShippingRegionMode = "domestic" | "worldwide" | "custom";

export interface CurrencyDto {
  code: string;
  name: string;
  symbol: string;
  decimalPlaces: number;
}

export interface SwitchStoreModeDto {
  storeMode: StoreModeValue;
}

export interface SetupChecklistItemDto {
  key: string;
  title: string;
  description: string;
  isCompleted: boolean;
  actionLabel: string;
  actionTarget: string;
}

export interface StarterKitSetupStatusDto {
  key: string;
  displayName: string;
  description: string;
  isInstalled: boolean;
  canInstallAutomatically: boolean;
  recommendsSampleData: boolean;
  storefrontUrl: string | null;
  manualInstructions: string | null;
}

export interface InstallStarterKitResultDto {
  success: boolean;
  message: string;
  warning: string | null;
  alreadyInstalled: boolean;
  itemsImported: number;
  storefrontUrl: string | null;
}

export interface StoreSetupStatusDto {
  setupCompleted: boolean;
  setupCompletedUtc: string | null;
  gettingStartedDismissed: boolean;
  storeMode: StoreModeValue;
  isSimpleMode: boolean;
  defaultWarehouseId: string | null;
  storeName: string;
  storeEmail: string | null;
  storePhone: string | null;
  storeWebsiteUrl: string | null;
  storeAddress: string;
  storeCurrencyCode: string;
  currencySymbol: string;
  defaultShippingCountry: string | null;
  displayPricesIncTax: boolean;
  isShippingTaxable?: boolean | null;
  isCurrencyLocked: boolean;
  seedDataEnabled: boolean;
  seedDataInstalled: boolean;
  warehouseCount: number;
  productCount: number;
  taxGroupCount: number;
  shippingOptionCount: number;
  hasLivePaymentProvider: boolean;
  availablePaymentProviders: string[];
  checklist: SetupChecklistItemDto[];
  starterKit?: StarterKitSetupStatusDto | null;
}

export interface SetupShippingOptionDto {
  name: string;
  cost: number;
  daysFrom: number;
  daysTo: number;
  isNextDay: boolean;
}

export interface CompleteStoreSetupDto {
  storeMode: StoreModeValue;
  storeName: string;
  storeEmail?: string | null;
  storePhone?: string | null;
  storeWebsiteUrl?: string | null;
  storeAddress?: string | null;
  storeCurrencyCode: string;
  defaultShippingCountry: string;
  displayPricesIncTax: boolean;
  configureTax: boolean;
  taxGroupName: string;
  taxRate: number;
  isShippingTaxable: boolean;
  warehouseName?: string | null;
  warehouseCode?: string | null;
  supplierName?: string | null;
  shipFromAddressOne?: string | null;
  shipFromTownCity?: string | null;
  shipFromRegionCode?: string | null;
  shipFromPostalCode?: string | null;
  shipFromCountryCode?: string | null;
  shippingRegionMode: ShippingRegionMode;
  shippingCountryCodes: string[];
  shippingOptions: SetupShippingOptionDto[];
  installSampleData: boolean;
  installStarterKit?: boolean;
}

export interface CompleteStoreSetupResultDto {
  success: boolean;
  message: string;
  settings: StoreSettingsDto;
  defaultWarehouseId: string | null;
  sampleDataInstalled: boolean;
  sampleDataWarning: string | null;
  starterKitInstalled?: boolean;
  starterKitWarning?: string | null;
  storefrontUrl?: string | null;
}
