import {
  LitElement,
  html,
  css,
  customElement,
  property,
  state,
} from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { getActiveBackofficeLocale, localizeTerm } from "@localization/utils/localize.js";
import type { DateRange, DateRangePreset, ComparePreset, CompareState, DateRangeChangeDetail } from "@analytics/types/analytics.types.js";

@customElement("merchello-analytics-header")
export class MerchelloAnalyticsHeader extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  dateRange: DateRange = this._getDefaultDateRange();

  @property({ type: Object })
  compareState: CompareState = { isEnabled: true, preset: "previous" };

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

  private _getDefaultDateRange(): DateRange {
    const end = new Date();
    const start = new Date();
    start.setDate(start.getDate() - 30);
    return { startDate: start, endDate: end };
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
      const periodDays = Math.round(
        (this.dateRange.endDate.getTime() - this.dateRange.startDate.getTime()) / (1000 * 60 * 60 * 24)
      ) + 1;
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
        this._customStartDate = this._formatDateForInput(this.dateRange.startDate);
      }
      if (!this._customEndDate) {
        this._customEndDate = this._formatDateForInput(this.dateRange.endDate);
      }
    } else {
      const { startDate, endDate } = this._getPresetDateRange(preset);
      this._emitDateRangeChange(startDate, endDate, preset);
    }
  }

  private _getPresetDateRange(preset: DateRangePreset): DateRange {
    const end = new Date();
    const start = new Date();

    switch (preset) {
      case "today":
        break;
      case "last7days":
        start.setDate(start.getDate() - 7);
        break;
      case "last30days":
        start.setDate(start.getDate() - 30);
        break;
      case "thisMonth":
        start.setDate(1);
        break;
      case "lastMonth": {
        const firstDayOfLastMonth = new Date(end.getFullYear(), end.getMonth() - 1, 1);
        const lastDayOfLastMonth = new Date(end.getFullYear(), end.getMonth(), 0);
        return { startDate: firstDayOfLastMonth, endDate: lastDayOfLastMonth };
      }
      default:
        start.setDate(start.getDate() - 30);
    }

    return { startDate: start, endDate: end };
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
    const startStr = this._customStartDate || this._formatDateForInput(this.dateRange.startDate);
    const endStr = this._customEndDate || this._formatDateForInput(this.dateRange.endDate);
    this._customStartDate = startStr;
    this._customEndDate = endStr;

    if (startStr && endStr) {
      const startDate = this._parseLocalDate(startStr);
      const endDate = this._parseLocalDate(endStr);

      if (startDate <= endDate) {
        this._customDateError = null;
        this._emitDateRangeChange(startDate, endDate, "custom");
      } else {
        this._customDateError = localizeTerm(
          this,
          "merchelloAnalytics_startBeforeEndError",
          "Start date must be before or equal to end date."
        );
      }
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
        const periodDays = Math.round(
          (this.dateRange.endDate.getTime() - this.dateRange.startDate.getTime()) / (1000 * 60 * 60 * 24)
        ) + 1;
        const compEnd = new Date(this.dateRange.startDate);
        compEnd.setDate(compEnd.getDate() - 1);
        const compStart = new Date(compEnd);
        compStart.setDate(compStart.getDate() - periodDays + 1);
        if (!this._compareCustomStartDate) {
          this._compareCustomStartDate = this._formatDateForInput(compStart);
        }
        if (!this._compareCustomEndDate) {
          this._compareCustomEndDate = this._formatDateForInput(compEnd);
        }
      }
    } else {
      this._emitCurrentState();
    }
  }

  private _handleCompareCustomStartChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._compareCustomStartDate = input.value;
    this._tryApplyCompareCustomRange();
  }

  private _handleCompareCustomEndChange(e: Event): void {
    const input = e.target as HTMLInputElement;
    this._compareCustomEndDate = input.value;
    this._tryApplyCompareCustomRange();
  }

  private _tryApplyCompareCustomRange(): void {
    if (this._compareCustomStartDate && this._compareCustomEndDate) {
      const startDate = this._parseLocalDate(this._compareCustomStartDate);
      const endDate = this._parseLocalDate(this._compareCustomEndDate);

      if (startDate <= endDate) {
        this._compareCustomDateError = null;
        this._emitCurrentState();
      } else {
        this._compareCustomDateError = localizeTerm(
          this,
          "merchelloAnalytics_compareStartBeforeEndError",
          "Comparison start date must be before or equal to end date."
        );
      }
    }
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
        detail: { startDate, endDate, preset, compare: this._getCompareState() },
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

  private _formatDateForInput(date: Date): string {
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    return `${year}-${month}-${day}`;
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

    return html`
      <div class="header">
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
                    .value=${this._customStartDate || this._formatDateForInput(this.dateRange.startDate)}
                    @change=${this._handleCustomStartChange}
                    label=${localizeTerm(this, "merchelloAnalytics_startDate", "Start date")}>
                  </uui-input>
                  <span class="date-separator">${toLabel}</span>
                  <uui-input
                    type="date"
                    .value=${this._customEndDate || this._formatDateForInput(this.dateRange.endDate)}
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
                            @change=${this._handleCompareCustomStartChange}
                            label=${localizeTerm(this, "merchelloAnalytics_compareStartDate", "Compare start date")}>
                          </uui-input>
                          <span class="date-separator">${toLabel}</span>
                          <uui-input
                            type="date"
                            .value=${this._compareCustomEndDate}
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
        </div>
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

    .controls {
      display: flex;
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
