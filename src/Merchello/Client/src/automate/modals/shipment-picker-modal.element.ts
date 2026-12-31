import { html, nothing, customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { umbFocus } from "@umbraco-cms/backoffice/lit-element";
import { MerchelloApi } from "@api/merchello-api.js";
import type { OrderDetailDto, OrderListItemDto, ShipmentDto } from "@orders/types/order.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";
import { automateModalStyles } from "@automate/styles/automate-picker.styles.js";
import type {
  ShipmentPickerModalData,
  ShipmentPickerModalValue,
} from "@automate/modals/shipment-picker-modal.token.js";

interface ShipmentOptionRow {
  shipment: ShipmentDto;
  warehouseName: string;
}

/**
 * Searchable two-step sidebar modal: search invoices, then choose a shipment created on that invoice.
 */
@customElement("merchello-shipment-picker-modal")
export class MerchelloShipmentPickerModalElement extends UmbModalBaseElement<
  ShipmentPickerModalData,
  ShipmentPickerModalValue
> {
  @state() private _invoices: OrderListItemDto[] = [];
  @state() private _activeInvoice: OrderDetailDto | null = null;
  @state() private _shipmentRows: ShipmentOptionRow[] = [];
  @state() private _selectedShipmentId: string | null = null;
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
    this._selectedShipmentId = this.data?.selectedId ?? null;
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

    const { data, error } = await MerchelloApi.getOrder(invoice.id);
    if (!this.#isConnected) {
      return;
    }

    this._isLoading = false;

    if (error || !data) {
      this._errorMessage =
        error?.message ||
        localizeTerm(this, "merchelloAutomate_unableToLoadShipments", "Unable to load shipments.");
      return;
    }

    const rows: ShipmentOptionRow[] = [];
    for (const order of data.orders ?? []) {
      for (const shipment of order.shipments ?? []) {
        rows.push({
          shipment,
          warehouseName: order.warehouseName || localizeTerm(this, "merchelloAutomate_defaultWarehouse", "Warehouse"),
        });
      }
    }

    this._activeInvoice = data;
    this._shipmentRows = rows;
    if (rows.length === 1) {
      this._selectedShipmentId = rows[0].shipment.id;
    } else if (!rows.some((r) => r.shipment.id === this._selectedShipmentId)) {
      this._selectedShipmentId = null;
    }
  }

  #backToInvoices(): void {
    this._activeInvoice = null;
    this._shipmentRows = [];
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

  #selectShipment(shipmentId: string): void {
    this._selectedShipmentId = shipmentId;
  }

  #handleSubmit(): void {
    if (!this._selectedShipmentId || !this._activeInvoice) {
      return;
    }

    const matched = this._shipmentRows.find((r) => r.shipment.id === this._selectedShipmentId);
    const label = matched?.shipment.trackingNumber || matched?.shipment.carrier || this._activeInvoice.invoiceNumber;
    this.value = {
      selectedId: this._selectedShipmentId,
      selectedSummary: label,
    };
    this.modalContext?.submit();
  }

  #handleCancel(): void {
    this.modalContext?.reject();
  }

  override render() {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloAutomate_chooseShipment", "Choose shipment")}>
        <div class="modal-body">
          ${this._activeInvoice ? this.#renderShipmentsStep() : this.#renderInvoicesStep()}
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
            ?disabled=${!this._activeInvoice || !this._selectedShipmentId}
            label=${localizeTerm(this, "merchelloAutomate_selectShipment", "Select shipment")}
            @click=${this.#handleSubmit}
          >
            ${localizeTerm(this, "merchelloAutomate_selectShipment", "Select shipment")}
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
          "merchelloAutomate_chooseInvoiceForShipmentHint",
          "Search and select an invoice to inspect its shipments.",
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
                          <uui-tag look="secondary">${inv.fulfillmentStatus}</uui-tag>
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

  #renderShipmentsStep(): unknown {
    const invoice = this._activeInvoice!;

    return html`
      <div class="parent-header">
        <div class="cell-stack">
          <span class="primary-text">${invoice.invoiceNumber}</span>
          <span class="secondary-text">${invoice.billingAddress?.name || invoice.billingAddress?.email || ""}</span>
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

      ${this._shipmentRows.length === 0
        ? html`<p class="empty-state">${localizeTerm(this, "merchelloAutomate_noShipmentsOnInvoice", "This invoice has no shipments yet.")}</p>`
        : html`
            <uui-table class="results-table">
              <uui-table-head>
                <uui-table-head-cell class="selection-cell"></uui-table-head-cell>
                <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_trackingColumn", "Tracking / Carrier")}</uui-table-head-cell>
                <uui-table-head-cell>${localizeTerm(this, "merchelloAutomate_warehouseColumn", "Warehouse")}</uui-table-head-cell>
                <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
              </uui-table-head>
              ${this._shipmentRows.map(({ shipment, warehouseName }) => {
                const isSelected = this._selectedShipmentId === shipment.id;
                const heading = shipment.trackingNumber || shipment.carrier || shipment.id;
                return html`
                  <uui-table-row selectable ?selected=${isSelected} @click=${() => this.#selectShipment(shipment.id)}>
                    <uui-table-cell class="selection-cell">
                      <uui-radio
                        aria-label=${heading}
                        .checked=${isSelected}
                        @click=${(e: Event) => e.stopPropagation()}
                        @change=${() => this.#selectShipment(shipment.id)}
                      ></uui-radio>
                    </uui-table-cell>
                    <uui-table-cell>
                      <div class="cell-stack">
                        <span class="primary-text">${heading}</span>
                        ${shipment.carrier && shipment.trackingNumber
                          ? html`<span class="secondary-text">${shipment.carrier}</span>`
                          : nothing}
                      </div>
                    </uui-table-cell>
                    <uui-table-cell>${warehouseName}</uui-table-cell>
                    <uui-table-cell>
                      <uui-tag look="secondary">${shipment.statusLabel}</uui-tag>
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

export default MerchelloShipmentPickerModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-shipment-picker-modal": MerchelloShipmentPickerModalElement;
  }
}
