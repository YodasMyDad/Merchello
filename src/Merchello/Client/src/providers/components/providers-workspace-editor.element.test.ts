import { describe, expect, it, vi, beforeEach } from "vitest";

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
  };
});

vi.mock("@umbraco-cms/backoffice/lit-element", () => ({
  UmbLitElement: class extends HTMLElement {
    addController(): void {}
    consumeContext(): void {}
    requestUpdate(): void {}
    get updateComplete(): Promise<boolean> {
      return Promise.resolve(true);
    }
  },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@mcp/modals/mcp-provider-handoff-modal.token.js", () => ({
  MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL: Symbol("MERCHELLO_MCP_PROVIDER_HANDOFF_MODAL"),
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getStoresListHref: () => "#/stores",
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
      return storeStateMocks.stores[0] ?? null;
    }
    switchStore(id: string) {
      return storeStateMocks.switchStore(id);
    }
  },
}));

import { MerchelloProvidersWorkspaceEditorElement } from "./providers-workspace-editor.element.js";

describe("MerchelloProvidersWorkspaceEditorElement", () => {
  beforeEach(() => {
    storeStateMocks.switchStore.mockReset();
    storeStateMocks.isMultiStore = true;
    storeStateMocks.activeStoreId = "all";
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
});
