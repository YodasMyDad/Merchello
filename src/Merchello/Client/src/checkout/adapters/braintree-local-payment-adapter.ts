import type {
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  IMerchelloPaymentAdapter,
  PaymentHostApi,
} from "../types/payment-adapter.types.js";
import {
  fetchWithTimeout,
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getCustomerContext,
  getVaultSettings,
  loadScript,
  renderAdapterError,
  resolveAdapterCheckoutPath,
  safeAdapterRedirect,
  waitForGlobal,
} from "./_shared.js";

interface BraintreeLocalPaymentInstance {
  startPayment(options: Record<string, unknown>): Promise<LocalPaymentPayload>;
  closeWindow?(): void;
}

interface LocalPaymentPayload {
  nonce: string;
  type?: string;
  details?: Record<string, unknown>;
}

interface LocalPaymentContext {
  session: PaymentSessionResultDto;
  checkout: PaymentHostApi | null;
  dataCollector: BraintreeDataCollector | null;
  submitId?: number;
}

interface BraintreeTeardownable {
  teardown?(): Promise<void>;
}

interface BraintreeDataCollector extends BraintreeTeardownable {
  deviceData?: string;
}

let clientInstance: BraintreeTeardownable | null = null;
let localPaymentInstance: BraintreeLocalPaymentInstance | null = null;
let dataCollectorInstance: BraintreeDataCollector | null = null;
let currentSession: PaymentSessionResultDto | null = null;
let currentCheckout: PaymentHostApi | null = null;

const DISPLAY_NAMES: Record<string, string> = {
  ideal: "iDEAL",
  bancontact: "Bancontact",
  eps: "eps",
  p24: "Przelewy24",
};

const DEFAULT_COUNTRIES: Record<string, string> = {
  ideal: "NL",
  bancontact: "BE",
  eps: "AT",
  p24: "PL",
};

const DEFAULT_CURRENCIES: Record<string, string> = {
  ideal: "EUR",
  bancontact: "EUR",
  eps: "EUR",
  p24: "PLN",
};

function generateIdempotencyKey(): string {
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID();
  }
  return `bt-lp-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
}

const braintreeLocalPaymentAdapter: IMerchelloPaymentAdapter = {
  async render(
    container: HTMLElement,
    session: PaymentSessionResultDto,
    hostOrContext?: PaymentHostApi | Record<string, unknown>,
  ): Promise<void> {
    try {
      await this.teardown?.();
      currentSession = session;
      currentCheckout = (hostOrContext as PaymentHostApi | undefined) ?? null;
      const config = (session.sdkConfiguration ?? {}) as Record<string, unknown>;
      const methodAlias = (session.methodAlias ?? "").toLowerCase();

      if (!session.clientToken) {
        throw new Error("Braintree client token not provided.");
      }

      await loadScript(session.javaScriptSdkUrl);
      await waitForGlobal("braintree.client");

      if (typeof config.localPaymentSdkUrl === "string") {
        await loadScript(config.localPaymentSdkUrl);
        await waitForGlobal("braintree.localPayment");
      }
      if (typeof config.dataCollectorSdkUrl === "string") {
        await loadScript(config.dataCollectorSdkUrl);
        await waitForGlobal("braintree.dataCollector");
      }

      const bt = window.braintree;
      if (!bt?.client || !bt?.localPayment) {
        throw new Error("Braintree Local Payment SDK unavailable.");
      }

      clientInstance = (await bt.client.create({
        authorization: session.clientToken,
      })) as BraintreeTeardownable;

      localPaymentInstance = (await bt.localPayment.create({
        client: clientInstance,
        merchantAccountId: config.merchantAccountId,
      })) as BraintreeLocalPaymentInstance;

      if (bt.dataCollector) {
        try {
          dataCollectorInstance = (await bt.dataCollector.create({
            client: clientInstance,
          })) as BraintreeDataCollector;
        } catch {
          // Optional fraud collector
        }
      }

      renderLocalPaymentButton(container, methodAlias, config);
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Failed to initialize local payment.";
      renderAdapterError(container, msg);
      throw error;
    }
  },

  async submit(): Promise<ProcessPaymentResultDto> {
    const msg = "Use the payment button above to complete your payment.";
    return { success: false, error: msg, errorMessage: msg };
  },

  async teardown(): Promise<void> {
    localPaymentInstance = null;
    const teardownables = [dataCollectorInstance, clientInstance];
    dataCollectorInstance = null;
    clientInstance = null;
    currentSession = null;
    currentCheckout = null;

    for (const item of teardownables) {
      if (item?.teardown) {
        try {
          await item.teardown();
        } catch {
          // ignore
        }
      }
    }
  },
};

function renderLocalPaymentButton(
  container: HTMLElement,
  methodAlias: string,
  config: Record<string, unknown>,
): void {
  const displayName = DISPLAY_NAMES[methodAlias] || methodAlias.toUpperCase();

  container.replaceChildren();
  const wrapper = document.createElement("div");
  wrapper.className = "flex flex-col items-center gap-3 py-2";

  const button = document.createElement("button");
  button.type = "button";
  button.id = "braintree-local-payment-btn";
  button.className =
    "checkout-button-secondary w-full max-w-xs disabled:opacity-60";
  button.textContent = `Pay with ${displayName}`;

  const info = document.createElement("p");
  info.className = "text-xs text-gray-500 text-center";
  info.textContent = "You will be redirected to complete your payment securely.";

  const errorEl = document.createElement("div");
  errorEl.id = "braintree-local-payment-error";
  errorEl.className = "checkout-error text-center";
  errorEl.setAttribute("role", "alert");

  wrapper.append(button, info, errorEl);
  container.appendChild(wrapper);

  button.addEventListener("click", async () => {
    if (button.disabled) return;
    button.disabled = true;
    errorEl.textContent = "";
    errorEl.textContent = await payInBankWindow(methodAlias, config);
    button.disabled = false;
  });
}

/**
 * Browsers only allow the bank's window during the click itself, so it opens before the order is checked. The SDK keeps
 * it on a loading page until onPaymentStart continues. If the payment may not go ahead, the window closes again.
 * @returns The error to show, or "".
 */
async function payInBankWindow(methodAlias: string, config: Record<string, unknown>): Promise<string> {
  const instance = localPaymentInstance;
  const session = currentSession;
  if (!instance || !session) {
    return "Local payment not initialized.";
  }
  // The form can be gone by the time the bank answers, so keep what the payment needs
  const context: LocalPaymentContext = { session, checkout: currentCheckout, dataCollector: dataCollectorInstance };
  let isOver = false;
  let hasBegun = false;
  let refusal = "";
  let clearance: Promise<boolean> | null = null;
  const checkOnce = (): Promise<boolean> => {
    clearance ??= (async () => {
      try {
        await window.MerchelloPayment?.flushPendingCheckoutData?.();
      } catch {
        return false; // Checkout shows the reason above the payment methods
      }
      if (isOver) {
        return false;
      }
      if (window.MerchelloPayment?.beginExternalSubmit && !window.MerchelloPayment.beginExternalSubmit()) {
        refusal = window.MerchelloPayment.error ? "" : "Another payment is already in progress.";
        return false;
      }
      hasBegun = true;
      context.submitId = window.MerchelloPayment?.externalSubmitId;
      return true;
    })();
    return clearance;
  };

  let didRedirect = false;
  try {
    const payment = instance.startPayment(
      buildPaymentOptions(methodAlias, config, async (goToBank) => {
        if ((await checkOnce()) && !isOver) {
          goToBank();
        }
      }),
    );
    void checkOnce().then((isCleared) => {
      if (!isCleared && !isOver) {
        instance.closeWindow?.();
      }
    });
    const payload = await payment;
    if (!(await checkOnce())) {
      return refusal;
    }
    didRedirect = Boolean((await submitLocalPaymentNonce(payload, context))?.success);
    return "";
  } catch (error) {
    switch ((error as { code?: string })?.code) {
      case "LOCAL_PAYMENT_POPUP_CLOSED":
      case "LOCAL_PAYMENT_WINDOW_CLOSED":
        return refusal;
      case "LOCAL_PAYMENT_WINDOW_OPEN_FAILED":
        return "Your browser blocked the payment window. You haven't been charged. Please allow pop-ups for this site, then try again.";
      default:
        return error instanceof Error ? error.message : "Payment failed. Please try again.";
    }
  } finally {
    isOver = true;
    if (hasBegun && !didRedirect) {
      window.MerchelloPayment?.endExternalSubmit?.(context.submitId);
    }
  }
}

function buildPaymentOptions(
  methodAlias: string,
  config: Record<string, unknown>,
  onReadyForBank: (goToBank: () => void) => Promise<void>,
): Record<string, unknown> {
  const ctx = getCustomerContext();
  const billing = currentCheckout?.billingAddress ?? ctx?.billingAddress;
  const email = currentCheckout?.customerEmail || ctx?.email || String(config.email ?? "");
  const currency = String(
    config.currencyCode || config.currency || ctx?.currency || DEFAULT_CURRENCIES[methodAlias] || ""
  ).trim().toUpperCase();
  if (!currency) {
    throw new Error("Currency is required for local payment methods.");
  }
  const decimals = getCurrencyDecimalPlaces(
    currency,
    typeof config.decimalPlaces === "number" ? config.decimalPlaces : 2,
  );
  const paymentTypeCountryCode = DEFAULT_COUNTRIES[methodAlias];
  const billingCountryCode = String(
    billing?.countryCode || config.countryCode || paymentTypeCountryCode || "",
  )
    .trim()
    .toUpperCase();

  const rawAmount =
    typeof config.amount === "number" || typeof config.amount === "string"
      ? config.amount
      : (ctx?.amount ?? 0);

  const paymentOptions: Record<string, unknown> = {
    paymentType: methodAlias,
    amount: formatFixedSdkAmount(rawAmount, decimals),
    currencyCode: currency,
    fallback: {
      url: String(config.returnUrl || window.location.href),
      buttonText: "Complete Payment",
    },
    onPaymentStart: (_data: unknown, goToBank: () => void) => onReadyForBank(goToBank),
  };

  if (paymentTypeCountryCode) {
    paymentOptions.paymentTypeCountryCode = paymentTypeCountryCode;
  }

  if (email) paymentOptions.email = email;
  if (billing?.firstName || config.givenName) paymentOptions.givenName = billing?.firstName || config.givenName;
  if (billing?.lastName || config.surname) paymentOptions.surname = billing?.lastName || config.surname;
  if (billing?.phone || config.phone) paymentOptions.phone = billing?.phone || config.phone;
  if (billingCountryCode) paymentOptions.countryCode = billingCountryCode;

  if (billing) {
    paymentOptions.address = {
      streetAddress: billing.line1 || "",
      extendedAddress: billing.line2 || "",
      locality: billing.city || "",
      region: billing.region || "",
      postalCode: billing.postalCode || "",
      countryCode: billingCountryCode,
    };
  }

  return paymentOptions;
}

async function submitLocalPaymentNonce(
  payload: LocalPaymentPayload,
  { session, checkout, dataCollector, submitId }: LocalPaymentContext,
): Promise<ProcessPaymentResultDto> {
  const sdkConfig = (session.sdkConfiguration ?? {}) as { invoiceId?: string };
  const ctx = getCustomerContext();
  const resolvedInvoiceId = session.invoiceId || sdkConfig.invoiceId || checkout?.invoiceId || ctx?.invoiceId;
  // False once the shopper gave this payment up. The page then belongs to the next one.
  const ownsPage = (): boolean => checkout?.externalSubmitId === submitId;

  if (!resolvedInvoiceId) {
    throw new Error("Invoice ID not available for local payment.");
  }

  if (checkout && ownsPage()) {
    checkout.isProcessing = true;
    checkout.error = null;
  }

  try {
    const vault = getVaultSettings();
    const consentCtx = getCustomerContext();
    const response = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        invoiceId: resolvedInvoiceId,
        providerAlias: session.providerAlias || "braintree",
        methodAlias: session.methodAlias || "ideal",
        paymentMethodToken: payload.nonce,
        idempotencyKey: generateIdempotencyKey(),
        formData: {
          deviceData: dataCollector?.deviceData ?? "",
          type: payload.type ?? "",
          details: payload.details ? JSON.stringify(payload.details) : "",
        },
        savePaymentMethod: vault.savePaymentMethod,
        setAsDefaultMethod: vault.setAsDefaultMethod,
        acceptedTerms: consentCtx?.acceptedTerms,
        acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
      }),
    });

    const result = (await response.json().catch(() => ({
      success: false,
      errorMessage: "Payment processing failed.",
    }))) as ProcessPaymentResultDto;

    if (!response.ok || !result.success) {
      throw new Error(result.errorMessage || "Payment processing failed.");
    }

    safeAdapterRedirect(
      result.redirectUrl || resolveAdapterCheckoutPath(`confirmation/${result.invoiceId || resolvedInvoiceId}`),
    );
    return result;
  } catch (error) {
    if (checkout && ownsPage()) {
      checkout.error = error instanceof Error ? error.message : "Payment failed.";
    }
    throw error;
  } finally {
    if (checkout && ownsPage()) {
      checkout.isProcessing = false;
    }
  }
}

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
for (const method of ["ideal", "bancontact", "eps", "p24"]) {
  window.MerchelloPaymentAdapters[`braintree:${method}`] = braintreeLocalPaymentAdapter;
}

export default braintreeLocalPaymentAdapter;
