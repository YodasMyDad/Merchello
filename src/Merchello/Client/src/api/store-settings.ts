import { UmbContextConsumer } from "@umbraco-cms/backoffice/context-api";
import { UMB_ACTION_EVENT_CONTEXT } from "@umbraco-cms/backoffice/action";
import { UmbRequestReloadChildrenOfEntityEvent } from "@umbraco-cms/backoffice/entity-action";
import { MerchelloApi, type StoreSettingsDto } from "@api/merchello-api.js";
import type { StoreModeValue } from "@setup/types/setup.types.js";
import {
  MERCHELLO_PROVIDERS_ENTITY_TYPE,
  MERCHELLO_ROOT_ENTITY_TYPE,
} from "@tree/types/tree.types.js";

type StoreSettingsListener = (settings: StoreSettingsDto) => void;

let cachedSettings: StoreSettingsDto | null = null;
let loadingPromise: Promise<StoreSettingsDto> | null = null;
let requestGeneration = 0;
const listeners = new Set<StoreSettingsListener>();

const defaultSettings: StoreSettingsDto = {
  currencyCode: "USD",
  currencySymbol: "$",
  defaultShippingCountry: "US",
  storeMode: "simple",
  isSimpleMode: true,
  defaultWarehouseId: null,
  setupCompleted: false,
  invoiceNumberPrefix: "INV-",
  lowStockThreshold: 5,
  discountCodeLength: 8,
  defaultDiscountPriority: 1000,
  defaultPaginationPageSize: 50,
  refundQuickAmountPercentages: [50],
  measurementSystem: 0,
  orderRoundingMode: 0,
  taxCalculationSource: 0,
  freezeBasketPrices: false,
  priceFreezeDurationMinutes: 1440,
  pricesIncludeTax: false,
  shippingPricesIncludeTax: false,
  enableCrossBorderDynamicVat: false,
  homeTaxCountryCode: null,
  discountSelectionMode: "Priority",
};

function notifyListeners(settings: StoreSettingsDto): void {
  listeners.forEach((listener) => {
    try {
      listener(settings);
    } catch {
      // Keep other subscribers unaffected if one throws.
    }
  });
}

function normalizeSettings(raw: Partial<StoreSettingsDto> | null | undefined): StoreSettingsDto {
  if (!raw) {
    return { ...defaultSettings };
  }

  const storeMode: StoreModeValue = raw.storeMode === "advanced" ? "advanced" : "simple";
  return {
    ...defaultSettings,
    ...raw,
    storeMode,
    isSimpleMode: raw.isSimpleMode ?? storeMode === "simple",
  };
}

/**
 * Get store settings (cached after first load; pass forceRefresh=true to bypass cache).
 */
export async function getStoreSettings(forceRefresh = false): Promise<StoreSettingsDto> {
  if (cachedSettings && !forceRefresh) {
    return cachedSettings;
  }

  if (loadingPromise && !forceRefresh) {
    return loadingPromise;
  }

  const generation = ++requestGeneration;
  let currentPromise: Promise<StoreSettingsDto> | undefined;
  currentPromise = (async () => {
    try {
      const { data, error } = await MerchelloApi.getSettings();
      if (error || !data) {
        return cachedSettings ?? { ...defaultSettings };
      }

      // Ignore stale responses if a newer refresh or applyStoreSettings ran while in flight.
      if (generation !== requestGeneration) {
        return cachedSettings ?? normalizeSettings(data);
      }

      cachedSettings = normalizeSettings(data);
      notifyListeners(cachedSettings);
      return cachedSettings;
    } finally {
      if (loadingPromise === currentPromise) {
        loadingPromise = null;
      }
    }
  })();

  loadingPromise = currentPromise;
  return currentPromise;
}

/**
 * Forces a fresh fetch of store settings from the API and notifies all subscribers.
 */
export async function refreshStoreSettings(): Promise<StoreSettingsDto> {
  return getStoreSettings(true);
}

/**
 * Immediately applies a known StoreSettingsDto snapshot and notifies subscribers.
 */
export function applyStoreSettings(settings: Partial<StoreSettingsDto>): StoreSettingsDto {
  requestGeneration++;
  loadingPromise = null;
  const merged = normalizeSettings({ ...(cachedSettings ?? defaultSettings), ...settings });
  cachedSettings = merged;
  notifyListeners(merged);
  return merged;
}

/**
 * Subscribes to store settings updates. Returns an unsubscribe callback.
 */
export function subscribeStoreSettings(listener: StoreSettingsListener): () => void {
  listeners.add(listener);
  if (cachedSettings) {
    listener(cachedSettings);
  }
  return () => {
    listeners.delete(listener);
  };
}

/**
 * Triggers a live reload of the Merchello sidebar tree root items after store mode changes.
 */
export function requestMerchelloTreeReload(host: Element): void {
  let dispatched = false;
  const consumer = new UmbContextConsumer(host, UMB_ACTION_EVENT_CONTEXT, (actionEventContext) => {
    if (dispatched || !actionEventContext) return;
    dispatched = true;
    actionEventContext.dispatchEvent(
      new UmbRequestReloadChildrenOfEntityEvent({
        entityType: MERCHELLO_ROOT_ENTITY_TYPE,
        unique: null,
      }),
    );
    actionEventContext.dispatchEvent(
      new UmbRequestReloadChildrenOfEntityEvent({
        entityType: MERCHELLO_PROVIDERS_ENTITY_TYPE,
        unique: null,
      }),
    );
    queueMicrotask(() => consumer.destroy());
  });
  consumer.request();
}

export function getCurrencySymbol(): string {
  return cachedSettings?.currencySymbol ?? defaultSettings.currencySymbol;
}

export function getCurrencyCode(): string {
  return cachedSettings?.currencyCode ?? defaultSettings.currencyCode;
}

export function getMeasurementSystem(): 0 | 10 | "Metric" | "Imperial" {
  return (cachedSettings?.measurementSystem ?? defaultSettings.measurementSystem ?? 0) as 0 | 10 | "Metric" | "Imperial";
}

export function getStoreMode(): StoreModeValue {
  return cachedSettings?.storeMode ?? defaultSettings.storeMode;
}

export function isSimpleMode(): boolean {
  return getStoreMode() === "simple";
}

export function getDefaultWarehouseId(): string | null {
  return cachedSettings?.defaultWarehouseId ?? null;
}

export function isSetupCompleted(): boolean {
  return cachedSettings?.setupCompleted ?? false;
}

export function preloadSettings(): void {
  void getStoreSettings();
}

/**
 * Resets in-memory settings cache (primarily for unit tests).
 */
export function resetStoreSettingsCache(): void {
  requestGeneration++;
  cachedSettings = null;
  loadingPromise = null;
  listeners.clear();
}
