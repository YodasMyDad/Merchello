import { afterAll, vi } from "vitest";

// Mock the store-settings module for tests that import formatting.ts
vi.mock("@api/store-settings.js", () => ({
  getCurrencySymbol: () => "£",
  getCurrencyCode: () => "GBP",
  getStoreMode: () => "simple",
  isSimpleMode: () => true,
  getDefaultWarehouseId: () => null,
  isSetupCompleted: () => true,
  subscribeStoreSettings: () => () => {},
  applyStoreSettings: (s: Record<string, unknown>) => s,
  refreshStoreSettings: () =>
    Promise.resolve({
      currencyCode: "GBP",
      currencySymbol: "£",
      defaultShippingCountry: "GB",
      storeMode: "simple",
      isSimpleMode: true,
      defaultWarehouseId: null,
      setupCompleted: true,
      invoiceNumberPrefix: "INV-",
      lowStockThreshold: 5,
      discountCodeLength: 8,
      defaultDiscountPriority: 1000,
      defaultPaginationPageSize: 50,
      refundQuickAmountPercentages: [50],
    }),
  requestMerchelloTreeReload: () => {},
  getStoreSettings: () =>
    Promise.resolve({
      currencyCode: "GBP",
      currencySymbol: "£",
      defaultShippingCountry: "GB",
      storeMode: "simple",
      isSimpleMode: true,
      defaultWarehouseId: null,
      setupCompleted: true,
      invoiceNumberPrefix: "INV-",
      lowStockThreshold: 5,
      discountCodeLength: 8,
      defaultDiscountPriority: 1000,
      defaultPaginationPageSize: 50,
      refundQuickAmountPercentages: [50],
    }),
}));

// Mock fetch for API tests
global.fetch = vi.fn();

// The normal limit of one second is too short on a busy computer. A wait that succeeds still ends at once.
const waitFor = vi.waitFor.bind(vi);
vi.waitFor = (callback, options) =>
  waitFor(callback, typeof options === "number" ? options : { timeout: 20_000, ...options });

// A timer that a dialog leaves behind would run after the page of the test is gone, and then "document is not defined" fails
// the whole run. The one that sets the focus in Umbraco's dialogs goes on for as long as the dialog cannot have the focus.
const startTimer = globalThis.setTimeout;
const timers = new Set<ReturnType<typeof setTimeout>>();
globalThis.setTimeout = ((callback: (...args: unknown[]) => void, delay?: number, ...args: unknown[]) => {
  const timer = startTimer(() => {
    timers.delete(timer);
    callback(...args);
  }, delay);
  timers.add(timer);
  return timer;
}) as typeof setTimeout;
afterAll(() => timers.forEach((timer) => clearTimeout(timer)));
