import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getSearchProviders: vi.fn(),
  getSearchIndexStats: vi.fn(),
  saveSearchProviderSettings: vi.fn(),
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

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn(),
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  getActiveStoreId: () => undefined,
  getActiveStore: () => null,
  getActiveStoreState: () => ({
    activeStoreId: undefined,
    stores: [],
    isMultiStoreActive: false,
    isAllStores: false,
  }),
  getAccessibleStores: vi.fn().mockResolvedValue([]),
  isMultiStoreActive: () => false,
  isAllStoresSelected: () => false,
  subscribeActiveStore: () => () => {},
  areAccessibleStoresLoaded: () => true,
  areStoresLoaded: () => true,
}));

import { MerchelloSearchProvidersTabElement } from "@settings/components/search-providers-tab.element.js";

describe("search providers tab", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.getSearchIndexStats.mockResolvedValue({
      data: {
        providerKey: "algolia",
        indexedDocumentCount: 10,
        lastRebuiltUtc: null,
        isHealthy: true,
      },
    });
    apiMocks.getSearchProviders.mockResolvedValue({
      data: [
        {
          key: "algolia",
          displayName: "Algolia",
          description: "Algolia search",
          isActive: true,
          configuration: {
            appId: "APP123",
            apiKey: "********",
          },
          configurationFields: [
            { key: "appId", label: "Application ID", isSensitive: false, isRequired: true },
            { key: "apiKey", label: "Admin API Key", isSensitive: true, isRequired: true },
          ],
        },
      ],
    });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("S13-04: initializes masked sensitive fields to empty string with keep-existing placeholder", async () => {
    const el = new MerchelloSearchProvidersTabElement();
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const draftConfigs = (el as unknown as { _draftConfigs: Record<string, Record<string, string>> })._draftConfigs;
    expect(draftConfigs.algolia.appId).toBe("APP123");
    expect(draftConfigs.algolia.apiKey).toBe("");

    const inputs = Array.from(el.shadowRoot?.querySelectorAll("uui-input") ?? []);
    const passwordInput = inputs.find((i) => i.getAttribute("type") === "password") as
      | (HTMLElement & { value?: string })
      | undefined;
    expect(passwordInput).toBeDefined();
    expect(passwordInput?.value).toBe("");
    expect(passwordInput?.getAttribute("placeholder")).toContain("Leave blank to keep existing secret");
  });

  it("renders an error banner with Retry instead of a fake Healthy badge when loading fails", async () => {
    apiMocks.getSearchProviders.mockResolvedValueOnce({
      error: new Error("Search service offline"),
    });

    const el = new MerchelloSearchProvidersTabElement();
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const alert = el.shadowRoot?.querySelector(".error-banner");
    expect(alert?.textContent).toContain("Search service offline");
    expect(el.shadowRoot?.textContent).not.toContain("Healthy");
  });
});
