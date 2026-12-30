import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import type {
  MarkAsPaidModalData,
  MarkAsPaidModalValue,
  MarkAsPaidResponse,
} from "@outstanding/modals/mark-as-paid-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber, toReceivedMoment } from "@shared/utils/formatting.js";
import { getCurrencyCode } from "@api/store-settings.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface UuiSelectOption {
  name: string;
  value: string;
  selected?: boolean;
}

const MARK_AS_PAID_FORM_ID = "MerchelloMarkAsPaidForm";

@customElement("merchello-mark-as-paid-modal")
export class MerchelloMarkAsPaidModalElement extends UmbModalBaseElement<
  MarkAsPaidModalData,
  MarkAsPaidModalValue
> {
  @state() private _paymentMethod = "";
  @state() private _reference = "";
  @state() private _dateReceived = "";
  @state() private _isSaving = false;
  @state() private _isLoadingOptions = true;
  @state() private _error: string | null = null;
  @state() private _paymentMethodOptions: UuiSelectOption[] = [];

  override connectedCallback(): void {
    super.connectedCallback();
    const now = new Date();
    const year = now.getFullYear();
    const month = String(now.getMonth() + 1).padStart(2, "0");
    const day = String(now.getDate()).padStart(2, "0");
    this._dateReceived = `${year}-${month}-${day}`;
    this._loadPaymentMethodOptions();
  }

  private _localizeMethodLabel(value: string, fallback: string): string {
    switch (value.trim().toLowerCase()) {
      case "cash":
        return localizeTerm(this, "merchelloOutstanding_methodCash", "Cash");
      case "check":
      case "cheque":
        return localizeTerm(this, "merchelloOutstanding_methodCheque", "Cheque");
      case "bank_transfer":
        return localizeTerm(this, "merchelloOutstanding_methodBankTransfer", "Bank Transfer");
      case "other":
        return localizeTerm(this, "merchelloOutstanding_methodOther", "Other");
      default:
        return fallback;
    }
  }

  private _getFallbackPaymentMethodOptions(): UuiSelectOption[] {
    return [
      { name: localizeTerm(this, "merchelloOutstanding_methodCash", "Cash"), value: "cash" },
      { name: localizeTerm(this, "merchelloOutstanding_methodCheque", "Cheque"), value: "check" },
      {
        name: localizeTerm(this, "merchelloOutstanding_methodBankTransfer", "Bank Transfer"),
        value: "bank_transfer",
        selected: true,
      },
      { name: localizeTerm(this, "merchelloOutstanding_methodOther", "Other"), value: "other" },
    ];
  }

  private async _loadPaymentMethodOptions(): Promise<void> {
    this._isLoadingOptions = true;

    const { data, error } = await MerchelloApi.getManualPaymentFormFields();
    if (!this.isConnected) return;

    if (error || !data) {
      this._paymentMethodOptions = this._getFallbackPaymentMethodOptions();
      this._paymentMethod = "bank_transfer";
      this._isLoadingOptions = false;
      return;
    }

    const paymentMethodField = data.find((field) => field.key === "paymentMethod");

    if (!paymentMethodField?.options?.length) {
      this._paymentMethodOptions = this._getFallbackPaymentMethodOptions();
      this._paymentMethod = "bank_transfer";
      this._isLoadingOptions = false;
      return;
    }

    const preferredValue = paymentMethodField.options.some((o) => o.value === "bank_transfer")
      ? "bank_transfer"
      : paymentMethodField.options[0].value;
    this._paymentMethodOptions = paymentMethodField.options.map((option) => ({
      name: this._localizeMethodLabel(option.value, option.label),
      value: option.value,
      selected: option.value === preferredValue,
    }));
    this._paymentMethod = preferredValue;
    this._isLoadingOptions = false;
  }

  private get _totalAmount(): number {
    return this.data?.totalBalanceDue ?? 0;
  }

  private _getTodayLocalDate(): string {
    const now = new Date();
    const year = now.getFullYear();
    const month = String(now.getMonth() + 1).padStart(2, "0");
    const day = String(now.getDate()).padStart(2, "0");
    return `${year}-${month}-${day}`;
  }

  private async _handleConfirm(): Promise<void> {
    if (this._isSaving) return;
    if (!this.data?.invoices.length) return;

    if (!this._paymentMethod.trim()) {
      this._error = localizeTerm(
        this,
        "merchelloOutstanding_paymentMethodRequired",
        "Payment method is required.",
      );
      return;
    }

    this._isSaving = true;
    this._error = null;

    const request = this._markAsPaid(this.data.invoices.map((invoice) => invoice.id));
    this.data.onRequest?.(request);
    const { value, errorMessage } = await request;

    if (!this.isConnected) return;
    this._isSaving = false;

    if (!value) {
      this._error = errorMessage ?? null;
      return;
    }

    this.value = value;
    this.modalContext?.submit();
  }

  private async _markAsPaid(invoiceIds: string[]): Promise<MarkAsPaidResponse> {
    const { data, error } = await MerchelloApi.batchMarkAsPaid({
      invoiceIds,
      paymentMethod: this._paymentMethod,
      reference: this._reference.trim() || null,
      dateReceived: toReceivedMoment(this._dateReceived),
    });

    if (error) return { errorMessage: error.message };

    const successCount = data?.successCount ?? 0;
    if (successCount <= 0) {
      return {
        errorMessage:
          data?.messages?.[0] ??
          localizeTerm(this, "merchelloOutstanding_noInvoicesMarkedPaid", "No invoices were marked as paid."),
      };
    }

    const totalRequested = invoiceIds.length;
    const warnings: string[] = [];
    if (successCount < totalRequested) {
      const rawMessages = (data?.messages ?? [])
        .map((msg) => msg.trim())
        .filter((msg) => msg.length > 0);
      // Backend appends one trailing success summary message whenever successCount > 0;
      // preceding entries are per-invoice warning messages for skipped invoices.
      if (rawMessages.length > 1) {
        warnings.push(...rawMessages.slice(0, -1));
      }
      if (warnings.length === 0) {
        const skippedCount = totalRequested - successCount;
        warnings.push(
          skippedCount === 1
            ? localizeTerm(
                this,
                "merchelloOutstanding_invoiceSkippedSingular",
                "%0% invoice was skipped.",
                formatNumber(skippedCount),
              )
            : localizeTerm(
                this,
                "merchelloOutstanding_invoiceSkippedPlural",
                "%0% invoices were skipped.",
                formatNumber(skippedCount),
              ),
        );
      }
    }

    return {
      value: {
        successCount,
        changed: true,
        warnings: warnings.length > 0 ? warnings : undefined,
      },
    };
  }

  private async _handleSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();
    const form = e.currentTarget as HTMLFormElement;
    if (!form.checkValidity()) {
      form.reportValidity();
      return;
    }
    await this._handleConfirm();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    const invoices = this.data?.invoices ?? [];
    const storeCurrencyCode = this.data?.storeCurrencyCode ?? getCurrencyCode();
    const totalsByCurrency = new Map<string, { amount: number; symbol?: string }>();
    for (const invoice of invoices) {
      const code = (invoice.currencyCode || storeCurrencyCode).toUpperCase();
      const amount = invoice.balanceDue ?? invoice.total;
      const existing = totalsByCurrency.get(code);
      if (existing) {
        existing.amount += amount;
      } else {
        totalsByCurrency.set(code, { amount, symbol: invoice.currencySymbol });
      }
    }
    const isMixedCurrencies = totalsByCurrency.size > 1;
    const singleCurrencyEntry = totalsByCurrency.size === 1 ? Array.from(totalsByCurrency.entries())[0] : null;
    const hasUnconvertedMultiCurrency =
      isMixedCurrencies &&
      (this.data?.hasUnconvertedMultiCurrency ??
        invoices.some((invoice) => {
          const invCode = (invoice.currencyCode || storeCurrencyCode).toUpperCase();
          if (invCode === storeCurrencyCode.toUpperCase()) return false;
          return (
            invoice.balanceDueInStoreCurrency == null &&
            !(invoice.totalInStoreCurrency != null && invoice.balanceDue == null)
          );
        }));
    const isApproximate = isMixedCurrencies && !hasUnconvertedMultiCurrency && (this.data?.isApproximate ?? true);

    const markAsPaidLabel = localizeTerm(this, "merchelloOutstanding_markAsPaid", "Mark as paid");
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");

    return html`
      <umb-body-layout headline=${markAsPaidLabel}>
        <div id="main">
          ${this._error
            ? html`
                <div class="error-banner" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span>${this._error}</span>
                </div>
              `
            : nothing}

          <uui-box>
            <div class="summary-section">
              <p>
                ${invoices.length === 1
                  ? localizeTerm(
                      this,
                      "merchelloOutstanding_markingCountSingular",
                      "You are marking %0% invoice as paid.",
                      formatNumber(invoices.length),
                    )
                  : localizeTerm(
                      this,
                      "merchelloOutstanding_markingCountPlural",
                      "You are marking %0% invoices as paid.",
                      formatNumber(invoices.length),
                    )}
              </p>
            </div>

            <div class="invoices-list">
              ${invoices.map((invoice) => {
                const invCurrency = invoice.currencyCode || storeCurrencyCode;
                const invAmount = invoice.balanceDue ?? invoice.total;
                return html`
                  <div class="invoice-row ${invoice.isOverdue ? "overdue" : ""}">
                    <div class="invoice-info">
                      <span class="invoice-number">${invoice.invoiceNumber}</span>
                      <span class="customer-name">${invoice.customerName}</span>
                    </div>
                    <div class="invoice-amount-group">
                      <div class="invoice-amount">
                        ${formatCurrency(invAmount, invCurrency, invoice.currencySymbol)}
                        ${invoice.isMultiCurrency
                          ? html`<span class="currency-pill">${invCurrency}</span>`
                          : nothing}
                        ${invoice.isOverdue
                          ? html`<span class="overdue-badge">${localizeTerm(this, "merchelloStatus_overdue", "Overdue")}</span>`
                          : nothing}
                      </div>
                      ${invoice.isMultiCurrency && invoice.balanceDueInStoreCurrency != null
                        ? html`<div class="store-equivalent">
                            ≈ ${formatCurrency(invoice.balanceDueInStoreCurrency, invoice.storeCurrencyCode || storeCurrencyCode, invoice.storeCurrencySymbol)}
                          </div>`
                        : nothing}
                    </div>
                  </div>
                `;
              })}
            </div>

            ${isMixedCurrencies
              ? html`
                  <div class="currency-totals">
                    ${Array.from(totalsByCurrency.entries()).map(
                      ([code, entry]) => html`
                        <div class="currency-total-row">
                          <span>
                            ${localizeTerm(this, "merchelloOutstanding_subtotalCurrency", "Subtotal (%0%)", code)}
                          </span>
                          <span>${formatCurrency(entry.amount, code, entry.symbol)}</span>
                        </div>
                      `
                    )}
                  </div>
                `
              : nothing}

            ${hasUnconvertedMultiCurrency
              ? html`
                  <div class="warning-note" role="status">
                    <uui-icon name="icon-alert"></uui-icon>
                    <span>
                      ${localizeTerm(
                        this,
                        "merchelloOutstanding_unconvertedTotalHiddenWarning",
                        "A combined %0% total is unavailable because some selected invoices do not have store-currency conversion amounts. Each invoice will still be recorded in its own currency.",
                        storeCurrencyCode,
                      )}
                    </span>
                  </div>
                `
              : html`
                  <div class="total-row">
                    <span>
                      ${isMixedCurrencies
                        ? localizeTerm(
                            this,
                            "merchelloOutstanding_totalEquivalent",
                            "Total (%0% equivalent)",
                            storeCurrencyCode,
                          )
                        : singleCurrencyEntry && singleCurrencyEntry[0] !== storeCurrencyCode.toUpperCase()
                          ? localizeTerm(
                              this,
                              "merchelloOutstanding_totalCurrency",
                              "Total (%0%)",
                              singleCurrencyEntry[0],
                            )
                          : localizeTerm(this, "merchelloCommon_total", "Total")}
                    </span>
                    <strong>
                      ${singleCurrencyEntry && !isMixedCurrencies
                        ? formatCurrency(singleCurrencyEntry[1].amount, singleCurrencyEntry[0], singleCurrencyEntry[1].symbol)
                        : `${isApproximate ? "≈ " : ""}${formatCurrency(this._totalAmount, storeCurrencyCode)}`}
                    </strong>
                  </div>
                `}
          </uui-box>

          <uui-box>
            <uui-form>
              <form id=${MARK_AS_PAID_FORM_ID} @submit=${this._handleSubmit}>
                <uui-form-layout-item>
                  <uui-label slot="label" for="payment-method" required>
                    ${localizeTerm(this, "merchelloOutstanding_methodLabel", "Method")}
                  </uui-label>
                  <uui-select
                    id="payment-method"
                    name="payment-method"
                    label=${localizeTerm(this, "merchelloOutstanding_paymentMethodLabel", "Payment method")}
                    .options=${this._paymentMethodOptions}
                    ?disabled=${this._isLoadingOptions || this._isSaving}
                    required
                    @change=${(e: Event) => {
                      this._paymentMethod = (e.target as HTMLSelectElement).value;
                    }}
                  ></uui-select>
                  <div slot="description">
                    ${localizeTerm(
                      this,
                      "merchelloOutstanding_methodDescription",
                      "Used for each payment record created for this batch.",
                    )}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="reference">
                    ${localizeTerm(this, "merchelloOutstanding_referenceLabel", "Reference")}
                  </uui-label>
                  <uui-input
                    id="reference"
                    name="reference"
                    label=${localizeTerm(this, "merchelloOutstanding_paymentReferenceLabel", "Payment reference")}
                    .value=${this._reference}
                    placeholder=${localizeTerm(this, "merchelloOutstanding_referencePlaceholder", "e.g., BAC-2026-01-07")}
                    ?disabled=${this._isSaving}
                    @input=${(e: Event) => {
                      this._reference = (e.target as HTMLInputElement).value;
                    }}
                  ></uui-input>
                  <div slot="description">
                    ${localizeTerm(
                      this,
                      "merchelloOutstanding_referenceDescription",
                      "Optional memo shown in payment details.",
                    )}
                  </div>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label" for="date-received" required>
                    ${localizeTerm(this, "merchelloOutstanding_dateReceivedLabel", "Date received")}
                  </uui-label>
                  <uui-input
                    id="date-received"
                    name="date-received"
                    type="date"
                    max=${this._getTodayLocalDate()}
                    label=${localizeTerm(this, "merchelloOutstanding_datePaymentReceivedLabel", "Date payment received")}
                    .value=${this._dateReceived}
                    ?disabled=${this._isSaving}
                    required
                    @input=${(e: Event) => {
                      this._dateReceived = (e.target as HTMLInputElement).value;
                    }}
                  ></uui-input>
                </uui-form-layout-item>
              </form>
            </uui-form>
          </uui-box>

          <div class="info-note">
            <uui-icon name="icon-info"></uui-icon>
            <span>
              ${localizeTerm(
                this,
                "merchelloOutstanding_batchInfoNote",
                "Each invoice receives a payment record matching its outstanding balance.",
              )}
            </span>
          </div>
        </div>

        <uui-button
          slot="actions"
          label=${cancelLabel}
          look="secondary"
          ?disabled=${this._isSaving}
          @click=${this._handleCancel}
        >
          ${cancelLabel}
        </uui-button>
        <uui-button
          slot="actions"
          label=${markAsPaidLabel}
          look="primary"
          color="positive"
          form=${MARK_AS_PAID_FORM_ID}
          type="submit"
          ?disabled=${this._isSaving || invoices.length === 0 || this._isLoadingOptions}
        >
          ${this._isSaving
            ? localizeTerm(this, "merchelloOutstanding_processing", "Processing...")
            : markAsPaidLabel}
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

    #main {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .summary-section {
      margin-bottom: var(--uui-size-space-3);
      font-size: 0.9375rem;
    }

    .summary-section p {
      margin: 0;
    }

    .invoices-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      max-height: 250px;
      overflow-y: auto;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-3);
    }

    .invoice-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      gap: var(--uui-size-space-3);
    }

    .invoice-amount-group {
      display: flex;
      flex-direction: column;
      align-items: flex-end;
      gap: 2px;
    }

    .currency-pill {
      margin-inline-start: var(--uui-size-space-1);
      padding: 1px 6px;
      border: 1px solid var(--uui-color-border);
      border-radius: 999px;
      font-size: 0.7rem;
      color: var(--uui-color-text-alt);
    }

    .store-equivalent {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .currency-totals {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
      margin-top: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-2);
      border-top: 1px dashed var(--uui-color-border);
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
    }

    .currency-total-row {
      display: flex;
      justify-content: space-between;
      font-variant-numeric: tabular-nums;
    }

    .warning-note {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      margin-top: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
      font-size: 0.8125rem;
    }

    .warning-note uui-icon {
      flex-shrink: 0;
    }

    .invoice-row.overdue {
      background: color-mix(in srgb, var(--uui-color-danger) 10%, transparent);
    }

    .invoice-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }

    .invoice-number {
      font-weight: 600;
      font-size: 0.875rem;
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .customer-name {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
      overflow: hidden;
      text-overflow: ellipsis;
      white-space: nowrap;
    }

    .invoice-amount {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      font-weight: 600;
      font-variant-numeric: tabular-nums;
      flex-shrink: 0;
    }

    .overdue-badge {
      font-size: 0.625rem;
      font-weight: 600;
      text-transform: uppercase;
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .total-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      font-size: 1rem;
      font-variant-numeric: tabular-nums;
    }

    uui-input,
    uui-select {
      width: 100%;
    }

    .info-note {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-interactive) 10%, transparent);
      border-radius: var(--uui-border-radius);
      font-size: 0.8125rem;
      color: var(--uui-color-text-alt);
    }

    .info-note uui-icon {
      flex-shrink: 0;
      color: var(--uui-color-interactive);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
    }

    .error-banner span {
      flex: 1;
    }

    @media (max-width: 600px) {
      .invoice-row {
        flex-direction: column;
        align-items: flex-start;
      }

      .invoice-amount {
        align-self: flex-end;
      }
    }
  `,
  ];
}

export default MerchelloMarkAsPaidModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mark-as-paid-modal": MerchelloMarkAsPaidModalElement;
  }
}

