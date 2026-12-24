import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { StoreConfigurationDto } from "@settings/types/store-configuration.types.js";

const permissionsState = vi.hoisted(() => ({
  canWriteSettings: true,
}));

const apiMocks = vi.hoisted(() => ({
  getStoreConfiguration: vi.fn(),
  changeStoreConfiguration: vi.fn(),
  getDescriptionEditorSettings: vi.fn(),
  getCountries: vi.fn(),
  getCurrencies: vi.fn(),
  getEmailSmtpStatus: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UmbModalToken: class {
    constructor(public readonly alias: string) {}
  },
  umbOpenModal: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/data-type", () => ({
  UmbDataTypeDetailRepository: class {
    requestByUnique = vi.fn(async () => ({ error: null }));
  },
}));

vi.mock("@umbraco-cms/backoffice/property-editor", () => ({
  UmbPropertyEditorConfigCollection: class {
    constructor(public readonly items: unknown[] = []) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/tiptap", () => ({}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  refreshStoreSettings: vi.fn(),
  requestMerchelloTreeReload: vi.fn(),
  getCurrencyCode: () => "USD",
  getCurrencySymbol: () => "$",
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
  getActiveStoreId: () => "store-a",
  areAccessibleStoresLoaded: () => true,
  getAccessibleStores: vi.fn(async () => []),
  getActiveStoreState: () => ({
    activeStoreId: "store-a",
    stores: [],
    isMultiStore: false,
    isLoaded: true,
    activeStore: undefined,
  }),
  getStores: () => [],
  getActiveStore: () => undefined,
  setActiveStore: vi.fn(),
  subscribeActiveStore: () => () => {},
  loadStores: vi.fn(async () => []),
  isMultiStoreMode: () => false,
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn(async () => ({
    permissions: permissionsState.canWriteSettings ? ["Merchello.Settings.Write"] : [],
  })),
  getCurrentPermissionsUserId: () => "user-1",
  subscribePermissions: () => () => {},
  hasPermission: (perm: string) =>
    perm === "Merchello.Settings.Write" ? permissionsState.canWriteSettings : true,
  hasAnyPermission: () => permissionsState.canWriteSettings,
  hasAllPermissions: () => permissionsState.canWriteSettings,
}));

if (typeof globalThis.ResizeObserver === "undefined") {
  (globalThis as unknown as Record<string, unknown>).ResizeObserver = class {
    observe(): void {}
    unobserve(): void {}
    disconnect(): void {}
  };
}

if (typeof HTMLElement !== "undefined") {
  const proto = HTMLElement.prototype as unknown as Record<string, unknown>;
  if (typeof proto.hidePopover !== "function") {
    proto.hidePopover = () => {};
  }
  if (typeof proto.showPopover !== "function") {
    proto.showPopover = () => {};
  }
  HTMLElement.prototype.attachInternals = function () {
    return {
      setFormValue: () => {},
      setValidity: () => {},
      checkValidity: () => true,
      reportValidity: () => true,
      states: new Set(),
      form: null,
      labels: [],
      shadowRoot: null,
      validationMessage: "",
      validity: { valid: true },
      willValidate: false,
    } as unknown as ElementInternals;
  };
}

import { MerchelloStoreConfigurationTabsElement } from "@settings/components/store-configuration-tabs.element.js";

function createCheckoutConfig(requireDoubleOptIn: boolean, websiteUrl: string | null): StoreConfigurationDto {
  return {
    storeKey: "default",
    store: {
      name: "Demo Store",
      invoiceNumberPrefix: "INV-",
      websiteUrl,
    },
    invoiceReminders: {},
    policies: {},
    checkout: {
      primaryColor: "#000000",
      accentColor: "#2563eb",
      backgroundColor: "#ffffff",
      textColor: "#111827",
      errorColor: "#dc2626",
      headingFontFamily: "Inter",
      bodyFontFamily: "Inter",
      logoPosition: "Left",
      logoMaxWidth: 200,
      billingPhoneRequired: false,
      requireMarketingDoubleOptIn: requireDoubleOptIn,
      orderTerms: {
        showCheckbox: false,
        checkboxText: "",
        checkboxRequired: false,
      },
    },
    abandonedCheckout: {},
    email: { theme: {} },
    ucp: {},
  } as unknown as StoreConfigurationDto;
}

describe("store-configuration-tabs Checkout tab RBAC & double opt-in guidance (P1-05)", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    permissionsState.canWriteSettings = true;
    window.history.replaceState({}, "", "/?tab=checkout");
    apiMocks.getDescriptionEditorSettings.mockResolvedValue({ data: null });
    apiMocks.getCountries.mockResolvedValue({ data: [] });
    apiMocks.getCurrencies.mockResolvedValue({ data: [] });
    apiMocks.getEmailSmtpStatus.mockResolvedValue({ data: null });
  });

  afterEach(() => {
    document.body.innerHTML = "";
    window.history.replaceState({}, "", "/");
  });

  it("renders Email notice and blank Website URL warning when double opt-in is enabled without websiteUrl", async () => {
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({
      data: createCheckoutConfig(true, ""),
    });

    const el = new MerchelloStoreConfigurationTabsElement();
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const notice = el.shadowRoot?.querySelector(".double-optin-notice");
    expect(notice).not.toBeNull();
    expect(notice?.textContent).toContain("Customer Marketing Confirmation");
    expect(notice?.querySelector("a")?.textContent).toContain("Merchello > Emails");

    const warning = el.shadowRoot?.querySelector(".double-optin-warning");
    expect(warning).not.toBeNull();
    expect(warning?.textContent).toContain("Store Website URL is currently blank");
    expect(warning?.textContent).toContain("Store tab");
  });

  it("hides blank Website URL warning when websiteUrl is configured, and enforces readonly on all Checkout umb-properties without settingsWrite", async () => {
    permissionsState.canWriteSettings = false;
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({
      data: createCheckoutConfig(true, "https://shop.example.com"),
    });

    const el = new MerchelloStoreConfigurationTabsElement();
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".double-optin-notice")).not.toBeNull();
    expect(el.shadowRoot?.querySelector(".double-optin-warning")).toBeNull();

    const checkoutProperties = Array.from(el.shadowRoot?.querySelectorAll("umb-property") ?? []);
    expect(checkoutProperties.length).toBeGreaterThan(5);
    for (const prop of checkoutProperties) {
      expect(prop.hasAttribute("readonly")).toBe(true);
    }
  });
});
