import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { AccessibleStoresResponseDto, StoreSummaryDto } from "@stores/types/store.types.js";

const mocks = vi.hoisted(() => ({
  refreshStoreSettings: vi.fn().mockResolvedValue({}),
  refreshPermissions: vi.fn().mockResolvedValue({}),
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: { getAccessibleStores: vi.fn() } }));
vi.mock("@api/store-settings.js", () => ({ refreshStoreSettings: mocks.refreshStoreSettings }));
vi.mock("@permissions/services/permissions.store.js", () => ({ refreshPermissions: mocks.refreshPermissions }));

import { applyAccessibleStoresSnapshot, setActiveStore } from "@stores/services/active-store.store.js";

const STORE_A = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
const STORE_B = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";

const stores: AccessibleStoresResponseDto = {
  isMultiStore: true,
  canSwitchStores: true,
  canViewAllStores: false,
  defaultStoreId: STORE_A,
  stores: [STORE_A, STORE_B].map((id) => ({ id, storeKey: id.slice(0, 1), isDefault: id === STORE_A }) as StoreSummaryDto),
};

describe("a store switch", () => {
  const steps: string[] = [];
  const onChanged = (): void => void steps.push("changed");
  const onFinished = (): void => void steps.push("finished");

  beforeEach(() => {
    steps.length = 0;
    applyAccessibleStoresSnapshot(stores, STORE_A);
    window.addEventListener("merchello:store-changed", onChanged);
    window.addEventListener("merchello:store-switch-finished", onFinished);
  });

  afterEach(() => {
    window.removeEventListener("merchello:store-changed", onChanged);
    window.removeEventListener("merchello:store-switch-finished", onFinished);
  });

  it("is finished after the page of the previous store was left", async () => {
    await setActiveStore(STORE_B, () => void steps.push("left"));

    expect(steps).toEqual(["changed", "left", "finished"]);
  });

  it("is finished as well when nothing has to be left", async () => {
    await setActiveStore(STORE_B);

    expect(steps).toEqual(["changed", "finished"]);
  });

  it("is finished as well when it fails", async () => {
    mocks.refreshStoreSettings.mockRejectedValueOnce(new Error("offline"));
    const leave = vi.fn();

    await expect(setActiveStore(STORE_B, leave)).rejects.toThrow("offline");

    expect(leave).not.toHaveBeenCalled();
    expect(steps).toEqual(["finished"]);
  });
});
