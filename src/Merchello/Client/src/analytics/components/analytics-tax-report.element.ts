import {
  LitElement,
  html,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber, formatTaxRate } from "@shared/utils/formatting.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { analyticsReportStyles } from "@analytics/styles/analytics-report.styles.js";
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import type { PageChangeEventDetail } from "@shared/types/pagination.types.js";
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
  @state() private _regionCode = "";
  @state() private _taxGroupId = "";
  @state() private _taxStatus = "";
  @state() private _sortBy = "taxcollected";
  @state() private _sortDir: "asc" | "desc" = "desc";
  @state() private _page = 1;

  #isConnected = false;
  #requestId = 0;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  public getExportQuery(): {
    countryCode?: string;
    regionCode?: string;
    taxGroupId?: string;
    taxStatus?: string;
    sortBy: string;
    sortDir: string;
  } {
    return {
      countryCode: this._countryCode || undefined,
      regionCode: this._regionCode || undefined,
      taxGroupId: this._taxGroupId || undefined,
      taxStatus: this._taxStatus || undefined,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
    };
  }

  protected override willUpdate(changedProps: Map<string | number | symbol, unknown>): void {
    super.willUpdate(changedProps);
    const storeChanged = changedProps.has("reloadTrigger") && changedProps.get("reloadTrigger") !== undefined;
    if (storeChanged) {
      this._report = null;
      this._errorMessage = "";
      this._countryCode = "";
      this._regionCode = "";
      this._taxGroupId = "";
      this._taxStatus = "";
      this._page = 1;
    }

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
      regionCode: this._regionCode || undefined,
      taxGroupId: this._taxGroupId || undefined,
      taxStatus: this._taxStatus || undefined,
      sortBy: this._sortBy,
      sortDir: this._sortDir,
      page: this._page,
      pageSize: 50,
    });

    if (!this.#isConnected || requestId !== this.#requestId) return;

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
    this._regionCode = "";
    this._page = 1;
    void this._loadReport();
  }

  private _handleRegionChange(e: Event): void {
    this._regionCode = (e.target as HTMLSelectElement).value;
    this._page = 1;
    void this._loadReport();
  }

  private _handleTaxGroupChange(e: Event): void {
    this._taxGroupId = (e.target as HTMLSelectElement).value;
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

  private _hasActiveFilters(): boolean {
    return Boolean(this._countryCode || this._regionCode || this._taxGroupId || this._taxStatus);
  }

  private _handleClearFilters(): void {
    this._countryCode = "";
    this._regionCode = "";
    this._taxGroupId = "";
    this._taxStatus = "";
    this._page = 1;
    void this._loadReport();
  }

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadReport();
  }

  private _fmtCurrency(val: number): string {
    return formatCurrency(val, this.currencyCode || this._report?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  private _resolveCountryDisplayName(code: string, fallbackLabel?: string): string {
    if (fallbackLabel && fallbackLabel.toUpperCase() !== code.toUpperCase()) {
      return `${fallbackLabel} (${code})`;
    }
    try {
      const locale = getActiveBackofficeLocale(this) || "en";
      const displayNames = new Intl.DisplayNames([locale], { type: "region" });
      const resolved = displayNames.of(code.toUpperCase());
      if (resolved && resolved.toUpperCase() !== code.toUpperCase()) {
        return `${resolved} (${code})`;
      }
    } catch {
      // Fallback to ISO code if Intl.DisplayNames rejects a non-ISO token
    }
    return code;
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
    const r = this._report;
    const showValues = !this._isLoading && !this._errorMessage && !!r;

    const countryOptionEntries = r?.availableCountryOptions && r.availableCountryOptions.length > 0
      ? r.availableCountryOptions.map((o) => ({
          name: this._resolveCountryDisplayName(o.value, o.label),
          value: o.value,
          selected: this._countryCode === o.value,
        }))
      : (r?.availableCountries ?? []).map((cc) => ({
          name: this._resolveCountryDisplayName(cc),
          value: cc,
          selected: this._countryCode === cc,
        }));

    const countryOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allCountries", "All countries"), value: "", selected: !this._countryCode },
      ...countryOptionEntries,
    ];

    const regionOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allRegions", "All regions"), value: "", selected: !this._regionCode },
      ...(r?.availableRegionOptions ?? []).map((o) => ({
        name: o.label && o.label !== o.value ? `${o.label} (${o.value})` : o.value,
        value: o.value,
        selected: this._regionCode === o.value,
      })),
    ];

    const taxGroupOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allTaxGroups", "All tax groups"), value: "", selected: !this._taxGroupId },
      ...(r?.availableTaxGroupOptions ?? []).map((o) => ({
        name: o.label,
        value: o.value,
        selected: this._taxGroupId === o.value,
      })),
    ];

    const statusOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allTaxStatuses", "All statuses"), value: "", selected: !this._taxStatus },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusTaxable", "Taxable"), value: "Taxable", selected: this._taxStatus === "Taxable" },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusReverseCharge", "VAT Reverse Charge"), value: "ReverseCharge", selected: this._taxStatus === "ReverseCharge" },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusExempt", "Tax Exempt"), value: "TaxExempt", selected: this._taxStatus === "TaxExempt" },
      { name: localizeTerm(this, "merchelloAnalytics_taxStatusZeroRated", "Zero-Rated"), value: "ZeroRated", selected: this._taxStatus === "ZeroRated" },
    ];

    const totalLabel = r && r.totalPages > 1
      ? localizeTerm(this, "merchelloAnalytics_reportTotal", "Report total")
      : localizeTerm(this, "merchelloAnalytics_total", "Total");
    const clearFiltersLabel = localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters");

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_netSales", "Net sales")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalNetSales) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_taxableSales", "Taxable sales")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalTaxableSales) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_exemptReverseChargeSales", "Exempt / reverse-charge sales")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalExemptSales) : "—"}</span>
            ${showValues && r.totalReverseChargeSales > 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_reverseChargeSubtotal", "Reverse charge: %0%", this._fmtCurrency(r.totalReverseChargeSales))}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_taxCollected", "Tax collected")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalTaxCollected) : "—"}</span>
          </div>
        </div>

        <uui-box>
          <div class="toolbar">
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterCountry", "Country")}
              .options=${countryOptions}
              @change=${this._handleCountryChange}>
            </uui-select>
            ${regionOptions.length > 1
              ? html`
                  <uui-select
                    class="toolbar-select"
                    label=${localizeTerm(this, "merchelloAnalytics_filterRegion", "Region")}
                    .options=${regionOptions}
                    @change=${this._handleRegionChange}>
                  </uui-select>
                `
              : ""}
            ${taxGroupOptions.length > 1
              ? html`
                  <uui-select
                    class="toolbar-select"
                    label=${localizeTerm(this, "merchelloAnalytics_filterTaxGroup", "Tax group")}
                    .options=${taxGroupOptions}
                    @change=${this._handleTaxGroupChange}>
                  </uui-select>
                `
              : ""}
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterTaxStatus", "Tax status")}
              .options=${statusOptions}
              @change=${this._handleStatusChange}>
            </uui-select>
          </div>

          ${this._errorMessage
            ? html`
                <div class="state-box" role="alert">
                  <p>${this._errorMessage}</p>
                  <uui-button look="secondary" @click=${() => this._loadReport()} label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}>
                    ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  </uui-button>
                </div>
              `
            : this._isLoading
              ? html`<div class="state-box"><uui-loader></uui-loader></div>`
              : !r || r.items.length === 0
                ? this._hasActiveFilters()
                  ? html`
                      <merchello-empty-state
                        icon="icon-search"
                        headline=${localizeTerm(this, "merchelloAnalytics_noMatchingResults", "No results match these filters")}
                        message=${localizeTerm(this, "merchelloAnalytics_noMatchingResultsMessage", "Try adjusting or clearing your filters to view report data.")}>
                        <uui-button slot="actions" look="secondary" @click=${this._handleClearFilters} label=${clearFiltersLabel}>
                          ${clearFiltersLabel}
                        </uui-button>
                      </merchello-empty-state>
                    `
                  : html`
                      <merchello-empty-state
                        icon="icon-bill"
                        headline=${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}>
                      </merchello-empty-state>
                    `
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
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colGrossTotal", "Gross total")}</uui-table-head-cell>
                        </uui-table-head>
                        ${r.items.map(
                          (row) => html`
                            <uui-table-row>
                              <uui-table-cell>
                                <div class="primary-text">${row.countryName} (${row.countryCode})</div>
                                ${row.regionName ? html`<div class="secondary-text">${row.regionName}</div>` : ""}
                              </uui-table-cell>
                              <uui-table-cell>${row.taxGroupName}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatTaxRate(row.taxRate, 2)}%</uui-table-cell>
                              <uui-table-cell>${this._renderStatusBadge(row)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.invoiceCount)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.netSales)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.taxableSales)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.exemptSales)}</uui-table-cell>
                              <uui-table-cell class="numeric-col primary-text">${this._fmtCurrency(row.taxCollected)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.grossTotal)}</uui-table-cell>
                            </uui-table-row>
                          `
                        )}
                        <uui-table-row class="totals-row">
                          <uui-table-cell>${totalLabel}</uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(r.totalInvoiceCount)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalNetSales)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalTaxableSales)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalExemptSales)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalTaxCollected)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalNetSales + r.totalTaxCollected)}</uui-table-cell>
                        </uui-table-row>
                      </uui-table>
                    </div>

                    ${r.totalPages > 1
                      ? html`
                          <merchello-pagination
                            .state=${{
                              page: r.page,
                              pageSize: r.pageSize,
                              totalItems: r.totalItems,
                              totalPages: r.totalPages,
                            }}
                            ?disabled=${this._isLoading}
                            @page-change=${this._handlePageChange}>
                          </merchello-pagination>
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
