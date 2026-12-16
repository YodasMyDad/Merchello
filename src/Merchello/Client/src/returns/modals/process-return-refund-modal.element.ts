import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { ReturnType } from "@returns/types/return.types.js";
import type {
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue,
} from "@returns/modals/process-return-refund-modal.token.js";

@customElement("merchello-process-return-refund-modal")
export class MerchelloProcessReturnRefundModalElement extends UmbModalBaseElement<
  ProcessReturnRefundModalData,
  ProcessReturnRefundModalValue
> {
  @state() private _returnType: ReturnType = ReturnType.Refund;
  @state() private _paymentId = "";
  @state() private _restockingFeeInput = "0";
  @state() private _overrideAmountInput = "";
  @state() private _isManualRefund = false;
  @state() private _reason = "";
  @state() private _staffNotes = "";
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    const ret = this.data?.returnData;
    if (!ret) return;

    this._returnType = ret.returnType;
    this._restockingFeeInput = String(ret.restockingFee ?? 0);
    this._staffNotes = ret.staffNotes ?? "";
    const firstPayment = ret.refundablePayments[0];
    if (firstPayment) {
      this._paymentId = firstPayment.paymentId;
      this._isManualRefund = !firstPayment.supportsAutomaticRefund;
    } else {
      this._isManualRefund = true;
    }
  }

  private _getItemsTotal(): number {
    const ret = this.data?.returnData;
    if (!ret) return 0;
    return ret.lineItems.reduce((sum, li) => sum + li.refundAmount, 0);
  }

  private _getRestockingFee(): number {
    const parsed = Number(this._restockingFeeInput);
    return Number.isFinite(parsed) && parsed >= 0 ? parsed : 0;
  }

  private _getCalculatedNetAmount(): number {
    if (this._overrideAmountInput.trim() !== "") {
      const overrideVal = Number(this._overrideAmountInput);
      if (Number.isFinite(overrideVal) && overrideVal >= 0) {
        return overrideVal;
      }
    }
    return Math.max(0, this._getItemsTotal() - this._getRestockingFee());
  }

  private async _handleSubmit(): Promise<void> {
    const ret = this.data?.returnData;
    if (this._isSaving || !ret) return;

    const restockingFee = this._getRestockingFee();
    const overrideRaw = this._overrideAmountInput.trim();
    const overrideRefundAmount =
      overrideRaw !== "" && Number.isFinite(Number(overrideRaw)) ? Number(overrideRaw) : null;

    if (overrideRefundAmount !== null && overrideRefundAmount < 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloReturns_negativeRefundError",
        "Refund amount cannot be negative.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.processReturnRefund(ret.id, {
      returnTypeOverride: this._returnType,
      paymentId: this._paymentId || null,
      restockingFee,
      overrideRefundAmount,
      isManualRefund: this._isManualRefund,
      reason: this._reason.trim() || null,
      staffNotes: this._staffNotes.trim() || null,
    });

    if (!this.isConnected) return;
    this._isSaving = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloReturns_failedToProcessRefund", "Failed to process return settlement.");
      return;
    }

    this.value = { processed: true, returnData: data };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const ret = this.data?.returnData;
    if (!ret) return nothing;

    const headline = localizeTerm(
      this,
      "merchelloReturns_processSettlementHeadline",
      "Settle Return %0%",
      ret.rmaNumber,
    );

    const resolutionOptions = [
      {
        name: localizeTerm(this, "merchelloReturns_typeRefund", "Refund to original payment"),
        value: String(ReturnType.Refund),
        selected: this._returnType === ReturnType.Refund,
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeStoreCredit", "Store Credit (Gift Card)"),
        value: String(ReturnType.StoreCredit),
        selected: this._returnType === ReturnType.StoreCredit,
      },
      {
        name: localizeTerm(this, "merchelloReturns_typeExchange", "Exchange"),
        value: String(ReturnType.Exchange),
        selected: this._returnType === ReturnType.Exchange,
      },
    ];

    const paymentOptions = ret.refundablePayments.map((p) => ({
      name: `${p.paymentMethod || p.providerAlias || localizeTerm(this, "merchelloReturns_paymentLabel", "Payment")} — ${p.formattedRefundableAmount}${p.transactionId ? ` (${p.transactionId})` : ""}`,
      value: p.paymentId,
      selected: p.paymentId === this._paymentId,
    }));

    const selectedPayment = ret.refundablePayments.find((p) => p.paymentId === this._paymentId);
    const itemsTotal = this._getItemsTotal();
    const restockingFee = this._getRestockingFee();
    const netAmount = this._getCalculatedNetAmount();

    return html`
      <umb-body-layout headline=${headline}>
        <div class="modal-body">
          ${this._errorMessage
            ? html`<div class="error-banner" role="alert"><uui-icon name="icon-alert"></uui-icon><span>${this._errorMessage}</span></div>`
            : nothing}

          <div class="summary-card">
            <div class="summary-row">
              <span>${localizeTerm(this, "merchelloReturns_itemsSubtotalLabel", "Returned items subtotal")}</span>
              <span>${formatCurrency(itemsTotal, ret.currencyCode, ret.currencySymbol)}</span>
            </div>
            <div class="summary-row">
              <span>${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}</span>
              <span>-${formatCurrency(restockingFee, ret.currencyCode, ret.currencySymbol)}</span>
            </div>
            <div class="summary-row total">
              <strong>${localizeTerm(this, "merchelloReturns_netSettlementAmount", "Net settlement amount")}</strong>
              <strong>${formatCurrency(netAmount, ret.currencyCode, ret.currencySymbol)}</strong>
            </div>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label">
              ${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
            </uui-label>
            <uui-select
              label=${localizeTerm(this, "merchelloReturns_resolutionTypeLabel", "Resolution Type")}
              .options=${resolutionOptions}
              @change=${(e: Event) =>
                (this._returnType = Number((e.target as HTMLSelectElement).value) as ReturnType)}
            ></uui-select>
          </uui-form-layout-item>

          ${this._returnType === ReturnType.StoreCredit
            ? html`
                <div class="info-banner">
                  <uui-icon name="icon-gift"></uui-icon>
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloReturns_storeCreditSettlementHint",
                      "Issues a reloadable store credit gift card for the net settlement amount and links it to this RMA.",
                    )}
                  </span>
                </div>
              `
            : nothing}

          ${this._returnType === ReturnType.Exchange
            ? html`
                <div class="info-banner">
                  <uui-icon name="icon-sync"></uui-icon>
                  <span>
                    ${localizeTerm(
                      this,
                      "merchelloReturns_exchangeSettlementHint",
                      "Completes this return as an exchange. Set Override Amount to 0 for an even swap, or enter a difference amount to refund.",
                    )}
                  </span>
                </div>
              `
            : nothing}

          ${(this._returnType === ReturnType.Refund || (this._returnType === ReturnType.Exchange && netAmount > 0)) &&
          paymentOptions.length > 0
            ? html`
                <uui-form-layout-item>
                  <uui-label slot="label">
                    ${localizeTerm(this, "merchelloReturns_refundTargetPaymentLabel", "Payment to Refund")}
                  </uui-label>
                  <uui-select
                    label=${localizeTerm(this, "merchelloReturns_refundTargetPaymentLabel", "Payment to Refund")}
                    .options=${paymentOptions}
                    @change=${(e: Event) => {
                      this._paymentId = (e.target as HTMLSelectElement).value;
                      const match = ret.refundablePayments.find((p) => p.paymentId === this._paymentId);
                      if (match && !match.supportsAutomaticRefund) {
                        this._isManualRefund = true;
                      }
                    }}
                  ></uui-select>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">
                    ${localizeTerm(this, "merchelloReturns_manualRefundLabel", "Manual Refund")}
                  </uui-label>
                  <uui-checkbox
                    label=${localizeTerm(
                      this,
                      "merchelloReturns_manualRefundCheckbox",
                      "Record as manual / offline refund without calling payment provider",
                    )}
                    ?checked=${this._isManualRefund}
                    ?disabled=${selectedPayment ? !selectedPayment.supportsAutomaticRefund : true}
                    @change=${(e: Event) => (this._isManualRefund = (e.target as HTMLInputElement).checked)}
                  >
                    ${localizeTerm(
                      this,
                      "merchelloReturns_manualRefundCheckbox",
                      "Record as manual / offline refund without calling payment provider",
                    )}
                  </uui-checkbox>
                </uui-form-layout-item>
              `
            : nothing}

          <div class="form-grid">
            <uui-form-layout-item>
              <uui-label slot="label">
                ${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}
              </uui-label>
              <uui-input
                type="number"
                step="0.01"
                min="0"
                label=${localizeTerm(this, "merchelloReturns_restockingFeeLabel", "Restocking fee")}
                .value=${this._restockingFeeInput}
                @input=${(e: Event) => (this._restockingFeeInput = (e.target as HTMLInputElement).value)}
              ></uui-input>
            </uui-form-layout-item>

            <uui-form-layout-item>
              <uui-label slot="label">
                ${localizeTerm(this, "merchelloReturns_overrideAmountLabel", "Override Amount (Optional)")}
              </uui-label>
              <uui-input
                type="number"
                step="0.01"
                min="0"
                label=${localizeTerm(this, "merchelloReturns_overrideAmountLabel", "Override Amount (Optional)")}
                placeholder=${localizeTerm(this, "merchelloReturns_autoCalculatedPlaceholder", "Auto-calculated")}
                .value=${this._overrideAmountInput}
                @input=${(e: Event) => (this._overrideAmountInput = (e.target as HTMLInputElement).value)}
              ></uui-input>
            </uui-form-layout-item>
          </div>

          <uui-form-layout-item>
            <uui-label slot="label">
              ${localizeTerm(this, "merchelloReturns_refundReasonLabel", "Settlement / Refund Reason")}
            </uui-label>
            <uui-input
              label=${localizeTerm(this, "merchelloReturns_refundReasonLabel", "Settlement / Refund Reason")}
              placeholder=${localizeTerm(this, "merchelloReturns_refundReasonPlaceholder", "e.g., Return RMA refund")}
              .value=${this._reason}
              @input=${(e: Event) => (this._reason = (e.target as HTMLInputElement).value)}
            ></uui-input>
          </uui-form-layout-item>

          <uui-form-layout-item>
            <uui-label slot="label">
              ${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
            </uui-label>
            <uui-textarea
              label=${localizeTerm(this, "merchelloReturns_staffNotesLabel", "Staff Notes (Internal)")}
              .value=${this._staffNotes}
              @input=${(e: Event) => (this._staffNotes = (e.target as HTMLTextAreaElement).value)}
            ></uui-textarea>
          </uui-form-layout-item>
        </div>

        <uui-button
          slot="actions"
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          @click=${this._handleCancel}
        >
          ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
        </uui-button>
        <uui-button
          slot="actions"
          look="primary"
          color="positive"
          label=${localizeTerm(this, "merchelloReturns_confirmSettlementButton", "Complete Settlement")}
          ?disabled=${this._isSaving}
          @click=${() => void this._handleSubmit()}
        >
          ${this._isSaving
            ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
            : localizeTerm(this, "merchelloReturns_confirmSettlementButton", "Complete Settlement")}
        </uui-button>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
      .modal-body {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .error-banner,
      .info-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        font-size: 0.875rem;
      }

      .error-banner {
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
      }

      .info-banner {
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        color: var(--uui-color-text);
      }

      .summary-card {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
      }

      .summary-row {
        display: flex;
        justify-content: space-between;
        font-size: 0.875rem;
      }

      .summary-row.total {
        padding-top: var(--uui-size-space-2);
        border-top: 1px solid var(--uui-color-border);
        font-size: 1rem;
      }

      .form-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
        gap: var(--uui-size-space-3);
      }
    `,
  ];
}

export default MerchelloProcessReturnRefundModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-process-return-refund-modal": MerchelloProcessReturnRefundModalElement;
  }
}
