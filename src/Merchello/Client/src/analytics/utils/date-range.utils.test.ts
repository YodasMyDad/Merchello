import { describe, expect, it } from "vitest";
import {
  formatDateForApi,
  formatTimeSeriesLabel,
  formatTimeSeriesTooltipTitle,
  getInclusiveDayCount,
  getPresetDateRange,
  MAX_ANALYTICS_DATE_RANGE_DAYS,
  normalizeTimeSeriesGranularity,
  resolveEffectiveGranularity,
} from "@analytics/utils/date-range.utils.js";

describe("analytics date-range utils", () => {
  const ref = new Date(2026, 11, 16, 14, 30, 0); // Dec 16, 2026

  it("computes exact inclusive day counts for today, last 7 days, and last 30 days", () => {
    const today = getPresetDateRange("today", ref);
    expect(getInclusiveDayCount(today.startDate, today.endDate)).toBe(1);
    expect(formatDateForApi(today.startDate)).toBe("2026-12-16");
    expect(formatDateForApi(today.endDate)).toBe("2026-12-16");

    const last7 = getPresetDateRange("last7days", ref);
    expect(getInclusiveDayCount(last7.startDate, last7.endDate)).toBe(7);
    expect(formatDateForApi(last7.startDate)).toBe("2026-12-10");
    expect(formatDateForApi(last7.endDate)).toBe("2026-12-16");

    const last30 = getPresetDateRange("last30days", ref);
    expect(getInclusiveDayCount(last30.startDate, last30.endDate)).toBe(30);
    expect(formatDateForApi(last30.startDate)).toBe("2026-11-17");
    expect(formatDateForApi(last30.endDate)).toBe("2026-12-16");
  });

  it("computes thisMonth and lastMonth accurately", () => {
    const thisMonth = getPresetDateRange("thisMonth", ref);
    expect(formatDateForApi(thisMonth.startDate)).toBe("2026-12-01");
    expect(formatDateForApi(thisMonth.endDate)).toBe("2026-12-16");

    const lastMonth = getPresetDateRange("lastMonth", ref);
    expect(formatDateForApi(lastMonth.startDate)).toBe("2026-11-01");
    expect(formatDateForApi(lastMonth.endDate)).toBe("2026-11-30");
  });

  it("resolves effective granularity automatically and clamps wide hourly ranges", () => {
    expect(resolveEffectiveGranularity(new Date(2026, 11, 16), new Date(2026, 11, 16), "Auto")).toBe("Hourly");
    expect(resolveEffectiveGranularity(new Date(2026, 11, 10), new Date(2026, 11, 16), "Auto")).toBe("Daily");
    expect(resolveEffectiveGranularity(new Date(2026, 5, 1), new Date(2026, 11, 16), "Auto")).toBe("Weekly");
    expect(resolveEffectiveGranularity(new Date(2025, 0, 1), new Date(2026, 11, 16), "Auto")).toBe("Monthly");
    expect(resolveEffectiveGranularity(new Date(2026, 9, 1), new Date(2026, 11, 16), "Hourly")).toBe("Daily");
    expect(resolveEffectiveGranularity(new Date(2026, 11, 10), new Date(2026, 11, 16), "Hourly")).toBe("Hourly");
  });

  it("formats time series labels appropriately for Hourly, Daily, Weekly, and Monthly", () => {
    const hourlyLabel = formatTimeSeriesLabel("2026-12-16T09:00:00Z", "Hourly", "en-GB");
    expect(hourlyLabel).toContain("09:00");

    const midnightHourly = formatTimeSeriesLabel("2026-12-16T00:00:00Z", "Hourly", "en-US");
    expect(midnightHourly).toBe("00:00");

    // Also supports numeric enum serialization defensively
    expect(normalizeTimeSeriesGranularity(1)).toBe("Hourly");
    expect(normalizeTimeSeriesGranularity(4)).toBe("Monthly");
    expect(formatTimeSeriesLabel("2026-12-16T18:00:00Z", 1, "en-US")).toBe("18:00");

    const dailyLabel = formatTimeSeriesLabel("2026-12-16T00:00:00Z", "Daily", "en-GB");
    expect(dailyLabel).toMatch(/16.*Dec|Dec.*16/);

    const monthlyLabel = formatTimeSeriesLabel("2026-12-01T00:00:00Z", "Monthly", "en-GB");
    expect(monthlyLabel).toMatch(/Dec.*2026/);
  });

  it("includes date on multi-day hourly labels, UTC suffix when requested, and full UTC tooltip titles", () => {
    expect(MAX_ANALYTICS_DATE_RANGE_DAYS).toBe(730);

    const singleDayUtc = formatTimeSeriesLabel("2026-12-16T09:00:00Z", "Hourly", "en-GB", {
      isMultiDay: false,
      includeUtcSuffix: true,
    });
    expect(singleDayUtc).toBe("09:00 UTC");

    const multiDayHourly = formatTimeSeriesLabel("2026-12-16T09:00:00Z", "Hourly", "en-US", {
      isMultiDay: true,
    });
    expect(multiDayHourly).toMatch(/Dec.*16/);
    expect(multiDayHourly).toContain("09:00");

    const tooltipTitle = formatTimeSeriesTooltipTitle("2026-12-16T09:00:00Z", "Hourly", "en-US");
    expect(tooltipTitle).toContain("2026");
    expect(tooltipTitle).toContain("09:00");
    expect(tooltipTitle).toContain("UTC");
  });
});
