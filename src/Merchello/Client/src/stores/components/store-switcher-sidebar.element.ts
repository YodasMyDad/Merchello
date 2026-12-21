import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { MerchelloActiveStoreController } from "@stores/controllers/active-store.controller.js";
import { ALL_STORES_TOKEN } from "@stores/services/active-store.store.js";
import { formatStoreModeLabel, type StoreSummaryDto } from "@stores/types/store.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { getStoresListHref, getStoreSettingsHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Pinned sidebar Store Switcher rendered at the top of the Merchello section sidebar
 * ONLY when 2+ active stores exist (gated by Merchello.Condition.MultiStore).
 * Users restricted to a single store see a compact read-only badge.
 */
@customElement("merchello-store-switcher-sidebar")
export class MerchelloStoreSwitcherSidebarElement extends UmbElementMixin(LitElement) {
  @state() private _open = false;
  @state() private _search = "";
  @state() private _isSwitching = false;

  #storeController = new MerchelloActiveStoreController(this);
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
  }

  #onDocumentClick = (event: MouseEvent): void => {
    if (!this._open) return;
    const path = event.composedPath();
    if (!path.includes(this)) {
      this._open = false;
    }
  };

  #onDocumentKeyDown = (event: KeyboardEvent): void => {
    if (this._open && event.key === "Escape") {
      this._open = false;
      this.shadowRoot?.querySelector<HTMLButtonElement>(".switcher-trigger")?.focus();
    }
  };

  private _getMenuOptions(): HTMLButtonElement[] {
    return Array.from(
      this.shadowRoot?.querySelectorAll<HTMLButtonElement>('.switcher-menu button[role="option"]') ?? [],
    );
  }

  private async _openMenuAndFocus(edge: "first" | "last" = "first"): Promise<void> {
    this._open = true;
    await this.updateComplete;
    const options = this._getMenuOptions();
    if (options.length === 0) return;
    const target = edge === "last" ? options[options.length - 1] : options[0];
    target.focus();
  }

  private _handleTriggerKeydown(event: KeyboardEvent): void {
    if (event.key === "ArrowDown") {
      event.preventDefault();
      void this._openMenuAndFocus("first");
    } else if (event.key === "ArrowUp") {
      event.preventDefault();
      void this._openMenuAndFocus("last");
    }
  }

  private _handleMenuKeydown(event: KeyboardEvent): void {
    if (
      event.key !== "ArrowDown" &&
      event.key !== "ArrowUp" &&
      event.key !== "Home" &&
      event.key !== "End"
    ) {
      return;
    }

    const activeEl = this.shadowRoot?.activeElement;
    if (activeEl instanceof HTMLElement && activeEl.tagName === "UUI-INPUT") {
      if (event.key === "ArrowDown") {
        const options = this._getMenuOptions();
        if (options.length > 0) {
          event.preventDefault();
          options[0].focus();
        }
      }
      return;
    }

    const options = this._getMenuOptions();
    if (options.length === 0) return;

    event.preventDefault();
    const currentIndex = options.findIndex((btn) => btn === activeEl);

    if (event.key === "Home") {
      options[0].focus();
      return;
    }
    if (event.key === "End") {
      options[options.length - 1].focus();
      return;
    }

    const delta = event.key === "ArrowDown" ? 1 : -1;
    const nextIndex =
      currentIndex === -1
        ? delta > 0
          ? 0
          : options.length - 1
        : (currentIndex + delta + options.length) % options.length;
    options[nextIndex].focus();
  }

  override connectedCallback(): void {
    super.connectedCallback();
    document.addEventListener("click", this.#onDocumentClick);
    document.addEventListener("keydown", this.#onDocumentKeyDown);
  }

  override disconnectedCallback(): void {
    document.removeEventListener("click", this.#onDocumentClick);
    document.removeEventListener("keydown", this.#onDocumentKeyDown);
    super.disconnectedCallback();
  }

  private get _isAllStoresSelected(): boolean {
    return (this.#storeController.activeStoreId ?? "").toLowerCase() === ALL_STORES_TOKEN;
  }

  private get _filteredStores(): StoreSummaryDto[] {
    const query = this._search.trim().toLowerCase();
    const stores = this.#storeController.stores;
    if (!query) return stores;
    return stores.filter(
      (store) =>
        store.displayName.toLowerCase().includes(query) ||
        store.storeKey.toLowerCase().includes(query) ||
        store.storeCurrencyCode.toLowerCase().includes(query),
    );
  }

  private async _selectStore(storeId: string): Promise<void> {
    if (this._isSwitching) return;
    this._open = false;
    this._search = "";

    if ((this.#storeController.activeStoreId ?? "").toLowerCase() === storeId.toLowerCase()) {
      return;
    }

    if (typeof window !== "undefined") {
      const beforeDetail = {
        fromStoreId: this.#storeController.activeStoreId,
        toStoreId: storeId,
        isDirty: false,
      };
      const beforeEvent = new CustomEvent("merchello:before-store-change", {
        cancelable: true,
        detail: beforeDetail,
      });
      const notCancelled = window.dispatchEvent(beforeEvent);
      const needsConfirm = !notCancelled || beforeDetail.isDirty;
      if (needsConfirm && this.#modalManager) {
        const modal = this.#modalManager.open(this, UMB_CONFIRM_MODAL, {
          data: {
            headline: localizeTerm(
              this,
              "merchelloStores_discardUnsavedHeadline",
              "Discard Unsaved Changes?",
            ),
            content: localizeTerm(
              this,
              "merchelloStores_discardUnsavedContent",
              "You have unsaved changes in the current workspace. Switching stores will discard them. Continue?",
            ),
            confirmLabel: localizeTerm(this, "merchelloStores_switchStoreConfirm", "Switch Store"),
            color: "danger",
          },
        });
        try {
          await modal.onSubmit();
        } catch {
          return;
        }
      } else if (!notCancelled) {
        return;
      }
    }

    this._isSwitching = true;
    try {
      await this.#storeController.switchStore(storeId);
      this._navigateOutOfDetailRouteIfNeeded();
    } finally {
      this._isSwitching = false;
    }
  }

  /**
   * When switching stores while viewing an individual store-scoped entity detail view
   * (such as /edit/orders/{guid}), return cleanly to its parent list view so stale
   * records from the previous store are not left open.
   */
  private _navigateOutOfDetailRouteIfNeeded(): void {
    if (typeof window === "undefined") return;
    const path = window.location.pathname;
    const detailMatch = path.match(
      /^(.*\/section\/merchello\/workspace\/merchello-[^/]+\/edit\/[^/]+)\/(?:(?:customer|segment)\/)?(?:[0-9a-f-]{36}|create)(?:\/.*)?$/i,
    );
    if (detailMatch && detailMatch[1]) {
      window.history.pushState(null, "", detailMatch[1]);
      window.dispatchEvent(new PopStateEvent("popstate"));
    }
  }

  private _closeMenu(): void {
    this._open = false;
  }

  override render() {
    const { isMultiStore, canSwitchStores, canViewAllStores, activeStore, stores } =
      this.#storeController;
    if (!isMultiStore || stores.length === 0) {
      return nothing;
    }

    const allStoresLabel = localizeTerm(this, "merchelloStores_allStores", "All Stores");
    const displayName = this._isAllStoresSelected
      ? allStoresLabel
      : (activeStore?.displayName ?? stores[0].displayName);
    const currencyBadge = this._isAllStoresSelected
      ? localizeTerm(this, "merchelloStores_storesCount", "%0% stores", stores.length)
      : (activeStore?.storeCurrencyCode ?? stores[0].storeCurrencyCode);
    const modeLabel = this._isAllStoresSelected
      ? localizeTerm(this, "merchelloStores_aggregate", "Aggregate")
      : formatStoreModeLabel(activeStore?.storeMode ?? stores[0].storeMode);
    const scopeOverline = this._isAllStoresSelected
      ? localizeTerm(this, "merchelloStores_workspaceScope", "Workspace Scope")
      : localizeTerm(this, "merchelloStores_activeStore", "Active Store");

    if (!canSwitchStores) {
      return html`
        <div class="switcher-wrapper">
          <div class="scope-label">${scopeOverline}</div>
          <div
            class="store-badge-readonly"
            title=${localizeTerm(this, "merchelloStores_assignedStoreTitle", "Assigned store")}
          >
            <div class="store-avatar">
              <uui-icon name="icon-globe-alt"></uui-icon>
            </div>
            <div class="store-meta">
              <span class="store-name">${displayName}</span>
              <span class="store-sub">${currencyBadge} · ${modeLabel}</span>
            </div>
          </div>
        </div>
      `;
    }

    const showSearch = stores.length >= 5;
    const canManageStores = this.#permissions.has(MERCHELLO_PERMISSIONS.settingsRead);
    const defaultLabel = localizeTerm(this, "merchelloCommon_default", "Default");

    return html`
      <div class="switcher-wrapper">
        <div class="scope-label">${scopeOverline}</div>
        <button
          type="button"
          class="switcher-trigger ${this._isAllStoresSelected ? "is-aggregate" : ""}"
          aria-haspopup="listbox"
          aria-expanded=${this._open ? "true" : "false"}
          ?disabled=${this._isSwitching}
          @click=${() => {
            this._open = !this._open;
          }}
          @keydown=${this._handleTriggerKeydown}
        >
          <div class="store-avatar ${this._isAllStoresSelected ? "aggregate" : ""}">
            <uui-icon name=${this._isAllStoresSelected ? "icon-folders" : "icon-globe-alt"}></uui-icon>
          </div>
          <div class="store-meta">
            <span class="store-name">${displayName}</span>
            <span class="store-sub">${currencyBadge} · ${modeLabel}</span>
          </div>
          <uui-icon name=${this._open ? "icon-navigation-up" : "icon-navigation-down"} class="caret"></uui-icon>
        </button>

        ${this._open
          ? html`
              <div
                class="switcher-menu"
                role="listbox"
                aria-label=${localizeTerm(this, "merchelloStores_selectStoreAria", "Select store")}
                @keydown=${this._handleMenuKeydown}
              >
                ${showSearch
                  ? html`
                      <div class="search-wrap">
                        <uui-input
                          label=${localizeTerm(this, "merchelloStores_filterStoresLabel", "Filter stores")}
                          placeholder=${localizeTerm(this, "merchelloStores_searchStoresPlaceholder", "Search stores...")}
                          .value=${this._search}
                          @input=${(e: Event) => {
                            this._search = (e.target as HTMLInputElement).value;
                          }}
                        ></uui-input>
                      </div>
                    `
                  : nothing}

                ${canViewAllStores
                  ? html`
                      <button
                        type="button"
                        role="option"
                        class="menu-option ${this._isAllStoresSelected ? "active" : ""}"
                        aria-selected=${this._isAllStoresSelected ? "true" : "false"}
                        @click=${() => void this._selectStore(ALL_STORES_TOKEN)}
                      >
                        <div class="option-text">
                          <span class="option-name">${allStoresLabel}</span>
                          <span class="option-detail">
                            ${localizeTerm(
                              this,
                              "merchelloStores_aggregateViewCount",
                              "Aggregate view (%0% stores)",
                              stores.length,
                            )}
                          </span>
                        </div>
                        ${this._isAllStoresSelected
                          ? html`<uui-icon name="icon-check" class="check-icon"></uui-icon>`
                          : nothing}
                      </button>
                      <div class="divider"></div>
                    `
                  : nothing}

                <div class="options-scroll">
                  ${this._filteredStores.map((store) => {
                    const isSelected =
                      !this._isAllStoresSelected &&
                      (this.#storeController.activeStoreId ?? "").toLowerCase() ===
                        store.id.toLowerCase();
                    return html`
                      <button
                        type="button"
                        role="option"
                        class="menu-option ${isSelected ? "active" : ""}"
                        aria-selected=${isSelected ? "true" : "false"}
                        @click=${() => void this._selectStore(store.id)}
                      >
                        <div class="option-text">
                          <span class="option-name">${store.displayName}</span>
                          <span class="option-detail">
                            ${store.storeCurrencyCode} · ${formatStoreModeLabel(store.storeMode)}${store.isDefault ? ` · ${defaultLabel}` : ""}
                          </span>
                        </div>
                        ${isSelected
                          ? html`<uui-icon name="icon-check" class="check-icon"></uui-icon>`
                          : nothing}
                      </button>
                    `;
                  })}
                  ${this._filteredStores.length === 0
                    ? html`<div class="empty-search">${localizeTerm(this, "merchelloStores_noMatchingStores", "No matching stores")}</div>`
                    : nothing}
                </div>

                ${canManageStores
                  ? html`
                      <div class="divider"></div>
                      <div class="menu-footer-links">
                        ${!this._isAllStoresSelected
                          ? html`
                              <a
                                class="manage-link"
                                href=${getStoreSettingsHref()}
                                @click=${() => this._closeMenu()}
                              >
                                <uui-icon name="icon-settings"></uui-icon>
                                <span>${localizeTerm(this, "merchello_storeSettings", "Store Settings")}</span>
                              </a>
                            `
                          : nothing}
                        <a
                          class="manage-link"
                          href=${getStoresListHref()}
                          @click=${() => this._closeMenu()}
                        >
                          <uui-icon name="icon-globe-alt"></uui-icon>
                          <span>${localizeTerm(this, "merchelloStores_manageAllStores", "Manage All Stores")}</span>
                        </a>
                      </div>
                    `
                  : nothing}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      padding: var(--uui-size-space-3, 12px) var(--uui-size-space-4, 16px) var(--uui-size-space-2, 8px);
      border-bottom: 1px solid var(--uui-color-border, #e9e9eb);
      position: relative;
      z-index: 20;
    }

    .switcher-wrapper {
      position: relative;
    }

    .scope-label {
      font-size: 0.68rem;
      font-weight: 700;
      letter-spacing: 0.06em;
      text-transform: uppercase;
      color: var(--uui-color-text-alt, #6b7280);
      margin-bottom: 5px;
      padding-inline-start: 2px;
    }

    .switcher-trigger,
    .store-badge-readonly {
      width: 100%;
      box-sizing: border-box;
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3, 10px);
      padding: var(--uui-size-space-2, 8px) var(--uui-size-space-3, 10px);
      border-radius: var(--uui-border-radius, 4px);
      border: 1px solid var(--uui-color-border, #d8d7d9);
      background: var(--uui-color-surface, #fff);
      color: var(--uui-color-text, #1b264f);
      text-align: start;
      font: inherit;
    }

    .switcher-trigger {
      cursor: pointer;
      transition: border-color 120ms ease, background-color 120ms ease, box-shadow 120ms ease;
    }

    .switcher-trigger.is-aggregate {
      border-color: color-mix(in srgb, var(--uui-color-interactive, #3544b1) 40%, var(--uui-color-border, #d8d7d9));
      background: color-mix(in srgb, var(--uui-color-interactive, #3544b1) 5%, var(--uui-color-surface, #fff));
    }

    .switcher-trigger:hover {
      border-color: var(--uui-color-interactive, #3544b1);
      background: var(--uui-color-surface-emphasis, #f6f6f7);
    }

    .switcher-trigger:focus-visible {
      outline: 2px solid var(--uui-color-focus, #3544b1);
      outline-offset: 1px;
    }

    .store-avatar {
      width: 28px;
      height: 28px;
      border-radius: 6px;
      flex-shrink: 0;
      display: flex;
      align-items: center;
      justify-content: center;
      background: color-mix(in srgb, var(--uui-color-interactive, #3544b1) 10%, transparent);
      color: var(--uui-color-interactive, #3544b1);
    }

    .store-avatar.aggregate {
      background: color-mix(in srgb, var(--uui-color-selected, #3544b1) 16%, transparent);
      color: var(--uui-color-selected, #3544b1);
    }

    .store-meta {
      flex: 1;
      min-width: 0;
      display: flex;
      flex-direction: column;
      line-height: 1.25;
    }

    .store-name {
      font-weight: 600;
      font-size: 0.875rem;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .store-sub {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .caret {
      flex-shrink: 0;
      font-size: 0.75rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .switcher-menu {
      position: absolute;
      top: calc(100% + 4px);
      left: 0;
      right: 0;
      background: var(--uui-color-surface, #fff);
      border: 1px solid var(--uui-color-border, #d8d7d9);
      border-radius: var(--uui-border-radius, 4px);
      box-shadow: var(--uui-shadow-depth-3, 0 4px 16px rgba(0, 0, 0, 0.14));
      padding: var(--uui-size-space-2, 6px);
      z-index: 100;
    }

    .search-wrap {
      margin-bottom: var(--uui-size-space-2, 6px);
    }

    .search-wrap uui-input {
      width: 100%;
    }

    .options-scroll {
      max-height: 240px;
      overflow-y: auto;
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .menu-option,
    .manage-link {
      width: 100%;
      box-sizing: border-box;
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2, 8px);
      padding: var(--uui-size-space-2, 6px) var(--uui-size-space-3, 8px);
      border: none;
      border-radius: var(--uui-border-radius, 3px);
      background: transparent;
      color: var(--uui-color-text, #1b264f);
      cursor: pointer;
      text-align: start;
      font: inherit;
    }

    .menu-option:hover,
    .manage-link:hover {
      background: var(--uui-color-surface-emphasis, #f3f3f5);
    }

    .menu-option.active {
      background: var(--uui-color-selected, #3544b1);
      color: var(--uui-color-selected-contrast, #ffffff);
    }

    .menu-option.active:hover {
      background: var(--uui-color-selected-emphasis, #2a3690);
      color: var(--uui-color-selected-contrast, #ffffff);
    }

    .menu-option.active .option-detail {
      color: color-mix(in srgb, var(--uui-color-selected-contrast, #ffffff) 82%, transparent);
    }

    .menu-option.active .check-icon {
      color: var(--uui-color-selected-contrast, #ffffff);
    }

    .option-text {
      display: flex;
      flex-direction: column;
      min-width: 0;
    }

    .option-name {
      font-weight: 600;
      font-size: 0.85rem;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .option-detail {
      font-size: 0.72rem;
      color: var(--uui-color-text-alt, #6b7280);
    }

    .check-icon {
      flex-shrink: 0;
      color: var(--uui-color-interactive, #3544b1);
    }

    .divider {
      height: 1px;
      background: var(--uui-color-border, #e9e9eb);
      margin: var(--uui-size-space-2, 6px) 0;
    }

    .menu-footer-links {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .manage-link {
      justify-content: flex-start;
      font-size: 0.82rem;
      font-weight: 600;
      color: var(--uui-color-interactive, #3544b1);
      text-decoration: none;
    }

    .empty-search {
      padding: var(--uui-size-space-3, 10px);
      text-align: center;
      font-size: 0.8rem;
      color: var(--uui-color-text-alt, #6b7280);
    }
  `;
}

export default MerchelloStoreSwitcherSidebarElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-store-switcher-sidebar": MerchelloStoreSwitcherSidebarElement;
  }
}
