import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

vi.mock("@shared/product-picker/product-picker-modal.token.js", () => ({ MERCHELLO_PRODUCT_PICKER_MODAL: {} }));

import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { applyCurrentUserPermissions, resetPermissionsCache } from "@permissions/services/permissions.store.js";
import { SettingConflictError } from "@settings/types/setting-conflict-error.js";
import { resetActiveStoreCache } from "@stores/services/active-store.store.js";
import type { StoreDetailDto, StoreDomainDto } from "@stores/types/store.types.js";
import type { StoreDomainDraft } from "@stores/utils/store-changes.js";
import { MerchelloStoresListElement } from "@stores/components/stores-list.element.js";

const domain: StoreDomainDto = {
  id: "dom-1",
  storeId: "b",
  umbracoRootKey: null,
  hostname: "b.example",
  pathPrefix: null,
  culture: null,
  isPrimary: true,
};

const store: StoreDetailDto = {
  id: "b",
  storeKey: "b",
  displayName: "Store B",
  storeCurrencyCode: "GBP",
  storeCurrencySymbol: "£",
  defaultShippingCountry: "GB",
  storeMode: 1,
  isDefault: false,
  isActive: true,
  sortOrder: 0,
  domainCount: 1,
  restrictCatalogToAssignedProducts: true,
  restrictWarehousesToAssigned: true,
  allowedUserGroupKeys: ["group-1"],
  dateCreatedUtc: "2026-01-01T00:00:00Z",
  dateUpdatedUtc: "2026-01-01T00:00:00Z",
  storeName: "Store B",
  storeEmail: null,
  storeWebsiteUrl: null,
  domains: [domain],
  assignedProductRootIds: ["product-1", "product-2"],
  assignedWarehouseIds: ["warehouse-1"],
  providerOverrides: [],
};

interface StoresListAccess {
  _selectedStore: StoreDetailDto | null;
  _editDisplayName: string;
  _editStoreMode: 0 | 1;
  _editAllowedGroupKeys: string[];
  _editDomains: StoreDomainDraft[];
  _editProductRootIds: string[];
  _editRestrictCatalog: boolean;
  _editRestrictWarehouses: boolean;
  _editWarehouseIds: string[];
  _hydrateDraftsFromStore(store: StoreDetailDto): void;
  _hasUnsavedInspectorChanges(): boolean;
  _handleSaveMetadata(): Promise<void>;
  _handleArchiveStore(store: StoreDetailDto): Promise<void>;
  _handleReactivateStore(store: StoreDetailDto): Promise<void>;
  _handleKeepOnlyDefault(store: StoreDetailDto): Promise<void>;
  _hasAnotherDefaultStore(store: StoreDetailDto): boolean;
  _stores: StoreDetailDto[];
  _handleSaveDomains(): Promise<void>;
  _handleSaveCatalogAndWarehouses(): Promise<void>;
  _loadInitial(): Promise<void>;
}

describe("Stores page saves", () => {
  let page: StoresListAccess;

  beforeEach(() => {
    applyCurrentUserPermissions({
      hasSectionAccess: true,
      isAdmin: true,
      permissions: [MERCHELLO_PERMISSIONS.settingsRead, MERCHELLO_PERMISSIONS.settingsWrite],
    });
    vi.spyOn(MerchelloStoresListElement.prototype, "isConnected", "get").mockReturnValue(true);
    page = new MerchelloStoresListElement() as unknown as StoresListAccess;
    vi.spyOn(page, "_loadInitial").mockResolvedValue();
    vi.spyOn(MerchelloApi, "getAccessibleStores").mockResolvedValue({ error: new Error("Not used here") });
    page._selectedStore = store;
    page._hydrateDraftsFromStore(store);
  });

  afterEach(() => {
    vi.restoreAllMocks();
    resetPermissionsCache();
    resetActiveStoreCache();
  });

  /** A page whose confirm dialogs are answered with yes. */
  function openPageWithDialogs() {
    const questions: string[] = [];
    vi.spyOn(MerchelloStoresListElement.prototype, "consumeContext").mockImplementation(((token: unknown, callback: (context: unknown) => void) => {
      if (token === UMB_MODAL_MANAGER_CONTEXT) {
        callback({
          open: (_host: unknown, _modal: unknown, options: { data: { content: string } }) => {
            questions.push(options.data.content);
            return { onSubmit: () => Promise.resolve() };
          },
        });
      }
    }) as never);
    page = new MerchelloStoresListElement() as unknown as StoresListAccess;
    vi.spyOn(page, "_loadInitial").mockResolvedValue();
    return { archive: vi.spyOn(MerchelloApi, "archiveStore").mockResolvedValue({}), questions };
  }

  it("does not save products when only a warehouse changed", async () => {
    const saveCatalog = vi.spyOn(MerchelloApi, "changeStoreCatalog").mockResolvedValue({});
    const saveWarehouses = vi.spyOn(MerchelloApi, "changeStoreWarehouses").mockResolvedValue({});

    page._editWarehouseIds = ["warehouse-1", "warehouse-2"];
    expect(page._hasUnsavedInspectorChanges()).toBe(true);
    await page._handleSaveCatalogAndWarehouses();

    expect(saveCatalog).not.toHaveBeenCalled();
    expect(saveWarehouses).toHaveBeenCalledExactlyOnceWith("b", {
      addWarehouseIds: ["warehouse-2"],
      removeWarehouseIds: [],
    });
  });

  it("sends only added and removed products, and the restriction when it changed", async () => {
    const saveCatalog = vi.spyOn(MerchelloApi, "changeStoreCatalog").mockResolvedValue({});
    const saveWarehouses = vi.spyOn(MerchelloApi, "changeStoreWarehouses").mockResolvedValue({});

    page._editProductRootIds = ["PRODUCT-1", "product-3"];
    page._editRestrictCatalog = false;
    await page._handleSaveCatalogAndWarehouses();

    expect(saveWarehouses).not.toHaveBeenCalled();
    expect(saveCatalog).toHaveBeenCalledExactlyOnceWith("b", {
      restrictCatalogToAssignedProducts: false,
      addProductRootIds: ["product-3"],
      removeProductRootIds: ["product-2"],
    });
  });

  it.each([
    [{ openOrderCount: 3, activeSubscriptionCount: 12 }, "Open orders: 3. Active subscriptions: 12."],
    [{ openOrderCount: 0, activeSubscriptionCount: 0 }, null],
  ])("says what the store still has to finish before it is archived: %o", async (business, sentence) => {
    const { archive, questions } = openPageWithDialogs();
    vi.spyOn(MerchelloApi, "getStoreOpenBusiness").mockResolvedValue({ data: business });

    await page._handleArchiveStore(store);

    expect(questions).toHaveLength(1);
    expect(questions[0]).toContain('Archive "Store B" (b)?');
    if (sentence) {
      expect(questions[0]).toContain(sentence);
    } else {
      expect(questions[0]).not.toContain("Open orders");
    }
    expect(archive).toHaveBeenCalledExactlyOnceWith("b");
  });

  it("does not archive when the open orders cannot be counted", async () => {
    const { archive, questions } = openPageWithDialogs();
    vi.spyOn(MerchelloApi, "getStoreOpenBusiness").mockResolvedValue({ error: new Error("No connection") });

    await page._handleArchiveStore(store);

    expect(questions).toEqual([]);
    expect(archive).not.toHaveBeenCalled();
  });

  it("sends only the edited store details", async () => {
    const save = vi.spyOn(MerchelloApi, "changeStoreMetadata").mockResolvedValue({ data: store });
    expect(page._hasUnsavedInspectorChanges()).toBe(false);

    page._editDisplayName = " New name ";
    page._editAllowedGroupKeys = ["group-2"];
    await page._handleSaveMetadata();
    await page._handleReactivateStore(store);

    expect(save.mock.calls).toEqual([
      [
        "b",
        {
          changes: [{ field: "displayName", value: "New name", expectedValue: "Store B" }],
          addAllowedUserGroupKeys: ["group-2"],
          removeAllowedUserGroupKeys: ["group-1"],
        },
      ],
      ["b", { changes: [{ field: "isActive", value: true }] }],
    ]);
  });

  it("can make one of two default stores the only one", async () => {
    const save = vi.spyOn(MerchelloApi, "changeStoreMetadata").mockResolvedValue({ data: store });
    const defaultStore = { ...store, isDefault: true };
    const otherStore = { ...store, id: "a", isDefault: true };

    page._stores = [otherStore, defaultStore];
    expect(page._hasAnotherDefaultStore(defaultStore)).toBe(true);
    page._stores = [{ ...otherStore, isDefault: false }, defaultStore];
    expect(page._hasAnotherDefaultStore(defaultStore)).toBe(false);

    await page._handleKeepOnlyDefault(defaultStore);
    expect(save).toHaveBeenCalledExactlyOnceWith("b", { changes: [{ field: "isDefault", value: true }] });
  });

  it("keeps the user's name after a conflict and confirms it with the next save", async () => {
    const save = vi.spyOn(MerchelloApi, "changeStoreMetadata").mockResolvedValue({
      error: new SettingConflictError("Changed.", [{ field: "displayName", expectedValue: "Store B", currentValue: "Anna" }]),
    });
    page._editDisplayName = "Ben";
    await page._handleSaveMetadata();
    await page._handleSaveMetadata();

    expect(page._editDisplayName).toBe("Ben");
    expect(save.mock.lastCall?.[1].changes).toEqual([{ field: "displayName", value: "Ben", expectedValue: "Anna" }]);
  });

  it("sends only changed domains and shows the live ones after a conflict", async () => {
    const live = [{ ...domain, hostname: "anna.example" }, { ...domain, id: "dom-2", hostname: "c.example", isPrimary: false }];
    const save = vi.spyOn(MerchelloApi, "changeStoreDomains").mockResolvedValue({
      error: new SettingConflictError("Changed.", [{ field: "domains", expectedValue: null, currentValue: live }]),
    });
    page._editDomains = [{ ...page._editDomains[0]!, hostname: "ben.example" }];
    await page._handleSaveDomains();
    const input = { umbracoRootKey: null, pathPrefix: null, culture: null, isPrimary: true };
    expect(save.mock.lastCall?.[1].changes).toEqual([
      { id: "dom-1", value: { ...input, hostname: "ben.example" }, expectedValue: { ...input, hostname: "b.example" } },
    ]);

    expect(page._editDomains.map((row) => row.hostname)).toEqual(["ben.example", "c.example"]);
    await page._handleSaveDomains();
    expect(save.mock.lastCall?.[1].changes).toEqual([
      { id: "dom-1", value: { ...input, hostname: "ben.example" }, expectedValue: { ...input, hostname: "anna.example" } },
    ]);
  });
});
