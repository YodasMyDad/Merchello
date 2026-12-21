import {
  LitElement,
  html,
  css,
  customElement,
  property,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import type {
  BestSellerItemDto,
  BestSellersReportDto,
  ReportExportFormat,
  ReportExportRequestDetail,
} from "@analytics/types/analytics.types.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getProductDetailHref, getVariantDetailHref } from "@shared/utils/navigation.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { analyticsReportStyles } from "@analytics/styles/analytics-report.styles.js";
import "@shared/components/merchello-empty-state.element.js";

@customElement("merchello-analytics-best-sellers")
export class MerchelloAnalyticsBestSellersElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);
  @property({ type: Object })
  data: BestSellersReportDto | null = null;

  @property({ type: String })
  currencySymbol = "";

  @property({ type: String })
  currencyCode = "";

  @property({ type: Boolean })
  isLoading = false;

  @property({ type: String })
  errorMessage = "";

  @property({ type: Boolean })
  isExporting = false;

  @property({ type: String })
  exportingFormat: ReportExportFormat | null = null;

  private _fmtCurrency(value: number): string {
    return formatCurrency(value, this.currencyCode || this.data?.currencyCode || undefined, this.currencySymbol || undefined);
  }

  private _getItemHref(item: BestSellerItemDto): string | null {
    if (!this.#permissions.has(MERCHELLO_PERMISSIONS.catalogRead)) {
      return null;
    }
    if (item.productRootId && item.productId) {
      return getVariantDetailHref(item.productRootId, item.productId);
    }
    if (item.productRootId) {
      return getProductDetailHref(item.productRootId);
    }
    return null;
  }

  private _handleExport(format: ReportExportFormat): void {
    this.dispatchEvent(
      new CustomEvent<ReportExportRequestDetail>("best-sellers-export", {
        detail: { format, reportType: "BestSellers" },
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleViewAll(): void {
    this.dispatchEvent(
      new CustomEvent("view-all-products", {
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleRetry(): void {
    this.dispatchEvent(
      new CustomEvent("retry-best-sellers", {
        bubbles: true,
        composed: true,
      })
    );
  }

  override render() {
    const headline = localizeTerm(this, "merchelloAnalytics_bestSellers", "Best-selling products");
    const exportCsvLabel = localizeTerm(this, "merchelloAnalytics_exportCsv", "Export CSV");
    const exportXlsxLabel = localizeTerm(this, "merchelloAnalytics_exportXlsx", "Export XLSX");
    const viewAllLabel = localizeTerm(this, "merchelloAnalytics_viewAllProducts", "View all products");
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");

    const hasItems = !this.isLoading && !this.errorMessage && !!this.data && this.data.items.length > 0;

    return html`
      <uui-box headline=${headline}>
        <div slot="header-actions" class="header-actions">
          ${hasItems
            ? html`
                <uui-button
                  look="outline"
                  compact
                  .state=${this.isExporting && this.exportingFormat === "csv" ? "waiting" : undefined}
                  ?disabled=${this.isExporting}
                  @click=${() => this._handleExport("csv")}
                  label=${localizeTerm(this, "merchelloAnalytics_exportReportCsvLabel", "Export %0% as CSV", headline)}>
                  <uui-icon name="icon-download-alt"></uui-icon>
                  ${exportCsvLabel}
                </uui-button>
                <uui-button
                  look="secondary"
                  compact
                  .state=${this.isExporting && this.exportingFormat === "xlsx" ? "waiting" : undefined}
                  ?disabled=${this.isExporting}
                  @click=${() => this._handleExport("xlsx")}
                  label=${localizeTerm(this, "merchelloAnalytics_exportReportXlsxLabel", "Export %0% as XLSX", headline)}>
                  <uui-icon name="icon-download-alt"></uui-icon>
                  ${exportXlsxLabel}
                </uui-button>
              `
            : ""}
          <uui-button
            look="default"
            compact
            @click=${this._handleViewAll}
            label=${viewAllLabel}>
            ${viewAllLabel} →
          </uui-button>
        </div>

        ${this.isLoading
          ? html`<div class="state-box"><uui-loader></uui-loader></div>`
          : this.errorMessage
            ? html`
                <div class="state-box" role="alert">
                  <p>${this.errorMessage}</p>
                  <uui-button look="secondary" @click=${this._handleRetry} label=${retryLabel}>
                    ${retryLabel}
                  </uui-button>
                </div>
              `
            : !this.data || this.data.items.length === 0
              ? html`
                  <merchello-empty-state
                    icon="icon-box"
                    headline=${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}>
                  </merchello-empty-state>
                `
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
                      ${this.data.items.map((item) => {
                        const href = this._getItemHref(item);
                        return html`
                          <uui-table-row>
                            <uui-table-cell>
                              ${href
                                ? html`<a class="entity-link" href=${href}>${item.name}</a>`
                                : html`<div class="product-name">${item.name}</div>`}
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
                        `;
                      })}
                    </uui-table>
                  </div>
                `}
      </uui-box>
    `;
  }

  static override styles = [
    merchelloTableStyles,
    analyticsReportStyles,
    css`
      .header-actions {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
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
