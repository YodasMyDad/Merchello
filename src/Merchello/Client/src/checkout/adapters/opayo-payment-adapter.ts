import type {
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  IMerchelloPaymentAdapter,
  PaymentSubmitOptions,
  PaymentTokenizeResult,
} from "../types/payment-adapter.types.js";
import {
  fetchWithTimeout,
  getCustomerContext,
  loadScript,
  renderAdapterError,
  resolveAbsoluteCheckoutApiUrl,
} from "./_shared.js";

interface OpayoSdkConfiguration {
  merchantSessionKey?: string;
  restHost?: string;
  restBaseUrl?: string;
  isTestMode?: boolean;
  amount?: number;
  currency?: string;
}

interface OpayoDropInTokenizeResult {
  success: boolean;
  cardIdentifier?: string;
  error?: {
    errorMessage?: string;
    message?: string;
  };
}

interface OpayoDropInOptions {
  merchantSessionKey: string;
  containerSelector: string;
  onTokenise(result: OpayoDropInTokenizeResult): void;
}

interface OpayoDropInInstance {
  form(): void;
  tokenise(): void;
  destroy?(): void;
}

interface OpayoThreeDsMessageData {
  cRes?: string;
  cres?: string;
  type?: string;
}

interface OpayoWindowConfig {
  restHost?: string;
  restBaseURL?: string;
  [key: string]: unknown;
}

declare global {
  interface Window {
    OpayoConfig?: OpayoWindowConfig;
    opayoCheckout?: (options: OpayoDropInOptions) => OpayoDropInInstance;
  }
}

const OPAYO_TOKENIZE_TIMEOUT_MS = 20_000;

let currentSession: PaymentSessionResultDto | null = null;
let currentContainer: HTMLElement | null = null;
let currentMerchantSessionKey = "";
let dropInInstance: OpayoDropInInstance | null = null;
let pendingDropInTokenResolver: ((result: PaymentTokenizeResult) => void) | null = null;
let pendingDropInTimeoutId: number | null = null;
let challengeCleanup: (() => void) | null = null;

function setError(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#opayo-errors");
  if (!el) {
    return;
  }
  el.textContent = message;
  el.classList.toggle("hidden", !message);
}

function clampColorDepth(rawDepth: number | undefined): string {
  const depth = typeof rawDepth === "number" && Number.isFinite(rawDepth) ? rawDepth : 24;
  if (depth >= 48) return "48";
  if (depth >= 32) return "32";
  if (depth >= 24) return "24";
  if (depth >= 16) return "16";
  if (depth >= 15) return "15";
  if (depth >= 8) return "8";
  if (depth >= 4) return "4";
  return "1";
}

function collectBrowserDetails(): Record<string, string> {
  const screenHeight = window.screen?.height > 0 ? window.screen.height : 1080;
  const screenWidth = window.screen?.width > 0 ? window.screen.width : 1920;

  return {
    browserColorDepth: clampColorDepth(window.screen?.colorDepth),
    browserScreenHeight: String(screenHeight),
    browserScreenWidth: String(screenWidth),
    browserTZ: String(new Date().getTimezoneOffset()),
    browserLanguage: (navigator.language || "en-GB").slice(0, 8),
    browserUserAgent: navigator.userAgent || "Mozilla/5.0",
  };
}

function clearPendingDropInTokenize(): ((result: PaymentTokenizeResult) => void) | null {
  if (pendingDropInTimeoutId !== null) {
    window.clearTimeout(pendingDropInTimeoutId);
    pendingDropInTimeoutId = null;
  }
  const resolver = pendingDropInTokenResolver;
  pendingDropInTokenResolver = null;
  return resolver;
}

function normalizeOpayoRestHost(rawHost: string | undefined, isTestMode: boolean | undefined): string {
  const defaultHost = isTestMode === false
    ? "https://live.opayo.eu.elavon.com/"
    : "https://sandbox.opayo.eu.elavon.com/";
  const trimmed = (rawHost ?? "").trim();
  if (!trimmed) {
    return defaultHost;
  }
  const withScheme = /^https?:\/\//i.test(trimmed) ? trimmed : `https://${trimmed}`;
  return withScheme.endsWith("/") ? withScheme : `${withScheme}/`;
}

function applyOpayoConfigInPlace(restHost: string, restBaseUrl: string): void {
  if (!window.OpayoConfig || typeof window.OpayoConfig !== "object") {
    window.OpayoConfig = {
      restHost,
      restBaseURL: restBaseUrl,
    };
  } else {
    window.OpayoConfig.restHost = restHost;
    window.OpayoConfig.restBaseURL = restBaseUrl;
  }
}

function buildDropInContainer(container: HTMLElement): void {
  container.replaceChildren();

  const wrapper = document.createElement("div");
  wrapper.id = "opayo-card-form";
  wrapper.className = "space-y-3";

  const dropInMount = document.createElement("div");
  dropInMount.id = "opayo-dropin-container";

  const errorsEl = document.createElement("div");
  errorsEl.id = "opayo-errors";
  errorsEl.className = "checkout-error hidden";
  errorsEl.setAttribute("role", "alert");
  errorsEl.setAttribute("aria-live", "polite");

  wrapper.append(dropInMount, errorsEl);
  container.appendChild(wrapper);
}

function showThreeDsChallengeModal(acsUrl: string, creq: string): Promise<string> {
  return new Promise<string>((resolve, reject) => {
    challengeCleanup?.();

    let expectedOrigin = "";
    try {
      const parsed = new URL(acsUrl, window.location.origin);
      const isSafe =
        parsed.protocol === "https:" ||
        (parsed.protocol === "http:" && parsed.origin === window.location.origin);
      if (!acsUrl || !isSafe) {
        reject(new Error("Invalid 3D Secure challenge URL."));
        return;
      }
      expectedOrigin = parsed.origin;
    } catch {
      reject(new Error("Invalid 3D Secure challenge URL."));
      return;
    }

    const allowedOrigins = new Set<string>([window.location.origin, expectedOrigin]);
    try {
      const apiReturnOrigin = new URL(
        resolveAbsoluteCheckoutApiUrl("/api/merchello/checkout/opayo/3ds-return"),
      ).origin;
      allowedOrigins.add(apiReturnOrigin);
    } catch {
      // Ignore invalid apiBaseUrl override
    }

    const overlay = document.createElement("div");
    overlay.id = "opayo-3ds-overlay";
    overlay.className = "fixed inset-0 z-50 bg-black/50 flex items-center justify-center p-4";
    overlay.setAttribute("role", "dialog");
    overlay.setAttribute("aria-modal", "true");
    overlay.setAttribute("aria-label", "3D Secure Card Verification");

    const modal = document.createElement("div");
    modal.className = "bg-surface rounded-xl shadow-2xl max-w-md w-full overflow-hidden";

    const header = document.createElement("div");
    header.className =
      "flex items-center justify-between px-4 py-3 border-b border-gray-200 font-semibold text-sm";

    const title = document.createElement("span");
    title.textContent = "3D Secure Card Verification";

    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "text-gray-500 hover:text-gray-800 text-xl leading-none px-2";
    closeBtn.setAttribute("aria-label", "Cancel card verification");
    closeBtn.textContent = "×";
    header.append(title, closeBtn);

    const content = document.createElement("div");
    const iframe = document.createElement("iframe");
    iframe.id = "opayo-3ds-iframe";
    iframe.name = "opayo-3ds-iframe";
    iframe.title = "3D Secure Verification";
    iframe.className = "w-full h-[440px] border-0";

    const form = document.createElement("form");
    form.id = "opayo-3ds-form";
    form.target = "opayo-3ds-iframe";
    form.method = "POST";
    form.action = acsUrl;
    form.style.display = "none";

    const creqInput = document.createElement("input");
    creqInput.type = "hidden";
    creqInput.name = "creq";
    creqInput.value = creq;

    form.appendChild(creqInput);
    content.append(iframe, form);
    modal.append(header, content);
    overlay.appendChild(modal);
    document.body.appendChild(overlay);

    let settled = false;
    let timeoutId: number | null = null;

    const cleanup = (): void => {
      window.removeEventListener("message", onMessage);
      if (timeoutId !== null) {
        window.clearTimeout(timeoutId);
        timeoutId = null;
      }
      overlay.remove();
      if (challengeCleanup === cleanup) {
        challengeCleanup = null;
      }
      if (!settled) {
        settled = true;
        reject(new Error("3D Secure verification cancelled."));
      }
    };

    const onMessage = (event: MessageEvent): void => {
      if (event.source !== iframe.contentWindow || !allowedOrigins.has(event.origin)) {
        return;
      }
      const data = event.data as OpayoThreeDsMessageData | null;
      const resolvedCRes = data?.cRes ?? data?.cres;
      if (typeof resolvedCRes === "string" && resolvedCRes.trim().length > 0) {
        settled = true;
        cleanup();
        resolve(resolvedCRes.trim());
      }
    };

    challengeCleanup = cleanup;

    closeBtn.addEventListener("click", () => {
      settled = true;
      cleanup();
      reject(new Error("3D Secure verification cancelled by customer."));
    });

    window.addEventListener("message", onMessage);
    form.submit();

    timeoutId = window.setTimeout(() => {
      if (!settled) {
        settled = true;
        cleanup();
        reject(new Error("3D Secure verification timed out."));
      }
    }, 5 * 60 * 1000);
  });
}

const opayoPaymentAdapter: IMerchelloPaymentAdapter = {
  config: {
    name: "Opayo",
    supportsStandard: true,
    supportsExpress: false,
  },

  async render(container: HTMLElement, session: PaymentSessionResultDto): Promise<void> {
    try {
      this.teardown?.();
      currentSession = session;
      currentContainer = container;

      const sdkConfig = (session.sdkConfiguration ?? {}) as OpayoSdkConfiguration;
      const merchantSessionKey = (
        sdkConfig.merchantSessionKey ||
        session.clientToken ||
        session.sessionId ||
        ""
      ).trim();

      if (!merchantSessionKey) {
        throw new Error("Opayo merchant session key not provided.");
      }

      const restHost = normalizeOpayoRestHost(sdkConfig.restHost, sdkConfig.isTestMode);
      const restBaseUrl = (sdkConfig.restBaseUrl || `${restHost.replace(/\/+$/, "")}/api/v1`).trim();

      currentMerchantSessionKey = merchantSessionKey;

      // Mutate window.OpayoConfig in place before and after loading the Opayo SDK so existing SDK properties are never clobbered.
      applyOpayoConfigInPlace(restHost, restBaseUrl);

      if (session.javaScriptSdkUrl) {
        await loadScript(session.javaScriptSdkUrl);
      }

      applyOpayoConfigInPlace(restHost, restBaseUrl);

      if (typeof window.opayoCheckout !== "function") {
        throw new Error(
          "Opayo secure card fields could not be initialized. Please refresh the page or choose another payment method.",
        );
      }

      buildDropInContainer(container);
      dropInInstance = window.opayoCheckout({
        merchantSessionKey,
        containerSelector: "#opayo-dropin-container",
        onTokenise: (result: OpayoDropInTokenizeResult) => {
          const resolver = clearPendingDropInTokenize();
          if (!resolver) {
            return;
          }
          if (result.success && result.cardIdentifier) {
            resolver({ success: true, nonce: result.cardIdentifier });
          } else {
            const msg =
              result.error?.errorMessage ||
              result.error?.message ||
              "Card tokenization failed.";
            resolver({ success: false, error: msg, errorMessage: msg });
          }
        },
      });
      dropInInstance.form();
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Failed to initialize Opayo payment form.";
      renderAdapterError(container, msg);
      throw error;
    }
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    if (!currentMerchantSessionKey || !dropInInstance) {
      const msg = "Opayo payment form is not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }

    const previousResolver = clearPendingDropInTokenize();
    if (previousResolver) {
      const cancelledMsg = "Card tokenization superseded by a new attempt.";
      previousResolver({ success: false, error: cancelledMsg, errorMessage: cancelledMsg });
    }

    return new Promise<PaymentTokenizeResult>((resolve) => {
      pendingDropInTokenResolver = resolve;
      pendingDropInTimeoutId = window.setTimeout(() => {
        const timedOutResolver = clearPendingDropInTokenize();
        if (timedOutResolver) {
          const msg = "Card tokenization timed out. Please check your card details and try again.";
          timedOutResolver({ success: false, error: msg, errorMessage: msg });
        }
      }, OPAYO_TOKENIZE_TIMEOUT_MS);

      try {
        dropInInstance!.tokenise();
      } catch (error) {
        const failedResolver = clearPendingDropInTokenize();
        const msg = error instanceof Error ? error.message : "Card tokenization failed.";
        if (failedResolver) {
          failedResolver({ success: false, error: msg, errorMessage: msg });
        }
      }
    });
  },

  async submit(invoiceId: string, options: PaymentSubmitOptions = {}): Promise<ProcessPaymentResultDto> {
    setError("");

    const tokenResult = await this.tokenize!();
    if (!tokenResult.success || !tokenResult.nonce) {
      const msg = tokenResult.errorMessage || tokenResult.error || "Card validation failed.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }

    try {
      const cardIdentifier = tokenResult.nonce;
      const ctx = getCustomerContext();
      const billing = options.billingAddress ?? ctx?.billingAddress;
      const resolvedInvoiceId = invoiceId || options.invoiceId || currentSession?.invoiceId || "";
      const methodAlias = currentSession?.methodAlias || "opayo";

      const formData: Record<string, string> = {
        merchantSessionKey: currentMerchantSessionKey,
        sessionId: currentMerchantSessionKey,
        ...collectBrowserDetails(),
        notificationURL: resolveAbsoluteCheckoutApiUrl("/api/merchello/checkout/opayo/3ds-return"),
      };

      if (billing) {
        if (billing.firstName) formData.customerFirstName = billing.firstName;
        if (billing.lastName) formData.customerLastName = billing.lastName;
        const line1 = billing.line1 || billing.addressOne || billing.address1;
        const line2 = billing.line2 || billing.addressTwo || billing.address2;
        const city = billing.city || billing.townCity;
        const postalCode = billing.postalCode || billing.zip;
        if (line1) formData.billingAddress1 = line1;
        if (line2) formData.billingAddress2 = line2;
        if (city) formData.billingCity = city;
        if (postalCode) formData.billingPostalCode = postalCode;
        if (billing.countryCode) formData.billingCountryCode = billing.countryCode;
        if (billing.region) formData.billingState = billing.region;
        if (billing.phone) formData.customerPhone = billing.phone;
      }

      const response = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          invoiceId: resolvedInvoiceId,
          providerAlias: "opayo",
          methodAlias,
          sessionId: currentMerchantSessionKey,
          paymentMethodToken: cardIdentifier,
          idempotencyKey: options.idempotencyKey,
          customerEmail: options.customerEmail || options.email || ctx?.email,
          customerName: options.customerName || billing?.name,
          acceptedTerms: options.acceptedTerms ?? ctx?.acceptedTerms,
          acceptedRecurringBilling: options.acceptedRecurringBilling ?? ctx?.acceptedRecurringBilling,
          formData,
          metadata: formData,
        }),
      });

      let result = (await response.json().catch(() => ({
        success: false,
        errorMessage: `Payment failed (${response.status}).`,
      }))) as ProcessPaymentResultDto;

      if (result.status === "requiresAction" && result.actionRequired) {
        const challengeData = result.actionRequired.challengeData ?? {};
        const acsUrl = String(
          challengeData.acsUrl ||
            result.actionRequired.challengeUrl ||
            challengeData.challengeUrl ||
            "",
        );
        const creq = String(challengeData.creq || challengeData.cReq || "");
        const threeDsTransactionId = String(
          challengeData.threeDsTransactionId ||
            challengeData.transactionId ||
            result.transactionId ||
            "",
        );

        if (!acsUrl || !creq || !threeDsTransactionId) {
          const msg = "Opayo 3D Secure challenge data was incomplete.";
          setError(msg);
          return { success: false, error: msg, errorMessage: msg };
        }

        const cRes = await showThreeDsChallengeModal(acsUrl, creq);
        const challengeResponse = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            invoiceId: resolvedInvoiceId,
            providerAlias: "opayo",
            methodAlias,
            sessionId: currentMerchantSessionKey,
            paymentMethodToken: cardIdentifier,
            idempotencyKey: options.idempotencyKey ? `${options.idempotencyKey}-3ds` : undefined,
            customerEmail: options.customerEmail || options.email || ctx?.email,
            customerName: options.customerName || billing?.name,
            acceptedTerms: options.acceptedTerms ?? ctx?.acceptedTerms,
            acceptedRecurringBilling: options.acceptedRecurringBilling ?? ctx?.acceptedRecurringBilling,
            formData: {
              ...formData,
              cRes,
              transactionId: threeDsTransactionId,
              threeDsTransactionId,
            },
            metadata: {
              ...formData,
              cRes,
              transactionId: threeDsTransactionId,
              threeDsTransactionId,
            },
          }),
        });

        result = (await challengeResponse.json().catch(() => ({
          success: false,
          errorMessage: "3D Secure verification failed.",
        }))) as ProcessPaymentResultDto;
      }

      if (!result.success) {
        const msg = result.errorMessage || result.error || "Payment failed.";
        setError(msg);
        return { ...result, success: false, error: msg, errorMessage: msg };
      }

      return result;
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Payment failed.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  teardown(): void {
    challengeCleanup?.();
    const resolver = clearPendingDropInTokenize();
    if (resolver) {
      const msg = "Payment form was closed.";
      resolver({ success: false, error: msg, errorMessage: msg });
    }
    if (dropInInstance?.destroy) {
      try {
        dropInInstance.destroy();
      } catch {
        // Ignore third-party SDK teardown errors
      }
    }
    dropInInstance = null;
    currentContainer?.replaceChildren();
    currentContainer = null;
    currentSession = null;
    currentMerchantSessionKey = "";
  },
};

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloPaymentAdapters["opayo"] = opayoPaymentAdapter;
window.MerchelloPaymentAdapters["opayo:opayo"] = opayoPaymentAdapter;

export default opayoPaymentAdapter;
