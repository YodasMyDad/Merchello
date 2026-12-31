import type {
  AddressDto,
  AddressLookupAddressDto,
  AddressLookupClientConfigDto,
  AddressLookupSuggestionDto,
  CheckoutBasketDto,
  CheckoutPaymentOptionsDto,
  CheckoutShippingOptionDto,
  CheckoutStateDto,
  ExpressCheckoutConfigDto,
  ExpressQuoteRequestDto,
  ExpressQuoteResponseDto,
  GiftCardCheckoutResultDto,
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
  UpdatePaymentSessionVaultResultDto,
  RegionDto,
  SavedCustomerAddressDto,
  ShippingGroupDto,
  UpsellSuggestionDto,
} from "../types/checkout.types.js";
import type { ExpressCustomerData } from "../types/payment-adapter.types.js";
import { CHARGE_TIMEOUT_MS } from "../utils/charge-result.js";
import { ConnectionLostError } from "./connection-lost-error.js";

const CHECKOUT_BASE_URL = "/api/merchello/checkout";
const STOREFRONT_BASE_URL = "/api/merchello/storefront";

export interface ApiResultBase {
  success: boolean;
  message?: string;
  errorMessage?: string;
  errors?: Record<string, string>;
  warnings?: string[];
}

/**
 * Client-side transport metadata `fetchJson` attaches to failed results. Never sent by the server.
 */
export interface ApiFailureInfo {
  /** HTTP status of the non-OK or unreadable response. */
  httpStatus?: number;
  /**
   * True when the failure is not a well-formed rejection from the checkout API (5xx, 408, 429, a non-JSON or
   * unparseable body, or an error body without a `success` flag), so the server may still have completed
   * the operation. Callers must not treat it as a definitive rejection.
   */
  isAmbiguousFailure?: boolean;
}

export interface InitializeCheckoutPayload {
  countryCode: string;
  regionCode?: string | null;
  stateCode?: string | null;
  postalCode?: string | null;
  autoSelectShipping?: boolean;
  email?: string | null;
  previousShippingSelections?: Record<string, string>;
}

export interface InitializeCheckoutResponse extends ApiResultBase {
  basket?: CheckoutBasketDto;
  shippingGroups?: ShippingGroupDto[];
  combinedShippingTotal?: number;
  formattedCombinedShippingTotal?: string;
  shippingAutoSelected?: boolean;
  currencyDecimalPlaces?: number;
  warnings?: string[];
  fulfillmentMode?: "ship" | "pickup" | string;
  hasPickupLocations?: boolean;
  selectedPickupWarehouseId?: string | null;
  pickupLocations?: CheckoutShippingOptionDto[];
  shippingAddress?: Partial<AddressDto> | null;
  shippingSameAsBilling?: boolean | null;
  pendingDiscountCode?: string | null;
}

export interface SetFulfillmentModePayload {
  fulfillmentMode: "ship" | "pickup";
  pickupWarehouseId?: string | null;
}

export interface SaveAddressesPayload {
  email: string;
  billingAddress: Partial<AddressDto>;
  shippingAddress: Partial<AddressDto>;
  shippingSameAsBilling: boolean;
  acceptsMarketing?: boolean;
  /** False when the shopper did not tick or touch the box. A subscription then stays as it is. */
  hasExplicitMarketingPreference?: boolean;
  password?: string | null;
  isLocalPickup?: boolean;
}

export interface SaveAddressesResponse extends ApiResultBase {
  basket?: CheckoutBasketDto;
  warnings?: string[];
}

export interface SaveShippingPayload {
  selections: Record<string, string>;
  quotedCosts?: Record<string, number>;
  deliveryDates?: Record<string, string>;
}

export interface SaveShippingResponse extends ApiResultBase {
  basket?: CheckoutBasketDto;
  shippingGroups?: ShippingGroupDto[];
  warnings?: string[];
}

export interface DiscountResponse extends ApiResultBase {
  basket?: CheckoutBasketDto;
  discountDelta?: number;
  warnings?: string[];
}

export interface ApplyPromoCodeResponse extends ApiResultBase {
  appliedType?: "discount" | "gift_card" | null;
  basket?: CheckoutBasketDto;
  discountDelta?: number;
  warnings?: string[];
  giftCardResult?: GiftCardCheckoutResultDto;
}

export interface ValidatePasswordResponse {
  success?: boolean;
  isValid: boolean;
  errors: string[];
  message?: string;
  errorMessage?: string;
}

export interface SignInPayload {
  email: string;
  password: string;
  /** True when the shopper typed or changed the address on this page. It is theirs then, whatever email they gave before. */
  areDetailsTypedHere?: boolean;
}

export interface SignInResponse {
  success: boolean;
  errorMessage?: string;
  showForgotPassword?: boolean;
  /** The basket had details of somebody else, which the server removed. The page must not show or save them again. */
  areDetailsRemoved?: boolean;
}

export interface CreditCheckResponse {
  hasCreditLimit: boolean;
  creditLimitExceeded: boolean;
}

export interface TermsContentResponse {
  success: boolean;
  html?: string;
  message?: string;
}

export interface AddressLookupSuggestionsResponse {
  success: boolean;
  errorMessage?: string;
  suggestions: AddressLookupSuggestionDto[];
}

export interface AddressLookupResolveResponse {
  success: boolean;
  errorMessage?: string;
  address?: AddressLookupAddressDto;
}

export interface PaymentReturnResponse extends ApiFailureInfo {
  success: boolean;
  paymentId?: string | null;
  invoiceId?: string | null;
  redirectUrl?: string | null;
  hasPostPurchaseOffers?: boolean;
  /** This browser could not be matched with the order. It says nothing about the payment. */
  isUnknownVisitor?: boolean;
  message?: string | null;
}

export interface ResetPasswordResponse {
  success: boolean;
  errorMessage?: string | null;
  validationErrors?: string[] | null;
}

export interface ExpressProcessPayload {
  providerAlias: string;
  methodAlias: string;
  paymentToken: string;
  customerData: ExpressCustomerData;
  providerData?: Record<string, unknown>;
  approvedTotal?: number;
  approvedCurrency?: string;
  acceptedTerms?: boolean;
  acceptedRecurringBilling?: boolean;
  acceptsMarketing?: boolean;
}

export interface ExpressProcessResponse extends ApiFailureInfo {
  success: boolean;
  /** `unconfirmed` when the wallet may have been charged but nobody knows. */
  status?: string | null;
  invoiceId?: string | null;
  redirectUrl?: string | null;
  hasPostPurchaseOffers?: boolean;
  errorMessage?: string | null;
  errorMessageKey?: string | null;
  formattedTotal?: string | null;
  /** The total for the address in the wallet, when the shopper had not seen it. */
  total?: number | null;
  currency?: string | null;
  message?: string;
}

export interface UpsellEventItem {
  upsellRuleId: string;
  productId: string;
  eventType: "Impression" | "Click";
  displayLocation: number;
}

export interface RecoverUnavailableItemDto {
  lineItemId: string;
  sku?: string | null;
  name?: string | null;
  hasStock: boolean;
  canShipToLocation: boolean;
  statusMessage?: string | null;
}

export interface RecoverBasketResponse extends ApiResultBase {
  basket?: CheckoutBasketDto;
  hasUnavailableItems?: boolean;
  unavailableItems?: RecoverUnavailableItemDto[];
  warnings?: string[];
}

export interface ValidateRecoveryTokenResponse {
  valid: boolean;
  message?: string;
  basketTotal?: number;
  formattedTotal?: string;
  itemCount?: number;
  customerEmail?: string | null;
}

export interface UnsubscribeRecoveryResponse extends ApiResultBase {
  maskedEmail?: string | null;
}

function resolveApiUrl(url: string): string {
  if (!url.startsWith("/")) {
    return url;
  }
  const baseUrl = window.MerchelloPayment?.apiBaseUrl?.trim();
  if (!baseUrl) {
    return url;
  }
  return `${baseUrl.replace(/\/+$/, "")}${url}`;
}

export function resolveActiveStoreKey(): string | null {
  const fromPayment = window.MerchelloPayment?.storeKey?.trim();
  if (fromPayment) {
    return fromPayment;
  }
  const fromStore = window.merchelloStore?.storeKey?.trim();
  if (fromStore) {
    return fromStore;
  }
  if (typeof document !== "undefined") {
    const meta = document.querySelector<HTMLMetaElement>('meta[name="merchello-store"]')?.content?.trim();
    if (meta) {
      return meta;
    }
  }
  if (typeof window !== "undefined" && window.location?.search) {
    const fromQuery = new URLSearchParams(window.location.search).get("storeId")?.trim();
    if (fromQuery) {
      return fromQuery;
    }
  }
  return null;
}

export function resolveCheckoutBaseUrl(): string {
  const raw =
    window.MerchelloPayment?.checkoutBaseUrl?.trim() ||
    window.merchelloStore?.checkoutUrl?.trim() ||
    "/checkout";
  const normalized = raw.replace(/\/+$/, "");
  if (!normalized || !normalized.startsWith("/")) {
    return "/checkout";
  }
  return normalized;
}

export function resolveStoreHomeUrl(): string {
  const raw =
    window.MerchelloPayment?.storeHomeUrl?.trim() ||
    window.merchelloStore?.homeUrl?.trim() ||
    "/";
  return raw.startsWith("/") ? raw : "/";
}

export function resolveCheckoutRedirectUrl(url: string | null | undefined, fallbackUrl: string): string {
  const candidate = url?.trim();
  if (!candidate) {
    return fallbackUrl;
  }

  const checkoutBase = resolveCheckoutBaseUrl();
  if (checkoutBase !== "/checkout") {
    const lower = candidate.toLowerCase();
    if (lower === "/checkout" || lower.startsWith("/checkout/") || lower.startsWith("/checkout?")) {
      return `${checkoutBase}${candidate.slice("/checkout".length)}`;
    }
  }

  return candidate;
}

function mergeStoreHeader(existing?: HeadersInit): HeadersInit | undefined {
  const storeKey = resolveActiveStoreKey();
  if (!storeKey) {
    return existing;
  }

  if (existing instanceof Headers) {
    const merged = new Headers(existing);
    if (!merged.has("X-Merchello-Store")) {
      merged.set("X-Merchello-Store", storeKey);
    }
    return merged;
  }

  if (Array.isArray(existing)) {
    const hasHeader = existing.some(([k]) => k.toLowerCase() === "x-merchello-store");
    return hasHeader ? existing : [...existing, ["X-Merchello-Store", storeKey]];
  }

  const record: Record<string, string> = { ...(existing ?? {}) };
  const hasHeader = Object.keys(record).some((k) => k.toLowerCase() === "x-merchello-store");
  if (!hasHeader) {
    record["X-Merchello-Store"] = storeKey;
  }
  return record;
}

export async function fetchWithTimeout(
  url: string,
  options: RequestInit = {},
  timeoutMs = 30000,
): Promise<Response> {
  const controller = new AbortController();
  const externalSignal = options.signal;

  const onExternalAbort = (): void => {
    controller.abort(externalSignal?.reason);
  };

  if (externalSignal) {
    if (externalSignal.aborted) {
      controller.abort(externalSignal.reason);
    } else {
      externalSignal.addEventListener("abort", onExternalAbort, { once: true });
    }
  }

  const timeoutId = window.setTimeout(() => controller.abort(new DOMException("Request timed out", "TimeoutError")), timeoutMs);

  const mergedHeaders = mergeStoreHeader(options.headers);
  const requestInit: RequestInit = {
    credentials: "include",
    ...options,
    signal: controller.signal,
  };
  if (mergedHeaders !== undefined) {
    requestInit.headers = mergedHeaders;
  }

  try {
    return await fetch(resolveApiUrl(url), requestInit);
  } catch (error) {
    if (externalSignal?.aborted) {
      throw error; // The caller gave this request up itself
    }
    throw new ConnectionLostError(error);
  } finally {
    window.clearTimeout(timeoutId);
    if (externalSignal) {
      externalSignal.removeEventListener("abort", onExternalAbort);
    }
  }
}

function isAmbiguousStatus(status: number): boolean {
  return status >= 500 || status === 408 || status === 429;
}

async function fetchJson<T>(url: string, options: RequestInit = {}, timeoutMs = 30000): Promise<T> {
  const response = await fetchWithTimeout(
    url,
    {
      ...options,
      headers: {
        "Content-Type": "application/json",
        "X-Requested-With": "fetch",
        ...options.headers,
      },
    },
    timeoutMs,
  );

  if (response.status === 204) {
    return { success: true } as T;
  }

  const contentType = response.headers.get("content-type") ?? "";
  const isJson = contentType.includes("application/json") || contentType.includes("+json");

  if (!isJson) {
    if (!response.ok) {
      const msg = `Request failed with status ${response.status}`;
      return {
        success: false,
        message: msg,
        errorMessage: msg,
        httpStatus: response.status,
        isAmbiguousFailure: true,
      } as T;
    }
    return { success: true } as T;
  }

  let data: unknown;
  try {
    data = await response.json();
  } catch {
    const msg = `Invalid server response (status ${response.status})`;
    return {
      success: false,
      message: msg,
      errorMessage: msg,
      httpStatus: response.status,
      isAmbiguousFailure: true,
    } as T;
  }

  if (!response.ok && data && typeof data === "object" && !("success" in data)) {
    const record = data as Record<string, unknown>;
    const msg =
      (typeof record.errorMessage === "string" && record.errorMessage) ||
      (typeof record.error === "string" && record.error) ||
      (typeof record.message === "string" && record.message) ||
      (typeof record.detail === "string" && record.detail) ||
      (typeof record.title === "string" && record.title) ||
      `Request failed with status ${response.status}`;
    return {
      ...record,
      success: false,
      message: msg,
      errorMessage: msg,
      httpStatus: response.status,
      isAmbiguousFailure: true,
    } as T;
  }

  if (!response.ok && data && typeof data === "object") {
    // Server-supplied result (carries its own `success` flag): definitive unless the status itself is retryable.
    return {
      ...(data as Record<string, unknown>),
      httpStatus: response.status,
      ...(isAmbiguousStatus(response.status) ? { isAmbiguousFailure: true } : {}),
    } as T;
  }

  if (!response.ok) {
    // Non-object JSON (`null`, a bare string or number) on an error status is not a checkout API result.
    const msg = `Request failed with status ${response.status}`;
    return {
      success: false,
      message: msg,
      errorMessage: msg,
      httpStatus: response.status,
      isAmbiguousFailure: true,
    } as T;
  }

  return data as T;
}

export class CheckoutApiClient {
  public async getState(
    params: {
      countryCode?: string;
      regionCode?: string;
      postalCode?: string;
      includePaymentOptions?: boolean;
      includeUpsells?: boolean;
    } = {},
    signal?: AbortSignal,
  ): Promise<CheckoutStateDto> {
    const query = new URLSearchParams();
    if (params.countryCode) query.set("countryCode", params.countryCode);
    if (params.regionCode) query.set("regionCode", params.regionCode);
    if (params.postalCode) query.set("postalCode", params.postalCode);
    if (params.includePaymentOptions !== undefined) {
      query.set("includePaymentOptions", String(params.includePaymentOptions));
    }
    if (params.includeUpsells !== undefined) {
      query.set("includeUpsells", String(params.includeUpsells));
    }
    const qs = query.toString();
    return fetchJson<CheckoutStateDto>(`${CHECKOUT_BASE_URL}/state${qs ? `?${qs}` : ""}`, { signal });
  }

  public async getBasket(signal?: AbortSignal): Promise<CheckoutBasketDto> {
    return fetchJson<CheckoutBasketDto>(`${CHECKOUT_BASE_URL}/basket`, { signal });
  }

  public async initialize(
    payload: InitializeCheckoutPayload,
    signal?: AbortSignal,
  ): Promise<InitializeCheckoutResponse> {
    return fetchJson<InitializeCheckoutResponse>(`${CHECKOUT_BASE_URL}/initialize`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async setFulfillmentMode(
    payload: SetFulfillmentModePayload,
    signal?: AbortSignal,
  ): Promise<InitializeCheckoutResponse> {
    return fetchJson<InitializeCheckoutResponse>(`${CHECKOUT_BASE_URL}/fulfillment-mode`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async saveAddresses(
    payload: SaveAddressesPayload,
    signal?: AbortSignal,
  ): Promise<SaveAddressesResponse> {
    return fetchJson<SaveAddressesResponse>(`${CHECKOUT_BASE_URL}/addresses`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async saveShipping(
    payload: SaveShippingPayload,
    signal?: AbortSignal,
  ): Promise<SaveShippingResponse> {
    return fetchJson<SaveShippingResponse>(`${CHECKOUT_BASE_URL}/shipping`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async getRegions(
    addressType: "billing" | "shipping",
    countryCode: string,
    signal?: AbortSignal,
  ): Promise<RegionDto[]> {
    const response = await fetchWithTimeout(
      `${CHECKOUT_BASE_URL}/${addressType}/regions/${encodeURIComponent(countryCode)}`,
      { signal },
    );
    if (!response.ok) {
      throw new Error(`Failed to load ${addressType} regions (${response.status})`);
    }
    const data = await response.json();
    return Array.isArray(data) ? (data as RegionDto[]) : [];
  }

  public async applyDiscount(code: string, signal?: AbortSignal): Promise<DiscountResponse> {
    return fetchJson<DiscountResponse>(`${CHECKOUT_BASE_URL}/discount/apply`, {
      method: "POST",
      body: JSON.stringify({ code }),
      signal,
    });
  }

  public async applyPromoCode(
    code: string,
    pin?: string | null,
    signal?: AbortSignal,
  ): Promise<ApplyPromoCodeResponse> {
    return fetchJson<ApplyPromoCodeResponse>(`${CHECKOUT_BASE_URL}/promo-code/apply`, {
      method: "POST",
      body: JSON.stringify({ code, pin: pin || null }),
      signal,
    });
  }

  public async removeDiscount(discountId: string, signal?: AbortSignal): Promise<DiscountResponse> {
    return fetchJson<DiscountResponse>(
      `${CHECKOUT_BASE_URL}/discount/${encodeURIComponent(discountId)}`,
      {
        method: "DELETE",
        signal,
      },
    );
  }

  public async captureEmail(email: string, signal?: AbortSignal): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(`${CHECKOUT_BASE_URL}/capture-email`, {
      method: "POST",
      body: JSON.stringify({ email }),
      keepalive: true,
      signal,
    });
  }

  public async captureAddress(payload: SaveAddressesPayload, signal?: AbortSignal): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(`${CHECKOUT_BASE_URL}/capture-address`, {
      method: "POST",
      body: JSON.stringify(payload),
      keepalive: true,
      signal,
    });
  }

  public async recoverBasket(token: string, signal?: AbortSignal): Promise<RecoverBasketResponse> {
    return fetchJson<RecoverBasketResponse>(`${CHECKOUT_BASE_URL}/recover/${encodeURIComponent(token)}`, {
      method: "POST",
      signal,
    });
  }

  public async validateRecoveryToken(token: string, signal?: AbortSignal): Promise<ValidateRecoveryTokenResponse> {
    return fetchJson<ValidateRecoveryTokenResponse>(
      `${CHECKOUT_BASE_URL}/recover/${encodeURIComponent(token)}/validate`,
      { signal },
    );
  }

  public async unsubscribeRecovery(token: string, signal?: AbortSignal): Promise<UnsubscribeRecoveryResponse> {
    return fetchJson<UnsubscribeRecoveryResponse>(`${CHECKOUT_BASE_URL}/recover/unsubscribe`, {
      method: "POST",
      body: JSON.stringify({ token }),
      signal,
    });
  }

  public async checkCreditStatus(email: string, signal?: AbortSignal): Promise<CreditCheckResponse> {
    return fetchJson<CreditCheckResponse>(`${CHECKOUT_BASE_URL}/credit-check`, {
      method: "POST",
      body: JSON.stringify({ email }),
      signal,
    });
  }

  public async validatePassword(password: string, signal?: AbortSignal): Promise<ValidatePasswordResponse> {
    return fetchJson<ValidatePasswordResponse>(`${CHECKOUT_BASE_URL}/validate-password`, {
      method: "POST",
      body: JSON.stringify({ password }),
      signal,
    });
  }

  public async signIn(payload: SignInPayload, signal?: AbortSignal): Promise<SignInResponse> {
    return fetchJson<SignInResponse>(`${CHECKOUT_BASE_URL}/sign-in`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async signOut(signal?: AbortSignal): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(`${CHECKOUT_BASE_URL}/sign-out`, {
      method: "POST",
      signal,
    });
  }

  public async forgotPassword(email: string, signal?: AbortSignal): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(`${CHECKOUT_BASE_URL}/forgot-password`, {
      method: "POST",
      body: JSON.stringify({ email }),
      signal,
    });
  }

  public async resetPassword(
    payload: { email: string; token: string; newPassword: string },
    signal?: AbortSignal,
  ): Promise<ResetPasswordResponse> {
    return fetchJson<ResetPasswordResponse>(`${CHECKOUT_BASE_URL}/reset-password`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async getTermsContent(key: string, signal?: AbortSignal): Promise<TermsContentResponse> {
    return fetchJson<TermsContentResponse>(
      `${CHECKOUT_BASE_URL}/terms/${encodeURIComponent(key)}`,
      { signal },
    );
  }

  public async saveOrderNotes(
    payload: {
      customerNote?: string | null;
      deliveryInstructions?: string | null;
      isGift: boolean;
      giftMessage?: string | null;
    },
    signal?: AbortSignal,
  ): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(`${CHECKOUT_BASE_URL}/notes`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async getPaymentOptions(signal?: AbortSignal): Promise<CheckoutPaymentOptionsDto> {
    const result = await fetchJson<CheckoutPaymentOptionsDto & Partial<ApiResultBase>>(
      `${CHECKOUT_BASE_URL}/payment-options`,
      { signal },
    );
    if (result.success === false || !Array.isArray(result.providers)) {
      throw new Error(result.errorMessage || result.message || "Unable to load payment methods.");
    }
    return result;
  }

  public async selectPaymentMethod(
    payload: { providerAlias?: string | null; methodAlias?: string | null },
    signal?: AbortSignal,
  ): Promise<CheckoutBasketDto> {
    return fetchJson<CheckoutBasketDto>(`${CHECKOUT_BASE_URL}/payment-method`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  /**
   * Changes "save payment method" on the payment session that is already on screen (no new session).
   * Short timeout: the request sits in the checkout's write queue, ahead of a Pay press.
   */
  public async updatePaymentSessionVault(
    payload: { providerAlias: string; methodAlias?: string | null; sessionId: string; savePaymentMethod: boolean },
    signal?: AbortSignal,
  ): Promise<UpdatePaymentSessionVaultResultDto> {
    return fetchJson<UpdatePaymentSessionVaultResultDto>(
      `${CHECKOUT_BASE_URL}/payment-session/vault`,
      {
        method: "POST",
        body: JSON.stringify(payload),
        signal,
      },
      10000,
    );
  }

  public async completeFreeOrder(
    payload?: {
      purchaseOrder?: string | null;
      idempotencyKey?: string | null;
      acceptedTerms?: boolean;
      acceptedRecurringBilling?: boolean;
    },
    signal?: AbortSignal,
  ): Promise<ProcessPaymentResultDto> {
    return fetchJson<ProcessPaymentResultDto>(`${CHECKOUT_BASE_URL}/complete-free-order`, {
      method: "POST",
      body: JSON.stringify(payload ?? {}),
      signal,
    });
  }

  public async initiatePayment(
    payload: {
      providerAlias: string;
      methodAlias?: string | null;
      returnUrl: string;
      cancelUrl: string;
      savePaymentMethod?: boolean;
      acceptedTerms?: boolean;
      acceptedRecurringBilling?: boolean;
      quoteTotalShown?: number | null;
      orderTotalShown?: number;
      orderCurrencyShown?: string;
    },
    signal?: AbortSignal,
  ): Promise<PaymentSessionResultDto> {
    return fetchJson<PaymentSessionResultDto>(`${CHECKOUT_BASE_URL}/pay`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async processSavedPayment(
    payload: {
      invoiceId?: string | null;
      savedPaymentMethodId: string;
      idempotencyKey: string;
      confirmedPaymentIntentId?: string | null;
      acceptedTerms?: boolean;
      acceptedRecurringBilling?: boolean;
      quoteTotalShown?: number | null;
      orderTotalShown?: number;
      orderCurrencyShown?: string;
    },
    signal?: AbortSignal,
  ): Promise<ProcessPaymentResultDto & ApiFailureInfo> {
    return fetchJson<ProcessPaymentResultDto & ApiFailureInfo>(
      `${CHECKOUT_BASE_URL}/process-saved-payment`,
      {
        method: "POST",
        body: JSON.stringify(payload),
        signal,
      },
      CHARGE_TIMEOUT_MS,
    );
  }

  public async processDirectPayment(
    payload: {
      invoiceId?: string | null;
      providerAlias: string;
      methodAlias?: string | null;
      formData: Record<string, string>;
      idempotencyKey?: string;
      acceptedTerms?: boolean;
      acceptedRecurringBilling?: boolean;
      quoteTotalShown?: number | null;
      orderTotalShown?: number;
      orderCurrencyShown?: string;
    },
    signal?: AbortSignal,
  ): Promise<ProcessPaymentResultDto> {
    return fetchJson<ProcessPaymentResultDto>(
      `${CHECKOUT_BASE_URL}/process-direct-payment`,
      {
        method: "POST",
        body: JSON.stringify(payload),
        signal,
      },
      CHARGE_TIMEOUT_MS,
    );
  }

  public async checkPaymentReturn(search: string, signal?: AbortSignal): Promise<PaymentReturnResponse> {
    const query = search.startsWith("?") ? search.slice(1) : search;
    return fetchJson<PaymentReturnResponse>(`${CHECKOUT_BASE_URL}/return?${query}`, { signal });
  }

  public async getExpressConfig(signal?: AbortSignal): Promise<ExpressCheckoutConfigDto> {
    return fetchJson<ExpressCheckoutConfigDto>(`${CHECKOUT_BASE_URL}/express-config`, { signal });
  }

  public async quoteExpressCheckout(
    payload: ExpressQuoteRequestDto,
    signal?: AbortSignal,
  ): Promise<ExpressQuoteResponseDto> {
    return fetchJson<ExpressQuoteResponseDto>(`${CHECKOUT_BASE_URL}/express/quote`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async processExpressCheckout(
    payload: ExpressProcessPayload,
    signal?: AbortSignal,
  ): Promise<ExpressProcessResponse> {
    return fetchJson<ExpressProcessResponse>(
      `${CHECKOUT_BASE_URL}/express`,
      {
        method: "POST",
        body: JSON.stringify(payload),
        signal,
      },
      CHARGE_TIMEOUT_MS,
    );
  }

  public async getAddressLookupConfig(signal?: AbortSignal): Promise<AddressLookupClientConfigDto> {
    return fetchJson<AddressLookupClientConfigDto>(`${CHECKOUT_BASE_URL}/address-lookup/config`, { signal });
  }

  public async getAddressLookupSuggestions(
    payload: { query: string; countryCode?: string; limit?: number; sessionId?: string },
    signal?: AbortSignal,
  ): Promise<AddressLookupSuggestionsResponse> {
    return fetchJson<AddressLookupSuggestionsResponse>(`${CHECKOUT_BASE_URL}/address-lookup/suggestions`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async resolveAddressLookup(
    payload: { id: string; countryCode?: string; sessionId?: string },
    signal?: AbortSignal,
  ): Promise<AddressLookupResolveResponse> {
    return fetchJson<AddressLookupResolveResponse>(`${CHECKOUT_BASE_URL}/address-lookup/resolve`, {
      method: "POST",
      body: JSON.stringify(payload),
      signal,
    });
  }

  public async getCheckoutUpsells(
    countryCode: string,
    regionCode?: string | null,
    signal?: AbortSignal,
  ): Promise<UpsellSuggestionDto[]> {
    const params = new URLSearchParams({ location: "Checkout", countryCode });
    if (regionCode) {
      params.set("regionCode", regionCode);
    }
    const response = await fetchWithTimeout(`${STOREFRONT_BASE_URL}/upsells?${params.toString()}`, { signal });
    if (!response.ok) {
      throw new Error(`Failed to load upsells (${response.status})`);
    }
    const data = await response.json();
    return Array.isArray(data) ? (data as UpsellSuggestionDto[]) : [];
  }

  public async trackUpsellEvents(events: UpsellEventItem[], signal?: AbortSignal): Promise<void> {
    if (events.length === 0) return;
    await fetchJson<ApiResultBase>(`${STOREFRONT_BASE_URL}/upsells/events`, {
      method: "POST",
      body: JSON.stringify({ events }),
      signal,
    });
  }

  public async addProductToBasket(productId: string, quantity = 1, signal?: AbortSignal): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(`${STOREFRONT_BASE_URL}/basket/add`, {
      method: "POST",
      body: JSON.stringify({ productId, quantity }),
      signal,
    });
  }

  public async removeLineItemFromBasket(lineItemId: string, signal?: AbortSignal): Promise<ApiResultBase> {
    return fetchJson<ApiResultBase>(
      `${STOREFRONT_BASE_URL}/basket/${encodeURIComponent(lineItemId)}`,
      {
        method: "DELETE",
        signal,
      },
    );
  }

  public async getAppliedGiftCards(signal?: AbortSignal): Promise<GiftCardCheckoutResultDto> {
    return fetchJson<GiftCardCheckoutResultDto>(`${CHECKOUT_BASE_URL}/gift-cards`, { signal });
  }

  public async applyGiftCard(
    code: string,
    pin?: string | null,
    amount?: number | null,
    signal?: AbortSignal,
  ): Promise<GiftCardCheckoutResultDto> {
    return fetchJson<GiftCardCheckoutResultDto>(`${CHECKOUT_BASE_URL}/gift-cards/apply`, {
      method: "POST",
      body: JSON.stringify({ code, pin: pin || null, amount: amount ?? null }),
      signal,
    });
  }

  public async removeGiftCard(
    giftCardId: string,
    signal?: AbortSignal,
  ): Promise<GiftCardCheckoutResultDto> {
    return fetchJson<GiftCardCheckoutResultDto>(
      `${CHECKOUT_BASE_URL}/gift-cards/${encodeURIComponent(giftCardId)}`,
      {
        method: "DELETE",
        signal,
      },
    );
  }

  public async applyStoreCredit(
    amount?: number | null,
    signal?: AbortSignal,
  ): Promise<GiftCardCheckoutResultDto> {
    return fetchJson<GiftCardCheckoutResultDto>(`${CHECKOUT_BASE_URL}/gift-cards/apply-store-credit`, {
      method: "POST",
      body: JSON.stringify(amount != null ? { amount } : {}),
      signal,
    });
  }

  public async removeStoreCredit(signal?: AbortSignal): Promise<GiftCardCheckoutResultDto> {
    return fetchJson<GiftCardCheckoutResultDto>(`${CHECKOUT_BASE_URL}/gift-cards/store-credit`, {
      method: "DELETE",
      signal,
    });
  }

  public async getSavedAddresses(signal?: AbortSignal): Promise<SavedCustomerAddressDto[]> {
    const response = await fetchWithTimeout(`${CHECKOUT_BASE_URL}/saved-addresses`, { signal });
    if (!response.ok) {
      return [];
    }
    const data = await response.json();
    return Array.isArray(data) ? (data as SavedCustomerAddressDto[]) : [];
  }
}

export const checkoutApi = new CheckoutApiClient();
