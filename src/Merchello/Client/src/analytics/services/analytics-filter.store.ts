import type {
  CompareState,
  DateRange,
  DateRangePreset,
  TimeSeriesGranularity,
} from "@analytics/types/analytics.types.js";
import { getPresetDateRange } from "@analytics/utils/date-range.utils.js";

export interface AnalyticsFilterState {
  dateRange: DateRange;
  preset: DateRangePreset;
  compareState: CompareState;
  granularity: TimeSeriesGranularity;
}

function createDefaultAnalyticsFilterState(): AnalyticsFilterState {
  return {
    dateRange: getPresetDateRange("last30days"),
    preset: "last30days",
    compareState: { isEnabled: true, preset: "previous" },
    granularity: "Auto",
  };
}

let sharedFilterState: AnalyticsFilterState = createDefaultAnalyticsFilterState();

export function getAnalyticsFilterState(): AnalyticsFilterState {
  return {
    dateRange: { ...sharedFilterState.dateRange },
    preset: sharedFilterState.preset,
    compareState: { ...sharedFilterState.compareState },
    granularity: sharedFilterState.granularity,
  };
}

export function setAnalyticsFilterState(next: Partial<AnalyticsFilterState>): void {
  sharedFilterState = {
    dateRange: next.dateRange ? { ...next.dateRange } : sharedFilterState.dateRange,
    preset: next.preset ?? sharedFilterState.preset,
    compareState: next.compareState ? { ...next.compareState } : sharedFilterState.compareState,
    granularity: next.granularity ?? sharedFilterState.granularity,
  };
}

export function resetAnalyticsFilterState(): void {
  sharedFilterState = createDefaultAnalyticsFilterState();
}
