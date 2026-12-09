import type {
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  IMerchelloPaymentAdapter,
  PaymentAddressContext,
  PaymentSubmitOptions,
  PaymentTokenizeResult,
} from "../types/payment-adapter.types.js";
import {
  fetchWithTimeout,
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getCustomerContext,
  getVaultSettings,
  loadScript,
  renderAdapterError,
  waitForGlobal,
} from "./_shared.js";

interface BraintreeTeardownable {
  teardown?(): Promise<void>;
}

interface BraintreeHostedFieldsInstance extends BraintreeTeardownable {
  on(event: string, handler: (evt: Record<string, unknown>) => void): void;
  getState(): { fields: Record<string, { isValid: boolean }> };
  tokenize(): Promise<{ nonce: string; type?: string; details?: { bin?: string } }>;
}

interface BraintreeThreeDSecureInstance extends BraintreeTeardownable {
  verifyCard(request: Record<string, unknown>): Promise<{
    nonce?: string;
    liabilityShifted?: boolean;
    liabilityShiftPossible?: boolean;
  }>;
}

interface BraintreeDataCollectorInstance extends BraintreeTeardownable {
  deviceData?: string;
}

let clientInstance: BraintreeTeardownable | null = null;
let hostedFieldsInstance: BraintreeHostedFieldsInstance | null = null;
let dataCollectorInstance: BraintreeDataCollectorInstance | null = null;
let threeDSecureInstance: BraintreeThreeDSecureInstance | null = null;
let currentSession: PaymentSessionResultDto | null = null;
let currentContainer: HTMLElement | null = null;

const DEFAULT_STYLES = {
  input: {
    "font-size": "16px",
    "font-family": "system-ui, -apple-system, sans-serif",
    color: "#1f2937",
    "line-height": "1.5",
  },
  "input:focus": { color: "#111827" },
  ".valid": { color: "#059669" },
  ".invalid": { color: "#dc2626" },
  "::placeholder": { color: "#9ca3af" },
};

function map3dsBillingAddress(addr: PaymentAddressContext | null | undefined): Record<string, string> | undefined {
  if (!addr) return undefined;
  return {
    givenName: addr.firstName || "",
    surname: addr.lastName || "",
    phoneNumber: addr.phone || "",
    streetAddress: addr.line1 || "",
    extendedAddress: addr.line2 || "",
    locality: addr.city || "",
    region: addr.region || "",
    postalCode: addr.postalCode || "",
    countryCodeAlpha2: addr.countryCode || "",
  };
}

function map3dsShippingAddress(addr: PaymentAddressContext | null | undefined): Record<string, string> | undefined {
  if (!addr) return undefined;
  return {
    streetAddress: addr.line1 || "",
    extendedAddress: addr.line2 || "",
    locality: addr.city || "",
    region: addr.region || "",
    postalCode: addr.postalCode || "",
    countryCodeAlpha2: addr.countryCode || "",
  };
}

function setError(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#braintree-errors");
  if (el) {
    el.textContent = message;
  }
}

async function run3dsVerification(
  tokenizeResult: PaymentTokenizeResult,
  options: PaymentSubmitOptions,
): Promise<string> {
  const config = (currentSession?.sdkConfiguration ?? {}) as {
    threeDSecureEnabled?: boolean;
    amount?: string | number;
    currency?: string;
    currencyCode?: string;
    decimalPlaces?: number;
  };
  if (!config.threeDSecureEnabled) {
    return tokenizeResult.nonce ?? "";
  }
  // Fail closed when 3DS is required but SDK did not initialize
  if (!threeDSecureInstance) {
    throw new Error("3D Secure verification is required but could not be initialized. Please refresh and try again.");
  }

  const ctx = getCustomerContext();
  const billing = options.billingAddress ?? ctx?.billingAddress;
  const shipping = options.shippingAddress ?? ctx?.shippingAddress;
  const email = options.email ?? ctx?.email ?? "";

  const currencyCode = config.currencyCode || config.currency || ctx?.currency;
  const decimals = getCurrencyDecimalPlaces(
    currencyCode,
    typeof config.decimalPlaces === "number" ? config.decimalPlaces : 2,
  );

  const additionalInformation: Record<string, unknown> = {
    shippingMethod: options.shippingMethod || (ctx?.isDigitalOnly ? "05" : "03"),
    productCode: options.productCode || (ctx?.isDigitalOnly ? "DIG" : "PHY"),
  };

  if (shipping) {
    const mappedShipping = map3dsShippingAddress(shipping);
    if (mappedShipping) {
      additionalInformation.shippingAddress = mappedShipping;
    }
    if (shipping.firstName) {
      additionalInformation.shippingGivenName = shipping.firstName;
    }
    if (shipping.lastName) {
      additionalInformation.shippingSurname = shipping.lastName;
    }
    if (shipping.phone) {
      additionalInformation.shippingPhone = shipping.phone;
    }
  }

  const request: Record<string, unknown> = {
    nonce: tokenizeResult.nonce,
    bin: tokenizeResult.bin,
    amount: formatFixedSdkAmount(config.amount ?? ctx?.amount ?? 0, decimals),
    email,
    billingAddress: map3dsBillingAddress(billing),
    additionalInformation,
    onLookupComplete: (_data: unknown, next: () => void) => next(),
  };

  try {
    const result = await threeDSecureInstance.verifyCard(request);
    if (!result?.nonce) {
      throw new Error("3D Secure verification did not return a payment token.");
    }
    if (result.liabilityShiftPossible && !result.liabilityShifted) {
      throw new Error("3D Secure authentication failed. Please try again or use another card.");
    }
    return result.nonce;
  } catch (error) {
    if ((error as { code?: string })?.code === "THREEDS_CARDINAL_SDK_CANCELED") {
      throw new Error("Card verification was cancelled. Please try again.");
    }
    throw new Error(error instanceof Error ? error.message : "3D Secure verification failed.");
  }
}

const braintreePaymentAdapter: IMerchelloPaymentAdapter = {
  async render(container: HTMLElement, session: PaymentSessionResultDto): Promise<void> {
    try {
      await this.teardown?.();
      currentSession = session;
      currentContainer = container;
      const config = (session.sdkConfiguration ?? {}) as Record<string, unknown>;

      if (!session.clientToken) {
        throw new Error("Braintree client token not provided.");
      }

      await loadScript(session.javaScriptSdkUrl);
      await waitForGlobal("braintree.client");

      if (typeof config.hostedFieldsSdkUrl === "string") {
        await loadScript(config.hostedFieldsSdkUrl);
        await waitForGlobal("braintree.hostedFields");
      }
      if (typeof config.dataCollectorSdkUrl === "string") {
        await loadScript(config.dataCollectorSdkUrl);
        await waitForGlobal("braintree.dataCollector");
      }
      if (config.threeDSecureEnabled && typeof config.threeDSecureSdkUrl === "string") {
        await loadScript(config.threeDSecureSdkUrl);
        await waitForGlobal("braintree.threeDSecure");
      }

      container.replaceChildren();
      const wrapper = document.createElement("div");
      wrapper.className = "space-y-3";

      const createField = (id: string, labelText: string): { root: HTMLElement; mount: HTMLElement } => {
        const root = document.createElement("div");
        const label = document.createElement("label");
        label.htmlFor = id;
        label.className = "checkout-label-compact";
        label.textContent = labelText;
        const mount = document.createElement("div");
        mount.id = id;
        mount.className = "h-11 px-3 border border-gray-300 rounded-lg bg-white transition-colors";
        root.append(label, mount);
        return { root, mount };
      };

      const num = createField("braintree-card-number", "Card number");
      const exp = createField("braintree-expiration-date", "Expiry date");
      const cvv = createField("braintree-cvv", "Security code");
      const holder = createField("braintree-cardholder-name", "Name on card");

      const row = document.createElement("div");
      row.className = "grid grid-cols-2 gap-3";
      row.append(exp.root, cvv.root);

      const errorsEl = document.createElement("div");
      errorsEl.id = "braintree-errors";
      errorsEl.className = "text-red-600 text-sm";
      errorsEl.setAttribute("role", "alert");

      wrapper.append(num.root, row, holder.root, errorsEl);
      container.appendChild(wrapper);

      const bt = window.braintree;
      if (!bt?.client || !bt?.hostedFields) {
        throw new Error("Braintree SDK failed to load.");
      }

      clientInstance = (await bt.client.create({
        authorization: session.clientToken,
      })) as BraintreeTeardownable;

      const fieldsConfig = (config.fields ?? {}) as Record<string, { placeholder?: string }>;
      hostedFieldsInstance = (await bt.hostedFields.create({
        client: clientInstance,
        styles: config.styles || DEFAULT_STYLES,
        fields: {
          number: {
            container: num.mount,
            placeholder: fieldsConfig.number?.placeholder || "Card number",
          },
          expirationDate: {
            container: exp.mount,
            placeholder: fieldsConfig.expirationDate?.placeholder || "MM/YY",
          },
          cvv: {
            container: cvv.mount,
            placeholder: fieldsConfig.cvv?.placeholder || "CVV",
          },
          cardholderName: {
            container: holder.mount,
            placeholder: fieldsConfig.cardholderName?.placeholder || "Name on card",
          },
        },
      })) as BraintreeHostedFieldsInstance;

      if (bt.dataCollector) {
        try {
          dataCollectorInstance = (await bt.dataCollector.create({
            client: clientInstance,
            paypal: false,
          })) as BraintreeDataCollectorInstance;
        } catch {
          // Optional fraud collector
        }
      }

      if (config.threeDSecureEnabled) {
        if (!bt.threeDSecure) {
          throw new Error("Braintree 3D Secure SDK failed to load.");
        }
        threeDSecureInstance = (await bt.threeDSecure.create({
          version: "2",
          client: clientInstance,
        })) as BraintreeThreeDSecureInstance;
      }

      hostedFieldsInstance.on("validityChange", () => setError(""));
      hostedFieldsInstance.on("focus", () => setError(""));
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Failed to initialize Braintree.";
      renderAdapterError(container, msg);
      throw error;
    }
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    if (!hostedFieldsInstance) {
      const msg = "Braintree not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setError("");
    try {
      const state = hostedFieldsInstance.getState();
      const invalid = Object.entries(state.fields)
        .filter(([, f]) => !f.isValid)
        .map(([k]) => {
          const labels: Record<string, string> = {
            number: "Card Number",
            expirationDate: "Expiry Date",
            cvv: "Security Code",
            cardholderName: "Name on Card",
          };
          return labels[k] || k;
        });

      if (invalid.length > 0) {
        throw new Error(`Please complete: ${invalid.join(", ")}`);
      }

      const payload = await hostedFieldsInstance.tokenize();
      return {
        success: true,
        nonce: payload.nonce,
        type: payload.type || "CreditCard",
        details: payload.details,
        bin: payload.details?.bin,
        deviceData: dataCollectorInstance?.deviceData ?? "",
      };
    } catch (error) {
      const code = (error as { code?: string })?.code;
      let msg = error instanceof Error ? error.message : "Please check your card details.";
      if (code === "HOSTED_FIELDS_FIELDS_EMPTY") {
        msg = "Please enter your card details.";
      } else if (code === "HOSTED_FIELDS_FIELDS_INVALID") {
        msg = "Please check your card details and try again.";
      }
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  async tokenizeWithVerification(options: PaymentSubmitOptions = {}): Promise<PaymentTokenizeResult> {
    const tokenResult = await this.tokenize!();
    if (!tokenResult.success) {
      return tokenResult;
    }
    try {
      const verifiedNonce = await run3dsVerification(tokenResult, options);
      return { ...tokenResult, nonce: verifiedNonce };
    } catch (error) {
      const msg = error instanceof Error ? error.message : "3D Secure verification failed.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  async submit(invoiceId: string, options: PaymentSubmitOptions = {}): Promise<ProcessPaymentResultDto> {
    if (!hostedFieldsInstance) {
      const msg = "Braintree not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setError("");

    try {
      const tokenResult = await this.tokenize!();
      if (!tokenResult.success || !tokenResult.nonce) {
        throw new Error(tokenResult.errorMessage || "Card validation failed.");
      }

      const verifiedNonce = await run3dsVerification(tokenResult, options);
      const vault = getVaultSettings();
      const consentCtx = getCustomerContext();

      const response = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          invoiceId,
          providerAlias: currentSession?.providerAlias || "braintree",
          methodAlias: currentSession?.methodAlias || "cards",
          paymentMethodToken: verifiedNonce,
          idempotencyKey: options.idempotencyKey,
          formData: {
            deviceData: dataCollectorInstance?.deviceData ?? "",
            type: tokenResult.type ?? "",
            details: tokenResult.details ? JSON.stringify(tokenResult.details) : "",
          },
          savePaymentMethod: options.savePaymentMethod ?? vault.savePaymentMethod,
          setAsDefaultMethod: options.setAsDefaultMethod ?? vault.setAsDefaultMethod,
          acceptedTerms: options.acceptedTerms ?? consentCtx?.acceptedTerms,
          acceptedRecurringBilling: options.acceptedRecurringBilling ?? consentCtx?.acceptedRecurringBilling,
        }),
      });

      const result = (await response.json().catch(() => ({
        success: false,
        errorMessage: `Payment failed (${response.status}).`,
      }))) as ProcessPaymentResultDto;

      if (!response.ok || !result.success) {
        throw new Error(result.errorMessage || "Payment processing failed.");
      }
      return result;
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Payment processing failed.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  async teardown(): Promise<void> {
    const items: (BraintreeTeardownable | null)[] = [
      hostedFieldsInstance,
      dataCollectorInstance,
      threeDSecureInstance,
      clientInstance,
    ];
    hostedFieldsInstance = null;
    dataCollectorInstance = null;
    threeDSecureInstance = null;
    clientInstance = null;
    currentSession = null;
    currentContainer = null;

    for (const item of items) {
      if (item?.teardown) {
        try {
          await item.teardown();
        } catch {
          // ignore cleanup errors
        }
      }
    }
  },
};

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloPaymentAdapters["braintree"] = braintreePaymentAdapter;

export default braintreePaymentAdapter;
