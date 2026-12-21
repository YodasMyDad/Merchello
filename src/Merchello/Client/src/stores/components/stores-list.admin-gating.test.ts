import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

// The product picker modal token pulls in the picker element graph; it is irrelevant to admin gating.
vi.mock("@shared/product-picker/product-picker-modal.token.js", () => ({ MERCHELLO_PRODUCT_PICKER_MODAL: {} }));

import { MerchelloApi } from "@api/merchello-api.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import {
  applyCurrentUserPermissions,
  resetPermissionsCache,
} from "@permissions/services/permissions.store.js";
import { applyAccessibleStoresSnapshot, resetActiveStoreCache } from "@stores/services/active-store.store.js";
import type { StoreDetailDto, StoreSummaryDto } from "@stores/types/store.types.js";
import "@stores/components/stores-list.element.js";
import type { MerchelloStoresListElement } from "@stores/components/stores-list.element.js";

function createStore(id: string, overrides: Partial<StoreSummaryDto> = {}): StoreSummaryDto {
  return {
    id,
    storeKey: id,
    displayName: `Store ${id}`,
    storeCurrencyCode: "USD",
    storeCurrencySymbol: "$",
    defaultShippingCountry: "US",
    storeMode: 0,
    isDefault: false,
    isActive: true,
    sortOrder: 0,
    domainCount: 1,
    domainSummaries: [],
    restrictCatalogToAssignedProducts: false,
    restrictWarehousesToAssigned: false,
    allowedUserGroupKeys: [],
    dateCreatedUtc: "2026-01-01T00:00:00Z",
    dateUpdatedUtc: "2026-01-01T00:00:00Z",
    ...overrides,
  };
}

const defaultStore = createStore("store-default", { isDefault: true });
const ukStore = createStore("store-uk");
const archivedStore = createStore("store-archived", { isActive: false });

function createDetail(summary: StoreSummaryDto): StoreDetailDto {
  return {
    ...summary,
    storeName: summary.displayName,
    storeEmail: null,
    storeWebsiteUrl: null,
    domains: [
      {
        id: "dom-1",
        storeId: summary.id,
        umbracoRootKey: null,
        hostname: "uk.example.com",
        pathPrefix: null,
        culture: null,
        isPrimary: true,
      },
    ],
    assignedProductRootIds: ["root-1"],
    assignedProducts: [{ productRootId: "root-1", name: "Jacket", sku: "JKT", productTypeName: "Apparel" }],
    assignedWarehouseIds: [],
    providerOverrides: [],
  };
}

async function settle(el: MerchelloStoresListElement): Promise<void> {
  for (let i = 0; i < 6; i++) {
    await new Promise((resolve) => setTimeout(resolve, 0));
    await el.updateComplete;
  }
}

function buttonByLabel(el: MerchelloStoresListElement, label: string): HTMLElement | null {
  return el.shadowRoot!.querySelector(`uui-button[label="${label}"]`);
}

interface StoresListDetailAccess {
  _activeTab: "general" | "domains" | "catalog" | "providers";
  _selectStore(storeId: string): Promise<void>;
}

/** Opens a store's inspector tab through the element's own handlers (no synthetic clicks: jsdom lacks router/popover APIs). */
async function openTab(el: MerchelloStoresListElement, tab: "domains" | "catalog"): Promise<void> {
  const access = el as unknown as StoresListDetailAccess;
  await access._selectStore(ukStore.id);
  access._activeTab = tab;
  await settle(el);
}

function grantSettingsWrite(isAdmin: boolean): void {
  applyCurrentUserPermissions({
    hasSectionAccess: true,
    isAdmin,
    permissions: [
      MERCHELLO_PERMISSIONS.settingsRead,
      MERCHELLO_PERMISSIONS.settingsWrite,
      MERCHELLO_PERMISSIONS.catalogRead,
    ],
  });
}

async function mount(): Promise<MerchelloStoresListElement> {
  const el = document.createElement("merchello-stores-list") as MerchelloStoresListElement;
  document.body.appendChild(el);
  await settle(el);
  return el;
}

describe("C-07: stores list gates administrator-only store controls on isAdmin", () => {
  const originalAttachInternals = HTMLElement.prototype.attachInternals;
  const originalScrollIntoView = Element.prototype.scrollIntoView;
  const originalHidePopover = HTMLElement.prototype.hidePopover;
  const originalShowPopover = HTMLElement.prototype.showPopover;

  beforeEach(() => {
    // jsdom lacks scrollIntoView and the Popover API the real uui-tab-group uses for its overflow menu.
    Element.prototype.scrollIntoView = vi.fn();
    HTMLElement.prototype.hidePopover = vi.fn();
    HTMLElement.prototype.showPopover = vi.fn();
    // jsdom's ElementInternals lacks the form-association API the real uui-input/uui-toggle use.
    HTMLElement.prototype.attachInternals = () =>
      ({
        setFormValue: vi.fn(),
        setValidity: vi.fn(),
        checkValidity: () => true,
        reportValidity: () => true,
        validity: {},
        validationMessage: "",
      }) as unknown as ElementInternals;
    // jsdom has no ResizeObserver; the real uui-table cells create one.
    vi.stubGlobal(
      "ResizeObserver",
      class {
        observe(): void {}
        unobserve(): void {}
        disconnect(): void {}
      },
    );

    applyAccessibleStoresSnapshot({
      isMultiStore: true,
      canSwitchStores: true,
      canViewAllStores: true,
      defaultStoreId: defaultStore.id,
      stores: [defaultStore, ukStore],
    });
    vi.spyOn(MerchelloApi, "getStores").mockResolvedValue({ data: [defaultStore, ukStore, archivedStore] });
    vi.spyOn(MerchelloApi, "getWarehousesList").mockResolvedValue({
      data: [
        {
          id: "wh-1",
          name: "Main",
          code: "MAIN",
          serviceRegionCount: 0,
          shippingOptionCount: 0,
          dateUpdated: "2026-01-01T00:00:00Z",
        },
      ],
    });
    vi.spyOn(MerchelloApi, "getStoreManagementOptions").mockResolvedValue({
      data: { userGroups: [], umbracoRoots: [] },
    });
    vi.spyOn(MerchelloApi, "getCurrencies").mockResolvedValue({ data: [] });
    vi.spyOn(MerchelloApi, "getCountries").mockResolvedValue({ data: [] });
    vi.spyOn(MerchelloApi, "getStore").mockResolvedValue({ data: createDetail(ukStore) });
  });

  afterEach(() => {
    HTMLElement.prototype.attachInternals = originalAttachInternals;
    Element.prototype.scrollIntoView = originalScrollIntoView;
    HTMLElement.prototype.hidePopover = originalHidePopover;
    HTMLElement.prototype.showPopover = originalShowPopover;
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    resetPermissionsCache();
    resetActiveStoreCache();
    document.body.innerHTML = "";
  });

  it("hides Create Store, Archive, and Reactivate for a non-admin Settings.Write user", async () => {
    grantSettingsWrite(false);
    const el = await mount();

    expect(buttonByLabel(el, `Manage ${ukStore.displayName}`)).not.toBeNull();
    expect(buttonByLabel(el, "Create Store")).toBeNull();
    expect(buttonByLabel(el, `Archive ${ukStore.displayName}`)).toBeNull();
    expect(buttonByLabel(el, `Reactivate ${archivedStore.displayName}`)).toBeNull();
  });

  it("shows Create Store, Archive, and Reactivate for an administrator", async () => {
    grantSettingsWrite(true);
    const el = await mount();

    expect(buttonByLabel(el, "Create Store")).not.toBeNull();
    expect(buttonByLabel(el, `Archive ${ukStore.displayName}`)).not.toBeNull();
    expect(buttonByLabel(el, `Archive ${defaultStore.displayName}`)).toBeNull();
    expect(buttonByLabel(el, `Reactivate ${archivedStore.displayName}`)).not.toBeNull();
  });

  it("gates Active storefront, Default store, and Allowed User Groups on isAdmin and omits allowedUserGroupKeys for non-admin saves", async () => {
    const updateSpy = vi.spyOn(MerchelloApi, "updateStoreMetadata").mockResolvedValue({ data: ukStore });
    vi.spyOn(MerchelloApi, "getStoreManagementOptions").mockResolvedValue({
      data: {
        userGroups: [{ key: "grp-1", alias: "editors", name: "Editors" }],
        umbracoRoots: [],
      },
    });
    grantSettingsWrite(false);
    const el = await mount();
    const access = el as unknown as StoresListDetailAccess & { _handleSaveMetadata(): Promise<void> };
    await access._selectStore(ukStore.id);
    await settle(el);

    const activeToggle = el.shadowRoot!.querySelector('uui-toggle[label="Active storefront"]');
    const defaultToggle = el.shadowRoot!.querySelector('uui-toggle[label="Default store"]');
    const groupCheckbox = el.shadowRoot!.querySelector('uui-checkbox[label="Editors"]');
    expect(activeToggle?.hasAttribute("disabled")).toBe(true);
    expect(defaultToggle?.hasAttribute("disabled")).toBe(true);
    expect(groupCheckbox?.hasAttribute("disabled")).toBe(true);

    await access._handleSaveMetadata();
    expect(updateSpy).toHaveBeenCalledWith(
      ukStore.id,
      expect.objectContaining({
        allowedUserGroupKeys: undefined,
      }),
    );
  });

  it("makes domain bindings read-only for a non-admin Settings.Write user", async () => {
    grantSettingsWrite(false);
    const el = await mount();
    await openTab(el, "domains");

    expect(el.shadowRoot!.querySelector(".domain-card")).not.toBeNull();
    expect(buttonByLabel(el, "Save Domains")).toBeNull();
    expect(buttonByLabel(el, "Add Domain Binding")).toBeNull();
    expect(buttonByLabel(el, "Remove domain binding")).toBeNull();
    expect(el.shadowRoot!.querySelector(".domain-card uui-select")).toBeNull();
    const domainInputs = Array.from(el.shadowRoot!.querySelectorAll<HTMLElement>(".domain-card uui-input, .domain-card uui-toggle"));
    expect(domainInputs.length).toBeGreaterThan(0);
    expect(domainInputs.every((input) => input.hasAttribute("disabled"))).toBe(true);
  });

  it("lets an administrator edit and save domain bindings", async () => {
    grantSettingsWrite(true);
    const el = await mount();
    await openTab(el, "domains");

    expect(buttonByLabel(el, "Save Domains")).not.toBeNull();
    expect(buttonByLabel(el, "Add Domain Binding")).not.toBeNull();
    expect(buttonByLabel(el, "Remove domain binding")).not.toBeNull();
    expect(el.shadowRoot!.querySelector(".domain-card uui-select")).not.toBeNull();
    const domainInputs = Array.from(el.shadowRoot!.querySelectorAll<HTMLElement>(".domain-card uui-input, .domain-card uui-toggle"));
    expect(domainInputs.some((input) => input.hasAttribute("disabled"))).toBe(false);
  });

  it("makes catalogue and warehouse scoping read-only for a non-admin Settings.Write user", async () => {
    grantSettingsWrite(false);
    const el = await mount();
    await openTab(el, "catalog");

    expect(el.shadowRoot!.querySelector(".assigned-product-row")).not.toBeNull();
    expect(buttonByLabel(el, "Save catalogue and warehouse scoping")).toBeNull();
    expect(buttonByLabel(el, "Select products")).toBeNull();
    expect(buttonByLabel(el, "Remove Jacket")).toBeNull();
    const scopingToggles = Array.from(el.shadowRoot!.querySelectorAll<HTMLElement>(".scoping-editor uui-toggle"));
    expect(scopingToggles.length).toBe(2);
    expect(scopingToggles.every((toggle) => toggle.hasAttribute("disabled"))).toBe(true);
  });

  it("lets an administrator edit and save catalogue and warehouse scoping", async () => {
    grantSettingsWrite(true);
    const el = await mount();
    await openTab(el, "catalog");

    expect(buttonByLabel(el, "Save catalogue and warehouse scoping")).not.toBeNull();
    expect(buttonByLabel(el, "Select products")).not.toBeNull();
    expect(buttonByLabel(el, "Remove Jacket")).not.toBeNull();
    const scopingToggles = Array.from(el.shadowRoot!.querySelectorAll<HTMLElement>(".scoping-editor uui-toggle"));
    expect(scopingToggles.some((toggle) => toggle.hasAttribute("disabled"))).toBe(false);
  });
});
