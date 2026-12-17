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
import {
  getProductDetailHref,
  getVariantDetailHref,
  getWarehouseDetailHref,
} from "@shared/utils/navigation.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { analyticsReportStyles } from "@analytics/styles/analytics-report.styles.js";
import type {
  InventoryHealthFilter,
  InventoryValuationReportDto,
  InventoryValuationRowDto,
} from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-inventory-report")
export class MerchelloAnalyticsInventoryReportElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) startDate = "";
  @property({ type: String }) endDate = "";
  @property({ type: String }) currencyCode = "";
  @property({ type: String }) currencySymbol = "";
  @property({ type: Number }) reloadTrigger = 0;

  @state() private _report: InventoryValuationReportDto | null = null;
  @state() private _isLoading = true;
  @state() private _errorMessage = "";
  @state() private _warehouseId = "";
  @state() private _filter: InventoryHealthFilter = "All";
  @state() private _deadStockDays = 60;
  @state() private _search = "";
  @state() private _sortBy = "costvalue";
  @state() private _sortDir: "asc" | "desc" = "desc";
  @state() private _page = 1;

  #isConnected = false;
  #requestId = 0;
  #searchTimer?: number;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    if (this.#searchTimer) window.clearTimeout(this.#searchTimer);
  }

  public getExportQuery(): {
    warehouseId?: string;
    filter: InventoryHealthFilter;
    deadStockDays: number;
    search?: string;
    sortBy: string;
    sortDir: string;
  } {
    return {
      warehouseId: this._warehouseId || undefined,
      filter: this._filter,
      deadStockDays: this._deadStockDays,
      search: this._search.trim() || undefined,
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
      this._warehouseId = "";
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

    const { data, error } = await MerchelloApi.getInventoryValuationReport({
      startDate: this.startDate,
      endDate: this.endDate,
      warehouseId: this._warehouseId || undefined,
      filter: this._filter,
      deadStockDays: this._deadStockDays,
      search: this._search.trim() || undefined,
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

  private _handleFilterChange(filter: InventoryHealthFilter): void {
    if (this._filter === filter) return;
    this._filter = filter;
    this._page = 1;
    void this._loadReport();
  }

  private _handleWarehouseChange(e: Event): void {
    this._warehouseId = (e.target as HTMLSelectElement).value;
    this._page = 1;
    void this._loadReport();
  }

  private _handleDeadStockDaysChange(e: Event): void {
    const parsed = Number((e.target as HTMLSelectElement).value);
    if (Number.isFinite(parsed) && parsed > 0) {
      this._deadStockDays = parsed;
      this._page = 1;
      void this._loadReport();
    }
  }

  private _handleSearchInput(e: Event): void {
    this._search = (e.target as HTMLInputElement).value;
    if (this.#searchTimer) window.clearTimeout(this.#searchTimer);
    this.#searchTimer = window.setTimeout(() => {
      this._page = 1;
      void this._loadReport();
    }, 300);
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

  private _getProductHref(row: InventoryValuationRowDto): string | null {
    if (row.productRootId && row.productId) {
      return getVariantDetailHref(row.productRootId, row.productId);
    }
    if (row.productRootId) {
      return getProductDetailHref(row.productRootId);
    }
    return null;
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

  private _renderHealthBadge(row: InventoryValuationRowDto): unknown {
    switch (row.healthStatus) {
      case "OutOfStock":
        return html`<span class="status-pill danger">${localizeTerm(this, "merchelloAnalytics_healthOutOfStock", "Out of stock")}</span>`;
      case "LowStock":
        return html`<span class="status-pill warning">${localizeTerm(this, "merchelloAnalytics_healthLowStock", "Low stock")}</span>`;
      case "DeadStock":
        return html`<span class="status-pill info">${localizeTerm(this, "merchelloAnalytics_healthDeadStock", "Dead stock")}</span>`;
      case "Untracked":
        return html`<span class="status-pill neutral">${localizeTerm(this, "merchelloAnalytics_healthUntracked", "Untracked")}</span>`;
      default:
        return html`<span class="status-pill positive">${localizeTerm(this, "merchelloAnalytics_healthHealthy", "Healthy")}</span>`;
    }
  }

  override render() {
    const r = this._report;
    const showValues = !this._isLoading && !this._errorMessage && !!r;
    const warehouseOptions = [
      { name: localizeTerm(this, "merchelloAnalytics_allWarehouses", "All warehouses"), value: "", selected: !this._warehouseId },
      ...(r?.warehouses ?? []).map((w) => ({ name: w.name, value: w.id, selected: this._warehouseId === w.id })),
    ];

    const deadStockOptions = [30, 60, 90, 180].map((days) => ({
      name: localizeTerm(this, "merchelloAnalytics_deadStockDaysOption", "Dead stock: %0%+ days", String(days)),
      value: String(days),
      selected: this._deadStockDays === days,
    }));

    const healthButtons: Array<[InventoryHealthFilter, string, number | undefined]> = [
      ["All", localizeTerm(this, "merchelloAnalytics_filterAll", "All"), showValues ? r.totalSkus : undefined],
      ["LowStock", localizeTerm(this, "merchelloAnalytics_healthLowStock", "Low stock"), showValues ? r.lowStockCount : undefined],
      ["OutOfStock", localizeTerm(this, "merchelloAnalytics_healthOutOfStock", "Out of stock"), showValues ? r.outOfStockCount : undefined],
      ["DeadStock", localizeTerm(this, "merchelloAnalytics_healthDeadStock", "Dead stock"), showValues ? r.deadStockCount : undefined],
      ["Healthy", localizeTerm(this, "merchelloAnalytics_healthHealthy", "Healthy"), undefined],
    ];

    const isFilteredView = this._filter !== "All";
    const totalLabel = r && (r.totalPages > 1 || isFilteredView)
      ? localizeTerm(this, "merchelloAnalytics_reportTotal", "Report total")
      : localizeTerm(this, "merchelloAnalytics_total", "Total");

    const pageItems = r?.items ?? [];
    const totalRowOnHand = isFilteredView ? pageItems.reduce((sum, i) => sum + Math.max(0, i.onHand), 0) : (r?.totalOnHandUnits ?? 0);
    const totalRowReserved = isFilteredView ? pageItems.reduce((sum, i) => sum + i.reserved, 0) : (r?.totalReservedUnits ?? 0);
    const totalRowAvailable = isFilteredView ? pageItems.reduce((sum, i) => sum + Math.max(0, i.available), 0) : (r?.totalAvailableUnits ?? 0);
    const totalRowCostValue = isFilteredView ? pageItems.reduce((sum, i) => sum + i.inventoryCostValue, 0) : (r?.totalInventoryCostValue ?? 0);
    const totalRowRetailValue = isFilteredView ? pageItems.reduce((sum, i) => sum + i.inventoryRetailValue, 0) : (r?.totalInventoryRetailValue ?? 0);
    const totalRowSold = pageItems.reduce((sum, i) => sum + i.unitsSoldInPeriod, 0);
    const totalRowSellThrough = isFilteredView
      ? (totalRowSold + totalRowOnHand > 0 ? (totalRowSold / (totalRowSold + totalRowOnHand)) * 100 : 0)
      : (r?.averageSellThroughRatePercent ?? 0);

    return html`
      <div class="report-stack">
        <div class="summary-strip">
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_inventoryCostValue", "Inventory value (cost)")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.totalInventoryCostValue) : "—"}</span>
            ${showValues ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_retailValueSub", "Retail: %0%", this._fmtCurrency(r.totalInventoryRetailValue))}</span>` : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_onHandAvailable", "On hand / available")}</span>
            <span class="summary-value">${showValues ? `${formatNumber(r.totalOnHandUnits)} / ${formatNumber(r.totalAvailableUnits)}` : "—"}</span>
            ${showValues && (r.totalBackorderedUnits ?? 0) > 0
              ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_backorderedUnitsSub", "Backordered: %0%", formatNumber(r.totalBackorderedUnits ?? 0))}</span>`
              : ""}
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_sellThroughRate", "Avg sell-through")}</span>
            <span class="summary-value">${showValues ? `${formatNumber(r.averageSellThroughRatePercent, 1)}%` : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_lowOutOfStock", "Low / out of stock")}</span>
            <span class="summary-value">${showValues ? `${formatNumber(r.lowStockCount)} / ${formatNumber(r.outOfStockCount)}` : "—"}</span>
          </div>
          <div class="summary-card">
            <span class="summary-label">${localizeTerm(this, "merchelloAnalytics_deadStockValue", "Dead stock value")}</span>
            <span class="summary-value">${showValues ? this._fmtCurrency(r.deadStockCostValue) : "—"}</span>
            ${showValues ? html`<span class="summary-sub">${localizeTerm(this, "merchelloAnalytics_deadStockSkusSub", "%0% SKUs", formatNumber(r.deadStockCount))}</span>` : ""}
          </div>
        </div>

        <uui-box>
          <div class="toolbar">
            <div class="segmented-buttons">
              ${healthButtons.map(([val, label, count]) => html`
                <uui-button
                  look=${this._filter === val ? "primary" : "secondary"}
                  compact
                  @click=${() => this._handleFilterChange(val)}
                  label=${label}>
                  ${label}${count !== undefined ? ` (${formatNumber(count)})` : ""}
                </uui-button>
              `)}
            </div>

            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_filterWarehouse", "Warehouse")}
              .options=${warehouseOptions}
              @change=${this._handleWarehouseChange}>
            </uui-select>

            <uui-select
              class="toolbar-select"
              label=${localizeTerm(this, "merchelloAnalytics_deadStockThreshold", "Dead stock window")}
              .options=${deadStockOptions}
              @change=${this._handleDeadStockDaysChange}>
            </uui-select>

            <uui-input
              class="toolbar-search"
              type="search"
              .value=${this._search}
              @input=${this._handleSearchInput}
              placeholder=${localizeTerm(this, "merchelloAnalytics_searchInventoryPlaceholder", "Filter by SKU, product, or warehouse...")}
              label=${localizeTerm(this, "merchelloAnalytics_searchInventoryLabel", "Filter inventory")}>
            </uui-input>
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
                ? html`<div class="state-box">${localizeTerm(this, "merchelloAnalytics_noDataForPeriod", "No data available for this period")}</div>`
                : html`
                    <div class="table-container">
                      <uui-table class="merchello-table">
                        <uui-table-head>
                          ${this._renderSortHeader("product", localizeTerm(this, "merchelloAnalytics_colProductSku", "Product / SKU"))}
                          ${this._renderSortHeader("warehouse", localizeTerm(this, "merchelloAnalytics_filterWarehouse", "Warehouse"))}
                          <uui-table-head-cell>${localizeTerm(this, "merchelloAnalytics_colHealth", "Health")}</uui-table-head-cell>
                          ${this._renderSortHeader("onhand", localizeTerm(this, "merchelloAnalytics_colOnHand", "On hand"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colReserved", "Reserved")}</uui-table-head-cell>
                          ${this._renderSortHeader("available", localizeTerm(this, "merchelloAnalytics_colAvailable", "Available"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colUnitCost", "Unit cost")}</uui-table-head-cell>
                          ${this._renderSortHeader("costvalue", localizeTerm(this, "merchelloAnalytics_colCostValue", "Cost value"), true)}
                          ${this._renderSortHeader("unitssold", localizeTerm(this, "merchelloAnalytics_colUnitsSold", "Sold"), true)}
                          ${this._renderSortHeader("sellthrough", localizeTerm(this, "merchelloAnalytics_sellThroughRate", "Sell-through"), true)}
                          <uui-table-head-cell class="numeric-col">${localizeTerm(this, "merchelloAnalytics_colDaysOfStock", "Days of stock")}</uui-table-head-cell>
                          ${this._renderSortHeader("dayssincelast", localizeTerm(this, "merchelloAnalytics_colDaysSinceSale", "Days since sale"), true)}
                        </uui-table-head>
                        ${r.items.map((row) => {
                          const productHref = this._getProductHref(row);
                          const warehouseHref = row.warehouseId ? getWarehouseDetailHref(row.warehouseId) : null;
                          return html`
                            <uui-table-row>
                              <uui-table-cell>
                                ${productHref
                                  ? html`<a class="entity-link" href=${productHref}>${row.productName}</a>`
                                  : html`<div class="primary-text">${row.productName}</div>`}
                                <div class="secondary-text">${row.sku}${row.variantName ? ` · ${row.variantName}` : ""}</div>
                              </uui-table-cell>
                              <uui-table-cell>
                                ${warehouseHref
                                  ? html`<a class="entity-link" href=${warehouseHref}>${row.warehouseName}</a>`
                                  : row.warehouseName}
                              </uui-table-cell>
                              <uui-table-cell>${this._renderHealthBadge(row)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.onHand)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.reserved)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                <div>${formatNumber(row.available)}</div>
                                <div class="secondary-text">${localizeTerm(this, "merchelloAnalytics_reorderPointSub", "Reorder: %0%", formatNumber(row.effectiveReorderPoint))}</div>
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">${this._fmtCurrency(row.unitCost)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">
                                <div class="primary-text">${this._fmtCurrency(row.inventoryCostValue)}</div>
                                <div class="secondary-text">${localizeTerm(this, "merchelloAnalytics_retailValueSub", "Retail: %0%", this._fmtCurrency(row.inventoryRetailValue))}</div>
                              </uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.unitsSoldInPeriod)}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${formatNumber(row.sellThroughRatePercent, 1)}%</uui-table-cell>
                              <uui-table-cell class="numeric-col">${row.daysOfInventoryRemaining !== null ? formatNumber(row.daysOfInventoryRemaining) : "—"}</uui-table-cell>
                              <uui-table-cell class="numeric-col">${row.daysSinceLastSale !== null ? formatNumber(row.daysSinceLastSale) : "—"}</uui-table-cell>
                            </uui-table-row>
                          `;
                        })}
                        <uui-table-row class="totals-row">
                          <uui-table-cell>${totalLabel}</uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(totalRowOnHand)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(totalRowReserved)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(totalRowAvailable)}</uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell class="numeric-col">
                            <div>${this._fmtCurrency(totalRowCostValue)}</div>
                            <div class="secondary-text">${localizeTerm(this, "merchelloAnalytics_retailValueSub", "Retail: %0%", this._fmtCurrency(totalRowRetailValue))}</div>
                          </uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(totalRowSold)}</uui-table-cell>
                          <uui-table-cell class="numeric-col">${formatNumber(totalRowSellThrough, 1)}%</uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                          <uui-table-cell></uui-table-cell>
                        </uui-table-row>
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
    "merchello-analytics-inventory-report": MerchelloAnalyticsInventoryReportElement;
  }
}
