import { html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { OrderListItemDto } from "@orders/types/order.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { automateModalStyles } from "@automate/styles/automate-picker.styles.js";
import type {
  InvoicePickerModalData,
  InvoicePickerModalValue,
} from "@automate/modals/invoice-picker-modal.token.js";

@customElement("merchello-invoice-picker-modal")
export class MerchelloInvoicePickerModalElement extends UmbModalBaseElement<
  InvoicePickerModalData,
  InvoicePickerModalValue
> {
  @state() private _items: OrderListItemDto[] = [];
  @state() private _selectedId: string | null = null;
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
    this._selectedId = this.data?.selectedId ?? null;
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

    this._items = data?.items ?? [];
    this._totalPages = Math.max(1, data?.totalPages ?? 1);
    this._totalItems = data?.totalItems ?? 0;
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

  #selectItem(item: OrderListItemDto): void {
    this._selectedId = item.id;
  }

  #changePage(delta: number): void {
    const next = this._page + delta;
    if (next < 1 || next > this._totalPages) {
      return;
    }
    this._page = next;
    void this.#loadInvoices();
  }

  #handleSubmit(): void {
    if (!this._selectedId) {
      return;
    }
    const matched = this._items.find((i) => i.id === this._selectedId);
    this.value = {
      selectedId: this._selectedId,
      selectedInvoiceNumber: matched?.invoiceNumber ?? this._selectedId,
    };
    this.modalContext?.submit();
  }

  #handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloAutomate_chooseInvoice", "Choose invoice")}>
        <div class="modal-body">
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

          ${this.#renderContent()}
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
            ?disabled=${!this._selectedId}
            label=${localizeTerm(this, "merchelloAutomate_selectInvoice", "Select invoice")}
            @click=${this.#handleSubmit}
          >
            ${localizeTerm(this, "merchelloAutomate_selectInvoice", "Select invoice")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  #renderContent(): unknown {
    if (this._isLoading) {
      return html`<div class="loading-state"><uui-loader></uui-loader></div>`;
    }

    if (this._errorMessage) {
      return html`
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
      `;
    }

    if (this._items.length === 0) {
      return html`
        <p class="empty-state">
          ${localizeTerm(this, "merchelloAutomate_noInvoicesFound", "No invoices found.")}
        </p>
      `;
    }

    return html`
      <uui-table class="results-table">
        <uui-table-head>
          <uui-table-head-cell class="selection-cell"></uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_invoiceColumn", "Invoice")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_customerColumn", "Customer")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_totalColumn", "Total")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
        </uui-table-head>
        ${this._items.map((item) => {
          const isSelected = this._selectedId === item.id;
          return html`
            <uui-table-row selectable ?selected=${isSelected} @click=${() => this.#selectItem(item)}>
              <uui-table-cell class="selection-cell">
                <uui-radio
                  aria-label=${item.invoiceNumber}
                  .checked=${isSelected}
                  @click=${(e: Event) => e.stopPropagation()}
                  @change=${() => this.#selectItem(item)}
                ></uui-radio>
              </uui-table-cell>
              <uui-table-cell>
                <div class="cell-stack">
                  <span class="primary-text">${item.invoiceNumber}</span>
                  <span class="secondary-text">${new Date(item.dateCreated).toLocaleDateString()}</span>
                </div>
              </uui-table-cell>
              <uui-table-cell>${item.customerName}</uui-table-cell>
              <uui-table-cell>${formatCurrency(item.total, item.currencyCode, item.currencySymbol)}</uui-table-cell>
              <uui-table-cell>
                <div class="cell-stack">
                  <uui-tag look="secondary">${item.paymentStatusDisplay}</uui-tag>
                  <span class="secondary-text">${item.fulfillmentStatus}</span>
                </div>
              </uui-table-cell>
            </uui-table-row>
          `;
        })}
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
    `;
  }

  static override readonly styles = [modalLayoutStyles, automateModalStyles];
}

export default MerchelloInvoicePickerModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-invoice-picker-modal": MerchelloInvoicePickerModalElement;
  }
}
