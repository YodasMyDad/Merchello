import {
  LitElement,
  html,
  css,
  customElement,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import type { BestSellersReportDto } from "@analytics/types/analytics.types.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";

@customElement("merchello-analytics-best-sellers")
export class MerchelloAnalyticsBestSellersElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  data: BestSellersReportDto | null = null;

  @property({ type: String })
  currencySymbol = "";

  @property({ type: String })
  currencyCode = "";

  @property({ type: Boolean })
  isLoading = false;

  private _fmtCurrency(value: number): string {
    return formatCurrency(value, this.currencyCode || this.data?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  override render() {
    const headline = localizeTerm(this, "merchelloAnalytics_bestSellers", "Best-selling products");

    return html`
      <uui-box headline=${headline}>
        ${this.isLoading
          ? html`<div class="state-box"><uui-loader></uui-loader></div>`
          : !this.data || this.data.items.length === 0
            ? html`<div class="state-box">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
            : html`
                <div class="table-container">
                  <uui-table class="merchello-table">
                    <uui-table-head>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colProductSku", "Product / SKU")}</uui-table-head-cell>
                      <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colVendor", "Vendor")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colUnitsSold", "Units sold")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchello_orders", "Orders")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colNetRevenue", "Net revenue")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colCogs", "COGS")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_grossProfit", "Gross profit")}</uui-table-head-cell>
                      <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colMargin", "Margin")}</uui-table-head-cell>
                    </uui-table-head>
                    ${this.data.items.map(
                      (item) => html`
                        <uui-table-row>
                          <uui-table-cell>
                            <div class="product-name">${item.name}</div>
                            <div class="product-sub">
                              ${item.sku}${item.variantName ? ` · ${item.variantName}` : ""}
                            </div>
                          </uui-table-cell>
                          <uui-table-cell>${item.vendor || "—"}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(item.unitsSold)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(item.orderCount)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(item.netRevenue)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(item.totalCost)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${this._fmtCurrency(item.grossProfit)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(item.grossMarginPercent, 1)}%</uui-table-cell>
                        </uui-table-row>
                      `
                    )}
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

      .state-box {
        display: flex;
        align-items: center;
        justify-content: center;
        padding: var(--uui-size-space-5);
        color: var(--uui-color-text-alt);
      }

      .product-name {
        font-weight: 600;
        color: var(--uui-color-text);
      }

      .product-sub {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-best-sellers": MerchelloAnalyticsBestSellersElement;
  }
}
