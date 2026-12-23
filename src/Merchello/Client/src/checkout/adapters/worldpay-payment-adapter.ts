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
  getVaultSettings,
  loadScript,
  renderAdapterError,
  resolveAbsoluteCheckoutApiUrl,
  waitForGlobal,
} from "./_shared.js";

interface WorldpayCheckoutInstance {
  on?(event: string, handler: (evt: Record<string, unknown>) => void): void;
  generateSessionState(cb: (error: { message?: string } | null, sessionState: string) => void): void;
  clear?(): void;
}

declare global {
  interface Window {
    Worldpay?: {
      checkout: {
        init(
          options: Record<string, unknown>,
          callback: (error: { message?: string } | null, checkout: WorldpayCheckoutInstance) => void,
        ): void;
      };
    };
  }
}

let checkoutInstance: WorldpayCheckoutInstance | null = null;
let currentSession: PaymentSessionResultDto | null = null;
let currentContainer: HTMLElement | null = null;
let challengeCleanup: (() => void) | null = null;
let deviceDataCleanup: (() => void) | null = null;

// The 3DS specification gives device data collection at most 10 seconds
const DEVICE_DATA_TIMEOUT_MS = 10_000;

// Device data collection, then at most one challenge
const MAX_3DS_STEPS = 2;

function setError(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#worldpay-errors");
  if (!el) return;
  el.textContent = message;
  el.classList.toggle("hidden", !message);
}

const VALID_EMV_3DS_COLOR_DEPTHS: readonly number[] = [1, 4, 8, 15, 16, 24, 32, 48];

function clampEmvColorDepth(rawDepth: number): string {
  if (!Number.isFinite(rawDepth) || rawDepth <= 0) {
    return "24";
  }

  let selected = VALID_EMV_3DS_COLOR_DEPTHS[0];
  for (const candidate of VALID_EMV_3DS_COLOR_DEPTHS) {
    if (candidate <= rawDepth) {
      selected = candidate;
    } else {
      break;
    }
  }

  return String(selected);
}

function collectDeviceData(): Record<string, string> {
  return {
    userAgent: navigator.userAgent,
    browserLanguage: navigator.language || "en-GB",
    screenHeight: String(window.screen.height),
    screenWidth: String(window.screen.width),
    colorDepth: clampEmvColorDepth(window.screen.colorDepth),
    timeZone: String(new Date().getTimezoneOffset()),
    acceptHeader: "text/html,application/xhtml+xml,application/xml;q=0.9,*/*;q=0.8",
  };
}

function resolveSafeOrigin(rawUrl: string): string | null {
  try {
    const parsed = new URL(rawUrl, window.location.origin);
    const isSafe =
      parsed.protocol === "https:" || (parsed.protocol === "http:" && parsed.origin === window.location.origin);
    return rawUrl && isSafe ? parsed.origin : null;
  } catch {
    return null;
  }
}

function createPostForm(id: string, target: string, action: string, fields: Record<string, string>): HTMLFormElement {
  const form = document.createElement("form");
  form.id = id;
  form.target = target;
  form.method = "POST";
  form.action = action;
  form.style.display = "none";
  for (const [name, value] of Object.entries(fields)) {
    const input = document.createElement("input");
    input.type = "hidden";
    input.name = name;
    input.value = value;
    form.appendChild(input);
  }
  return form;
}

/**
 * Lets the card issuer profile the browser in a hidden iframe. Resolves with the collection reference, or an empty
 * string when none arrives: the payment can continue without it, but is more likely to be challenged.
 */
function collectIssuerDeviceData(data: Record<string, unknown>): Promise<string> {
  return new Promise<string>((resolve) => {
    deviceDataCleanup?.();

    const url = String(data.url || data.challengeUrl || "");
    const jwt = String(data.jwt || "");
    const expectedOrigin = resolveSafeOrigin(url);
    if (!expectedOrigin || !jwt) {
      resolve("");
      return;
    }

    const iframe = document.createElement("iframe");
    iframe.id = "worldpay-3ds-ddc-iframe";
    iframe.name = "worldpay-3ds-ddc-iframe";
    iframe.style.display = "none";
    iframe.title = "Card verification";
    iframe.setAttribute("aria-hidden", "true");
    const form = createPostForm("worldpay-3ds-ddc-form", iframe.name, url, { Bin: String(data.bin || ""), JWT: jwt });

    const finish = (collectionReference: string): void => {
      window.removeEventListener("message", onMessage);
      window.clearTimeout(timeoutId);
      iframe.remove();
      form.remove();
      deviceDataCleanup = null;
      resolve(collectionReference);
    };

    const onMessage = (event: MessageEvent): void => {
      if (event.origin !== expectedOrigin) return;
      let message: unknown = event.data;
      if (typeof message === "string") {
        try {
          message = JSON.parse(message);
        } catch {
          return;
        }
      }
      const result = message as { MessageType?: string; SessionId?: string; Status?: boolean } | null;
      if (result?.MessageType !== "profile.completed") return;
      finish(result.Status === true && typeof result.SessionId === "string" ? result.SessionId : "");
    };

    const timeoutId = window.setTimeout(() => finish(""), DEVICE_DATA_TIMEOUT_MS);
    deviceDataCleanup = () => finish("");
    window.addEventListener("message", onMessage);
    document.body.append(iframe, form);
    form.submit();
  });
}

function showChallengeIframe(challengeData: Record<string, unknown>): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    challengeCleanup?.();

    const rawUrl = String(challengeData.url || challengeData.challengeUrl || "");
    const expectedOrigin = resolveSafeOrigin(rawUrl);
    if (!expectedOrigin) {
      reject(new Error("Invalid 3DS challenge URL."));
      return;
    }

    const allowedOrigins = new Set<string>([window.location.origin, expectedOrigin]);
    try {
      const apiReturnOrigin = new URL(
        resolveAbsoluteCheckoutApiUrl("/api/merchello/checkout/worldpay/3ds-return"),
      ).origin;
      allowedOrigins.add(apiReturnOrigin);
    } catch {
      // Ignore invalid apiBaseUrl; same-origin and challenge origin remain allowed
    }

    const overlay = document.createElement("div");
    overlay.id = "worldpay-3ds-overlay";
    overlay.className = "fixed inset-0 z-50 bg-black/50 flex items-center justify-center p-4";
    overlay.setAttribute("role", "dialog");
    overlay.setAttribute("aria-modal", "true");
    overlay.setAttribute("aria-label", "Card Verification");

    const modal = document.createElement("div");
    modal.className = "bg-surface rounded-xl shadow-2xl max-w-md w-full overflow-hidden";

    const header = document.createElement("div");
    header.className = "flex items-center justify-between px-4 py-3 border-b border-gray-200 font-semibold text-sm";
    const title = document.createElement("span");
    title.textContent = "Card Verification";
    const closeBtn = document.createElement("button");
    closeBtn.type = "button";
    closeBtn.className = "text-gray-500 hover:text-gray-800 text-xl leading-none px-2";
    closeBtn.setAttribute("aria-label", "Close");
    closeBtn.textContent = "×";
    header.append(title, closeBtn);

    const content = document.createElement("div");
    const iframe = document.createElement("iframe");
    iframe.id = "worldpay-3ds-iframe";
    iframe.name = "worldpay-3ds-iframe";
    iframe.className = "w-full h-[440px] border-0";

    const form = createPostForm("worldpay-3ds-form", iframe.name, rawUrl, {
      JWT: String(challengeData.jwt || ""),
      MD: String(challengeData.reference || ""),
    });
    content.append(iframe, form);
    modal.append(header, content);
    overlay.appendChild(modal);
    document.body.appendChild(overlay);

    let settled = false;
    let timeoutId: number | null = null;

    const onMessage = (event: MessageEvent): void => {
      if (!allowedOrigins.has(event.origin)) return;
      if (event.source !== iframe.contentWindow) return;
      const data = event.data as { MessageType?: string; type?: string } | null;
      if (data && data.type === "3ds-challenge-complete") {
        settled = true;
        cleanup();
        resolve();
      }
    };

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
        reject(new Error("3DS verification cancelled."));
      }
    };

    challengeCleanup = cleanup;

    closeBtn.addEventListener("click", () => {
      settled = true;
      cleanup();
      reject(new Error("3DS verification cancelled by user."));
    });

    window.addEventListener("message", onMessage);
    form.submit();

    timeoutId = window.setTimeout(() => {
      if (!settled) {
        settled = true;
        cleanup();
        reject(new Error("3DS verification timed out."));
      }
    }, 5 * 60 * 1000);
  });
}

const worldpayPaymentAdapter: IMerchelloPaymentAdapter = {
  config: {
    name: "WorldPay",
    supportsStandard: true,
    supportsExpress: false,
  },

  async render(container: HTMLElement, session: PaymentSessionResultDto): Promise<void> {
    try {
      worldpayPaymentAdapter.teardown?.();
      currentSession = session;
      currentContainer = container;
      const config = (session.sdkConfiguration ?? {}) as { merchantId?: string };

      if (!config.merchantId) {
        throw new Error("WorldPay merchant ID not provided.");
      }

      await loadScript(session.javaScriptSdkUrl);
      await waitForGlobal("Worldpay.checkout");

      container.replaceChildren();
      const form = document.createElement("form");
      form.id = "worldpay-card-form";
      form.className = "space-y-3";

      const createField = (id: string, labelText: string): HTMLElement => {
        const root = document.createElement("div");
        const label = document.createElement("label");
        label.htmlFor = id;
        label.className = "checkout-label-compact";
        label.textContent = labelText;
        const mount = document.createElement("div");
        mount.id = id;
        mount.className = "checkout-hosted-field";
        root.append(label, mount);
        return root;
      };

      const row = document.createElement("div");
      row.className = "grid grid-cols-2 gap-3";
      row.append(
        createField("worldpay-card-expiry", "Expiry date"),
        createField("worldpay-card-cvv", "Security code"),
      );

      const errorsEl = document.createElement("div");
      errorsEl.id = "worldpay-errors";
      errorsEl.className = "checkout-error hidden";
      errorsEl.setAttribute("role", "alert");

      form.append(createField("worldpay-card-pan", "Card number"), row, errorsEl);
      container.appendChild(form);

      await new Promise<void>((resolve, reject) => {
        window.Worldpay?.checkout.init(
          {
            id: config.merchantId,
            form: "#worldpay-card-form",
            fields: {
              pan: { selector: "#worldpay-card-pan", placeholder: "Card number" },
              cvv: { selector: "#worldpay-card-cvv", placeholder: "CVV" },
              expiry: { selector: "#worldpay-card-expiry", placeholder: "MM/YY" },
            },
            styles: {
              input: {
                "font-size": "16px",
                "font-family": "system-ui, -apple-system, sans-serif",
                color: "#1f2937",
                "line-height": "44px",
              },
              "input.is-valid": { color: "#059669" },
              "input.is-invalid": { color: "#dc2626" },
            },
            enablePanFormatting: true,
          },
          (error, checkout) => {
            if (error) {
              const msg = error.message || "Failed to initialize WorldPay.";
              setError(msg);
              reject(new Error(msg));
              return;
            }
            checkoutInstance = checkout;
            resolve();
          },
        );
      });
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Failed to initialize WorldPay.";
      renderAdapterError(container, msg);
      throw error;
    }
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    if (!checkoutInstance) {
      const msg = "WorldPay payment form not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    return new Promise<PaymentTokenizeResult>((resolve) => {
      checkoutInstance!.generateSessionState((error, sessionState) => {
        if (error) {
          const msg = error.message || "Tokenization failed.";
          resolve({ success: false, error: msg, errorMessage: msg });
          return;
        }
        resolve({ success: true, nonce: sessionState });
      });
    });
  },

  async submit(invoiceId: string, options: PaymentSubmitOptions = {}): Promise<ProcessPaymentResultDto> {
    if (!checkoutInstance) {
      const msg = "WorldPay payment form not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setError("");

    return new Promise<ProcessPaymentResultDto>((resolve) => {
      checkoutInstance!.generateSessionState(async (error, sessionState) => {
        if (error) {
          const msg = error.message || "Card validation failed.";
          setError(msg);
          resolve({ success: false, error: msg, errorMessage: msg });
          return;
        }

        try {
          const vault = getVaultSettings();
          const ctx = getCustomerContext();
          const billing = options.billingAddress ?? ctx?.billingAddress;
          const resolvedInvoiceId = invoiceId || options.invoiceId || currentSession?.invoiceId || "";
          const methodAlias = currentSession?.methodAlias || "cards";

          const metadata: Record<string, string> = {
            ...collectDeviceData(),
            returnUrl: resolveAbsoluteCheckoutApiUrl("/api/merchello/checkout/worldpay/3ds-return"),
            challengeWindowSize: "390x400",
          };
          if (billing) {
            if (billing.line1) metadata.billingAddress1 = billing.line1;
            if (billing.line2) metadata.billingAddress2 = billing.line2;
            if (billing.city) metadata.billingCity = billing.city;
            if (billing.postalCode) metadata.billingPostalCode = billing.postalCode;
            if (billing.countryCode) metadata.billingCountryCode = billing.countryCode;
          }

          const processPayment = async (
            stepMetadata: Record<string, string>,
            idempotencySuffix: string,
          ): Promise<ProcessPaymentResultDto> => {
            const response = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
              method: "POST",
              headers: { "Content-Type": "application/json" },
              body: JSON.stringify({
                invoiceId: resolvedInvoiceId,
                providerAlias: "worldpay",
                methodAlias,
                paymentMethodToken: sessionState,
                idempotencyKey: options.idempotencyKey ? `${options.idempotencyKey}${idempotencySuffix}` : undefined,
                customerEmail: options.customerEmail || options.email || ctx?.email,
                customerName: options.customerName || billing?.name,
                savePaymentMethod: options.savePaymentMethod ?? vault.savePaymentMethod,
                setAsDefaultMethod: options.setAsDefaultMethod ?? vault.setAsDefaultMethod,
                acceptedTerms: options.acceptedTerms ?? ctx?.acceptedTerms,
                acceptedRecurringBilling: options.acceptedRecurringBilling ?? ctx?.acceptedRecurringBilling,
                metadata: { ...metadata, ...stepMetadata },
              }),
            });
            return (await response.json().catch(() => ({
              success: false,
              errorMessage: `Payment failed (${response.status}).`,
            }))) as ProcessPaymentResultDto;
          };

          let result = await processPayment({}, "");
          for (let step = 0; step < MAX_3DS_STEPS && result.status === "requiresAction"; step++) {
            const action = result.actionRequired;
            const data: Record<string, unknown> = {
              ...(action?.challengeData ?? {}),
              ...(action?.challengeUrl ? { url: action.challengeUrl } : {}),
            };
            const threeDSContinuation = String(data.continuation || "");

            if (action?.type === "3ds_device_data") {
              const ddcCollectionReference = await collectIssuerDeviceData(data);
              if (!checkoutInstance) {
                throw new Error("Payment was cancelled.");
              }
              result = await processPayment({ threeDSContinuation, ddcCollectionReference }, "-3ds-device");
            } else if (action?.type === "3ds_challenge") {
              await showChallengeIframe(data);
              result = await processPayment({ threeDSContinuation }, "-3ds");
            } else {
              break;
            }
          }

          if (!result.success) {
            const msg = result.errorMessage || result.error || "Payment failed.";
            setError(msg);
            resolve({ ...result, success: false, error: msg, errorMessage: msg });
            return;
          }

          resolve(result);
        } catch (err) {
          const msg = err instanceof Error ? err.message : "Payment failed.";
          setError(msg);
          resolve({ success: false, error: msg, errorMessage: msg });
        }
      });
    });
  },

  teardown(): void {
    challengeCleanup?.();
    deviceDataCleanup?.();
    if (checkoutInstance?.clear) {
      try {
        checkoutInstance.clear();
      } catch {
        // ignore
      }
    }
    checkoutInstance = null;
    currentSession = null;
    currentContainer = null;
  },
};

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloPaymentAdapters["worldpay"] = worldpayPaymentAdapter;

export default worldpayPaymentAdapter;
