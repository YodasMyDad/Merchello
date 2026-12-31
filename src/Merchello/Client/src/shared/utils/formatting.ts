import { getCurrencySymbol, getCurrencyCode } from "@api/store-settings.js";
import { getActiveBackofficeLocale, lookupLocalizedTerm } from "@localization/utils/localize.js";

const MILLISECONDS_IN_DAY = 1000 * 60 * 60 * 24;

function resolveLocale(explicitLocale?: string): string | undefined {
  return explicitLocale || getActiveBackofficeLocale();
}

/**
 * Get the standard ISO 4217 decimal places for a currency code (e.g., JPY = 0, USD = 2, KWD = 3).
 * @param currencyCode - ISO 4217 currency code. Falls back to store settings currency code.
 * @returns Number of decimal places (0, 2, or 3; defaults to 2 if unrecognized)
 */
export function getCurrencyDecimalPlaces(currencyCode?: string): number {
  const code = (currencyCode || getCurrencyCode() || "USD").trim().toUpperCase();
  if (code.length !== 3) {
    return 2;
  }

  try {
    const resolved = new Intl.NumberFormat("en-US", {
      style: "currency",
      currency: code,
    }).resolvedOptions();
    if (typeof resolved.maximumFractionDigits === "number") {
      return resolved.maximumFractionDigits;
    }
  } catch {
    // Unknown currency code - fall back to 2 decimals
  }

  return 2;
}

/**
 * Get the HTML number input step string matching a currency's minor unit precision
 * (e.g., "1" for JPY, "0.01" for USD/GBP/EUR, "0.001" for KWD/BHD).
 * @param currencyCode - ISO 4217 currency code. Falls back to store settings currency code.
 */
export function getCurrencyStep(currencyCode?: string): string {
  const decimals = getCurrencyDecimalPlaces(currencyCode);
  if (decimals <= 0) {
    return "1";
  }
  return `0.${"0".repeat(decimals - 1)}1`;
}

/**
 * Format a number as currency using ISO 4217 decimal precision and thousand separators.
 * Honors zero-decimal (JPY, KRW) and three-decimal (BHD, KWD, OMR) currencies natively.
 * @param amount - The numeric amount to format
 * @param currencyCode - Optional currency code (e.g., "USD", "GBP", "JPY"). Falls back to store settings.
 * @param currencySymbol - Optional currency symbol. Only used if currencyCode fails.
 * @returns Formatted currency string with symbol and thousand separators
 */
export function formatCurrency(amount: number, currencyCode?: string, currencySymbol?: string, locale?: string): string {
  const code = currencyCode ?? getCurrencyCode();
  const activeLocale = resolveLocale(locale);

  try {
    return new Intl.NumberFormat(activeLocale, {
      style: "currency",
      currency: code,
    }).format(amount);
  } catch {
    // Fallback if currency code is invalid - still use thousand separators and currency precision
    const symbol = currencySymbol ?? getCurrencySymbol();
    const decimals = getCurrencyDecimalPlaces(code);
    const formattedNumber = new Intl.NumberFormat(activeLocale, {
      minimumFractionDigits: decimals,
      maximumFractionDigits: decimals,
    }).format(amount);
    return `${symbol}${formattedNumber}`;
  }
}

/**
 * Format a number with thousand separators (no currency).
 * @param value - The numeric value to format
 * @param decimals - Number of decimal places (default: 0)
 * @returns Formatted number string with thousand separators
 */
export function formatNumber(value: number, decimals: number = 0, locale?: string): string {
  return new Intl.NumberFormat(resolveLocale(locale), {
    minimumFractionDigits: decimals,
    maximumFractionDigits: decimals,
  }).format(value);
}

/**
 * Format a tax rate with all the decimals it has, at most four (e.g. New York City's 8.875).
 * @param rate - The rate as a percentage
 * @param minDecimals - Number of decimal places to show at least (default: 0)
 * @returns Formatted rate, without the percent sign
 */
export function formatTaxRate(rate: number, minDecimals: number = 0, locale?: string): string {
  return new Intl.NumberFormat(resolveLocale(locale), {
    minimumFractionDigits: minDecimals,
    maximumFractionDigits: 4,
  }).format(rate);
}

/**
 * Format a date string in a human-readable relative format.
 * Shows "Today", "Yesterday", weekday names for recent dates, or full date for older dates, in the reader's time zone.
 * Respects Umbraco's active Backoffice UI culture and localization dictionary.
 * @param dateString - ISO date string to format
 * @returns Human-readable date string
 */
export function formatRelativeDate(dateString: string, locale?: string): string {
  const date = new Date(dateString);
  if (Number.isNaN(date.getTime())) {
    return dateString;
  }

  const activeLocale = resolveLocale(locale);
  const now = new Date();
  const diffDays = Math.round(
    (new Date(now.getFullYear(), now.getMonth(), now.getDate()).getTime() -
      new Date(date.getFullYear(), date.getMonth(), date.getDate()).getTime()) /
      MILLISECONDS_IN_DAY
  );
  const formattedTime = formatTime(date, activeLocale);

  if (diffDays === 0) {
    return lookupLocalizedTerm("merchelloCommon_todayAt", formattedTime) ?? `Today at ${formattedTime}`;
  } else if (diffDays === 1) {
    return lookupLocalizedTerm("merchelloCommon_yesterdayAt", formattedTime) ?? `Yesterday at ${formattedTime}`;
  } else if (diffDays > 1 && diffDays < 7) {
    const weekday = date.toLocaleDateString(activeLocale, { weekday: "long" });
    return lookupLocalizedTerm("merchelloCommon_dateAtTime", weekday, formattedTime) ?? `${weekday} at ${formattedTime}`;
  } else {
    return date.toLocaleDateString(activeLocale, {
      month: "short",
      day: "numeric",
      year: "numeric",
    });
  }
}

/**
 * Format a date string with full date and time.
 * @param dateString - ISO date string to format
 * @returns Formatted date string respecting Umbraco's active Backoffice culture
 */
export function formatDateTime(dateString: string, locale?: string): string {
  const date = new Date(dateString);
  const activeLocale = resolveLocale(locale);
  const formattedDate = date.toLocaleDateString(activeLocale, {
    day: "numeric",
    month: "long",
    year: "numeric",
  });
  const formattedTime = formatTime(date, activeLocale);
  return lookupLocalizedTerm("merchelloCommon_dateAtTime", formattedDate, formattedTime) ?? `${formattedDate} at ${formattedTime}`;
}

/**
 * Format a date string as short date (e.g., "15 Jun 2024" / "Jun 15, 2024" / "15. jun. 2024").
 * @param dateString - ISO date string to format
 * @returns Formatted short date string
 */
export function formatShortDate(dateString: string, locale?: string): string {
  return new Date(dateString).toLocaleDateString(resolveLocale(locale), {
    month: "short",
    day: "numeric",
    year: "numeric",
  });
}

/**
 * Format a date that means a day and not a moment, such as a due date, an expiry date or a billing period. The server
 * counts such days in UTC, so in another time zone the local day could be the one before or after.
 * @param dateString - ISO date string to format
 * @returns Formatted short date string
 */
export function formatCalendarDay(dateString: string, locale?: string): string {
  return new Date(dateString).toLocaleDateString(resolveLocale(locale), {
    month: "short",
    day: "numeric",
    year: "numeric",
    timeZone: "UTC",
  });
}

/**
 * Format a date string as a localized date.
 * @param dateString - ISO date string to format
 * @returns Formatted date string
 */
export function formatDate(dateString: string, locale?: string): string {
  return new Date(dateString).toLocaleDateString(resolveLocale(locale));
}

/**
 * Format a Date object to time string using active locale.
 * @param date - Date object to format
 * @returns Formatted time string
 */
function formatTime(date: Date, locale?: string): string {
  return date.toLocaleTimeString(resolveLocale(locale), { hour: "2-digit", minute: "2-digit" });
}

/**
 * Format a number as a percentage with sign prefix.
 * @param value - The percentage value
 * @returns Formatted percentage string with + or - prefix
 */
export function formatPercent(value: number): string {
  const sign = value >= 0 ? "+" : "";
  return `${sign}${value}%`;
}

/**
 * Format item count with localized pluralization.
 * @param count - Number of items
 * @returns Formatted string like "1 item" or "5 items"
 */
export function formatItemCount(count: number): string {
  if (count === 1) {
    return lookupLocalizedTerm("merchelloCommon_itemCountSingular", count) ?? `${count} item`;
  }
  return lookupLocalizedTerm("merchelloCommon_itemCountPlural", count) ?? `${count} items`;
}

/**
 * Validates and returns a safe http(s) URL string, or null if empty/unsafe (blocks javascript:, data:, etc.).
 */
export function getSafeHttpUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed) return null;
  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol === "http:" || parsed.protocol === "https:") {
      return parsed.href;
    }
  } catch {
    // Invalid URL
  }
  return null;
}

/**
 * Validates and returns a safe http(s) URL or strict single-leading-slash relative path
 * (e.g., "/api/merchello/storefront/reviews/photos/tok" or "/media/..."), blocking
 * javascript:, data:, vbscript:, protocol-relative //, backslashes, whitespace, and control chars.
 */
export function getSafeHttpOrRelativeUrl(url: string | null | undefined): string | null {
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed) return null;
  if (trimmed.startsWith("/")) {
    if (trimmed.startsWith("//") || trimmed.startsWith("/\\") || trimmed.includes("\\")) {
      return null;
    }
    for (let i = 0; i < trimmed.length; i++) {
      const code = trimmed.charCodeAt(i);
      if (code <= 0x20 || code === 0x7f) {
        return null;
      }
    }
    return trimmed;
  }
  return getSafeHttpUrl(trimmed);
}

/**
 * Formats a Date into a local YYYY-MM-DD string suitable for <input type="date">.
 */
export function formatLocalDateInput(date: Date): string {
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, "0");
  const day = String(date.getDate()).padStart(2, "0");
  return `${year}-${month}-${day}`;
}

/**
 * The moment to send for a day on which something happened. It is on that day both here, where staff see it, and in UTC,
 * which pages and e-mails for customers and the reports use.
 * @param day - Value of an <input type="date">
 */
export function toMomentOfDay(day: string): string {
  const noon = new Date(`${day}T12:00:00`);

  // Where the clock is twelve hours or more ahead of UTC, noon is still the day before in UTC, or midnight, which the server
  // takes as a day without a time.
  return (noon.getTimezoneOffset() <= -720 ? new Date(`${day}T15:00:00`) : noon).toISOString();
}

/**
 * The moment to send for the day on which staff say a payment arrived: none for today, which the server takes as now.
 * @param day - Value of an <input type="date">
 */
export function toReceivedMoment(day: string): string | null {
  return day && day !== formatLocalDateInput(new Date()) ? toMomentOfDay(day) : null;
}

