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
  getVaultSettings,
  isConfirmedStripePaymentIntentStatus,
  parseJsonResponse,
  renderAdapterError,
  resolveAdapterCheckoutPath,
} from "./_shared.js";

let stripeInstance: StripeSdkClient | null = null;
let stripePublishableKey: string | null = null;
let elementsInstance: StripeSdkElements | null = null;
let cardNumberElement: StripeSdkElement | null = null;
let cardExpiryElement: StripeSdkElement | null = null;
let cardCvcElement: StripeSdkElement | null = null;
let currentSession: PaymentSessionResultDto | null = null;
let currentContainer: HTMLElement | null = null;

const ELEMENT_STYLE = {
  base: {
    fontSize: "16px",
    fontFamily: "system-ui, -apple-system, sans-serif",
    color: "#1f2937",
    lineHeight: "44px",
    "::placeholder": { color: "#9ca3af" },
  },
  invalid: { color: "#dc2626" },
  complete: { color: "#059669" },
};

function setError(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#stripe-errors");
  if (el) {
    el.textContent = message;
  }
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

function isSetupIntentSession(session: PaymentSessionResultDto | null): boolean {
  const sdkConfig = (session?.sdkConfiguration ?? {}) as { isSetupIntent?: boolean; clientSecret?: string };
  if (sdkConfig.isSetupIntent === true) {
    return true;
  }
  const secret = session?.clientSecret || sdkConfig.clientSecret || "";
  return secret.startsWith("seti_");
}

const stripeCardElementsAdapter: IMerchelloPaymentAdapter = {
  async render(container: HTMLElement, session: PaymentSessionResultDto): Promise<void> {
    this.teardown?.();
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
      wrapper.className = "space-y-3";

      const numberField = document.createElement("div");
      const numberLabel = document.createElement("label");
      numberLabel.htmlFor = "stripe-card-number";
      numberLabel.className = "checkout-label-compact";
      numberLabel.textContent = "Card number";
      const numberBox = document.createElement("div");
      numberBox.id = "stripe-card-number";
      numberBox.className = "checkout-hosted-field";
      const numberMount = document.createElement("div");
      numberMount.className = "w-full";
      numberBox.appendChild(numberMount);
      numberField.append(numberLabel, numberBox);

      const row = document.createElement("div");
      row.className = "grid grid-cols-2 gap-3";

      const expField = document.createElement("div");
      const expLabel = document.createElement("label");
      expLabel.htmlFor = "stripe-card-expiry";
      expLabel.className = "checkout-label-compact";
      expLabel.textContent = "Expiry date";
      const expBox = document.createElement("div");
      expBox.id = "stripe-card-expiry";
      expBox.className = "checkout-hosted-field";
      const expMount = document.createElement("div");
      expMount.className = "w-full";
      expBox.appendChild(expMount);
      expField.append(expLabel, expBox);

      const cvcField = document.createElement("div");
      const cvcLabel = document.createElement("label");
      cvcLabel.htmlFor = "stripe-card-cvc";
      cvcLabel.className = "checkout-label-compact";
      cvcLabel.textContent = "Security code";
      const cvcBox = document.createElement("div");
      cvcBox.id = "stripe-card-cvc";
      cvcBox.className = "checkout-hosted-field";
      const cvcMount = document.createElement("div");
      cvcMount.className = "w-full";
      cvcBox.appendChild(cvcMount);
      cvcField.append(cvcLabel, cvcBox);

      row.append(expField, cvcField);

      const nameField = document.createElement("div");
      const nameLabel = document.createElement("label");
      nameLabel.htmlFor = "stripe-cardholder-name";
      nameLabel.className = "checkout-label-compact";
      nameLabel.textContent = "Name on card";
      const nameInput = document.createElement("input");
      nameInput.type = "text";
      nameInput.id = "stripe-cardholder-name";
      nameInput.placeholder = "Name on card";
      nameInput.autocomplete = "cc-name";
      nameInput.className = "checkout-input-compact";
      const ctx = getCustomerContext();
      if (ctx?.billingAddress?.name) {
        nameInput.value = ctx.billingAddress.name;
      }
      nameInput.addEventListener("focus", () => setError(""));
      nameField.append(nameLabel, nameInput);

      const errorsEl = document.createElement("div");
      errorsEl.id = "stripe-errors";
      errorsEl.className = "checkout-error";
      errorsEl.setAttribute("role", "alert");

      wrapper.append(numberField, row, nameField, errorsEl);
      container.appendChild(wrapper);

      elementsInstance = stripeInstance.elements({
        clientSecret,
        appearance: { theme: "stripe" },
      });

      cardNumberElement = elementsInstance.create("cardNumber", {
        style: ELEMENT_STYLE,
        showIcon: true,
      });
      cardExpiryElement = elementsInstance.create("cardExpiry", {
        style: ELEMENT_STYLE,
        placeholder: "MM / YY",
      });
      cardCvcElement = elementsInstance.create("cardCvc", {
        style: ELEMENT_STYLE,
        placeholder: "CVC",
      });

      cardNumberElement.mount(numberMount);
      cardExpiryElement.mount(expMount);
      cardCvcElement.mount(cvcMount);

      const onChange = (event: Record<string, unknown>): void => {
        const errObj = event.error as { message?: string } | undefined;
        if (errObj?.message) {
          setError(errObj.message);
        } else if (event.complete === true) {
          setError("");
        }
      };
      cardNumberElement.on("change", onChange);
      cardExpiryElement.on("change", onChange);
      cardCvcElement.on("change", onChange);
      cardNumberElement.on("focus", () => setError(""));
      cardExpiryElement.on("focus", () => setError(""));
      cardCvcElement.on("focus", () => setError(""));
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Failed to initialize Stripe Card Elements.";
      renderAdapterError(container, msg);
      throw error;
    }
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    const isSetup = isSetupIntentSession(currentSession);
    if (
      !stripeInstance ||
      !elementsInstance ||
      !cardNumberElement ||
      (isSetup ? !stripeInstance.confirmCardSetup : !stripeInstance.confirmCardPayment)
    ) {
      const msg = "Stripe not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setError("");

    const cardholderInput = currentContainer?.querySelector<HTMLInputElement>("#stripe-cardholder-name");
    const cardholderName = cardholderInput?.value.trim() || "";
    if (!cardholderName) {
      const msg = "Please enter the name on your card.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }

    const sdkConfig = (currentSession?.sdkConfiguration ?? {}) as { clientSecret?: string };
    const clientSecret = currentSession?.clientSecret || sdkConfig.clientSecret || "";

    try {
      if (isSetup && stripeInstance.confirmCardSetup) {
        const { error, setupIntent } = await stripeInstance.confirmCardSetup(clientSecret, {
          payment_method: {
            card: cardNumberElement,
            billing_details: { name: cardholderName },
          },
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
          const msg = error.message || "Card verification failed.";
          setError(msg);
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

      if (!stripeInstance.confirmCardPayment) {
        const msg = "Stripe card payment confirmation is unavailable.";
        setError(msg);
        return { success: false, error: msg, errorMessage: msg };
      }

      const { error, paymentIntent } = await stripeInstance.confirmCardPayment(
        clientSecret,
        {
          payment_method: {
            card: cardNumberElement,
            billing_details: { name: cardholderName },
          },
        },
        { handleActions: false },
      );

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
        const msg = error.message || "Card validation failed.";
        setError(msg);
        return { success: false, error: msg, errorMessage: msg, errorCode: error.code };
      }

      if (paymentIntent?.status === "requires_action") {
        const actionResult = await stripeInstance.confirmCardPayment(clientSecret);
        if (actionResult.error) {
          const recoveredActionIntent = actionResult.error.payment_intent;
          if (recoveredActionIntent?.id && isConfirmedStripePaymentIntentStatus(recoveredActionIntent.status)) {
            return {
              success: true,
              nonce: recoveredActionIntent.id,
              paymentIntentId: recoveredActionIntent.id,
              status: recoveredActionIntent.status,
            };
          }
          const msg = actionResult.error.message || "3D Secure authentication failed.";
          setError(msg);
          return { success: false, error: msg, errorMessage: msg, errorCode: actionResult.error.code };
        }
        return {
          success: true,
          nonce: actionResult.paymentIntent?.id,
          paymentIntentId: actionResult.paymentIntent?.id,
          status: actionResult.paymentIntent?.status,
        };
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
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  async submit(invoiceId: string, options: PaymentSubmitOptions = {}): Promise<ProcessPaymentResultDto> {
    const isSetup = isSetupIntentSession(currentSession);
    if (
      !stripeInstance ||
      !elementsInstance ||
      !cardNumberElement ||
      (isSetup ? !stripeInstance.confirmCardSetup : !stripeInstance.confirmCardPayment)
    ) {
      const msg = "Stripe not initialized.";
      return { success: false, error: msg, errorMessage: msg };
    }
    setError("");

    const cardholderInput = currentContainer?.querySelector<HTMLInputElement>("#stripe-cardholder-name");
    const cardholderName = cardholderInput?.value.trim() || "";
    if (!cardholderName) {
      const msg = "Please enter the name on your card.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }

    const sdkConfig = (currentSession?.sdkConfiguration ?? {}) as { clientSecret?: string };
    const clientSecret = currentSession?.clientSecret || sdkConfig.clientSecret || "";
    const ctx = getCustomerContext();
    const billing = options.billingAddress ?? ctx?.billingAddress;
    const email = options.email ?? ctx?.email;

    const billingDetails: Record<string, unknown> = { name: cardholderName };
    if (email) billingDetails.email = email;
    if (billing?.phone) billingDetails.phone = billing.phone;
    if (billing) {
      const address: Record<string, string> = {};
      if (billing.line1) address.line1 = billing.line1;
      if (billing.line2) address.line2 = billing.line2;
      if (billing.city) address.city = billing.city;
      if (billing.region) address.state = billing.region;
      if (billing.postalCode) address.postal_code = billing.postalCode;
      if (billing.countryCode) address.country = billing.countryCode;
      if (Object.keys(address).length > 0) {
        billingDetails.address = address;
      }
    }

    try {
      let resolvedPaymentIntent: StripePaymentIntentLike | undefined;
      if (isSetup && stripeInstance.confirmCardSetup) {
        const { error, setupIntent } = await stripeInstance.confirmCardSetup(clientSecret, {
          payment_method: {
            card: cardNumberElement,
            billing_details: billingDetails,
          },
          return_url: buildReturnUrl(invoiceId, options),
        });
        resolvedPaymentIntent = setupIntent;
        if (error) {
          const recoveredSetup = error.setup_intent;
          if (recoveredSetup?.id && isConfirmedStripePaymentIntentStatus(recoveredSetup.status)) {
            resolvedPaymentIntent = recoveredSetup;
          } else {
            const msg = error.message || "Payment method verification failed.";
            setError(msg);
            return { success: false, error: msg, errorMessage: msg };
          }
        }
      } else {
        const { error, paymentIntent } = await stripeInstance.confirmCardPayment!(clientSecret, {
          payment_method: {
            card: cardNumberElement,
            billing_details: billingDetails,
          },
          return_url: buildReturnUrl(invoiceId, options),
        });

        resolvedPaymentIntent = paymentIntent;
        if (error) {
          const recoveredIntent = error.payment_intent;
          if (recoveredIntent?.id && isConfirmedStripePaymentIntentStatus(recoveredIntent.status)) {
            resolvedPaymentIntent = recoveredIntent;
          } else {
            const msg = error.message || "Payment failed.";
            setError(msg);
            return { success: false, error: msg, errorMessage: msg };
          }
        }
      }

      if (resolvedPaymentIntent) {
        const providerAlias = currentSession?.providerAlias || "stripe";
        const isConfirmedIntent = isConfirmedStripePaymentIntentStatus(resolvedPaymentIntent.status);
        const vault = getVaultSettings();

        let response: Response;
        try {
          response = await fetchWithTimeout("/api/merchello/checkout/process-payment", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              invoiceId,
              providerAlias,
              methodAlias: currentSession?.methodAlias || "cards-hosted",
              paymentMethodToken: resolvedPaymentIntent.id,
              transactionId: resolvedPaymentIntent.id,
              idempotencyKey: options.idempotencyKey,
              savePaymentMethod: options.savePaymentMethod ?? vault.savePaymentMethod,
              setAsDefaultMethod: options.setAsDefaultMethod ?? vault.setAsDefaultMethod,
              acceptedTerms: options.acceptedTerms ?? ctx?.acceptedTerms,
              acceptedRecurringBilling: options.acceptedRecurringBilling ?? ctx?.acceptedRecurringBilling,
            }),
          });
        } catch (fetchError) {
          if (isConfirmedIntent) {
            return buildStripePendingReturnResult(invoiceId, providerAlias);
          }
          const msg = fetchError instanceof Error ? fetchError.message : "Payment failed. Please try again.";
          setError(msg);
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
          setError(msg);
          return { success: false, error: msg, errorMessage: msg };
        }

        const result = parsed.data;
        if (!result.success && resolvedPaymentIntent.status === "processing") {
          return buildStripePendingReturnResult(invoiceId, providerAlias);
        }
        return result;
      }

      return { success: false, error: "Unexpected payment state.", errorMessage: "Unexpected payment state." };
    } catch (error) {
      const msg = error instanceof Error ? error.message : "Payment failed. Please try again.";
      setError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }
  },

  teardown(): void {
    for (const element of [cardNumberElement, cardExpiryElement, cardCvcElement]) {
      if (!element) {
        continue;
      }
      try {
        element.destroy();
      } catch {
        // Ignore cleanup errors
      }
    }
    cardNumberElement = null;
    cardExpiryElement = null;
    cardCvcElement = null;
    elementsInstance = null;
    currentSession = null;
    currentContainer = null;
  },
};

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloPaymentAdapters["stripe:cards-hosted"] = stripeCardElementsAdapter;
window.MerchelloPaymentAdapters["stripe-card-elements"] = stripeCardElementsAdapter;
window.MerchelloPaymentAdapters["stripe"] = window.MerchelloPaymentAdapters["stripe"] || stripeCardElementsAdapter;

export default stripeCardElementsAdapter;
