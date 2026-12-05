import { MerchelloApi, type StoreSettingsDto } from '@api/merchello-api.js';

// Cached settings - loaded once on first access
let cachedSettings: StoreSettingsDto | null = null;
let loadingPromise: Promise<StoreSettingsDto> | null = null;

// Default settings for fallback
const defaultSettings: StoreSettingsDto = {
  currencyCode: 'GBP',
  currencySymbol: '£',
  invoiceNumberPrefix: 'INV-',
  lowStockThreshold: 10,
  discountCodeLength: 8,
  defaultDiscountPriority: 1000,
  defaultPaginationPageSize: 50,
  refundQuickAmountPercentages: [50],
};

/**
 * Get store settings (cached after first load)
 */
export async function getStoreSettings(): Promise<StoreSettingsDto> {
  if (cachedSettings) {
    return cachedSettings;
  }

  if (loadingPromise) {
    return loadingPromise;
  }

  loadingPromise = (async () => {
    try {
      const { data, error } = await MerchelloApi.getSettings();
      if (error || !data) {
        // Return fallback defaults for this call without poisoning the cache so later calls retry
        return defaultSettings;
      }
      cachedSettings = data;
      return cachedSettings;
    } finally {
      loadingPromise = null;
    }
  })();

  return loadingPromise;
}

/**
 * Get currency symbol synchronously (returns default if not yet loaded)
 */
export function getCurrencySymbol(): string {
  return cachedSettings?.currencySymbol ?? defaultSettings.currencySymbol;
}

/**
 * Get currency code synchronously (returns default if not yet loaded)
 */
export function getCurrencyCode(): string {
  return cachedSettings?.currencyCode ?? defaultSettings.currencyCode;
}

/**
 * Preload settings (call this early in app initialization)
 */
export function preloadSettings(): void {
  getStoreSettings();
}
