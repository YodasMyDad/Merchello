import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi, setApiConfig } from "@api/merchello-api.js";
import {
  ACTIVE_STORE_STORAGE_KEY,
  ALL_STORES_TOKEN,
  MERCHELLO_STORE_CHANGED_EVENT,
  applyAccessibleStoresSnapshot,
  getActiveStoreId,
  getActiveStoreState,
  isMultiStoreActive,
  resetActiveStoreCache,
  setActiveStore,
} from "@stores/services/active-store.store.js";
import type { AccessibleStoresResponseDto, StoreSummaryDto } from "@stores/types/store.types.js";
import { manifests as storesManifests } from "@stores/manifest.js";
import * as storeSettingsModule from "@api/store-settings.js";
import { MerchelloSaveShortcutController } from "@shared/controllers/save-shortcut.controller.js";

function makeStore(overrides: Partial<StoreSummaryDto> = {}): StoreSummaryDto {
  return {
    id: "11111111-1111-1111-1111-111111111111",
    storeKey: "default",
    displayName: "US Main",
    storeCurrencyCode: "USD",
    storeCurrencySymbol: "$",
    defaultShippingCountry: "US",
    storeMode: 0,
    isDefault: true,
    isActive: true,
    sortOrder: 0,
    domainCount: 0,
    restrictCatalogToAssignedProducts: false,
    restrictWarehousesToAssigned: false,
    allowedUserGroupKeys: [],
    dateCreatedUtc: "2026-01-01T00:00:00Z",
    dateUpdatedUtc: "2026-01-01T00:00:00Z",
    ...overrides,
  };
}

describe("Milestone P3 multi-store client state and header propagation", () => {
  const originalFetch = globalThis.fetch;

  beforeEach(() => {
    resetActiveStoreCache();
    window.sessionStorage.clear();
    setApiConfig({ storeId: () => getActiveStoreId(), baseUrl: "" });
  });

  afterEach(() => {
    globalThis.fetch = originalFetch;
    resetActiveStoreCache();
    window.sessionStorage.clear();
    vi.restoreAllMocks();
  });

  it("keeps multi-store inactive and omits X-Merchello-Store header on single-store installs", async () => {
    const singleStoreResponse: AccessibleStoresResponseDto = {
      isMultiStore: false,
      canSwitchStores: false,
      canViewAllStores: false,
      defaultStoreId: "11111111-1111-1111-1111-111111111111",
      stores: [makeStore()],
    };

    applyAccessibleStoresSnapshot(singleStoreResponse);

    expect(isMultiStoreActive()).toBe(false);
    expect(getActiveStoreId()).toBeUndefined();
    expect(window.sessionStorage.getItem(ACTIVE_STORE_STORAGE_KEY)).toBeNull();

    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify([]), {
        status: 200,
        headers: { "content-type": "application/json" },
      }),
    );
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    await MerchelloApi.getStores();
    const [, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    const headers = init.headers as Record<string, string>;
    expect(headers["X-Merchello-Store"]).toBeUndefined();
  });

  it("activates multi-store mode, persists active store in tab sessionStorage, emits event, and sends X-Merchello-Store", async () => {
    const usStore = makeStore({
      id: "11111111-1111-1111-1111-111111111111",
      storeKey: "default",
      displayName: "US Main",
      storeCurrencyCode: "USD",
      isDefault: true,
    });
    const ukStore = makeStore({
      id: "22222222-2222-2222-2222-222222222222",
      storeKey: "uk-flagship",
      displayName: "UK Flagship",
      storeCurrencyCode: "GBP",
      storeCurrencySymbol: "£",
      isDefault: false,
    });

    applyAccessibleStoresSnapshot({
      isMultiStore: true,
      canSwitchStores: true,
      canViewAllStores: true,
      defaultStoreId: usStore.id,
      stores: [usStore, ukStore],
    });

    expect(isMultiStoreActive()).toBe(true);
    expect(getActiveStoreId()).toBe(usStore.id);
    expect(window.sessionStorage.getItem(ACTIVE_STORE_STORAGE_KEY)).toBe(usStore.id);

    const fetchMock = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({}), {
        status: 200,
        headers: { "content-type": "application/json" },
      }),
    );
    globalThis.fetch = fetchMock as unknown as typeof fetch;

    const eventListener = vi.fn();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, eventListener);
    try {
      await setActiveStore(ukStore.id);
    } finally {
      window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, eventListener);
    }

    expect(getActiveStoreId()).toBe(ukStore.id);
    expect(getActiveStoreState().activeStore?.storeKey).toBe("uk-flagship");
    expect(window.sessionStorage.getItem(ACTIVE_STORE_STORAGE_KEY)).toBe(ukStore.id);
    expect(eventListener).toHaveBeenCalledTimes(1);

    // Every subsequent API request must carry the active store header
    await MerchelloApi.getStores();
    const lastCall = fetchMock.mock.calls[fetchMock.mock.calls.length - 1] as [string, RequestInit];
    const headers = lastCall[1].headers as Record<string, string>;
    expect(headers["X-Merchello-Store"]).toBe(ukStore.id);

    // Aggregate "all" store selection works when permitted
    await setActiveStore(ALL_STORES_TOKEN);
    expect(getActiveStoreId()).toBe(ALL_STORES_TOKEN);
  });

  it("registers Merchello.Condition.MultiStore and Merchello.Stores.Workspace manifests", () => {
    expect(storesManifests.some((m) => m.alias === "Merchello.Condition.MultiStore")).toBe(true);
    expect(storesManifests.some((m) => m.alias === "Merchello.Stores.Workspace")).toBe(true);
  });

  it("refreshes store settings BEFORE broadcasting MERCHELLO_STORE_CHANGED_EVENT so listeners see the new currency", async () => {
    const usStore = makeStore({
      id: "11111111-1111-1111-1111-111111111111",
      storeKey: "default",
      displayName: "US Main",
      storeCurrencyCode: "USD",
      storeCurrencySymbol: "$",
      isDefault: true,
    });
    const ukStore = makeStore({
      id: "22222222-2222-2222-2222-222222222222",
      storeKey: "uk",
      displayName: "UK Flagship",
      storeCurrencyCode: "GBP",
      storeCurrencySymbol: "£",
      isDefault: false,
    });

    applyAccessibleStoresSnapshot({
      isMultiStore: true,
      canSwitchStores: true,
      canViewAllStores: true,
      defaultStoreId: usStore.id,
      stores: [usStore, ukStore],
    });

    const callOrder: string[] = [];
    let resolveSettings!: () => void;
    const settingsGate = new Promise<void>((resolve) => {
      resolveSettings = resolve;
    });

    vi.spyOn(storeSettingsModule, "refreshStoreSettings").mockImplementation(async () => {
      callOrder.push("refreshSettings:start");
      await settingsGate;
      callOrder.push("refreshSettings:done");
      return {
        currencyCode: "GBP",
        currencySymbol: "£",
        defaultShippingCountry: "GB",
        storeMode: "advanced",
        isSimpleMode: false,
        defaultWarehouseId: null,
        setupCompleted: true,
        invoiceNumberPrefix: "UK-",
        lowStockThreshold: 5,
        discountCodeLength: 8,
        defaultDiscountPriority: 1000,
        defaultPaginationPageSize: 50,
        refundQuickAmountPercentages: [50],
      } as ReturnType<typeof storeSettingsModule.refreshStoreSettings> extends Promise<infer R> ? R : never;
    });

    globalThis.fetch = vi.fn().mockResolvedValue(
      new Response(JSON.stringify({ hasSectionAccess: true, isAdmin: true, permissions: [] }), {
        status: 200,
        headers: { "content-type": "application/json" },
      }),
    ) as unknown as typeof fetch;

    const listener = (): void => {
      callOrder.push("event:dispatched");
    };
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, listener);
    try {
      const switchPromise = setActiveStore(ukStore.id);
      await new Promise((r) => setTimeout(r, 0));
      // Event MUST NOT have fired while refreshStoreSettings() is still in flight
      expect(callOrder).toEqual(["refreshSettings:start"]);

      resolveSettings();
      await switchPromise;
      expect(callOrder).toEqual(["refreshSettings:start", "refreshSettings:done", "event:dispatched"]);
    } finally {
      window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, listener);
    }
  });

  it("MerchelloSaveShortcutController handles URL objects in willchangestate without throwing", () => {
    const controllers: Array<{ hostConnected?: () => void; hostDisconnected?: () => void }> = [];
    const fakeHost = {
      addController: (c: { hostConnected?: () => void; hostDisconnected?: () => void }) => controllers.push(c),
      removeController: vi.fn(),
      requestUpdate: vi.fn(),
      updateComplete: Promise.resolve(true),
    };

    new MerchelloSaveShortcutController(fakeHost, {
      onSave: vi.fn(),
      isDirty: () => true,
      sameWorkspacePrefix: () => "edit/products/123",
    });

    controllers[0].hostConnected?.();
    try {
      const event = new CustomEvent("willchangestate", {
        cancelable: true,
        detail: { url: new URL("http://localhost:46091/umbraco/section/merchello/workspace/merchello-products/edit/products/123/variants") },
      });
      expect(() => window.dispatchEvent(event)).not.toThrow();
      expect(event.defaultPrevented).toBe(false);
    } finally {
      controllers[0].hostDisconnected?.();
    }
  });
});
