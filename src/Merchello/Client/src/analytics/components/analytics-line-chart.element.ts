import {
  LitElement,
  html,
  css,
  customElement,
  property,
  query,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";
import { Chart, registerables } from "chart.js";
import type { TimeSeriesDataPointDto, TimeSeriesGranularity } from "@analytics/types/analytics.types.js";
import { formatTimeSeriesLabel, formatTimeSeriesTooltipTitle, normalizeTimeSeriesGranularity } from "@analytics/utils/date-range.utils.js";
import { formatCurrency, formatNumber, getCurrencyDecimalPlaces } from "@shared/utils/formatting.js";

// Register all Chart.js components
Chart.register(...registerables);

@customElement("merchello-analytics-line-chart")
export class MerchelloAnalyticsLineChart extends UmbElementMixin(LitElement) {
  @property({ type: String })
  headline = "";

  @property({ type: String })
  valuePrefix = "";

  @property({ type: String })
  currencyCode = "";

  @property({ type: Array })
  data: TimeSeriesDataPointDto[] = [];

  @property({ type: Boolean })
  showComparison = true;

  @property({ type: Boolean })
  isLoading = false;

  @property({ type: String })
  granularity: TimeSeriesGranularity = "Daily";

  /**
   * Period total from backend (required).
   * Backend is the single source of truth for calculations.
   */
  @property({ type: Number })
  periodTotal: number = 0;

  /**
   * Percent change from backend (required when showComparison is true).
   * Backend is the single source of truth for calculations.
   */
  @property({ type: Number })
  percentChange: number = 0;

  @query("canvas")
  private _canvas!: HTMLCanvasElement;

  private _chart?: Chart;

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._destroyChart();
  }

  protected override updated(changedProps: Map<string | number | symbol, unknown>): void {
    super.updated(changedProps);
    if (
      changedProps.has("data") ||
      changedProps.has("isLoading") ||
      changedProps.has("showComparison") ||
      changedProps.has("valuePrefix") ||
      changedProps.has("currencyCode") ||
      changedProps.has("granularity")
    ) {
      if (this.isLoading || this.data.length === 0) {
        this._destroyChart();
      } else {
        this._updateChart();
      }
    }
  }

  private _destroyChart(): void {
    if (this._chart) {
      this._chart.destroy();
      this._chart = undefined;
    }
  }

  private _updateChart(): void {
    if (!this._canvas) return;

    this._destroyChart();

    const isMultiDay = this.data.length > 24;
    const labels = this.data.map((d) => this._formatDate(d.date, isMultiDay));
    const currentValues = this.data.map((d) => d.value);
    const comparisonValues = this.data.map((d) => d.comparisonValue);
    const hasComparison = this.showComparison && comparisonValues.some((v) => v !== null && v !== undefined);
    const comparisonNonNullCount = comparisonValues.filter((v) => v !== null && v !== undefined && v !== 0).length;

    const allFiniteValues = [
      ...currentValues,
      ...(hasComparison ? comparisonValues.filter((v): v is number => v !== null && v !== undefined) : []),
    ].filter((v) => Number.isFinite(v));
    const minVal = allFiniteValues.length > 0 ? Math.min(...allFiniteValues) : 0;
    const maxVal = allFiniteValues.length > 0 ? Math.max(...allFiniteValues) : 0;
    const isAllZero = minVal === 0 && maxVal === 0;

    const computed = getComputedStyle(this);
    const primaryColor = computed.getPropertyValue("--uui-color-interactive").trim() || "#3544b1";
    const mutedColor = computed.getPropertyValue("--uui-color-text-alt").trim() || "#64748b";
    const borderColor = computed.getPropertyValue("--uui-color-divider-standalone").trim() || "#e9e9eb";
    const areaFill = this._buildAreaFill(primaryColor);

    const datasets = [
      {
        label: localizeTerm(this, "merchelloAnalytics_currentPeriod", "Current Period"),
        data: currentValues,
        borderColor: primaryColor,
        backgroundColor: areaFill,
        fill: true,
        tension: 0.35,
        pointRadius: 0,
        pointHoverRadius: 4,
        borderWidth: 2,
      },
    ];

    if (hasComparison) {
      datasets.push({
        label: localizeTerm(this, "merchelloAnalytics_comparisonPeriod", "Comparison Period"),
        data: comparisonValues as number[],
        borderColor: mutedColor,
        backgroundColor: "transparent",
        fill: false,
        spanGaps: true,
        tension: 0.35,
        pointRadius: comparisonNonNullCount <= 3 ? 3 : 0,
        pointBackgroundColor: mutedColor,
        pointHoverRadius: 4,
        borderWidth: 2,
        borderDash: [5, 5],
      } as typeof datasets[0]);
    }

    const chartFontFamily = computed.fontFamily || "sans-serif";

    this._chart = new Chart(this._canvas, {
      type: "line",
      data: {
        labels,
        datasets,
      },
      options: {
        responsive: true,
        maintainAspectRatio: false,
        interaction: {
          intersect: false,
          mode: "index",
        },
        plugins: {
          legend: {
            display: hasComparison,
            position: "bottom",
            labels: {
              usePointStyle: true,
              padding: 16,
              font: {
                family: chartFontFamily,
                size: 12,
              },
            },
          },
          tooltip: {
            backgroundColor: "rgba(0, 0, 0, 0.8)",
            padding: 12,
            titleFont: {
              family: chartFontFamily,
              size: 13,
            },
            bodyFont: {
              family: chartFontFamily,
              size: 12,
            },
            callbacks: {
              title: (items) => {
                const idx = items[0]?.dataIndex;
                const point = idx !== undefined ? this.data[idx] : undefined;
                if (!point) return "";
                return formatTimeSeriesTooltipTitle(point.date, this.granularity, getActiveBackofficeLocale(this));
              },
              label: (context) => {
                const value = context.parsed.y;
                if (value === null || value === undefined) return "";
                return `${context.dataset.label}: ${this._formatDisplayValue(value)}`;
              },
            },
          },
        },
        scales: {
          x: {
            grid: {
              display: false,
            },
            ticks: {
              font: {
                family: chartFontFamily,
                size: 11,
              },
              color: mutedColor,
              maxRotation: 0,
              autoSkip: true,
              maxTicksLimit: 8,
            },
          },
          y: {
            beginAtZero: minVal >= 0,
            suggestedMax: isAllZero ? 10 : undefined,
            grid: {
              color: borderColor,
            },
            ticks: {
              precision: isAllZero ? 0 : undefined,
              font: {
                family: chartFontFamily,
                size: 11,
              },
              color: mutedColor,
              callback: (value) => this._formatAxisValue(Number(value)),
            },
          },
        },
      },
    });
  }

  private _buildAreaFill(color: string): string {
    const trimmed = color.trim();
    const hexMatch = /^#([0-9a-f]{3}|[0-9a-f]{6})$/i.exec(trimmed);
    if (hexMatch) {
      const hex = hexMatch[1];
      const full = hex.length === 3 ? hex.split("").map((c) => c + c).join("") : hex;
      const r = parseInt(full.slice(0, 2), 16);
      const g = parseInt(full.slice(2, 4), 16);
      const b = parseInt(full.slice(4, 6), 16);
      return `rgba(${r}, ${g}, ${b}, 0.12)`;
    }

    const rgbMatch = /^rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)/i.exec(trimmed);
    if (rgbMatch) {
      return `rgba(${rgbMatch[1]}, ${rgbMatch[2]}, ${rgbMatch[3]}, 0.12)`;
    }

    return "color-mix(in srgb, var(--uui-color-interactive) 12%, transparent)";
  }

  private _formatDate(dateStr: string, isMultiDay: boolean): string {
    return formatTimeSeriesLabel(dateStr, this.granularity, getActiveBackofficeLocale(this), {
      isMultiDay,
      includeUtcSuffix: !isMultiDay,
    });
  }

  private _getGranularityBadgeLabel(): string {
    const resolved = normalizeTimeSeriesGranularity(this.granularity) ?? "Daily";
    switch (resolved) {
      case "Hourly":
        return localizeTerm(this, "merchelloAnalytics_granularityHourlyUtc", "Hourly (UTC)");
      case "Weekly":
        return localizeTerm(this, "merchelloAnalytics_granularityWeekly", "Weekly");
      case "Monthly":
        return localizeTerm(this, "merchelloAnalytics_granularityMonthly", "Monthly");
      default:
        return localizeTerm(this, "merchelloAnalytics_granularityDaily", "Daily");
    }
  }

  private _buildScreenReaderSummary(): string {
    if (this.data.length === 0) return "";
    const values = this.data.map((d) => d.value).filter((v) => Number.isFinite(v));
    if (values.length === 0) return "";
    const min = Math.min(...values);
    const max = Math.max(...values);
    return localizeTerm(
      this,
      "merchelloAnalytics_seriesSummaryAria",
      "%0%: total %1%, range %2% to %3% across %4% intervals.",
      this.headline,
      this._formatDisplayValue(this.periodTotal),
      this._formatDisplayValue(min),
      this._formatDisplayValue(max),
      formatNumber(values.length)
    );
  }

  private _formatDisplayValue(value: number): string {
    if (this.currencyCode) {
      return formatCurrency(value, this.currencyCode, this.valuePrefix || undefined);
    }
    const decimals = getCurrencyDecimalPlaces();
    return `${this.valuePrefix}${formatNumber(value, decimals)}`;
  }

  private _formatAxisValue(value: number): string {
    if (Math.abs(value) >= 1000000) {
      return `${this.valuePrefix}${formatNumber(value / 1000000, 1)}M`;
    }
    if (Math.abs(value) >= 1000) {
      return `${this.valuePrefix}${formatNumber(value / 1000, 1)}K`;
    }
    return this._formatDisplayValue(value);
  }

  private _formatPercentChange(value: number): string {
    const abs = Math.abs(value);
    return `${formatNumber(abs, Number.isInteger(abs) ? 0 : 1)}%`;
  }

  /**
   * Gets the total value from backend-provided periodTotal.
   * Backend is the single source of truth for all calculations.
   */
  private _getTotalValue(): number {
    return this.periodTotal;
  }

  /**
   * Gets the percent change from backend-provided percentChange.
   * Backend is the single source of truth for all calculations.
   */
  private _getPercentChange(): number {
    if (!this.showComparison) return 0;
    return this.percentChange;
  }

  override render() {
    const totalValue = this._getTotalValue();
    const percentChangeValue = this._getPercentChange();
    const hasTotalValue = !this.isLoading && typeof totalValue === "number" && Number.isFinite(totalValue);
    const hasPercentChange =
      !this.isLoading &&
      this.showComparison &&
      typeof percentChangeValue === "number" &&
      Number.isFinite(percentChangeValue);
    const isPositive = hasPercentChange && percentChangeValue > 0;
    const isZero = hasPercentChange && percentChangeValue === 0;

    return html`
      <uui-box>
        <div class="chart-header">
          <div class="headline-row">
            <div class="headline">${this.headline}</div>
            ${!this.isLoading && this.data.length > 0
              ? html`<span class="granularity-pill">${this._getGranularityBadgeLabel()}</span>`
              : ""}
          </div>
          <div class="summary">
            <span class="total-value">${hasTotalValue ? this._formatDisplayValue(totalValue) : "—"}</span>
            ${hasPercentChange
              ? isZero
                ? html`<span class="change neutral">—</span>`
                : html`
                    <span class="change ${isPositive ? "positive" : "negative"}">
                      ${isPositive ? "↑" : "↓"} ${this._formatPercentChange(percentChangeValue)}
                    </span>
                  `
              : ""}
          </div>
        </div>
        <div class="chart-container">
          ${this.isLoading
            ? html`<div class="loading"><uui-loader></uui-loader></div>`
            : this.data.length === 0
              ? html`<div class="empty">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
              : html`
                  <canvas role="img" aria-label=${localizeTerm(this, "merchelloAnalytics_chartAriaLabel", "%0% chart", this.headline)}></canvas>
                  <p class="sr-only">${this._buildScreenReaderSummary()}</p>
                `}
        </div>
      </uui-box>
    `;
  }

  static override styles = css`
    :host {
      display: block;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    .chart-header {
      margin-bottom: var(--uui-size-space-4);
    }

    .headline-row {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .headline {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .granularity-pill {
      font-size: 0.75rem;
      font-weight: 500;
      padding: 2px 8px;
      border-radius: 12px;
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      white-space: nowrap;
    }

    .sr-only {
      position: absolute;
      width: 1px;
      height: 1px;
      padding: 0;
      margin: -1px;
      overflow: hidden;
      clip: rect(0, 0, 0, 0);
      white-space: nowrap;
      border: 0;
    }

    .summary {
      display: flex;
      align-items: baseline;
      gap: var(--uui-size-space-3);
    }

    .total-value {
      font-size: var(--uui-type-h3-size);
      font-weight: 700;
    }

    .change {
      font-size: var(--uui-type-small-size);
      font-weight: 500;
      padding: 2px 6px;
      border-radius: 4px;
    }

    .change.positive {
      color: var(--uui-color-positive-standalone);
      background: color-mix(in srgb, var(--uui-color-positive) 12%, transparent);
    }

    .change.negative {
      color: var(--uui-color-danger-standalone);
      background: color-mix(in srgb, var(--uui-color-danger) 12%, transparent);
    }

    .change.neutral {
      color: var(--uui-color-text-alt);
    }

    .chart-container {
      position: relative;
      height: 250px;
    }

    canvas {
      width: 100% !important;
      height: 100% !important;
    }

    .loading,
    .empty {
      display: flex;
      align-items: center;
      justify-content: center;
      height: 100%;
      color: var(--uui-color-text-alt);
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-line-chart": MerchelloAnalyticsLineChart;
  }
}
