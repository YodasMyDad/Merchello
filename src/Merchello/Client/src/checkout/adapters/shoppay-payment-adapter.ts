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
  fetchWithTimeout,
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getCustomerContext,
  getVaultSettings,
  renderAdapterError,
  resolveAdapterCheckoutPath,
  safeAdapterRedirect,
} from "./_shared.js";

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

export interface ShopPaySdkEvent {
  token?: string;
  paymentMethodData?: unknown;
  paymentRequest?: unknown;
  detail?: {
    token?: string;
    paymentMethodData?: unknown;
    paymentRequest?: unknown;
  };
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
  const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/create-order`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      sessionId: session.sessionId,
      methodAlias: session.methodAlias || "shoppay",
      savePaymentMethod: vault.savePaymentMethod,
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
    throw new Error(data.errorMessage || "Failed to create Shop Pay payment session.");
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

async function handleSessionRequested(
  shopPaySession: ShopPaySessionInstance,
  session: PaymentSessionResultDto,
  config: ShopPaySdkConfig,
): Promise<void> {
  clearInlineError();
  try {
    const payload = await resolveSessionRequestPayload(session, config);
    activeOrderId = payload.token;
    currentIdempotencyKey = generateIdempotencyKey();
    await shopPaySession.completeSessionRequest(payload);
  } catch (error) {
    const message = error instanceof Error ? error.message : "Failed to initialize Shop Pay session.";
    showInlineError(message);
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
    const busyMessage = "Another payment is already in progress.";
    showInlineError(busyMessage);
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
  let didCompleteOrRedirect = false;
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
    const paymentMethodData =
      event.paymentMethodData ??
      event.detail?.paymentMethodData ??
      event.paymentRequest ??
      event.detail?.paymentRequest ??
      null;

    if (!token) {
      throw new Error("Shop Pay session token is missing.");
    }

    if (!currentIdempotencyKey) {
      currentIdempotencyKey = generateIdempotencyKey();
    }

    const consentCtx = getCustomerContext();
    const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/capture-order`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        orderId: token,
        sessionId: session.sessionId ?? token,
        invoiceId: session.invoiceId,
        methodAlias: session.methodAlias || "shoppay",
        idempotencyKey: currentIdempotencyKey,
        paymentMethodData,
        formData: {
          locale: resolvePaymentLocale(config),
        },
        savePaymentMethod: vault.savePaymentMethod,
        setAsDefaultMethod: vault.setAsDefaultMethod,
        acceptedTerms: consentCtx?.acceptedTerms,
        acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
      }),
    });

    const result = (await response.json().catch(() => ({
      success: false,
      errorMessage: `Shop Pay payment confirmation failed (HTTP ${response.status}).`,
    }))) as ShopPayCaptureOrderResultDto;

    const isPending = result.isPending === true || result.status === "pending";
    const requiresAction = result.requiresAction === true || result.status === "requires_action";

    if (response.ok && (result.success || isPending)) {
      try {
        await shopPaySession.completePaymentConfirmationRequest?.({});
      } catch {
        // Ignore SDK confirmation callback errors after successful capture
      }

      didCompleteOrRedirect = true;
      if (typeof currentHostCallbacks?.onPaymentSuccess === "function") {
        currentHostCallbacks.onPaymentSuccess(result);
      } else {
        const resolvedInvoiceId = result.invoiceId || session.invoiceId || "";
        const fallbackUrl = isPending
          ? resolveAdapterCheckoutPath(
              `return?invoiceId=${encodeURIComponent(resolvedInvoiceId)}&provider=${encodeURIComponent(providerAlias)}`,
            )
          : resolveAdapterCheckoutPath(`confirmation/${resolvedInvoiceId}`);
        safeAdapterRedirect(result.redirectUrl || fallbackUrl);
      }
      return;
    }

    if (requiresAction) {
      const actionUrl =
        readNonEmptyString(result.actionUrl) || readNonEmptyString(result.actionRequired?.redirectUrl);
      if (actionUrl) {
        didCompleteOrRedirect = true;
        try {
          await shopPaySession.completePaymentConfirmationRequest?.({});
        } catch {
          // Ignore SDK confirmation callback errors before action redirect
        }
        safeAdapterRedirect(actionUrl);
        return;
      }
    }

    const errorMessage = result.errorMessage || result.error || "Shop Pay payment confirmation failed.";
    showInlineError(errorMessage);
    try {
      await shopPaySession.completePaymentConfirmationRequest?.({
        errors: [{ type: "generalError", message: errorMessage }],
      });
    } catch {
      // Ignore SDK error notification failures
    }
    currentHostCallbacks?.onPaymentError?.(errorMessage);
  } catch (error) {
    const message = error instanceof Error ? error.message : "Shop Pay payment confirmation failed.";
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
    if (!didCompleteOrRedirect) {
      window.MerchelloPayment?.endExternalSubmit?.();
    }
  }
}

async function teardownAdapter(): Promise<void> {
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
      boundWindowClosedHandler = (): void => {
        isCapturing = false;
        activeOrderId = null;
        currentIdempotencyKey = null;
        config.token = undefined;
        config.orderId = undefined;
        config.checkoutUrl = undefined;
      };

      shopPaySession.addEventListener("sessionrequested", boundSessionRequestedHandler);
      shopPaySession.addEventListener("paymentconfirmationrequested", boundConfirmationRequestedHandler);
      shopPaySession.addEventListener("windowclosed", boundWindowClosedHandler);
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
