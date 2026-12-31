import { html, css, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { OrderStatus } from "@orders/types/order.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  CustomOrderStatusModalData,
  CustomOrderStatusModalValue,
} from "@settings/modals/custom-order-status-modal.token.js";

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

@customElement("merchello-custom-order-status-modal")
export class MerchelloCustomOrderStatusModalElement extends UmbModalBaseElement<
  CustomOrderStatusModalData,
  CustomOrderStatusModalValue
> {
  #notificationContext?: UmbNotificationContext;

  @state() private _name = "";
  @state() private _alias = "";
  @state() private _colorHex = "#3544B1";
  @state() private _mappedOrderStatus: OrderStatus = OrderStatus.Processing;
  @state() private _isActive = true;
  @state() private _triggerEmailTopic = "";
  @state() private _triggerWebhookTopic = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  #aliasManuallyEdited = false;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    const status = this.data?.status;
    if (status) {
      this._name = status.name;
      this._alias = status.alias;
      this._colorHex = status.colorHex;
      this._mappedOrderStatus = status.mappedOrderStatus;
      this._isActive = status.isActive;
      this._triggerEmailTopic = status.triggerEmailTopic ?? "";
      this._triggerWebhookTopic = status.triggerWebhookTopic ?? "";
      this.#aliasManuallyEdited = true;
    }
  }

  private get _isEdit(): boolean {
    return Boolean(this.data?.status);
  }

  private _handleNameInput(e: Event): void {
    const val = (e.target as HTMLInputElement).value;
    this._name = val;
    this._errorMessage = null;
    if (!this._isEdit && !this.#aliasManuallyEdited) {
      this._alias = val
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]+/g, "-")
        .replace(/^-+|-+$/g, "");
    }
  }

  private async _handleSubmit(e: Event): Promise<void> {
    e.preventDefault();
    if (this._isSaving) return;

    if (!this._alias.trim() || !this._name.trim()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloSettings_aliasAndNameRequired",
        "Both Alias and Name are required.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const payload = {
      alias: this._alias.trim().toLowerCase(),
      name: this._name.trim(),
      colorHex: this._colorHex.trim() || "#3544B1",
      mappedOrderStatus: this._mappedOrderStatus,
      sortOrder: this.data?.status?.sortOrder ?? this.data?.nextSortOrder ?? 10,
      isActive: this._isActive,
      triggerEmailTopic: this._triggerEmailTopic.trim() || null,
      triggerWebhookTopic: this._triggerWebhookTopic.trim() || null,
    };

    const { error } = this.data?.status
      ? await MerchelloApi.updateCustomOrderStatus(this.data.status.id, payload)
      : await MerchelloApi.createCustomOrderStatus(payload);

    this._isSaving = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloSettings_savedHeadline", "Saved"),
        message: this._isEdit
          ? localizeTerm(this, "merchelloSettings_customStatusUpdated", "Custom order status updated.")
          : localizeTerm(this, "merchelloSettings_customStatusCreated", "Custom order status created."),
      },
    });

    this.value = { isSaved: true };
    this.modalContext?.submit();
  }

  override render() {
    const headline = this._isEdit
      ? localizeTerm(this, "merchelloSettings_editCustomStatusTitle", "Edit Custom Order Status")
      : localizeTerm(this, "merchelloSettings_newCustomStatusTitle", "New Custom Order Status");

    const mappedOptions = ORDER_STATUS_DEFINITIONS.map((o) => ({
      name: localizeTerm(this, o.key, o.fallback),
      value: String(o.value),
      selected: o.value === this._mappedOrderStatus,
    }));

    return html`
      <umb-body-layout headline=${headline}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <uui-box>
            <uui-form>
              <form id="custom-order-status-form" @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="status-name" required>
                    ${localizeTerm(this, "merchelloSettings_displayNameLabel", "Display Name")}
                  </uui-label>
                  <uui-input
                    ${umbFocus()}
                    id="status-name"
                    label=${localizeTerm(this, "merchelloSettings_displayNameLabel", "Display Name")}
                    .value=${this._name}
                    placeholder=${localizeTerm(this, "merchelloSettings_customStatusesExample1", "Awaiting Engraving")}
                    required
                    @input=${this._handleNameInput}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="status-alias" required>
                    ${localizeTerm(this, "merchelloCommon_alias", "Alias")}
                  </uui-label>
                  <uui-input
                    id="status-alias"
                    label=${localizeTerm(this, "merchelloSettings_statusAliasAria", "Status alias")}
                    .value=${this._alias}
                    placeholder="awaiting-engraving"
                    required
                    @input=${(e: Event) => {
                      this.#aliasManuallyEdited = true;
                      this._alias = (e.target as HTMLInputElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="status-mapped">
                    ${localizeTerm(this, "merchelloSettings_mappedCoreStatusLabel", "Mapped Core Status")}
                  </uui-label>
                  <uui-select
                    id="status-mapped"
                    label=${localizeTerm(this, "merchelloSettings_mappedCoreStatusAria", "Mapped core order status")}
                    .options=${mappedOptions}
                    @change=${(e: Event) =>
                      (this._mappedOrderStatus = Number((e.target as HTMLSelectElement).value) as OrderStatus)}
                  ></uui-select>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="status-color">
                    ${localizeTerm(this, "merchelloSettings_badgeColorLabel", "Badge Colour")}
                  </uui-label>
                  <div class="color-row">
                    <input
                      type="color"
                      aria-label=${localizeTerm(this, "merchelloSettings_badgeColorPickerAria", "Badge colour picker")}
                      .value=${this._colorHex}
                      @input=${(e: Event) => (this._colorHex = (e.target as HTMLInputElement).value)}
                    />
                    <uui-input
                      id="status-color"
                      label=${localizeTerm(this, "merchelloSettings_badgeColorHexAria", "Badge colour hex")}
                      .value=${this._colorHex}
                      @input=${(e: Event) => (this._colorHex = (e.target as HTMLInputElement).value)}
                    ></uui-input>
                    <span class="status-pill" style="--pill-color: ${this._colorHex}">
                      <span class="pill-dot"></span>
                      ${this._name.trim() || localizeTerm(this, "merchelloCommon_preview", "Preview")}
                    </span>
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="status-email-topic">
                    ${localizeTerm(this, "merchelloSettings_optionalEmailTopicLabel", "Optional Email Topic")}
                  </uui-label>
                  <div slot="description">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_optionalEmailTopicDesc",
                      "Optional topic key matched against Merchello > Emails when an order enters this sub-status. Leave blank to send no extra email.",
                    )}
                  </div>
                  <uui-input
                    id="status-email-topic"
                    label=${localizeTerm(this, "merchelloSettings_triggerEmailTopicAria", "Trigger email topic")}
                    .value=${this._triggerEmailTopic}
                    placeholder="email.order.awaiting_engraving"
                    @input=${(e: Event) => (this._triggerEmailTopic = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="status-webhook-topic">
                    ${localizeTerm(this, "merchelloSettings_optionalWebhookTopicLabel", "Optional Webhook Topic")}
                  </uui-label>
                  <div slot="description">
                    ${localizeTerm(
                      this,
                      "merchelloSettings_optionalWebhookTopicDesc",
                      "Optional custom webhook event topic dispatched to matching subscribers in Merchello > Webhooks when an order enters this sub-status.",
                    )}
                  </div>
                  <uui-input
                    id="status-webhook-topic"
                    label=${localizeTerm(this, "merchelloSettings_triggerWebhookTopicAria", "Trigger webhook topic")}
                    .value=${this._triggerWebhookTopic}
                    placeholder="webhook.order.awaiting_engraving"
                    @input=${(e: Event) => (this._triggerWebhookTopic = (e.target as HTMLInputElement).value)}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloCommon_active", "Active")}
                    .checked=${this._isActive}
                    @change=${(e: Event) => (this._isActive = (e.target as HTMLInputElement).checked)}
                  ></uui-toggle>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>
        </div>

        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => this.modalContext?.reject()}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            type="submit"
            form="custom-order-status-form"
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloSettings_saveCustomStatusAria", "Save Custom Status")}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving}
          >
            ${this._isEdit
              ? localizeTerm(this, "merchelloSettings_updateStatusButton", "Update Status")
              : localizeTerm(this, "merchelloSettings_createStatusButton", "Create Status")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      :host {
        --merchello-modal-min-width: 100%;
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
      }

      form {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      .color-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .color-row input[type="color"] {
        width: 38px;
        height: 36px;
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        padding: 2px;
        background: transparent;
        cursor: pointer;
        flex-shrink: 0;
      }

      .color-row uui-input {
        width: 120px;
        flex: 0 0 120px;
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
    `,
  ];
}

export default MerchelloCustomOrderStatusModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-custom-order-status-modal": MerchelloCustomOrderStatusModalElement;
  }
}
