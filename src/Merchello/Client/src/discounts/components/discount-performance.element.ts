import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { DiscountPerformanceDto } from "@discounts/types/discount.types.js";
import type { DateRange, DateRangePreset } from "@analytics/types/analytics.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, subscribeStoreSettings } from "@api/store-settings.js";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";

function parseLocalDateOnly(value: string): Date {
  const datePart = value.split("T")[0];
  const [y, m, d] = datePart.split("-").map(Number);
  if (Number.isFinite(y) && Number.isFinite(m) && Number.isFinite(d)) {
    return new Date(y, m - 1, d);
  }
  return new Date(value);
}

function normalizeUtcIsoString(isoString: string): string {
  const trimmed = isoString.trim();
  return /Z$|[+-]\d{2}:\d{2}$/i.test(trimmed) ? trimmed : `${trimmed}Z`;
}

@customElement("merchello-discount-performance")
export class MerchelloDiscountPerformanceElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) discountId = "";

  @state() private _performance?: DiscountPerformanceDto;
  @state() private _isLoading = true;
  @state() private _error?: string;
  @state() private _dateRange: DateRange = this._getDefaultDateRange();
  @state() private _activePreset: DateRangePreset = "last30days";
  @state() private _showCustomPicker = false;
  @state() private _customStartDate = "";
  @state() private _customEndDate = "";
  @state() private _currencyCode = getCurrencyCode();
  @state() private _currencySymbol = getCurrencySymbol();

  #loadRequestId = 0;
  #unsubscribeSettings?: () => void;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#loadRequestId++;
    this.#unsubscribeSettings?.();
    this.#unsubscribeSettings = undefined;
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (changedProperties.has("discountId") && this.discountId) {
      this._loadPerformance();
    }
  }

  private async _loadPerformance(): Promise<void> {
    if (!this.discountId) return;
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._error = undefined;

    const { data, error } = await MerchelloApi.getDiscountPerformance(
      this.discountId,
      this._dateRange.startDate.toISOString(),
      this._dateRange.endDate.toISOString()
    );

    if (!this.isConnected || requestId !== this.#loadRequestId) return;

    this._isLoading = false;

    if (error) {
      this._error = error.message;
      return;
    }

    this._performance = data;
  }

  private _getDefaultDateRange(): DateRange {
    return this._getPresetDateRange("last30days");
  }

  private _getPresetDateRange(preset: DateRangePreset): DateRange {
    const now = new Date();
    const end = new Date(now.getFullYear(), now.getMonth(), now.getDate(), 23, 59, 59, 999);
    const start = new Date(now.getFullYear(), now.getMonth(), now.getDate(), 0, 0, 0, 0);

    switch (preset) {
      case "today":
        break;
      case "last7days":
        start.setDate(start.getDate() - 6);
        break;
      case "last30days":
        start.setDate(start.getDate() - 29);
        break;
      case "thisMonth":
        start.setDate(1);
        break;
      case "lastMonth": {
        const lastMonthStart = new Date(now.getFullYear(), now.getMonth() - 1, 1, 0, 0, 0, 0);
        const lastMonthEnd = new Date(now.getFullYear(), now.getMonth(), 0, 23, 59, 59, 999);
        return { startDate: lastMonthStart, endDate: lastMonthEnd };
      }
      default:
        start.setDate(start.getDate() - 29);
    }

    return { startDate: start, endDate: end };
  }

  private _handlePresetClick(preset: DateRangePreset): void {
    this._activePreset = preset;
    this._showCustomPicker = preset === "custom";

    if (preset === "custom") {
      if (!this._customStartDate) {
        this._customStartDate = this._formatDateForInput(this._dateRange.startDate);
      }
      if (!this._customEndDate) {
        this._customEndDate = this._formatDateForInput(this._dateRange.endDate);
      }
      return;
    }

    this._dateRange = this._getPresetDateRange(preset);
    this._loadPerformance();
  }

  private _handleCustomStartChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._customStartDate = input.value;
    this._tryApplyCustomRange();
  }

  private _handleCustomEndChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._customEndDate = input.value;
    this._tryApplyCustomRange();
  }

  private _tryApplyCustomRange(): void {
    if (this._customStartDate && this._customEndDate) {
      const startDate = new Date(`${this._customStartDate}T00:00:00`);
      const endDate = new Date(`${this._customEndDate}T23:59:59.999`);

      if (!Number.isNaN(startDate.getTime()) && !Number.isNaN(endDate.getTime()) && startDate <= endDate) {
        this._dateRange = { startDate, endDate };
        this._loadPerformance();
      }
    }
  }

  private _formatDateForInput(date: Date): string {
    const y = date.getFullYear();
    const m = String(date.getMonth() + 1).padStart(2, "0");
    const d = String(date.getDate()).padStart(2, "0");
    return `${y}-${m}-${d}`;
  }

  private _formatCurrency(amount: number): string {
    return formatCurrency(amount, this._currencyCode, this._currencySymbol);
  }

  private _formatDate(isoString: string | null | undefined): string {
    if (!isoString) return localizeTerm(this, "merchelloCommon_never", "Never");
    const date = new Date(normalizeUtcIsoString(isoString));
    if (Number.isNaN(date.getTime())) return localizeTerm(this, "merchelloCommon_never", "Never");
    return date.toLocaleDateString(getActiveBackofficeLocale(this), {
      year: "numeric",
      month: "short",
      day: "numeric",
      hour: "2-digit",
      minute: "2-digit",
    });
  }

  private _renderLoading(): unknown {
    return html`
      <div class="loading">
        <uui-loader></uui-loader>
        <span>${localizeTerm(this, "merchelloDiscounts_loadingPerformance", "Loading performance data...")}</span>
      </div>
    `;
  }

  private _renderError(): unknown {
    return html`
      <div class="error">
        <uui-icon name="icon-alert"></uui-icon>
        <span>${this._error}</span>
        <uui-button look="secondary" label=${localizeTerm(this, "merchelloCommon_retry", "Retry")} @click=${this._loadPerformance}>
          ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
        </uui-button>
      </div>
    `;
  }

  private _renderEmptyState(): unknown {
    return html`
      <div class="empty-state">
        <uui-icon name="icon-chart-curve"></uui-icon>
        <h3>${localizeTerm(this, "merchelloDiscounts_noUsageDataHeadline", "No usage data for this period")}</h3>
        <p>${localizeTerm(this, "merchelloDiscounts_noUsageDataMessage", "No redemptions were recorded in the selected date range. Try a wider date range or check back after customers use this discount.")}</p>
      </div>
    `;
  }

  private _renderMetricCard(label: string, value: string | number, icon: string, color?: string): unknown {
    return html`
      <div class="metric-card">
        <div class="metric-icon" style=${color ? `color: ${color}` : ""}>
          <uui-icon name=${icon}></uui-icon>
        </div>
        <div class="metric-content">
          <span class="metric-value">${value}</span>
          <span class="metric-label">${label}</span>
        </div>
      </div>
    `;
  }

  private _renderUsageChart(): unknown {
    if (!this._performance?.usageByDate?.length) {
      return html`
        <div class="chart-placeholder">
          <p>${localizeTerm(this, "merchelloDiscounts_noChartData", "No usage data available for the selected period")}</p>
        </div>
      `;
    }

    const maxCount = this._performance.usageByDate.length > 0
      ? Math.max(...this._performance.usageByDate.map((d) => d.usageCount))
      : 0;
    const activeLocale = getActiveBackofficeLocale(this);

    return html`
      <div class="chart-container">
        <div class="chart">
          ${this._performance.usageByDate.map((day) => {
            const height = maxCount > 0 ? Math.max(4, (day.usageCount / maxCount) * 100) : 0;
            const date = parseLocalDateOnly(day.date);
            const dateText = date.toLocaleDateString(activeLocale);
            const tooltip =
              day.usageCount === 1
                ? localizeTerm(this, "merchelloDiscounts_chartTooltipSingular", "%0%: %1% use", dateText, day.usageCount)
                : localizeTerm(this, "merchelloDiscounts_chartTooltipPlural", "%0%: %1% uses", dateText, day.usageCount);
            return html`
              <div class="chart-bar-container" title=${tooltip}>
                <div class="chart-bar-track">
                  <div class="chart-bar" style="height: ${height}%"></div>
                </div>
                <span class="chart-label">${date.getDate()}</span>
              </div>
            `;
          })}
        </div>
      </div>
    `;
  }

  private _renderDateRangeSelector(): unknown {
    return html`
      <div class="date-range-selector">
        <div class="preset-buttons">
          <uui-button
            look=${this._activePreset === "today" ? "primary" : "secondary"}
            compact
            @click=${() => this._handlePresetClick("today")}
            label=${localizeTerm(this, "merchelloDiscounts_rangeToday", "Today")}>
            ${localizeTerm(this, "merchelloDiscounts_rangeToday", "Today")}
          </uui-button>
          <uui-button
            look=${this._activePreset === "last7days" ? "primary" : "secondary"}
            compact
            @click=${() => this._handlePresetClick("last7days")}
            label=${localizeTerm(this, "merchelloDiscounts_rangeLast7Days", "Last 7 days")}>
            ${localizeTerm(this, "merchelloDiscounts_rangeLast7Days", "Last 7 days")}
          </uui-button>
          <uui-button
            look=${this._activePreset === "last30days" ? "primary" : "secondary"}
            compact
            @click=${() => this._handlePresetClick("last30days")}
            label=${localizeTerm(this, "merchelloDiscounts_rangeLast30Days", "Last 30 days")}>
            ${localizeTerm(this, "merchelloDiscounts_rangeLast30Days", "Last 30 days")}
          </uui-button>
          <uui-button
            look=${this._activePreset === "thisMonth" ? "primary" : "secondary"}
            compact
            @click=${() => this._handlePresetClick("thisMonth")}
            label=${localizeTerm(this, "merchelloDiscounts_rangeThisMonth", "This month")}>
            ${localizeTerm(this, "merchelloDiscounts_rangeThisMonth", "This month")}
          </uui-button>
          <uui-button
            look=${this._activePreset === "custom" ? "primary" : "secondary"}
            compact
            @click=${() => this._handlePresetClick("custom")}
            label=${localizeTerm(this, "merchelloDiscounts_rangeCustom", "Custom")}>
            ${localizeTerm(this, "merchelloDiscounts_rangeCustom", "Custom")}
          </uui-button>
        </div>

        ${this._showCustomPicker
          ? html`
              <div class="custom-picker">
                <uui-input
                  type="date"
                  .value=${this._customStartDate || this._formatDateForInput(this._dateRange.startDate)}
                  @change=${this._handleCustomStartChange}
                  label=${localizeTerm(this, "merchelloDiscounts_startDate", "Start Date")}>
                </uui-input>
                <span class="date-separator">${localizeTerm(this, "merchelloDiscounts_dateRangeTo", "to")}</span>
                <uui-input
                  type="date"
                  .value=${this._customEndDate || this._formatDateForInput(this._dateRange.endDate)}
                  @change=${this._handleCustomEndChange}
                  label=${localizeTerm(this, "merchelloDiscounts_endDate", "End Date")}>
                </uui-input>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  override render() {
    if (this._isLoading) {
      return this._renderLoading();
    }

    if (this._error) {
      return this._renderError();
    }

    if (!this._performance || this._performance.totalUsageCount === 0) {
      return html`
        <div class="performance-container">
          ${this._renderDateRangeSelector()}
          ${this._renderEmptyState()}
        </div>
      `;
    }

    return html`
      <div class="performance-container">
        <!-- Date Range Selector -->
        ${this._renderDateRangeSelector()}

        <!-- Key Metrics -->
        <div class="metrics-grid">
          ${this._renderMetricCard(
            localizeTerm(this, "merchelloDiscounts_totalUses", "Total Uses"),
            formatNumber(this._performance.totalUsageCount),
            "icon-users",
            "var(--uui-color-positive)"
          )}
          ${this._renderMetricCard(
            localizeTerm(this, "merchelloDiscounts_uniqueCustomers", "Unique Customers"),
            formatNumber(this._performance.uniqueCustomersCount),
            "icon-user",
            "var(--uui-color-interactive)"
          )}
          ${this._renderMetricCard(
            localizeTerm(this, "merchelloDiscounts_totalDiscountGiven", "Total Discount Given"),
            this._formatCurrency(this._performance.totalDiscountAmount),
            "icon-tag",
            "var(--merchello-color-warning-status-background, #8a6500)"
          )}
          ${this._renderMetricCard(
            localizeTerm(this, "merchelloDiscounts_avgDiscountPerUse", "Avg. Discount per Use"),
            this._formatCurrency(this._performance.averageDiscountPerUse),
            "icon-coin"
          )}
        </div>

        <!-- Revenue Metrics -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_revenueImpact", "Revenue Impact")}>
          <div class="revenue-metrics">
            <div class="revenue-item">
              <span class="revenue-label">${localizeTerm(this, "merchelloDiscounts_totalOrderRevenue", "Total Order Revenue")}</span>
              <span class="revenue-value">${this._formatCurrency(this._performance.totalOrderRevenue)}</span>
            </div>
            <div class="revenue-item">
              <span class="revenue-label">${localizeTerm(this, "merchelloDiscounts_averageOrderValue", "Average Order Value")}</span>
              <span class="revenue-value">${this._formatCurrency(this._performance.averageOrderValue)}</span>
            </div>
            ${this._performance.remainingUses !== null && this._performance.remainingUses !== undefined
              ? html`
                  <div class="revenue-item">
                    <span class="revenue-label">${localizeTerm(this, "merchelloDiscounts_remainingUses", "Remaining Uses")}</span>
                    <span class="revenue-value ${this._performance.remainingUses === 0 ? "exhausted" : ""}">
                      ${formatNumber(this._performance.remainingUses)}
                    </span>
                  </div>
                `
              : nothing}
          </div>
        </uui-box>

        <!-- Usage Chart -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_usageOverTime", "Usage Over Time")}>
          ${this._renderUsageChart()}
        </uui-box>

        <!-- Timeline -->
        <uui-box headline=${localizeTerm(this, "merchelloDiscounts_timeline", "Timeline")}>
          <div class="timeline">
            <div class="timeline-item">
              <uui-icon name="icon-calendar"></uui-icon>
              <div class="timeline-content">
                <span class="timeline-label">${localizeTerm(this, "merchelloDiscounts_firstUsed", "First Used")}</span>
                <span class="timeline-value">${this._formatDate(this._performance.firstUsed)}</span>
              </div>
            </div>
            <div class="timeline-item">
              <uui-icon name="icon-time"></uui-icon>
              <div class="timeline-content">
                <span class="timeline-label">${localizeTerm(this, "merchelloDiscounts_lastUsed", "Last Used")}</span>
                <span class="timeline-value">${this._formatDate(this._performance.lastUsed)}</span>
              </div>
            </div>
          </div>
        </uui-box>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .loading,
    .error,
    .empty-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-layout-3);
      text-align: center;
      gap: var(--uui-size-space-3);
    }

    .error {
      color: var(--uui-color-danger);
    }

    .empty-state uui-icon {
      font-size: 3em;
      color: var(--uui-color-text-alt);
    }

    .empty-state h3 {
      margin: 0;
      color: var(--uui-color-text);
    }

    .empty-state p {
      margin: 0;
      color: var(--uui-color-text-alt);
      max-width: 400px;
    }

    .performance-container {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .date-range-selector {
      display: flex;
      justify-content: flex-end;
      align-items: center;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .preset-buttons {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .custom-picker {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .date-separator {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    uui-input[type="date"] {
      width: 150px;
    }

    .metrics-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(200px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .metric-card {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .metric-icon {
      display: flex;
      align-items: center;
      justify-content: center;
      width: 48px;
      height: 48px;
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      font-size: 1.5em;
    }

    .metric-content {
      display: flex;
      flex-direction: column;
    }

    .metric-value {
      font-size: 1.5em;
      font-weight: 600;
      line-height: 1.2;
    }

    .metric-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .revenue-metrics {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
      gap: var(--uui-size-space-4);
    }

    .revenue-item {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .revenue-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .revenue-value {
      font-size: 1.25em;
      font-weight: 600;
    }

    .revenue-value.exhausted {
      color: var(--uui-color-danger);
    }

    .chart-container {
      padding: var(--uui-size-space-3) 0;
    }

    .chart {
      display: flex;
      align-items: flex-end;
      gap: 4px;
      height: 150px;
      padding: var(--uui-size-space-2) 0;
    }

    .chart-bar-container {
      flex: 1;
      display: flex;
      flex-direction: column;
      align-items: center;
      height: 100%;
      max-width: 30px;
    }

    .chart-bar-track {
      flex: 1;
      width: 100%;
      display: flex;
      align-items: flex-end;
    }

    .chart-bar {
      width: 100%;
      background: var(--uui-color-positive);
      border-radius: var(--uui-border-radius) var(--uui-border-radius) 0 0;
      min-height: 2px;
      transition: height 0.3s ease;
    }

    .chart-label {
      font-size: 10px;
      color: var(--uui-color-text-alt);
      margin-top: var(--uui-size-space-1);
    }

    .chart-placeholder {
      display: flex;
      align-items: center;
      justify-content: center;
      height: 150px;
      color: var(--uui-color-text-alt);
    }

    .timeline {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .timeline-item {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .timeline-item uui-icon {
      color: var(--uui-color-text-alt);
    }

    .timeline-content {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .timeline-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .timeline-value {
      font-weight: 500;
    }
  `;
}

export default MerchelloDiscountPerformanceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-discount-performance": MerchelloDiscountPerformanceElement;
  }
}
