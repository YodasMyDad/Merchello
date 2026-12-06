import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import { formatCurrency, formatShortDate, getCurrencyStep } from "@shared/utils/formatting.js";
import type { RefundModalData, RefundModalValue } from "@orders/modals/refund-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";

@customElement("merchello-refund-modal")
export class MerchelloRefundModalElement extends UmbModalBaseElement<
  RefundModalData,
  RefundModalValue
> {
  @state() private _amount: number = 0;
  @state() private _reason: string = "";
  @state() private _isManualRefund: boolean = false;
  @state() private _isSaving: boolean = false;
  @state() private _errorMessage: string | null = null;
  @state() private _quickAmountPercentages: number[] = [50];

  #previewRequestId = 0;

  override connectedCallback(): void {
    super.connectedCallback();
    // Default to suggested amount (overpayment) if provided, otherwise full refundable amount
    this._amount = this.data?.suggestedRefundAmount ?? this.data?.payment.refundableAmount ?? 0;

    // Force manual refund if:
    // 1. No provider alias (manual payment)
    // 2. Provider is "manual"
    // 3. Provider refund is not available (provider not installed, doesn't support refunds, etc.)
    const payment = this.data?.payment;
    this._isManualRefund = !payment?.paymentProviderAlias ||
                           payment.paymentProviderAlias === "manual" ||
                           !payment.canRefundViaProvider;

    // Load quick amount percentages from settings
    this._loadSettings();
  }

  /** Whether the payment has a non-manual provider alias */
  private get _hasProviderAlias(): boolean {
    const p = this.data?.payment;
    return !!p?.paymentProviderAlias && p.paymentProviderAlias !== "manual";
  }

  /** Whether provider-based refund is available */
  private get _canRefundViaProvider(): boolean {
    return this.data?.payment?.canRefundViaProvider ?? false;
  }

  private async _loadSettings(): Promise<void> {
    const settings = await getStoreSettings();
    if (!this.isConnected) return;
    this._quickAmountPercentages = settings.refundQuickAmountPercentages;
  }

  /**
   * Preview refund calculation using backend API for proper currency rounding.
   */
  private async _previewRefund(paymentId: string, percentage?: number): Promise<void> {
    const requestId = ++this.#previewRequestId;
    const { data, error } = await MerchelloApi.previewRefund(paymentId, { percentage });

    if (!this.isConnected || requestId !== this.#previewRequestId) return;

    if (error || !data) {
      this._errorMessage = "Unable to preview refund amount. Please enter an amount manually.";
      return;
    }

    this._errorMessage = null;
    this._amount = data.requestedAmount;
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;
    const payment = this.data?.payment;
    if (!payment) return;

    // UX validation only - business rules (amount <= refundable) are validated by backend
    if (!this._reason.trim()) {
      this._errorMessage = "Refund reason is required";
      return;
    }

    if (this._amount <= 0) {
      this._errorMessage = "Please enter a refund amount";
      return;
    }

    // Note: Backend validates that amount doesn't exceed refundable amount
    // and will return appropriate error message if exceeded

    this._isSaving = true;
    this._errorMessage = null;

    const { error } = await MerchelloApi.processRefund(payment.id, {
      amount: this._amount,
      reason: this._reason,
      isManualRefund: this._isManualRefund,
    });

    if (!this.isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isSaving = false;
      return;
    }

    this._isSaving = false;
    this.value = { refunded: true };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const payment = this.data?.payment;
    if (!payment) return nothing;
    const currencyStep = getCurrencyStep(payment.currencyCode);
    const storeCurrencyCode = this.data?.storeCurrencyCode;
    const storeCurrencySymbol = this.data?.storeCurrencySymbol;
    const isMultiCurrency = Boolean(
      storeCurrencyCode &&
      payment.currencyCode &&
      payment.currencyCode.toUpperCase() !== storeCurrencyCode.toUpperCase()
    );

    return html`
      <umb-body-layout headline="Process Refund">
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-message">
                  <uui-icon name="icon-alert"></uui-icon>
                  ${this._errorMessage}
                </div>
              `
            : nothing}

          ${this.data?.suggestedRefundAmount != null && this.data.suggestedRefundAmount > 0
            ? html`
                <div class="suggested-amount-info">
                  <uui-icon name="icon-info"></uui-icon>
                  <span>Suggested refund of ${formatCurrency(
                    this.data.suggestedRefundAmount,
                    payment.currencyCode,
                    payment.currencySymbol
                  )} based on the overpayment amount on this invoice.</span>
                </div>
              `
            : nothing}

          <!-- Original Payment Info -->
          <div class="payment-info">
            <h3>Original Payment</h3>
            <div class="info-row">
              <span>Amount:</span>
              <strong>${formatCurrency(payment.amount, payment.currencyCode, payment.currencySymbol)} (${payment.currencyCode})</strong>
            </div>
            ${isMultiCurrency && payment.amountInStoreCurrency != null && storeCurrencyCode
              ? html`
                  <div class="info-row">
                    <span>Store Equivalent:</span>
                    <span>≈ ${formatCurrency(payment.amountInStoreCurrency, storeCurrencyCode, storeCurrencySymbol)}</span>
                  </div>
                `
              : nothing}
            ${payment.settlementAmount != null && payment.settlementCurrencyCode
              ? html`
                  <div class="info-row">
                    <span>Gateway Settlement:</span>
                    <span>
                      ${formatCurrency(Math.abs(payment.settlementAmount), payment.settlementCurrencyCode)}
                      ${payment.settlementExchangeRate != null ? ` (@ ${payment.settlementExchangeRate})` : ""}
                    </span>
                  </div>
                `
              : nothing}
            <div class="info-row">
              <span>Date:</span>
              <span>${formatShortDate(payment.dateCreated)}</span>
            </div>
            <div class="info-row">
              <span>Method:</span>
              <span>${payment.paymentMethod ?? "N/A"}</span>
            </div>
            ${payment.paymentProviderAlias
              ? html`
                  <div class="info-row">
                    <span>Provider:</span>
                    <span>${payment.paymentProviderAlias}</span>
                  </div>
                `
              : nothing}
            ${payment.transactionId
              ? html`
                  <div class="info-row">
                    <span>Transaction ID:</span>
                    <span class="mono">${payment.transactionId}</span>
                  </div>
                `
              : nothing}
            <div class="info-row highlight">
              <span>Refundable Amount:</span>
              <strong>${formatCurrency(payment.refundableAmount, payment.currencyCode, payment.currencySymbol)}</strong>
            </div>
            ${payment.canRefundViaProvider && !payment.supportsPartialRefunds
              ? html`
                  <div class="info-row">
                    <span class="full-refund-only">This provider only supports full refunds</span>
                  </div>
                `
              : nothing}
          </div>

          <!-- Refund Form -->
          <div class="form-field">
            <label for="amount">Refund Amount (${payment.currencyCode}) *</label>
            <uui-input
              id="amount"
              label="Refund amount (${payment.currencyCode})"
              type="number"
              min=${currencyStep}
              max="${payment.refundableAmount}"
              step=${currencyStep}
              .value=${String(this._amount)}
              required
              @input=${(e: Event) => {
                this._amount = parseFloat((e.target as HTMLInputElement).value) || 0;
              }}
            >
              ${payment.currencySymbol
                ? html`<span slot="prepend" style="padding: 0 8px; color: var(--uui-color-text-alt);">${payment.currencySymbol}</span>`
                : nothing}
            </uui-input>
            <!-- Quick amount buttons use backend preview API for proper currency rounding.
                 Backend validates actual refund amount in processRefund API call. -->
            <div class="amount-buttons">
              <uui-button
                look="secondary"
                label="Full Refund"
                compact
                @click=${() => this._previewRefund(payment.id)}
              >
                Full Refund
              </uui-button>
              ${payment.supportsPartialRefunds || this._isManualRefund
                ? this._quickAmountPercentages.map(
                    (pct) => html`
                      <uui-button
                        look="secondary"
                        label="${pct}%"
                        compact
                        @click=${() => this._previewRefund(payment.id, pct)}
                      >
                        ${pct}%
                      </uui-button>
                    `
                  )
                : nothing}
            </div>
          </div>

          <div class="form-field">
            <label for="reason">Reason for Refund *</label>
            <uui-textarea
              id="reason"
              label="Reason for refund"
              .value=${this._reason}
              placeholder="Enter the reason for this refund..."
              required
              @input=${(e: Event) => {
                this._reason = (e.target as HTMLTextAreaElement).value;
              }}
            ></uui-textarea>
          </div>

          ${this._hasProviderAlias
            ? html`
                <!-- Show warning if provider refund is not available -->
                ${!this._canRefundViaProvider
                  ? html`
                      <div class="provider-warning">
                        <uui-icon name="icon-alert"></uui-icon>
                        <div class="warning-content">
                          <strong>Provider refund not available</strong>
                          <p>${payment.cannotRefundViaProviderReason}</p>
                        </div>
                      </div>
                    `
                  : nothing}
                <div class="form-field checkbox-field">
                  <uui-checkbox
                    id="isManualRefund"
                    label="Manual refund"
                    ?checked=${this._isManualRefund}
                    ?disabled=${!this._canRefundViaProvider}
                    @change=${(e: Event) => {
                      if (this._canRefundViaProvider) {
                        this._isManualRefund = (e.target as HTMLInputElement).checked;
                      }
                    }}
                  >
                    Manual refund (already processed externally)
                  </uui-checkbox>
                  <p class="field-description">
                    ${this._canRefundViaProvider
                      ? html`Check this if you have already processed the refund through ${payment.paymentProviderAlias}
                             and just need to record it here.`
                      : html`This refund will be recorded as manual. You must process the actual refund
                             directly with ${payment.paymentProviderAlias}.`}
                  </p>
                </div>
              `
            : nothing}
        </div>

        <div slot="actions">
          <uui-button
            label="Cancel"
            look="secondary"
            @click=${this._handleCancel}
            ?disabled=${this._isSaving}
          >
            Cancel
          </uui-button>
          <uui-button
            label="Process Refund"
            look="primary"
            color="danger"
            @click=${this._handleSave}
            ?disabled=${this._isSaving || this._amount <= 0 || !this._reason.trim()}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            Process Refund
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

    .suggested-amount-info {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-warning-standalone);
      color: var(--uui-color-warning-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      font-size: 0.875rem;
    }

    .payment-info {
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-5);
    }

    .payment-info h3 {
      margin: 0 0 var(--uui-size-space-3) 0;
      font-size: 0.875rem;
      font-weight: 600;
      text-transform: uppercase;
      color: var(--uui-color-text-alt);
    }

    .info-row {
      display: flex;
      justify-content: space-between;
      padding: var(--uui-size-space-1) 0;
      font-size: 0.875rem;
    }

    .info-row.highlight {
      margin-top: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-border);
    }

    .mono {
      font-family: monospace;
      font-size: 0.75rem;
    }

    .full-refund-only {
      color: var(--uui-color-warning);
      font-size: 0.75rem;
      font-style: italic;
    }

    .form-field {
      margin-bottom: var(--uui-size-space-4);
    }

    .form-field label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-1);
    }

    .amount-buttons {
      display: flex;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-2);
    }

    .checkbox-field .field-description {
      margin: var(--uui-size-space-1) 0 0 var(--uui-size-space-5);
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .checkbox-field uui-checkbox[disabled] {
      opacity: 0.7;
    }

    .provider-warning {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-warning-standalone);
      color: var(--uui-color-warning-contrast);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .provider-warning .warning-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .provider-warning .warning-content strong {
      font-weight: 600;
    }

    .provider-warning .warning-content p {
      margin: 0;
      font-size: 0.875rem;
    }

    uui-input,
    uui-textarea {
      width: 100%;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloRefundModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-refund-modal": MerchelloRefundModalElement;
  }
}

