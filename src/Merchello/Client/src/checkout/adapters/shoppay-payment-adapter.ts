import type {
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  IMerchelloPaymentAdapter,
  PaymentHostApi,
  PaymentTokenizeResult,
} from "../types/payment-adapter.types.js";
import {
  describeWidgetRefusal,
  fetchWithTimeout,
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getCustomerContext,
  getVaultSettings,
  renderAdapterError,
  resolveAdapterCheckoutPath,
  resolvePaymentReturnPath,
  safeAdapterRedirect,
} from "./_shared.js";
import { CHARGE_TIMEOUT_MS } from "../utils/charge-result.js";

export interface ShopPayConfigureOptions {
  shopId: number;
  clientId: string;
  debug?: boolean;
}

export interface ShopPayCompleteSessionPayload {
  token: string;
  checkoutUrl: string;
  sourceIdentifier: string;
}

export interface ShopPayConfirmationError {
  type?: string;
  message: string;
}

export interface ShopPayCompleteConfirmationPayload {
  errors?: ShopPayConfirmationError[];
}

export interface ShopPayEventPaymentRequest {
  /** One-time payment token, only present on `paymentconfirmationrequested`. */
  paymentMethod?: string;
}

export interface ShopPayEventPayload {
  token?: string;
  paymentMethod?: string;
  paymentMethodData?: unknown;
  paymentRequest?: ShopPayEventPaymentRequest;
  /** Present on `windowclosed` when a payment was in progress. */
  processingStatus?: { status?: string; reason?: string };
}

export interface ShopPaySdkEvent extends ShopPayEventPayload {
  detail?: ShopPayEventPayload;
}

export interface ShopPaySessionInstance {
  addEventListener(eventName: string, listener: (event: ShopPaySdkEvent) => void): void;
  removeEventListener(eventName: string, listener: (event: ShopPaySdkEvent) => void): void;
  completeSessionRequest(payload: ShopPayCompleteSessionPayload): void | Promise<void>;
  completePaymentConfirmationRequest?(payload?: ShopPayCompleteConfirmationPayload): void | Promise<void>;
  close?(): void;
  abort?(): void;
  destroy?(): void;
}

export interface ShopPayButtonInstance {
  render(target: HTMLElement | string): void | Promise<void>;
  destroy?(): void;
}

export interface ShopPayPaymentRequestSdk {
  configure(options: ShopPayConfigureOptions): void;
  createButton(options?: Record<string, unknown>): ShopPayButtonInstance;
  createSession(options?: Record<string, unknown>): ShopPaySessionInstance;
}

export interface ShopPayGlobal {
  PaymentRequest?: ShopPayPaymentRequestSdk;
}

interface ShopPaySdkConfig {
  shopId?: number | string;
  clientId?: string;
  token?: string;
  checkoutUrl?: string;
  sourceIdentifier?: string;
  orderId?: string;
  amount?: number | string;
  currency?: string;
  locale?: string;
  debug?: boolean;
}

interface ShopPayCreateOrderResponse {
  success?: boolean;
  invoiceId?: string;
  orderId?: string;
  token?: string;
  checkoutUrl?: string;
  sourceIdentifier?: string;
  sdkConfiguration?: Record<string, unknown>;
  errorMessage?: string;
  errorMessageKey?: string | null;
  formattedTotal?: string | null;
}

interface ShopPayCaptureOrderResultDto extends ProcessPaymentResultDto {
  isPending?: boolean;
  requiresAction?: boolean;
  actionUrl?: string | null;
}

interface ShopPayHostCallbacks extends Partial<PaymentHostApi> {
  onPaymentSuccess?: (result: ProcessPaymentResultDto) => void;
  onPaymentError?: (message: string) => void;
}

declare global {
  interface Window {
    ShopPay?: ShopPayGlobal;
  }
}

let currentContainer: HTMLElement | null = null;
let currentButton: ShopPayButtonInstance | null = null;
let currentSessionInstance: ShopPaySessionInstance | null = null;
let currentHostCallbacks: ShopPayHostCallbacks | null = null;
let activeOrderId: string | null = null;
let currentIdempotencyKey: string | null = null;
let isCapturing = false;
let boundSessionRequestedHandler: ((event: ShopPaySdkEvent) => void) | null = null;
let boundConfirmationRequestedHandler: ((event: ShopPaySdkEvent) => void) | null = null;
let boundWindowClosedHandler: ((event: ShopPaySdkEvent) => void) | null = null;
let boundPaymentCompleteHandler: ((event: ShopPaySdkEvent) => void) | null = null;
let boundPaymentAttemptFailedHandler: ((event: ShopPaySdkEvent) => void) | null = null;
let isWindowClosed = false;
let submittedPayment: SubmittedPayment | null = null;
let submittedPaymentTimer: ReturnType<typeof setTimeout> | undefined;

/** Only reached when Shop Pay never reports an outcome. Long enough for 3D Secure inside the Shop Pay window. */
const SHOP_PAY_OUTCOME_TIMEOUT_MS = 180_000;
const UNCONFIRMED_MESSAGE =
  "We couldn't confirm your payment and you may have been charged. Please check your bank or email before trying again.";
const NOT_COMPLETED_MESSAGE = "Your Shop Pay payment wasn't completed. Please try again.";

/** A payment the server has sent to Shopify. Its outcome arrives through Shop Pay's own events. */
interface SubmittedPayment {
  result: ShopPayCaptureOrderResultDto;
  invoiceId: string;
  providerAlias: string;
  submitId: number | undefined;
}

function generateIdempotencyKey(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return `sp-${crypto.randomUUID()}`;
  }
  return `sp-${Date.now()}-${Math.random().toString(36).slice(2, 14)}`;
}

function showInlineError(message: string): void {
  const errorEl = currentContainer?.querySelector<HTMLElement>("#shoppay-errors");
  if (!errorEl) {
    return;
  }
  errorEl.textContent = message;
  errorEl.classList.remove("hidden");
}

function clearInlineError(): void {
  const errorEl = currentContainer?.querySelector<HTMLElement>("#shoppay-errors");
  if (!errorEl) {
    return;
  }
  errorEl.textContent = "";
  errorEl.classList.add("hidden");
}

function parseShopId(value: number | string | undefined): number | null {
  if (typeof value === "number" && Number.isFinite(value) && value > 0) {
    return Math.trunc(value);
  }
  if (typeof value === "string" && value.trim().length > 0) {
    const parsed = Number(value.trim());
    if (Number.isFinite(parsed) && parsed > 0) {
      return Math.trunc(parsed);
    }
  }
  return null;
}

function resolvePaymentLocale(config: ShopPaySdkConfig): string {
  const configured = readNonEmptyString(config.locale);
  if (configured) {
    return configured;
  }

  const docLang = typeof document !== "undefined" ? readNonEmptyString(document.documentElement?.lang) : "";
  if (docLang) {
    return docLang;
  }

  const navLang = typeof navigator !== "undefined" ? readNonEmptyString(navigator.language) : "";
  return navLang || "en";
}

function buildPaymentRequestConfig(
  session: PaymentSessionResultDto,
  config: ShopPaySdkConfig,
): Record<string, unknown> {
  const currency = typeof config.currency === "string" && config.currency.trim().length > 0
    ? config.currency.trim().toUpperCase()
    : "USD";
  const amountNum = typeof config.amount === "number"
    ? config.amount
    : typeof config.amount === "string"
      ? Number(config.amount)
      : 0;
  const decimals = getCurrencyDecimalPlaces(currency);
  const formattedAmount = Number.isFinite(amountNum)
    ? formatFixedSdkAmount(amountNum, decimals)
    : formatFixedSdkAmount(0, decimals);

  return {
    locale: resolvePaymentLocale(config),
    presentmentCurrency: currency,
    subtotal: { amount: formattedAmount, currencyCode: currency },
    total: { amount: formattedAmount, currencyCode: currency },
    sourceIdentifier: config.sourceIdentifier || session.invoiceId || session.sessionId || "",
  };
}

function extractHostCallbacks(
  hostOrContext?: PaymentHostApi | Record<string, unknown>,
): ShopPayHostCallbacks | null {
  if (!hostOrContext || typeof hostOrContext !== "object") {
    return null;
  }
  return hostOrContext as ShopPayHostCallbacks;
}

function readNonEmptyString(value: unknown): string {
  return typeof value === "string" ? value.trim() : "";
}

async function resolveSessionRequestPayload(
  session: PaymentSessionResultDto,
  config: ShopPaySdkConfig,
): Promise<ShopPayCompleteSessionPayload> {
  await window.MerchelloPayment?.flushPendingCheckoutData?.();
  const existingToken = readNonEmptyString(config.token) || readNonEmptyString(config.orderId);
  const existingCheckoutUrl = readNonEmptyString(config.checkoutUrl);
  const existingSourceIdentifier =
    readNonEmptyString(config.sourceIdentifier) || readNonEmptyString(session.invoiceId);

  if (existingToken && existingCheckoutUrl && existingSourceIdentifier) {
    return {
      token: existingToken,
      checkoutUrl: existingCheckoutUrl,
      sourceIdentifier: existingSourceIdentifier,
    };
  }

  const providerAlias = session.providerAlias || "shoppay";
  const vault = getVaultSettings();
  const shown = getCustomerContext();
  const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/create-order`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      sessionId: session.sessionId,
      methodAlias: session.methodAlias || "shoppay",
      savePaymentMethod: vault.savePaymentMethod,
      orderTotalShown: shown?.orderTotalShown,
      orderCurrencyShown: shown?.orderCurrencyShown,
    }),
  });

  const data = (await response.json().catch(() => ({
    success: false,
    errorMessage: `Failed to create Shop Pay order (HTTP ${response.status}).`,
  }))) as ShopPayCreateOrderResponse;

  const sdkConfig = data.sdkConfiguration;
  const resolvedToken =
    readNonEmptyString(sdkConfig?.token) ||
    readNonEmptyString(sdkConfig?.orderId) ||
    readNonEmptyString(data.token) ||
    readNonEmptyString(data.orderId) ||
    existingToken;
  const resolvedCheckoutUrl =
    readNonEmptyString(sdkConfig?.checkoutUrl) ||
    readNonEmptyString(data.checkoutUrl) ||
    existingCheckoutUrl;
  const resolvedSourceIdentifier =
    readNonEmptyString(sdkConfig?.sourceIdentifier) ||
    readNonEmptyString(data.sourceIdentifier) ||
    existingSourceIdentifier ||
    resolvedToken;

  if (!response.ok || !data.success || !resolvedToken || !resolvedCheckoutUrl) {
    throw new Error(await describeWidgetRefusal(data, "Failed to create Shop Pay payment session."));
  }

  if (!session.invoiceId && data.invoiceId) {
    session.invoiceId = data.invoiceId;
  }

  config.token = resolvedToken;
  config.orderId = resolvedToken;
  config.checkoutUrl = resolvedCheckoutUrl;
  config.sourceIdentifier = resolvedSourceIdentifier;

  return {
    token: resolvedToken,
    checkoutUrl: resolvedCheckoutUrl,
    sourceIdentifier: resolvedSourceIdentifier,
  };
}

function takeSubmittedPayment(): SubmittedPayment | null {
  clearTimeout(submittedPaymentTimer);
  submittedPaymentTimer = undefined;
  const submitted = submittedPayment;
  submittedPayment = null;
  return submitted;
}

/** Leaves checkout, or explains an outcome the server couldn't confirm. */
function finishSubmittedPayment(isConfirmedByShopPay: boolean): void {
  const submitted = takeSubmittedPayment();
  if (!submitted) {
    return;
  }

  const { result, invoiceId, providerAlias, submitId } = submitted;
  const isAccepted = result.success === true || result.isPending === true;
  if (!isAccepted && !isConfirmedByShopPay) {
    const message = result.errorMessage || UNCONFIRMED_MESSAGE;
    window.MerchelloPayment?.endExternalSubmit?.(submitId);
    showInlineError(message);
    currentHostCallbacks?.onPaymentError?.(message);
    return;
  }

  if (isAccepted && typeof currentHostCallbacks?.onPaymentSuccess === "function") {
    currentHostCallbacks.onPaymentSuccess(result);
    return;
  }

  const isSettled = result.success === true && result.isPending !== true && result.status !== "pending";
  const fallbackUrl = isSettled
    ? resolveAdapterCheckoutPath(`confirmation/${invoiceId}`)
    : resolvePaymentReturnPath(invoiceId, providerAlias);
  safeAdapterRedirect(result.redirectUrl || fallbackUrl);
}

/** Shop Pay reported that a submitted payment failed. The shopper can try again, in the same window or a new one. */
function releaseFailedPayment(): void {
  const submitted = takeSubmittedPayment();
  if (!submitted) {
    return;
  }
  currentIdempotencyKey = null;
  window.MerchelloPayment?.endExternalSubmit?.(submitted.submitId);
}

function handleWindowClosed(event: ShopPaySdkEvent): void {
  isWindowClosed = true;
  const status = (event.processingStatus ?? event.detail?.processingStatus)?.status;
  if (status === "failed" || status === "abandoned") {
    releaseFailedPayment();
    showInlineError(NOT_COMPLETED_MESSAGE);
    currentHostCallbacks?.onPaymentError?.(NOT_COMPLETED_MESSAGE);
    return;
  }
  // Closing the window doesn't cancel a submitted payment
  finishSubmittedPayment(status === "completed");
}

async function handleSessionRequested(
  shopPaySession: ShopPaySessionInstance,
  session: PaymentSessionResultDto,
  config: ShopPaySdkConfig,
): Promise<void> {
  clearInlineError();
  isWindowClosed = false;
  try {
    const payload = await resolveSessionRequestPayload(session, config);
    activeOrderId = payload.token;
    currentIdempotencyKey = generateIdempotencyKey();
    await shopPaySession.completeSessionRequest(payload);
  } catch (error) {
    const message = error instanceof Error ? error.message : "Failed to initialize Shop Pay session.";
    // Checkout shows its own reason above the payment methods
    if (!window.MerchelloPayment?.error) {
      showInlineError(message);
    }
    try {
      if (typeof shopPaySession.close === "function") {
        shopPaySession.close();
      } else if (typeof shopPaySession.abort === "function") {
        shopPaySession.abort();
      }
    } catch {
      // Ignore SDK close/abort errors when failing session initialization
    }
    currentHostCallbacks?.onPaymentError?.(message);
  }
}

async function handlePaymentConfirmationRequested(
  event: ShopPaySdkEvent,
  shopPaySession: ShopPaySessionInstance,
  session: PaymentSessionResultDto,
  config: ShopPaySdkConfig,
): Promise<void> {
  if (isCapturing) {
    return;
  }

  if (window.MerchelloPayment?.beginExternalSubmit && !window.MerchelloPayment.beginExternalSubmit()) {
    // Checkout shows its own reason above the payment methods, and Shop Pay's window needs it too
    const checkoutReason = window.MerchelloPayment.error;
    const busyMessage = checkoutReason || "Another payment is already in progress.";
    if (checkoutReason) {
      clearInlineError();
    } else {
      showInlineError(busyMessage);
    }
    try {
      await shopPaySession.completePaymentConfirmationRequest?.({
        errors: [{ type: "generalError", message: busyMessage }],
      });
    } catch {
      // Ignore SDK error notification failures
    }
    return;
  }

  isCapturing = true;
  const submitId = window.MerchelloPayment?.externalSubmitId;
  let isHoldingSubmit = false;
  clearInlineError();

  try {
    const providerAlias = session.providerAlias || "shoppay";
    const vault = getVaultSettings();
    const token =
      event.token ||
      event.detail?.token ||
      activeOrderId ||
      config.token ||
      config.orderId ||
      session.sessionId ||
      "";
    const paymentMethodData = event.paymentMethodData ?? event.detail?.paymentMethodData ?? null;
    const paymentMethodToken =
      readNonEmptyString(event.paymentRequest?.paymentMethod) ||
      readNonEmptyString(event.detail?.paymentRequest?.paymentMethod) ||
      readNonEmptyString(event.paymentMethod) ||
      readNonEmptyString(event.detail?.paymentMethod) ||
      undefined;

    if (!token) {
      throw new Error("Shop Pay session token is missing.");
    }

    if (!currentIdempotencyKey) {
      currentIdempotencyKey = generateIdempotencyKey();
    }

    const consentCtx = getCustomerContext();
    const result = await captureOrder(providerAlias, {
      orderId: token,
      sessionId: session.sessionId ?? token,
      invoiceId: session.invoiceId,
      methodAlias: session.methodAlias || "shoppay",
      idempotencyKey: currentIdempotencyKey,
      paymentMethodToken,
      paymentMethodData,
      formData: {
        locale: resolvePaymentLocale(config),
        ...(config.sourceIdentifier ? { sourceIdentifier: config.sourceIdentifier } : {}),
      },
      savePaymentMethod: vault.savePaymentMethod,
      setAsDefaultMethod: vault.setAsDefaultMethod,
      acceptedTerms: consentCtx?.acceptedTerms,
      acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
    });

    const isSubmitted =
      result.success === true ||
      result.isPending === true ||
      result.status === "pending" ||
      result.status === "unconfirmed";
    if (!isSubmitted) {
      throw new Error(result.errorMessage || result.error || "Shop Pay payment confirmation failed.");
    }

    // Shopify may have taken the payment, so Shop Pay is never told about an error from here on. It reports the
    // outcome through paymentcomplete, paymentattemptfailed or windowclosed.
    isHoldingSubmit = true;
    submittedPayment = {
      result,
      invoiceId: result.invoiceId || session.invoiceId || "",
      providerAlias,
      submitId,
    };
    if (isWindowClosed) {
      finishSubmittedPayment(false);
      return;
    }

    submittedPaymentTimer = setTimeout(() => finishSubmittedPayment(false), SHOP_PAY_OUTCOME_TIMEOUT_MS);
    try {
      await shopPaySession.completePaymentConfirmationRequest?.({});
    } catch {
      // Ignore SDK confirmation callback errors after a submitted payment
    }
  } catch (error) {
    const message = error instanceof Error ? error.message : "Shop Pay payment confirmation failed.";
    // A rejected attempt used up its key
    currentIdempotencyKey = null;
    showInlineError(message);
    try {
      await shopPaySession.completePaymentConfirmationRequest?.({
        errors: [{ type: "generalError", message }],
      });
    } catch {
      // Ignore SDK error notification failures
    }
    currentHostCallbacks?.onPaymentError?.(message);
  } finally {
    isCapturing = false;
    if (!isHoldingSubmit) {
      window.MerchelloPayment?.endExternalSubmit?.(submitId);
    }
  }
}

/** Reports a lost or broken response as unconfirmed, because the server may already have submitted the payment. */
async function captureOrder(
  providerAlias: string,
  body: Record<string, unknown>,
): Promise<ShopPayCaptureOrderResultDto> {
  try {
    const response = await fetchWithTimeout(
      `/api/merchello/checkout/${providerAlias}/capture-order`,
      {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify(body),
      },
      CHARGE_TIMEOUT_MS,
    );
    if (response.ok) {
      return (await response.json()) as ShopPayCaptureOrderResultDto;
    }
    if (response.status < 500) {
      const rejection = (await response.json().catch(() => ({}))) as Partial<ShopPayCaptureOrderResultDto>;
      return {
        ...rejection,
        success: false,
        isPending: false,
        status: "failed",
        errorMessage:
          rejection.errorMessage || `Shop Pay payment confirmation failed (HTTP ${response.status}).`,
      };
    }
  } catch {
    // Fall through: no readable response
  }
  return { success: false, status: "unconfirmed", errorMessage: UNCONFIRMED_MESSAGE };
}

async function teardownAdapter(): Promise<void> {
  takeSubmittedPayment();
  if (currentSessionInstance) {
    if (boundSessionRequestedHandler) {
      currentSessionInstance.removeEventListener("sessionrequested", boundSessionRequestedHandler);
    }
    if (boundConfirmationRequestedHandler) {
      currentSessionInstance.removeEventListener("paymentconfirmationrequested", boundConfirmationRequestedHandler);
    }
    if (boundWindowClosedHandler) {
      currentSessionInstance.removeEventListener("windowclosed", boundWindowClosedHandler);
    }
    if (boundPaymentCompleteHandler) {
      currentSessionInstance.removeEventListener("paymentcomplete", boundPaymentCompleteHandler);
    }
    if (boundPaymentAttemptFailedHandler) {
      currentSessionInstance.removeEventListener("paymentattemptfailed", boundPaymentAttemptFailedHandler);
    }

    try {
      currentSessionInstance.destroy?.();
    } catch {
      // Ignore SDK teardown errors
    }
  }

  if (currentButton) {
    try {
      currentButton.destroy?.();
    } catch {
      // Ignore SDK button teardown errors
    }
  }

  currentContainer?.replaceChildren();

  currentSessionInstance = null;
  currentButton = null;
  currentContainer = null;
  currentHostCallbacks = null;
  activeOrderId = null;
  currentIdempotencyKey = null;
  isCapturing = false;
  boundSessionRequestedHandler = null;
  boundConfirmationRequestedHandler = null;
  boundWindowClosedHandler = null;
  boundPaymentCompleteHandler = null;
  boundPaymentAttemptFailedHandler = null;
  isWindowClosed = false;
}

const shopPayPaymentAdapter: IMerchelloPaymentAdapter = {
  config: {
    name: "Shop Pay",
    supportsStandard: true,
    supportsExpress: false,
  },

  async render(
    container: HTMLElement,
    session: PaymentSessionResultDto,
    hostOrContext?: PaymentHostApi | Record<string, unknown>,
  ): Promise<void> {
    try {
      await teardownAdapter();
      currentContainer = container;
      currentHostCallbacks = extractHostCallbacks(hostOrContext);

      const shopPaySdk = window.ShopPay?.PaymentRequest;
      if (!shopPaySdk) {
        throw new Error("Shop Pay SDK not loaded. Ensure the Shop Pay script URL is accessible.");
      }

      const config: ShopPaySdkConfig = { ...((session.sdkConfiguration ?? {}) as ShopPaySdkConfig) };
      const shopId = parseShopId(config.shopId);
      const clientId = typeof config.clientId === "string" ? config.clientId.trim() : "";

      if (shopId === null) {
        throw new Error("Shop Pay shopId configuration is missing or invalid.");
      }
      if (!clientId) {
        throw new Error("Shop Pay clientId configuration is missing.");
      }

      activeOrderId = config.token || config.orderId || session.sessionId || null;

      shopPaySdk.configure({
        shopId,
        clientId,
        debug: Boolean(config.debug),
      });

      container.replaceChildren();
      const wrapper = document.createElement("div");
      wrapper.className = "shoppay-button-wrapper";

      const buttonHost = document.createElement("div");
      buttonHost.id = "shoppay-button-container";

      const errorHost = document.createElement("div");
      errorHost.id = "shoppay-errors";
      errorHost.className = "checkout-error hidden";
      errorHost.setAttribute("role", "alert");

      wrapper.appendChild(buttonHost);
      wrapper.appendChild(errorHost);
      container.appendChild(wrapper);

      const shopPaySession = shopPaySdk.createSession({
        paymentRequest: buildPaymentRequestConfig(session, config),
      });

      boundSessionRequestedHandler = (): void => {
        void handleSessionRequested(shopPaySession, session, config);
      };
      boundConfirmationRequestedHandler = (event: ShopPaySdkEvent): void => {
        void handlePaymentConfirmationRequested(event, shopPaySession, session, config);
      };
      boundPaymentCompleteHandler = (): void => finishSubmittedPayment(true);
      boundPaymentAttemptFailedHandler = (): void => releaseFailedPayment();
      boundWindowClosedHandler = (event: ShopPaySdkEvent): void => {
        handleWindowClosed(event);
        activeOrderId = null;
        currentIdempotencyKey = null;
        config.token = undefined;
        config.orderId = undefined;
        config.checkoutUrl = undefined;
      };

      shopPaySession.addEventListener("sessionrequested", boundSessionRequestedHandler);
      shopPaySession.addEventListener("paymentconfirmationrequested", boundConfirmationRequestedHandler);
      shopPaySession.addEventListener("windowclosed", boundWindowClosedHandler);
      shopPaySession.addEventListener("paymentcomplete", boundPaymentCompleteHandler);
      shopPaySession.addEventListener("paymentattemptfailed", boundPaymentAttemptFailedHandler);
      currentSessionInstance = shopPaySession;

      const button = shopPaySdk.createButton();
      currentButton = button;
      await button.render(buttonHost);
    } catch (error) {
      const hostCallbacks = currentHostCallbacks;
      await teardownAdapter();
      const message = error instanceof Error ? error.message : "Failed to initialize Shop Pay.";
      renderAdapterError(container, message);
      hostCallbacks?.onPaymentError?.(message);
      throw error;
    }
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    const message = "Shop Pay uses a button-based flow. Click the Shop Pay button to complete payment.";
    return {
      success: false,
      error: message,
      errorMessage: message,
      isButtonFlow: true,
    };
  },

  async submit(): Promise<ProcessPaymentResultDto> {
    const message = "Please click the Shop Pay button to complete payment.";
    return {
      success: false,
      error: message,
      errorMessage: message,
    };
  },

  async teardown(): Promise<void> {
    await teardownAdapter();
  },
};

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloPaymentAdapters["shoppay:shoppay"] = shopPayPaymentAdapter;
window.MerchelloPaymentAdapters["shoppay"] = shopPayPaymentAdapter;

export default shopPayPaymentAdapter;
