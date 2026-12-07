import { beforeEach, describe, expect, it, vi } from "vitest";
import type { StoreSettingsDto } from "@api/merchello-api.js";

vi.unmock("@api/store-settings.js");

vi.mock("@umbraco-cms/backoffice/context-api", () => ({
  UmbContextConsumer: class {},
}));
vi.mock("@umbraco-cms/backoffice/action", () => ({
  UMB_ACTION_EVENT_CONTEXT: "UMB_ACTION_EVENT_CONTEXT",
}));
vi.mock("@umbraco-cms/backoffice/entity-action", () => ({
  UmbRequestReloadChildrenOfEntityEvent: class {},
}));

const getSettingsMock = vi.fn();

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getSettings: (...args: unknown[]) => getSettingsMock(...args),
  },
}));

import {
  applyStoreSettings,
  getStoreSettings,
  refreshStoreSettings,
  resetStoreSettingsCache,
  subscribeStoreSettings,
} from "@api/store-settings.js";

function createDeferred<T>(): {
  promise: Promise<T>;
  resolve: (value: T) => void;
} {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

function makeSettings(overrides: Partial<StoreSettingsDto> = {}): StoreSettingsDto {
  return {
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
    ...overrides,
  };
}

describe("store-settings cache", () => {
  beforeEach(() => {
    resetStoreSettingsCache();
    getSettingsMock.mockReset();
  });

  it("falls back to unified defaults including lowStockThreshold=5 when API fails", async () => {
    getSettingsMock.mockResolvedValueOnce({ error: new Error("offline") });

    const settings = await getStoreSettings();

    expect(settings.lowStockThreshold).toBe(5);
    expect(settings.currencyCode).toBe("USD");
    expect(settings.defaultShippingCountry).toBe("US");
  });

  it("ignores a stale in-flight request that resolves after a newer forceRefresh", async () => {
    const staleRequest = createDeferred<{ data?: StoreSettingsDto; error?: Error }>();
    const freshRequest = createDeferred<{ data?: StoreSettingsDto; error?: Error }>();

    getSettingsMock
      .mockReturnValueOnce(staleRequest.promise)
      .mockReturnValueOnce(freshRequest.promise);

    const observedCurrencies: string[] = [];
    const unsubscribe = subscribeStoreSettings((s) => observedCurrencies.push(s.currencyCode));

    const firstPromise = getStoreSettings();
    const secondPromise = refreshStoreSettings();

    // Newer refresh completes first with GBP
    freshRequest.resolve({ data: makeSettings({ currencyCode: "GBP", currencySymbol: "£" }) });
    const freshResult = await secondPromise;
    expect(freshResult.currencyCode).toBe("GBP");

    // Stale first request resolves later with EUR — must NOT overwrite GBP
    staleRequest.resolve({ data: makeSettings({ currencyCode: "EUR", currencySymbol: "€" }) });
    const firstResult = await firstPromise;
    expect(firstResult.currencyCode).toBe("GBP");

    const cached = await getStoreSettings();
    expect(cached.currencyCode).toBe("GBP");
    expect(observedCurrencies).toEqual(["GBP"]);

    unsubscribe();
  });

  it("does not allow an in-flight request to overwrite a newer applyStoreSettings snapshot", async () => {
    const inFlight = createDeferred<{ data?: StoreSettingsDto; error?: Error }>();
    getSettingsMock.mockReturnValueOnce(inFlight.promise);

    const fetchPromise = getStoreSettings();
    applyStoreSettings({ currencyCode: "CAD", currencySymbol: "CA$", lowStockThreshold: 12 });

    inFlight.resolve({ data: makeSettings({ currencyCode: "USD", lowStockThreshold: 5 }) });
    const resolved = await fetchPromise;

    expect(resolved.currencyCode).toBe("CAD");
    expect(resolved.lowStockThreshold).toBe(12);
    expect((await getStoreSettings()).currencyCode).toBe("CAD");
  });
});
