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
  @state() private _sortBy = "netcollected";
  @state() private _sortDir: "asc" | "desc" = "desc";
  @state() private _page = 1;

  #requestId = 0;

  public getExportQuery(): { sortBy: string; sortDir: string } {
    return {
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

    const { data, error } = await MerchelloApi.getPaymentReconciliationReport({
      startDate: this.startDate,
      endDate: this.endDate,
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

  private _fmtVariance(val: number): string {
    const abs = formatCurrency(Math.abs(val), this.currencyCode || this._report?.currencyCode || undefined, this.currencySymbol || undefined);
    if (val > 0) return `+${abs}`;
    if (val < 0) return `-${abs}`;
    return abs;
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
    const varianceClass = r && r.totalRealizedFxVariance > 0
      ? "positive"
      : r && r.totalRealizedFxVariance < 0
        ? "negative"
        : "";

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_captured", "Captured")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalCaptured) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_refunded", "Refunded")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalRefunded) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_chargedBack", "Charged back")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalChargedBack) : "—"}</span>
            ${r && r.totalOpenDisputes > 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_openDisputesSub", "Open disputes: %0%", this._fmtCurrency(r.totalOpenDisputes))}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_netCollected", "Net collected")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalNetCollected) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_settledAmount", "Settled")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.totalSettledAmount) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_realizedFxVariance", "Realized FX variance")}</span>
            <span class="summary-value ${varianceClass}">${r ? this._fmtVariance(r.totalRealizedFxVariance) : "—"}</span>
          </div>
        </div>

        <uui-box headline=${localizeTerm(this, "merchelloAnalytics_paymentReconciliationHeadline", "Payments, refunds & settlement FX reconciliation")}>
          ${this._isLoading
            ? html`<div class="state-box"><uui-loader></uui-loader></div>`
            : !r || r.items.length === 0
              ? html`<div class="state-box">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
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
                        ${this._renderSortHeader("netcollected", localizeTerm(this, "merchelloAnalytics_netCollected", "Net collected"), true)}
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_settledAmount", "Settled")}</uui-table-head-cell>
                        ${this._renderSortHeader("fxvariance", localizeTerm(this, "merchelloAnalytics_realizedFxVariance", "FX variance"), true)}
                      </uui-table-head>
                      ${r.items.map(
                        (row) => html`
                          <uui-table-row>
                            <uui-table-cell class="primary-text">${row.paymentProviderAlias}</uui-table-cell>
                            <uui-table-cell>${row.currencyCode}</uui-table-cell>
                            <uui-table-cell>${row.settlementCurrencyCode || "—"}</uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              <div>${this._fmtCurrency(row.capturedAmount)}</div>
                              <div class="secondary-text">${formatNumber(row.capturedCount)}</div>
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              ${row.authorizedPendingCount > 0 ? this._fmtCurrency(row.authorizedPendingAmount) : "—"}
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              ${row.refundCount > 0
                                ? html`<div>-${this._fmtCurrency(row.refundedAmount)}</div><div class="secondary-text">${formatNumber(row.refundCount)}</div>`
                                : "—"}
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              ${row.chargebackCount > 0
                                ? html`<div>-${this._fmtCurrency(row.chargedBackAmount)}</div><div class="secondary-text">${formatNumber(row.chargebackCount)}</div>`
                                : "—"}
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col primary-text">${this._fmtCurrency(row.netCollectedAmount)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              ${row.settledPaymentCount > 0
                                ? html`<div>${this._fmtCurrency(row.settledAmount)}</div><div class="secondary-text">${formatNumber(row.settledPaymentCount)}</div>`
                                : "—"}
                            </uui-table-cell>
                            <uui-table-cell class="numeric-col">
                              ${row.settledPaymentCount > 0
                                ? html`<span class=${row.realizedFxVariance > 0 ? "variance-positive" : row.realizedFxVariance < 0 ? "variance-negative" : ""}>${this._fmtVariance(row.realizedFxVariance)}</span>`
                                : "—"}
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
    "merchello-analytics-payment-report": MerchelloAnalyticsPaymentReportElement;
  }
}
