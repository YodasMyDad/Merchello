import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { StoreConfigurationDto } from "@settings/types/store-configuration.types.js";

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
vi.mock("@umbraco-cms/backoffice/imaging", () => ({}));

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
    permissions: ["Merchello.Settings.Write"],
  })),
  getCurrentPermissionsUserId: () => "user-1",
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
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

function createEmailBrandingConfig(overrides?: {
  headerBackgroundColor?: string | null;
  headerLogoMediaKey?: string | null;
  primaryColor?: string;
  logoMaxWidth?: number;
}): StoreConfigurationDto {
  return {
    storeKey: "default",
    store: {
      name: "Atelier Goods",
      email: "hello@atelier.example",
      invoiceNumberPrefix: "INV-",
      websiteUrl: "https://atelier.example",
      logoMediaKey: null,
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
      requireMarketingDoubleOptIn: false,
      orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
    },
    abandonedCheckout: {},
    email: {
      defaultFromAddress: "orders@atelier.example",
      defaultFromName: "Atelier",
      defaultReplyToAddress: null,
      headerLogoMediaKey: overrides?.headerLogoMediaKey ?? null,
      headerBackgroundColor: overrides?.headerBackgroundColor ?? "#ffffff",
      logoMaxWidth: overrides?.logoMaxWidth ?? 150,
      defaultFooterText: "Handmade in Manchester",
      socialLinks: [{ platform: "Website", label: "Visit Us", url: "https://atelier.example" }],
      theme: {
        primaryColor: overrides?.primaryColor ?? "#f8fafc",
        textColor: "#1f2937",
        backgroundColor: "#f3f4f6",
        fontFamily: "Arial, sans-serif",
        secondaryTextColor: "#6b7280",
        contentBackgroundColor: "#ffffff",
      },
    },
    ucp: {},
  } as unknown as StoreConfigurationDto;
}

describe("store-configuration-tabs Email Branding UX & WCAG contrast", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    window.history.replaceState({}, "", "/?tab=email");
    apiMocks.getDescriptionEditorSettings.mockResolvedValue({ data: null });
    apiMocks.getCountries.mockResolvedValue({ data: [] });
    apiMocks.getCurrencies.mockResolvedValue({ data: [] });
    apiMocks.getEmailSmtpStatus.mockResolvedValue({ data: null });
  });

  afterEach(() => {
    document.body.innerHTML = "";
    window.history.replaceState({}, "", "/");
  });

  it("allows typing 2 -> 20 -> 200 into Logo Max Width without mid-keystroke clamping, and clamps on blur", async () => {
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({
      data: createEmailBrandingConfig({ logoMaxWidth: 150 }),
    });

    const el = new MerchelloStoreConfigurationTabsElement();
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const widthInput = el.shadowRoot?.querySelector<HTMLInputElement>('uui-input[type="number"][min="40"][max="400"]');
    expect(widthInput).not.toBeNull();

    // Type "2" -> stays "2" (not clamped to 40!) and renders inline range error
    widthInput!.value = "2";
    widthInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(widthInput!.value).toBe("2");
    expect(el.shadowRoot?.querySelector(".field-error")?.textContent).toContain("40");

    // Continue typing "20" -> still "20"
    widthInput!.value = "20";
    widthInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(widthInput!.value).toBe("20");

    // Finish typing "200" -> valid, error clears, config updates to 200
    widthInput!.value = "200";
    widthInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    expect(widthInput!.value).toBe("200");
    expect(el.shadowRoot?.querySelector(".field-error")).toBeNull();
    expect(
      (el as unknown as { _configuration: StoreConfigurationDto })._configuration.email.logoMaxWidth,
    ).toBe(200);

    // Out-of-range value clamps cleanly on blur
    widthInput!.value = "500";
    widthInput!.dispatchEvent(new Event("input", { bubbles: true }));
    widthInput!.dispatchEvent(new Event("blur", { bubbles: true }));
    await el.updateComplete;
    expect(widthInput!.value).toBe("400");
    expect(
      (el as unknown as { _configuration: StoreConfigurationDto })._configuration.email.logoMaxWidth,
    ).toBe(400);
  });

  it("renders high-contrast dark text on light header/button backgrounds, shows header logo thumbnail, and includes visible Remove text on social link button", async () => {
    const logoKey = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
    apiMocks.getStoreConfiguration.mockResolvedValueOnce({
      data: createEmailBrandingConfig({
        headerBackgroundColor: "#ffffff",
        primaryColor: "#f8fafc",
        headerLogoMediaKey: logoKey,
      }),
    });

    const el = new MerchelloStoreConfigurationTabsElement();
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const previewHeader = el.shadowRoot?.querySelector<HTMLElement>(".preview-header");
    expect(previewHeader).not.toBeNull();
    expect(previewHeader?.getAttribute("style")?.toLowerCase()).toContain("color:#111827");

    const previewLogo = previewHeader?.querySelector("umb-imaging-thumbnail");
    expect(previewLogo).not.toBeNull();

    const previewButton = el.shadowRoot?.querySelector<HTMLElement>(".preview-button");
    expect(previewButton?.getAttribute("style")?.toLowerCase()).toContain("color:#111827");

    // Remove button on social link row has visible text label (not icon-only)
    const removeBtn = el.shadowRoot?.querySelector('.social-link-row uui-button[color="danger"]');
    expect(removeBtn).not.toBeNull();
    expect(removeBtn?.textContent).toContain("Remove");

    // Email header bg description accurately references Primary Colour
    const headerBgLayout = Array.from(
      el.shadowRoot?.querySelectorAll<HTMLElement & { label?: string; description?: string }>("umb-property-layout") ?? [],
    ).find((l) => (l.label ?? l.getAttribute("label") ?? "").includes("Email Header Background"));
    expect(headerBgLayout?.description ?? headerBgLayout?.getAttribute("description")).toContain("Primary Colour");
  });
});
