import { css, customElement, html, nothing, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type {
  ResolveDisputeModalData,
  ResolveDisputeModalValue,
  ResolveDisputeResponse,
} from "@orders/modals/resolve-dispute-modal.token.js";
import { formatDisputeReason, formatDisputeStatus } from "@orders/utils/dispute-labels.utils.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-resolve-dispute-modal")
export class MerchelloResolveDisputeModalElement extends UmbModalBaseElement<
  ResolveDisputeModalData,
  ResolveDisputeModalValue
> {
  @state() private _outcome: "won" | "lost" = "won";
  @state() private _amountInput = "";
  @state() private _reason = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this._outcome = "won";
    const payment = this.data?.payment;
    if (payment) {
      const remaining = Math.max(0, payment.refundableAmount);
      this._amountInput = remaining > 0 ? String(remaining) : "";
    }
  }

  private _parseLostAmount(): number | null {
    if (this._outcome !== "lost") return null;
    const trimmed = this._amountInput.trim();
    if (!trimmed) return null;
    const parsed = Number(trimmed);
    return Number.isFinite(parsed) ? parsed : Number.NaN;
  }

  private _handleSubmit(e: Event): void {
    e.preventDefault();
    void this._handleConfirm();
  }

  private async _handleConfirm(): Promise<void> {
    const payment = this.data?.payment;
    if (!payment || this._isSaving) return;

    const outcome: "won" | "lost" = this.data?.isReversingLostChargeback ? "won" : this._outcome;
    const parsedAmount = this._parseLostAmount();
    if (outcome === "lost" && parsedAmount !== null) {
      if (Number.isNaN(parsedAmount) || parsedAmount <= 0) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloOrders_disputeAmountInvalid",
          "Enter a valid chargeback amount greater than zero, or leave blank for the full remaining amount.",
        );
        return;
      }
      if (payment.refundableAmount > 0 && parsedAmount > payment.refundableAmount) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloOrders_disputeAmountExceedsMax",
          "Chargeback amount cannot exceed %0%.",
          formatCurrency(payment.refundableAmount, payment.currencyCode, payment.currencySymbol),
        );
        return;
      }
    }

    this._isSaving = true;
    this._errorMessage = null;

    const request = MerchelloApi.resolvePaymentDispute(payment.id, {
      outcome,
      amount: outcome === "lost" ? parsedAmount : null,
      reason: this._reason.trim() || null,
    }).then(({ data, error }): ResolveDisputeResponse => ({ data, error, outcome }));
    this.data?.onRequest?.(request);
    const { data, error } = await request;

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ?? localizeTerm(this, "merchelloStatus_error", "Error");
      return;
    }

    this.value = { payment: data, outcome };
    this.modalContext?.submit();
  }

  override render(): unknown {
    if (!this.data) return nothing;
    const { payment, isReversingLostChargeback } = this.data;
    const effectiveOutcome: "won" | "lost" = isReversingLostChargeback ? "won" : this._outcome;

    const headline = isReversingLostChargeback
      ? localizeTerm(this, "merchelloOrders_markDisputeWonTitle", "Mark Dispute Won")
      : localizeTerm(this, "merchelloOrders_resolveDisputeTitle", "Resolve Payment Dispute");

    const confirmLabel =
      effectiveOutcome === "lost"
        ? localizeTerm(this, "merchelloOrders_markDisputeLostAction", "Mark Dispute Lost")
        : localizeTerm(this, "merchelloOrders_markDisputeWonAction", "Mark Dispute Won");

    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    return html`
      <umb-body-layout headline=${headline}>
        <uui-box>
          <div id="main">
            ${this._errorMessage
              ? html`
                  <div class="error-message" role="alert">
                    <uui-icon name="icon-alert" aria-hidden="true"></uui-icon>
                    <span>${this._errorMessage}</span>
                  </div>
                `
              : nothing}

            <div class="summary-card">
              <div class="summary-row">
                <span>${localizeTerm(this, "merchelloOrders_payment", "Payment")}</span>
                <strong>
                  ${payment.paymentMethod ?? payment.paymentProviderAlias ?? ""}
                  (${formatCurrency(Math.abs(payment.amount), payment.currencyCode, payment.currencySymbol)})
                </strong>
              </div>
              ${payment.disputeStatus
                ? html`
                    <div class="summary-row">
                      <span>${localizeTerm(this, "merchelloCommon_status", "Status")}</span>
                      <strong>${formatDisputeStatus(this, payment.disputeStatus)}</strong>
                    </div>
                  `
                : nothing}
              ${payment.disputeReason
                ? html`
                    <div class="summary-row">
                      <span>${localizeTerm(this, "merchelloWarehouses_reason", "Reason")}</span>
                      <span>${formatDisputeReason(this, payment.disputeReason)}</span>
                    </div>
                  `
                : nothing}
            </div>

            <form @submit=${this._handleSubmit}>
              ${!isReversingLostChargeback
                ? html`
                    <fieldset class="outcome-fieldset">
                      <legend>${localizeTerm(this, "merchelloOrders_disputeOutcomeLabel", "Dispute Outcome")}</legend>
                      <label class="outcome-option ${this._outcome === "won" ? "selected" : ""}">
                        <input
                          ${umbFocus()}
                          type="radio"
                          name="disputeOutcome"
                          value="won"
                          .checked=${this._outcome === "won"}
                          @change=${() => {
                            this._outcome = "won";
                            this._errorMessage = null;
                          }}
                        />
                        <div>
                          <strong>${localizeTerm(this, "merchelloOrders_disputeOutcomeWon", "Won (merchant kept the funds)")}</strong>
                          <small>
                            ${localizeTerm(
                              this,
                              "merchelloOrders_disputeOutcomeWonHelp",
                              "Clears the open dispute and restores any gift cards suspended for this dispute. Any order hold stays until you release it.",
                            )}
                          </small>
                        </div>
                      </label>
                      <label class="outcome-option ${this._outcome === "lost" ? "selected" : ""}">
                        <input
                          type="radio"
                          name="disputeOutcome"
                          value="lost"
                          .checked=${this._outcome === "lost"}
                          @change=${() => {
                            this._outcome = "lost";
                            this._errorMessage = null;
                          }}
                        />
                        <div>
                          <strong>${localizeTerm(this, "merchelloOrders_disputeOutcomeLost", "Lost (chargeback debited)")}</strong>
                          <small>
                            ${localizeTerm(
                              this,
                              "merchelloOrders_disputeOutcomeLostHelp",
                              "Records a chargeback debit against the invoice, cancels or suspends bought gift cards, and adds a warning note if return store credit is active.",
                            )}
                          </small>
                        </div>
                      </label>
                    </fieldset>
                  `
                : html`
                    <div class="info-box">
                      <uui-icon name="icon-info" aria-hidden="true"></uui-icon>
                      <span>
                        ${localizeTerm(
                          this,
                          "merchelloOrders_reverseLostChargebackInfo",
                          "Use this when the gateway reversed a lost chargeback (for example after a won appeal at WorldPay). The chargeback debit will no longer count against the invoice balance.",
                        )}
                      </span>
                    </div>
                  `}

              ${effectiveOutcome === "lost" && payment.refundableAmount > 0
                ? html`
                    <div class="field">
                      <uui-label for="dispute-amount">
                        ${localizeTerm(this, "merchelloOrders_disputeChargebackAmountLabel", "Chargeback Amount")}
                      </uui-label>
                      <uui-input
                        id="dispute-amount"
                        type="number"
                        step="0.01"
                        min="0.01"
                        max=${String(payment.refundableAmount)}
                        label=${localizeTerm(this, "merchelloOrders_disputeChargebackAmountLabel", "Chargeback Amount")}
                        .value=${this._amountInput}
                        @input=${(e: Event) => {
                          this._amountInput = (e.target as HTMLInputElement).value;
                          this._errorMessage = null;
                        }}
                      ></uui-input>
                      <small>
                        ${localizeTerm(
                          this,
                          "merchelloOrders_disputeChargebackAmountHelp",
                          "Maximum reversible amount: %0%.",
                          formatCurrency(payment.refundableAmount, payment.currencyCode, payment.currencySymbol),
                        )}
                      </small>
                    </div>
                  `
                : nothing}

              <div class="field">
                <uui-label for="dispute-reason">
                  ${localizeTerm(this, "merchelloOrders_disputeStaffNoteLabel", "Staff Note (Optional)")}
                </uui-label>
                <uui-textarea
                  ${isReversingLostChargeback ? umbFocus() : nothing}
                  id="dispute-reason"
                  label=${localizeTerm(this, "merchelloOrders_disputeStaffNoteLabel", "Staff Note (Optional)")}
                  maxlength="500"
                  .value=${this._reason}
                  @input=${(e: Event) => {
                    this._reason = (e.target as HTMLTextAreaElement).value;
                  }}
                ></uui-textarea>
                <small>
                  ${localizeTerm(
                    this,
                    "merchelloOrders_disputeStaffNoteHelp",
                    "Only visible to staff on the order timeline and audit trail.",
                  )}
                </small>
              </div>
            </form>
          </div>
        </uui-box>

        <div slot="actions">
          <uui-button
            label=${cancelLabel}
            look="secondary"
            ?disabled=${this._isSaving}
            @click=${() => this._rejectModal()}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            label=${confirmLabel}
            look="primary"
            color=${effectiveOutcome === "lost" ? "danger" : "positive"}
            .state=${this._isSaving ? "waiting" : undefined}
            ?disabled=${this._isSaving}
            @click=${this._handleConfirm}
          >
            ${confirmLabel}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .summary-card {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-4);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .summary-row {
        display: flex;
        justify-content: space-between;
        gap: var(--uui-size-space-3);
        font-size: var(--uui-type-small-size);
      }

      .outcome-fieldset {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
        border: 0;
        padding: 0;
        margin: 0;
      }

      .outcome-fieldset legend {
        font-weight: 700;
        margin-bottom: var(--uui-size-space-2);
      }

      .outcome-option {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        cursor: pointer;
      }

      .outcome-option.selected {
        border-color: var(--uui-color-selected);
        background: color-mix(in srgb, var(--uui-color-selected) 8%, var(--uui-color-surface));
      }

      .outcome-option input {
        margin-top: 3px;
      }

      .outcome-option strong {
        display: block;
      }

      .outcome-option small {
        display: block;
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .field {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-1);
        margin-top: var(--uui-size-space-4);
      }

      .field small {
        color: var(--uui-color-text-alt);
      }

      .info-box,
      .error-message {
        display: flex;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
      }

      .info-box {
        background: color-mix(in srgb, var(--uui-color-default) 10%, var(--uui-color-surface));
        border: 1px solid var(--uui-color-border);
      }

      .error-message {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .info-box uui-icon,
      .error-message uui-icon {
        flex-shrink: 0;
        margin-top: 2px;
      }
    `,
  ];
}

export default MerchelloResolveDisputeModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-resolve-dispute-modal": MerchelloResolveDisputeModalElement;
  }
}
