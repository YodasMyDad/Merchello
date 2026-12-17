import {
  LitElement,
  html,
  css,
  svg,
  customElement,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { formatNumber } from "@shared/utils/formatting.js";

@customElement("merchello-analytics-kpi-card")
export class MerchelloAnalyticsKpiCard extends UmbElementMixin(LitElement) {
  @property({ type: String })
  label = "";

  @property({ type: String })
  value = "";

  @property({ type: Number })
  change = 0;

  @property({ type: Array })
  sparklineData: number[] = [];

  @property({ type: Boolean })
  isLoading = false;

  @property({ type: Boolean })
  showChange = true;

  private _renderSparkline(): unknown {
    if (!this.sparklineData || this.sparklineData.length < 2) {
      return html`<div class="sparkline-empty"></div>`;
    }

    const width = 80;
    const height = 32;
    const padding = 2;

    const data = this.sparklineData;
    const maxValue = Math.max(...data, 1);
    const minValue = Math.min(...data, 0);
    const range = maxValue - minValue || 1;

    const points = data.map((value, index) => {
      const x = padding + (index / (data.length - 1)) * (width - padding * 2);
      const y = height - padding - ((value - minValue) / range) * (height - padding * 2);
      return `${x},${y}`;
    });

    const pathD = `M ${points.join(" L ")}`;
    const strokeColor = !this.showChange || this.change === 0
      ? "var(--uui-color-interactive, #3544b1)"
      : this.change > 0
        ? "var(--uui-color-positive-standalone, var(--uui-color-positive, #0b8152))"
        : "var(--uui-color-danger-standalone, var(--uui-color-danger, #d42054))";

    return svg`
      <svg
        class="sparkline"
        aria-hidden="true"
        viewBox="0 0 ${width} ${height}"
        preserveAspectRatio="none">
        <path
          d="${pathD}"
          fill="none"
          stroke="${strokeColor}"
          stroke-width="2"
          stroke-linecap="round"
          stroke-linejoin="round"
        />
      </svg>
    `;
  }

  private _renderChangeIndicator(): unknown {
    if (!this.showChange) return "";

    const isPositive = this.change > 0;

    if (this.change === 0) {
      return html`<span class="change neutral">—</span>`;
    }

    const absChange = Math.abs(this.change);
    const formattedChange = formatNumber(absChange, Number.isInteger(absChange) ? 0 : 1);

    return html`
      <span class="change ${isPositive ? "positive" : "negative"}">
        ${isPositive ? "↑" : "↓"} ${formattedChange}%
      </span>
    `;
  }

  override render() {
    return html`
      <uui-box>
        ${this.isLoading
          ? html`
              <div class="loading">
                <uui-loader-bar></uui-loader-bar>
              </div>
            `
          : html`
              <div class="card-content">
                <div class="label" title=${this.label}>${this.label}</div>
                <div class="metric-row">
                  <div class="value-row">
                    <span class="value">${this.value}</span>
                    ${this._renderChangeIndicator()}
                  </div>
                  <div class="sparkline-container">
                    ${this._renderSparkline()}
                  </div>
                </div>
              </div>
            `}
      </uui-box>
    `;
  }

  static override styles = css`
    :host {
      display: block;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-4);
      height: 100%;
    }

    .loading {
      display: flex;
      align-items: center;
      justify-content: center;
      min-height: 60px;
    }

    .card-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .metric-row {
      display: flex;
      justify-content: space-between;
      align-items: flex-end;
      gap: var(--uui-size-space-3);
    }

    .label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      white-space: nowrap;
      overflow: hidden;
      text-overflow: ellipsis;
    }

    .value-row {
      display: flex;
      align-items: baseline;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
      flex: 1;
      min-width: 0;
    }

    .value {
      font-size: var(--uui-type-h4-size);
      font-weight: 700;
      line-height: 1.2;
      font-variant-numeric: tabular-nums;
    }

    .change {
      font-size: var(--uui-type-small-size);
      font-weight: 500;
      padding: 1px 4px;
      border-radius: var(--uui-border-radius);
      white-space: nowrap;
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

    .sparkline-container {
      flex-shrink: 0;
      width: 64px;
      height: 28px;
    }

    .sparkline {
      width: 100%;
      height: 100%;
    }

    .sparkline-empty {
      width: 100%;
      height: 100%;
      background: linear-gradient(
        90deg,
        var(--uui-color-border) 0%,
        var(--uui-color-border) 50%,
        transparent 50%,
        transparent 100%
      );
      background-size: 8px 2px;
      background-position: bottom;
      background-repeat: repeat-x;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-kpi-card": MerchelloAnalyticsKpiCard;
  }
}
