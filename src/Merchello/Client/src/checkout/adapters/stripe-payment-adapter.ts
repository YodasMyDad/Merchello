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
  type StripePaymentIntentLike,
  type StripeSdkClient,
  type StripeSdkElement,
  type StripeSdkElements,
  buildStripePendingReturnResult,
  fetchWithTimeout,
  getCustomerContext,
  getStripeThemeVariables,
  getVaultSettings,
  isConfirmedStripePaymentIntentStatus,
  parseJsonResponse,
  renderAdapterError,
  resolveAdapterCheckoutPath,
} from "./_shared.js";

let stripeInstance: StripeSdkClient | null = null;
let stripePublishableKey: string | null = null;
let elementsInstance: StripeSdkElements | null = null;
let paymentElement: StripeSdkElement | null = null;
let currentSession: PaymentSessionResultDto | null = null;
let currentContainer: HTMLElement | null = null;
// True when the card form was mounted without its own country / postcode inputs because the checkout's
// billing address already answers them. Stripe then requires both values on every confirm call.
let hidesBillingAddressFields = false;
// Ends the waiting of a form that is taken off the page while it loads.
let rendering: AbortController | null = null;

function createReplacedError(): Error {
  return new DOMException("The payment form was replaced.", "AbortError");
}

function waitForMountableElement(element: HTMLElement, signal: AbortSignal, timeoutMs = 5000): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    const start = Date.now();
    const check = (): void => {
      if (signal.aborted) {
        reject(createReplacedError());
        return;
      }
      if (element.isConnected) {
        const rect = element.getBoundingClientRect();
        const style = window.getComputedStyle(element);
        if (style.display !== "none" && style.visibility !== "hidden" && rect.width > 0) {
          resolve();
          return;
        }
      }
      if (Date.now() - start > timeoutMs) {
        reject(new Error("Stripe mount target is not visible."));
        return;
      }
      requestAnimationFrame(check);
    };
    requestAnimationFrame(check);
  });
}

function waitForPaymentElementReady(element: StripeSdkElement, signal: AbortSignal, timeoutMs = 6000): Promise<void> {
  return new Promise<void>((resolve, reject) => {
    let settled = false;
    const settle = (finish: () => void): void => {
      if (settled) return;
      settled = true;
      window.clearTimeout(timeoutId);
      signal.removeEventListener("abort", onReplaced);
      finish();
    };
    const onReplaced = (): void => settle(() => reject(createReplacedError()));
    const timeoutId = window.setTimeout(
      () => settle(() => reject(new Error("Stripe Payment Element did not become ready in time."))),
      timeoutMs,
    );
    signal.addEventListener("abort", onReplaced);

    element.on("ready", () => settle(resolve));
    element.on("loaderror", (event) => {
      const errObj = event?.error as { message?: string } | undefined;
      settle(() => reject(new Error(errObj?.message || "Stripe Payment Element failed to load.")));
    });
  });
}

function destroyElement(element: StripeSdkElement): void {
  try {
    element.destroy();
  } catch {
    // Ignore cleanup errors
  }
}

function setErrorText(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#stripe-payment-errors");
  if (!el) return;
  el.textContent = message;
  el.classList.toggle("hidden", !message);
}

function buildReturnUrl(invoiceId: string, options: PaymentSubmitOptions): string {
  const sdkConfig = (currentSession?.sdkConfiguration ?? {}) as { returnUrl?: string };
  const base =
    options.returnUrl ||
    sdkConfig.returnUrl ||
    `${window.location.origin}${resolveAdapterCheckoutPath("return")}`;
  try {
    const url = new URL(base, window.location.origin);
    if (invoiceId && !url.searchParams.has("invoiceId")) {
      url.searchParams.set("invoiceId", invoiceId);
    }
    if (!url.searchParams.has("provider")) {
      url.searchParams.set("provider", currentSession?.providerAlias || "stripe");
    }
    return url.toString();
  } catch {
    return base;
  }
}

function buildBillingDetails(options: PaymentSubmitOptions): Record<string, unknown> | undefined {
  const ctx = getCustomerContext();
  const billing = options.billingAddress ?? ctx?.billingAddress;
  const email = options.email ?? ctx?.email;

  if (!billing && !email && !hidesBillingAddressFields) {
    return undefined;
  }

  const details: Record<string, unknown> = {};
  if (billing?.name) details.name = billing.name;
  if (email) details.email = email;
  if (billing?.phone) details.phone = billing.phone;
  if (billing) {
    const address: Record<string, string> = {};
    if (billing.line1) address.line1 = billing.line1;
    if (billing.line2) address.line2 = billing.line2;
    if (billing.city) address.city = billing.city;
    if (billing.region) address.state = billing.region;
    if (billing.postalCode) address.postal_code = billing.postalCode;
    if (billing.countryCode) address.country = billing.countryCode;
    if (hidesBillingAddressFields) {
      address.country = address.country ?? "";
      address.postal_code = address.postal_code ?? "";
    }
    if (Object.keys(address).length > 0) {
      details.address = address;
    }
  }
  if (hidesBillingAddressFields && !details.address) {
    details.address = { country: "", postal_code: "" };
  }
  return Object.keys(details).length > 0 ? details : undefined;
}

/**
 * The shopper has already given their billing address in the checkout, so the card form starts from it and
 * does not ask for country / postcode a second time.
 */
function buildPaymentElementOptions(): Record<string, unknown> {
  hidesBillingAddressFields = false;
  const elementOptions: Record<string, unknown> = { layout: "tabs" };
  const hasBillingCountry = Boolean(getCustomerContext()?.billingAddress?.countryCode);
  const defaults = buildBillingDetails({});
  if (defaults) {
    elementOptions.defaultValues = { billingDetails: defaults };
  }
  if (hasBillingCountry) {
    hidesBillingAddressFields = true;
    elementOptions.fields = { billingDetails: { address: { country: "never", postalCode: "never" } } };
  }
  return elementOptions;
}

function isSetupIntentSession(session: PaymentSessionResultDto | null): boolean {
  const sdkConfig = (session?.sdkConfiguration ?? {}) as { isSetupIntent?: boolean; clientSecret?: string };
  if (sdkConfig.isSetupIntent === true) {
    return true;
  }
  const secret = session?.clientSecret || sdkConfig.clientSecret || "";
  return secret.startsWith("seti_");
}

const stripePaymentAdapter: IMerchelloPaymentAdapter = {
  async render(container: HTMLElement, session: PaymentSessionResultDto): Promise<void> {
    this.teardown?.();
    const controller = new AbortController();
    const { signal } = controller;
    rendering = controller;
    try {
      currentSession = session;
      currentContainer = container;
      const sdkConfig = (session.sdkConfiguration ?? {}) as {
        publishableKey?: string;
        clientSecret?: string;
      };

      if (!sdkConfig.publishableKey) {
        throw new Error("Stripe publishable key not provided.");
      }

      if (!stripeInstance || stripePublishableKey !== sdkConfig.publishableKey) {
        if (!window.Stripe) {
          throw new Error("Stripe.js not loaded.");
        }
        stripeInstance = window.Stripe(sdkConfig.publishableKey);
        stripePublishableKey = sdkConfig.publishableKey;
      }

      const clientSecret = session.clientSecret || sdkConfig.clientSecret;
      if (!clientSecret) {
        throw new Error("Stripe client secret not provided.");
      }

      container.replaceChildren();
      const wrapper = document.createElement("div");
      wrapper.className = "stripe-payment-wrapper";

      const mountTarget = document.createElement("div");
      mountTarget.id = "stripe-payment-element";
      mountTarget.className = "";

      const errorsEl = document.createElement("div");
      errorsEl.id = "stripe-payment-errors";
      errorsEl.className = "checkout-error hidden";
      errorsEl.setAttribute("role", "alert");

      wrapper.appendChild(mountTarget);
      wrapper.appendChild(errorsEl);
      container.appendChild(wrapper);

      const elements = stripeInstance.elements({
        clientSecret,
        appearance: {
          theme: "stripe",
          // Floating labels match the checkout's own contact / address fields.
          labels: "floating",
          variables: getStripeThemeVariables(),
        },
      });

      elementsInstance = elements;

      await waitForMountableElement(mountTarget, signal, 5000);

      const paymentElementOptions = buildPaymentElementOptions();
      let lastError: unknown = null;
      for (let attempt = 0; attempt < 2; attempt++) {
        const element = elements.create("payment", paymentElementOptions);
        paymentElement = element;
        const readyPromise = waitForPaymentElementReady(element, signal, 6000);
        element.mount(mountTarget);
        try {
          await readyPromise;
          lastError = null;
          break;
        } catch (mountErr) {
          if (signal.aborted) {
            throw mountErr; // teardown() has destroyed this element, and paymentElement may be the next one
          }
          lastError = mountErr;
          destroyElement(element);
          paymentElement = null;
          await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
          await waitForMountableElement(mountTarget, signal, 2000);
        }
      }

      if (lastError) {
        throw lastError;
      }

      paymentElement?.on("change", (event) => {
        const errObj = event.error as { message?: string } | undefined;
        setErrorText(errObj?.message ?? "");
      });
    } catch (error) {
      if (signal.aborted) {
        return; // The container belongs to the next form
      }
      const message = error instanceof Error ? error.message : "Failed to initialize Stripe.";
      renderAdapterError(container, message);
      throw error;
    }
  },

  async refreshSession(): Promise<void> {
    // The server changed the PaymentIntent (e.g. setup_future_usage for "save payment method"). The Payment
    // Element re-reads it in place, so the card the shopper has typed stays where it is.
    if (!elementsInstance?.fetchUpdates) {
      throw new Error("Stripe Elements cannot refresh this payment session.");
    }
    const { error } = await elementsInstance.fetchUpdates();
    if (error) {
      throw new Error(error.message || "Stripe could not refresh the payment session.");
    }
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    const isSetup = isSetupIntentSession(currentSession);
    if (
      !stripeInstance ||
      !elementsInstance ||
      (isSetup ? !stripeInstance.confirmSetup : !stripeInstance.confirmPayment)
    ) {
      const msg = "Stripe not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setErrorText("");
    try {
      const tokenizeBillingDetails = buildBillingDetails({});
      const tokenizeConfirmParams: Record<string, unknown> = { return_url: buildReturnUrl("", {}) };
      if (tokenizeBillingDetails) {
        tokenizeConfirmParams.payment_method_data = { billing_details: tokenizeBillingDetails };
      }
      if (isSetup && stripeInstance.confirmSetup) {
        const { error, setupIntent } = await stripeInstance.confirmSetup({
          elements: elementsInstance,
          confirmParams: tokenizeConfirmParams,
          redirect: "if_required",
        });
        if (error) {
          const recoveredSetup = error.setup_intent;
          if (recoveredSetup?.id && isConfirmedStripePaymentIntentStatus(recoveredSetup.status)) {
            return {
              success: true,
              nonce: recoveredSetup.id,
              paymentIntentId: recoveredSetup.id,
              status: recoveredSetup.status,
            };
          }
          const msg = error.message || "Payment setup validation failed.";
          setErrorText(msg);
          return { success: false, error: msg, errorMessage: msg, errorCode: error.code };
        }
        if (setupIntent) {
          return {
            success: true,
            nonce: setupIntent.id,
            paymentIntentId: setupIntent.id,
            status: setupIntent.status,
          };
        }
        return { success: false, error: "Unexpected setup state.", errorMessage: "Unexpected setup state." };
      }
      const { error, paymentIntent } = await stripeInstance.confirmPayment!({
        elements: elementsInstance,
        confirmParams: tokenizeConfirmParams,
        redirect: "if_required",
      });
      if (error) {
        const recoveredIntent = error.payment_intent;
        if (recoveredIntent?.id && isConfirmedStripePaymentIntentStatus(recoveredIntent.status)) {
          return {
            success: true,
            nonce: recoveredIntent.id,
            paymentIntentId: recoveredIntent.id,
            status: recoveredIntent.status,
          };
        }
        const msg = error.message || "Payment validation failed.";
        setErrorText(msg);
        return { success: false, error: msg, errorMessage: msg, errorCode: error.code };
      }
      if (paymentIntent) {
        return {
          success: true,
          nonce: paymentIntent.id,
          paymentIntentId: paymentIntent.id,
          status: paymentIntent.status,
        };
      }
      return { success: false, error: "Unexpected payment state.", errorMessage: "Unexpected payment state." };
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Payment validation failed.";
      setErrorText(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  async submit(invoiceId: string, options: PaymentSubmitOptions = {}): Promise<ProcessPaymentResultDto> {
    const isSetup = isSetupIntentSession(currentSession);
    if (
      !stripeInstance ||
      !elementsInstance ||
      (isSetup ? !stripeInstance.confirmSetup : !stripeInstance.confirmPayment)
    ) {
      const msg = "Stripe not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setErrorText("");

    try {
      const billingDetails = buildBillingDetails(options);
      const confirmParams: Record<string, unknown> = {
        return_url: buildReturnUrl(invoiceId, options),
      };
      if (billingDetails) {
        confirmParams.payment_method_data = { billing_details: billingDetails };
      }

      let resolvedPaymentIntent: StripePaymentIntentLike | undefined;
      if (isSetup && stripeInstance.confirmSetup) {
        const { error, setupIntent } = await stripeInstance.confirmSetup({
          elements: elementsInstance,
          confirmParams,
          redirect: "if_required",
        });
        resolvedPaymentIntent = setupIntent;
        if (error) {
          const recoveredSetup = error.setup_intent;
          if (recoveredSetup?.id && isConfirmedStripePaymentIntentStatus(recoveredSetup.status)) {
            resolvedPaymentIntent = recoveredSetup;
          } else {
            const msg = error.message || "Payment method verification failed.";
            setErrorText(msg);
            return { success: false, error: msg, errorMessage: msg };
          }
        }
      } else {
        const { error, paymentIntent } = await stripeInstance.confirmPayment!({
          elements: elementsInstance,
          confirmParams,
          redirect: "if_required",
        });

        resolvedPaymentIntent = paymentIntent;
        if (error) {
          const recoveredIntent = error.payment_intent;
          if (recoveredIntent?.id && isConfirmedStripePaymentIntentStatus(recoveredIntent.status)) {
            resolvedPaymentIntent = recoveredIntent;
          } else {
            const msg = error.message || "Card payment failed.";
            setErrorText(msg);
            return { success: false, error: msg, errorMessage: msg };
          }
        }
      }

      if (resolvedPaymentIntent) {
        const providerAlias = currentSession?.providerAlias || "stripe";
        const isConfirmedIntent = isConfirmedStripePaymentIntentStatus(resolvedPaymentIntent.status);
        const vault = getVaultSettings();
        const consentCtx = getCustomerContext();

        let response: Response;
        try {
          response = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              invoiceId,
              providerAlias,
              methodAlias: currentSession?.methodAlias || "cards-elements",
              paymentMethodToken: resolvedPaymentIntent.id,
              transactionId: resolvedPaymentIntent.id,
              idempotencyKey: options.idempotencyKey,
              savePaymentMethod: options.savePaymentMethod ?? vault.savePaymentMethod,
              setAsDefaultMethod: options.setAsDefaultMethod ?? vault.setAsDefaultMethod,
              acceptedTerms: options.acceptedTerms ?? consentCtx?.acceptedTerms,
              acceptedRecurringBilling: options.acceptedRecurringBilling ?? consentCtx?.acceptedRecurringBilling,
            }),
          });
        } catch (fetchError) {
          if (isConfirmedIntent) {
            return buildStripePendingReturnResult(invoiceId, providerAlias);
          }
          const msg = fetchError instanceof Error ? fetchError.message : "Payment failed. Please try again.";
          setErrorText(msg);
          return { success: false, error: msg, errorMessage: msg };
        }

        const parsed = await parseJsonResponse<ProcessPaymentResultDto>(
          response,
          `Payment confirmation failed (${response.status}).`,
        );

        if (!parsed.ok || !parsed.data) {
          const isTransientOrServerError =
            parsed.status >= 500 || parsed.status === 408 || parsed.status === 429 || !parsed.data;
          if (
            resolvedPaymentIntent.status === "processing" ||
            (isConfirmedIntent && isTransientOrServerError)
          ) {
            return buildStripePendingReturnResult(invoiceId, providerAlias);
          }
          const msg = parsed.errorMessage || "Payment confirmation failed.";
          setErrorText(msg);
          return { success: false, error: msg, errorMessage: msg };
        }

        const result = parsed.data;
        if (!result.success && resolvedPaymentIntent.status === "processing") {
          return buildStripePendingReturnResult(invoiceId, providerAlias);
        }
        return result;
      }

      const unexpected = "Unexpected payment state.";
      return { success: false, error: unexpected, errorMessage: unexpected };
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Payment failed. Please try again.";
      setErrorText(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  teardown(): void {
    rendering?.abort();
    rendering = null;
    if (paymentElement) {
      destroyElement(paymentElement);
      paymentElement = null;
    }
    elementsInstance = null;
    hidesBillingAddressFields = false;
    currentSession = null;
    currentContainer = null;
  },
};

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloPaymentAdapters["stripe:cards-elements"] = stripePaymentAdapter;
window.MerchelloPaymentAdapters["stripe:cards"] = stripePaymentAdapter;
window.MerchelloPaymentAdapters["stripe"] = window.MerchelloPaymentAdapters["stripe"] || stripePaymentAdapter;

export default stripePaymentAdapter;
