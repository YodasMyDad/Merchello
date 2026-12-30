import { describe, it, expect, beforeEach, afterEach, vi } from "vitest";
import {
  formatCurrency,
  formatNumber,
  formatPercent,
  formatTaxRate,
  formatItemCount,
  formatShortDate,
  formatDate,
  formatDateTime,
  formatRelativeDate,
  getCurrencyDecimalPlaces,
  getCurrencyStep,
  getSafeHttpUrl,
  getSafeHttpOrRelativeUrl,
  formatLocalDateInput,
  formatCalendarDay,
  toMomentOfDay,
  toReceivedMoment,
} from "@shared/utils/formatting.js";

describe("formatting utilities", () => {
  describe("formatCurrency", () => {
    it("formats amount with currency code", () => {
      const result = formatCurrency(99.99, "GBP");
      expect(result).toMatch(/99\.99/);
    });

    it("handles zero amount", () => {
      const result = formatCurrency(0, "GBP");
      expect(result).toMatch(/0\.00/);
    });

    it("handles negative amounts", () => {
      const result = formatCurrency(-50.0, "GBP");
      expect(result).toMatch(/50\.00/);
    });

    it("formats with two decimal places", () => {
      const result = formatCurrency(100, "USD");
      expect(result).toMatch(/100\.00/);
    });

    it("falls back to symbol when currency code is invalid", () => {
      const result = formatCurrency(100, "INVALID", "$");
      expect(result).toContain("$");
      expect(result).toMatch(/100\.00/);
    });

    it("formats zero-decimal currencies (JPY, KRW) without decimal places", () => {
      const jpy = formatCurrency(1500, "JPY");
      expect(jpy).toMatch(/1[,.]?500/);
      expect(jpy).not.toMatch(/\.00$/);

      const krw = formatCurrency(25000, "KRW");
      expect(krw).toMatch(/25[,.]?000/);
      expect(krw).not.toMatch(/\.00$/);
    });

    it("formats three-decimal currencies (KWD, BHD) with three decimal places", () => {
      const kwd = formatCurrency(12.345, "KWD");
      expect(kwd).toMatch(/12\.345/);

      const bhd = formatCurrency(5.5, "BHD");
      expect(bhd).toMatch(/5\.500/);
    });
  });

  describe("getCurrencyDecimalPlaces and getCurrencyStep", () => {
    it("returns ISO 4217 precision for 0, 2, and 3 decimal currencies", () => {
      expect(getCurrencyDecimalPlaces("JPY")).toBe(0);
      expect(getCurrencyDecimalPlaces("KRW")).toBe(0);
      expect(getCurrencyDecimalPlaces("USD")).toBe(2);
      expect(getCurrencyDecimalPlaces("GBP")).toBe(2);
      expect(getCurrencyDecimalPlaces("KWD")).toBe(3);
      expect(getCurrencyDecimalPlaces("BHD")).toBe(3);
    });

    it("returns matching HTML input step values", () => {
      expect(getCurrencyStep("JPY")).toBe("1");
      expect(getCurrencyStep("USD")).toBe("0.01");
      expect(getCurrencyStep("EUR")).toBe("0.01");
      expect(getCurrencyStep("KWD")).toBe("0.001");
    });
  });

  describe("formatTaxRate", () => {
    it("shows every decimal of the rate", () => {
      expect(formatTaxRate(8.875, 0, "en-US")).toBe("8.875");
      expect(formatTaxRate(8.875, 2, "en-US")).toBe("8.875");
    });

    it("adds decimals only up to the minimum", () => {
      expect(formatTaxRate(20, 0, "en-US")).toBe("20");
      expect(formatTaxRate(20, 2, "en-US")).toBe("20.00");
    });
  });

  describe("formatNumber", () => {
    it("formats number with no decimals by default", () => {
      const result = formatNumber(1234);
      expect(result).toMatch(/1.*234/);
    });

    it("formats number with specified decimals", () => {
      const result = formatNumber(1234.5678, 2);
      expect(result).toMatch(/1.*234.*57/);
    });

    it("handles zero", () => {
      const result = formatNumber(0);
      expect(result).toBe("0");
    });

    it("handles negative numbers", () => {
      const result = formatNumber(-500);
      expect(result).toMatch(/-.*500/);
    });
  });

  describe("formatPercent", () => {
    it("adds plus sign for positive values", () => {
      expect(formatPercent(25)).toBe("+25%");
    });

    it("keeps minus sign for negative values", () => {
      expect(formatPercent(-10)).toBe("-10%");
    });

    it("adds plus sign for zero", () => {
      expect(formatPercent(0)).toBe("+0%");
    });

    it("handles large percentages", () => {
      expect(formatPercent(150)).toBe("+150%");
    });
  });

  describe("formatItemCount", () => {
    it("uses singular for count of 1", () => {
      expect(formatItemCount(1)).toBe("1 item");
    });

    it("uses plural for count greater than 1", () => {
      expect(formatItemCount(5)).toBe("5 items");
    });

    it("uses plural for count of 0", () => {
      expect(formatItemCount(0)).toBe("0 items");
    });

    it("handles large counts", () => {
      expect(formatItemCount(1000)).toBe("1000 items");
    });
  });

  describe("formatShortDate", () => {
    it("formats date as short date", () => {
      const result = formatShortDate("2024-06-15T10:30:00Z");
      expect(result).toMatch(/Jun.*15.*2024/);
    });
  });

  describe("formatDate", () => {
    it("formats date as localized date", () => {
      const result = formatDate("2024-06-15T10:30:00Z");
      expect(result).toMatch(/\d+/);
    });
  });

  describe("formatDateTime", () => {
    it("includes date and time", () => {
      const result = formatDateTime("2024-06-15T10:30:00Z");
      expect(result).toContain("at");
      expect(result).toMatch(/\d+/);
    });
  });

  describe("formatRelativeDate", () => {
    beforeEach(() => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date("2024-06-15T12:00:00Z"));
    });

    afterEach(() => {
      vi.useRealTimers();
    });

    it("formats same-day dates as today", () => {
      const result = formatRelativeDate("2024-06-15T09:30:00Z");
      expect(result).toContain("Today at ");
    });

    it("formats one-day difference as yesterday", () => {
      const result = formatRelativeDate("2024-06-14T12:00:00Z");
      expect(result).toContain("Yesterday at ");
    });

    it("formats dates within a week with weekday and time", () => {
      const result = formatRelativeDate("2024-06-10T12:00:00Z");
      expect(result).toContain(" at ");
      expect(result).not.toContain("Today");
      expect(result).not.toContain("Yesterday");
    });

    it("formats older dates with month-day-year format", () => {
      const result = formatRelativeDate("2024-06-01T12:00:00Z");
      expect(result).toMatch(/[A-Za-z]{3}\s+\d{1,2},\s+\d{4}/);
      expect(result).not.toContain(" at ");
    });

    it("formats future dates with month-day-year format instead of weekday", () => {
      const result = formatRelativeDate("2024-07-15T12:00:00Z");
      expect(result).toMatch(/Jul\s+15,\s+2024/);
      expect(result).not.toContain(" at ");
    });

    it("formats yesterday correctly when less than 24 hours ago", () => {
      // Now is June 15 at 07:24 AM, event was June 14 at 4:04 PM (~15h ago)
      vi.setSystemTime(new Date("2024-06-15T07:24:00Z"));
      const result = formatRelativeDate("2024-06-14T16:04:00Z");
      expect(result).toContain("Yesterday at ");
    });

    it("formats today correctly when more than 12 hours ago same day", () => {
      // Now is June 15 at 8:00 PM UTC, event was June 15 at 8:00 AM UTC (~12h ago)
      // Same calendar day in UTC through UTC+3
      vi.setSystemTime(new Date("2024-06-15T20:00:00Z"));
      const result = formatRelativeDate("2024-06-15T08:00:00Z");
      expect(result).toContain("Today at ");
    });

    it("formats two days ago correctly when less than 48 hours elapsed", () => {
      // Now is June 15 at noon UTC, event was June 13 at 2:00 PM UTC (~46h ago)
      // 2 calendar days apart in UTC through UTC+3
      vi.setSystemTime(new Date("2024-06-15T12:00:00Z"));
      const result = formatRelativeDate("2024-06-13T14:00:00Z");
      expect(result).not.toContain("Yesterday");
      expect(result).not.toContain("Today");
      expect(result).toContain(" at ");
    });
  });

  describe("dates in the time zone of the reader", () => {
    const timeZone = process.env.TZ;

    beforeEach(() => {
      process.env.TZ = "America/New_York";
      vi.useFakeTimers();
      vi.setSystemTime(new Date("2026-12-31T02:00:00Z")); // 21:00 on 30 December
    });

    afterEach(() => {
      vi.useRealTimers();
      if (timeZone === undefined) {
        delete process.env.TZ;
      } else {
        process.env.TZ = timeZone;
      }
    });

    it("shows a moment in local time, like the full date beside it", () => {
      expect(formatRelativeDate("2026-12-31T01:00:00Z")).toMatch(/^Today at 08:00\s?PM$/);
      expect(formatRelativeDate("2026-12-30T01:00:00Z")).toMatch(/^Yesterday at 08:00\s?PM$/);
      expect(formatRelativeDate("2026-12-28T01:00:00Z")).toMatch(/^Sunday at 08:00\s?PM$/);
      expect(formatDateTime("2026-12-31T01:00:00Z")).toMatch(/December 30, 2026 at 08:00\s?PM/);
    });

    it("shows a day as the server means it, whatever the time zone", () => {
      expect(formatCalendarDay("2026-12-31T00:00:00Z")).toBe("Dec 31, 2026");
      expect(formatCalendarDay("2026-12-31T23:59:59Z")).toBe("Dec 31, 2026");
      expect(formatCalendarDay("2026-12-31T01:00:00Z", "en-GB")).toBe("31 Dec 2026");
      expect(formatShortDate("2026-12-31T00:00:00Z")).toBe("Dec 30, 2026");
    });

    it("reads and sends days of a date input", () => {
      expect(formatLocalDateInput(new Date())).toBe("2026-12-30");
      expect(formatLocalDateInput(new Date("2026-12-31T06:00:00Z"))).toBe("2026-12-31");
      expect(toReceivedMoment("2026-12-30")).toBeNull();
      expect(toReceivedMoment("2026-12-29")).toBe("2026-12-29T17:00:00.000Z");
      expect(toReceivedMoment("")).toBeNull();
    });

    it.each(["Pacific/Auckland", "Pacific/Kiritimati", "Pacific/Chatham", "Pacific/Honolulu", "Europe/London", "America/New_York"])(
      "sends a moment that is on the chosen day here and in UTC, in %s",
      (zone) => {
        process.env.TZ = zone;

        for (const day of ["2026-01-15", "2026-07-15"]) {
          const moment = toMomentOfDay(day);
          expect(moment).toMatch(new RegExp(`^${day}T(?!00:00:00).*Z$`)); // The server takes midnight as a day without a time
          expect(formatLocalDateInput(new Date(moment))).toBe(day);
        }
      },
    );

    it("sends yesterday as yesterday when it is still yesterday in UTC", () => {
      process.env.TZ = "Australia/Sydney";
      vi.setSystemTime(new Date("2026-12-30T22:00:00Z")); // 09:00 on 31 December

      expect(toReceivedMoment("2026-12-31")).toBeNull();
      expect(formatLocalDateInput(new Date(toReceivedMoment("2026-12-30")!))).toBe("2026-12-30");
    });
  });

  describe("getSafeHttpUrl", () => {
    it("allows http and https URLs", () => {
      expect(getSafeHttpUrl("https://track.example.com/123")).toBe("https://track.example.com/123");
      expect(getSafeHttpUrl("http://example.com/track?id=1")).toBe("http://example.com/track?id=1");
    });

    it("rejects javascript, data, and invalid URLs", () => {
      expect(getSafeHttpUrl("javascript:alert(1)")).toBeNull();
      expect(getSafeHttpUrl("data:text/html,<script>alert(1)</script>")).toBeNull();
      expect(getSafeHttpUrl("not a url")).toBeNull();
      expect(getSafeHttpUrl("")).toBeNull();
      expect(getSafeHttpUrl(null)).toBeNull();
    });
  });

  describe("getSafeHttpOrRelativeUrl", () => {
    it("allows http(s) URLs and strict single-leading-slash relative paths", () => {
      expect(getSafeHttpOrRelativeUrl("https://cdn.example.com/a.jpg")).toBe("https://cdn.example.com/a.jpg");
      expect(getSafeHttpOrRelativeUrl("http://example.com/a.jpg")).toBe("http://example.com/a.jpg");
      expect(getSafeHttpOrRelativeUrl("/api/merchello/storefront/reviews/photos/tok123")).toBe(
        "/api/merchello/storefront/reviews/photos/tok123",
      );
      expect(getSafeHttpOrRelativeUrl("/media/abc/img.jpg")).toBe("/media/abc/img.jpg");
    });

    it("rejects javascript:, data:, vbscript:, protocol-relative //, backslashes, and whitespace", () => {
      expect(getSafeHttpOrRelativeUrl("javascript:alert(1)")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("data:text/html,<script>alert(1)</script>")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("vbscript:msgbox(1)")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("//evil.test/x.jpg")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("/\\evil.test/x.jpg")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("/media/foo\\bar.jpg")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("/media/has space.jpg")).toBeNull();
      expect(getSafeHttpOrRelativeUrl("")).toBeNull();
      expect(getSafeHttpOrRelativeUrl(null)).toBeNull();
    });
  });

  describe("formatLocalDateInput", () => {
    it("formats local Date components as YYYY-MM-DD", () => {
      expect(formatLocalDateInput(new Date(2026, 0, 5))).toBe("2026-01-05");
      expect(formatLocalDateInput(new Date(2026, 11, 31))).toBe("2026-12-31");
    });
  });
});
