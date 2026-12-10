import { afterEach, beforeAll, describe, expect, it, vi } from "vitest";
import type { UmbEntryPointOnInit, UmbEntryPointOnUnload } from "@umbraco-cms/backoffice/extension-api";

vi.mock("@umbraco-cms/backoffice/auth", () => ({
  UMB_AUTH_CONTEXT: Symbol("UMB_AUTH_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/current-user", () => ({
  UMB_CURRENT_USER_CONTEXT: Symbol("UMB_CURRENT_USER_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/localization-api", () => ({
  umbLocalizationManager: {
    documentLanguage: "en-gb",
    localizations: new Map(),
    fallback: undefined,
  },
}));

vi.mock("@api/merchello-api.js", () => ({
  setApiConfig: vi.fn(),
}));

vi.mock("@api/store-settings.js", () => ({
  preloadSettings: vi.fn(),
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  preloadPermissions: vi.fn(),
  setCurrentPermissionsUserId: vi.fn(),
}));

import { onInit, onUnload } from "@entrypoints/entrypoint.js";

interface TestController {
  hostDisconnected?: () => void;
}

class MockLitElement extends HTMLElement {
  private readonly _controllers: TestController[] = [];

  constructor() {
    super();
    this.attachShadow({ mode: "open" });
  }

  addController(controller: TestController): void {
    this._controllers.push(controller);
  }

  connectedCallback(): void {
    this.render();
  }

  disconnectedCallback(): void {
    this._controllers.forEach((controller) => controller.hostDisconnected?.());
  }

  render(): unknown {
    return null;
  }
}

class MockUuiSelect extends MockLitElement {}

class MockUuiModalDialog extends MockLitElement {}

class MockShadowHost extends HTMLElement {
  constructor() {
    super();
    this.attachShadow({ mode: "open" });
  }
}

const createHost = (): Parameters<UmbEntryPointOnInit>[0] =>
  ({
    consumeContext: vi.fn(),
  }) as unknown as Parameters<UmbEntryPointOnInit>[0];

const createRegistry = (): Parameters<UmbEntryPointOnInit>[1] =>
  ({}) as unknown as Parameters<UmbEntryPointOnInit>[1];

const hasInjectedStyle = (root: ShadowRoot | null, styleId: string, cssFragment: string): boolean => {
  if (!root) return false;
  if (root.getElementById(styleId)?.textContent?.includes(cssFragment)) {
    return true;
  }
  if ("adoptedStyleSheets" in root && Array.isArray(root.adoptedStyleSheets)) {
    return root.adoptedStyleSheets.some((sheet) => {
      try {
        return Array.from(sheet.cssRules).some((rule) => rule.cssText.includes(cssFragment));
      } catch {
        return false;
      }
    });
  }
  return false;
};

describe("entrypoint UI fixes", () => {
  beforeAll(() => {
    if (!customElements.get("uui-select")) {
      customElements.define("uui-select", MockUuiSelect);
    }
    if (!customElements.get("uui-modal-dialog")) {
      customElements.define("uui-modal-dialog", MockUuiModalDialog);
    }
    if (!customElements.get("merchello-test-host")) {
      customElements.define("merchello-test-host", class extends MockShadowHost {});
    }
    if (!customElements.get("umb-test-host")) {
      customElements.define("umb-test-host", class extends MockShadowHost {});
    }
    if (!customElements.get("umb-modal-test-wrapper")) {
      customElements.define("umb-modal-test-wrapper", class extends MockShadowHost {});
    }
  });

  afterEach(() => {
    onUnload(createHost() as Parameters<UmbEntryPointOnUnload>[0], createRegistry() as Parameters<UmbEntryPointOnUnload>[1]);
    document.body.innerHTML = "";
  });

  it("applies uui-select caret fix only inside merchello-* hosts", () => {
    onInit(createHost(), createRegistry());

    const merchelloHost = document.createElement("merchello-test-host");
    const merchelloSelect = document.createElement("uui-select");
    merchelloHost.shadowRoot!.appendChild(merchelloSelect);
    document.body.appendChild(merchelloHost);

    const umbHost = document.createElement("umb-test-host");
    const umbSelect = document.createElement("uui-select");
    umbHost.shadowRoot!.appendChild(umbSelect);
    document.body.appendChild(umbHost);

    expect(hasInjectedStyle(merchelloSelect.shadowRoot, "merchello-select-caret-fix", "appearance: none")).toBe(true);
    expect(hasInjectedStyle(merchelloSelect.shadowRoot, "merchello-select-caret-fix", "::picker-icon")).toBe(true);
    expect(hasInjectedStyle(umbSelect.shadowRoot, "merchello-select-caret-fix", "appearance: none")).toBe(false);
  });

  it("marks and styles uui-modal-dialog inside shadow DOM when a merchello-* modal is appended inside a wrapper div", async () => {
    onInit(createHost(), createRegistry());

    const umbModal = document.createElement("umb-modal-test-wrapper");
    const dialog = document.createElement("uui-modal-dialog");
    const routerWrapper = document.createElement("div");
    routerWrapper.style.display = "contents";
    dialog.appendChild(routerWrapper);
    umbModal.shadowRoot!.appendChild(dialog);
    document.body.appendChild(umbModal);

    expect(dialog.hasAttribute("data-merchello-dialog")).toBe(false);

    const merchelloModal = document.createElement("merchello-create-upsell-modal");
    routerWrapper.appendChild(merchelloModal);

    await Promise.resolve();

    expect(dialog.hasAttribute("data-merchello-dialog")).toBe(true);
    expect(hasInjectedStyle(dialog.shadowRoot, "merchello-modal-width", "data-merchello-dialog")).toBe(true);
  });

  it("leaves non-Merchello uui-modal-dialog instances untouched", async () => {
    onInit(createHost(), createRegistry());

    const umbModal = document.createElement("umb-modal-test-wrapper");
    const dialog = document.createElement("uui-modal-dialog");
    const routerWrapper = document.createElement("div");
    routerWrapper.appendChild(document.createElement("umb-confirm-modal"));
    dialog.appendChild(routerWrapper);
    umbModal.shadowRoot!.appendChild(dialog);
    document.body.appendChild(umbModal);

    await Promise.resolve();

    expect(dialog.hasAttribute("data-merchello-dialog")).toBe(false);
    expect(hasInjectedStyle(dialog.shadowRoot, "merchello-modal-width", "data-merchello-dialog")).toBe(false);
  });

  it("stops patching new elements after onUnload", () => {
    onInit(createHost(), createRegistry());
    onUnload(createHost() as Parameters<UmbEntryPointOnUnload>[0], createRegistry() as Parameters<UmbEntryPointOnUnload>[1]);

    const merchelloHost = document.createElement("merchello-test-host");
    const select = document.createElement("uui-select");
    merchelloHost.shadowRoot!.appendChild(select);
    document.body.appendChild(merchelloHost);

    expect(hasInjectedStyle(select.shadowRoot, "merchello-select-caret-fix", "appearance: none")).toBe(false);
  });
});
