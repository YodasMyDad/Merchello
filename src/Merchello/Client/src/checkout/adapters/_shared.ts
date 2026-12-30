import type {
  ExpressCheckoutConfigDto,
  ExpressQuoteRequestDto,
  ExpressQuoteResponseDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  ExpressCustomerAddress,
  ExpressCustomerData,
  ExpressHostApi,
  ExpressProcessOptions,
  ExpressRefusal,
  ChargeResult,
  ChargeTracking,
  PaymentCustomerContext,
  VaultSettings,
  WidgetOrderRefusal,
} from "../types/payment-adapter.types.js";
import {
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getPayPalDecimalPlaces,
  toMinorUnits,
  toStripeMinorUnits,
} from "../utils/formatting.js";
import { CHARGE_TIMEOUT_MS, createUnconfirmedChargeResult, runCharge } from "../utils/charge-result.js";
import { loadScript, waitForGlobal } from "../utils/script-loader.js";
import { safeRedirect } from "../utils/security.js";

export {
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getPayPalDecimalPlaces,
  toMinorUnits,
  toStripeMinorUnits,
  loadScript,
  waitForGlobal,
};

export interface StripeSdkElement {
  on(event: string, handler: (evt: Record<string, unknown>) => void): void;
  mount(selectorOrElement: string | HTMLElement): void;
  update?(options: Record<string, unknown>): void;
  destroy(): void;
}

export interface StripeSdkElements {
  create(type: string, options?: Record<string, unknown>): StripeSdkElement;
  submit?(): Promise<{ error?: { message?: string } }>;
  update?(options: Record<string, unknown>): void;
  fetchUpdates?(): Promise<{ error?: { message?: string } }>;
}

export interface StripePaymentIntentLike {
  id: string;
  status: string;
}

export interface StripeConfirmError {
  message?: string;
  code?: string;
  payment_intent?: StripePaymentIntentLike;
  setup_intent?: StripePaymentIntentLike;
}

export interface StripeSdkClient {
  elements(options?: Record<string, unknown>): StripeSdkElements;
  confirmPayment?(options: Record<string, unknown>): Promise<{
    error?: StripeConfirmError;
    paymentIntent?: StripePaymentIntentLike;
  }>;
  confirmSetup?(options: Record<string, unknown>): Promise<{
    error?: StripeConfirmError;
    setupIntent?: StripePaymentIntentLike;
  }>;
  confirmCardPayment?(
    clientSecret: string,
    data?: Record<string, unknown>,
    options?: Record<string, unknown>,
  ): Promise<{
    error?: StripeConfirmError;
    paymentIntent?: StripePaymentIntentLike;
  }>;
  confirmCardSetup?(
    clientSecret: string,
    data?: Record<string, unknown>,
    options?: Record<string, unknown>,
  ): Promise<{
    error?: StripeConfirmError;
    setupIntent?: StripePaymentIntentLike;
  }>;
}

const CONFIRMED_STRIPE_INTENT_STATUSES = new Set(["succeeded", "requires_capture", "processing"]);

export function isConfirmedStripePaymentIntentStatus(status: string | undefined | null): boolean {
  return typeof status === "string" && CONFIRMED_STRIPE_INTENT_STATUSES.has(status);
}

export function resolveAdapterCheckoutPath(subPath: string): string {
  const configuredBase = window.MerchelloPayment?.checkoutBaseUrl?.trim() || "/checkout";
  const normalizedBase = configuredBase.replace(/\/+$/, "") || "/checkout";
  const trimmed = (subPath || "").trim();
  if (!trimmed) {
    return normalizedBase;
  }

  // Already prefixed with the configured store checkout base (e.g. "/eu/checkout/...")
  const lowerTrimmed = trimmed.toLowerCase();
  const lowerBase = normalizedBase.toLowerCase();
  if (
    lowerTrimmed === lowerBase ||
    lowerTrimmed.startsWith(`${lowerBase}/`) ||
    lowerTrimmed.startsWith(`${lowerBase}?`)
  ) {
    return trimmed;
  }

  // Strip default "/checkout" prefix before re-attaching store-scoped checkout base
  if (lowerTrimmed === "/checkout") {
    return normalizedBase;
  }
  if (lowerTrimmed.startsWith("/checkout/") || lowerTrimmed.startsWith("/checkout?")) {
    return `${normalizedBase}${trimmed.slice("/checkout".length)}`;
  }

  const normalizedSuffix = trimmed.startsWith("/") || trimmed.startsWith("?") ? trimmed : `/${trimmed}`;
  return `${normalizedBase}${normalizedSuffix}`;
}

/** The page that finds out how a payment without a clear answer ended. */
export function resolvePaymentReturnPath(invoiceId: string | null | undefined, providerAlias: string): string {
  const order = invoiceId ? `invoiceId=${encodeURIComponent(invoiceId)}&` : "";
  return resolveAdapterCheckoutPath(`return?${order}provider=${encodeURIComponent(providerAlias)}`);
}

export function buildStripePendingReturnResult(
  invoiceId: string,
  providerAlias = "stripe",
): ProcessPaymentResultDto {
  return {
    success: true,
    status: "pending",
    invoiceId,
    redirectUrl: resolvePaymentReturnPath(invoiceId, providerAlias),
  };
}

export function getStripeThemeVariables(): Record<string, string> {
  const variables: Record<string, string> = {
    borderRadius: "8px",
    fontFamily: "system-ui, -apple-system, sans-serif",
  };
  if (typeof window === "undefined" || typeof document === "undefined") {
    return variables;
  }
  try {
    const styles = window.getComputedStyle(document.documentElement);
    const readVar = (name: string): string => styles.getPropertyValue(name).trim();
    const colorPrimary = readVar("--color-accent") || readVar("--color-primary");
    const colorBackground = readVar("--checkout-surface") || readVar("--checkout-bg");
    const colorText = readVar("--checkout-text");
    const colorDanger = readVar("--color-error");
    const fontFamily = readVar("--font-body");

    if (colorPrimary) variables.colorPrimary = colorPrimary;
    if (colorBackground) variables.colorBackground = colorBackground;
    if (colorText) variables.colorText = colorText;
    if (colorDanger) variables.colorDanger = colorDanger;
    if (fontFamily) variables.fontFamily = fontFamily;
  } catch {
    // Fallback to safe defaults
  }
  return variables;
}

declare global {
  interface Window {
    Stripe?: (publishableKey: string) => StripeSdkClient;
  }
}

export interface ApplePayContactLike {
  emailAddress?: string;
  givenName?: string;
  familyName?: string;
  phoneNumber?: string;
  // Standard flat ApplePayPaymentContact properties
  addressLines?: string[];
  locality?: string;
  administrativeArea?: string;
  postalCode?: string;
  countryCode?: string;
  // Legacy nested shape (fallback only)
  postalAddress?: {
    street?: string;
    addressLines?: string[];
    city?: string;
    locality?: string;
    state?: string;
    administrativeArea?: string;
    postalCode?: string;
    countryCode?: string;
  };
}

export interface ApplePayPaymentLike {
  token: { paymentData: unknown };
  billingContact?: ApplePayContactLike;
  shippingContact?: ApplePayContactLike;
}

export function extractApplePayAddress(contact?: ApplePayContactLike): ExpressCustomerAddress | null {
  if (!contact) {
    return null;
  }

  // Standard flat ApplePayPaymentContact fields (Apple Pay JS spec)
  if (
    (Array.isArray(contact.addressLines) && contact.addressLines.length > 0) ||
    contact.locality ||
    contact.postalCode ||
    contact.countryCode
  ) {
    return {
      line1: contact.addressLines?.[0] ?? "",
      line2: contact.addressLines?.slice(1).join(" ") ?? "",
      city: contact.locality ?? "",
      region: contact.administrativeArea ?? "",
      postalCode: contact.postalCode ?? "",
      countryCode: (contact.countryCode ?? "").toUpperCase(),
    };
  }

  // Legacy nested postalAddress fallback
  const nested = contact.postalAddress;
  if (!nested) {
    return null;
  }
  const lines = Array.isArray(nested.addressLines)
    ? nested.addressLines
    : (nested.street ?? "").split("\n");

  return {
    line1: lines[0] ?? "",
    line2: lines.slice(1).join(" "),
    city: nested.locality ?? nested.city ?? "",
    region: nested.administrativeArea ?? nested.state ?? "",
    postalCode: nested.postalCode ?? "",
    countryCode: (nested.countryCode ?? "").toUpperCase(),
  };
}

export function extractApplePayCustomerData(payment: ApplePayPaymentLike): ExpressCustomerData {
  const shipping = payment.shippingContact;
  const billing = payment.billingContact;
  const fullName =
    [shipping?.givenName, shipping?.familyName].filter(Boolean).join(" ") ||
    [billing?.givenName, billing?.familyName].filter(Boolean).join(" ");

  return {
    email: shipping?.emailAddress ?? billing?.emailAddress ?? "",
    fullName,
    phone: shipping?.phoneNumber ?? billing?.phoneNumber ?? "",
    shippingAddress: extractApplePayAddress(shipping),
    billingAddress: extractApplePayAddress(billing),
  };
}

export function resolveCheckoutApiUrl(path: string): string {
  if (/^https?:\/\//i.test(path)) {
    return path;
  }
  const normalizedPath = path.startsWith("/") ? path : `/${path}`;
  const baseUrl = window.MerchelloPayment?.apiBaseUrl?.trim();
  if (!baseUrl) {
    return normalizedPath;
  }
  return `${baseUrl.replace(/\/+$/, "")}${normalizedPath}`;
}

export function resolveAbsoluteCheckoutApiUrl(path: string): string {
  const resolved = resolveCheckoutApiUrl(path);
  return new URL(resolved, window.location.origin).toString();
}

export interface ParsedJsonResponse<T> {
  ok: boolean;
  status: number;
  data: T | null;
  errorMessage?: string;
}

export async function parseJsonResponse<T>(
  response: Response,
  fallbackError: string,
): Promise<ParsedJsonResponse<T>> {
  let data: T | null = null;
  try {
    data = (await response.json()) as T;
  } catch {
    data = null;
  }

  if (!response.ok) {
    const record = data && typeof data === "object" ? (data as Record<string, unknown>) : null;
    const errorMessage =
      (typeof record?.errorMessage === "string" && record.errorMessage.trim()) ||
      (typeof record?.message === "string" && record.message.trim()) ||
      (typeof record?.detail === "string" && record.detail.trim()) ||
      (typeof record?.title === "string" && record.title.trim()) ||
      fallbackError;
    return {
      ok: false,
      status: response.status,
      data,
      errorMessage,
    };
  }

  if (data === null) {
    return {
      ok: false,
      status: response.status,
      data: null,
      errorMessage: fallbackError,
    };
  }

  return {
    ok: true,
    status: response.status,
    data,
  };
}

export async function requestExpressQuote(
  request: ExpressQuoteRequestDto,
  checkout?: ExpressHostApi,
): Promise<ExpressQuoteResponseDto> {
  if (checkout && typeof checkout.quoteExpressCheckout === "function") {
    return checkout.quoteExpressCheckout(request);
  }

  const response = await fetchWithTimeout("/api/merchello/checkout/express/quote", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(request),
  });

  const parsed = await parseJsonResponse<ExpressQuoteResponseDto>(
    response,
    "Unable to calculate shipping for this address.",
  );

  if (!parsed.ok || !parsed.data) {
    return {
      success: false,
      isShippable: false,
      errorMessage: parsed.errorMessage || "Unable to calculate shipping for this address.",
      errorCode: "QUOTE_FAILED",
      currencyCode: "USD",
      decimalPlaces: 2,
      subTotal: 0,
      discount: 0,
      tax: 0,
      shipping: 0,
      total: 0,
      totalMinorUnits: 0,
      selectedShippingOptions: {},
      shippingOptions: [],
    };
  }

  return parsed.data;
}

/** What the wallet shows, in the currency it was opened with. */
export function getShownTotal(
  config: ExpressCheckoutConfigDto,
  total: number = config.amount,
): Pick<ExpressProcessOptions, "approvedTotal" | "approvedCurrency"> {
  return { approvedTotal: total, approvedCurrency: config.currency };
}

/** Why the server made no payment for the wallet. When the order costs more now, the page shows the new total too. */
export async function describeExpressRefusal(
  parsed: ParsedJsonResponse<ExpressRefusal>,
  fallbackError: string,
  checkout?: ExpressHostApi,
): Promise<string> {
  const newTotal = parsed.data ? await checkout?.showNewTotal?.(parsed.data) : null;
  return newTotal || parsed.errorMessage || parsed.data?.errorMessage || fallbackError;
}

export function getVaultSettings(): VaultSettings {
  return (
    window.MerchelloPayment?.getVaultSettings?.() ?? {
      savePaymentMethod: false,
      setAsDefaultMethod: false,
    }
  );
}

/** The message for a shopper whose widget got no order from the server. */
export async function describeWidgetRefusal(
  refusal: WidgetOrderRefusal | null | undefined,
  fallbackError: string,
): Promise<string> {
  const described = refusal
    ? await window.MerchelloPayment?.describeWidgetRefusal?.(refusal).catch(() => null)
    : null;
  return described || refusal?.errorMessage || fallbackError;
}

export function getCustomerContext(): PaymentCustomerContext | null {
  return window.MerchelloPayment?.getCustomerContext?.() ?? null;
}

export function safeAdapterRedirect(url: string): void {
  const trimmed = (url || "").trim();
  const lower = trimmed.toLowerCase();
  const resolvedUrl =
    lower === "/checkout" || lower.startsWith("/checkout/") || lower.startsWith("/checkout?")
      ? resolveAdapterCheckoutPath(trimmed)
      : trimmed;

  if (window.MerchelloPayment?.safeRedirect) {
    window.MerchelloPayment.safeRedirect(resolvedUrl, { allowExternal: true });
    return;
  }
  safeRedirect(resolvedUrl, { allowExternal: true });
}

export async function fetchWithTimeout(
  url: string,
  options: RequestInit = {},
  timeoutMs = 30000,
): Promise<Response> {
  const resolvedUrl = resolveCheckoutApiUrl(url);
  const storeKey =
    window.MerchelloPayment?.storeKey?.trim() ||
    window.merchelloStore?.storeKey?.trim() ||
    (typeof document !== "undefined"
      ? document.querySelector<HTMLMetaElement>('meta[name="merchello-store"]')?.content?.trim() || ""
      : "");
  const requestOptions: RequestInit = {
    credentials: "include",
    ...options,
  };
  const method = (requestOptions.method ?? "GET").toUpperCase();
  const isMutating = method !== "GET" && method !== "HEAD" && method !== "OPTIONS";
  if (storeKey || isMutating) {
    if (requestOptions.headers instanceof Headers) {
      const merged = new Headers(requestOptions.headers);
      if (storeKey && !merged.has("X-Merchello-Store")) {
        merged.set("X-Merchello-Store", storeKey);
      }
      if (isMutating && !merged.has("X-Requested-With") && !merged.has("X-Merchello-Csrf")) {
        merged.set("X-Requested-With", "fetch");
      }
      requestOptions.headers = merged;
    } else if (Array.isArray(requestOptions.headers)) {
      const nextHeaders: [string, string][] = [...requestOptions.headers];
      if (storeKey && !nextHeaders.some(([k]) => k.toLowerCase() === "x-merchello-store")) {
        nextHeaders.push(["X-Merchello-Store", storeKey]);
      }
      if (
        isMutating &&
        !nextHeaders.some(([k]) => {
          const lower = k.toLowerCase();
          return lower === "x-requested-with" || lower === "x-merchello-csrf";
        })
      ) {
        nextHeaders.push(["X-Requested-With", "fetch"]);
      }
      requestOptions.headers = nextHeaders;
    } else {
      const record: Record<string, string> = { ...(requestOptions.headers ?? {}) };
      if (storeKey && !Object.keys(record).some((k) => k.toLowerCase() === "x-merchello-store")) {
        record["X-Merchello-Store"] = storeKey;
      }
      if (
        isMutating &&
        !Object.keys(record).some((k) => {
          const lower = k.toLowerCase();
          return lower === "x-requested-with" || lower === "x-merchello-csrf";
        })
      ) {
        record["X-Requested-With"] = "fetch";
      }
      requestOptions.headers = record;
    }
  }
  if (window.MerchelloPayment?.fetchWithTimeout) {
    return window.MerchelloPayment.fetchWithTimeout(resolvedUrl, requestOptions, timeoutMs);
  }
  const controller = new AbortController();
  const id = window.setTimeout(() => controller.abort(), timeoutMs);
  try {
    return await fetch(resolvedUrl, { ...requestOptions, signal: controller.signal });
  } finally {
    window.clearTimeout(id);
  }
}

/**
 * Sends a charge to the server. Always resolves: an answer that never came, or that says nothing about the money, has
 * the status `unconfirmed`. Pass the options of `submit()`, so a retry of the same payment keeps its idempotency key.
 */
export async function postCharge(
  body: Record<string, unknown>,
  tracking: ChargeTracking = {},
  url = "/api/merchello/checkout/process-payment",
): Promise<ChargeResult> {
  return runCharge(async () => {
    const response = await fetchWithTimeout(
      url,
      {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
      },
      CHARGE_TIMEOUT_MS,
    );
    const fallbackError = `Payment failed (${response.status}).`;
    const parsed = await parseJsonResponse<ChargeResult>(response, fallbackError);
    if (parsed.ok && parsed.data) {
      return parsed.data;
    }
    if (parsed.ok || response.ok) {
      return createUnconfirmedChargeResult(response.status);
    }
    const msg = parsed.errorMessage || fallbackError;
    return { ...parsed.data, success: false, error: msg, errorMessage: msg, httpStatus: response.status };
  }, tracking);
}

export function renderAdapterError(container: HTMLElement, message: string): void {
  container.replaceChildren();
  const wrapper = document.createElement("div");
  wrapper.className = "checkout-notice checkout-notice--error block";
  wrapper.setAttribute("role", "alert");

  const title = document.createElement("p");
  title.className = "font-medium";
  title.textContent = "Payment Setup Error";

  const body = document.createElement("p");
  body.className = "mt-1";
  body.textContent = message;

  wrapper.appendChild(title);
  wrapper.appendChild(body);
  container.appendChild(wrapper);
}
