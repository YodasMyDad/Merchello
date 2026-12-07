import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, getCurrencyStep } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import type {
  ManualPaymentModalData,
  ManualPaymentModalValue,
} from "@orders/modals/manual-payment-modal.token.js";

interface UuiSelectOption {
  name: string;
  value: string;
  selected?: boolean;
}

const MANUAL_PAYMENT_FORM_ID = "MerchelloManualPaymentForm";

@customElement("merchello-manual-payment-modal")
export class MerchelloManualPaymentModalElement extends UmbModalBaseElement<
  ManualPaymentModalData,
  ManualPaymentModalValue
> {
  @state() private _amount: number = 0;
  @state() private _amountInput: string = "";
  @state() private _paymentMethod: string = "";
  @state() private _reference: string = "";
  @state() private _dateReceived: string = "";
  @state() private _description: string = "";
  @state() private _confirmOverpayment: boolean = false;
  @state() private _isSaving: boolean = false;
  @state() private _isLoadingOptions: boolean = true;
  @state() private _errorMessage: string | null = null;
  @state() private _paymentMethodOptions: UuiSelectOption[] = [];

  #idempotencyKey = typeof crypto !== "undefined" && typeof crypto.randomUUID === "function"
    ? `manual-pay-${crypto.randomUUID()}`
    : `manual-pay-${Date.now()}-${Math.random().toString(36).slice(2)}`;

  override connectedCallback(): void {
    super.connectedCallback();
    // Default amount to balance due
    const defaultAmount = this.data?.balanceDue ?? 0;
    this._amount = defaultAmount;
    this._amountInput = defaultAmount > 0 ? String(defaultAmount) : "";
    this._dateReceived = this._getTodayLocalDate();
    // Load payment method options from API
    this._loadPaymentMethodOptions();
  }

  private _getTodayLocalDate(): string {
    const now = new Date();
    const year = now.getFullYear();
    const month = String(now.getMonth() + 1).padStart(2, "0");
    const day = String(now.getDate()).padStart(2, "0");
    return `${year}-${month}-${day}`;
  }

  private async _loadPaymentMethodOptions(): Promise<void> {
    this._isLoadingOptions = true;

    const { data, error } = await MerchelloApi.getManualPaymentFormFields();

    if (!this.isConnected) return;

    if (error || !data) {
      // Fallback to default options if API fails
      this._paymentMethodOptions = [
        { name: "Cash", value: "cash", selected: true },
        { name: "Check", value: "check" },
        { name: "Bank Transfer", value: "bank_transfer" },
        { name: "Other", value: "other" },
      ];
      this._paymentMethod = "cash";
      this._isLoadingOptions = false;
      return;
    }

    // Find the payment method field
    const paymentMethodField = data.find(f => f.key === "paymentMethod");
    if (paymentMethodField?.options?.length) {
      this._paymentMethodOptions = paymentMethodField.options.map((opt, index) => ({
        name: opt.label,
        value: opt.value,
        selected: index === 0, // Select first option by default
      }));
      this._paymentMethod = paymentMethodField.options[0].value;
    } else {
      // Fallback if no options
      this._paymentMethodOptions = [
        { name: "Cash", value: "cash", selected: true },
        { name: "Check", value: "check" },
        { name: "Bank Transfer", value: "bank_transfer" },
        { name: "Other", value: "other" },
      ];
      this._paymentMethod = "cash";
    }

    this._isLoadingOptions = false;
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();
    await this._handleSave();
  }

  private async _handleSave(): Promise<void> {
    if (this._isSaving || this._isLoadingOptions) return;
    const invoiceId = this.data?.invoiceId;
    if (!invoiceId) return;

    const balanceDue = this.data?.balanceDue ?? 0;

    // Validate
    if (!Number.isFinite(this._amount) || this._amount <= 0) {
      this._errorMessage = "Amount must be greater than zero.";
      return;
    }

    if (this._amount > balanceDue && !this._confirmOverpayment) {
      this._errorMessage = "Please confirm that you intend to record an overpayment.";
      return;
    }

    if (!this._paymentMethod) {
      this._errorMessage = "Payment method is required.";
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { error } = await MerchelloApi.recordManualPayment(invoiceId, {
      amount: this._amount,
      paymentMethod: this._paymentMethod,
      reference: this._reference.trim() || null,
      dateReceived: this._dateReceived || null,
      description: this._description.trim() || undefined,
      idempotencyKey: this.#idempotencyKey,
    });

    if (!this.isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isSaving = false;
      return;
    }

    this._isSaving = false;
    this.value = { recorded: true };
    this.modalContext?.submit();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _handleAmountInput(e: Event): void {
    const raw = (e.target as HTMLInputElement).value;
    this._amountInput = raw;
    const parsed = raw.trim() === "" ? 0 : Number(raw);
    this._amount = Number.isFinite(parsed) ? parsed : 0;
    const balanceDue = this.data?.balanceDue ?? 0;
    if (this._amount <= balanceDue) {
      this._confirmOverpayment = false;
    }
    this._errorMessage = null;
  }

  override render() {
    const balanceDue = this.data?.balanceDue ?? 0;
    const currencyCode = this.data?.currencyCode;
    const currencySymbol = this.data?.currencySymbol;
    const storeCurrencyCode = this.data?.storeCurrencyCode;
    const storeCurrencySymbol = this.data?.storeCurrencySymbol;
    const balanceDueInStoreCurrency = this.data?.balanceDueInStoreCurrency;
    const isMultiCurrency = Boolean(
      storeCurrencyCode &&
      currencyCode &&
      currencyCode.toUpperCase() !== storeCurrencyCode.toUpperCase()
    );
    const currencyStep = getCurrencyStep(currencyCode);
    const isOverpayment = Number.isFinite(this._amount) && this._amount > balanceDue;
    const overpaymentDelta = isOverpayment ? this._amount - balanceDue : 0;
    const today = this._getTodayLocalDate();

    return html`
      <umb-body-layout headline="Record Manual Payment">
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-message" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._errorMessage}</span>
                </div>
              `
            : nothing}

          <div class="balance-info">
            <span>Balance Due${currencyCode ? ` (${currencyCode})` : ""}:</span>
            <div class="balance-values">
              <strong>${formatCurrency(balanceDue, currencyCode, currencySymbol)}</strong>
              ${isMultiCurrency && balanceDueInStoreCurrency != null && storeCurrencyCode
                ? html`<small class="balance-store-equiv">≈ ${formatCurrency(balanceDueInStoreCurrency, storeCurrencyCode, storeCurrencySymbol)}</small>`
                : nothing}
            </div>
          </div>

          <uui-box>
            <uui-form>
              <form id=${MANUAL_PAYMENT_FORM_ID} @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="amount" required>Amount${currencyCode ? ` (${currencyCode})` : ""}</uui-label>
                  <uui-input
                    id="amount"
                    label="Amount${currencyCode ? ` (${currencyCode})` : ""}"
                    type="number"
                    min=${currencyStep}
                    step=${currencyStep}
                    .value=${this._amountInput}
                    ?disabled=${this._isSaving}
                    required
                    @input=${this._handleAmountInput}
                  >
                    ${currencySymbol
                      ? html`<span slot="prepend" style="padding: 0 8px; color: var(--uui-color-text-alt);">${currencySymbol}</span>`
                      : nothing}
                  </uui-input>
                  ${isOverpayment
                    ? html`
                        <div class="amount-warning" role="status" aria-live="polite">
                          <uui-icon name="icon-alert"></uui-icon>
                          <div class="amount-warning-content">
                            <strong>Amount exceeds balance due by ${formatCurrency(overpaymentDelta, currencyCode, currencySymbol)}.</strong>
                            <p>Recording this payment will leave a Credit Due of ${formatCurrency(overpaymentDelta, currencyCode, currencySymbol)} on the invoice.</p>
                            <uui-checkbox
                              label="Confirm recording an overpayment"
                              ?checked=${this._confirmOverpayment}
                              ?disabled=${this._isSaving}
                              @change=${(e: Event) => {
                                this._confirmOverpayment = (e.target as HTMLInputElement).checked;
                                this._errorMessage = null;
                              }}
                            >
                              I intend to record an overpayment
                            </uui-checkbox>
                          </div>
                        </div>
                      `
                    : nothing}
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="paymentMethod" required>Payment Method</uui-label>
                  <uui-select
                    id="paymentMethod"
                    label="Payment method"
                    .options=${this._paymentMethodOptions}
                    ?disabled=${this._isLoadingOptions || this._isSaving}
                    required
                    @change=${(e: Event) => {
                      this._paymentMethod = (e.target as HTMLSelectElement).value;
                      this._errorMessage = null;
                    }}
                  ></uui-select>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="reference">Reference Number</uui-label>
                  <uui-input
                    id="reference"
                    label="Reference number"
                    .value=${this._reference}
                    placeholder="Check number, bank transfer reference, etc."
                    maxlength="200"
                    ?disabled=${this._isSaving}
                    @input=${(e: Event) => {
                      this._reference = (e.target as HTMLInputElement).value;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="dateReceived">Date Received</uui-label>
                  <uui-input
                    id="dateReceived"
                    label="Date received"
                    type="date"
                    max=${today}
                    .value=${this._dateReceived}
                    ?disabled=${this._isSaving}
                    @input=${(e: Event) => {
                      this._dateReceived = (e.target as HTMLInputElement).value;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="description">Notes</uui-label>
                  <uui-textarea
                    id="description"
                    label="Notes"
                    .value=${this._description}
                    maxlength="500"
                    placeholder="Add any notes about this payment..."
                    ?disabled=${this._isSaving}
                    @input=${(e: Event) => {
                      this._description = (e.target as HTMLTextAreaElement).value;
                    }}
                  ></uui-textarea>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>
        </div>

        <uui-button
          slot="actions"
          label="Cancel"
          look="secondary"
          @click=${this._handleCancel}
          ?disabled=${this._isSaving}
        >
          Cancel
        </uui-button>
        <uui-button
          slot="actions"
          type="submit"
          form=${MANUAL_PAYMENT_FORM_ID}
          label=${isOverpayment ? "Record Overpayment" : "Record Payment"}
          look="primary"
          color="positive"
          ?disabled=${this._isSaving || this._isLoadingOptions || !Number.isFinite(this._amount) || this._amount <= 0 || (isOverpayment && !this._confirmOverpayment)}
        >
          ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
          ${isOverpayment ? "Record Overpayment" : "Record Payment"}
        </uui-button>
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

    .balance-info {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
    }

    .balance-info strong {
      font-size: 1.25rem;
    }

    .balance-values {
      display: flex;
      flex-direction: column;
      align-items: flex-end;
      gap: 2px;
    }

    .balance-store-equiv {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .form-field {
      margin-bottom: var(--uui-size-space-4);
    }

    .form-field label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-1);
    }

    .amount-warning {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-left: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
    }

    .amount-warning uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .amount-warning-content {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .amount-warning-content strong {
      font-size: 0.875rem;
      line-height: 1.3;
    }

    .amount-warning-content p {
      margin: 0;
      font-size: 0.8125rem;
      line-height: 1.4;
    }

    uui-input,
    uui-select,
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

export default MerchelloManualPaymentModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-manual-payment-modal": MerchelloManualPaymentModalElement;
  }
}

