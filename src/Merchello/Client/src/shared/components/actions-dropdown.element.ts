import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  getCurrentPermissionsUserId,
  subscribePermissions,
} from "@permissions/services/permissions.store.js";
import { MERCHELLO_ACTION_SIDEBAR_MODAL } from "@shared/modals/action-sidebar-modal.token.js";
import type { ActionDto } from "@shared/types/action.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

// Deduplicate and cache action lists per user + category for the current session
const actionsCache = new Map<string, Promise<ActionDto[]>>();
let lastCacheUserScope: string | null = null;
// Track the single currently-open actions dropdown so opening another closes the previous one
let activeActionsDropdown: MerchelloActionsDropdownElement | null = null;

function getCacheScope(): string {
  return getCurrentPermissionsUserId() ?? "anon";
}

function getCachedActions(category: string): Promise<ActionDto[]> {
  const scope = getCacheScope();
  if (lastCacheUserScope !== null && lastCacheUserScope !== scope) {
    actionsCache.clear();
  }
  lastCacheUserScope = scope;

  const cacheKey = `${scope}:${category}`;
  let pending = actionsCache.get(cacheKey);
  if (!pending) {
    pending = MerchelloApi.getActions(category).then(({ data, error }) => {
      if (error || !data) {
        actionsCache.delete(cacheKey);
        return [];
      }
      return data;
    });
    actionsCache.set(cacheKey, pending);
  }
  return pending;
}

@customElement("merchello-actions-dropdown")
export class MerchelloActionsDropdownElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) category = "";
  @property({ type: String }) invoiceId?: string;
  @property({ type: String }) orderId?: string;
  @property({ type: String }) productRootId?: string;
  @property({ type: String }) productId?: string;
  @property({ type: String }) customerId?: string;
  @property({ type: String }) warehouseId?: string;
  @property({ type: String }) supplierId?: string;

  @state() private _actions: ActionDto[] = [];
  @state() private _isOpen = false;
  @state() private _isExecuting = false;

  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #loadRequestId = 0;
  #unsubscribePermissions?: () => void;
  #lastPermissionsFingerprint?: string;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (context) => {
      this.#notificationContext = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    document.addEventListener("click", this._handleOutsideClick);
    document.addEventListener("keydown", this._handleKeyDown);
    window.addEventListener("scroll", this._handleViewportChange, true);
    window.addEventListener("resize", this._handleViewportChange);
    this.#unsubscribePermissions = subscribePermissions((perms) => {
      const fingerprint = `${getCacheScope()}:${perms.isAdmin}:${perms.permissions.join(",")}`;
      if (this.#lastPermissionsFingerprint !== undefined && this.#lastPermissionsFingerprint !== fingerprint) {
        actionsCache.clear();
        void this._loadActions();
      }
      this.#lastPermissionsFingerprint = fingerprint;
    });
    void this._loadActions();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (activeActionsDropdown === this) {
      activeActionsDropdown = null;
    }
    document.removeEventListener("click", this._handleOutsideClick);
    document.removeEventListener("keydown", this._handleKeyDown);
    window.removeEventListener("scroll", this._handleViewportChange, true);
    window.removeEventListener("resize", this._handleViewportChange);
    this.#unsubscribePermissions?.();
    this.#unsubscribePermissions = undefined;
  }

  private _handleOutsideClick = (e: MouseEvent): void => {
    if (!this._isOpen) return;
    // Shadow DOM-safe outside-click detection
    if (!e.composedPath().includes(this)) {
      this._closeDropdown();
    }
  };

  private _handleKeyDown = (e: KeyboardEvent): void => {
    if (this._isOpen && e.key === "Escape") {
      e.stopPropagation();
      this._closeDropdown();
      this.shadowRoot?.querySelector<HTMLElement>("uui-button")?.focus();
    }
  };

  private _handleViewportChange = (): void => {
    if (this._isOpen) {
      this._closeDropdown();
    }
  };

  private async _loadActions(): Promise<void> {
    if (!this.category) {
      this._actions = [];
      return;
    }
    const requestId = ++this.#loadRequestId;
    const data = await getCachedActions(this.category);
    if (!this.isConnected || requestId !== this.#loadRequestId) return;
    this._actions = data;
  }

  private _toggleDropdown(e: Event): void {
    e.stopPropagation();
    if (this._isOpen) {
      this._closeDropdown();
    } else {
      this._openDropdown();
    }
  }

  private _openDropdown(): void {
    if (activeActionsDropdown && activeActionsDropdown !== this) {
      activeActionsDropdown._closeDropdown();
    }
    activeActionsDropdown = this;
    this._isOpen = true;
    this.updateComplete.then(() => {
      this._positionDropdown();
    });
  }

  private _closeDropdown(): void {
    if (activeActionsDropdown === this) {
      activeActionsDropdown = null;
    }
    this._isOpen = false;
  }

  private _positionDropdown(): void {
    const button = this.shadowRoot?.querySelector("uui-button");
    const menu = this.shadowRoot?.querySelector<HTMLElement>(".dropdown-menu");
    if (!button || !menu) return;

    const margin = 8;
    const rect = button.getBoundingClientRect();
    const menuRect = menu.getBoundingClientRect();
    const menuWidth = menuRect.width || 200;
    const menuHeight = menuRect.height || 0;

    // Align right edge to button right, clamped within viewport
    const desiredLeft = rect.right - menuWidth;
    const clampedLeft = Math.max(margin, Math.min(desiredLeft, window.innerWidth - menuWidth - margin));

    // Flip upward if dropdown would overflow bottom edge and there is more space above
    const fitsBelow = rect.bottom + menuHeight + margin <= window.innerHeight;
    const fitsAbove = rect.top - menuHeight - margin >= 0;
    const top = !fitsBelow && fitsAbove
      ? rect.top - menuHeight - 4
      : Math.max(margin, Math.min(rect.bottom + 4, window.innerHeight - menuHeight - margin));

    menu.style.top = `${top}px`;
    menu.style.left = `${clampedLeft}px`;
  }

  private _dispatchActionCompleted(action: ActionDto): void {
    this.dispatchEvent(
      new CustomEvent("action-completed", {
        detail: { action },
        bubbles: true,
        composed: true,
      })
    );
  }

  private async _handleActionClick(action: ActionDto): Promise<void> {
    if (this._isExecuting) return;
    this._closeDropdown();

    switch (action.behavior) {
      case "serverSide":
        await this._executeServerSide(action);
        break;
      case "download":
        await this._executeDownload(action);
        break;
      case "sidebar":
        await this._openSidebar(action);
        break;
    }
  }

  private async _executeServerSide(action: ActionDto): Promise<void> {
    this._isExecuting = true;
    const { data, error } = await MerchelloApi.executeAction({
      actionKey: action.key,
      invoiceId: this.invoiceId,
      orderId: this.orderId,
      productRootId: this.productRootId,
      productId: this.productId,
      customerId: this.customerId,
      warehouseId: this.warehouseId,
      supplierId: this.supplierId,
    });
    if (!this.isConnected) return;
    this._isExecuting = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_actionFailed", "Action Failed"),
          message: error.message,
        },
      });
      return;
    }

    if (data?.success) {
      this.#notificationContext?.peek("positive", {
        data: {
          headline: action.displayName,
          message:
            data.message ??
            localizeTerm(
              this,
              "merchelloShared_actionCompletedSuccessfully",
              "Action completed successfully.",
            ),
        },
      });
      this._dispatchActionCompleted(action);
    } else {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: action.displayName,
          message:
            data?.message ??
            localizeTerm(this, "merchelloShared_actionFailedMessage", "Action failed."),
        },
      });
    }
  }

  private async _executeDownload(action: ActionDto): Promise<void> {
    this._isExecuting = true;
    const { blob, filename, error } = await MerchelloApi.downloadAction({
      actionKey: action.key,
      invoiceId: this.invoiceId,
      orderId: this.orderId,
      productRootId: this.productRootId,
      productId: this.productId,
      customerId: this.customerId,
      warehouseId: this.warehouseId,
      supplierId: this.supplierId,
    });
    if (!this.isConnected) return;
    this._isExecuting = false;

    if (error || !blob) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloShared_downloadFailedHeadline", "Download Failed"),
          message:
            error?.message ??
            localizeTerm(this, "merchelloShared_downloadFailedMessage", "Download failed."),
        },
      });
      return;
    }

    // Trigger browser download — stop propagation to prevent Umbraco's
    // anchor interceptor from calling pushState with the blob URL.
    const url = URL.createObjectURL(blob);
    const a = document.createElement("a");
    a.href = url;
    a.download = filename ?? "download";
    a.style.display = "none";
    a.addEventListener("click", (e) => e.stopImmediatePropagation());
    this.shadowRoot?.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(url);
  }

  private async _openSidebar(action: ActionDto): Promise<void> {
    if (!this.#modalManager || !action.sidebarElementTag) return;

    const modal = this.#modalManager.open(this, MERCHELLO_ACTION_SIDEBAR_MODAL, {
      data: {
        elementTag: action.sidebarElementTag,
        actionKey: action.key,
        displayName: action.displayName,
        sidebarJsModule: action.sidebarJsModule,
        invoiceId: this.invoiceId,
        orderId: this.orderId,
        productRootId: this.productRootId,
        productId: this.productId,
        customerId: this.customerId,
        warehouseId: this.warehouseId,
        supplierId: this.supplierId,
      },
      modal: { type: "sidebar", size: action.sidebarSize as "small" | "medium" | "large" },
    });

    let submitted = false;
    try {
      await modal.onSubmit();
      submitted = true;
    } catch {
      submitted = false;
    }

    if (submitted && this.isConnected) {
      this._dispatchActionCompleted(action);
    }
  }

  override render() {
    // Hidden when no actions
    if (this._actions.length === 0) return nothing;

    const actionsLabel = localizeTerm(this, "merchelloCommon_actions", "Actions");

    return html`
      <div class="actions-dropdown">
        <uui-button
          look="secondary"
          label=${actionsLabel}
          aria-haspopup="menu"
          aria-expanded=${this._isOpen ? "true" : "false"}
          @click=${this._toggleDropdown}
          ?disabled=${this._isExecuting}
        >
          ${actionsLabel}
          <uui-icon name="icon-navigation-down" class="caret"></uui-icon>
        </uui-button>
        ${this._isOpen
          ? html`
              <div class="dropdown-menu" role="menu" popover="manual">
                ${this._actions.map(
                  (action) => html`
                    <uui-menu-item
                      role="menuitem"
                      label=${action.displayName}
                      title=${action.description ?? ""}
                      @click-label=${() => this._handleActionClick(action)}
                    >
                      ${action.icon ? html`<umb-icon slot="icon" name=${action.icon}></umb-icon>` : nothing}
                    </uui-menu-item>
                  `
                )}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  override updated(changed: Map<string, unknown>): void {
    super.updated(changed);
    if (changed.has("category") && changed.get("category") !== undefined) {
      void this._loadActions();
    }
    // Show/hide the popover when _isOpen changes
    if (changed.has("_isOpen")) {
      const menu = this.shadowRoot?.querySelector<HTMLElement>(".dropdown-menu");
      if (menu) {
        if (this._isOpen) {
          menu.showPopover();
          this._positionDropdown();
        } else {
          try { menu.hidePopover(); } catch { /* already hidden */ }
        }
      }
    }
  }

  static override styles = [
    css`
      :host {
        display: inline-block;
        position: relative;
      }

      .actions-dropdown {
        position: relative;
      }

      .caret {
        font-size: var(--uui-size-space-3);
        margin-inline-start: var(--uui-size-space-1);
      }

      .dropdown-menu {
        /* Popover API renders in top layer, escaping all overflow:hidden ancestors */
        position: fixed;
        margin: 0;
        padding: var(--uui-size-space-2) 0;
        min-width: 200px;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        box-shadow: var(--uui-shadow-depth-3, 0 2px 12px rgba(0, 0, 0, 0.15));
        display: flex;
        flex-direction: column;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-actions-dropdown": MerchelloActionsDropdownElement;
  }
}
