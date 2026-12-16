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
import type {
  ProductPerformanceGroupBy,
  ProductPerformanceReportDto,
} from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-product-report")
export class MerchelloAnalyticsProductReportElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) startDate = "";
  @property({ type: String }) endDate = "";
  @property({ type: String }) currencyCode = "";
  @property({ type: String }) currencySymbol = "";
  @property({ type: Number }) reloadTrigger = 0;

  @state() private _report: ProductPerformanceReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage = "";
  @state() private _groupBy: ProductPerformanceGroupBy = "Sku";
  @state() private _search = "";
  @state() private _sortBy = "netrevenue";
  @state() private _sortDir: "asc" | "desc" = "desc";
  @state() private _page = 1;

  #requestId = 0;
  #searchTimer?: number;

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this.#searchTimer) window.clearTimeout(this.#searchTimer);
  }

  public getExportQuery(): { groupBy: ProductPerformanceGroupBy; search?: string; sortBy: string; sortDir: string } {
    return {
      groupBy: this._groupBy,
      search: this._search.trim() || undefined,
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

    const { data, error } = await MerchelloApi.getProductPerformanceReport({
      startDate: this.startDate,
      endDate: this.endDate,
      groupBy: this._groupBy,
      search: this._search.trim() || undefined,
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

  private _handleGroupBy(groupBy: ProductPerformanceGroupBy): void {
    if (this._groupBy === groupBy) return;
    this._groupBy = groupBy;
    this._page = 1;
    void this._loadReport();
  }

  private _handleSearchInput(e: Event): void {
    this._search = (e.target as HTMLInputElement).value;
    if (this.#searchTimer) window.clearTimeout(this.#searchTimer);
    this.#searchTimer = window.setTimeout(() => {
      this._page = 1;
      void this._loadReport();
    }, 300);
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
    const groupButtons: Array<[ProductPerformanceGroupBy, string, string]> = [
      ["Sku", "merchelloAnalytics_groupBySku", "By SKU"],
      ["Product", "merchelloAnalytics_groupByProduct", "By product"],
      ["Collection", "merchelloAnalytics_groupByCollection", "By collection"],
      ["Vendor", "merchelloAnalytics_groupByVendor", "By vendor"],
    ];

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_colUnitsSold", "Units sold")}</span>
            <span class="summary-value">${r ? formatNumber(r.totalUnitsSold) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_colNetRevenue", "Net revenue")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalNetRevenue) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_grossProfit", "Gross profit")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalGrossProfit) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_grossProfitMargin", "Gross profit margin")}</span>
            <span class="summary-value">${r ? `${formatNumber(r.overallGrossMarginPercent, 1)}%` : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_colReturnRate", "Return rate")}</span>
            <span class="summary-value">${r ? `${formatNumber(r.overallReturnRatePercent, 1)}%` : "—"}</span>
          </div>
        </div>

        <uui-box>
          <div class="toolbar" style="margin-bottom: var(--uui-size-space-4);">
            <div class="segmented-buttons">
              ${groupButtons.map(([val, key, fallback]) => {
                const label = localizeTerm(this, key, fallback);
                return html`
                  <uui-button
                    look=${this._groupBy === val ? "primary" : "secondary"}
                    compact
                    @click=${() => this._handleGroupBy(val)}
                    label=${label}>
                    ${label}
                  </uui-button>
                `;
              })}
            </div>

            <uui-input
              class="toolbar-search"
              type="search"
              .value=${this._search}
              @input=${this._handleSearchInput}
              placeholder=${localizeTerm(this, "merchelloAnalytics_searchProductsPlaceholder", "Filter by name, SKU, or vendor...")}
              label=${localizeTerm(this, "merchelloAnalytics_searchProductsLabel", "Filter products")}>
            </uui-input>
          </div>

          ${this._isLoading
            ? html`<div class="state-box"><uui-loader></uui-loader></div>`
            : !r || r.items.length === 0
              ? html`<div class="state-box">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
              : html`
                  <div class="table-container">
                    <uui-table class="merchello-table">
                      <uui-table-head>
                        ${this._renderSortHeader("label", localizeTerm(this, "merchelloAnalytics_colItem", "Item"))}
                        ${this._renderSortHeader("unitssold", localizeTerm(this, "merchelloAnalytics_colUnitsSold", "Units sold"), true)}
                        ${this._renderSortHeader("orders", localizeTerm(this, "merchello_orders", "Orders"), true)}
                        ${this._renderSortHeader("grossrevenue", localizeTerm(this, "merchelloAnalytics_colGrossRevenue", "Gross"), true)}
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchello_discounts", "Discounts")}</uui-table-head-cell>
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_returns", "Returns")}</uui-table-head-cell>
                        ${this._renderSortHeader("netrevenue", localizeTerm(this, "merchelloAnalytics_colNetRevenue", "Net revenue"), true)}
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colCogs", "COGS")}</uui-table-head-cell>
                        ${this._renderSortHeader("grossprofit", localizeTerm(this, "merchelloAnalytics_grossProfit", "Gross profit"), true)}
                        ${this._renderSortHeader("margin", localizeTerm(this, "merchelloAnalytics_colMargin", "Margin"), true)}
                        ${this._renderSortHeader("returnrate", localizeTerm(this, "merchelloAnalytics_colReturnRate", "Return rate"), true)}
                      </uui-table-head>
                      ${r.items.map(
                        (row) => html`
                          <uui-table-row>
                            <uui-table-cell>
                              <div class="primary-text">${row.label}</div>
                              ${this._groupBy === "Sku"
                                ? html`<div class="secondary-text">${row.groupKey}${row.secondaryLabel ? ` · ${row.secondaryLabel}` : ""}${row.vendor ? ` · ${row.vendor}` : ""}</div>`
                                : row.vendor && this._groupBy === "Product"
                                  ? html`<div class="secondary-text">${row.vendor}</div>`
                                  : ""}
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(row.unitsSold)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(row.orderCount)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(row.grossRevenue)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${row.discounts > 0 ? `-${this._fmtCurrency(row.discounts)}` : this._fmtCurrency(0)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${row.returnsAmount > 0 ? `-${this._fmtCurrency(row.returnsAmount)}` : this._fmtCurrency(0)}</uui-table-cell>
                            <uui-table-cell class="numeric-col primary-text">${this._fmtCurrency(row.netRevenue)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(row.totalCost)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(row.grossProfit)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(row.grossMarginPercent, 1)}%</uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              ${formatNumber(row.returnRatePercent, 1)}%
                              ${row.unitsReturned > 0 ? html`<span class="secondary-text"> (${formatNumber(row.unitsReturned)})</span>` : ""}
                            </uui-table-cell>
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
    "merchello-analytics-product-report": MerchelloAnalyticsProductReportElement;
  }
}
