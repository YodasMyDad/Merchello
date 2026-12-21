import {
  LitElement,
  html,
  css,
  nothing,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";
import type {
  DateRange,
  DateRangePreset,
  ComparePreset,
  CompareState,
  DateRangeChangeDetail,
  TimeSeriesGranularity,
  ReportExportFormat,
  ReportExportRequestDetail,
} from "@analytics/types/analytics.types.js";
import {
  formatDateForApi,
  getInclusiveDayCount,
  getPresetDateRange,
  MAX_ANALYTICS_DATE_RANGE_DAYS,
} from "@analytics/utils/date-range.utils.js";

@customElement("merchello-analytics-header")
export class MerchelloAnalyticsHeader extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  dateRange: DateRange = getPresetDateRange("last30days");

  @property({ type: String })
  preset: DateRangePreset = "last30days";

  @property({ type: Object })
  compareState: CompareState = { isEnabled: true, preset: "previous" };

  @property({ type: String })
  granularity: TimeSeriesGranularity = "Auto";

  @property({ type: Boolean })
  showCompareControls = true;

  @property({ type: Boolean })
  isExporting = false;

  @property({ type: String })
  exportingFormat: ReportExportFormat | null = null;

  @property({ type: String })
  activeTabLabel = "";

  @property({ type: String })
  exportScopeLabel = "";

  @state()
  private _activePreset: DateRangePreset = "last30days";

  @state()
  private _showCustomPicker = false;

  @state()
  private _customStartDate = "";

  @state()
  private _customEndDate = "";

  @state()
  private _compareEnabled = true;

  @state()
  private _comparePreset: ComparePreset = "previous";

  @state()
  private _compareCustomStartDate = "";

  @state()
  private _compareCustomEndDate = "";

  @state()
  private _showCompareCustomPicker = false;

  @state()
  private _customDateError: string | null = null;

  @state()
  private _compareCustomDateError: string | null = null;

  private _compareCustomEditedByUser = false;

  protected override willUpdate(changedProps: Map<string | number | symbol, unknown>): void {
    super.willUpdate(changedProps);
    if (changedProps.has("preset") && this.preset) {
      this._activePreset = this.preset;
      this._showCustomPicker = this.preset === "custom";
      if (this.preset === "custom" && this.dateRange) {
        this._customStartDate = formatDateForApi(this.dateRange.startDate);
        this._customEndDate = formatDateForApi(this.dateRange.endDate);
      }
    }
    if (changedProps.has("compareState") && this.compareState) {
      this._compareEnabled = this.compareState.isEnabled;
      this._comparePreset = this.compareState.preset;
      this._showCompareCustomPicker = this.compareState.preset === "custom";
      if (this.compareState.customStartDate) {
        this._compareCustomStartDate = formatDateForApi(this.compareState.customStartDate);
      }
      if (this.compareState.customEndDate) {
        this._compareCustomEndDate = formatDateForApi(this.compareState.customEndDate);
      }
    }
  }

  private _formatDateRange(): string {
    const locale = getActiveBackofficeLocale(this);
    const options: Intl.DateTimeFormatOptions = {
      month: "short",
      day: "numeric",
      year: "numeric",
    };

    const start = this.dateRange.startDate.toLocaleDateString(locale, options);
    const end = this.dateRange.endDate.toLocaleDateString(locale, options);

    if (this._isSameDay(this.dateRange.startDate, this.dateRange.endDate)) {
      return start;
    }

    return `${start} – ${end}`;
  }

  private _formatComparisonDateRange(): string {
    if (!this._compareEnabled) return "";

    const locale = getActiveBackofficeLocale(this);
    const options: Intl.DateTimeFormatOptions = {
      month: "short",
      day: "numeric",
      year: "numeric",
    };

    if (this._comparePreset === "previous") {
      const periodDays = getInclusiveDayCount(this.dateRange.startDate, this.dateRange.endDate);
      const compEnd = new Date(this.dateRange.startDate);
      compEnd.setDate(compEnd.getDate() - 1);
      const compStart = new Date(compEnd);
      compStart.setDate(compStart.getDate() - periodDays + 1);
      return localizeTerm(
        this,
        "merchelloAnalytics_compareVsRange",
        "vs %0% – %1%",
        compStart.toLocaleDateString(locale, options),
        compEnd.toLocaleDateString(locale, options)
      );
    }

    if (this._comparePreset === "previousYear") {
      const compStart = new Date(this.dateRange.startDate);
      compStart.setFullYear(compStart.getFullYear() - 1);
      const compEnd = new Date(this.dateRange.endDate);
      compEnd.setFullYear(compEnd.getFullYear() - 1);
      return localizeTerm(
        this,
        "merchelloAnalytics_compareVsRange",
        "vs %0% – %1%",
        compStart.toLocaleDateString(locale, options),
        compEnd.toLocaleDateString(locale, options)
      );
    }

    if (this._comparePreset === "custom" && this._compareCustomStartDate && this._compareCustomEndDate) {
      const compStart = this._parseLocalDate(this._compareCustomStartDate);
      const compEnd = this._parseLocalDate(this._compareCustomEndDate);
      return localizeTerm(
        this,
        "merchelloAnalytics_compareVsRange",
        "vs %0% – %1%",
        compStart.toLocaleDateString(locale, options),
        compEnd.toLocaleDateString(locale, options)
      );
    }

    return "";
  }

  private _isSameDay(date1: Date, date2: Date): boolean {
    return (
      date1.getFullYear() === date2.getFullYear() &&
      date1.getMonth() === date2.getMonth() &&
      date1.getDate() === date2.getDate()
    );
  }

  private _handlePresetClick(preset: DateRangePreset): void {
    this._activePreset = preset;
    this._showCustomPicker = preset === "custom";
    this._customDateError = null;

    if (preset === "custom") {
      if (!this._customStartDate) {
        this._customStartDate = formatDateForApi(this.dateRange.startDate);
      }
      if (!this._customEndDate) {
        this._customEndDate = formatDateForApi(this.dateRange.endDate);
      }
    } else {
      const { startDate, endDate } = getPresetDateRange(preset);
      if (this._comparePreset === "custom" && !this._compareCustomEditedByUser) {
        this._populateDefaultCompareCustomDates(startDate, endDate);
      }
      this._emitDateRangeChange(startDate, endDate, preset);
    }
  }

  private _populateDefaultCompareCustomDates(startDate: Date, endDate: Date): void {
    const periodDays = getInclusiveDayCount(startDate, endDate);
    const compEnd = new Date(startDate);
    compEnd.setDate(compEnd.getDate() - 1);
    const compStart = new Date(compEnd);
    compStart.setDate(compStart.getDate() - periodDays + 1);
    this._compareCustomStartDate = formatDateForApi(compStart);
    this._compareCustomEndDate = formatDateForApi(compEnd);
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
    const startStr = this._customStartDate || formatDateForApi(this.dateRange.startDate);
    const endStr = this._customEndDate || formatDateForApi(this.dateRange.endDate);
    this._customStartDate = startStr;
    this._customEndDate = endStr;

    if (startStr && endStr) {
      const startDate = this._parseLocalDate(startStr);
      const endDate = this._parseLocalDate(endStr);

      if (startDate > endDate) {
        this._customDateError = localizeTerm(
          this,
          "merchelloAnalytics_startBeforeEndError",
          "Start date must be before or equal to end date."
        );
        return;
      }

      if (getInclusiveDayCount(startDate, endDate) > MAX_ANALYTICS_DATE_RANGE_DAYS) {
        this._customDateError = localizeTerm(
          this,
          "merchelloAnalytics_maxRangeError",
          "Date range cannot exceed 730 days."
        );
        return;
      }

      this._customDateError = null;
      if (this._comparePreset === "custom" && !this._compareCustomEditedByUser) {
        this._populateDefaultCompareCustomDates(startDate, endDate);
      }
      this._emitDateRangeChange(startDate, endDate, "custom");
    }
  }

  private _handleCompareToggle(e: Event): void {
    const toggle = e.target as HTMLInputElement;
    this._compareEnabled = toggle.checked;
    this._emitCurrentState();
  }

  private _handleComparePreset(preset: ComparePreset): void {
    this._comparePreset = preset;
    this._showCompareCustomPicker = preset === "custom";
    this._compareCustomDateError = null;

    if (preset === "custom") {
      if (!this._compareCustomStartDate || !this._compareCustomEndDate) {
        this._populateDefaultCompareCustomDates(this.dateRange.startDate, this.dateRange.endDate);
      }
      this._emitCurrentState();
    } else {
      this._emitCurrentState();
    }
  }

  private _handleCompareCustomStartChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._compareCustomStartDate = input.value;
    this._compareCustomEditedByUser = true;
    this._tryApplyCompareCustomRange();
  }

  private _handleCompareCustomEndChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._compareCustomEndDate = input.value;
    this._compareCustomEditedByUser = true;
    this._tryApplyCompareCustomRange();
  }

  private _tryApplyCompareCustomRange(): void {
    if (this._compareCustomStartDate && this._compareCustomEndDate) {
      const startDate = this._parseLocalDate(this._compareCustomStartDate);
      const endDate = this._parseLocalDate(this._compareCustomEndDate);

      if (startDate > endDate) {
        this._compareCustomDateError = localizeTerm(
          this,
          "merchelloAnalytics_compareStartBeforeEndError",
          "Comparison start date must be before or equal to end date."
        );
        return;
      }

      if (getInclusiveDayCount(startDate, endDate) > MAX_ANALYTICS_DATE_RANGE_DAYS) {
        this._compareCustomDateError = localizeTerm(
          this,
          "merchelloAnalytics_maxRangeError",
          "Date range cannot exceed 730 days."
        );
        return;
      }

      this._compareCustomDateError = null;
      this._emitCurrentState();
    }
  }

  private _handleGranularityChange(e: Event): void {
    const select = e.target as HTMLSelectElement;
    const value = select.value as TimeSeriesGranularity;
    if (value) {
      this.granularity = value;
      this._emitCurrentState();
    }
  }

  private _handleExport(format: ReportExportFormat): void {
    this.dispatchEvent(
      new CustomEvent<ReportExportRequestDetail>("report-export", {
        detail: { format },
        bubbles: true,
        composed: true,
      })
    );
  }

  private _getCompareState(): CompareState {
    return {
      isEnabled: this._compareEnabled,
      preset: this._comparePreset,
      customStartDate: this._compareCustomStartDate
        ? this._parseLocalDate(this._compareCustomStartDate)
        : undefined,
      customEndDate: this._compareCustomEndDate
        ? this._parseLocalDate(this._compareCustomEndDate)
        : undefined,
    };
  }

  private _emitCurrentState(): void {
    this._emitDateRangeChange(
      this.dateRange.startDate,
      this.dateRange.endDate,
      this._activePreset,
    );
  }

  private _emitDateRangeChange(startDate: Date, endDate: Date, preset: DateRangePreset): void {
    this.dispatchEvent(
      new CustomEvent<DateRangeChangeDetail>("date-range-change", {
        detail: {
          startDate,
          endDate,
          preset,
          compare: this._getCompareState(),
          granularity: this.granularity,
        },
        bubbles: true,
        composed: true,
      })
    );
  }

  private _parseLocalDate(dateStr: string): Date {
    const match = /^(\d{4})-(\d{2})-(\d{2})$/.exec(dateStr);
    if (match) {
      return new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3]));
    }
    return new Date(dateStr);
  }

  private _getGranularityOptions(): Array<{ name: string; value: TimeSeriesGranularity; selected: boolean }> {
    const options: Array<[TimeSeriesGranularity, string, string]> = [
      ["Auto", "merchelloAnalytics_granularityAuto", "Auto"],
      ["Hourly", "merchelloAnalytics_granularityHourly", "Hourly"],
      ["Daily", "merchelloAnalytics_granularityDaily", "Daily"],
      ["Weekly", "merchelloAnalytics_granularityWeekly", "Weekly"],
      ["Monthly", "merchelloAnalytics_granularityMonthly", "Monthly"],
    ];

    return options.map(([value, key, fallback]) => ({
      name: localizeTerm(this, key, fallback),
      value,
      selected: this.granularity === value,
    }));
  }

  override render() {
    const comparisonLabel = this._formatComparisonDateRange();
    const todayLabel = localizeTerm(this, "merchelloAnalytics_today", "Today");
    const last7DaysLabel = localizeTerm(this, "merchelloAnalytics_last7Days", "Last 7 days");
    const last30DaysLabel = localizeTerm(this, "merchelloAnalytics_last30Days", "Last 30 days");
    const thisMonthLabel = localizeTerm(this, "merchelloAnalytics_thisMonth", "This month");
    const lastMonthLabel = localizeTerm(this, "merchelloAnalytics_lastMonth", "Last month");
    const customLabel = localizeTerm(this, "merchelloAnalytics_custom", "Custom");
    const compareLabel = localizeTerm(this, "merchelloAnalytics_compare", "Compare");
    const previousPeriodLabel = localizeTerm(this, "merchelloAnalytics_previousPeriod", "Previous period");
    const previousYearLabel = localizeTerm(this, "merchelloAnalytics_previousYear", "Previous year");
    const toLabel = localizeTerm(this, "merchelloAnalytics_dateRangeTo", "to");
    const granularityLabel = localizeTerm(this, "merchelloAnalytics_granularity", "Granularity");
    const exportCsvLabel = localizeTerm(this, "merchelloAnalytics_exportCsv", "Export CSV");
    const exportXlsxLabel = localizeTerm(this, "merchelloAnalytics_exportXlsx", "Export XLSX");
    const csvShortLabel = localizeTerm(this, "merchelloAnalytics_formatCsv", "CSV");
    const xlsxShortLabel = localizeTerm(this, "merchelloAnalytics_formatXlsx", "XLSX");
    const currentStartValue = this._customStartDate || formatDateForApi(this.dateRange.startDate);
    const currentEndValue = this._customEndDate || formatDateForApi(this.dateRange.endDate);

    return html`
      <div class="header">
        <div class="top-bar">
          <div class="controls">
            <div class="preset-buttons">
              <uui-button
                look=${this._activePreset === "today" ? "primary" : "secondary"}
                compact
                @click=${() => this._handlePresetClick("today")}
                label=${todayLabel}>
                ${todayLabel}
              </uui-button>
              <uui-button
                look=${this._activePreset === "last7days" ? "primary" : "secondary"}
                compact
                @click=${() => this._handlePresetClick("last7days")}
                label=${last7DaysLabel}>
                ${last7DaysLabel}
              </uui-button>
              <uui-button
                look=${this._activePreset === "last30days" ? "primary" : "secondary"}
                compact
                @click=${() => this._handlePresetClick("last30days")}
                label=${last30DaysLabel}>
                ${last30DaysLabel}
              </uui-button>
              <uui-button
                look=${this._activePreset === "thisMonth" ? "primary" : "secondary"}
                compact
                @click=${() => this._handlePresetClick("thisMonth")}
                label=${thisMonthLabel}>
                ${thisMonthLabel}
              </uui-button>
              <uui-button
                look=${this._activePreset === "lastMonth" ? "primary" : "secondary"}
                compact
                @click=${() => this._handlePresetClick("lastMonth")}
                label=${lastMonthLabel}>
                ${lastMonthLabel}
              </uui-button>
              <uui-button
                look=${this._activePreset === "custom" ? "primary" : "secondary"}
                compact
                @click=${() => this._handlePresetClick("custom")}
                label=${customLabel}>
                ${customLabel}
              </uui-button>
            </div>

            ${this._showCustomPicker
              ? html`
                  <div class="custom-picker">
                    <uui-input
                      type="date"
                      .value=${currentStartValue}
                      max=${currentEndValue || nothing}
                      @change=${this._handleCustomStartChange}
                      label=${localizeTerm(this, "merchelloAnalytics_startDate", "Start date")}>
                    </uui-input>
                    <span class="date-separator">${toLabel}</span>
                    <uui-input
                      type="date"
                      .value=${currentEndValue}
                      min=${currentStartValue || nothing}
                      @change=${this._handleCustomEndChange}
                      label=${localizeTerm(this, "merchelloAnalytics_endDate", "End date")}>
                    </uui-input>
                    ${this._customDateError
                      ? html`<span class="date-error" role="alert">${this._customDateError}</span>`
                      : ""}
                  </div>
                `
              : html`
                  <div class="date-display">
                    <uui-icon name="icon-calendar"></uui-icon>
                    <span>${this._formatDateRange()}</span>
                  </div>
                `}
          </div>

          <div class="export-actions">
            ${this.exportScopeLabel
              ? html`<span class="export-scope-label">${this.exportScopeLabel}:</span>`
              : nothing}
            <uui-button
              look="outline"
              compact
              .state=${this.isExporting && this.exportingFormat === "csv" ? "waiting" : undefined}
              ?disabled=${this.isExporting}
              @click=${() => this._handleExport("csv")}
              title=${this.activeTabLabel
                ? localizeTerm(this, "merchelloAnalytics_exportReportCsvLabel", "Export %0% as CSV", this.activeTabLabel)
                : exportCsvLabel}
              label=${this.activeTabLabel
                ? localizeTerm(this, "merchelloAnalytics_exportReportCsvLabel", "Export %0% as CSV", this.activeTabLabel)
                : exportCsvLabel}>
              <uui-icon name="icon-download-alt"></uui-icon>
              ${this.exportScopeLabel ? csvShortLabel : exportCsvLabel}
            </uui-button>
            <uui-button
              look="secondary"
              compact
              .state=${this.isExporting && this.exportingFormat === "xlsx" ? "waiting" : undefined}
              ?disabled=${this.isExporting}
              @click=${() => this._handleExport("xlsx")}
              title=${this.activeTabLabel
                ? localizeTerm(this, "merchelloAnalytics_exportReportXlsxLabel", "Export %0% as XLSX", this.activeTabLabel)
                : exportXlsxLabel}
              label=${this.activeTabLabel
                ? localizeTerm(this, "merchelloAnalytics_exportReportXlsxLabel", "Export %0% as XLSX", this.activeTabLabel)
                : exportXlsxLabel}>
              <uui-icon name="icon-download-alt"></uui-icon>
              ${this.exportScopeLabel ? xlsxShortLabel : exportXlsxLabel}
            </uui-button>
          </div>
        </div>

        ${this.showCompareControls
          ? html`
              <div class="compare-row">
                <uui-toggle
                  class="compare-toggle"
                  .checked=${this._compareEnabled}
                  @change=${this._handleCompareToggle}
                  label=${compareLabel}>
                  ${compareLabel}
                </uui-toggle>

                ${this._compareEnabled
                  ? html`
                      <div class="compare-options">
                        <uui-button
                          look=${this._comparePreset === "previous" ? "primary" : "secondary"}
                          compact
                          @click=${() => this._handleComparePreset("previous")}
                          label=${previousPeriodLabel}>
                          ${previousPeriodLabel}
                        </uui-button>
                        <uui-button
                          look=${this._comparePreset === "previousYear" ? "primary" : "secondary"}
                          compact
                          @click=${() => this._handleComparePreset("previousYear")}
                          label=${previousYearLabel}>
                          ${previousYearLabel}
                        </uui-button>
                        <uui-button
                          look=${this._comparePreset === "custom" ? "primary" : "secondary"}
                          compact
                          @click=${() => this._handleComparePreset("custom")}
                          label=${customLabel}>
                          ${customLabel}
                        </uui-button>

                        ${this._showCompareCustomPicker
                          ? html`
                              <div class="custom-picker">
                                <uui-input
                                  type="date"
                                  .value=${this._compareCustomStartDate}
                                  max=${this._compareCustomEndDate || nothing}
                                  @change=${this._handleCompareCustomStartChange}
                                  label=${localizeTerm(this, "merchelloAnalytics_compareStartDate", "Compare start date")}>
                                </uui-input>
                                <span class="date-separator">${toLabel}</span>
                                <uui-input
                                  type="date"
                                  .value=${this._compareCustomEndDate}
                                  min=${this._compareCustomStartDate || nothing}
                                  @change=${this._handleCompareCustomEndChange}
                                  label=${localizeTerm(this, "merchelloAnalytics_compareEndDate", "Compare end date")}>
                                </uui-input>
                                ${this._compareCustomDateError
                                  ? html`<span class="date-error" role="alert">${this._compareCustomDateError}</span>`
                                  : ""}
                              </div>
                            `
                          : ""}

                        ${comparisonLabel && !this._showCompareCustomPicker
                          ? html`<span class="comparison-label">${comparisonLabel}</span>`
                          : ""}
                      </div>
                    `
                  : ""}

                <div class="granularity-control">
                  <span class="granularity-label">${granularityLabel}:</span>
                  <uui-select
                    label=${granularityLabel}
                    .options=${this._getGranularityOptions()}
                    @change=${this._handleGranularityChange}>
                  </uui-select>
                </div>
              </div>
            `
          : ""}
      </div>
    `;
  }

  static override styles = css`
    :host {
      display: block;
    }

    .header {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .top-bar {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .controls {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .export-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-inline-start: auto;
      flex-shrink: 0;
    }

    .export-scope-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      white-space: nowrap;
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

    .date-display {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .date-display uui-icon {
      color: var(--uui-color-text-alt);
    }

    uui-input[type="date"] {
      width: 150px;
    }

    .compare-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-4);
      flex-wrap: wrap;
    }

    .compare-toggle {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .compare-options {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-wrap: wrap;
    }

    .granularity-control {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      margin-inline-start: auto;
    }

    .granularity-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .granularity-control uui-select {
      min-width: 120px;
    }

    .comparison-label {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      padding: var(--uui-size-space-1) var(--uui-size-space-2);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    .date-error {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-danger-standalone);
      font-weight: 500;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-analytics-header": MerchelloAnalyticsHeader;
  }
}
