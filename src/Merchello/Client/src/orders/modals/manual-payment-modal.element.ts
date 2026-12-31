import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, getCurrencyStep, toReceivedMoment } from "@shared/utils/formatting.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import type {
  ManualPaymentModalData,
  ManualPaymentModalValue,
} from "@orders/modals/manual-payment-modal.token.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { localizeManualPaymentMethodLabel } from "@orders/utils/order-localization.js";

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

  #idempotencyKey = this.#generateIdempotencyKey();
  #lastAttemptFingerprint: string | null = null;

  #generateIdempotencyKey(): string {
    return typeof crypto !== "undefined" && typeof crypto.randomUUID === "function"
      ? `manual-pay-${crypto.randomUUID()}`
      : `manual-pay-${Date.now()}-${Math.random().toString(36).slice(2)}`;
  }

  #buildPayloadFingerprint(): string {
    return JSON.stringify({
      amount: this._amount,
      paymentMethod: this._paymentMethod,
      reference: this._reference.trim() || null,
      dateReceived: this._dateReceived || null,
      description: this._description.trim() || undefined,
    });
  }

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

  private _getFallbackPaymentMethodOptions(): UuiSelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloOrders_methodCash", "Cash"), value: "cash", selected: true },
      { name: localizeTerm(this, "merchelloOrders_methodCheque", "Cheque"), value: "check" },
      { name: localizeTerm(this, "merchelloOrders_methodBankTransfer", "Bank Transfer"), value: "bank_transfer" },
      { name: localizeTerm(this, "merchelloOrders_methodOther", "Other"), value: "other" },
    ];
  }

  private async _loadPaymentMethodOptions(): Promise<void> {
    this._isLoadingOptions = true;

    const { data, error } = await MerchelloApi.getManualPaymentFormFields();

    if (!this.isConnected) return;

    if (error || !data) {
      // Fallback to default options if API fails
      this._paymentMethodOptions = this._getFallbackPaymentMethodOptions();
      this._paymentMethod = "cash";
      this._isLoadingOptions = false;
      return;
    }

    // Find the payment method field
    const paymentMethodField = data.find(f => f.key === "paymentMethod");
    if (paymentMethodField?.options?.length) {
      this._paymentMethodOptions = paymentMethodField.options.map((opt, index) => ({
        name: localizeManualPaymentMethodLabel(this, opt.value, opt.label),
        value: opt.value,
        selected: index === 0, // Select first option by default
      }));
      this._paymentMethod = paymentMethodField.options[0].value;
    } else {
      // Fallback if no options
      this._paymentMethodOptions = this._getFallbackPaymentMethodOptions();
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
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_amountGreaterThanZeroError",
        "Amount must be greater than zero.",
      );
      return;
    }

    if (this._amount > balanceDue && !this._confirmOverpayment) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_confirmOverpaymentError",
        "Please confirm that you intend to record an overpayment.",
      );
      return;
    }

    if (!this._paymentMethod) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_paymentMethodRequiredError",
        "Payment method is required.",
      );
      return;
    }

    this._isSaving = true;
    this._errorMessage = null;

    const payloadFingerprint = this.#buildPayloadFingerprint();
    if (this.#lastAttemptFingerprint !== null && this.#lastAttemptFingerprint !== payloadFingerprint) {
      this.#idempotencyKey = this.#generateIdempotencyKey();
    }
    this.#lastAttemptFingerprint = payloadFingerprint;

    const request = MerchelloApi.recordManualPayment(invoiceId, {
      amount: this._amount,
      paymentMethod: this._paymentMethod,
      reference: this._reference.trim() || null,
      dateReceived: toReceivedMoment(this._dateReceived),
      description: this._description.trim() || undefined,
      idempotencyKey: this.#idempotencyKey,
    });
    this.data?.onRequest?.(request);
    const { error } = await request;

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

    const amountLabel = currencyCode
      ? localizeTerm(this, "merchelloOrders_amountCurrencyLabel", "Amount (%0%)", currencyCode)
      : localizeTerm(this, "merchelloCommon_amount", "Amount");
    const notesLabel = localizeTerm(this, "merchelloCommon_notes", "Notes");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const submitLabel = isOverpayment
      ? localizeTerm(this, "merchelloOrders_recordOverpayment", "Record Overpayment")
      : localizeTerm(this, "merchelloOrders_recordPayment", "Record Payment");
    const formattedDelta = formatCurrency(overpaymentDelta, currencyCode, currencySymbol);

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloOrders_recordManualPaymentHeadline", "Record Manual Payment")}>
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
            <span>
              ${currencyCode
                ? localizeTerm(this, "merchelloOrders_balanceDueCurrencyLabel", "Balance Due (%0%):", currencyCode)
                : localizeTerm(this, "merchelloOrders_balanceDueLabel", "Balance Due:")}
            </span>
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
                  <uui-label slot="label" for="amount" required>${amountLabel}</uui-label>
                  <uui-input
                    ${umbFocus()}
                    id="amount"
                    label=${amountLabel}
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
                            <strong>
                              ${localizeTerm(
                                this,
                                "merchelloOrders_overpaymentExceedsHeading",
                                "Amount exceeds balance due by %0%.",
                                formattedDelta,
                              )}
                            </strong>
                            <p>
                              ${localizeTerm(
                                this,
                                "merchelloOrders_overpaymentCreditDueNote",
                                "Recording this payment will leave a Credit Due of %0% on the invoice.",
                                formattedDelta,
                              )}
                            </p>
                            <uui-checkbox
                              label=${localizeTerm(this, "merchelloOrders_confirmOverpaymentLabel", "Confirm recording an overpayment")}
                              ?checked=${this._confirmOverpayment}
                              ?disabled=${this._isSaving}
                              @change=${(e: Event) => {
                                this._confirmOverpayment = (e.target as HTMLInputElement).checked;
                                this._errorMessage = null;
                              }}
                            >
                              ${localizeTerm(this, "merchelloOrders_confirmOverpaymentText", "I intend to record an overpayment")}
                            </uui-checkbox>
                          </div>
                        </div>
                      `
                    : nothing}
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="paymentMethod" required>
                    ${localizeTerm(this, "merchelloOrders_paymentMethodLabel", "Payment Method")}
                  </uui-label>
                  <uui-select
                    id="paymentMethod"
                    label=${localizeTerm(this, "merchelloOrders_paymentMethodAriaLabel", "Payment method")}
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
                  <uui-label slot="label" for="reference">
                    ${localizeTerm(this, "merchelloOrders_referenceNumberLabel", "Reference Number")}
                  </uui-label>
                  <uui-input
                    id="reference"
                    label=${localizeTerm(this, "merchelloOrders_referenceNumberAriaLabel", "Reference number")}
                    .value=${this._reference}
                    placeholder=${localizeTerm(
                      this,
                      "merchelloOrders_referenceNumberPlaceholder",
                      "Cheque number, bank transfer reference, etc.",
                    )}
                    maxlength="200"
                    ?disabled=${this._isSaving}
                    @input=${(e: Event) => {
                      this._reference = (e.target as HTMLInputElement).value;
                    }}
                  ></uui-input>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="dateReceived">
                    ${localizeTerm(this, "merchelloOrders_dateReceivedLabel", "Date Received")}
                  </uui-label>
                  <uui-input
                    id="dateReceived"
                    label=${localizeTerm(this, "merchelloOrders_dateReceivedAriaLabel", "Date received")}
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
                  <uui-label slot="label" for="description">${notesLabel}</uui-label>
                  <uui-textarea
                    id="description"
                    label=${notesLabel}
                    .value=${this._description}
                    maxlength="500"
                    placeholder=${localizeTerm(
                      this,
                      "merchelloOrders_paymentNotesPlaceholder",
                      "Add any notes about this payment...",
                    )}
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
          label=${cancelLabel}
          look="secondary"
          @click=${this._handleCancel}
          ?disabled=${this._isSaving}
        >
          ${cancelLabel}
        </uui-button>
        <uui-button
          slot="actions"
          type="submit"
          form=${MANUAL_PAYMENT_FORM_ID}
          label=${submitLabel}
          look="primary"
          color="positive"
          ?disabled=${this._isSaving || this._isLoadingOptions || !Number.isFinite(this._amount) || this._amount <= 0 || (isOverpayment && !this._confirmOverpayment)}
        >
          ${this._isSaving ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
          ${submitLabel}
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
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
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

