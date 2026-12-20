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
import "@shared/components/merchello-empty-state.element.js";
import type {
  CustomerCohortPeriodCellDto,
  CustomerCohortReportDto,
  CustomerCohortRowDto,
} from "@analytics/types/analytics.types.js";

interface SelectedCohortCell {
  cohortMonth: string;
  cohortSize: number;
  cell: CustomerCohortPeriodCellDto;
}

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
  @state() private _selectedCell: SelectedCohortCell | null = null;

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

  public getExportQuery(): { maxCohortMonths: number } {
    return { maxCohortMonths: this._maxCohortMonths };
  }

  protected override willUpdate(changedProps: Map<string | number | symbol, unknown>): void {
    super.willUpdate(changedProps);
    const storeChanged = changedProps.has("reloadTrigger") && changedProps.get("reloadTrigger") !== undefined;
    if (storeChanged) {
      this._report = null;
      this._errorMessage = "";
      this._selectedCell = null;
    }

    if (changedProps.has("startDate") || changedProps.has("endDate") || changedProps.has("reloadTrigger")) {
      if (this.startDate && this.endDate) {
        this._selectedCell = null;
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

    if (!this.#isConnected || requestId !== this.#requestId) return;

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
      this._selectedCell = null;
      void this._loadReport();
    }
  }

  private _fmtCurrency(val: number): string {
    return formatCurrency(val, this.currencyCode || this._report?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  private _formatRetentionRate(rate: number): string {
    if (rate > 0 && rate < 10) {
      return `${formatNumber(rate, 1)}%`;
    }
    return `${formatNumber(rate, rate % 1 === 0 ? 0 : 1)}%`;
  }

  private _getRetentionCellStyle(rate: number): string {
    const clamped = Math.max(0, Math.min(100, rate));
    // Capped at 28% tint opacity so foreground --uui-color-text maintains WCAG AA contrast on light and dark themes
    const opacity = Math.round(clamped * 0.28);
    return `background: color-mix(in srgb, var(--uui-color-interactive) ${opacity}%, transparent);`;
  }

  private _selectCell(cohort: CustomerCohortRowDto, cell: CustomerCohortPeriodCellDto): void {
    this._selectedCell = {
      cohortMonth: cohort.cohortMonth,
      cohortSize: cohort.cohortSize,
      cell,
    };
  }

  override render() {
    const r = this._report;
    const showValues = !this._isLoading && !this._errorMessage && !!r;
    const monthOptions = [6, 12, 18, 24].map((m) => ({
      name: localizeTerm(this, "merchelloAnalytics_cohortMonthsOption", "Last %0% months", String(m)),
      value: String(m),
      selected: this._maxCohortMonths === m,
    }));

    const offsets = showValues ? Array.from({ length: r.maxMonthOffset + 1 }, (_, i) => i) : [];
    const totalPeriodCustomers = showValues ? r.newCustomerCount + r.returningCustomerCount : 0;
    const totalPeriodOrders = showValues ? r.newCustomerOrderCount + r.returningCustomerOrderCount : 0;
    const totalPeriodRevenue = showValues ? r.newCustomerRevenue + r.returningCustomerRevenue : 0;
    const totalPeriodAov = totalPeriodOrders > 0 ? totalPeriodRevenue / totalPeriodOrders : 0;

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_newVsReturning", "New / returning customers")}</span>
            <span class="summary-value">${showValues ? `${formatNumber(r.newCustomerCount)} / ${formatNumber(r.returningCustomerCount)}` : "—"}</span>
            ${showValues ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_returningShareSub", "Returning: %0%", `${formatNumber(r.returningCustomerRatePercent, 1)}%`)}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_averageLtv", "Average LTV")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.averageLtv) : "—"}</span>
            ${showValues ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_avgOrdersSub", "%0% orders / customer", formatNumber(r.averageOrdersPerCustomer, 2))}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_medianLtv", "Median LTV (P50)")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.medianLtv) : "—"}</span>
            ${showValues ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_p75Sub", "P75: %0%", this._fmtCurrency(r.p75Ltv))}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_p90Ltv", "Top decile LTV (P90)")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.p90Ltv) : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_repeatPurchaseRate", "Repeat purchase rate")}</span>
            <span class="summary-value">${showValues ? `${formatNumber(r.repeatPurchaseRatePercent, 1)}%` : "—"}</span>
          </div>
        </div>

        ${showValues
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
                    <uui-table-row class="totals-row">
                      <uui-table-cell>${localizeTerm(this, "merchelloAnalytics_total", "Total")}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(totalPeriodCustomers)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${formatNumber(totalPeriodOrders)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${this._fmtCurrency(totalPeriodRevenue)}</uui-table-cell>
                      <uui-table-cell class="numeric-col">${this._fmtCurrency(totalPeriodAov)}</uui-table-cell>
                    </uui-table-row>
                  </uui-table>
                </div>
              </uui-box>
            `
          : ""}

        <uui-box headline=${localizeTerm(this, "merchelloAnalytics_cohortMatrixHeadline", "Monthly cohort retention matrix")}>
          <div class="toolbar">
            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_cohortWindow", "Cohort window")}
              .options=${monthOptions}
              @change=${this._handleMonthsChange}>
            </uui-select>

            <div class="heatmap-legend" aria-hidden="true">
              <span class="secondary-text">${localizeTerm(this, "merchelloAnalytics_cohortHeatmapLegend", "Retention scale:")}</span>
              <span class="legend-step" style=${this._getRetentionCellStyle(0)}>0%</span>
              <span class="legend-step" style=${this._getRetentionCellStyle(25)}>25%</span>
              <span class="legend-step" style=${this._getRetentionCellStyle(50)}>50%</span>
              <span class="legend-step" style=${this._getRetentionCellStyle(75)}>75%</span>
              <span class="legend-step" style=${this._getRetentionCellStyle(100)}>100%</span>
            </div>
          </div>

          <div class="info-hint">
            <uui-icon name="icon-info"></uui-icon>
            <span>${localizeTerm(this, "merchelloAnalytics_cohortLegendHint", "M+0 is the customer acquisition month. P50, P75, and P90 show the 50th, 75th, and 90th percentile lifetime value across all buyers.")}</span>
          </div>

          ${this._selectedCell
            ? html`
                <div class="cohort-detail-bar" role="status" aria-live="polite">
                  <strong>${this._selectedCell.cohortMonth} · ${localizeTerm(this, "merchelloAnalytics_monthOffsetHeader", "M+%0%", String(this._selectedCell.cell.monthOffset))}</strong>
                  <span>${localizeTerm(
                    this,
                    "merchelloAnalytics_cohortDetailActive",
                    "Active: %0% / %1% (%2%%)",
                    formatNumber(this._selectedCell.cell.activeCustomers),
                    formatNumber(this._selectedCell.cohortSize),
                    formatNumber(this._selectedCell.cell.retentionRatePercent, 1)
                  )}</span>
                  <span>${localizeTerm(
                    this,
                    "merchelloAnalytics_cohortDetailRevenue",
                    "Revenue: %0%",
                    this._fmtCurrency(this._selectedCell.cell.revenue)
                  )}</span>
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
              : !r || r.cohorts.length === 0
                ? html`
                    <merchello-empty-state
                      icon="icon-users"
                      headline=${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}>
                    </merchello-empty-state>
                  `
                : html`
                    <div class="table-container cohort-scroll-container">
                      <uui-table class="merchello-table cohort-table">
                        <uui-table-head>
                          <uui-table-head-cell class="sticky-col">${localizeTerm(this, "merchelloAnalytics_colCohort", "Cohort")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colSize", "Size")}</uui-table-head-cell>
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_averageLtv", "Avg LTV")}</uui-table-head-cell>
                          ${offsets.map((offset) => html`
                            <uui-table-head-cell class="numeric-col">
                              ${localizeTerm(this, "merchelloAnalytics_monthOffsetHeader", "M+%0%", String(offset))}
                            </uui-table-head-cell>
                          `)}
                        </uui-table-head>
                        ${r.cohorts.map((cohort) => {
                          const periodMap = new Map(cohort.periods.map((p) => [p.monthOffset, p]));
                          return html`
                            <uui-table-row>
                              <uui-table-cell class="primary-text nowrap-col sticky-col">${cohort.cohortMonth}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(cohort.cohortSize)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(cohort.averageCohortLtv)}</uui-table-cell>
                              ${offsets.map((offset) => {
                                const cell = periodMap.get(offset);
                                if (!cell) {
                                  return html`<uui-table-cell class="numeric-col muted-cell">—</uui-table-cell>`;
                                }
                                const ariaLabel = localizeTerm(
                                  this,
                                  "merchelloAnalytics_cohortCellAriaLabel",
                                  "%0%, month +%1%: %2%% retention, %3% of %4% active customers, %5% revenue",
                                  cohort.cohortMonth,
                                  String(offset),
                                  formatNumber(cell.retentionRatePercent, 1),
                                  formatNumber(cell.activeCustomers),
                                  formatNumber(cohort.cohortSize),
                                  this._fmtCurrency(cell.revenue)
                                );
                                const isSelected =
                                  this._selectedCell?.cohortMonth === cohort.cohortMonth &&
                                  this._selectedCell?.cell.monthOffset === offset;
                                return html`
                                  <uui-table-cell
                                    class="numeric-col cohort-cell ${isSelected ? "selected" : ""}"
                                    style=${this._getRetentionCellStyle(cell.retentionRatePercent)}>
                                    <button
                                      type="button"
                                      class="cohort-cell-btn"
                                      aria-label=${ariaLabel}
                                      title=${ariaLabel}
                                      @click=${() => this._selectCell(cohort, cell)}
                                      @focus=${() => this._selectCell(cohort, cell)}>
                                      <span class="cohort-rate">${this._formatRetentionRate(cell.retentionRatePercent)}</span>
                                      <span class="cohort-count">${formatNumber(cell.activeCustomers)}</span>
                                    </button>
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
      .heatmap-legend {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        margin-inline-start: auto;
        flex-wrap: wrap;
      }

      .legend-step {
        display: inline-block;
        padding: 2px 6px;
        border-radius: 3px;
        font-size: 0.72rem;
        font-variant-numeric: tabular-nums;
        color: var(--uui-color-text);
        border: 1px solid var(--uui-color-border);
      }

      .cohort-detail-bar {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-4);
        flex-wrap: wrap;
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
        border-radius: var(--uui-border-radius);
        border: 1px solid var(--uui-color-border);
        background: var(--uui-color-surface-alt);
        font-size: var(--uui-type-small-size);
      }

      .cohort-scroll-container {
        overflow-x: auto;
      }

      .sticky-col {
        position: sticky;
        inset-inline-start: 0;
        background: var(--uui-color-surface);
        z-index: 2;
        border-inline-end: 1px solid var(--uui-color-border);
      }

      uui-table-head-cell.sticky-col {
        background: var(--uui-color-surface-alt, var(--uui-color-surface));
        z-index: 3;
      }

      .cohort-cell {
        font-weight: 500;
        color: var(--uui-color-text);
        padding: 0;
      }

      .cohort-cell.selected {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: -2px;
      }

      .cohort-cell-btn {
        display: flex;
        flex-direction: column;
        align-items: flex-end;
        width: 100%;
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        border: none;
        background: transparent;
        color: inherit;
        font: inherit;
        cursor: pointer;
        text-align: end;
      }

      .cohort-cell-btn:focus-visible {
        outline: 2px solid var(--uui-color-focus);
        outline-offset: -2px;
      }

      .cohort-rate {
        font-weight: 600;
        font-variant-numeric: tabular-nums;
      }

      .cohort-count {
        font-size: 0.72rem;
        color: var(--uui-color-text-alt);
        font-variant-numeric: tabular-nums;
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
