import { beforeEach, describe, expect, it, vi } from "vitest";
import type { AccessibleStoresResponseDto, StoreSummaryDto } from "@stores/types/store.types.js";

const mocks = vi.hoisted(() => ({
  getAccessibleStores: vi.fn(),
  refreshStoreSettings: vi.fn().mockResolvedValue({}),
  refreshPermissions: vi.fn().mockResolvedValue({}),
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: { getAccessibleStores: mocks.getAccessibleStores } }));
vi.mock("@api/store-settings.js", () => ({ refreshStoreSettings: mocks.refreshStoreSettings }));
vi.mock("@permissions/services/permissions.store.js", () => ({ refreshPermissions: mocks.refreshPermissions }));

const STORE_A = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
const STORE_B = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

function response(...storeIds: string[]): AccessibleStoresResponseDto {
  return {
    isMultiStore: true,
    canSwitchStores: storeIds.length > 1,
    canViewAllStores: false,
    defaultStoreId: STORE_A,
    stores: storeIds.map((id) => ({ id, storeKey: id.slice(0, 1), isDefault: id === STORE_A }) as StoreSummaryDto),
  };
}

type StoreModule = typeof import("@stores/services/active-store.store.js");

/** A page load: the module starts empty, only the storage of the tab is left. */
async function loadPage(): Promise<StoreModule> {
  vi.resetModules();
  return import("@stores/services/active-store.store.js");
}

const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, 0));

/** A user who works in store B and has just reloaded the page. */
async function reloadAfterChoosingStoreB(userId = "user-1"): Promise<StoreModule> {
  const before = await loadPage();
  before.setActiveStoreUserId(userId);
  await before.getAccessibleStores();
  await before.setActiveStore(STORE_B);
  expect(before.getActiveStoreId()).toBe(STORE_B);
  vi.clearAllMocks();
  return loadPage();
}

describe("the chosen store and the user", () => {
  beforeEach(() => {
    window.sessionStorage.clear();
    vi.clearAllMocks();
    mocks.getAccessibleStores.mockResolvedValue({ data: response(STORE_A, STORE_B) });
  });

  it("stays chosen after a reload when the user is known before the stores", async () => {
    const page = await reloadAfterChoosingStoreB();

    page.setActiveStoreUserId("user-1");
    await page.getAccessibleStores();

    expect(page.getActiveStoreId()).toBe(STORE_B);
    expect(window.sessionStorage.getItem(page.ACTIVE_STORE_STORAGE_KEY)).toBe(STORE_B);
  });

  it("stays chosen after a reload when the stores are known before the user", async () => {
    const page = await reloadAfterChoosingStoreB();

    page.setActiveStoreUserId(undefined);
    await page.getAccessibleStores();
    page.setActiveStoreUserId("user-1");
    await settle();

    expect(page.getActiveStoreId()).toBe(STORE_B);
    expect(page.areAccessibleStoresLoaded()).toBe(true);
    expect(window.sessionStorage.getItem(page.ACTIVE_STORE_STORAGE_KEY)).toBe(STORE_B);
    expect(mocks.getAccessibleStores).toHaveBeenCalledTimes(1);
  });

  it("stays chosen in a tab that was open before the user was stored with the store", async () => {
    window.sessionStorage.setItem("merchello.activeStoreId", STORE_B);
    const page = await loadPage();

    await page.getAccessibleStores();
    page.setActiveStoreUserId("user-1");
    await settle();

    expect(page.getActiveStoreId()).toBe(STORE_B);
  });

  it.each(["stores first", "user first"])("is not handed to another user who signs in on the same tab (%s)", async (order) => {
    const page = await reloadAfterChoosingStoreB("user-1");
    const changed = vi.fn();
    window.addEventListener(page.MERCHELLO_STORE_CHANGED_EVENT, changed);

    if (order === "stores first") {
      await page.getAccessibleStores();
    }
    page.setActiveStoreUserId("user-2");
    await settle();
    window.removeEventListener(page.MERCHELLO_STORE_CHANGED_EVENT, changed);

    expect(page.getActiveStoreId()).toBe(STORE_A);
    // The currency and the permissions that were already loaded belong to the other store
    expect(mocks.refreshStoreSettings).toHaveBeenCalledTimes(1);
    expect(mocks.refreshPermissions).toHaveBeenCalledTimes(1);
    expect(changed).toHaveBeenCalledTimes(1);
  });

  it("is dropped when the user changes without a page load", async () => {
    const page = await reloadAfterChoosingStoreB("user-1");
    page.setActiveStoreUserId("user-1");
    await page.getAccessibleStores();
    expect(page.getActiveStoreId()).toBe(STORE_B);

    page.setActiveStoreUserId("user-2");
    await settle();

    expect(page.getActiveStoreId()).toBe(STORE_A);
  });

  it("comes back for the same user after a sign-out, and not for another one", async () => {
    const page = await reloadAfterChoosingStoreB("user-1");
    page.setActiveStoreUserId("user-1");
    await page.getAccessibleStores();

    page.setActiveStoreUserId(null);
    expect(page.areAccessibleStoresLoaded()).toBe(false);
    page.setActiveStoreUserId("user-1");
    await settle();
    expect(page.getActiveStoreId()).toBe(STORE_B);

    page.setActiveStoreUserId(null);
    page.setActiveStoreUserId("user-2");
    await settle();
    expect(page.getActiveStoreId()).toBe(STORE_A);
  });
});
