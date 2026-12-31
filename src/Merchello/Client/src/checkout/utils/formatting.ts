import type { CheckoutShippingOptionDto } from "../types/checkout.types.js";

export type CheckoutTranslator = (
  key: string,
  fallback: string,
  ...args: Array<string | number>
) => string;

const defaultTranslate: CheckoutTranslator = (_key, fallback, ...args) => {
  let result = fallback;
  for (let i = 0; i < args.length; i++) {
    result = result.split(`{${i}}`).join(String(args[i]));
  }
  return result;
};

export interface TermsSegment {
  isLink: boolean;
  text: string;
  key?: string;
}

export interface DeliveryDateConstraints {
  minDate: string;
  maxDate: string | null;
  allowedDaysOfWeek: number[] | null;
}

export function formatCurrency(
  amount: number | null | undefined,
  symbol = "£",
  decimalPlaces = 2,
  locale?: string | null,
): string {
  const safeAmount = typeof amount === "number" && Number.isFinite(amount) ? amount : 0;
  const fractionDigits = Number.isFinite(decimalPlaces) ? Math.max(0, Math.trunc(decimalPlaces)) : 2;
  const isNegative = safeAmount < 0;
  let formattedNumber: string;
  try {
    formattedNumber = new Intl.NumberFormat(locale?.trim() || undefined, {
      minimumFractionDigits: fractionDigits,
      maximumFractionDigits: fractionDigits,
    }).format(Math.abs(safeAmount));
  } catch {
    formattedNumber = new Intl.NumberFormat(undefined, {
      minimumFractionDigits: fractionDigits,
      maximumFractionDigits: fractionDigits,
    }).format(Math.abs(safeAmount));
  }

  return `${isNegative ? "-" : ""}${symbol}${formattedNumber}`;
}

export function formatCustomPropertyValue(
  value: string | null | undefined,
  t: CheckoutTranslator = defaultTranslate,
): string {
  const raw = (value ?? "").trim();
  if (!raw) {
    return "";
  }
  const uploadPrefix = "merchello-upload:";
  if (raw.toLowerCase().startsWith(uploadPrefix)) {
    const rest = raw.slice(uploadPrefix.length);
    const colonIdx = rest.indexOf(":");
    const candidate = colonIdx >= 0 ? rest.slice(colonIdx + 1) : rest;
    const filename = candidate.split(/[\\/]/).pop()?.trim();
    return filename || t("checkout.uploadedFile", "Uploaded file");
  }
  return raw;
}

export function formatFixedSdkAmount(
  value: number | string | null | undefined,
  decimalPlaces = 2,
): string {
  const numeric = typeof value === "number" ? value : Number(value);
  const safeValue = Number.isFinite(numeric) ? numeric : 0;
  const fractionDigits = Number.isFinite(decimalPlaces) ? Math.max(0, Math.trunc(decimalPlaces)) : 2;
  return new Intl.NumberFormat("en-US", {
    minimumFractionDigits: fractionDigits,
    maximumFractionDigits: fractionDigits,
    useGrouping: false,
  }).format(safeValue);
}

const STRIPE_ZERO_DECIMAL_CURRENCIES = new Set([
  "BIF",
  "CLP",
  "DJF",
  "GNF",
  "JPY",
  "KMF",
  "KRW",
  "MGA",
  "PYG",
  "RWF",
  "VND",
  "VUV",
  "XAF",
  "XOF",
  "XPF",
]);
const STRIPE_WHOLE_UNIT_HUNDRED_CURRENCIES = new Set(["UGX", "ISK"]);
const STRIPE_THREE_DECIMAL_CURRENCIES = new Set(["BHD", "JOD", "KWD", "OMR", "TND"]);
const PAYPAL_ZERO_DECIMAL_CURRENCIES = new Set(["HUF", "JPY", "TWD", "KRW"]);

export function getCurrencyDecimalPlaces(
  currencyCode: string | null | undefined,
  fallback = 2,
): number {
  const safeFallback = Number.isFinite(fallback) ? Math.max(0, Math.trunc(fallback)) : 2;
  if (!currencyCode || currencyCode.trim().length !== 3) {
    return safeFallback;
  }

  try {
    const resolved = new Intl.NumberFormat("en-US", {
      style: "currency",
      currency: currencyCode.trim().toUpperCase(),
    }).resolvedOptions();
    if (typeof resolved.maximumFractionDigits === "number") {
      return resolved.maximumFractionDigits;
    }
  } catch {
    // Unknown or unsupported ISO currency code - use fallback
  }

  return safeFallback;
}

export function getPayPalDecimalPlaces(
  currencyCode: string | null | undefined,
  fallback = 2,
): number {
  const normalized = currencyCode?.trim().toUpperCase() ?? "";
  if (PAYPAL_ZERO_DECIMAL_CURRENCIES.has(normalized)) {
    return 0;
  }

  return getCurrencyDecimalPlaces(normalized, fallback);
}

export function toMinorUnits(amount: number, decimalPlaces = 2): number {
  const fractionDigits = Number.isFinite(decimalPlaces) ? Math.max(0, Math.trunc(decimalPlaces)) : 2;
  return Math.round((Number.isFinite(amount) ? amount : 0) * Math.pow(10, fractionDigits));
}

export function toStripeMinorUnits(
  amount: number,
  currencyCode: string | null | undefined,
  decimalPlaces = 2,
): number {
  const safeAmount = Number.isFinite(amount) ? amount : 0;
  const normalized = currencyCode?.trim().toUpperCase() ?? "";

  if (STRIPE_WHOLE_UNIT_HUNDRED_CURRENCIES.has(normalized)) {
    return Math.round(safeAmount) * 100;
  }

  if (STRIPE_ZERO_DECIMAL_CURRENCIES.has(normalized)) {
    return Math.round(safeAmount);
  }

  if (STRIPE_THREE_DECIMAL_CURRENCIES.has(normalized)) {
    return Math.round((safeAmount * 1000) / 10) * 10;
  }

  // All other ISO currencies supported by Stripe (including HUF and TWD) use 2 decimal places
  // in Stripe's API regardless of Intl.NumberFormat locale defaults.
  const resolvedDecimals =
    normalized.length === 3
      ? 2
      : Number.isFinite(decimalPlaces)
        ? Math.max(0, Math.trunc(decimalPlaces))
        : 2;
  return toMinorUnits(safeAmount, resolvedDecimals);
}

export function getEffectiveDiscount(
  displayPricesIncTax: boolean,
  taxInclusiveDisplayDiscount: number | null | undefined,
  basketDiscount: number | null | undefined,
): number {
  const safeTaxInc =
    typeof taxInclusiveDisplayDiscount === "number" && Number.isFinite(taxInclusiveDisplayDiscount)
      ? taxInclusiveDisplayDiscount
      : 0;
  const safeBasket =
    typeof basketDiscount === "number" && Number.isFinite(basketDiscount) ? basketDiscount : 0;

  if (displayPricesIncTax && safeTaxInc > 0) {
    return safeTaxInc;
  }
  return safeBasket;
}

export function parseOrderTermsTokens(
  text: string | null | undefined,
  t: CheckoutTranslator = defaultTranslate,
): TermsSegment[] {
  const source = text?.trim() || t("checkout.agreeToTermsDefault", "I agree to the terms and conditions");
  const regex = /\{([\w-]+):([^}]+)\}/g;
  const segments: TermsSegment[] = [];
  let lastIndex = 0;

  let match = regex.exec(source);
  while (match !== null) {
    if (match.index > lastIndex) {
      segments.push({ isLink: false, text: source.slice(lastIndex, match.index) });
    }
    segments.push({
      isLink: true,
      key: match[1],
      text: match[2],
    });
    lastIndex = match.index + match[0].length;
    match = regex.exec(source);
  }

  if (lastIndex < source.length) {
    segments.push({ isLink: false, text: source.slice(lastIndex) });
  }

  return segments;
}

export function formatIsoDateLocal(date: Date): string {
  const year = date.getFullYear();
  const month = String(date.getMonth() + 1).padStart(2, "0");
  const day = String(date.getDate()).padStart(2, "0");
  return `${year}-${month}-${day}`;
}

export function buildDeliveryDateConstraints(
  option: CheckoutShippingOptionDto,
  now: Date = new Date(),
): DeliveryDateConstraints {
  const minDays = Math.max(0, option.minDeliveryDays ?? 1);
  const serverMinDate = option.minDeliveryDate ? option.minDeliveryDate.slice(0, 10) : null;
  const minDate =
    serverMinDate && /^\d{4}-\d{2}-\d{2}$/.test(serverMinDate)
      ? serverMinDate
      : formatIsoDateLocal(new Date(now.getFullYear(), now.getMonth(), now.getDate() + minDays));

  let maxDate: string | null = null;
  const serverMaxDate = option.maxDeliveryDate ? option.maxDeliveryDate.slice(0, 10) : null;
  if (serverMaxDate && /^\d{4}-\d{2}-\d{2}$/.test(serverMaxDate)) {
    maxDate = serverMaxDate;
  } else if (typeof option.maxDeliveryDays === "number" && option.maxDeliveryDays >= minDays) {
    const maxDateObj = new Date(now.getFullYear(), now.getMonth(), now.getDate() + option.maxDeliveryDays);
    maxDate = formatIsoDateLocal(maxDateObj);
  }

  let allowedDaysOfWeek: number[] | null = null;
  if (option.allowedDaysOfWeek && option.allowedDaysOfWeek.trim().length > 0) {
    const parsed = option.allowedDaysOfWeek
      .split(",")
      .map((part) => Number.parseInt(part.trim(), 10))
      .filter((day) => Number.isInteger(day) && day >= 0 && day <= 6);
    if (parsed.length > 0) {
      allowedDaysOfWeek = parsed;
    }
  }

  return {
    minDate,
    maxDate,
    allowedDaysOfWeek,
  };
}

export function validateDeliveryDateSelection(
  isoDate: string,
  option: CheckoutShippingOptionDto,
  now: Date = new Date(),
  t: CheckoutTranslator = defaultTranslate,
  locale?: string,
): string | null {
  if (!isoDate) {
    return null;
  }

  const constraints = buildDeliveryDateConstraints(option, now);
  if (isoDate < constraints.minDate) {
    return t("checkout.deliveryDateMinError", "Please choose a delivery date on or after {0}.", constraints.minDate);
  }
  if (constraints.maxDate && isoDate > constraints.maxDate) {
    return t("checkout.deliveryDateMaxError", "Please choose a delivery date on or before {0}.", constraints.maxDate);
  }
  if (constraints.allowedDaysOfWeek) {
    const parts = isoDate.split("-").map((p) => Number.parseInt(p, 10));
    if (parts.length === 3 && parts.every((n) => Number.isFinite(n))) {
      const localDate = new Date(parts[0], parts[1] - 1, parts[2]);
      const dayOfWeek = localDate.getDay();
      if (!constraints.allowedDaysOfWeek.includes(dayOfWeek)) {
        const fallbackDayNames = ["Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat"];
        let formatter: Intl.DateTimeFormat | null = null;
        try {
          formatter = new Intl.DateTimeFormat(locale || undefined, { weekday: "short", timeZone: "UTC" });
        } catch {
          formatter = null;
        }
        const allowedNames = constraints.allowedDaysOfWeek
          .map((d) => (formatter ? formatter.format(new Date(Date.UTC(2024, 0, 7 + d))) : fallbackDayNames[d]))
          .join(", ");
        return t("checkout.deliveryDateAllowedDaysError", "Delivery is available on: {0}.", allowedNames);
      }
    }
  }

  return null;
}

export function getPostalCodeLabel(countryCode: string, t: CheckoutTranslator = defaultTranslate): string {
  switch ((countryCode || "").toUpperCase()) {
    case "US":
      return t("checkout.zipCode", "ZIP code");
    case "GB":
    case "GG":
    case "JE":
    case "IM":
    case "AU":
    case "NZ":
      return t("checkout.postcode", "Postcode");
    case "IE":
      return t("checkout.eircode", "Eircode");
    default:
      return t("checkout.postalCode", "Postal code");
  }
}

export function getRegionLabel(countryCode: string, t: CheckoutTranslator = defaultTranslate): string {
  switch ((countryCode || "").toUpperCase()) {
    case "US":
    case "AU":
      return t("checkout.state", "State");
    case "CA":
      return t("checkout.province", "Province");
    case "GB":
      return t("checkout.county", "County");
    default:
      return t("checkout.stateRegion", "State / Region");
  }
}
