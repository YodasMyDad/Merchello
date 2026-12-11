import type {
  UmbEntryPointOnInit,
  UmbEntryPointOnUnload,
} from "@umbraco-cms/backoffice/extension-api";
import { UMB_AUTH_CONTEXT } from "@umbraco-cms/backoffice/auth";
import { UMB_CURRENT_USER_CONTEXT } from "@umbraco-cms/backoffice/current-user";
import { UMB_AUTH_SIGNALER_CONTEXT } from "@umbraco-cms/backoffice/resources";
import { umbLocalizationManager } from "@umbraco-cms/backoffice/localization-api";
import { setApiConfig } from "@api/merchello-api.js";
import { preloadSettings } from "@api/store-settings.js";
import {
  preloadPermissions,
  setCurrentPermissionsUserId,
} from "@permissions/services/permissions.store.js";
import {
  getActiveStoreId,
  preloadAccessibleStores,
  setActiveStoreUserId,
} from "@stores/services/active-store.store.js";
import { preloadLanguages } from "@localization/services/languages.store.js";
import { setLocalizationManager } from "@localization/utils/localize.js";

const MERCHELLO_MODAL_WIDTH_STYLE_ID = "merchello-modal-width";
const MERCHELLO_MODAL_DIALOG_SELECTOR = "uui-modal-dialog";
const MERCHELLO_MODAL_DIALOG_MARKER_ATTRIBUTE = "data-merchello-dialog";
const MERCHELLO_MODAL_WIDTH_STYLES = `
  :host([data-merchello-dialog]) dialog {
    box-sizing: border-box;
    max-width: calc(100vw - 2rem);
    min-width: min(var(--merchello-modal-min-width, 36rem), calc(100vw - 2rem));
  }

  @media (max-width: 768px) {
    :host([data-merchello-dialog]) dialog {
      max-width: calc(100vw - 1rem);
      min-width: calc(100vw - 1rem);
    }
  }
`;

const MERCHELLO_SELECT_FIX_STYLE_ID = "merchello-select-caret-fix";
const MERCHELLO_SELECT_FIX_STYLES = `
  :host(:not([readonly])) {
    position: relative;
  }

  #native {
    appearance: none;
    -webkit-appearance: none;
    padding-inline-end: calc(var(--uui-select-padding-x, var(--uui-size-2)) + 22px);
  }

  #native::picker-icon {
    display: none;
    content: none;
  }

  :host(:not([readonly]))::after {
    content: "";
    position: absolute;
    inset-inline-end: 10px;
    top: 50%;
    width: 12px;
    height: 12px;
    transform: translateY(-50%);
    pointer-events: none;
    background-color: var(--uui-color-text-alt, currentColor);
    -webkit-mask: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16'%3E%3Cpath fill='none' stroke='%23000' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round' d='M4 6l4 4 4-4'/%3E%3C/svg%3E") no-repeat center / contain;
    mask: url("data:image/svg+xml,%3Csvg xmlns='http://www.w3.org/2000/svg' viewBox='0 0 16 16'%3E%3Cpath fill='none' stroke='%23000' stroke-width='1.8' stroke-linecap='round' stroke-linejoin='round' d='M4 6l4 4 4-4'/%3E%3C/svg%3E") no-repeat center / contain;
  }

  :host([disabled])::after {
    opacity: 0.45;
  }
`;

interface LitLikeElement extends HTMLElement {
  render?: (...args: unknown[]) => unknown;
  addController?: (controller: { hostDisconnected?: () => void }) => void;
}

let modalWidthSheet: CSSStyleSheet | null = null;
let isModalWidthFixInstalled = false;
let originalModalDialogRender: ((...args: unknown[]) => unknown) | null = null;
let patchedModalDialogPrototype: LitLikeElement | null = null;
const modalDialogObservers = new Map<HTMLElement, MutationObserver>();
const modalDialogControllers = new WeakSet<HTMLElement>();

let selectFixSheet: CSSStyleSheet | null = null;
let isSelectFixInstalled = false;
let originalSelectRender: ((...args: unknown[]) => unknown) | null = null;
let patchedSelectPrototype: LitLikeElement | null = null;

const isInsideMerchelloHost = (element: Element): boolean => {
  let node: Node | null = element;
  while (node) {
    if (node instanceof Element && node.tagName.toLowerCase().startsWith("merchello-")) {
      return true;
    }
    if (node.parentNode) {
      node = node.parentNode;
    } else if (node instanceof ShadowRoot) {
      node = node.host;
    } else {
      node = null;
    }
  }
  return false;
};

const getSelectFixSheet = (): CSSStyleSheet | null => {
  if (selectFixSheet) return selectFixSheet;
  if (typeof CSSStyleSheet === "undefined" || !("replaceSync" in CSSStyleSheet.prototype)) {
    return null;
  }
  const sheet = new CSSStyleSheet();
  sheet.replaceSync(MERCHELLO_SELECT_FIX_STYLES);
  selectFixSheet = sheet;
  return sheet;
};

const applySelectFix = (element: Element): void => {
  if (!(element instanceof HTMLElement)) return;
  const root = element.shadowRoot;
  if (!root || !isInsideMerchelloHost(element)) return;

  const sheet = getSelectFixSheet();
  if (sheet && "adoptedStyleSheets" in root) {
    if (!root.adoptedStyleSheets.includes(sheet)) {
      root.adoptedStyleSheets = [...root.adoptedStyleSheets, sheet];
    }
    return;
  }

  if (!root.getElementById(MERCHELLO_SELECT_FIX_STYLE_ID)) {
    const style = document.createElement("style");
    style.id = MERCHELLO_SELECT_FIX_STYLE_ID;
    style.textContent = MERCHELLO_SELECT_FIX_STYLES;
    root.appendChild(style);
  }
};

const applyToTagInTree = (root: ParentNode, tagName: string, visitor: (el: Element) => void): void => {
  const elements = root.querySelectorAll("*");
  elements.forEach((el) => {
    if (el.tagName.toLowerCase() === tagName) {
      visitor(el);
    }
    if (el instanceof HTMLElement && el.shadowRoot) {
      applyToTagInTree(el.shadowRoot, tagName, visitor);
    }
  });
};

const installSelectCaretFix = (): void => {
  isSelectFixInstalled = true;

  const patchConstructor = (): void => {
    if (!isSelectFixInstalled || patchedSelectPrototype) return;
    const ctor = customElements.get("uui-select");
    if (!ctor?.prototype) return;

    const proto = ctor.prototype as LitLikeElement;
    if (typeof proto.render !== "function") return;

    const original = proto.render;
    originalSelectRender = original;
    patchedSelectPrototype = proto;

    proto.render = function (this: HTMLElement, ...args: unknown[]): unknown {
      applySelectFix(this);
      return original.apply(this, args);
    };

    applyToTagInTree(document, "uui-select", applySelectFix);
  };

  if (customElements.get("uui-select")) {
    patchConstructor();
  } else {
    void customElements.whenDefined("uui-select").then(() => {
      patchConstructor();
    });
  }
};

const uninstallSelectCaretFix = (): void => {
  isSelectFixInstalled = false;
  if (patchedSelectPrototype && originalSelectRender) {
    patchedSelectPrototype.render = originalSelectRender;
  }
  patchedSelectPrototype = null;
  originalSelectRender = null;
};

const getModalWidthSheet = (): CSSStyleSheet | null => {
  if (modalWidthSheet) return modalWidthSheet;
  if (typeof CSSStyleSheet === "undefined" || !("replaceSync" in CSSStyleSheet.prototype)) {
    return null;
  }
  const sheet = new CSSStyleSheet();
  sheet.replaceSync(MERCHELLO_MODAL_WIDTH_STYLES);
  modalWidthSheet = sheet;
  return sheet;
};

const hasMerchelloDescendant = (element: Element): boolean => {
  const descendants = element.querySelectorAll("*");
  for (let i = 0; i < descendants.length; i++) {
    if (descendants[i].tagName.toLowerCase().startsWith("merchello-")) {
      return true;
    }
  }
  return false;
};

const syncDialogWidth = (dialog: HTMLElement): void => {
  if (!hasMerchelloDescendant(dialog)) {
    dialog.removeAttribute(MERCHELLO_MODAL_DIALOG_MARKER_ATTRIBUTE);
    return;
  }

  const root = dialog.shadowRoot;
  if (root) {
    const sheet = getModalWidthSheet();
    if (sheet && "adoptedStyleSheets" in root) {
      if (!root.adoptedStyleSheets.includes(sheet)) {
        root.adoptedStyleSheets = [...root.adoptedStyleSheets, sheet];
      }
    } else if (!root.getElementById(MERCHELLO_MODAL_WIDTH_STYLE_ID)) {
      const style = document.createElement("style");
      style.id = MERCHELLO_MODAL_WIDTH_STYLE_ID;
      style.textContent = MERCHELLO_MODAL_WIDTH_STYLES;
      root.appendChild(style);
    }
  }

  dialog.setAttribute(MERCHELLO_MODAL_DIALOG_MARKER_ATTRIBUTE, "");
};

const detachModalWidthObserver = (dialog: HTMLElement): void => {
  const observer = modalDialogObservers.get(dialog);
  if (observer) {
    observer.disconnect();
    modalDialogObservers.delete(dialog);
  }
};

const attachModalWidthObserver = (element: Element): void => {
  if (!(element instanceof HTMLElement)) return;
  syncDialogWidth(element);

  if (modalDialogObservers.has(element)) return;

  const observer = new MutationObserver(() => {
    syncDialogWidth(element);
  });
  observer.observe(element, { childList: true, subtree: true });
  modalDialogObservers.set(element, observer);

  const litElement = element as LitLikeElement;
  if (typeof litElement.addController === "function" && !modalDialogControllers.has(element)) {
    modalDialogControllers.add(element);
    litElement.addController({
      hostDisconnected: () => detachModalWidthObserver(element),
    });
  }
};

const installModalWidthStyles = (): void => {
  isModalWidthFixInstalled = true;

  const patchConstructor = (): void => {
    if (!isModalWidthFixInstalled || patchedModalDialogPrototype) return;
    const ctor = customElements.get(MERCHELLO_MODAL_DIALOG_SELECTOR);
    if (!ctor?.prototype) return;

    const proto = ctor.prototype as LitLikeElement;
    if (typeof proto.render !== "function") return;

    const original = proto.render;
    originalModalDialogRender = original;
    patchedModalDialogPrototype = proto;

    proto.render = function (this: HTMLElement, ...args: unknown[]): unknown {
      attachModalWidthObserver(this);
      return original.apply(this, args);
    };

    applyToTagInTree(document, MERCHELLO_MODAL_DIALOG_SELECTOR, attachModalWidthObserver);
  };

  if (customElements.get(MERCHELLO_MODAL_DIALOG_SELECTOR)) {
    patchConstructor();
  } else {
    void customElements.whenDefined(MERCHELLO_MODAL_DIALOG_SELECTOR).then(() => {
      patchConstructor();
    });
  }
};

const uninstallModalWidthStyles = (): void => {
  isModalWidthFixInstalled = false;
  modalDialogObservers.forEach((observer) => observer.disconnect());
  modalDialogObservers.clear();

  if (patchedModalDialogPrototype && originalModalDialogRender) {
    patchedModalDialogPrototype.render = originalModalDialogRender;
  }
  patchedModalDialogPrototype = null;
  originalModalDialogRender = null;
};

let currentUserSubscription: { unsubscribe: () => void } | null = null;
let authStateSubscription: { unsubscribe: () => void } | null = null;
let isAuthAuthorized = false;
let latestUserUnique: string | null | undefined = undefined;

function preloadAuthenticatedCaches(): void {
  preloadSettings();
  preloadPermissions();
  preloadAccessibleStores();
  preloadLanguages();
  if (latestUserUnique !== undefined) {
    setCurrentPermissionsUserId(latestUserUnique);
    setActiveStoreUserId(latestUserUnique);
  }
}

// load up the manifests here
export const onInit: UmbEntryPointOnInit = (_host, _extensionRegistry) => {
  setLocalizationManager(umbLocalizationManager);
  if (typeof document !== "undefined") {
    document.documentElement.style.setProperty("--merchello-color-warning-status-background", "#8a6500");
  }
  installModalWidthStyles();
  installSelectCaretFix();

  _host.consumeContext(UMB_AUTH_CONTEXT, (authContext) => {
    authStateSubscription?.unsubscribe();
    authStateSubscription = null;
    if (!authContext) {
      isAuthAuthorized = false;
      return;
    }

    const { base, credentials } = authContext.getOpenApiConfiguration();

    setApiConfig({
      baseUrl: base ?? "",
      credentials: credentials ?? "include",
      storeId: () => getActiveStoreId(),
      isAuthorized: () => authContext.getIsAuthorized(),
    });

    if (authContext.isAuthorized && typeof authContext.isAuthorized.subscribe === "function") {
      authStateSubscription = authContext.isAuthorized.subscribe((authorized) => {
        isAuthAuthorized = Boolean(authorized);
        if (isAuthAuthorized) {
          preloadAuthenticatedCaches();
        }
      });
    } else {
      isAuthAuthorized = authContext.getIsAuthorized();
      if (isAuthAuthorized) {
        preloadAuthenticatedCaches();
      }
    }
  });

  _host.consumeContext(UMB_AUTH_SIGNALER_CONTEXT, (signaler) => {
    setApiConfig({
      onActivity: signaler ? () => signaler.signalActivity() : undefined,
      onUnauthorized: signaler ? () => signaler.requestTimeout() : undefined,
    });
  });

  _host.consumeContext(UMB_CURRENT_USER_CONTEXT, (currentUserContext) => {
    currentUserSubscription?.unsubscribe();
    currentUserSubscription = null;
    if (!currentUserContext) return;
    currentUserSubscription = currentUserContext.unique.subscribe((unique) => {
      latestUserUnique = unique;
      if (!isAuthAuthorized) return;
      setCurrentPermissionsUserId(unique);
      setActiveStoreUserId(unique);
    });
  });
};

export const onUnload: UmbEntryPointOnUnload = (_host, _extensionRegistry) => {
  setLocalizationManager(undefined);
  authStateSubscription?.unsubscribe();
  authStateSubscription = null;
  currentUserSubscription?.unsubscribe();
  currentUserSubscription = null;
  isAuthAuthorized = false;
  latestUserUnique = undefined;
  uninstallModalWidthStyles();
  uninstallSelectCaretFix();
};
