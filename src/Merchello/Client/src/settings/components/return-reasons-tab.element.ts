import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ReturnReasonDto } from "@returns/types/return.types.js";
import { MERCHELLO_RETURN_REASON_MODAL } from "@settings/modals/return-reason-modal.token.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-return-reasons-tab")
export class MerchelloReturnReasonsTabElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;
  #isConnected = false;
  #loadRequestId = 0;
  #isReorderInFlight = false;
  #pendingReorderIds: string[] | null = null;
  #reorderDebounceHandle?: number;

  @state() private _reasons: ReturnReasonDto[] = [];
  @state() private _isLoading = true;
  @state() private _loadError: string | null = null;
  @state() private _togglingIds: Set<string> = new Set();

  #reasonSorter = new UmbSorterController<ReturnReasonDto>(this, {
    getUniqueOfElement: (element) => element.getAttribute("data-reason-id") ?? "",
    getUniqueOfModel: (model) => model.id,
    identifier: "Merchello.ReturnReasons.Sorter",
    itemSelector: ".sortable-item",
    containerSelector: ".sortable-list",
    onChange: ({ model }) => {
      if (!this._canWrite) return;
      this._reasons = model;
      this._queueReorder(model.map((r) => r.id));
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
    void this._loadReasons();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadReasons();
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this.#isConnected = false;
    this.#loadRequestId++;
    this.#reasonSorter.disable();
    this.#cancelPendingReorder();
    super.disconnectedCallback();
  }

  protected override updated(): void {
    if (this._canWrite && !this._isLoading && this._reasons.length > 1) {
      this.#reasonSorter.enable();
      this.#reasonSorter.setModel(this._reasons);
    } else {
      this.#reasonSorter.disable();
    }
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadReasons(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._loadError = null;
    const { data, error } = await MerchelloApi.getReturnReasons(false);
    if (!this.#isConnected || requestId !== this.#loadRequestId) return;

    if (error) {
      this._loadError =
        error.message ||
        localizeTerm(this, "merchelloSettings_failedToLoadReturnReasons", "Unable to load return reasons.");
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: this._loadError },
      });
    } else if (data) {
      this._reasons = data;
      this.#reasonSorter.setModel(this._reasons);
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

        const { error } = await MerchelloApi.reorderReturnReasons(orderedIds);
        if (!this.#isConnected) return;

        if (error) {
          this.#notificationContext?.peek("danger", {
            data: {
              headline: localizeTerm(this, "merchelloSettings_reorderFailed", "Reorder failed"),
              message: error.message,
            },
          });
          this.#pendingReorderIds = null;
          await this._loadReasons();
          break;
        }
      }
    } finally {
      this.#isReorderInFlight = false;
    }
  }

  private _moveReason(index: number, delta: -1 | 1): void {
    if (!this._canWrite) return;
    const targetIndex = index + delta;
    if (targetIndex < 0 || targetIndex >= this._reasons.length) return;

    const next = [...this._reasons];
    const [moved] = next.splice(index, 1);
    next.splice(targetIndex, 0, moved);
    this._reasons = next;
    this.#reasonSorter.setModel(next);
    this._queueReorder(next.map((r) => r.id));
  }

  private async _openReasonModal(reason?: ReturnReasonDto): Promise<void> {
    if (!this.#modalManager || !this._canWrite) return;
    const maxSort = this._reasons.reduce((max, r) => Math.max(max, r.sortOrder), 0);
    const modal = this.#modalManager.open(this, MERCHELLO_RETURN_REASON_MODAL, {
      data: {
        reason,
        nextSortOrder: maxSort + 10,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (result?.isSaved) {
      await this._loadReasons();
    }
  }

  private async _toggleActive(reason: ReturnReasonDto, checked: boolean): Promise<void> {
    if (!this._canWrite || this._togglingIds.has(reason.id)) return;

    const nextSet = new Set(this._togglingIds);
    nextSet.add(reason.id);
    this._togglingIds = nextSet;

    const { error } = await MerchelloApi.updateReturnReason(reason.id, {
      name: reason.name,
      description: reason.description ?? null,
      requiresCustomerComment: reason.requiresCustomerComment,
      isActive: checked,
      sortOrder: reason.sortOrder,
    });

    if (!this.#isConnected) return;

    const doneSet = new Set(this._togglingIds);
    doneSet.delete(reason.id);
    this._togglingIds = doneSet;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      await this._loadReasons();
      return;
    }

    this._reasons = this._reasons.map((r) => (r.id === reason.id ? { ...r, isActive: checked } : r));
    this.#reasonSorter.setModel(this._reasons);
  }

  private async _deleteReason(reason: ReturnReasonDto): Promise<void> {
    if (!this._canWrite) return;
    const modal = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
      data: {
        headline: localizeTerm(
          this,
          "merchelloSettings_deleteReturnReasonHeadline",
          "Delete Return Reason",
        ),
        content: localizeTerm(
          this,
          "merchelloSettings_deleteReturnReasonContent",
          'Delete "%0%"? Reasons already referenced by historical returns cannot be deleted — deactivate them instead.',
          reason.name,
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

    const { error } = await MerchelloApi.deleteReturnReason(reason.id);
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    await this._loadReasons();
  }

  override render() {
    const addLabel = localizeTerm(this, "merchelloSettings_addReturnReason", "Add Return Reason");

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_returnReasonsHeadline",
          "Return Reasons",
        )}
      >
        ${this._canWrite
          ? html`
              <div slot="header-actions">
                <uui-button look="primary" label=${addLabel} @click=${() => void this._openReasonModal()}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${addLabel}
                </uui-button>
              </div>
            `
          : nothing}

        <p class="intro">
          ${localizeTerm(
            this,
            "merchelloSettings_returnReasonsDragIntro",
            "Configure the return reasons customers and staff can select when creating an RMA. Drag rows to set the display order.",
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
                    @click=${() => void this._loadReasons()}
                  >
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._reasons.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-undo"
                    headline=${localizeTerm(this, "merchelloSettings_noReturnReasons", "No return reasons configured yet.")}
                    message=${localizeTerm(
                      this,
                      "merchelloSettings_noReturnReasonsMessage",
                      "Add return reasons so customers and staff can categorize returned items.",
                    )}
                  >
                    ${this._canWrite
                      ? html`
                          <uui-button slot="actions" look="primary" label=${addLabel} @click=${() => void this._openReasonModal()}>
                            <uui-icon name="icon-add"></uui-icon>
                            ${addLabel}
                          </uui-button>
                        `
                      : nothing}
                  </merchello-empty-state>
                `
              : nothing}

        <!-- Always keep container mounted for UmbSorterController -->
        <div class="sortable-list" ?hidden=${this._isLoading || Boolean(this._loadError) || this._reasons.length === 0}>
          ${this._reasons.map(
            (reason, index) => html`
              <div
                class="sortable-item ${reason.isActive ? "active" : "inactive"}"
                data-reason-id=${reason.id}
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
                      <strong class="item-name">${reason.name}</strong>
                      ${reason.requiresCustomerComment
                        ? html`
                            <uui-tag look="secondary">
                              ${localizeTerm(this, "merchelloSettings_commentRequiredBadge", "Comment required")}
                            </uui-tag>
                          `
                        : nothing}
                      ${!reason.isActive
                        ? html`
                            <uui-tag look="secondary" color="default">
                              ${localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
                            </uui-tag>
                          `
                        : nothing}
                    </div>
                    ${reason.description
                      ? html`<p class="item-description">${reason.description}</p>`
                      : nothing}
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
                            reason.name,
                          )}
                          .checked=${reason.isActive}
                          ?disabled=${this._togglingIds.has(reason.id)}
                          @change=${(e: Event) =>
                            void this._toggleActive(reason, (e.target as HTMLInputElement).checked)}
                        >
                          <uui-visually-hidden>
                            ${localizeTerm(
                              this,
                              "merchelloSettings_toggleReasonActiveAria",
                              "Toggle %0% active",
                              reason.name,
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
                              reason.name,
                            )}
                            ?disabled=${index === 0}
                            @click=${() => this._moveReason(index, -1)}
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
                              reason.name,
                            )}
                            ?disabled=${index === this._reasons.length - 1}
                            @click=${() => this._moveReason(index, 1)}
                          >
                            <uui-icon name="icon-arrow-down"></uui-icon>
                          </uui-button>
                        </div>
                        <uui-button
                          compact
                          look="secondary"
                          label=${localizeTerm(this, "merchelloSettings_editReasonAria", "Edit %0%", reason.name)}
                          @click=${() => void this._openReasonModal(reason)}
                        >
                          <uui-icon name="icon-edit"></uui-icon>
                        </uui-button>
                        <uui-button
                          compact
                          look="secondary"
                          color="danger"
                          label=${localizeTerm(this, "merchelloSettings_deleteReasonAria", "Delete %0%", reason.name)}
                          @click=${() => void this._deleteReason(reason)}
                        >
                          <uui-icon name="icon-trash"></uui-icon>
                        </uui-button>
                      `
                    : html`
                        <uui-tag look="secondary" color=${reason.isActive ? "positive" : "default"}>
                          ${reason.isActive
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
      border-inline-start: 3px solid var(--uui-color-positive);
      border-radius: var(--uui-border-radius);
      transition: border-color 0.15s ease, background-color 0.15s ease;
    }

    .sortable-item:hover {
      background: var(--uui-color-surface-emphasis);
    }

    .sortable-item.inactive {
      border-inline-start-color: var(--uui-color-border-emphasis);
      opacity: 0.78;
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
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .item-title-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .item-name {
      font-size: 0.9375rem;
      font-weight: 600;
      color: var(--uui-color-text);
    }

    .item-description {
      margin: 0;
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
      line-height: 1.4;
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

export default MerchelloReturnReasonsTabElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-reasons-tab": MerchelloReturnReasonsTabElement;
  }
}
