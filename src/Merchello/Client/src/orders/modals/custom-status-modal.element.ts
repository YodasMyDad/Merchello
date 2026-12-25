import { css, customElement, html, nothing, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import type { CustomStatusModalData, CustomStatusModalValue } from "@orders/modals/custom-status-modal.token.js";
import { OrderStatus } from "@orders/types/order.types.js";
import { localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";
import { localizeTerm } from "@localization/utils/localize.js";

/** Asks whether a custom status only labels the order, or also changes its real status. */
@customElement("merchello-custom-status-modal")
export class MerchelloCustomStatusModalElement extends UmbModalBaseElement<CustomStatusModalData, CustomStatusModalValue> {
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  private async _assign(isOrderStatusChanged: boolean): Promise<void> {
    if (!this.data || this._isSaving) return;

    this._isSaving = true;
    this._errorMessage = null;
    const request = MerchelloApi.assignOrderCustomStatus(this.data.order.id, {
      customOrderStatusId: this.data.customStatus.id,
      syncMappedOrderStatus: isOrderStatusChanged,
      expectedOrderStatus: this.data.order.status,
    });
    this.data.onRequest?.(request);
    const { error } = await request;
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this._errorMessage = error.message;
      return;
    }

    this.value = { isOrderStatusChanged };
    this.modalContext?.submit();
  }

  override render(): unknown {
    if (!this.data) return nothing;

    const { order, customStatus } = this.data;
    const mappedLabel = localizeFulfilmentStatusLabel(this, customStatus.mappedOrderStatusLabel);
    const isCancelling = customStatus.mappedOrderStatus === OrderStatus.Cancelled;
    // Changing the status here would end the hold without its warnings. Release hold shows them.
    const wouldEndHold = order.status === OrderStatus.OnHold && !isCancelling;
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const labelOnlyLabel = localizeTerm(this, "merchelloOrders_customStatusLabelOnly", "Change the label only");
    const changeStatusLabel = localizeTerm(this, "merchelloOrders_customStatusChangeStatus", "Change the order status too");

    return html`
      <uui-dialog-layout
        headline=${localizeTerm(this, "merchelloOrders_customStatusHeadline", "Assign \"%0%\"", customStatus.name)}
      >
        ${this._errorMessage ? html`<p class="error-message" role="alert">${this._errorMessage}</p>` : nothing}
        <p>
          ${wouldEndHold
            ? localizeTerm(
                this,
                "merchelloOrders_customStatusHeldInfo",
                "This custom status stands for the order status %0%, but the order is on hold and stays on hold. Only the label changes. To let the order go on, use Release hold.",
                mappedLabel,
              )
            : localizeTerm(
                this,
                "merchelloOrders_customStatusQuestion",
                "This custom status stands for the order status %0%, but the order is now %1%. Do you want to change the order status too?",
                mappedLabel,
                localizeFulfilmentStatusLabel(this, order.statusLabel),
              )}
        </p>
        ${wouldEndHold
          ? nothing
          : html`
              <p>
                ${isCancelling
                  ? localizeTerm(
                      this,
                      "merchelloOrders_customStatusCancelInfo",
                      "If you change it, the order is cancelled and its stock is released. No money is paid back.",
                    )
                  : localizeTerm(
                      this,
                      "merchelloOrders_customStatusChangeInfo",
                      "If you change it, stock, emails, webhooks and fulfilment follow the new order status.",
                    )}
              </p>
            `}

        <uui-button
          slot="actions"
          look="secondary"
          label=${cancelLabel}
          ?disabled=${this._isSaving}
          @click=${() => this._rejectModal()}
        >
          ${cancelLabel}
        </uui-button>
        <uui-button
          slot="actions"
          look=${wouldEndHold ? "primary" : "secondary"}
          label=${labelOnlyLabel}
          ?disabled=${this._isSaving}
          @click=${() => void this._assign(false)}
        >
          ${labelOnlyLabel}
        </uui-button>
        ${wouldEndHold
          ? nothing
          : html`
              <uui-button
                slot="actions"
                look="primary"
                color=${isCancelling ? "danger" : "positive"}
                label=${changeStatusLabel}
                ?disabled=${this._isSaving}
                @click=${() => void this._assign(true)}
              >
                ${changeStatusLabel}
              </uui-button>
            `}
      </uui-dialog-layout>
    `;
  }

  static override readonly styles = css`
    uui-dialog-layout {
      max-width: 42rem;
    }

    .error-message {
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }
  `;
}

export default MerchelloCustomStatusModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-custom-status-modal": MerchelloCustomStatusModalElement;
  }
}
