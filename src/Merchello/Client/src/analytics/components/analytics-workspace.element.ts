import {
  LitElement,
  html,
  css,
  customElement,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { localizeTerm } from "@localization/utils/localize.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings } from "@api/store-settings.js";
import { getActiveStoreId, MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import type {
  AnalyticsSummaryDto,
  TimeSeriesResultDto,
  SalesBreakdownDto,
  DateRange,
  CompareState,
  DateRangeChangeDetail,
} from "@analytics/types/analytics.types.js";

// Import child components
import "@analytics/components/analytics-header.element.js";
import "@analytics/components/analytics-kpi-card.element.js";
import "@analytics/components/analytics-line-chart.element.js";
import "@analytics/components/analytics-breakdown.element.js";
import "@extensions/components/merchello-extension-slots.element.js";
import { collectionLayoutStyles } from "@shared/styles/collection-layout.styles.js";

@customElement("merchello-analytics-workspace")
export class MerchelloAnalyticsWorkspaceElement extends UmbElementMixin(LitElement) {
  @state()
  private _dateRange: DateRange = this._getDefaultDateRange();

  @state()
  private _compareState: CompareState = { isEnabled: true, preset: "previous" };

  @state()
  private _summary: AnalyticsSummaryDto | null = null;

  @state()
  private _salesResult: TimeSeriesResultDto | null = null;

  @state()
  private _aovResult: TimeSeriesResultDto | null = null;

  @state()
  private _breakdown: SalesBreakdownDto | null = null;

  @state()
  private _isLoading = true;

  @state()
  private _errorMessage = "";

  @state()
  private _currencySymbol = getCurrencySymbol();

  @state()
  private _currencyCode = getCurrencyCode();

  #isConnected = false;
  #loadRequestId = 0;
  @state() private _activeStoreId: string | null = getActiveStoreId() ?? null;

  #handleStoreChanged = (): void => {
    this._activeStoreId = getActiveStoreId() ?? null;
    void this._loadSettings();
    void this._loadAllData();
  };

  private _getDefaultDateRange(): DateRange {
    const end = new Date();
    const start = new Date();
    start.setDate(start.getDate() - 30);
    return { startDate: start, endDate: end };
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._activeStoreId = getActiveStoreId() ?? null;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    this._loadSettings();
    this._loadAllData();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  private async _loadSettings(): Promise<void> {
    const data = await getStoreSettings();
    if (data && this.#isConnected) {
      this._currencySymbol = data.currencySymbol || getCurrencySymbol();
      this._currencyCode = data.currencyCode || getCurrencyCode();
    }
  }

  private async _loadAllData(): Promise<void> {
    const requestId = ++this.#loadRequestId;
    this._isLoading = true;
    this._errorMessage = "";

    const startDate = this._formatDateForApi(this._dateRange.startDate);
    const endDate = this._formatDateForApi(this._dateRange.endDate);

    // Build comparison parameters from compare state
    const compareMode = this._compareState.isEnabled
      ? this._compareState.preset === "previousYear" ? "PreviousYear"
        : this._compareState.preset === "custom" ? "Custom"
        : "Previous"
      : "None";

    const comparisonStartDate = this._compareState.preset === "custom" && this._compareState.customStartDate
      ? this._formatDateForApi(this._compareState.customStartDate)
      : undefined;

    const comparisonEndDate = this._compareState.preset === "custom" && this._compareState.customEndDate
      ? this._formatDateForApi(this._compareState.customEndDate)
      : undefined;

    try {
      // Load all data in parallel - using WithTotals variants for backend-calculated aggregates
      const [summaryResult, salesResult, aovResult, breakdownResult] = await Promise.all([
        MerchelloApi.getAnalyticsSummary(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate),
        MerchelloApi.getSalesTimeSeriesWithTotals(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate),
        MerchelloApi.getAovTimeSeriesWithTotals(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate),
        MerchelloApi.getSalesBreakdown(startDate, endDate, compareMode, comparisonStartDate, comparisonEndDate),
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

  private _formatDateForApi(date: Date): string {
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    return `${year}-${month}-${day}`;
  }

  private _handleDateRangeChange(e: CustomEvent<DateRangeChangeDetail>): void {
    this._dateRange = {
      startDate: e.detail.startDate,
      endDate: e.detail.endDate,
    };
    this._compareState = e.detail.compare;
    this._loadAllData();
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

  private _renderCharts(): unknown {
    const showComparison = this._compareState.isEnabled;

    return html`
      <merchello-analytics-line-chart
        headline=${localizeTerm(this, "merchelloAnalytics_totalSalesOverTime", "Total sales over time")}
        valuePrefix=${this._currencySymbol}
        currencyCode=${this._currencyCode}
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
    `;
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
            @click=${() => this._loadAllData()}
            label=${retryLabel}>
            ${retryLabel}
          </uui-button>
        </div>
      </uui-box>
    `;
  }

  override render() {
    return html`
      <umb-body-layout header-fit-height main-no-padding>
        <div class="analytics-content layout-container">
          <merchello-analytics-header
            .dateRange=${this._dateRange}
            .compareState=${this._compareState}
            @date-range-change=${this._handleDateRangeChange}>
          </merchello-analytics-header>

          ${this._errorMessage
            ? this._renderError()
            : html`
                ${this._renderKpiCards()}
                ${this._renderCharts()}
                <merchello-analytics-widgets-slot
                  .storeId=${this._activeStoreId}
                  .timeframe=${{
                    startDate: this._formatDateForApi(this._dateRange.startDate),
                    endDate: this._formatDateForApi(this._dateRange.endDate),
                  }}>
                </merchello-analytics-widgets-slot>
              `}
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
