import {
  LitElement,
  html,
  css,
  customElement,
  state,
  query,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings } from "@api/store-settings.js";
import { getActiveStoreId, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloPermissionsController } from "@permissions/controllers/permissions.controller.js";
import { arePermissionsLoaded, getCurrentUserPermissions } from "@permissions/services/permissions.store.js";
import type {
  AnalyticsSummaryDto,
  TimeSeriesResultDto,
  TimeSeriesGranularity,
  SalesBreakdownDto,
  BestSellersReportDto,
  DateRange,
  CompareState,
  DateRangeChangeDetail,
  AnalyticsReportTab,
  ReportExportFormat,
  ReportExportRequestDetail,
  ReportExportType,
} from "@analytics/types/analytics.types.js";
import {
  formatDateForApi,
  getPresetDateRange,
  normalizeTimeSeriesGranularity,
  triggerBlobDownload,
} from "@analytics/utils/date-range.utils.js";

// Import child components
import "@analytics/components/analytics-header.element.js";
import "@analytics/components/analytics-kpi-card.element.js";
import "@analytics/components/analytics-line-chart.element.js";
import "@analytics/components/analytics-breakdown.element.js";
import "@analytics/components/analytics-best-sellers.element.js";
import "@analytics/components/analytics-tax-report.element.js";
import "@analytics/components/analytics-product-report.element.js";
import "@analytics/components/analytics-dimension-report.element.js";
import "@analytics/components/analytics-payment-report.element.js";
import "@analytics/components/analytics-inventory-report.element.js";
import "@analytics/components/analytics-cohort-report.element.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";
import type { MerchelloAnalyticsTaxReportElement } from "@analytics/components/analytics-tax-report.element.js";
import type { MerchelloAnalyticsProductReportElement } from "@analytics/components/analytics-product-report.element.js";
import type { MerchelloAnalyticsDimensionReportElement } from "@analytics/components/analytics-dimension-report.element.js";
import type { MerchelloAnalyticsPaymentReportElement } from "@analytics/components/analytics-payment-report.element.js";
import type { MerchelloAnalyticsInventoryReportElement } from "@analytics/components/analytics-inventory-report.element.js";
import type { MerchelloAnalyticsCohortReportElement } from "@analytics/components/analytics-cohort-report.element.js";

const VALID_ANALYTICS_TABS = new Set<AnalyticsReportTab>([
  "overview",
  "tax",
  "products",
  "dimensions",
  "payments",
  "inventory",
  "cohorts",
]);

@customElement("merchello-analytics-workspace")
export class MerchelloAnalyticsWorkspaceElement extends UmbElementMixin(LitElement) {
  #permissions = new MerchelloPermissionsController(this);

  @state()
  private _permissionsReady = arePermissionsLoaded();

  @state()
  private _activeTab: AnalyticsReportTab = "overview";

  @state()
  private _dateRange: DateRange = getPresetDateRange("last30days");

  @state()
  private _compareState: CompareState = { isEnabled: true, preset: "previous" };

  @state()
  private _granularity: TimeSeriesGranularity = "Auto";

  @state()
  private _summary: AnalyticsSummaryDto | null = null;

  @state()
  private _salesResult: TimeSeriesResultDto | null = null;

  @state()
  private _aovResult: TimeSeriesResultDto | null = null;

  @state()
  private _breakdown: SalesBreakdownDto | null = null;

  @state()
  private _bestSellers: BestSellersReportDto | null = null;

  @state()
  private _bestSellersError = "";

  @state()
  private _isLoading = true;

  @state()
  private _isExporting = false;

  @state()
  private _exportingFormat: ReportExportFormat | null = null;

  @state()
  private _exportingBestSellers = false;

  @state()
  private _errorMessage = "";

  @state()
  private _exportErrorMessage = "";

  @state()
  private _currencySymbol = getCurrencySymbol();

  @state()
  private _currencyCode = getCurrencyCode();

  @state()
  private _storeReloadCounter = 0;

  @query("merchello-analytics-tax-report")
  private _taxReportEl?: MerchelloAnalyticsTaxReportElement;

  @query("merchello-analytics-product-report")
  private _productReportEl?: MerchelloAnalyticsProductReportElement;

  @query("merchello-analytics-dimension-report")
  private _dimensionReportEl?: MerchelloAnalyticsDimensionReportElement;

  @query("merchello-analytics-payment-report")
  private _paymentReportEl?: MerchelloAnalyticsPaymentReportElement;

  @query("merchello-analytics-inventory-report")
  private _inventoryReportEl?: MerchelloAnalyticsInventoryReportElement;

  @query("merchello-analytics-cohort-report")
  private _cohortReportEl?: MerchelloAnalyticsCohortReportElement;

  #isConnected = false;
  #loadRequestId = 0;
  #bestSellersRequestId = 0;
  #overviewDirty = true;
  @state() private _activeStoreId: string | null = getActiveStoreId() ?? null;

  #handleStoreChanged = (): void => {
    this._activeStoreId = getActiveStoreId() ?? null;
    this._storeReloadCounter++;
    this._exportErrorMessage = "";
    this._clearOverviewState();
    this.#overviewDirty = true;

    if (!this._hasReportsPermission()) {
      return;
    }

    void this._loadSettings();
    if (this._activeTab === "overview") {
      void this._loadOverviewData();
    }
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._activeStoreId = getActiveStoreId() ?? null;
    this._readTabFromUrl();
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._initializeWorkspace();
  }

  private _readTabFromUrl(): void {
    const tabParam = new URLSearchParams(window.location.search).get("tab") as AnalyticsReportTab | null;
    if (tabParam && VALID_ANALYTICS_TABS.has(tabParam)) {
      this._activeTab = tabParam;
    }
  }

  private _syncTabToUrl(): void {
    const params = new URLSearchParams(window.location.search);
    if (this._activeTab === "overview") {
      params.delete("tab");
    } else {
      params.set("tab", this._activeTab);
    }

    const queryString = params.toString();
    const nextUrl = `${window.location.pathname}${queryString ? `?${queryString}` : ""}${window.location.hash}`;
    const currentUrl = `${window.location.pathname}${window.location.search}${window.location.hash}`;
    if (nextUrl !== currentUrl) {
      window.history.replaceState(window.history.state, "", nextUrl);
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private _hasReportsPermission(): boolean {
    return this.#permissions.has(MERCHELLO_PERMISSIONS.reportsRead);
  }

  private _clearOverviewState(): void {
    this._summary = null;
    this._salesResult = null;
    this._aovResult = null;
    this._breakdown = null;
    this._bestSellers = null;
    this._bestSellersError = "";
    this._errorMessage = "";
  }

  private async _initializeWorkspace(): Promise<void> {
    if (!arePermissionsLoaded()) {
      await getCurrentUserPermissions();
      if (!this.#isConnected) return;
    }

    this._permissionsReady = true;
    if (!this._hasReportsPermission()) {
      this._isLoading = false;
      return;
    }

    void this._loadSettings();
    if (this._activeTab === "overview") {
      void this._loadOverviewData();
    } else {
      this._isLoading = false;
    }
  }

  private async _loadSettings(): Promise<void> {
    const data = await getStoreSettings();
    if (data && this.#isConnected) {
      this._currencySymbol = data.currencySymbol || getCurrencySymbol();
      this._currencyCode = data.currencyCode || getCurrencyCode();
    }
  }

  private _getCompareParams(): {
    compareMode: string;
    comparisonStartDate?: string;
    comparisonEndDate?: string;
  } {
    const compareMode = this._compareState.isEnabled
      ? this._compareState.preset === "previousYear"
        ? "PreviousYear"
        : this._compareState.preset === "custom"
          ? "Custom"
          : "Previous"
      : "None";

    const comparisonStartDate =
      this._compareState.preset === "custom" && this._compareState.customStartDate
        ? formatDateForApi(this._compareState.customStartDate)
        : undefined;

    const comparisonEndDate =
      this._compareState.preset === "custom" && this._compareState.customEndDate
        ? formatDateForApi(this._compareState.customEndDate)
        : undefined;

    return { compareMode, comparisonStartDate, comparisonEndDate };
  }

  private async _loadOverviewData(): Promise<void> {
    if (!this._hasReportsPermission()) {
      this._isLoading = false;
      return;
    }

    const requestId = ++this.#loadRequestId;
    this.#overviewDirty = false;
    this._isLoading = true;
    this._errorMessage = "";
    this._bestSellersError = "";

    const startDate = formatDateForApi(this._dateRange.startDate);
    const endDate = formatDateForApi(this._dateRange.endDate);
    const { compareMode, comparisonStartDate, comparisonEndDate } = this._getCompareParams();

    try {
      const [summaryResult, salesResult, aovResult, breakdownResult, bestSellersResult] = await Promise.all([
        MerchelloApi.getAnalyticsSummary(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, this._granularity),
        MerchelloApi.getSalesTimeSeriesWithTotals(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, this._granularity),
        MerchelloApi.getAovTimeSeriesWithTotals(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, this._granularity),
        MerchelloApi.getSalesBreakdown(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate, this._granularity),
        MerchelloApi.getBestSellersReport(startDate, endDate, 10),
      ]);

      if (!this.#isConnected || requestId !== this.#loadRequestId) return;

      if (summaryResult.error || salesResult.error || aovResult.error || breakdownResult.error) {
        const errors = [
          summaryResult.error,
          salesResult.error,
          aovResult.error,
          breakdownResult.error,
        ].filter(Boolean);
        this._errorMessage =
          errors[0]?.message ?? localizeTerm(this, "merchelloAnalytics_failedToLoad", "Failed to load analytics data");
        this._isLoading = false;
        return;
      }

      this._summary = summaryResult.data ?? null;
      this._salesResult = salesResult.data ?? null;
      this._aovResult = aovResult.data ?? null;
      this._breakdown = breakdownResult.data ?? null;
      if (bestSellersResult.error) {
        this._bestSellers = null;
        this._bestSellersError =
          bestSellersResult.error.message ?? localizeTerm(this, "merchelloAnalytics_failedToLoad", "Failed to load analytics data");
      } else {
        this._bestSellers = bestSellersResult.data ?? null;
        this._bestSellersError = "";
      }
    } catch (error) {
      if (!this.#isConnected || requestId !== this.#loadRequestId) return;
      this._errorMessage =
        error instanceof Error
          ? error.message
          : localizeTerm(this, "merchelloAnalytics_unexpectedError", "An unexpected error occurred");
    } finally {
      if (this.#isConnected && requestId === this.#loadRequestId) {
        this._isLoading = false;
      }
    }
  }

  private async _retryBestSellers(): Promise<void> {
    if (!this._hasReportsPermission()) return;
    const requestId = ++this.#bestSellersRequestId;
    this._bestSellersError = "";

    const startDate = formatDateForApi(this._dateRange.startDate);
    const endDate = formatDateForApi(this._dateRange.endDate);
    const { data, error } = await MerchelloApi.getBestSellersReport(startDate, endDate, 10);

    if (!this.#isConnected || requestId !== this.#bestSellersRequestId) return;

    if (error) {
      this._bestSellersError = error.message;
      return;
    }

    this._bestSellers = data ?? null;
  }

  private _handleDateRangeChange(e: CustomEvent<DateRangeChangeDetail>): void {
    this._dateRange = {
      startDate: e.detail.startDate,
      endDate: e.detail.endDate,
    };
    this._compareState = e.detail.compare;
    this._granularity = e.detail.granularity;

    if (this._activeTab === "overview") {
      void this._loadOverviewData();
    } else {
      this._clearOverviewState();
      this.#overviewDirty = true;
    }
  }

  private _handleTabSelect(tab: AnalyticsReportTab): void {
    this._activeTab = tab;
    this._exportErrorMessage = "";
    this._syncTabToUrl();
    if (tab === "overview" && this.#overviewDirty && this._hasReportsPermission()) {
      void this._loadOverviewData();
    }
  }

  private async _handleReportExport(e: CustomEvent<ReportExportRequestDetail>): Promise<void> {
    if (this._isExporting || !this._hasReportsPermission()) return;

    const explicitReportType = e.detail.reportType;
    const isBestSellersExport = explicitReportType === "BestSellers";

    this._isExporting = true;
    this._exportingFormat = e.detail.format;
    this._exportingBestSellers = isBestSellersExport;
    this._exportErrorMessage = "";

    const startDate = formatDateForApi(this._dateRange.startDate);
    const endDate = formatDateForApi(this._dateRange.endDate);
    const { compareMode, comparisonStartDate, comparisonEndDate } = this._getCompareParams();

    const reportTypeMap: Record<AnalyticsReportTab, ReportExportType> = {
      overview: "SalesBreakdown",
      tax: "TaxLiability",
      products: "ProductPerformance",
      dimensions: "SalesByDimension",
      payments: "PaymentReconciliation",
      inventory: "InventoryValuation",
      cohorts: "CustomerCohorts",
    };

    const reportType = explicitReportType ?? reportTypeMap[this._activeTab];

    const taxQuery = !explicitReportType && this._activeTab === "tax" ? this._taxReportEl?.getExportQuery() : undefined;
    const productQuery = !explicitReportType && this._activeTab === "products" ? this._productReportEl?.getExportQuery() : undefined;
    const dimQuery = !explicitReportType && this._activeTab === "dimensions" ? this._dimensionReportEl?.getExportQuery() : undefined;
    const paymentQuery = !explicitReportType && this._activeTab === "payments" ? this._paymentReportEl?.getExportQuery() : undefined;
    const invQuery = !explicitReportType && this._activeTab === "inventory" ? this._inventoryReportEl?.getExportQuery() : undefined;
    const cohortQuery = !explicitReportType && this._activeTab === "cohorts" ? this._cohortReportEl?.getExportQuery() : undefined;

    try {
      const { data, error } = await MerchelloApi.downloadAnalyticsReportExport({
        reportType,
        format: e.detail.format,
        startDate,
        endDate,
        compareMode,
        comparisonStartDate,
        comparisonEndDate,
        granularity: this._granularity,
        take: isBestSellersExport ? 100 : undefined,
        countryCode: taxQuery?.countryCode,
        regionCode: taxQuery?.regionCode,
        taxGroupId: taxQuery?.taxGroupId,
        taxStatus: taxQuery?.taxStatus,
        groupBy: productQuery?.groupBy,
        dimension: dimQuery?.dimension,
        paymentProviderAlias: paymentQuery?.paymentProviderAlias,
        currencyCode: paymentQuery?.currencyCode,
        warehouseId: invQuery?.warehouseId,
        filter: invQuery?.filter,
        deadStockDays: invQuery?.deadStockDays,
        maxCohortMonths: cohortQuery?.maxCohortMonths,
        search: productQuery?.search ?? invQuery?.search,
        sortBy: taxQuery?.sortBy ?? productQuery?.sortBy ?? dimQuery?.sortBy ?? paymentQuery?.sortBy ?? invQuery?.sortBy,
        sortDir: taxQuery?.sortDir ?? productQuery?.sortDir ?? dimQuery?.sortDir ?? paymentQuery?.sortDir ?? invQuery?.sortDir,
      });

      if (!this.#isConnected) return;

      if (error || !data) {
        this._exportErrorMessage =
          error?.message ?? localizeTerm(this, "merchelloAnalytics_exportFailed", "Failed to export report");
        return;
      }

      triggerBlobDownload(data.blob, data.filename);
    } finally {
      if (this.#isConnected) {
        this._isExporting = false;
        this._exportingFormat = null;
        this._exportingBestSellers = false;
      }
    }
  }

  private _formatCurrency(value: number): string {
    return formatCurrency(value, this._currencyCode, this._currencySymbol);
  }

  private _formatPercent(value: number): string {
    return `${formatNumber(value, 1)}%`;
  }

  private _formatNumber(value: number): string {
    return formatNumber(value);
  }

  private _renderKpiCards(): unknown {
    const isLoading = this._isLoading || !this._summary;
    const showChange = this._compareState.isEnabled;

    return html`
      <div class="kpi-grid">
        <merchello-analytics-kpi-card
          label=${localizeTerm(this, "merchelloAnalytics_grossSales", "Gross sales")}
          value=${isLoading ? "—" : this._formatCurrency(this._summary!.grossSales)}
          change=${this._summary?.grossSalesChange ?? 0}
          .sparklineData=${this._summary?.grossSalesSparkline ?? []}
          ?isLoading=${isLoading}
          ?showChange=${showChange}>
        </merchello-analytics-kpi-card>

        <merchello-analytics-kpi-card
          label=${localizeTerm(this, "merchelloAnalytics_returningCustomerRate", "Returning customer rate")}
          value=${isLoading ? "—" : this._formatPercent(this._summary!.returningCustomerRate)}
          change=${this._summary?.returningCustomerRateChange ?? 0}
          .sparklineData=${this._summary?.returningCustomerSparkline ?? []}
          ?isLoading=${isLoading}
          ?showChange=${showChange}>
        </merchello-analytics-kpi-card>

        <merchello-analytics-kpi-card
          label=${localizeTerm(this, "merchelloAnalytics_ordersFulfilled", "Orders fulfilled")}
          value=${isLoading ? "—" : this._formatNumber(this._summary!.ordersFulfilled)}
          change=${this._summary?.ordersFulfilledChange ?? 0}
          .sparklineData=${this._summary?.ordersFulfilledSparkline ?? []}
          ?isLoading=${isLoading}
          ?showChange=${showChange}>
        </merchello-analytics-kpi-card>

        <merchello-analytics-kpi-card
          label=${localizeTerm(this, "merchello_orders", "Orders")}
          value=${isLoading ? "—" : this._formatNumber(this._summary!.totalOrders)}
          change=${this._summary?.totalOrdersChange ?? 0}
          .sparklineData=${this._summary?.totalOrdersSparkline ?? []}
          ?isLoading=${isLoading}
          ?showChange=${showChange}>
        </merchello-analytics-kpi-card>
      </div>
    `;
  }

  private _renderOverviewTab(): unknown {
    if (this._errorMessage) {
      return this._renderError();
    }

    const showComparison = this._compareState.isEnabled;
    const effectiveGranularity =
      normalizeTimeSeriesGranularity(this._salesResult?.granularity) ?? this._granularity;
    const aovGranularity =
      normalizeTimeSeriesGranularity(this._aovResult?.granularity) ?? effectiveGranularity;

    return html`
      ${this._renderKpiCards()}

      <merchello-analytics-line-chart
        headline=${localizeTerm(this, "merchelloAnalytics_totalSalesOverTime", "Total sales over time")}
        valuePrefix=${this._currencySymbol}
        currencyCode=${this._currencyCode}
        granularity=${effectiveGranularity}
        .data=${this._salesResult?.dataPoints ?? []}
        .periodTotal=${this._salesResult?.periodTotal}
        .percentChange=${this._salesResult?.percentChange}
        ?isLoading=${this._isLoading}
        ?showComparison=${showComparison}>
      </merchello-analytics-line-chart>

      <div class="bottom-section">
        <merchello-analytics-line-chart
          headline=${localizeTerm(this, "merchelloAnalytics_aovOverTime", "Average order value over time")}
          valuePrefix=${this._currencySymbol}
          currencyCode=${this._currencyCode}
          granularity=${aovGranularity}
          .data=${this._aovResult?.dataPoints ?? []}
          .periodTotal=${this._aovResult?.periodTotal}
          .percentChange=${this._aovResult?.percentChange}
          ?isLoading=${this._isLoading}
          ?showComparison=${showComparison}>
        </merchello-analytics-line-chart>

        <merchello-analytics-breakdown
          .data=${this._breakdown}
          currencySymbol=${this._currencySymbol}
          currencyCode=${this._currencyCode}
          ?isLoading=${this._isLoading}
          ?showChange=${showComparison}>
        </merchello-analytics-breakdown>
      </div>

      <merchello-analytics-best-sellers
        .data=${this._bestSellers}
        currencySymbol=${this._currencySymbol}
        currencyCode=${this._currencyCode}
        errorMessage=${this._bestSellersError}
        ?isLoading=${this._isLoading}
        ?isExporting=${this._isExporting}
        .exportingFormat=${this._exportingBestSellers ? this._exportingFormat : null}
        @best-sellers-export=${this._handleReportExport}
        @view-all-products=${() => this._handleTabSelect("products")}
        @retry-best-sellers=${() => this._retryBestSellers()}>
      </merchello-analytics-best-sellers>

      <merchello-analytics-widgets-slot
        .storeId=${this._activeStoreId}
        .timeframe=${{
          startDate: formatDateForApi(this._dateRange.startDate),
          endDate: formatDateForApi(this._dateRange.endDate),
        }}>
      </merchello-analytics-widgets-slot>
    `;
  }

  private _renderActiveTabContent(): unknown {
    const startDate = formatDateForApi(this._dateRange.startDate);
    const endDate = formatDateForApi(this._dateRange.endDate);

    switch (this._activeTab) {
      case "tax":
        return html`
          <merchello-analytics-tax-report
            startDate=${startDate}
            endDate=${endDate}
            currencyCode=${this._currencyCode}
            currencySymbol=${this._currencySymbol}
            .reloadTrigger=${this._storeReloadCounter}>
          </merchello-analytics-tax-report>
        `;
      case "products":
        return html`
          <merchello-analytics-product-report
            startDate=${startDate}
            endDate=${endDate}
            currencyCode=${this._currencyCode}
            currencySymbol=${this._currencySymbol}
            .reloadTrigger=${this._storeReloadCounter}>
          </merchello-analytics-product-report>
        `;
      case "dimensions":
        return html`
          <merchello-analytics-dimension-report
            startDate=${startDate}
            endDate=${endDate}
            currencyCode=${this._currencyCode}
            currencySymbol=${this._currencySymbol}
            .reloadTrigger=${this._storeReloadCounter}>
          </merchello-analytics-dimension-report>
        `;
      case "payments":
        return html`
          <merchello-analytics-payment-report
            startDate=${startDate}
            endDate=${endDate}
            currencyCode=${this._currencyCode}
            currencySymbol=${this._currencySymbol}
            .reloadTrigger=${this._storeReloadCounter}>
          </merchello-analytics-payment-report>
        `;
      case "inventory":
        return html`
          <merchello-analytics-inventory-report
            startDate=${startDate}
            endDate=${endDate}
            currencyCode=${this._currencyCode}
            currencySymbol=${this._currencySymbol}
            .reloadTrigger=${this._storeReloadCounter}>
          </merchello-analytics-inventory-report>
        `;
      case "cohorts":
        return html`
          <merchello-analytics-cohort-report
            startDate=${startDate}
            endDate=${endDate}
            currencyCode=${this._currencyCode}
            currencySymbol=${this._currencySymbol}
            .reloadTrigger=${this._storeReloadCounter}>
          </merchello-analytics-cohort-report>
        `;
      default:
        return this._renderOverviewTab();
    }
  }

  private _renderError(): unknown {
    const retryLabel = localizeTerm(this, "merchelloCommon_retry", "Retry");
    return html`
      <uui-box role="alert">
        <div class="error-state">
          <uui-icon name="icon-alert"></uui-icon>
          <p>${this._errorMessage}</p>
          <uui-button
            look="secondary"
            @click=${() => this._loadOverviewData()}
            label=${retryLabel}>
            ${retryLabel}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  private _renderAccessDenied(): unknown {
    return html`
      <uui-box headline=${localizeTerm(this, "merchelloAnalytics_accessDeniedHeadline", "Access restricted")}>
        <div class="error-state" role="status">
          <uui-icon name="icon-lock"></uui-icon>
          <p>${localizeTerm(this, "merchelloAnalytics_accessDeniedMessage", "You do not have permission to view analytics and financial reports. Contact an administrator to request the Reports Read permission.")}</p>
        </div>
      </uui-box>
    `;
  }

  override render() {
    if (!this._permissionsReady) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="analytics-content layout-container">
            <uui-box>
              <div class="error-state"><uui-loader></uui-loader></div>
            </uui-box>
          </div>
        </umb-body-layout>
      `;
    }

    if (!this._hasReportsPermission()) {
      return html`
        <umb-body-layout header-fit-height main-no-padding>
          <div class="analytics-content layout-container">
            ${this._renderAccessDenied()}
          </div>
        </umb-body-layout>
      `;
    }

    const tabs: Array<[AnalyticsReportTab, string, string]> = [
      ["overview", "merchelloAnalytics_tabOverview", "Overview"],
      ["tax", "merchelloAnalytics_tabTaxLiability", "Tax liability"],
      ["products", "merchelloAnalytics_tabProducts", "Products & SKUs"],
      ["dimensions", "merchelloAnalytics_tabSalesDimensions", "Sales breakdown"],
      ["payments", "merchelloAnalytics_tabPaymentsFx", "Payments & FX"],
      ["inventory", "merchelloAnalytics_tabInventory", "Inventory"],
      ["cohorts", "merchelloAnalytics_tabCustomersCohorts", "Customers & cohorts"],
    ];

    const activeTabMeta = tabs.find(([id]) => id === this._activeTab) ?? tabs[0];
    const activeExportDatasetLabel = this._activeTab === "overview"
      ? localizeTerm(this, "merchelloAnalytics_salesBreakdownDataset", "Sales Breakdown")
      : localizeTerm(this, activeTabMeta[1], activeTabMeta[2]);
    const exportScopeLabel = this._activeTab === "overview"
      ? localizeTerm(this, "merchelloAnalytics_exportSalesBreakdown", "Export Sales Breakdown")
      : "";
    const dismissLabel = localizeTerm(this, "merchelloAnalytics_dismiss", "Dismiss");

    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="analytics-content layout-container">
          <merchello-analytics-header
            .dateRange=${this._dateRange}
            .compareState=${this._compareState}
            granularity=${this._granularity}
            activeTabLabel=${activeExportDatasetLabel}
            exportScopeLabel=${exportScopeLabel}
            ?showCompareControls=${this._activeTab === "overview"}
            ?isExporting=${this._isExporting}
            .exportingFormat=${!this._exportingBestSellers ? this._exportingFormat : null}
            @date-range-change=${this._handleDateRangeChange}
            @report-export=${this._handleReportExport}>
          </merchello-analytics-header>

          ${this._exportErrorMessage
            ? html`
                <div class="export-error" role="alert">
                  <uui-icon name="icon-alert"></uui-icon>
                  <span class="export-error-text">${this._exportErrorMessage}</span>
                  <uui-button
                    compact
                    look="default"
                    class="export-error-dismiss"
                    @click=${() => { this._exportErrorMessage = ""; }}
                    label=${dismissLabel}>
                    <uui-icon name="icon-remove"></uui-icon>
                  </uui-button>
                </div>
              `
            : ""}

          <uui-tab-group class="report-tabs">
            ${tabs.map(([id, key, fallback]) => {
              const label = localizeTerm(this, key, fallback);
              return html`
                <uui-tab
                  label=${label}
                  ?active=${this._activeTab === id}
                  @click=${() => this._handleTabSelect(id)}>
                  ${label}
                </uui-tab>
              `;
            })}
          </uui-tab-group>

          ${this._renderActiveTabContent()}
        </div>
      </umb-body-layout>
    `;
  }

  static override styles = [
    collectionLayoutStyles,
    css`
      :host {
        display: block;
        height: 100%;
      }

      .report-tabs {
        --uui-tab-divider: var(--uui-color-border);
        border-bottom: 1px solid var(--uui-color-border);
      }

      .export-error {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3) var(--uui-size-space-4);
        border-radius: var(--uui-border-radius);
        background: color-mix(in srgb, var(--uui-color-danger) 12%, transparent);
        color: var(--uui-color-danger-standalone);
        font-size: var(--uui-type-small-size);
      }

      .export-error-text {
        flex: 1 1 auto;
      }

      .export-error-dismiss {
        flex-shrink: 0;
      }

      .kpi-grid {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
        gap: var(--uui-size-space-4);
      }

      .bottom-section {
        display: grid;
        grid-template-columns: 1fr 1fr;
        gap: var(--uui-size-space-4);
      }

      @media (max-width: 1200px) {
        .bottom-section {
          grid-template-columns: 1fr;
        }
      }

      .error-state {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        padding: var(--uui-size-space-6);
        text-align: center;
        gap: var(--uui-size-space-3);
      }

      .error-state uui-icon {
        font-size: 32px;
        color: var(--uui-color-danger);
      }

      .error-state p {
        color: var(--uui-color-text-alt);
        margin: 0;
      }
    `,
  ];
}

export default MerchelloAnalyticsWorkspaceElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-workspace": MerchelloAnalyticsWorkspaceElement;
  }
}
