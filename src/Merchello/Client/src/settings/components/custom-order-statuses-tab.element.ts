import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  OrderStatus,
  type CustomOrderStatusDto,
} from "@orders/types/order.types.js";
import { MERCHELLO_CUSTOM_ORDER_STATUS_MODAL } from "@settings/modals/custom-order-status-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";

const ORDER_STATUS_DEFINITIONS: Array<{
  value: OrderStatus;
  key: string;
  fallback: string;
}> = [
  { value: OrderStatus.Pending, key: "merchelloStatus_pending", fallback: "Pending" },
  { value: OrderStatus.AwaitingStock, key: "merchelloSettings_orderStatusAwaitingStock", fallback: "Awaiting Stock" },
  { value: OrderStatus.ReadyToFulfill, key: "merchelloStatus_readyToFulfil", fallback: "Ready to Fulfil" },
  { value: OrderStatus.Processing, key: "merchelloStatus_processing", fallback: "Processing" },
  { value: OrderStatus.PartiallyShipped, key: "merchelloSettings_orderStatusPartiallyShipped", fallback: "Partially Shipped" },
  { value: OrderStatus.Shipped, key: "merchelloStatus_shipped", fallback: "Shipped" },
  { value: OrderStatus.Completed, key: "merchelloStatus_completed", fallback: "Completed" },
  { value: OrderStatus.OnHold, key: "merchelloStatus_onHold", fallback: "On Hold" },
  { value: OrderStatus.Cancelled, key: "merchelloStatus_cancelled", fallback: "Cancelled" },
  { value: OrderStatus.FulfilmentFailed, key: "merchelloSettings_orderStatusFulfilmentFailed", fallback: "Fulfilment Failed" },
];

@customElement("merchello-custom-order-statuses-tab")
export class MerchelloCustomOrderStatusesTabElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;
  #isReorderInFlight = false;
  #pendingReorderIds: string[] | null = null;
  #reorderDebounceHandle?: number;

  @state() private _statuses: CustomOrderStatusDto[] = [];
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _togglingIds: Set<string> = new Set();

  #statusSorter = new UmbSorterController<CustomOrderStatusDto>(this, {
    getUniqueOfElement: (element) => element.getAttribute("data-status-id") ?? "",
    getUniqueOfModel: (model) => model.id,
    identifier: "Merchello.CustomOrderStatuses.Sorter",
    itemSelector: ".sortable-item",
    containerSelector: ".sortable-list",
    onChange: ({ model }) => {
      if (!this._canWrite) return;
      this._statuses = model;
      this._queueReorder(model.map((s) => s.id));
    },
  });

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  #cancelPendingReorder(): void {
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
      this.#reorderDebounceHandle = undefined;
    }
    this.#pendingReorderIds = null;
  }

  #handleStoreChanged = (): void => {
    this.#cancelPendingReorder();
    this.#loadRequestId++;
    void this._loadStatuses();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadStatuses();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this.#isConnected = false;
    this.#loadRequestId++;
    this.#statusSorter.disable();
    this.#cancelPendingReorder();
    super.disconnectedCallback();
  }

  protected override updated(): void {
    if (this._canWrite && !this._isLoading && this._statuses.length > 1) {
      this.#statusSorter.enable();
      this.#statusSorter.setModel(this._statuses);
    } else {
      this.#statusSorter.disable();
    }
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadStatuses(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._loadError = null;
    const { data, error } = await MerchelloApi.getCustomOrderStatuses();
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._loadError =
        error.message ||
        localizeTerm(
          this,
          "merchelloSettings_failedToLoadCustomStatuses",
          "Unable to load custom order statuses.",
        );
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: this._loadError },
      });
    } else if (data) {
      this._statuses = data;
      this.#statusSorter.setModel(this._statuses);
    }
    this._isLoading = false;
  }

  private _queueReorder(orderedIds: string[]): void {
    this.#pendingReorderIds = [...new Set(orderedIds)];
    if (this.#reorderDebounceHandle !== undefined) {
      window.clearTimeout(this.#reorderDebounceHandle);
    }

    this.#reorderDebounceHandle = window.setTimeout(() => {
      this.#reorderDebounceHandle = undefined;
      void this._flushReorderQueue();
    }, 200);
  }

  private async _flushReorderQueue(): Promise<void> {
    if (this.#isReorderInFlight) return;
    this.#isReorderInFlight = true;

    try {
      while (this.#pendingReorderIds && this.#isConnected) {
        const orderedIds = this.#pendingReorderIds;
        this.#pendingReorderIds = null;

        const { error } = await MerchelloApi.reorderCustomOrderStatuses(orderedIds);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloSettings_reorderFailed", "Reorder failed"),
              message: error.message,
            },
          });
          this.#pendingReorderIds = null;
          await this._loadStatuses();
          break;
        }
      }
    } finally {
      this.#isReorderInFlight = false;
    }
  }

  private _moveStatus(index: number, delta: -1 | 1): void {
    if (!this._canWrite) return;
    const targetIndex = index + delta;
    if (targetIndex < 0 || targetIndex >= this._statuses.length) return;

    const next = [...this._statuses];
    const [moved] = next.splice(index, 1);
    next.splice(targetIndex, 0, moved);
    this._statuses = next;
    this.#statusSorter.setModel(next);
    this._queueReorder(next.map((s) => s.id));
  }

  private async _openStatusModal(status?: CustomOrderStatusDto): Promise<void> {
    if (!this.#modalManager || !this._canWrite) return;
    const maxSort = this._statuses.reduce((max, s) => Math.max(max, s.sortOrder), 0);
    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOM_ORDER_STATUS_MODAL, {
      data: {
        status,
        nextSortOrder: maxSort + 10,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved) {
      await this._loadStatuses();
    }
  }

  private async _toggleActive(status: CustomOrderStatusDto, checked: boolean): Promise<void> {
    if (!this._canWrite || this._togglingIds.has(status.id)) return;

    const nextSet = new Set(this._togglingIds);
    nextSet.add(status.id);
    this._togglingIds = nextSet;

    const { error } = await MerchelloApi.updateCustomOrderStatus(status.id, {
      alias: status.alias,
      name: status.name,
      colorHex: status.colorHex,
      mappedOrderStatus: status.mappedOrderStatus,
      sortOrder: status.sortOrder,
      isActive: checked,
      triggerEmailTopic: status.triggerEmailTopic ?? null,
      triggerWebhookTopic: status.triggerWebhookTopic ?? null,
    });

    if (!this.#isConnected) return;

    const doneSet = new Set(this._togglingIds);
    doneSet.delete(status.id);
    this._togglingIds = doneSet;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      await this._loadStatuses();
      return;
    }

    this._statuses = this._statuses.map((s) => (s.id === status.id ? { ...s, isActive: checked } : s));
    this.#statusSorter.setModel(this._statuses);
  }

  private async _deleteStatus(status: CustomOrderStatusDto): Promise<void> {
    if (!this._canWrite) return;
    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_deleteCustomStatusHeadline",
          "Delete Custom Order Status",
        ),
        content: localizeTerm(
          this,
          "merchelloSettings_deleteCustomStatusContent",
          'Delete "%0%"? Orders currently assigned this stage will remain intact and revert to their core order status.',
          status.name,
        ),
        confirmLabel: localizeTerm(this, "merchelloCommon_delete", "Delete"),
        color: "danger",
      },
    });

    try {
      await modal?.onSubmit();
    } catch {
      return;
    }

    const { error } = await MerchelloApi.deleteCustomOrderStatus(status.id);
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    await this._loadStatuses();
  }

  private _getOrderStatusLabel(status: OrderStatus, fallback: string): string {
    const def = ORDER_STATUS_DEFINITIONS.find((item) => item.value === status);
    if (def) {
      return localizeTerm(this, def.key, def.fallback);
    }
    return localizeStatusLabel(this, fallback);
  }

  override render() {
    const addLabel = localizeTerm(this, "merchelloSettings_addCustomStatus", "Add Custom Status");

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_customStatusesHeadline",
          "Custom Order Sub-Statuses",
        )}
      >
        ${this._canWrite
          ? html`
              <div slot="header-actions">
                <uui-button look="primary" label=${addLabel} @click=${() => void this._openStatusModal()}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${addLabel}
                </uui-button>
              </div>
            `
          : nothing}

        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloSettings_customStatusesIntroPrefix",
            "Layer custom operational workflow stages (such as",
          )}
          <em>${localizeTerm(this, "merchelloSettings_customStatusesExample1", "Awaiting Engraving")}</em>,
          <em>${localizeTerm(this, "merchelloSettings_customStatusesExample2", "Quality Check")}</em>${localizeTerm(
            this,
            "merchelloSettings_customStatusesIntroOr",
            ", or",
          )}
          <em>${localizeTerm(this, "merchelloSettings_customStatusesExample3", "Ready for Courier")}</em>${localizeTerm(
            this,
            "merchelloSettings_customStatusesIntroSuffix",
            ") on top of Merchello's core order lifecycle without breaking fulfilment or reporting state machines.",
          )}
        </p>

        ${this._isLoading
          ? html`<div class="loading"><uui-loader></uui-loader></div>`
          : this._loadError
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._loadError}</span>
                  <uui-button
                    compact
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                    @click=${() => void this._loadStatuses()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._statuses.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-tag"
                    headline=${localizeTerm(this, "merchelloSettings_noCustomStatuses", "No custom order statuses defined yet.")}
                  >
                    ${this._canWrite
                      ? html`
                          <uui-button slot="actions" look="primary" label=${addLabel} @click=${() => void this._openStatusModal()}>
                            <uui-icon name="icon-add"></uui-icon>
                            ${addLabel}
                          </uui-button>
                        `
                      : nothing}
                  </merchello-empty-state>
                `
              : nothing}

        <!-- Always keep container mounted for UmbSorterController -->
        <div class="sortable-list" ?hidden=${this._isLoading || Boolean(this._loadError) || this._statuses.length === 0}>
          ${this._statuses.map(
            (status, index) => html`
              <div
                class="sortable-item ${status.isActive ? "active" : "inactive"}"
                style="--status-accent: ${status.colorHex}"
                data-status-id=${status.id}
              >
                <div class="item-main">
                  ${this._canWrite
                    ? html`
                        <span
                          class="drag-handle"
                          title=${localizeTerm(this, "merchelloSettings_dragToReorder", "Drag to reorder")}
                        >
                          <uui-icon name="icon-navigation"></uui-icon>
                        </span>
                      `
                    : nothing}
                  <span class="order-index">${index + 1}</span>
                  <div class="item-copy">
                    <div class="item-title-row">
                      <span class="status-pill" style="--pill-color: ${status.colorHex}">
                        <span class="pill-dot"></span>
                        ${status.name}
                      </span>
                      <code class="alias-chip">${status.alias}</code>
                      <span class="mapped-meta">
                        ${localizeTerm(this, "merchelloSettings_mappedToPrefix", "Maps to:")}
                        <strong>${this._getOrderStatusLabel(status.mappedOrderStatus, status.mappedOrderStatusLabel)}</strong>
                      </span>
                    </div>
                  </div>
                </div>

                <div class="item-actions">
                  ${this._canWrite
                    ? html`
                        <uui-toggle
                          label=${localizeTerm(
                            this,
                            "merchelloSettings_toggleReasonActiveAria",
                            "Toggle %0% active",
                            status.name,
                          )}
                          .checked=${status.isActive}
                          ?disabled=${this._togglingIds.has(status.id)}
                          @change=${(e: Event) =>
                            void this._toggleActive(status, (e.target as HTMLInputElement).checked)}
                        >
                          <uui-visually-hidden>
                            ${localizeTerm(
                              this,
                              "merchelloSettings_toggleReasonActiveAria",
                              "Toggle %0% active",
                              status.name,
                            )}
                          </uui-visually-hidden>
                        </uui-toggle>
                        <div class="move-buttons">
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(
                              this,
                              "merchelloSettings_moveReasonUpAria",
                              "Move %0% up",
                              status.name,
                            )}
                            ?disabled=${index === 0}
                            @click=${() => this._moveStatus(index, -1)}
                          >
                            <uui-icon name="icon-arrow-up"></uui-icon>
                          </uui-button>
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(
                              this,
                              "merchelloSettings_moveReasonDownAria",
                              "Move %0% down",
                              status.name,
                            )}
                            ?disabled=${index === this._statuses.length - 1}
                            @click=${() => this._moveStatus(index, 1)}
                          >
                            <uui-icon name="icon-arrow-down"></uui-icon>
                          </uui-button>
                        </div>
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloSettings_editReasonAria", "Edit %0%", status.name)}
                          @click=${() => void this._openStatusModal(status)}
                        >
                          <uui-icon name="icon-edit"></uui-icon>
                        </uui-button>
                        <uui-button
                          compact
                          look="secondary"
                          color="danger"
                          label=${localizeTerm(this, "merchelloSettings_deleteReasonAria", "Delete %0%", status.name)}
                          @click=${() => void this._deleteStatus(status)}
                        >
                          <uui-icon name="icon-trash"></uui-icon>
                        </uui-button>
                      `
                    : html`
                        <uui-tag look="secondary" color=${status.isActive ? "positive" : "default"}>
                          ${status.isActive
                            ? localizeTerm(this, "merchelloCommon_active", "Active")
                            : localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
                        </uui-tag>
                      `}
                </div>
              </div>
            `,
          )}
        </div>
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .intro {
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      line-height: 1.45;
    }

    .loading {
      display: flex;
      justify-content: center;
      padding: var(--uui-size-space-6);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      font-size: 0.875rem;
    }

    .error-banner span {
      flex: 1;
    }

    .sortable-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .sortable-list[hidden] {
      display: none;
    }

    .sortable-item {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      padding: var(--uui-size-space-3) var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-inline-start: 3px solid var(--status-accent, var(--uui-color-interactive));
      border-radius: var(--uui-border-radius);
      transition: background-color 0.15s ease;
    }

    .sortable-item:hover {
      background: var(--uui-color-surface-emphasis);
    }

    .sortable-item.inactive {
      opacity: 0.75;
    }

    .sortable-item.--umb-sorter-placeholder {
      visibility: hidden;
      position: relative;
    }

    .sortable-item.--umb-sorter-placeholder::after {
      content: "";
      position: absolute;
      inset: 0;
      border: 2px dashed var(--uui-color-divider-emphasis);
      border-radius: var(--uui-border-radius);
      visibility: visible;
      background: var(--uui-color-surface-alt);
    }

    .item-main {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      min-width: 0;
      flex: 1;
    }

    .drag-handle {
      cursor: grab;
      color: var(--uui-color-text-alt);
      display: inline-flex;
      align-items: center;
      padding: var(--uui-size-space-1);
      flex-shrink: 0;
    }

    .drag-handle:active {
      cursor: grabbing;
    }

    .order-index {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      min-width: 24px;
      height: 24px;
      padding: 0 6px;
      border-radius: 999px;
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
      font-size: 0.75rem;
      font-weight: 600;
      font-variant-numeric: tabular-nums;
      flex-shrink: 0;
    }

    .item-copy {
      min-width: 0;
    }

    .item-title-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .status-pill {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 3px 10px;
      border-radius: 999px;
      font-size: 0.8125rem;
      font-weight: 600;
      border: 1px solid var(--pill-color, #3544b1);
      color: var(--uui-color-text);
      background: var(--uui-color-surface);
      white-space: nowrap;
    }

    .pill-dot {
      width: 8px;
      height: 8px;
      border-radius: 50%;
      background: var(--pill-color, #3544b1);
      flex-shrink: 0;
    }

    .alias-chip {
      font-size: 0.75rem;
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
    }

    .mapped-meta {
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .mapped-meta strong {
      color: var(--uui-color-text);
      font-weight: 600;
    }

    .item-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }

    .move-buttons {
      display: inline-flex;
      align-items: center;
      gap: 2px;
    }

    @media (max-width: 720px) {
      .sortable-item {
        flex-direction: column;
        align-items: stretch;
      }

      .item-actions {
        justify-content: flex-end;
      }
    }
  `;
}

export default MerchelloCustomOrderStatusesTabElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-custom-order-statuses-tab": MerchelloCustomOrderStatusesTabElement;
  }
}
