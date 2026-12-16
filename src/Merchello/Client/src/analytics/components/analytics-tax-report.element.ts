import {
  LitElement,
  html,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { analyticsReportStyles } from "@analytics/styles/analytics-report.styles.js";
import type { TaxLiabilityReportDto, TaxLiabilityRowDto } from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-tax-report")
export class MerchelloAnalyticsTaxReportElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) startDate = "";
  @property({ type: String }) endDate = "";
  @property({ type: String }) currencyCode = "";
  @property({ type: String }) currencySymbol = "";
  @property({ type: Number }) reloadTrigger = 0;

  @state() private _report: TaxLiabilityReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage = "";
  @state() private _countryCode = "";
  @state() private _taxStatus = "";
  @state() private _sortBy = "taxcollected";
  @state() private _sortDir: "asc" | "desc" = "desc";
  @state() private _page = 1;

  #requestId = 0;

  public getExportQuery(): { countryCode?: string; taxStatus?: string; sortBy: string; sortDir: string } {
    return {
      countryCode: this._countryCode || undefined,
      taxStatus: this._taxStatus || undefined,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
    };
  }

  protected override updated(changedProps: Map<string | number | symbol, unknown>): void {
    super.updated(changedProps);
    if (changedProps.has("startDate") || changedProps.has("endDate") || changedProps.has("reloadTrigger")) {
      if (this.startDate && this.endDate) {
        this._page = 1;
        void this._loadReport();
      }
    }
  }

  private async _loadReport(): Promise<void> {
    const requestId = ++this.#requestId;
    this._isLoading = true;
    this._errorMessage = "";

    const { data, error } = await MerchelloApi.getTaxLiabilityReport({
      startDate: this.startDate,
      endDate: this.endDate,
      countryCode: this._countryCode || undefined,
      taxStatus: this._taxStatus || undefined,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
      page: this._page,
      pageSize: 50,
    });

    if (requestId !== this.#requestId) return;

    if (error) {
      this._errorMessage = error.message;
      this._isLoading = false;
      return;
    }

    this._report = data ?? null;
    this._isLoading = false;
  }

  private _handleCountryChange(e: Event): void {
    this._countryCode = (e.target as HTMLSelectElement).value;
    this._page = 1;
    void this._loadReport();
  }

  private _handleStatusChange(e: Event): void {
    this._taxStatus = (e.target as HTMLSelectElement).value;
    this._page = 1;
    void this._loadReport();
  }

  private _handleSort(col: string): void {
    if (this._sortBy === col) {
      this._sortDir = this._sortDir === "desc" ? "asc" : "desc";
    } else {
      this._sortBy = col;
      this._sortDir = "desc";
    }
    this._page = 1;
    void this._loadReport();
  }

  private _fmtCurrency(val: number): string {
    return formatCurrency(val, this.currencyCode || this._report?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  private _renderSortHeader(col: string, label: string, numeric = false): unknown {
    const isActive = this._sortBy === col;
    const ariaSort = isActive ? (this._sortDir === "asc" ? "ascending" : "descending") : "none";
    return html`
      <uui-table-head-cell class=${numeric ? "numeric-col" : ""} aria-sort=${ariaSort}>
        <button type="button" class="sort-btn" @click=${() => this._handleSort(col)}>
          <span>${label}</span>
          ${isActive ? html`<span class="sort-indicator">${this._sortDir === "asc" ? "▲" : "▼"}</span>` : ""}
        </button>
      </uui-table-head-cell>
    `;
  }

  private _renderStatusBadge(row: TaxLiabilityRowDto): unknown {
    switch (row.taxStatus) {
      case "ReverseCharge":
        return html`<span class="status-pill info">${localizeTerm(this, "merchelloAnalytics_taxStatusReverseCharge", "VAT Reverse Charge")}</span>`;
      case "TaxExempt":
        return html`<span class="status-pill warning">${localizeTerm(this, "merchelloAnalytics_taxStatusExempt", "Tax Exempt")}</span>`;
      case "ZeroRated":
        return html`<span class="status-pill neutral">${localizeTerm(this, "merchelloAnalytics_taxStatusZeroRated", "Zero-Rated")}</span>`;
      default:
        return html`<span class="status-pill positive">${localizeTerm(this, "merchelloAnalytics_taxStatusTaxable", "Taxable")}</span>`;
    }
  }

  override render() {
    if (this._errorMessage) {
      return html`
        <uui-box role="alert">
          <div class="state-box">
            <p>${this._errorMessage}</p>
            <uui-button look="secondary" @click=${() => this._loadReport()} label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}>
              ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
            </uui-button>
          </div>
        </uui-box>
      `;
    }

    const r = this._report;
    const countryOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allCountries", "All countries"), value: "", selected: !this._countryCode },
      ...(r?.availableCountries ?? []).map((cc) => ({ name: cc, value: cc, selected: this._countryCode === cc })),
    ];

    const statusOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allTaxStatuses", "All statuses"), value: "", selected: !this._taxStatus },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusTaxable", "Taxable"), value: "Taxable", selected: this._taxStatus === "Taxable" },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusReverseCharge", "VAT Reverse Charge"), value: "ReverseCharge", selected: this._taxStatus === "ReverseCharge" },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusExempt", "Tax Exempt"), value: "TaxExempt", selected: this._taxStatus === "TaxExempt" },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusZeroRated", "Zero-Rated"), value: "ZeroRated", selected: this._taxStatus === "ZeroRated" },
    ];

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_netSales", "Net sales")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalNetSales) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_taxableSales", "Taxable sales")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalTaxableSales) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_exemptReverseChargeSales", "Exempt / reverse-charge sales")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalExemptSales) : "—"}</span>
            ${r && r.totalReverseChargeSales > 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_reverseChargeSubtotal", "Reverse charge: %0%", this._fmtCurrency(r.totalReverseChargeSales))}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_taxCollected", "Tax collected")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalTaxCollected) : "—"}</span>
          </div>
        </div>

        <uui-box>
          <div class="toolbar" style="margin-bottom: var(--uui-size-space-4);">
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterCountry", "Country")}
              .options=${countryOptions}
              @change=${this._handleCountryChange}>
            </uui-select>
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterTaxStatus", "Tax status")}
              .options=${statusOptions}
              @change=${this._handleStatusChange}>
            </uui-select>
          </div>

          ${this._isLoading
            ? html`<div class="state-box"><uui-loader></uui-loader></div>`
            : !r || r.items.length === 0
              ? html`<div class="state-box">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
              : html`
                  <div class="table-container">
                    <uui-table class="merchello-table">
                      <uui-table-head>
                        ${this._renderSortHeader("country", localizeTerm(this, "merchelloAnalytics_colJurisdiction", "Country / Region"))}
                        ${this._renderSortHeader("taxgroup", localizeTerm(this, "merchelloAnalytics_colTaxGroup", "Tax group"))}
                        ${this._renderSortHeader("rate", localizeTerm(this, "merchelloAnalytics_colRate", "Rate"), true)}
                        <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colTaxStatus", "Status")}</uui-table-head-cell>
                        ${this._renderSortHeader("invoices", localizeTerm(this, "merchelloAnalytics_colInvoices", "Invoices"), true)}
                        ${this._renderSortHeader("netsales", localizeTerm(this, "merchelloAnalytics_netSales", "Net sales"), true)}
                        ${this._renderSortHeader("taxablesales", localizeTerm(this, "merchelloAnalytics_taxableSales", "Taxable"), true)}
                        ${this._renderSortHeader("exemptsales", localizeTerm(this, "merchelloAnalytics_exemptSales", "Exempt"), true)}
                        ${this._renderSortHeader("taxcollected", localizeTerm(this, "merchelloAnalytics_taxCollected", "Tax collected"), true)}
                      </uui-table-head>
                      ${r.items.map(
                        (row) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <div class="primary-text">${row.countryName} (${row.countryCode})</div>
                              ${row.regionName ? html`<div class="secondary-text">${row.regionName}</div>` : ""}
                            </uui-table-cell>
                            <uui-table-cell>${row.taxGroupName}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(row.taxRate, 2)}%</uui-table-cell>
                            <uui-table-cell>${this._renderStatusBadge(row)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(row.invoiceCount)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(row.netSales)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(row.taxableSales)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(row.exemptSales)}</uui-table-cell>
                            <uui-table-cell class="numeric-col primary-text">${this._fmtCurrency(row.taxCollected)}</uui-table-cell>
                          </uui-table-row>
                        `
                      )}
                    </uui-table>
                  </div>

                  ${r.totalPages > 1
                    ? html`
                        <div class="pagination-bar">
                          <span>${localizeTerm(this, "merchelloAnalytics_pageSummary", "Page %0% of %1% (%2% rows)", String(r.page), String(r.totalPages), formatNumber(r.totalItems))}</span>
                          <div class="pagination-buttons">
                            <uui-button look="secondary" compact ?disabled=${r.page <= 1} @click=${() => { this._page = r.page - 1; void this._loadReport(); }} label=${localizeTerm(this, "merchelloCommon_previous", "Previous")}>
                              ${localizeTerm(this, "merchelloCommon_previous", "Previous")}
                            </uui-button>
                            <uui-button look="secondary" compact ?disabled=${r.page >= r.totalPages} @click=${() => { this._page = r.page + 1; void this._loadReport(); }} label=${localizeTerm(this, "merchelloCommon_next", "Next")}>
                              ${localizeTerm(this, "merchelloCommon_next", "Next")}
                            </uui-button>
                          </div>
                        </div>
                      `
                    : ""}
                `}
        </uui-box>
      </div>
    `;
  }

  static override styles = [merchelloTableStyles, analyticsReportStyles];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-tax-report": MerchelloAnalyticsTaxReportElement;
  }
}
