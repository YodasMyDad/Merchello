import type { DateRange, DateRangePreset, TimeSeriesGranularity } from "@analytics/types/analytics.types.js";

/** Maximum inclusive calendar day span accepted by backend reporting endpoints. */
export const MAX_ANALYTICS_DATE_RANGE_DAYS = 730;

/**
 * Computes an inclusive local calendar date range for a preset.
 * Both startDate and endDate are inclusive (e.g., "last7days" spans today plus 6 preceding days = 7 days).
 */
export function getPresetDateRange(preset: DateRangePreset, referenceDate: Date = new Date()): DateRange {
  const end = new Date(referenceDate.getFullYear(), referenceDate.getMonth(), referenceDate.getDate());
  const start = new Date(end);

  switch (preset) {
    case "today":
      break;
    case "last7days":
      start.setDate(start.getDate() - 6);
      break;
    case "last30days":
      start.setDate(start.getDate() - 29);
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
      start.setDate(start.getDate() - 29);
  }

  return { startDate: start, endDate: end };
}

/**
 * Counts inclusive calendar days between two local dates.
 */
export function getInclusiveDayCount(startDate: Date, endDate: Date): number {
  const startUtc = Date.UTC(startDate.getFullYear(), startDate.getMonth(), startDate.getDate());
  const endUtc = Date.UTC(endDate.getFullYear(), endDate.getMonth(), endDate.getDate());
  return Math.max(1, Math.round((endUtc - startUtc) / (1000 * 60 * 60 * 24)) + 1);
}

/**
 * Resolves the effective chart bucket granularity matching backend ReportingService.ResolveEffectiveGranularity.
 */
export function resolveEffectiveGranularity(
  startDate: Date,
  endDate: Date,
  requested: TimeSeriesGranularity,
): Exclude<TimeSeriesGranularity, "Auto"> {
  const days = getInclusiveDayCount(startDate, endDate);
  if (requested === "Auto") {
    if (days <= 1) return "Hourly";
    if (days <= 90) return "Daily";
    if (days <= 365) return "Weekly";
    return "Monthly";
  }

  if (requested === "Hourly" && days > 31) {
    return "Daily";
  }

  return requested;
}

/**
 * Formats a Date into YYYY-MM-DD for analytics API query parameters.
 */
export function formatDateForApi(date: Date): string {
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, "0");
  const day = String(date.getDate()).padStart(2, "0");
  return `${year}-${month}-${day}`;
}

/**
 * Normalizes a backend granularity value (string enum name or legacy numeric enum value)
 * into a canonical TimeSeriesGranularity string.
 */
export function normalizeTimeSeriesGranularity(
  value: TimeSeriesGranularity | number | string | null | undefined,
): TimeSeriesGranularity | undefined {
  if (value === null || value === undefined || value === "") {
    return undefined;
  }

  if (typeof value === "number") {
    switch (value) {
      case 0:
        return "Auto";
      case 1:
        return "Hourly";
      case 2:
        return "Daily";
      case 3:
        return "Weekly";
      case 4:
        return "Monthly";
      default:
        return undefined;
    }
  }

  const normalized = String(value).trim().toLowerCase();
  switch (normalized) {
    case "0":
    case "auto":
      return "Auto";
    case "1":
    case "hourly":
      return "Hourly";
    case "2":
    case "daily":
      return "Daily";
    case "3":
    case "weekly":
      return "Weekly";
    case "4":
    case "monthly":
      return "Monthly";
    default:
      return undefined;
  }
}

export interface FormatTimeSeriesLabelOptions {
  /** True when an hourly series spans multiple calendar days (shows date alongside hour). */
  isMultiDay?: boolean;
  /** When true, appends "UTC" suffix to single-day hourly ticks to disclose UTC bucketing. */
  includeUtcSuffix?: boolean;
}

/**
 * Formats a time series data point ISO string according to effective granularity.
 */
export function formatTimeSeriesLabel(
  dateStr: string,
  granularity: TimeSeriesGranularity | number | string | undefined,
  locale?: string,
  options?: FormatTimeSeriesLabelOptions,
): string {
  const dateOnlyMatch = /^(\d{4})-(\d{2})-(\d{2})$/.exec(dateStr);
  const date = dateOnlyMatch
    ? new Date(Number(dateOnlyMatch[1]), Number(dateOnlyMatch[2]) - 1, Number(dateOnlyMatch[3]))
    : new Date(dateStr);

  if (Number.isNaN(date.getTime())) {
    return dateStr;
  }

  const resolvedGranularity = normalizeTimeSeriesGranularity(granularity);
  switch (resolvedGranularity) {
    case "Hourly": {
      if (options?.isMultiDay) {
        const dayPart = date.toLocaleDateString(locale, {
          month: "short",
          day: "numeric",
          timeZone: "UTC",
        });
        const timePart = date.toLocaleTimeString(locale, {
          hour: "2-digit",
          minute: "2-digit",
          hourCycle: "h23",
          timeZone: "UTC",
        });
        return `${dayPart}, ${timePart}`;
      }

      const timeStr = date.toLocaleTimeString(locale, {
        hour: "2-digit",
        minute: "2-digit",
        hourCycle: "h23",
        timeZone: "UTC",
      });
      return options?.includeUtcSuffix ? `${timeStr} UTC` : timeStr;
    }
    case "Monthly":
      return date.toLocaleDateString(locale, {
        month: "short",
        year: "numeric",
        timeZone: "UTC",
      });
    case "Weekly":
      return date.toLocaleDateString(locale, {
        month: "short",
        day: "numeric",
        timeZone: "UTC",
      });
    default:
      return date.toLocaleDateString(locale, {
        month: "short",
        day: "numeric",
        timeZone: dateOnlyMatch ? undefined : "UTC",
      });
  }
}

/**
 * Formats a rich tooltip title for a time series data point (always including date and UTC for Hourly series).
 */
export function formatTimeSeriesTooltipTitle(
  dateStr: string,
  granularity: TimeSeriesGranularity | number | string | undefined,
  locale?: string,
): string {
  const dateOnlyMatch = /^(\d{4})-(\d{2})-(\d{2})$/.exec(dateStr);
  const date = dateOnlyMatch
    ? new Date(Number(dateOnlyMatch[1]), Number(dateOnlyMatch[2]) - 1, Number(dateOnlyMatch[3]))
    : new Date(dateStr);

  if (Number.isNaN(date.getTime())) {
    return dateStr;
  }

  const resolvedGranularity = normalizeTimeSeriesGranularity(granularity);
  switch (resolvedGranularity) {
    case "Hourly": {
      const datePart = date.toLocaleDateString(locale, {
        month: "short",
        day: "numeric",
        year: "numeric",
        timeZone: "UTC",
      });
      const timePart = date.toLocaleTimeString(locale, {
        hour: "2-digit",
        minute: "2-digit",
        hourCycle: "h23",
        timeZone: "UTC",
      });
      return `${datePart}, ${timePart} UTC`;
    }
    case "Monthly":
      return date.toLocaleDateString(locale, {
        month: "long",
        year: "numeric",
        timeZone: "UTC",
      });
    default:
      return date.toLocaleDateString(locale, {
        month: "short",
        day: "numeric",
        year: "numeric",
        timeZone: dateOnlyMatch ? undefined : "UTC",
      });
  }
}

/**
 * Triggers a browser file download from an API blob and revokes the object URL cleanly.
 */
export function triggerBlobDownload(blob: Blob, filename: string): void {
  const url = URL.createObjectURL(blob);
  const anchor = document.createElement("a");
  anchor.href = url;
  anchor.download = filename;
  anchor.setAttribute("data-router-slot", "disabled");
  anchor.style.display = "none";
  document.body.appendChild(anchor);
  anchor.click();
  anchor.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
