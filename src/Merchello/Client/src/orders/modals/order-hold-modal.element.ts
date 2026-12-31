import { css, customElement, html, nothing, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { OrderHoldModalData, OrderHoldModalValue } from "@orders/modals/order-hold-modal.token.js";
import type { FulfillmentOrderDto, OrderHoldDto } from "@orders/types/order.types.js";
import { describeHoldSource, describeHoldWarning } from "@orders/utils/order-hold.js";
import { localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

/** Asks why an order is put on hold or released, and does it. */
@customElement("merchello-order-hold-modal")
export class MerchelloOrderHoldModalElement extends UmbModalBaseElement<OrderHoldModalData, OrderHoldModalValue> {
  @state() private _reason = "";
  @state() private _isSaving = false;
  @state() private _hasOrderChanged = false;
  @state() private _errorMessage: string | null = null;

  private _handleSubmit(e: Event): void {
    e.preventDefault();
    void this._handleConfirm();
  }

  private async _handleConfirm(): Promise<void> {
    const { action, order } = this.data ?? {};
    const reason = this._reason.trim();
    if (!order || !reason || this._isSaving || this._hasOrderChanged) return;

    this._isSaving = true;
    this._errorMessage = null;
    const request =
      action === "release"
        ? MerchelloApi.releaseOrderHold(order.id, {
            holdVersion: order.hold?.version ?? "",
            acknowledgedWarnings: order.hold?.warnings ?? [],
            reason,
          })
        : MerchelloApi.placeOrderHold(order.id, { reason });
    this.data?.onRequest?.(request);
    const { data, error, statusCode } = await request;
    if (!this.isConnected) return;
    this._isSaving = false;

    if (statusCode === 409) {
      this._hasOrderChanged = true;
      return;
    }

    if (error || !data) {
      this._errorMessage = error?.message ?? localizeTerm(this, "merchelloStatus_error", "Error");
      return;
    }

    this.value = { statusLabel: data.statusLabel };
    this.modalContext?.submit();
  }

  private _handleReload(): void {
    this.value = {};
    this.modalContext?.submit();
  }

  private _renderReleaseInfo(order: FulfillmentOrderDto, hold: OrderHoldDto): unknown {
    return html`
      <p>${describeHoldSource(this, hold)}</p>
      ${hold.reason
        ? html`<p class="reason">${localizeTerm(this, "merchelloOrders_holdReason", "Reason: %0%", hold.reason)}</p>`
        : nothing}
      ${hold.warnings.length > 0
        ? html`
            <div class="warning-box" role="alert">
              <uui-icon name="icon-alert" aria-hidden="true"></uui-icon>
              <div>
                <strong>
                  ${localizeTerm(this, "merchelloOrders_holdWarningsTitle", "Check this before you release it:")}
                </strong>
                <ul>
                  ${hold.warnings.map((warning) => html`<li>${describeHoldWarning(this, warning)}</li>`)}
                </ul>
              </div>
            </div>
          `
        : nothing}
      <p>
        ${localizeTerm(
          this,
          "merchelloOrders_releaseHoldResult",
          "After the release the order status is: %0%.",
          localizeFulfilmentStatusLabel(this, hold.releaseStatusLabel),
        )}
        ${hold.submitsToFulfilmentProvider
          ? localizeTerm(
              this,
              "merchelloOrders_releaseHoldSubmits",
              "The order is sent to %0% at once.",
              order.fulfilmentProviderName ?? order.fulfilmentProviderKey ?? "",
            )
          : nothing}
      </p>
    `;
  }

  private _renderPlaceInfo(order: FulfillmentOrderDto): unknown {
    return html`
      ${order.fulfilmentProviderReference
        ? html`
            <div class="warning-box" role="alert">
              <uui-icon name="icon-alert" aria-hidden="true"></uui-icon>
              <span>
                ${localizeTerm(
                  this,
                  "merchelloOrders_putOnHoldProviderWarning",
                  "%0% already has this order, and a hold here does not stop them. Contact them too.",
                  order.fulfilmentProviderName ?? order.fulfilmentProviderKey ?? "",
                )}
              </span>
            </div>
          `
        : nothing}
      <p>
        ${localizeTerm(
          this,
          "merchelloOrders_putOnHoldInfo",
          "The order waits until somebody releases it. Until then it is not sent to a fulfilment provider, no shipment can be created and its downloads are blocked.",
        )}
      </p>
      <p>
        ${localizeTerm(
          this,
          "merchelloOrders_putOnHoldNotStopped",
          "A hold does not stop gift cards or subscriptions. If a payment arrives during the hold, a gift card on this order can still be issued and a subscription can still start.",
        )}
      </p>
      <p>
        ${localizeTerm(
          this,
          "merchelloOrders_putOnHoldEmailNote",
          "If your store emails customers when an order status changes, this customer gets that email, without your reason.",
        )}
      </p>
    `;
  }

  private _renderError(): unknown {
    const message = this._hasOrderChanged
      ? localizeTerm(
          this,
          "merchelloOrders_holdChanged",
          "This order changed since you opened it, so nothing was done. Reload it and check it again.",
        )
      : this._errorMessage;
    return message
      ? html`
          <div class="error-message" role="alert">
            <uui-icon name="icon-alert" aria-hidden="true"></uui-icon>
            <span>${message}</span>
          </div>
        `
      : nothing;
  }

  override render(): unknown {
    if (!this.data) return nothing;

    const { action, order } = this.data;
    const isRisky = action === "release" && (order.hold?.warnings.length ?? 0) > 0;
    const headline =
      action === "release"
        ? localizeTerm(this, "merchelloOrders_releaseHold", "Release hold")
        : localizeTerm(this, "merchelloOrders_putOnHold", "Put on hold");
    const confirmLabel = isRisky ? localizeTerm(this, "merchelloOrders_releaseAnyway", "Release anyway") : headline;
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const reloadLabel = localizeTerm(this, "merchelloCommon_reload", "Reload");

    return html`
      <umb-body-layout headline=${headline}>
        <uui-box>
          <div id="main">
            ${this._renderError()}
            ${action === "release" && order.hold
              ? this._renderReleaseInfo(order, order.hold)
              : this._renderPlaceInfo(order)}
            <form @submit=${this._handleSubmit}>
              <uui-label for="reason" required>${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}</uui-label>
              <uui-textarea
                ${umbFocus()}
                id="reason"
                label=${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}
                maxlength="500"
                required
                .value=${this._reason}
                ?disabled=${this._hasOrderChanged}
                @input=${(e: Event) => {
                  this._reason = (e.target as HTMLTextAreaElement).value;
                }}
              ></uui-textarea>
              <small>
                ${localizeTerm(this, "merchelloOrders_holdReasonHelp", "Only staff see this. It is saved on the timeline.")}
              </small>
            </form>
          </div>
        </uui-box>

        <div slot="actions">
          <uui-button
            label=${cancelLabel}
            look="secondary"
            ?disabled=${this._isSaving}
            @click=${() => (this._hasOrderChanged ? this._handleReload() : this._rejectModal())}
          >
            ${cancelLabel}
          </uui-button>
          ${this._hasOrderChanged
            ? html`<uui-button label=${reloadLabel} look="primary" @click=${this._handleReload}>${reloadLabel}</uui-button>`
            : html`
                <uui-button
                  label=${confirmLabel}
                  look="primary"
                  color=${isRisky ? "danger" : "positive"}
                  .state=${this._isSaving ? "waiting" : undefined}
                  ?disabled=${this._isSaving || !this._reason.trim()}
                  @click=${this._handleConfirm}
                >
                  ${confirmLabel}
                </uui-button>
              `}
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      p,
      ul {
        margin: 0;
      }

      ul {
        padding-inline-start: var(--uui-size-space-5);
      }

      .reason {
        overflow-wrap: anywhere;
        white-space: pre-line;
      }

      .warning-box,
      .error-message {
        display: flex;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
      }

      .warning-box {
        background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
        border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
        border-inline-start-width: 4px;
      }

      .warning-box uui-icon {
        flex-shrink: 0;
        margin-top: 2px;
        color: var(--merchello-color-warning-status-background, #8a6500);
      }

      .error-message {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .error-message uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

export default MerchelloOrderHoldModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-order-hold-modal": MerchelloOrderHoldModalElement;
  }
}
