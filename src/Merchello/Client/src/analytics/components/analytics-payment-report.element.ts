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
import type { PaymentReconciliationReportDto } from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-payment-report")
export class MerchelloAnalyticsPaymentReportElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) startDate = "";
  @property({ type: String }) endDate = "";
  @property({ type: String }) currencyCode = "";
  @property({ type: String }) currencySymbol = "";
  @property({ type: Number }) reloadTrigger = 0;

  @state() private _report: PaymentReconciliationReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage = "";
  @state() private _paymentProviderAlias = "";
  @state() private _currencyFilter = "";
  @state() private _sortBy = "netcollected";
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
    paymentProviderAlias?: string;
    currencyCode?: string;
    sortBy: string;
    sortDir: string;
  } {
    return {
      paymentProviderAlias: this._paymentProviderAlias || undefined,
      currencyCode: this._currencyFilter || undefined,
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
      this._paymentProviderAlias = "";
      this._currencyFilter = "";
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

    const { data, error } = await MerchelloApi.getPaymentReconciliationReport({
      startDate: this.startDate,
      endDate: this.endDate,
      paymentProviderAlias: this._paymentProviderAlias || undefined,
      currencyCode: this._currencyFilter || undefined,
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

  private _handleProviderChange(e: Event): void {
    this._paymentProviderAlias = (e.target as HTMLSelectElement).value;
    this._page = 1;
    void this._loadReport();
  }

  private _handleCurrencyChange(e: Event): void {
    this._currencyFilter = (e.target as HTMLSelectElement).value;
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
    return Boolean(this._paymentProviderAlias || this._currencyFilter);
  }

  private _handleClearFilters(): void {
    this._paymentProviderAlias = "";
    this._currencyFilter = "";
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

  private _fmtVariance(val: number): string {
    if (val > 0) {
      return `+${this._fmtCurrency(val)}`;
    }
    return this._fmtCurrency(val);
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
    const varianceClass = showValues && r.totalRealizedFxVariance > 0
      ? "positive"
      : showValues && r.totalRealizedFxVariance < 0
        ? "negative"
        : "";

    const providerOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allProviders", "All providers"), value: "", selected: !this._paymentProviderAlias },
      ...(r?.availableProviders ?? []).map((o) => ({
        name: o.label,
        value: o.value,
        selected: this._paymentProviderAlias.toLowerCase() === o.value.toLowerCase(),
      })),
    ];

    const currencyOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allCurrencies", "All currencies"), value: "", selected: !this._currencyFilter },
      ...(r?.availableCurrencies ?? []).map((o) => ({
        name: o.label,
        value: o.value,
        selected: this._currencyFilter.toUpperCase() === o.value.toUpperCase(),
      })),
    ];

    const totalLabel = r && r.totalPages > 1
      ? localizeTerm(this, "merchelloAnalytics_reportTotal", "Report total")
      : localizeTerm(this, "merchelloAnalytics_total", "Total");
    const clearFiltersLabel = localizeTerm(this, "merchelloCommon_clearFilters", "Clear filters");

    const reportCurrency = (this.currencyCode || r?.currencyCode || "").toUpperCase();

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_captured", "Captured")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalCaptured) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_refunded", "Refunded")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalRefunded > 0 ? -Math.abs(r.totalRefunded) : 0) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_chargedBack", "Charged back")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalChargedBack > 0 ? -Math.abs(r.totalChargedBack) : 0) : "—"}</span>
            ${showValues && r.totalOpenDisputes > 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_openDisputesSub", "Open disputes: %0%", this._fmtCurrency(r.totalOpenDisputes))}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_netCollected", "Net collected")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalNetCollected) : "—"}</span>
            ${showValues && (r.totalGiftCardsRedeemed ?? 0) !== 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_giftCardsRedeemed", "Gift cards redeemed")}: ${this._fmtCurrency(r.totalGiftCardsRedeemed ?? 0)}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_settledAmount", "Settled")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalSettledAmount) : "—"}</span>
            ${showValues && (r.totalProviderFeesAmount ?? 0) !== 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_colProviderFees", "Provider fees")}: ${this._fmtCurrency(-Math.abs(r.totalProviderFeesAmount ?? 0))}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_realizedFxVariance", "Realised FX variance")}</span>
            <span class="summary-value ${varianceClass}">${showValues ? this._fmtVariance(r.totalRealizedFxVariance) : "—"}</span>
          </div>
        </div>

        <uui-box headline=${localizeTerm(this, "merchelloAnalytics_paymentReconciliationHeadline", "Payments, refunds & settlement FX reconciliation")}>
          <div class="toolbar">
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterProvider", "Payment provider")}
              .options=${providerOptions}
              @change=${this._handleProviderChange}>
            </uui-select>
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterCurrency", "Currency")}
              .options=${currencyOptions}
              @change=${this._handleCurrencyChange}>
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
                        icon="icon-credit-card"
                        headline=${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}>
                      </merchello-empty-state>
                    `
                : html`
                    <div class="table-container">
                      <uui-table class="merchello-table">
                        <uui-table-head>
                          ${this._renderSortHeader("provider", localizeTerm(this, "merchelloAnalytics_dimPaymentProvider", "Payment provider"))}
                          ${this._renderSortHeader("currency", localizeTerm(this, "merchelloAnalytics_dimCurrency", "Currency"))}
                          <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colSettlementCurrency", "Settlement")}</uui-table-head-cell>
                          ${this._renderSortHeader("captured", localizeTerm(this, "merchelloAnalytics_captured", "Captured"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_authorizedPending", "Authorised")}</uui-table-head-cell>
                          ${this._renderSortHeader("refunded", localizeTerm(this, "merchelloAnalytics_refunded", "Refunded"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_chargedBack", "Charged back")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colOpenDisputes", "Open disputes")}</uui-table-head-cell>
                          ${this._renderSortHeader("netcollected", localizeTerm(this, "merchelloAnalytics_netCollected", "Net collected"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_settledAmount", "Settled")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colProviderFees", "Provider fees")}</uui-table-head-cell>
                          ${this._renderSortHeader("fxvariance", localizeTerm(this, "merchelloAnalytics_realizedFxVariance", "Realised FX variance"), true)}
                        </uui-table-head>
                        ${r.items.map((row) => {
                          const showNative = row.currencyCode.toUpperCase() !== reportCurrency && row.capturedNativeAmount > 0;
                          const providerFees = row.providerFeesAmount ?? 0;
                          const hasRates = row.averagePricingRate !== null && row.averageSettlementRate !== null;
                          return html`
                            <uui-table-row>
                              <uui-table-cell class="primary-text">${row.paymentProviderAlias}</uui-table-cell>
                              <uui-table-cell>${row.currencyCode}</uui-table-cell>
                              <uui-table-cell>${row.settlementCurrencyCode || "—"}</uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                <div>${this._fmtCurrency(row.capturedAmount)}</div>
                                <div class="secondary-text">
                                  ${formatNumber(row.capturedCount)}${showNative ? ` · ${this._fmtCurrency(row.capturedNativeAmount, row.currencyCode)}` : ""}
                                </div>
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.authorizedPendingCount > 0 ? this._fmtCurrency(row.authorizedPendingAmount) : "—"}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.refundCount > 0
                                  ? html`<div>${this._fmtCurrency(-Math.abs(row.refundedAmount))}</div><div class="secondary-text">${formatNumber(row.refundCount)}</div>`
                                  : "—"}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.chargebackCount > 0
                                  ? html`<div>${this._fmtCurrency(-Math.abs(row.chargedBackAmount))}</div><div class="secondary-text">${formatNumber(row.chargebackCount)}</div>`
                                  : "—"}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.openDisputeCount > 0
                                  ? html`<div>${this._fmtCurrency(row.openDisputeAmount)}</div><div class="secondary-text">${formatNumber(row.openDisputeCount)}</div>`
                                  : "—"}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col primary-text">${this._fmtCurrency(row.netCollectedAmount)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.settledPaymentCount > 0
                                  ? html`<div>${this._fmtCurrency(row.settledAmount)}</div><div class="secondary-text">${formatNumber(row.settledPaymentCount)}</div>`
                                  : "—"}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.settledPaymentCount > 0 && providerFees !== 0
                                  ? this._fmtCurrency(-Math.abs(providerFees))
                                  : "—"}
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                ${row.settledPaymentCount > 0
                                  ? html`
                                      <div class=${row.realizedFxVariance > 0 ? "variance-positive" : row.realizedFxVariance < 0 ? "variance-negative" : ""}>
                                        ${this._fmtVariance(row.realizedFxVariance)}
                                      </div>
                                      ${hasRates
                                        ? html`
                                            <div class="secondary-text">
                                              ${localizeTerm(
                                                this,
                                                "merchelloAnalytics_rateSummarySub",
                                                "Price %0% · Settle %1%",
                                                formatNumber(row.averagePricingRate!, 4),
                                                formatNumber(row.averageSettlementRate!, 4)
                                              )}
                                            </div>
                                          `
                                        : ""}
                                    `
                                  : "—"}
                              </uui-table-cell>
                            </uui-table-row>
                          `;
                        })}
                        <uui-table-row class="totals-row">
                          <uui-table-cell>${totalLabel}</uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalCaptured)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalAuthorizedPending)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${r.totalRefunded > 0 ? this._fmtCurrency(-Math.abs(r.totalRefunded)) : this._fmtCurrency(0)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${r.totalChargedBack > 0 ? this._fmtCurrency(-Math.abs(r.totalChargedBack)) : this._fmtCurrency(0)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalOpenDisputes)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalNetCollected)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(r.totalSettledAmount)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${(r.totalProviderFeesAmount ?? 0) !== 0 ? this._fmtCurrency(-Math.abs(r.totalProviderFeesAmount ?? 0)) : this._fmtCurrency(0)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">
                            <span class=${r.totalRealizedFxVariance > 0 ? "variance-positive" : r.totalRealizedFxVariance < 0 ? "variance-negative" : ""}>
                              ${this._fmtVariance(r.totalRealizedFxVariance)}
                            </span>
                          </uui-table-cell>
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
    "merchello-analytics-payment-report": MerchelloAnalyticsPaymentReportElement;
  }
}
