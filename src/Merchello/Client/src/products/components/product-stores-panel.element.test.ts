import { afterEach, describe, expect, it, vi } from "vitest";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloProductStoresPanelElement } from "@products/components/product-stores-panel.element.js";

interface StoresPanelAccess {
  productRootId: string;
  canWrite: boolean;
  _loadAssignedStores(): Promise<void>;
  _toggleStore(storeId: string, checked: boolean): void;
  _save(): Promise<void>;
}

describe("product stores panel", () => {
  afterEach(() => vi.restoreAllMocks());

  it("sends only the stores the user changed", async () => {
    vi.spyOn(MerchelloProductStoresPanelElement.prototype, "isConnected", "get").mockReturnValue(true);
    vi.spyOn(MerchelloApi, "getProductStores").mockResolvedValue({ data: ["store-a", "store-b"] });
    const save = vi.spyOn(MerchelloApi, "changeProductStores").mockResolvedValue({});
    const panel = new MerchelloProductStoresPanelElement() as unknown as StoresPanelAccess;
    panel.productRootId = "product";
    panel.canWrite = true;
    await panel._loadAssignedStores();

    panel._toggleStore("STORE-B", false);
    panel._toggleStore("store-c", true);
    await panel._save();
    panel._toggleStore("store-c", false);
    await panel._save();

    expect(save.mock.calls).toEqual([
      ["product", { addStoreIds: ["store-c"], removeStoreIds: ["store-b"] }],
      ["product", { addStoreIds: [], removeStoreIds: ["store-c"] }],
    ]);
  });
});
