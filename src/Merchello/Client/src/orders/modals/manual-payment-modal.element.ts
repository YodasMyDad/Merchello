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

@customElement("merchello-manual-payment-modal")
export class MerchelloManualPaymentModalElement extends UmbModalBaseElement<
  ManualPaymentModalData,
  ManualPaymentModalValue
> {
  @state() private _amount: number = 0;
  @state() private _paymentMethod: string = "";
  @state() private _description: string = "";
  @state() private _isSaving: boolean = false;
  @state() private _isLoadingOptions: boolean = true;
  @state() private _errorMessage: string | null = null;
  @state() private _paymentMethodOptions: UuiSelectOption[] = [];

  override connectedCallback(): void {
    super.connectedCallback();
    // Default amount to balance due
    this._amount = this.data?.balanceDue ?? 0;
    // Load payment method options from API
    this._loadPaymentMethodOptions();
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

  private async _handleSave(): Promise<void> {
    if (this._isSaving) return;
    const invoiceId = this.data?.invoiceId;
    if (!invoiceId) return;

    // Validate
    if (this._amount <= 0) {
      this._errorMessage = "Amount must be greater than zero";
      return;
    }

    if (!this._paymentMethod) {
      this._errorMessage = "Payment method is required";
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const { error } = await MerchelloApi.recordManualPayment(invoiceId, {
      amount: this._amount,
      paymentMethod: this._paymentMethod,
      description: this._description || undefined,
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

    return html`
      <umb-body-layout headline="Record Manual Payment">
        <div id="main">
          ${this._errorMessage
            ? html`
                <div class="error-message">
                  <uui-icon name="icon-alert"></uui-icon>
                  ${this._errorMessage}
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

          <div class="form-field">
            <label for="amount">Amount${currencyCode ? ` (${currencyCode})` : ""} *</label>
            <uui-input
              id="amount"
              label="Amount${currencyCode ? ` (${currencyCode})` : ""}"
              type="number"
              min=${currencyStep}
              max="${balanceDue}"
              step=${currencyStep}
              .value=${String(this._amount)}
              required
              @input=${(e: Event) => {
                this._amount = parseFloat((e.target as HTMLInputElement).value) || 0;
              }}
            >
              ${currencySymbol
                ? html`<span slot="prepend" style="padding: 0 8px; color: var(--uui-color-text-alt);">${currencySymbol}</span>`
                : nothing}
            </uui-input>
            ${this._amount > balanceDue
              ? html`
                  <div class="amount-warning" role="status" aria-live="polite">
                    <uui-icon name="icon-alert"></uui-icon>
                    <div class="amount-warning-content">
                      <strong>Amount exceeds balance due.</strong>
                      <p>Enter an amount up to ${formatCurrency(balanceDue, currencyCode, currencySymbol)}.</p>
                    </div>
                  </div>
                `
              : nothing}
          </div>

          <div class="form-field">
            <label for="paymentMethod">Payment Method *</label>
            <uui-select
              id="paymentMethod"
              label="Payment method"
              .options=${this._paymentMethodOptions}
              ?disabled=${this._isLoadingOptions}
              required
              @change=${(e: Event) => {
                this._paymentMethod = (e.target as HTMLSelectElement).value;
              }}
            ></uui-select>
          </div>

          <div class="form-field">
            <label for="description">Description (Optional)</label>
            <uui-textarea
              id="description"
              label="Description"
              .value=${this._description}
              placeholder="Add any notes about this payment..."
              @input=${(e: Event) => {
                this._description = (e.target as HTMLTextAreaElement).value;
              }}
            ></uui-textarea>
          </div>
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
            label="Record Payment"
            look="primary"
            color="positive"
            @click=${this._handleSave}
            ?disabled=${this._isSaving || this._amount <= 0}
          >
            ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            Record Payment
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
      background: var(--uui-color-warning-standalone);
      color: var(--uui-color-warning-contrast);
      border-radius: var(--uui-border-radius);
    }

    .amount-warning uui-icon {
      flex-shrink: 0;
      margin-top: 2px;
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

