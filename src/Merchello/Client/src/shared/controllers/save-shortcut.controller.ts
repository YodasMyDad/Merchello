import type { ReactiveController, ReactiveControllerHost } from "@umbraco-cms/backoffice/external/lit";
import { UMB_DISCARD_CHANGES_MODAL, umbOpenModal } from "@umbraco-cms/backoffice/modal";
import type { UmbControllerHost } from "@umbraco-cms/backoffice/controller-api";

export interface MerchelloSaveShortcutOptions {
  /** Invoked when Ctrl+S / Cmd+S is pressed and canSave() is true. */
  onSave: () => void | Promise<void>;
  /** Guard evaluated before invoking onSave. Defaults to true. */
  canSave?: () => boolean;
  /** Optional dirty check for unsaved-changes confirmation on navigation / unload. */
  isDirty?: () => boolean;
  /**
   * Optional URL substring or prefix representing the current workspace (e.g.
   * `edit/products/123`). Navigating to another tab within the same prefix will
   * NOT trigger the discard-changes dialog.
   */
  sameWorkspacePrefix?: () => string | undefined;
}

/**
 * Reusable Lit ReactiveController providing:
 * 1. Ctrl/Cmd+S keyboard shortcut to save the current workspace.
 * 2. Optional unsaved-changes guard (beforeunload + Umbraco `willchangestate`
 *    with `UMB_DISCARD_CHANGES_MODAL`), matching Umbraco's native workspace base.
 */
export class MerchelloSaveShortcutController implements ReactiveController {
  #host: ReactiveControllerHost;
  #options: MerchelloSaveShortcutOptions;
  #allowNavigateAway = false;
  #allowResetScheduled = false;
  #isPromptOpen = false;

  constructor(host: ReactiveControllerHost, options: MerchelloSaveShortcutOptions) {
    this.#host = host;
    this.#options = options;
    if (typeof host.addController === "function") {
      host.addController(this);
    }
  }

  /** Call before intentional programmatic navigation (e.g., after delete or save-redirect). */
  allowNextNavigation(): void {
    this.#allowNavigateAway = true;
    this.#allowResetScheduled = false;
  }

  hostConnected(): void {
    if (typeof window === "undefined") return;
    this.#allowNavigateAway = false;
    this.#allowResetScheduled = false;
    window.addEventListener("keydown", this.#onKeydown);
    if (this.#options.isDirty) {
      window.addEventListener("beforeunload", this.#onBeforeUnload);
      window.addEventListener("willchangestate", this.#onWillChangeState as unknown as EventListener);
      window.addEventListener("merchello:before-store-change", this.#onBeforeStoreChange as EventListener);
      window.addEventListener("merchello:store-changed", this.#onStoreChanged);
      window.addEventListener("merchello:store-switch-finished", this.#onStoreSwitchFinished);
    }
  }

  hostDisconnected(): void {
    if (typeof window === "undefined") return;
    this.#allowNavigateAway = false;
    this.#allowResetScheduled = false;
    window.removeEventListener("keydown", this.#onKeydown);
    window.removeEventListener("beforeunload", this.#onBeforeUnload);
    window.removeEventListener("willchangestate", this.#onWillChangeState as unknown as EventListener);
    window.removeEventListener("merchello:before-store-change", this.#onBeforeStoreChange as EventListener);
    window.removeEventListener("merchello:store-changed", this.#onStoreChanged);
    window.removeEventListener("merchello:store-switch-finished", this.#onStoreSwitchFinished);
  }

  #onKeydown = (e: KeyboardEvent): void => {
    if (!(e.ctrlKey || e.metaKey) || e.altKey || e.shiftKey) return;
    if (e.key.toLowerCase() !== "s") return;

    e.preventDefault();
    if (this.#options.canSave && !this.#options.canSave()) {
      return;
    }
    void this.#options.onSave();
  };

  #onBeforeUnload = (e: BeforeUnloadEvent): void => {
    if (this.#allowNavigateAway || !this.#options.isDirty?.()) return;
    e.preventDefault();
    e.returnValue = "";
  };

  #onBeforeStoreChange = (e: CustomEvent<{ isDirty?: boolean }>): void => {
    if (this.#allowNavigateAway || !this.#options.isDirty?.()) return;
    if (e.detail && typeof e.detail === "object") {
      e.detail.isDirty = true;
    }
    e.preventDefault();
  };

  #onStoreChanged = (): void => {
    // Store switcher already confirmed discarding unsaved edits via merchello:before-store-change;
    // allow its immediate detail-route exit navigation without popping a second discard modal.
    this.allowNextNavigation();
  };

  #onStoreSwitchFinished = (): void => {
    // A page that stays open, such as Store Settings, asks again about the edits made after the switch.
    this.#allowNavigateAway = false;
    this.#allowResetScheduled = false;
  };

  #onWillChangeState = async (e: CustomEvent<{ url?: string | URL }>): Promise<void> => {
    if (this.#allowNavigateAway) {
      // Umbraco's router history patch fires `willchangestate` twice synchronously for every pushState/replaceState.
      // Reset via microtask so both synchronous events in the same navigation burst pass cleanly.
      if (!this.#allowResetScheduled) {
        this.#allowResetScheduled = true;
        queueMicrotask(() => {
          this.#allowNavigateAway = false;
          this.#allowResetScheduled = false;
        });
      }
      return;
    }
    if (this.#isPromptOpen) {
      e.preventDefault();
      return;
    }
    if (!this.#options.isDirty?.()) return;

    const rawUrl = e.detail?.url;
    const targetUrl = typeof rawUrl === "string" ? rawUrl : rawUrl ? String(rawUrl) : "";
    const prefix = this.#options.sameWorkspacePrefix?.();
    if (prefix && targetUrl.includes(prefix)) {
      return;
    }

    e.preventDefault();
    this.#isPromptOpen = true;
    try {
      await umbOpenModal(this.#host as unknown as UmbControllerHost, UMB_DISCARD_CHANGES_MODAL);
      this.allowNextNavigation();
      if (targetUrl) {
        history.pushState({}, "", targetUrl);
      }
    } catch {
      // User chose to stay and keep editing
    } finally {
      this.#isPromptOpen = false;
    }
  };
}
