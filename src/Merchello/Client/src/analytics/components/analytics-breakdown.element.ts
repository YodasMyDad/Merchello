import {
  LitElement,
  html,
  css,
  customElement,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import type { SalesBreakdownDto } from "@analytics/types/analytics.types.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";

interface BreakdownRow {
  label: string;
  value: number;
  change: number;
  isNegative?: boolean;
  isBold?: boolean;
  isPercent?: boolean;
  isSectionStart?: boolean;
}

@customElement("merchello-analytics-breakdown")
export class MerchelloAnalyticsBreakdown extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  data: SalesBreakdownDto | null = null;

  @property({ type: String })
  currencySymbol = "";

  @property({ type: String })
  currencyCode = "";

  @property({ type: Boolean })
  isLoading = false;

  @property({ type: Boolean })
  showChange = true;

  private _getRows(): BreakdownRow[] {
    if (!this.data) return [];

    // Sold gift cards are no sales, so they are not in the figures above them. Shops without gift cards do not see the row.
    const giftCards: BreakdownRow[] = this.data.giftCardsSold || this.data.giftCardsSoldChange
      ? [{ label: localizeTerm(this, "merchelloAnalytics_giftCardsSold", "Gift cards sold"), value: this.data.giftCardsSold ?? 0, change: this.data.giftCardsSoldChange ?? 0, isSectionStart: true }]
      : [];

    return [
      { label: localizeTerm(this, "merchelloAnalytics_grossSales", "Gross sales"), value: this.data.grossSales, change: this.data.grossSalesChange },
      { label: localizeTerm(this, "merchello_discounts", "Discounts"), value: this.data.discounts, change: this.data.discountsChange, isNegative: true },
      { label: localizeTerm(this, "merchelloAnalytics_returns", "Returns"), value: this.data.returns, change: this.data.returnsChange, isNegative: true },
      { label: localizeTerm(this, "merchelloAnalytics_netSales", "Net sales"), value: this.data.netSales, change: this.data.netSalesChange, isBold: true },
      { label: localizeTerm(this, "merchelloAnalytics_shippingCharges", "Shipping charges"), value: this.data.shippingCharges, change: this.data.shippingChargesChange },
      { label: localizeTerm(this, "merchelloAnalytics_paymentFees", "Payment fees"), value: this.data.paymentFees ?? 0, change: this.data.paymentFeesChange ?? 0 },
      { label: localizeTerm(this, "merchelloAnalytics_returnFees", "Return fees"), value: this.data.returnFees, change: this.data.returnFeesChange },
      { label: localizeTerm(this, "merchelloAnalytics_taxes", "Taxes"), value: this.data.taxes, change: this.data.taxesChange },
      { label: localizeTerm(this, "merchelloAnalytics_totalSales", "Total sales"), value: this.data.totalSales, change: this.data.totalSalesChange, isBold: true },
      { label: localizeTerm(this, "merchelloAnalytics_totalCost", "Cost of goods sold (COGS)"), value: this.data.totalCost ?? 0, change: this.data.totalCostChange ?? 0, isNegative: true, isSectionStart: true },
      { label: localizeTerm(this, "merchelloAnalytics_grossProfit", "Gross profit"), value: this.data.grossProfit ?? 0, change: this.data.grossProfitChange ?? 0, isBold: true },
      { label: localizeTerm(this, "merchelloAnalytics_grossProfitMargin", "Gross profit margin"), value: this.data.grossProfitMargin ?? 0, change: this.data.grossProfitMarginChange ?? 0, isPercent: true, isBold: true },
      ...giftCards,
    ];
  }

  private _formatValue(row: BreakdownRow): string {
    if (row.isPercent) {
      return `${formatNumber(row.value, 2)}%`;
    }

    const signedValue = row.isNegative && row.value > 0 ? -Math.abs(row.value) : row.value;
    return formatCurrency(signedValue, this.currencyCode || this.data?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  private _renderChangeIndicator(row: BreakdownRow): unknown {
    if (row.change === 0) {
      return html`<span class="change neutral">—</span>`;
    }

    const isUp = row.change > 0;
    const isFavorable = row.isNegative ? !isUp : isUp;
    const absChange = Math.abs(row.change);
    const formattedChange = formatNumber(absChange, Number.isInteger(absChange) ? 0 : 1);
    const unit = row.isPercent ? localizeTerm(this, "merchelloAnalytics_percentagePoints", "pp") : "%";
    return html`
      <span class="change ${isFavorable ? "positive" : "negative"}">
        ${isUp ? "↑" : "↓"} ${formattedChange}${unit}
      </span>
    `;
  }

  private _renderRow(row: BreakdownRow): unknown {
    return html`
      <uui-table-row class="${row.isSectionStart ? "section-start" : ""}">
        <uui-table-cell class="${row.isBold ? "bold" : ""}">
          ${row.label}
        </uui-table-cell>
        <uui-table-cell class="numeric-col ${row.isBold ? "bold" : ""}">
          ${this._formatValue(row)}
        </uui-table-cell>
        ${this.showChange
          ? html`
              <uui-table-cell class="change-cell">
                ${this._renderChangeIndicator(row)}
              </uui-table-cell>
            `
          : ""}
      </uui-table-row>
    `;
  }

  override render() {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloAnalytics_totalSalesBreakdown", "Total sales breakdown")}>
        ${this.isLoading
          ? html`
              <div class="loading">
                <uui-loader></uui-loader>
              </div>
            `
          : !this.data
            ? html`<div class="empty">${localizeTerm(this, "merchelloAnalytics_noDataAvailable", "No data available")}</div>`
            : html`
                <div class="table-container">
                  <uui-table class="merchello-table breakdown-table">
                    <uui-table-head>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_metric", "Metric")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloCommon_amount", "Amount")}</uui-table-head-cell>
                      ${this.showChange
                        ? html`<uui-table-head-cell class="change-cell">${localizeTerm(this, "merchelloAnalytics_change", "Change")}</uui-table-head-cell>`
                        : ""}
                    </uui-table-head>
                    ${this._getRows().map((row) => this._renderRow(row))}
                  </uui-table>
                </div>
              `}
      </uui-box>
    `;
  }

  static override styles = [
    merchelloTableStyles,
    css`
    :host {
      display: block;
    }

    uui-box {
      --uui-box-default-padding: 0;
    }

    .loading,
    .empty {
      display: flex;
      align-items: center;
      justify-content: center;
      padding: var(--uui-size-space-5);
      color: var(--uui-color-text-alt);
    }

    .table-container {
      border: none;
      border-radius: 0;
    }

    .breakdown-table {
      width: 100%;
    }

    uui-table-row.section-start {
      border-top: 2px solid var(--uui-color-border-standalone, var(--uui-color-border));
    }

    uui-table-cell.bold {
      font-weight: 600;
    }

    .change-cell {
      text-align: end;
      width: 90px;
    }

    .change {
      font-size: var(--uui-type-small-size);
      font-weight: 500;
      padding: 1px 4px;
      border-radius: 3px;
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
  `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-breakdown": MerchelloAnalyticsBreakdown;
  }
}
