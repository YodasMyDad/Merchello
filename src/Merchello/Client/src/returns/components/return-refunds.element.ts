import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { ReturnRefundPartStatus, type ReturnRefundDto } from "@returns/types/return.types.js";

/** The refunds a return sent, one for each payment, with what is known about them. */
@customElement("merchello-return-refunds")
export class MerchelloReturnRefundsElement extends UmbElementMixin(LitElement) {
  @property({ attribute: false }) refunds: ReturnRefundDto[] = [];

  private _getStatusLabel(refund: ReturnRefundDto): string {
    switch (refund.status) {
      case ReturnRefundPartStatus.Unconfirmed:
        return localizeTerm(this, "merchelloReturns_refundNotConfirmed", "Not confirmed");
      case ReturnRefundPartStatus.AwaitingManualPayment:
        return localizeTerm(this, "merchelloReturns_refundToPayByHand", "To pay by hand");
      default:
        return localizeStatusLabel(this, refund.statusLabel, refund.statusCssClass);
    }
  }

  override render() {
    if (this.refunds.length === 0) return nothing;
    return html`
      <ul aria-label=${localizeTerm(this, "merchelloReturns_refundsLabel", "Refunds")}>
        ${this.refunds.map((refund) => {
          const reference = refund.refundTransactionId || refund.paymentTransactionId;
          return html`
            <li>
              <span class="payment">
                <span>${refund.paymentMethod || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment")}</span>
                ${reference ? html`<code>${reference}</code>` : nothing}
              </span>
              <span class="amount">${refund.formattedAmount}</span>
              <span class="badge ${refund.statusCssClass}">${this._getStatusLabel(refund)}</span>
            </li>
          `;
        })}
      </ul>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
      :host {
        display: block;
      }

      ul {
        list-style: none;
        margin: var(--uui-size-space-2) 0 0;
        padding: 0;
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
      }

      li {
        display: grid;
        grid-template-columns: minmax(0, 1fr) auto auto;
        align-items: center;
        gap: var(--uui-size-space-3);
        font-size: 0.875rem;
      }

      .payment {
        display: flex;
        flex-direction: column;
        min-width: 0;
      }

      code {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
        overflow-wrap: anywhere;
      }

      .amount {
        font-variant-numeric: tabular-nums;
      }
    `,
  ];
}

export default MerchelloReturnRefundsElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-return-refunds": MerchelloReturnRefundsElement;
  }
}
