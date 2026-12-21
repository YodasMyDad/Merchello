import { beforeEach, describe, expect, it, vi } from "vitest";
import type { SettingsAreaDefinition } from "@settings/types/settings-area.types.js";

const mockState = vi.hoisted(() => ({
  isMultiStore: false,
  activeStoreId: "store-a" as string | undefined,
  stores: [] as Array<{
    id: string;
    storeKey: string;
    displayName: string;
    storeCurrencyCode: string;
    storeCurrencySymbol: string;
    storeMode: number;
    isDefault: boolean;
  }>,
  canWrite: true,
  activeArea: undefined as SettingsAreaDefinition | undefined,
  switchStore: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    addController(): void {}
    requestUpdate(): void {}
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
    addController(): void {}
    consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
      if (String(token).includes("SettingsAreaWorkspaceContext") && mockState.activeArea) {
        callback({ area: mockState.activeArea });
      }
    }
    requestUpdate(): void {}
  },
}));

vi.mock("@settings/contexts/store-settings-area-workspace.context-token.js", () => ({
  MERCHELLO_SETTINGS_AREA_WORKSPACE_CONTEXT: Symbol("MerchelloSettingsAreaWorkspaceContext"),
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return mockState.canWrite;
    }
  },
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
}));

vi.mock("@stores/controllers/active-store.controller.js", () => ({
  MerchelloActiveStoreController: class {
    get isMultiStore() {
      return mockState.isMultiStore;
    }
    get activeStoreId() {
      return mockState.activeStoreId;
    }
    get stores() {
      return mockState.stores;
    }
    get activeStore() {
      return mockState.stores.find((s) => s.id === mockState.activeStoreId) ?? mockState.stores[0] ?? null;
    }
    switchStore(id: string) {
      return mockState.switchStore(id);
    }
  },
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getStoreSettingsHref: () => "#/settings-root",
  getStoresListHref: () => "#/stores",
}));

vi.mock("@localization/utils/localize.js", () => ({
  lookupLocalizedTerm: () => undefined,
  localizeTerm: (_host: unknown, _key: string, fallback: string, ...args: unknown[]) =>
    args.reduce<string>((acc, val, idx) => acc.replace(`%${idx}%`, String(val ?? "")), fallback),
}));

import { MerchelloSettingsWorkspaceEditorElement } from "./settings-workspace-editor.element.js";
import { getSettingsAreaByKey } from "@settings/types/settings-area.types.js";

describe("MerchelloSettingsWorkspaceEditorElement", () => {
  beforeEach(() => {
    mockState.isMultiStore = false;
    mockState.activeStoreId = "store-a";
    mockState.stores = [];
    mockState.canWrite = true;
    mockState.activeArea = undefined;
    mockState.switchStore.mockReset();
  });

  it("renders All Stores picker guard when All Stores is active in Multi-Store mode", () => {
    mockState.isMultiStore = true;
    mockState.activeStoreId = "all";
    mockState.activeArea = getSettingsAreaByKey("checkout");
    mockState.stores = [
      {
        id: "store-a",
        storeKey: "default",
        displayName: "UK Store",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        storeMode: 1,
        isDefault: true,
      },
      {
        id: "store-b",
        storeKey: "us",
        displayName: "US Store",
        storeCurrencyCode: "USD",
        storeCurrencySymbol: "$",
        storeMode: 0,
        isDefault: false,
      },
    ];

    const el = new MerchelloSettingsWorkspaceEditorElement();
    const rendered = String(el.render());

    expect(rendered).toContain("Select a Store to Configure");
    expect(rendered).toContain("UK Store");
    expect(rendered).toContain("US Store");
    expect(rendered).not.toContain("<umb-workspace-editor");
  });

  it("renders Save footer and store-named headline for saveable child areas in Multi-Store mode", () => {
    mockState.isMultiStore = true;
    mockState.activeStoreId = "store-b";
    mockState.activeArea = getSettingsAreaByKey("checkout");
    mockState.stores = [
      {
        id: "store-a",
        storeKey: "default",
        displayName: "UK Store",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        storeMode: 1,
        isDefault: true,
      },
      {
        id: "store-b",
        storeKey: "us",
        displayName: "US Store",
        storeCurrencyCode: "USD",
        storeCurrencySymbol: "$",
        storeMode: 1,
        isDefault: false,
      },
    ];

    const el = new MerchelloSettingsWorkspaceEditorElement();
    const rendered = String(el.render());

    expect(rendered).toContain("Checkout — US Store");
    expect(rendered).toContain("Save US Store settings");
  });

  it("hides Save footer and exposes back-path on instant-save Orders & Documents area", () => {
    mockState.activeArea = getSettingsAreaByKey("orders");

    const el = new MerchelloSettingsWorkspaceEditorElement();
    const rendered = String(el.render());

    expect(rendered).toContain("Orders & Documents");
    expect(rendered).toContain("back-path=#/settings-root");
    expect(rendered).toContain('<h3 slot="header" class="workspace-header-headline"');
    expect(rendered).not.toContain("Save settings");
  });
});
