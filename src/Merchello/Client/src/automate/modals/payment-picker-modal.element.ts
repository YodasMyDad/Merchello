import { html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { OrderListItemDto, PaymentDto } from "@orders/types/order.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { automateModalStyles } from "@automate/styles/automate-picker.styles.js";
import type {
  PaymentPickerModalData,
  PaymentPickerModalValue,
} from "@automate/modals/payment-picker-modal.token.js";

/**
 * Searchable two-step sidebar modal: search invoices, then choose a payment recorded on that invoice.
 */
@customElement("merchello-payment-picker-modal")
export class MerchelloPaymentPickerModalElement extends UmbModalBaseElement<
  PaymentPickerModalData,
  PaymentPickerModalValue
> {
  @state() private _invoices: OrderListItemDto[] = [];
  @state() private _activeInvoice: OrderListItemDto | null = null;
  @state() private _payments: PaymentDto[] = [];
  @state() private _selectedPaymentId: string | null = null;
  @state() private _search = "";
  @state() private _page = 1;
  @state() private _totalPages = 1;
  @state() private _totalItems = 0;
  @state() private _isLoading = false;
  @state() private _errorMessage: string | null = null;

  #isConnected = false;
  #debounceTimer: ReturnType<typeof setTimeout> | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._selectedPaymentId = this.data?.selectedId ?? null;
    void this.#loadInvoices();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this.#debounceTimer) {
      clearTimeout(this.#debounceTimer);
    }
  }

  async #loadInvoices(): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getOrders({
      search: this._search.trim() || undefined,
      page: this._page,
      pageSize: 20,
    });

    if (!this.#isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(this, "merchelloAutomate_unableToLoadInvoices", "Unable to load invoices.");
      return;
    }

    this._invoices = data?.items ?? [];
    this._totalPages = Math.max(1, data?.totalPages ?? 1);
    this._totalItems = data?.totalItems ?? 0;
  }

  async #openInvoice(invoice: OrderListItemDto): Promise<void> {
    this._isLoading = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.getInvoicePayments(invoice.id);
    if (!this.#isConnected) {
      return;
    }

    this._isLoading = false;

    if (error) {
      this._errorMessage =
        error.message ||
        localizeTerm(this, "merchelloAutomate_unableToLoadPayments", "Unable to load payments.");
      return;
    }

    this._activeInvoice = invoice;
    this._payments = data ?? [];
    if (this._payments.length === 1) {
      this._selectedPaymentId = this._payments[0].id;
    } else if (!this._payments.some((p) => p.id === this._selectedPaymentId)) {
      this._selectedPaymentId = null;
    }
  }

  #backToInvoices(): void {
    this._activeInvoice = null;
    this._payments = [];
    this._errorMessage = null;
  }

  #onSearchInput(event: Event): void {
    const input = event.target as HTMLInputElement;
    this._search = input.value;
    this._page = 1;
    if (this.#debounceTimer) {
      clearTimeout(this.#debounceTimer);
    }
    this.#debounceTimer = setTimeout(() => {
      void this.#loadInvoices();
    }, 250);
  }

  #onClearSearch(): void {
    this._search = "";
    this._page = 1;
    void this.#loadInvoices();
  }

  #changePage(delta: number): void {
    const next = this._page + delta;
    if (next < 1 || next > this._totalPages) {
      return;
    }
    this._page = next;
    void this.#loadInvoices();
  }

  #selectPayment(payment: PaymentDto): void {
    this._selectedPaymentId = payment.id;
  }

  #handleSubmit(): void {
    if (!this._selectedPaymentId || !this._activeInvoice) {
      return;
    }

    const matched = this._payments.find((p) => p.id === this._selectedPaymentId);
    const amountLabel = matched
      ? formatCurrency(matched.amount, matched.currencyCode, matched.currencySymbol)
      : this._selectedPaymentId;
    this.value = {
      selectedId: this._selectedPaymentId,
      selectedSummary: `${amountLabel} · ${this._activeInvoice.invoiceNumber}`,
    };
    this.modalContext?.submit();
  }

  #handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloAutomate_choosePayment", "Choose payment")}>
        <div class="modal-body">
          ${this._activeInvoice ? this.#renderPaymentsStep() : this.#renderInvoicesStep()}
        </div>

        <div slot="actions" class="footer-actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this.#handleCancel}
          >
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            ?disabled=${!this._activeInvoice || !this._selectedPaymentId}
            label=${localizeTerm(this, "merchelloAutomate_selectPayment", "Select payment")}
            @click=${this.#handleSubmit}
          >
            ${localizeTerm(this, "merchelloAutomate_selectPayment", "Select payment")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  #renderInvoicesStep(): unknown {
    return html`
      <p class="secondary-text">
        ${localizeTerm(
          this,
          "merchelloAutomate_chooseInvoiceForPaymentHint",
          "Search and select an invoice to inspect its recorded payments.",
        )}
      </p>
      <div class="toolbar">
        <uui-input
          ${umbFocus()}
          type="search"
          label=${localizeTerm(this, "merchelloAutomate_searchInvoices", "Search invoices")}
          placeholder=${localizeTerm(this, "merchelloAutomate_searchInvoicesPlaceholder", "Search by invoice number, customer name, or email...")}
          .value=${this._search}
          @input=${this.#onSearchInput}
        >
          <uui-icon name="icon-search" slot="prepend"></uui-icon>
          ${this._search
            ? html`
                <uui-button
                  slot="append"
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                  @click=${this.#onClearSearch}
                >
                  <uui-icon name="icon-wrong"></uui-icon>
                </uui-button>
              `
            : nothing}
        </uui-input>
      </div>

      ${this._isLoading
        ? html`<div class="loading-state"><uui-loader></uui-loader></div>`
        : this._errorMessage
          ? html`
              <div class="error-banner" role="alert">
                <span>${this._errorMessage}</span>
                <uui-button
                  compact
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${() => void this.#loadInvoices()}
                >
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            `
          : this._invoices.length === 0
            ? html`<p class="empty-state">${localizeTerm(this, "merchelloAutomate_noInvoicesFound", "No invoices found.")}</p>`
            : html`
                <uui-table class="results-table">
                  <uui-table-head>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_invoiceColumn", "Invoice")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_customerColumn", "Customer")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_totalColumn", "Total")}</uui-table-head-cell>
                    <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
                  </uui-table-head>
                  ${this._invoices.map(
                    (inv) => html`
                      <uui-table-row selectable @click=${() => void this.#openInvoice(inv)}>
                        <uui-table-cell>
                          <div class="cell-stack">
                            <span class="primary-text">${inv.invoiceNumber}</span>
                            <span class="secondary-text">${new Date(inv.dateCreated).toLocaleDateString()}</span>
                          </div>
                        </uui-table-cell>
                        <uui-table-cell>${inv.customerName}</uui-table-cell>
                        <uui-table-cell>${formatCurrency(inv.total, inv.currencyCode, inv.currencySymbol)}</uui-table-cell>
                        <uui-table-cell>
                          <uui-tag look="secondary">${inv.paymentStatusDisplay}</uui-tag>
                        </uui-table-cell>
                      </uui-table-row>
                    `,
                  )}
                </uui-table>

                ${this._totalPages > 1
                  ? html`
                      <div class="pagination-bar">
                        <span>${localizeTerm(this, "merchelloAutomate_pageOfTotal", "Page %0% of %1% (%2% total)", this._page, this._totalPages, this._totalItems)}</span>
                        <div class="pagination-controls">
                          <uui-button
                            compact
                            look="secondary"
                            ?disabled=${this._page <= 1}
                            label=${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                            @click=${() => this.#changePage(-1)}
                          >
                            ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                          </uui-button>
                          <uui-button
                            compact
                            look="secondary"
                            ?disabled=${this._page >= this._totalPages}
                            label=${localizeTerm(this, "merchelloCommon_next", "Next")}
                            @click=${() => this.#changePage(1)}
                          >
                            ${localizeTerm(this, "merchelloCommon_next", "Next")}
                          </uui-button>
                        </div>
                      </div>
                    `
                  : nothing}
              `}
    `;
  }

  #renderPaymentsStep(): unknown {
    const invoice = this._activeInvoice!;

    return html`
      <div class="parent-header">
        <div class="cell-stack">
          <span class="primary-text">${invoice.invoiceNumber}</span>
          <span class="secondary-text">${invoice.customerName} · ${formatCurrency(invoice.total, invoice.currencyCode, invoice.currencySymbol)}</span>
        </div>
        <uui-button
          compact
          look="secondary"
          label=${localizeTerm(this, "merchelloAutomate_backToInvoices", "Back to invoices")}
          @click=${this.#backToInvoices}
        >
          ${localizeTerm(this, "merchelloAutomate_backToInvoices", "Back to invoices")}
        </uui-button>
      </div>

      ${this._payments.length === 0
        ? html`<p class="empty-state">${localizeTerm(this, "merchelloAutomate_noPaymentsOnInvoice", "This invoice has no recorded payments.")}</p>`
        : html`
            <uui-table class="results-table">
              <uui-table-head>
                <uui-table-head-cell class="selection-cell"></uui-table-head-cell>
                <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_amountColumn", "Amount")}</uui-table-head-cell>
                <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_providerColumn", "Provider")}</uui-table-head-cell>
                <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
              </uui-table-head>
              ${this._payments.map((payment) => {
                const isSelected = this._selectedPaymentId === payment.id;
                const amountLabel = formatCurrency(payment.amount, payment.currencyCode, payment.currencySymbol);
                return html`
                  <uui-table-row selectable ?selected=${isSelected} @click=${() => this.#selectPayment(payment)}>
                    <uui-table-cell class="selection-cell">
                      <uui-radio
                        aria-label=${amountLabel}
                        .checked=${isSelected}
                        @click=${(e: Event) => e.stopPropagation()}
                        @change=${() => this.#selectPayment(payment)}
                      ></uui-radio>
                    </uui-table-cell>
                    <uui-table-cell>
                      <div class="cell-stack">
                        <span class="primary-text">${amountLabel}</span>
                        <span class="secondary-text">${new Date(payment.dateCreated).toLocaleDateString()}</span>
                      </div>
                    </uui-table-cell>
                    <uui-table-cell>
                      <div class="cell-stack">
                        <span>${payment.paymentMethod || payment.paymentProviderAlias || "—"}</span>
                        ${payment.transactionId
                          ? html`<span class="secondary-text">${payment.transactionId}</span>`
                          : nothing}
                      </div>
                    </uui-table-cell>
                    <uui-table-cell>
                      <uui-tag look="secondary">${payment.captureStatusLabel || (payment.isPaymentSuccessful ? localizeTerm(this, "merchelloStatus_paid", "Paid") : localizeTerm(this, "merchelloStatus_failed", "Failed"))}</uui-tag>
                    </uui-table-cell>
                  </uui-table-row>
                `;
              })}
            </uui-table>
          `}
    `;
  }

  static override readonly styles = [modalLayoutStyles, automateModalStyles];
}

export default MerchelloPaymentPickerModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-payment-picker-modal": MerchelloPaymentPickerModalElement;
  }
}
