import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  CancelInvoiceModalData,
  CancelInvoiceModalValue,
  CancelInvoiceResponse,
} from "@orders/modals/cancel-invoice-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-cancel-invoice-modal")
export class MerchelloCancelInvoiceModalElement extends UmbModalBaseElement<
  CancelInvoiceModalData,
  CancelInvoiceModalValue
> {
  @state() private _reason: string = "";
  @state() private _isSaving: boolean = false;
  @state() private _errorMessage: string | null = null;

  private _handleSubmit(e: Event): void {
    e.preventDefault();
    void this._handleConfirm();
  }

  private async _handleConfirm(): Promise<void> {
    if (this._isSaving) return;
    const invoiceId = this.data?.invoiceId;
    if (!invoiceId) return;

    const trimmedReason = this._reason.trim();
    if (!trimmedReason) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_cancellationReasonRequired",
        "Cancellation reason is required",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const request = this._cancelInvoice(invoiceId, trimmedReason);
    this.data?.onRequest?.(request);
    const { cancelledOrderCount, errorMessage } = await request;

    if (!this.isConnected) return;
    this._isSaving = false;

    if (errorMessage !== undefined) {
      this._errorMessage = errorMessage;
      return;
    }

    this.value = {
      cancelled: true,
      cancelledOrderCount,
    };
    this.modalContext?.submit();
  }

  private async _cancelInvoice(invoiceId: string, reason: string): Promise<CancelInvoiceResponse> {
    const { data, error } = await MerchelloApi.cancelInvoice(invoiceId, reason);
    if (error) return { errorMessage: error.message };
    if (data && !data.success) {
      return {
        errorMessage:
          data.errorMessage ?? localizeTerm(this, "merchelloOrders_failedToCancelInvoice", "Failed to cancel invoice"),
      };
    }

    return { cancelledOrderCount: data?.cancelledOrderCount };
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const invoiceNumber = this.data?.invoiceNumber ?? localizeTerm(this, "merchelloOrders_invoice", "Invoice");
    const cancelInvoiceLabel = localizeTerm(this, "merchelloOrders_cancelInvoice", "Cancel Invoice");
    const keepInvoiceLabel = localizeTerm(this, "merchelloOrders_keepInvoice", "Keep Invoice");

    return html`
      <umb-body-layout headline=${cancelInvoiceLabel}>
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-message" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <div class="warning-box" role="status">
            <uui-icon name="icon-alert"></uui-icon>
            <div>
              <strong>
                ${localizeTerm(this, "merchelloOrders_cancelInvoiceConfirmTitle", "Cancel %0%?", invoiceNumber)}
              </strong>
              <p>${localizeTerm(this, "merchelloOrders_cancelInvoiceWillLabel", "This action will:")}</p>
              <ul>
                <li>${localizeTerm(this, "merchelloOrders_cancelInvoiceBullet1", "Mark the invoice as cancelled")}</li>
                <li>
                  ${localizeTerm(
                    this,
                    "merchelloOrders_cancelInvoiceBullet2",
                    "Cancel all unfulfilled orders and any Preparing shipments",
                  )}
                </li>
                <li>
                  ${localizeTerm(
                    this,
                    "merchelloOrders_cancelInvoiceBullet3",
                    "Release reserved and unshipped stock back to inventory",
                  )}
                </li>
                <li>
                  ${localizeTerm(this, "merchelloOrders_cancelInvoiceBullet4", "Deactivate any active payment links")}
                </li>
              </ul>
              <p>
                <strong>${localizeTerm(this, "merchelloOrders_notePrefix", "Note:")}</strong>
                ${localizeTerm(
                  this,
                  "merchelloOrders_cancelInvoiceNote",
                  "Orders that are already shipped or completed will not be affected. Refunds must be processed separately.",
                )}
              </p>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloOrders_cancelInvoiceGiftCardNote",
                  "If a gift card was bought with this order, the customer can keep using it until you refund the payment.",
                )}
              </p>
            </div>
          </div>

          <uui-form>
            <form @submit=${this._handleSubmit}>
              <div class="form-field">
                <uui-label for="reason" required>
                  ${localizeTerm(this, "merchelloOrders_cancellationReasonLabel", "Reason for Cancellation")}
                </uui-label>
                <uui-textarea
                  ${umbFocus()}
                  id="reason"
                  label=${localizeTerm(this, "merchelloOrders_cancellationReasonAriaLabel", "Reason for cancellation")}
                  .value=${this._reason}
                  placeholder=${localizeTerm(
                    this,
                    "merchelloOrders_cancellationReasonPlaceholder",
                    "Enter the reason for cancelling this invoice...",
                  )}
                  required
                  @input=${(e: Event) => {
                    this._reason = (e.target as HTMLTextAreaElement).value;
                    if (this._errorMessage) {
                      this._errorMessage = null;
                    }
                  }}
                ></uui-textarea>
              </div>
            </form>
          </uui-form>
        </div>

        <div slot="actions">
          <uui-button
            label=${keepInvoiceLabel}
            look="secondary"
            @click=${this._handleCancel}
            ?disabled=${this._isSaving}
          >
            ${keepInvoiceLabel}
          </uui-button>
          <uui-button
            label=${cancelInvoiceLabel}
            look="primary"
            color="danger"
            @click=${this._handleConfirm}
            ?disabled=${this._isSaving || !this._reason.trim()}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            ${cancelInvoiceLabel}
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

    .error-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .warning-box {
      display: flex;
      gap: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-5);
    }

    .warning-box uui-icon {
      font-size: 1.5rem;
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .warning-box p {
      margin: var(--uui-size-space-2) 0;
    }

    .warning-box ul {
      margin: var(--uui-size-space-2) 0;
      padding-inline-start: var(--uui-size-space-5);
    }

    .warning-box li {
      margin: var(--uui-size-space-1) 0;
    }

    .form-field {
      margin-bottom: var(--uui-size-space-4);
    }

    .form-field label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-1);
    }

    uui-textarea {
      width: 100%;
      min-height: 100px;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloCancelInvoiceModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-cancel-invoice-modal": MerchelloCancelInvoiceModalElement;
  }
}

