import { describe, expect, it, vi, beforeEach } from "vitest";
import type { ProviderCategoryDefinition } from "@providers/types/provider-category.types.js";

const storeStateMocks = vi.hoisted(() => ({
  isMultiStore: true,
  activeStoreId: "all" as string | undefined,
  stores: [] as Array<{
    id: string;
    storeKey: string;
    displayName: string;
    storeCurrencyCode: string;
    storeCurrencySymbol: string;
    storeMode: number;
    isDefault: boolean;
  }>,
  switchStore: vi.fn(),
  isSimpleMode: false,
  activeCategory: undefined as ProviderCategoryDefinition | undefined,
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    addController(): void {}
    requestUpdate(): void {}
    get updateComplete(): Promise<boolean> {
      return Promise.resolve(true);
    }
  }

  return {
    LitElement: TestLitElement,
    html: (strings: TemplateStringsArray, ...values: unknown[]) =>
      strings.reduce((acc, s, i) => acc + s + (i < values.length ? String(values[i] ?? "") : ""), ""),
    css: () => "",
    nothing: "",
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }
      return target;
    },
    state: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({
  UmbLitElement: class extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    addController(): void {}
    consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
      if (String(token).includes("ProviderCategoryWorkspaceContext") && storeStateMocks.activeCategory) {
        callback({ category: storeStateMocks.activeCategory });
      }
    }
    requestUpdate(): void {}
    get updateComplete(): Promise<boolean> {
      return Promise.resolve(true);
    }
  },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@providers/contexts/provider-category-workspace.context-token.js", () => ({
  MERCHELLO_PROVIDER_CATEGORY_WORKSPACE_CONTEXT: Symbol("MerchelloProviderCategoryWorkspaceContext"),
}));

vi.mock("@api/store-settings.js", () => ({
  subscribeStoreSettings: (listener: (settings: { isSimpleMode: boolean }) => void) => {
    listener({ isSimpleMode: storeStateMocks.isSimpleMode });
    return () => {};
  },
}));

vi.mock("@mcp/modals/mcp-provider-handoff-modal.token.js", () => ({
  MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL: Symbol("MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL"),
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getStoresListHref: () => "#/stores",
  getProvidersListHref: () => "#/providers",
  getStoreSettingsTabHref: (tab: string) => `#/settings/${tab}`,
}));

vi.mock("@localization/utils/localize.js", () => ({
  localizeTerm: (_host: unknown, _key: string, fallback: string, ...args: unknown[]) =>
    args.reduce<string>((acc, val, idx) => acc.replace(`%${idx}%`, String(val ?? "")), fallback),
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
  getAccessibleStores: vi.fn().mockResolvedValue({
    loaded: true,
    isMultiStore: true,
    canSwitchStores: true,
    canViewAllStores: true,
    defaultStoreId: "default",
    activeStoreId: "default",
    activeStore: null,
    stores: [],
  }),
  setActiveStore: vi.fn().mockResolvedValue({}),
}));

vi.mock("@stores/controllers/active-store.controller.js", () => ({
  MerchelloActiveStoreController: class {
    get isMultiStore() {
      return storeStateMocks.isMultiStore;
    }
    get activeStoreId() {
      return storeStateMocks.activeStoreId;
    }
    get stores() {
      return storeStateMocks.stores;
    }
    get activeStore() {
      return storeStateMocks.stores.find((s) => s.id === storeStateMocks.activeStoreId) ?? storeStateMocks.stores[0] ?? null;
    }
    switchStore(id: string) {
      return storeStateMocks.switchStore(id);
    }
  },
}));

import { MerchelloProvidersWorkspaceEditorElement } from "./providers-workspace-editor.element.js";
import { getProviderCategoryByKey } from "@providers/types/provider-category.types.js";

describe("MerchelloProvidersWorkspaceEditorElement", () => {
  beforeEach(() => {
    storeStateMocks.switchStore.mockReset();
    storeStateMocks.isMultiStore = true;
    storeStateMocks.activeStoreId = "all";
    storeStateMocks.isSimpleMode = false;
    storeStateMocks.activeCategory = undefined;
  });

  it("blocks Global Defaults workspace and prompts store selection when restricted All Stores user lacks Default Store access", () => {
    storeStateMocks.stores = [
      {
        id: "store-b-id",
        storeKey: "store-b",
        displayName: "Store B",
        storeCurrencyCode: "EUR",
        storeCurrencySymbol: "€",
        storeMode: 0,
        isDefault: false,
      },
      {
        id: "store-c-id",
        storeKey: "store-c",
        displayName: "Store C",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        storeMode: 0,
        isDefault: false,
      },
    ];

    const el = new MerchelloProvidersWorkspaceEditorElement();
    const rendered = String(el.render());

    expect(rendered).toContain("Select a Store to Configure");
    expect(rendered).toContain("Store B");
    expect(rendered).toContain("Store C");
    expect(rendered).not.toContain("Providers — Global Defaults");
    expect(rendered).not.toContain("<umb-workspace-editor");
  });

  it("renders Global Defaults workspace when All Stores user has Default Store access", () => {
    storeStateMocks.stores = [
      {
        id: "store-a-id",
        storeKey: "default",
        displayName: "Default Store",
        storeCurrencyCode: "USD",
        storeCurrencySymbol: "$",
        storeMode: 0,
        isDefault: true,
      },
      {
        id: "store-b-id",
        storeKey: "store-b",
        displayName: "Store B",
        storeCurrencyCode: "EUR",
        storeCurrencySymbol: "€",
        storeMode: 0,
        isDefault: false,
      },
    ];

    const el = new MerchelloProvidersWorkspaceEditorElement();
    const rendered = String(el.render());

    expect(rendered).toContain("<umb-workspace-editor");
    expect(rendered).toContain("Providers — Global Defaults");
  });

  it("renders child provider category headline with back-path and Store Overrides scope", () => {
    storeStateMocks.activeCategory = getProviderCategoryByKey("payments");
    storeStateMocks.activeStoreId = "store-b-id";
    storeStateMocks.stores = [
      {
        id: "store-a-id",
        storeKey: "default",
        displayName: "Default Store",
        storeCurrencyCode: "USD",
        storeCurrencySymbol: "$",
        storeMode: 1,
        isDefault: true,
      },
      {
        id: "store-b-id",
        storeKey: "store-b",
        displayName: "UK Store",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        storeMode: 1,
        isDefault: false,
      },
    ];

    const el = new MerchelloProvidersWorkspaceEditorElement();
    const rendered = String(el.render());

    expect(rendered).toContain("Payments — UK Store (Store Overrides)");
    expect(rendered).toContain("back-path=#/providers");
    expect(rendered).toContain('<h3 slot="header" class="workspace-header-headline"');
  });

  it("renders Enterprise Mode Required notice when Fulfilment is opened in Simple Mode", () => {
    storeStateMocks.isMultiStore = false;
    storeStateMocks.isSimpleMode = true;
    storeStateMocks.activeCategory = getProviderCategoryByKey("fulfilment");

    const el = new MerchelloProvidersWorkspaceEditorElement();
    el.connectedCallback();
    const rendered = String(el.render());

    expect(rendered).toContain("Enterprise Mode Required");
    expect(rendered).toContain("All Providers");
    expect(rendered).not.toContain("<umb-workspace-editor");
    el.disconnectedCallback();
  });
});
