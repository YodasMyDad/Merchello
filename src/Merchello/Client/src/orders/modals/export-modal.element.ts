import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { MerchelloApi } from "@api/merchello-api.js";
import { generateCsv, downloadCsv, formatDateForCsv, type CsvColumn } from "@shared/utils/index.js";
import { formatLocalDateInput, getCurrencyDecimalPlaces } from "@shared/utils/formatting.js";
import type { OrderExportItemDto } from "@orders/types/order.types.js";
import type { ExportModalData, ExportModalValue } from "@orders/modals/export-modal.token.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

const EXPORT_FORM_ID = "merchello-export-orders-form";

type ExportRangePreset = "last7" | "last30" | "last90" | "thisMonth" | "custom";

@customElement("merchello-export-modal")
export class MerchelloExportModalElement extends UmbModalBaseElement<
  ExportModalData,
  ExportModalValue
> {
  @state() private _fromDate: string = "";
  @state() private _toDate: string = "";
  @state() private _activePreset: ExportRangePreset = "last30";
  @state() private _isExporting: boolean = false;
  @state() private _errorMessage: string | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this._applyPreset("last30");
  }

  private _applyPreset(preset: Exclude<ExportRangePreset, "custom">): void {
    const today = new Date();
    const start = new Date(today.getFullYear(), today.getMonth(), today.getDate());

    if (preset === "last7") {
      start.setDate(start.getDate() - 7);
    } else if (preset === "last30") {
      start.setDate(start.getDate() - 30);
    } else if (preset === "last90") {
      start.setDate(start.getDate() - 90);
    } else if (preset === "thisMonth") {
      start.setDate(1);
    }

    this._activePreset = preset;
    this._fromDate = formatLocalDateInput(start);
    this._toDate = formatLocalDateInput(today);
    this._errorMessage = null;
  }

  private _formatCsvAmount(value: number | null | undefined, currencyCode?: string): string {
    if (value == null || !Number.isFinite(value)) {
      return "";
    }
    const decimals = getCurrencyDecimalPlaces(currencyCode);
    return new Intl.NumberFormat("en-US", {
      minimumFractionDigits: decimals,
      maximumFractionDigits: decimals,
      useGrouping: false,
    }).format(value);
  }

  private async _handleExport(): Promise<void> {
    if (this._isExporting) return;

    // Validate dates
    if (!this._fromDate || !this._toDate) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_selectFromAndToDatesError",
        "Please select both from and to dates",
      );
      return;
    }

    const fromDate = new Date(this._fromDate);
    const toDate = new Date(this._toDate);

    if (fromDate > toDate) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_fromBeforeToError",
        "From date must be before or equal to To date",
      );
      return;
    }

    this._isExporting = true;
    this._errorMessage = null;

    const { data, error } = await MerchelloApi.exportOrders({
      fromDate: this._fromDate,
      toDate: this._toDate,
    });

    if (!this.isConnected) return;

    if (error) {
      this._errorMessage = error.message;
      this._isExporting = false;
      return;
    }

    if (!data || data.length === 0) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloOrders_noOrdersInDateRangeError",
        "No orders found in the selected date range",
      );
      this._isExporting = false;
      return;
    }

    // Define CSV columns (both invoice/presentment currency and store currency for multi-currency accounting)
    const columns: CsvColumn<OrderExportItemDto>[] = [
      { header: "Inv #", accessor: (item) => item.invoiceNumber },
      { header: "Inv Date", accessor: (item) => formatDateForCsv(item.invoiceDate) },
      { header: "Payment Status", accessor: (item) => item.paymentStatus },
      { header: "Billing Name", accessor: (item) => item.billingName },
      { header: "Currency", accessor: (item) => item.currencyCode },
      { header: "Product Sub Total", accessor: (item) => this._formatCsvAmount(item.subTotal, item.currencyCode) },
      { header: "Tax", accessor: (item) => this._formatCsvAmount(item.tax, item.currencyCode) },
      { header: "Shipping", accessor: (item) => this._formatCsvAmount(item.shipping, item.currencyCode) },
      { header: "Total", accessor: (item) => this._formatCsvAmount(item.total, item.currencyCode) },
      { header: "Store Currency", accessor: (item) => item.storeCurrencyCode },
      {
        header: "Product Sub Total (Store)",
        accessor: (item) =>
          this._formatCsvAmount(
            item.subTotalInStoreCurrency ?? (item.currencyCode === item.storeCurrencyCode ? item.subTotal : null),
            item.storeCurrencyCode
          ),
      },
      {
        header: "Tax (Store)",
        accessor: (item) =>
          this._formatCsvAmount(
            item.taxInStoreCurrency ?? (item.currencyCode === item.storeCurrencyCode ? item.tax : null),
            item.storeCurrencyCode
          ),
      },
      {
        header: "Shipping (Store)",
        accessor: (item) =>
          this._formatCsvAmount(
            item.shippingInStoreCurrency ?? (item.currencyCode === item.storeCurrencyCode ? item.shipping : null),
            item.storeCurrencyCode
          ),
      },
      {
        header: "Total (Store)",
        accessor: (item) =>
          this._formatCsvAmount(
            item.totalInStoreCurrency ?? (item.currencyCode === item.storeCurrencyCode ? item.total : null),
            item.storeCurrencyCode
          ),
      },
      // Added later than the columns above, so at the end: bookkeeping imports can go by position
      { header: "Discount", accessor: (item) => this._formatCsvAmount(item.discount, item.currencyCode) },
      { header: "Payment Fee", accessor: (item) => this._formatCsvAmount(item.paymentFee, item.currencyCode) },
      { header: "Tax Included", accessor: (item) => (item.pricesIncludeTax ? "Yes" : "No") },
      {
        header: "Discount (Store)",
        accessor: (item) =>
          this._formatCsvAmount(
            item.discountInStoreCurrency ?? (item.currencyCode === item.storeCurrencyCode ? item.discount : null),
            item.storeCurrencyCode
          ),
      },
      {
        header: "Payment Fee (Store)",
        accessor: (item) =>
          this._formatCsvAmount(
            item.paymentFeeInStoreCurrency ?? (item.currencyCode === item.storeCurrencyCode ? item.paymentFee : null),
            item.storeCurrencyCode
          ),
      },
      {
        header: "Adjustments After Tax",
        accessor: (item) => this._formatCsvAmount(item.adjustmentsAfterTax, item.currencyCode),
      },
      {
        header: "Adjustments After Tax (Store)",
        // No amount in the store currency although there is an adjustment: not known, so not 0
        accessor: (item) =>
          this._formatCsvAmount(
            item.adjustmentsAfterTaxInStoreCurrency ??
              (item.currencyCode === item.storeCurrencyCode || item.adjustmentsAfterTax === 0
                ? item.adjustmentsAfterTax
                : null),
            item.storeCurrencyCode
          ),
      },
    ];

    // Generate and download CSV
    const csvContent = generateCsv(data, columns);
    const filename = `orders-export-${this._fromDate}-to-${this._toDate}.csv`;
    downloadCsv(csvContent, filename);

    this._isExporting = false;
    this.value = { exported: true, count: data.length };
    this.modalContext?.submit();
  }

  private async _handleFormSubmit(e: SubmitEvent): Promise<void> {
    e.preventDefault();
    await this._handleExport();
  }

  private _handleCancel(): void {
    this.modalContext?.reject();
  }

  private _renderPresetButton(preset: Exclude<ExportRangePreset, "custom">, label: string): unknown {
    const isActive = this._activePreset === preset;
    return html`
      <uui-button
        type="button"
        compact
        look=${isActive ? "primary" : "secondary"}
        label=${label}
        ?disabled=${this._isExporting}
        @click=${() => this._applyPreset(preset)}
      >
        ${label}
      </uui-button>
    `;
  }

  override render() {
    const cancelLabel = localizeTerm(this, "merchelloCommon_cancel", "Cancel");
    const exportToCsvLabel = localizeTerm(this, "merchelloOrders_exportToCsv", "Export to CSV");

    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloOrders_exportOrdersHeadline", "Export Orders")}>
        <uui-form>
          <form id=${EXPORT_FORM_ID} @submit=${this._handleFormSubmit}>
            <div id="main">
              ${this._errorMessage
                ? html`
                    <div class="error-message" role="alert">
                      <uui-icon name="icon-alert"></uui-icon>
                      <span>${this._errorMessage}</span>
                    </div>
                  `
                : nothing}

              <p class="description">
                ${localizeTerm(
                  this,
                  "merchelloOrders_exportDescription",
                  "Export orders within a date range to CSV format. The export includes invoice number, date (YYYY-MM-DD), payment status, billing name, currency, subtotal, tax, shipping, and total in both invoice and store currencies.",
                )}
              </p>

              <uui-box>
                <div class="presets">
                  <span class="presets-label">${localizeTerm(this, "merchelloOrders_quickRange", "Quick range")}</span>
                  <div class="presets-buttons">
                    ${this._renderPresetButton("last7", localizeTerm(this, "merchelloOrders_presetLast7Days", "Last 7 days"))}
                    ${this._renderPresetButton("last30", localizeTerm(this, "merchelloOrders_presetLast30Days", "Last 30 days"))}
                    ${this._renderPresetButton("last90", localizeTerm(this, "merchelloOrders_presetLast90Days", "Last 90 days"))}
                    ${this._renderPresetButton("thisMonth", localizeTerm(this, "merchelloOrders_presetThisMonth", "This month"))}
                  </div>
                </div>

                <div class="form-field">
                  <label for="fromDate">${localizeTerm(this, "merchelloOrders_fromDateRequired", "From Date *")}</label>
                  <uui-input
                    id="fromDate"
                    type="date"
                    label=${localizeTerm(this, "merchelloOrders_fromDateLabel", "From date")}
                    .value=${this._fromDate}
                    required
                    @input=${(e: Event) => {
                      this._fromDate = (e.target as HTMLInputElement).value;
                      this._activePreset = "custom";
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </div>

                <div class="form-field">
                  <label for="toDate">${localizeTerm(this, "merchelloOrders_toDateRequired", "To Date *")}</label>
                  <uui-input
                    id="toDate"
                    type="date"
                    label=${localizeTerm(this, "merchelloOrders_toDateLabel", "To date")}
                    .value=${this._toDate}
                    required
                    @input=${(e: Event) => {
                      this._toDate = (e.target as HTMLInputElement).value;
                      this._activePreset = "custom";
                      this._errorMessage = null;
                    }}
                  ></uui-input>
                </div>
              </uui-box>
            </div>
          </form>
        </uui-form>

        <div slot="actions">
          <uui-button
            label=${cancelLabel}
            look="secondary"
            @click=${this._handleCancel}
            ?disabled=${this._isExporting}
          >
            ${cancelLabel}
          </uui-button>
          <uui-button
            type="submit"
            form=${EXPORT_FORM_ID}
            label=${exportToCsvLabel}
            look="primary"
            color="positive"
            ?disabled=${this._isExporting || !this._fromDate || !this._toDate}
          >
            ${this._isExporting ? html`<uui-loader-circle></uui-loader-circle>` : nothing}
            ${this._isExporting
              ? localizeTerm(this, "merchelloOrders_exporting", "Exporting...")
              : exportToCsvLabel}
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

    .description {
      margin: 0 0 var(--uui-size-space-4);
      color: var(--uui-color-text-alt);
      font-size: 0.875rem;
      line-height: 1.5;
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

    .presets {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-4);
    }

    .presets-label {
      font-size: 0.75rem;
      font-weight: 600;
      text-transform: uppercase;
      letter-spacing: 0.04em;
      color: var(--uui-color-text-alt);
    }

    .presets-buttons {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .form-field {
      margin-bottom: var(--uui-size-space-4);
    }

    .form-field:last-child {
      margin-bottom: 0;
    }

    .form-field label {
      display: block;
      font-weight: 600;
      margin-bottom: var(--uui-size-space-1);
    }

    uui-input {
      width: 100%;
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }

    uui-button uui-loader-circle {
      margin-inline-end: var(--uui-size-space-2);
    }
  `,
  ];
}

export default MerchelloExportModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-export-modal": MerchelloExportModalElement;
  }
}

