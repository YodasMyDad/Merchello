import {
  LitElement,
  html,
  css,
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
import type { CustomerCohortReportDto } from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-cohort-report")
export class MerchelloAnalyticsCohortReportElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) startDate = "";
  @property({ type: String }) endDate = "";
  @property({ type: String }) currencyCode = "";
  @property({ type: String }) currencySymbol = "";
  @property({ type: Number }) reloadTrigger = 0;

  @state() private _report: CustomerCohortReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage = "";
  @state() private _maxCohortMonths = 12;

  #requestId = 0;

  public getExportQuery(): { maxCohortMonths: number } {
    return { maxCohortMonths: this._maxCohortMonths };
  }

  protected override updated(changedProps: Map<string | number | symbol, unknown>): void {
    super.updated(changedProps);
    if (changedProps.has("startDate") || changedProps.has("endDate") || changedProps.has("reloadTrigger")) {
      if (this.startDate && this.endDate) {
        void this._loadReport();
      }
    }
  }

  private async _loadReport(): Promise<void> {
    const requestId = ++this.#requestId;
    this._isLoading = true;
    this._errorMessage = "";

    const { data, error } = await MerchelloApi.getCustomerCohortReport({
      startDate: this.startDate,
      endDate: this.endDate,
      maxCohortMonths: this._maxCohortMonths,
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

  private _handleMonthsChange(e: Event): void {
    const parsed = Number((e.target as HTMLSelectElement).value);
    if (Number.isFinite(parsed) && parsed > 0) {
      this._maxCohortMonths = parsed;
      void this._loadReport();
    }
  }

  private _fmtCurrency(val: number): string {
    return formatCurrency(val, this.currencyCode || this._report?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  private _getRetentionCellStyle(rate: number): string {
    const clamped = Math.max(0, Math.min(100, rate));
    const opacity = Math.round(clamped * 0.45);
    return `background: color-mix(in srgb, var(--uui-color-interactive) ${opacity}%, transparent);`;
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
    const monthOptions = [6, 12, 18, 24].map((m) => ({
      name: localizeTerm(this, "merchelloAnalytics_cohortMonthsOption", "Last %0% months", String(m)),
      value: String(m),
      selected: this._maxCohortMonths === m,
    }));

    const offsets = r ? Array.from({ length: r.maxMonthOffset + 1 }, (_, i) => i) : [];

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_newVsReturning", "New / returning customers")}</span>
            <span class="summary-value">${r ? `${formatNumber(r.newCustomerCount)} / ${formatNumber(r.returningCustomerCount)}` : "—"}</span>
            ${r ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_returningShareSub", "Returning: %0%", `${formatNumber(r.returningCustomerRatePercent, 1)}%`)}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_averageLtv", "Average LTV")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.averageLtv) : "—"}</span>
            ${r ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_avgOrdersSub", "%0% orders / customer", formatNumber(r.averageOrdersPerCustomer, 2))}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_medianLtv", "Median LTV (P50)")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.medianLtv) : "—"}</span>
            ${r ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_p75Sub", "P75: %0%", this._fmtCurrency(r.p75Ltv))}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_p90Ltv", "Top decile LTV (P90)")}</span>
            <span class="summary-value">${r ? this._fmtCurrency(r.p90Ltv) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_repeatPurchaseRate", "Repeat purchase rate")}</span>
            <span class="summary-value">${r ? `${formatNumber(r.repeatPurchaseRatePercent, 1)}%` : "—"}</span>
          </div>
        </div>

        ${r
          ? html`
              <uui-box headline=${localizeTerm(this, "merchelloAnalytics_acquisitionVsRetention", "First-time vs returning customers (selected period)")}>
                <div class="table-container">
                  <uui-table class="merchello-table">
                    <uui-table-head>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colSegment", "Segment")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchello_customers", "Customers")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchello_orders", "Orders")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colRevenue", "Revenue")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colAov", "AOV")}</uui-table-head-cell>
                    </uui-table-head>
                    <uui-table-row>
                      <uui-table-cell class="primary-text">${localizeTerm(this, "merchelloAnalytics_firstTimeCustomers", "First-time customers")}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(r.newCustomerCount)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(r.newCustomerOrderCount)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${this._fmtCurrency(r.newCustomerRevenue)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${this._fmtCurrency(r.newCustomerAverageOrderValue)}</uui-table-cell>
                    </uui-table-row>
                    <uui-table-row>
                      <uui-table-cell class="primary-text">${localizeTerm(this, "merchelloAnalytics_returningCustomers", "Returning customers")}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(r.returningCustomerCount)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(r.returningCustomerOrderCount)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${this._fmtCurrency(r.returningCustomerRevenue)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${this._fmtCurrency(r.returningCustomerAverageOrderValue)}</uui-table-cell>
                    </uui-table-row>
                  </uui-table>
                </div>
              </uui-box>
            `
          : ""}

        <uui-box headline=${localizeTerm(this, "merchelloAnalytics_cohortMatrixHeadline", "Monthly cohort retention matrix")}>
          <div class="toolbar" style="margin-bottom: var(--uui-size-space-4);">
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_cohortWindow", "Cohort window")}
              .options=${monthOptions}
              @change=${this._handleMonthsChange}>
            </uui-select>
          </div>

          ${this._isLoading
            ? html`<div class="state-box"><uui-loader></uui-loader></div>`
            : !r || r.cohorts.length === 0
              ? html`<div class="state-box">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
              : html`
                  <div class="table-container">
                    <uui-table class="merchello-table">
                      <uui-table-head>
                        <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colCohort", "Cohort")}</uui-table-head-cell>
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colSize", "Size")}</uui-table-head-cell>
                        <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_averageLtv", "Avg LTV")}</uui-table-head-cell>
                        ${offsets.map((offset) => html`<uui-table-head-cell class="numeric-col">M+${offset}</uui-table-head-cell>`)}
                      </uui-table-head>
                      ${r.cohorts.map((cohort) => {
                        const periodMap = new Map(cohort.periods.map((p) => [p.monthOffset, p]));
                        return html`
                          <uui-table-row>
                            <uui-table-cell class="primary-text nowrap-col">${cohort.cohortMonth}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${formatNumber(cohort.cohortSize)}</uui-table-cell>
                            <uui-table-cell class="numeric-col">${this._fmtCurrency(cohort.averageCohortLtv)}</uui-table-cell>
                            ${offsets.map((offset) => {
                              const cell = periodMap.get(offset);
                              if (!cell) {
                                return html`<uui-table-cell class="numeric-col muted-cell">—</uui-table-cell>`;
                              }
                              return html`
                                <uui-table-cell
                                  class="numeric-col cohort-cell"
                                  style=${this._getRetentionCellStyle(cell.retentionRatePercent)}
                                  title=${`${formatNumber(cell.activeCustomers)} / ${formatNumber(cohort.cohortSize)} (${this._fmtCurrency(cell.revenue)})`}>
                                  ${formatNumber(cell.retentionRatePercent, 0)}%
                                </uui-table-cell>
                              `;
                            })}
                          </uui-table-row>
                        `;
                      })}
                    </uui-table>
                  </div>
                `}
        </uui-box>
      </div>
    `;
  }

  static override styles = [
    merchelloTableStyles,
    analyticsReportStyles,
    css`
      .cohort-cell {
        font-weight: 500;
      }

      .muted-cell {
        color: var(--uui-color-text-alt);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-cohort-report": MerchelloAnalyticsCohortReportElement;
  }
}
