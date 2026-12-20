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
import "@shared/components/pagination.element.js";
import "@shared/components/merchello-empty-state.element.js";
import type { PageChangeEventDetail } from "@shared/types/pagination.types.js";
import type {
  DimensionalSalesReportDto,
  SalesDimension,
} from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-dimension-report")
export class MerchelloAnalyticsDimensionReportElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) startDate = "";
  @property({ type: String }) endDate = "";
  @property({ type: String }) currencyCode = "";
  @property({ type: String }) currencySymbol = "";
  @property({ type: Number }) reloadTrigger = 0;

  @state() private _report: DimensionalSalesReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage = "";
  @state() private _dimension: SalesDimension = "Channel";
  @state() private _sortBy = "totalsales";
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

  public getExportQuery(): { dimension: SalesDimension; sortBy: string; sortDir: string } {
    return {
      dimension: this._dimension,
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

    const { data, error } = await MerchelloApi.getDimensionalSalesReport({
      startDate: this.startDate,
      endDate: this.endDate,
      dimension: this._dimension,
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

  private _handleDimensionSelect(dimension: SalesDimension): void {
    if (this._dimension === dimension) return;
    this._dimension = dimension;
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

  private _handlePageChange(e: CustomEvent<PageChangeEventDetail>): void {
    this._page = e.detail.page;
    void this._loadReport();
  }

  private _fmtCurrency(val: number, overrideCurrency?: string): string {
    return formatCurrency(
      val,
      overrideCurrency || this.currencyCode || this._report?.currencyCode || undefined,
      overrideCurrency ? undefined : this.currencySymbol || undefined
    );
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
    const r = this._report;
    const showValues = !this._isLoading && !this._errorMessage && !!r;
    const commerceDimensions: Array<[SalesDimension, string, string]> = [
      ["Channel", "merchelloAnalytics_dimChannel", "Channel"],
      ["Store", "merchelloAnalytics_dimStore", "Store"],
      ["Market", "merchelloAnalytics_dimMarket", "Market"],
      ["Country", "merchelloAnalytics_dimCountry", "Country"],
      ["Currency", "merchelloAnalytics_dimCurrency", "Currency"],
      ["PaymentProvider", "merchelloAnalytics_dimPaymentProvider", "Payment provider"],
      ["DiscountCode", "merchelloAnalytics_dimDiscountCode", "Discount code"],
      ["Vendor", "merchelloAnalytics_dimVendor", "Vendor"],
    ];
    const attributionDimensions: Array<[SalesDimension, string, string]> = [
      ["UtmSource", "merchelloAnalytics_dimUtmSource", "UTM Source"],
      ["UtmSourceMedium", "merchelloAnalytics_dimSourceMedium", "Source / Medium"],
      ["UtmCampaign", "merchelloAnalytics_dimUtmCampaign", "Campaign"],
      ["Referrer", "merchelloAnalytics_dimReferrer", "Referrer"],
    ];
    const dimensions = [...commerceDimensions, ...attributionDimensions];
    const commerceGroupLabel = localizeTerm(this, "merchelloAnalytics_dimGroupCommerce", "Commerce");
    const attributionGroupLabel = localizeTerm(this, "merchelloAnalytics_dimGroupAttribution", "Marketing Attribution");

    const isCurrencyDim = this._dimension === "Currency";
    const isVendorDim = this._dimension === "Vendor";
    const totalLabel = r && r.totalPages > 1
      ? localizeTerm(this, "merchelloAnalytics_reportTotal", "Report total")
      : localizeTerm(this, "merchelloAnalytics_total", "Total");

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchello_orders", "Orders")}</span>
            <span class="summary-value">${showValues ? formatNumber(r.totalOrders) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_grossSales", "Gross sales")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalGrossSales) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchello_discounts", "Discounts")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalDiscounts > 0 ? -Math.abs(r.totalDiscounts) : 0) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_returns", "Returns")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalReturns > 0 ? -Math.abs(r.totalReturns) : 0) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_netSales", "Net sales")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalNetSales) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_totalSales", "Total sales")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalSales) : "—"}</span>
          </div>
        </div>

        <uui-box>
          <div class="toolbar">
            <div class="dimension-groups">
              <div class="dimension-group" role="group" aria-label=${commerceGroupLabel}>
                <span class="dimension-group-label">${commerceGroupLabel}</span>
                <div class="segmented-buttons">
                  ${commerceDimensions.map(([dim, key, fallback]) => {
                    const label = localizeTerm(this, key, fallback);
                    return html`
                      <uui-button
                        look=${this._dimension === dim ? "primary" : "secondary"}
                        compact
                        aria-pressed=${this._dimension === dim ? "true" : "false"}
                        @click=${() => this._handleDimensionSelect(dim)}
                        label=${label}>
                        ${label}
                      </uui-button>
                    `;
                  })}
                </div>
              </div>
              <div class="dimension-group" role="group" aria-label=${attributionGroupLabel}>
                <span class="dimension-group-label">${attributionGroupLabel}</span>
                <div class="segmented-buttons">
                  ${attributionDimensions.map(([dim, key, fallback]) => {
                    const label = localizeTerm(this, key, fallback);
                    return html`
                      <uui-button
                        look=${this._dimension === dim ? "primary" : "secondary"}
                        compact
                        aria-pressed=${this._dimension === dim ? "true" : "false"}
                        @click=${() => this._handleDimensionSelect(dim)}
                        label=${label}>
                        ${label}
                      </uui-button>
                    `;
                  })}
                </div>
              </div>
            </div>
          </div>

          ${isVendorDim
            ? html`
                <div class="info-hint">
                  <uui-icon name="icon-info"></uui-icon>
                  <span>${localizeTerm(this, "merchelloAnalytics_vendorNote", "Vendor totals reflect product-level net revenue; order-level shipping and taxes are excluded.")}</span>
                </div>
              `
            : ""}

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
                ? html`
                    <merchello-empty-state
                      icon="icon-chart"
                      headline=${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}>
                    </merchello-empty-state>
                  `
                : html`
                    <div class="table-container">
                      <uui-table class="merchello-table">
                        <uui-table-head>
                          ${(() => {
                            const activeDimEntry = dimensions.find(([dim]) => dim === this._dimension);
                            const activeDimLabel = activeDimEntry
                              ? localizeTerm(this, activeDimEntry[1], activeDimEntry[2])
                              : localizeTerm(this, "merchelloAnalytics_colSegment", "Segment");
                            return this._renderSortHeader("label", activeDimLabel);
                          })()}
                          ${this._renderSortHeader("orders", localizeTerm(this, "merchello_orders", "Orders"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colUnits", "Units")}</uui-table-head-cell>
                          ${this._renderSortHeader("grosssales", localizeTerm(this, "merchelloAnalytics_grossSales", "Gross sales"), true)}
                          ${this._renderSortHeader("discounts", localizeTerm(this, "merchello_discounts", "Discounts"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_returns", "Returns")}</uui-table-head-cell>
                          ${this._renderSortHeader("netsales", localizeTerm(this, "merchelloAnalytics_netSales", "Net sales"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colShipping", "Shipping")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_taxes", "Taxes")}</uui-table-head-cell>
                          ${this._renderSortHeader("totalsales", localizeTerm(this, "merchelloAnalytics_totalSales", "Total sales"), true)}
                          ${isCurrencyDim ? html`<uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colNativeTotal", "Native total")}</uui-table-head-cell>` : ""}
                          ${this._renderSortHeader("aov", localizeTerm(this, "merchelloAnalytics_colAov", "AOV"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colShare", "Share")}</uui-table-head-cell>
                        </uui-table-head>
                        ${r.items.map(
                          (row) => html`
                            <uui-table-row>
                              <uui-table-cell>
                                <div class="primary-text">${row.label}</div>
                                ${row.secondaryLabel && row.secondaryLabel !== row.label
                                  ? html`<div class="secondary-text">${row.secondaryLabel}</div>`
                                  : ""}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.orderCount)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.unitsSold)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.grossSales)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${row.discounts > 0 ? this._fmtCurrency(-Math.abs(row.discounts)) : this._fmtCurrency(0)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${row.returns > 0 ? this._fmtCurrency(-Math.abs(row.returns)) : this._fmtCurrency(0)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.netSales)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.shipping)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.taxes)}</uui-table-cell>
                              <uui-table-cell class="numeric-col primary-text">${this._fmtCurrency(row.totalSales)}</uui-table-cell>
                              ${isCurrencyDim
                                ? html`<uui-table-cell class="numeric-col">${row.nativeTotalSales !== null && row.nativeCurrencyCode ? this._fmtCurrency(row.nativeTotalSales, row.nativeCurrencyCode) : "—"}</uui-table-cell>`
                                : ""}
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.averageOrderValue)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.shareOfSalesPercent, 1)}%</uui-table-cell>
                            </uui-table-row>
                          `
                        )}
                        <uui-table-row class="totals-row">
                          <uui-table-cell>${totalLabel}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(r.totalOrders)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(r.totalUnitsSold)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalGrossSales)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${r.totalDiscounts > 0 ? this._fmtCurrency(-Math.abs(r.totalDiscounts)) : this._fmtCurrency(0)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${r.totalReturns > 0 ? this._fmtCurrency(-Math.abs(r.totalReturns)) : this._fmtCurrency(0)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalNetSales)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalShipping)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalTaxes)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalSales)}</uui-table-cell>
                          ${isCurrencyDim ? html`<uui-table-cell class="numeric-col">—</uui-table-cell>` : ""}
                          <uui-table-cell class="numeric-col">${r.totalOrders > 0 ? this._fmtCurrency(r.totalSales / r.totalOrders) : "—"}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${r.totalSales > 0 ? `${formatNumber(100, 1)}%` : `${formatNumber(0, 1)}%`}</uui-table-cell>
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
    "merchello-analytics-dimension-report": MerchelloAnalyticsDimensionReportElement;
  }
}
