import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatItemCount, formatShortDate, getSafeHttpUrl } from "@shared/utils/formatting.js";
import type { ShipmentEditModalData, ShipmentEditModalValue } from "@orders/modals/shipment-edit-modal.token.js";
import { ShipmentStatus, type UpdateShipmentDto } from "@orders/types/order.types.js";

// Import shared components
import "@shared/components/line-item-identity.element.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";

@customElement("merchello-shipment-edit-modal")
export class MerchelloShipmentEditModalElement extends UmbModalBaseElement<
  ShipmentEditModalData,
  ShipmentEditModalValue
> {
  @state() private _carrier: string = "";
  @state() private _trackingNumber: string = "";
  @state() private _trackingUrl: string = "";
  @state() private _actualDeliveryDate: string = "";
  @state() private _isSaving: boolean = false;
  @state() private _errorMessage: string | null = null;

  #initialDeliveryDateInput: string = "";
  #isConnected = false;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    const shipment = this.data?.shipment;
    if (shipment) {
      this._carrier = shipment.carrier || "";
      this._trackingNumber = shipment.trackingNumber || "";
      this._trackingUrl = shipment.trackingUrl || "";
      this._actualDeliveryDate = shipment.actualDeliveryDate
        ? shipment.actualDeliveryDate.split("T")[0]
        : "";
      this.#initialDeliveryDateInput = this._actualDeliveryDate;
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private _handleSubmit(e: Event): void {
    e.preventDefault();
    this._handleSave();
  }

  private async _handleSave(): Promise<void> {
    const shipment = this.data?.shipment;
    if (!shipment || this._isSaving) return;

    const trimmedTrackingUrl = this._trackingUrl.trim();
    if (trimmedTrackingUrl && !getSafeHttpUrl(trimmedTrackingUrl)) {
      this._errorMessage = "Tracking URL must start with http:// or https://";
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    try {
      const canEditDeliveryDate =
        shipment.status === ShipmentStatus.Shipped || shipment.status === ShipmentStatus.Delivered;

      const deliveryDateChanged = this._actualDeliveryDate !== this.#initialDeliveryDateInput;
      const shouldClearDeliveryDate =
        canEditDeliveryDate && Boolean(this.#initialDeliveryDateInput) && !this._actualDeliveryDate;
      const nextActualDeliveryDate =
        canEditDeliveryDate && deliveryDateChanged && this._actualDeliveryDate
          ? `${this._actualDeliveryDate}T12:00:00Z`
          : undefined;

      const request: UpdateShipmentDto = {
        carrier: this._carrier.trim(),
        trackingNumber: this._trackingNumber.trim(),
        trackingUrl: trimmedTrackingUrl,
        actualDeliveryDate: nextActualDeliveryDate,
        clearActualDeliveryDate: shouldClearDeliveryDate || undefined,
      };

      const { error } = await MerchelloApi.updateShipment(shipment.id, request);
      if (!this.#isConnected) return;

      if (error) {
        this._errorMessage = error.message;
        return;
      }

      this.modalContext?.setValue({ isUpdated: true });
      this.modalContext?.submit();
    } catch (e) {
      if (!this.#isConnected) return;
      this._errorMessage = e instanceof Error ? e.message : "Failed to update shipment";
    } finally {
      if (this.#isConnected) {
        this._isSaving = false;
      }
    }
  }

  private _handleClose(): void {
    this.modalContext?.reject();
  }

  override render() {
    const shipment = this.data?.shipment;
    if (!shipment) return html`<div class="error">No shipment data</div>`;

    const totalItemQty = shipment.lineItems.reduce((sum, li) => sum + li.quantity, 0);
    const canEditDeliveryDate =
      shipment.status === ShipmentStatus.Shipped || shipment.status === ShipmentStatus.Delivered;

    return html`
      <umb-body-layout headline="Edit Shipment">
        <div id="main">
          <div class="shipment-summary">
            <div class="summary-row">
              <span class="label">Status:</span>
              <span>${shipment.statusLabel}</span>
            </div>
            <div class="summary-row">
              <span class="label">Created:</span>
              <span>${formatShortDate(shipment.dateCreated)}</span>
            </div>
            <div class="summary-row">
              <span class="label">Items:</span>
              <span>${formatItemCount(totalItemQty)}</span>
            </div>
          </div>

          ${this._errorMessage
            ? html`<div class="error-message" role="alert"><uui-icon name="icon-alert"></uui-icon> ${this._errorMessage}</div>`
            : nothing}

          <uui-box>
            <uui-form>
              <form id="shipment-edit-form" @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="carrier">Carrier</uui-label>
                  <uui-input
                    id="carrier"
                    label="Carrier"
                    placeholder="e.g., UPS, FedEx, DHL"
                    .value=${this._carrier}
                    @input=${(e: Event) => {
                      this._carrier = (e.target as HTMLInputElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="tracking-number">Tracking Number</uui-label>
                  <uui-input
                    id="tracking-number"
                    label="Tracking Number"
                    placeholder="Enter tracking number"
                    .value=${this._trackingNumber}
                    @input=${(e: Event) => {
                      this._trackingNumber = (e.target as HTMLInputElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="tracking-url">Tracking URL</uui-label>
                  <uui-input
                    id="tracking-url"
                    type="url"
                    label="Tracking URL"
                    placeholder="https://..."
                    .value=${this._trackingUrl}
                    @input=${(e: Event) => {
                      this._trackingUrl = (e.target as HTMLInputElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="delivery-date">Actual Delivery Date</uui-label>
                  <uui-input
                    id="delivery-date"
                    type="date"
                    label="Actual Delivery Date"
                    ?disabled=${!canEditDeliveryDate}
                    .value=${this._actualDeliveryDate}
                    @input=${(e: Event) => {
                      this._actualDeliveryDate = (e.target as HTMLInputElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                  <span slot="description">
                    ${canEditDeliveryDate
                      ? "Set to mark as delivered, or clear to revert back to shipped."
                      : "Mark this shipment as shipped before recording a delivery date."}
                  </span>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>

          <div class="items-section">
            <h3>Items in this shipment</h3>
            ${shipment.lineItems.map(
              (item) => html`
                <div class="item-row">
                  <merchello-line-item-identity
                    .mediaKey=${item.imageUrl ?? null}
                    name=${item.productRootName || item.name || ""}
                    .selectedOptions=${item.selectedOptions ?? []}
                    sku=${item.sku || ""}
                    size="small">
                  </merchello-line-item-identity>
                  <div class="item-qty">x${item.quantity}</div>
                </div>
              `
            )}
          </div>
        </div>

        <div slot="actions">
          <uui-button look="secondary" label="Cancel" ?disabled=${this._isSaving} @click=${this._handleClose}>
            Cancel
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label="Save Changes"
            ?disabled=${this._isSaving}
            @click=${this._handleSave}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : "Save Changes"}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .shipment-summary {
      background: var(--uui-color-surface-alt);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .summary-row {
      display: flex;
      gap: var(--uui-size-space-2);
      font-size: 0.875rem;
    }

    .summary-row .label {
      color: var(--uui-color-text-alt);
    }

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      font-size: 0.875rem;
    }

    uui-input {
      width: 100%;
    }

    .items-section {
      margin-top: var(--uui-size-space-5);
      padding-top: var(--uui-size-space-4);
      border-top: 1px solid var(--uui-color-border);
    }

    .items-section h3 {
      margin: 0 0 var(--uui-size-space-3);
      font-size: 0.875rem;
      font-weight: 600;
    }

    .item-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) 0;
    }

    .item-row:not(:last-child) {
      border-bottom: 1px solid var(--uui-color-border);
    }

    merchello-line-item-identity {
      flex: 1;
      min-width: 0;
    }

    .item-qty {
      font-weight: 600;
      font-size: 0.875rem;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloShipmentEditModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipment-edit-modal": MerchelloShipmentEditModalElement;
  }
}

