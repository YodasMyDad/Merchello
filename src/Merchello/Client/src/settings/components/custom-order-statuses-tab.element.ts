import { LitElement, css, html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_CONFIRM_MODAL, UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  OrderStatus,
  type CustomOrderStatusDto,
} from "@orders/types/order.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

const ORDER_STATUS_DEFINITIONS: Array<{
  value: OrderStatus;
  key: string;
  fallback: string;
}> = [
  { value: OrderStatus.Pending, key: "merchelloStatus_pending", fallback: "Pending" },
  {
    value: OrderStatus.AwaitingStock,
    key: "merchelloSettings_orderStatusAwaitingStock",
    fallback: "Awaiting Stock",
  },
  {
    value: OrderStatus.ReadyToFulfill,
    key: "merchelloStatus_readyToFulfil",
    fallback: "Ready to Fulfil",
  },
  { value: OrderStatus.Processing, key: "merchelloStatus_processing", fallback: "Processing" },
  {
    value: OrderStatus.PartiallyShipped,
    key: "merchelloSettings_orderStatusPartiallyShipped",
    fallback: "Partially Shipped",
  },
  { value: OrderStatus.Shipped, key: "merchelloStatus_shipped", fallback: "Shipped" },
  { value: OrderStatus.Completed, key: "merchelloStatus_completed", fallback: "Completed" },
  { value: OrderStatus.OnHold, key: "merchelloStatus_onHold", fallback: "On Hold" },
  { value: OrderStatus.Cancelled, key: "merchelloStatus_cancelled", fallback: "Cancelled" },
  {
    value: OrderStatus.FulfilmentFailed,
    key: "merchelloSettings_orderStatusFulfilmentFailed",
    fallback: "Fulfilment Failed",
  },
];

@customElement("merchello-custom-order-statuses-tab")
export class MerchelloCustomOrderStatusesTabElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);
  #modalManager?: UmbModalManagerContext;
  #notificationContext?: UmbNotificationContext;

  @state() private _statuses: CustomOrderStatusDto[] = [];
  @state() private _isLoading = true;
  @state() private _showForm = false;
  @state() private _editingId: string | null = null;
  @state() private _alias = "";
  @state() private _name = "";
  @state() private _colorHex = "#3544B1";
  @state() private _mappedOrderStatus: OrderStatus = OrderStatus.Processing;
  @state() private _sortOrder = "0";
  @state() private _isActive = true;
  @state() private _triggerEmailTopic = "";
  @state() private _triggerWebhookTopic = "";
  @state() private _isSaving = false;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
    });
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  #handleStoreChanged = (): void => {
    this._showForm = false;
    this._editingId = null;
    void this._loadStatuses();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:store-changed", this.#handleStoreChanged);
    void this._loadStatuses();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:store-changed", this.#handleStoreChanged);
  }

  private get _canWrite(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.settingsWrite);
  }

  private async _loadStatuses(): Promise<void> {
    this._isLoading = true;
    const { data, error } = await MerchelloApi.getCustomOrderStatuses();
    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
    } else if (data) {
      this._statuses = data;
    }
    this._isLoading = false;
  }

  private _openForm(status?: CustomOrderStatusDto): void {
    this._editingId = status?.id ?? null;
    this._alias = status?.alias ?? "";
    this._name = status?.name ?? "";
    this._colorHex = status?.colorHex ?? "#3544B1";
    this._mappedOrderStatus = status?.mappedOrderStatus ?? OrderStatus.Processing;
    this._sortOrder = String(status?.sortOrder ?? this._statuses.length * 10);
    this._isActive = status?.isActive ?? true;
    this._triggerEmailTopic = status?.triggerEmailTopic ?? "";
    this._triggerWebhookTopic = status?.triggerWebhookTopic ?? "";
    this._showForm = true;
  }

  private _handleNameInput(e: Event): void {
    const val = (e.target as HTMLInputElement).value;
    this._name = val;
    if (!this._editingId && !this._alias) {
      this._alias = val
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, "-")
        .replace(/^-+|-+$/g, "");
    }
  }

  private async _saveStatus(): Promise<void> {
    if (this._isSaving || !this._canWrite) return;
    if (!this._alias.trim() || !this._name.trim()) {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloSettings_validationHeadline", "Validation"),
          message: localizeTerm(
            this,
            "merchelloSettings_aliasAndNameRequired",
            "Both Alias and Name are required.",
          ),
        },
      });
      return;
    }

    this._isSaving = true;
    const payload = {
      alias: this._alias.trim().toLowerCase(),
      name: this._name.trim(),
      colorHex: this._colorHex.trim() || "#3544B1",
      mappedOrderStatus: this._mappedOrderStatus,
      sortOrder: Number.parseInt(this._sortOrder, 10) || 0,
      isActive: this._isActive,
      triggerEmailTopic: this._triggerEmailTopic.trim() || null,
      triggerWebhookTopic: this._triggerWebhookTopic.trim() || null,
    };

    const { error } = this._editingId
      ? await MerchelloApi.updateCustomOrderStatus(this._editingId, payload)
      : await MerchelloApi.createCustomOrderStatus(payload);

    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: localizeTerm(this, "merchelloStatus_error", "Error"), message: error.message },
      });
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_savedHeadline", "Saved"),
        message: this._editingId
          ? localizeTerm(this, "merchelloSettings_customStatusUpdated", "Custom order status updated.")
          : localizeTerm(this, "merchelloSettings_customStatusCreated", "Custom order status created."),
      },
    });
    this._showForm = false;
    this._editingId = null;
    await this._loadStatuses();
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
    const mappedOptions = ORDER_STATUS_DEFINITIONS.map((o) => ({
      name: localizeTerm(this, o.key, o.fallback),
      value: String(o.value),
      selected: o.value === this._mappedOrderStatus,
    }));

    return html`
      <uui-box
        headline=${localizeTerm(
          this,
          "merchelloSettings_customStatusesHeadline",
          "Custom Order Sub-Statuses",
        )}>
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

        ${this._canWrite
          ? html`
              <div class="toolbar">
                <uui-button
                  look="primary"
                  label=${localizeTerm(this, "merchelloSettings_addCustomStatus", "Add Custom Status")}
                  @click=${() => this._openForm()}>
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloSettings_addCustomStatus", "Add Custom Status")}
                </uui-button>
              </div>
            `
          : nothing}

        ${this._showForm && this._canWrite
          ? html`
              <div class="editor-card">
                <h4>
                  ${this._editingId
                    ? localizeTerm(
                        this,
                        "merchelloSettings_editCustomStatusTitle",
                        "Edit Custom Order Status",
                      )
                    : localizeTerm(
                        this,
                        "merchelloSettings_newCustomStatusTitle",
                        "New Custom Order Status",
                      )}
                </h4>
                <div class="form-grid">
                  <uui-form-layout-item>
                    <uui-label slot="label" required>
                      ${localizeTerm(this, "merchelloSettings_displayNameLabel", "Display Name")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloSettings_displayNameLabel", "Display Name")}
                      .value=${this._name}
                      placeholder=${localizeTerm(
                        this,
                        "merchelloSettings_customStatusesExample1",
                        "Awaiting Engraving",
                      )}
                      @input=${this._handleNameInput}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label" required>
                      ${localizeTerm(this, "merchelloCommon_alias", "Alias")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloSettings_statusAliasAria", "Status alias")}
                      .value=${this._alias}
                      placeholder="awaiting-engraving"
                      @input=${(e: Event) => (this._alias = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloSettings_mappedCoreStatusLabel", "Mapped Core Status")}
                    </uui-label>
                    <uui-select
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_mappedCoreStatusAria",
                        "Mapped core order status",
                      )}
                      .options=${mappedOptions}
                      @change=${(e: Event) =>
                        (this._mappedOrderStatus = Number((e.target as HTMLSelectElement).value) as OrderStatus)}
                    ></uui-select>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloSettings_badgeColorLabel", "Badge Colour")}
                    </uui-label>
                    <div class="color-row">
                      <input
                        type="color"
                        aria-label=${localizeTerm(
                          this,
                          "merchelloSettings_badgeColorPickerAria",
                          "Badge colour picker",
                        )}
                        .value=${this._colorHex}
                        @input=${(e: Event) => (this._colorHex = (e.target as HTMLInputElement).value)}
                      />
                      <uui-input
                        label=${localizeTerm(
                          this,
                          "merchelloSettings_badgeColorHexAria",
                          "Badge colour hex",
                        )}
                        .value=${this._colorHex}
                        @input=${(e: Event) => (this._colorHex = (e.target as HTMLInputElement).value)}
                      ></uui-input>
                    </div>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(this, "merchelloCommon_sortOrder", "Sort order")}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloCommon_sortOrder", "Sort order")}
                      type="number"
                      .value=${this._sortOrder}
                      @input=${(e: Event) => (this._sortOrder = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(
                        this,
                        "merchelloSettings_optionalEmailTopicLabel",
                        "Optional Email Topic",
                      )}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_triggerEmailTopicAria",
                        "Trigger email topic",
                      )}
                      .value=${this._triggerEmailTopic}
                      placeholder="order.custom_status_changed"
                      @input=${(e: Event) => (this._triggerEmailTopic = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                  <uui-form-layout-item>
                    <uui-label slot="label">
                      ${localizeTerm(
                        this,
                        "merchelloSettings_optionalWebhookTopicLabel",
                        "Optional Webhook Topic",
                      )}
                    </uui-label>
                    <uui-input
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_triggerWebhookTopicAria",
                        "Trigger webhook topic",
                      )}
                      .value=${this._triggerWebhookTopic}
                      placeholder="order.custom_status_changed"
                      @input=${(e: Event) => (this._triggerWebhookTopic = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                  </uui-form-layout-item>
                </div>
                <div class="editor-footer">
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloCommon_active", "Active")}
                    .checked=${this._isActive}
                    @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
                  ></uui-toggle>
                  <div class="editor-buttons">
                    <uui-button
                      look="secondary"
                      label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                      @click=${() => (this._showForm = false)}>
                      ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
                    </uui-button>
                    <uui-button
                      look="primary"
                      color="positive"
                      label=${localizeTerm(
                        this,
                        "merchelloSettings_saveCustomStatusAria",
                        "Save Custom Status",
                      )}
                      ?disabled=${this._isSaving}
                      @click=${this._saveStatus}
                    >
                      ${this._editingId
                        ? localizeTerm(this, "merchelloSettings_updateStatusButton", "Update Status")
                        : localizeTerm(this, "merchelloSettings_createStatusButton", "Create Status")}
                    </uui-button>
                  </div>
                </div>
              </div>
            `
          : nothing}

        ${this._isLoading
          ? html`<uui-loader></uui-loader>`
          : this._statuses.length === 0
            ? html`<p class="empty">${localizeTerm(
                this,
                "merchelloSettings_noCustomStatuses",
                "No custom order statuses defined yet.",
              )}</p>`
            : html`
                <uui-table>
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_colBadge", "Badge")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_alias", "Alias")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloSettings_mappedCoreStatusLabel", "Mapped Core Status")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_active", "Active")}</uui-table-head-cell>
                    ${this._canWrite
                      ? html`<uui-table-head-cell class="actions-col">${localizeTerm(
                          this,
                          "merchelloCommon_actions",
                          "Actions",
                        )}</uui-table-head-cell>`
                      : nothing}
                  </uui-table-head>
                  ${this._statuses.map(
                    (status) => html`
                      <uui-table-row>
                        <uui-table-cell>
                          <span class="status-pill" style="--pill-color: ${status.colorHex}">
                            <span class="pill-dot"></span>
                            ${status.name}
                          </span>
                        </uui-table-cell>
                        <uui-table-cell><code>${status.alias}</code></uui-table-cell>
                        <uui-table-cell>${this._getOrderStatusLabel(status.mappedOrderStatus, status.mappedOrderStatusLabel)}</uui-table-cell>
                        <uui-table-cell>
                          ${status.isActive
                            ? localizeTerm(this, "merchelloCommon_active", "Active")
                            : localizeTerm(this, "merchelloCommon_inactive", "Inactive")}
                        </uui-table-cell>
                        ${this._canWrite
                          ? html`
                              <uui-table-cell class="actions-col">
                                <uui-button
                                  compact
                                  look="secondary"
                                  label=${localizeTerm(this, "merchelloCommon_edit", "Edit")}
                                  @click=${() => this._openForm(status)}>
                                  <uui-icon name="icon-edit"></uui-icon>
                                </uui-button>
                                <uui-button
                                  compact
                                  look="secondary"
                                  color="danger"
                                  label=${localizeTerm(this, "merchelloCommon_delete", "Delete")}
                                  @click=${() => this._deleteStatus(status)}>
                                  <uui-icon name="icon-trash"></uui-icon>
                                </uui-button>
                              </uui-table-cell>
                            `
                          : nothing}
                      </uui-table-row>
                    `
                  )}
                </uui-table>
              `}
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
    }
    .toolbar {
      margin-bottom: var(--uui-size-space-4);
    }
    .editor-card {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-4);
    }
    .editor-card h4 {
      margin: 0 0 var(--uui-size-space-3) 0;
    }
    .form-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(210px, 1fr));
      gap: var(--uui-size-space-3);
    }
    .color-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }
    .color-row input[type="color"] {
      width: 38px;
      height: 36px;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: 2px;
      background: transparent;
      cursor: pointer;
    }
    .editor-footer {
      display: flex;
      align-items: center;
      justify-content: space-between;
      margin-top: var(--uui-size-space-4);
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
    }
    .editor-buttons {
      display: flex;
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
    }
    .pill-dot {
      width: 8px;
      height: 8px;
      border-radius: 50%;
      background: var(--pill-color, #3544b1);
      flex-shrink: 0;
    }
    .actions-col {
      width: 110px;
      text-align: right;
    }
    .empty {
      color: var(--uui-color-text-alt);
      font-style: italic;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-custom-order-statuses-tab": MerchelloCustomOrderStatusesTabElement;
  }
}
