import type {
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
  ExpressQuoteShippingOptionDto,
} from "../types/checkout.types.js";
import type {
  ExpressCustomerData,
  ExpressHostApi,
  IMerchelloExpressAdapter,
} from "../types/payment-adapter.types.js";
import {
  type StripeSdkClient,
  type StripeSdkElement,
  type StripeSdkElements,
  fetchWithTimeout,
  getCurrencyDecimalPlaces,
  getCustomerContext,
  getStripeThemeVariables,
  isConfirmedStripePaymentIntentStatus,
  parseJsonResponse,
  requestExpressQuote,
  toStripeMinorUnits,
} from "./_shared.js";

// Only enable non-redirect wallets inside Stripe Express Checkout Element because no invoice exists
// until /api/merchello/checkout/express executes after wallet confirmation (redirect wallets like
// PayPal/Klarna/Amazon Pay would navigate away to /checkout/return without an invoiceId).
const ALIAS_TO_PM_KEY: Record<string, string> = {
  applepay: "applePay",
  googlepay: "googlePay",
  link: "link",
};

const EXPRESS_TYPE_TO_ALIAS: Record<string, string> = {
  apple_pay: "applepay",
  google_pay: "googlepay",
  link: "link",
  amazon_pay: "amazonpay",
  paypal: "paypal",
  klarna: "klarna",
};

let stripeInstance: StripeSdkClient | null = null;
let stripePublishableKey: string | null = null;
let elementsInstance: StripeSdkElements | null = null;
let expressCheckoutElement: StripeSdkElement | null = null;

function buildPaymentMethodsConfig(methods: ExpressCheckoutMethodDto[]): Record<string, "auto" | "never"> {
  const pmConfig: Record<string, "auto" | "never"> = {
    applePay: "never",
    googlePay: "never",
    link: "never",
    amazonPay: "never",
    paypal: "never",
    klarna: "never",
  };

  for (const method of methods) {
    if (method.providerAlias === "stripe") {
      const key = ALIAS_TO_PM_KEY[method.methodAlias.toLowerCase()];
      if (key && key in pmConfig) {
        pmConfig[key] = "auto";
      }
    }
  }
  return pmConfig;
}

function mapQuoteShippingRates(options: ExpressQuoteShippingOptionDto[]): Record<string, unknown>[] {
  return options.map((opt) => ({
    id: opt.selectionKey,
    displayName: opt.name,
    amount: opt.amountMinorUnits,
    deliveryEstimate: opt.description || undefined,
  }));
}

function extractCustomerData(event: Record<string, unknown>): ExpressCustomerData {
  const billing = (event.billingDetails ?? {}) as {
    email?: string;
    phone?: string;
    name?: string;
    address?: {
      line1?: string;
      line2?: string;
      city?: string;
      state?: string;
      postal_code?: string;
      country?: string;
    };
  };
  const shipping = (event.shippingAddress ?? {}) as {
    name?: string;
    address?: {
      line1?: string;
      line2?: string;
      city?: string;
      state?: string;
      postal_code?: string;
      country?: string;
    };
  };

  const shipAddr = shipping.address ?? billing.address;
  return {
    email: billing.email ?? "",
    phone: billing.phone ?? "",
    fullName: shipping.name ?? billing.name ?? "",
    shippingAddress: shipAddr
      ? {
          line1: shipAddr.line1 ?? "",
          line2: shipAddr.line2 ?? "",
          city: shipAddr.city ?? "",
          region: shipAddr.state ?? "",
          postalCode: shipAddr.postal_code ?? "",
          countryCode: (shipAddr.country ?? "").toUpperCase(),
        }
      : null,
    billingAddress: billing.address
      ? {
          line1: billing.address.line1 ?? "",
          line2: billing.address.line2 ?? "",
          city: billing.address.city ?? "",
          region: billing.address.state ?? "",
          postalCode: billing.address.postal_code ?? "",
          countryCode: (billing.address.country ?? "").toUpperCase(),
        }
      : null,
  };
}

const stripeExpressAdapter: IMerchelloExpressAdapter = {
  async render(
    container: HTMLElement,
    methodOrConfig: ExpressCheckoutMethodDto | ExpressCheckoutConfigDto,
    configOrContext: ExpressCheckoutConfigDto | Record<string, unknown>,
    checkout?: ExpressHostApi,
  ): Promise<void> {
    const method = methodOrConfig as ExpressCheckoutMethodDto;
    const config = configOrContext as ExpressCheckoutConfigDto;
    try {
      const sdkConfig = (method.sdkConfig ?? {}) as {
        publishableKey?: string;
        amount?: number;
        currency?: string;
        buttonHeight?: number;
      };

      if (!window.Stripe || !sdkConfig.publishableKey) {
        container.style.display = "none";
        return;
      }

      if (!stripeInstance || stripePublishableKey !== sdkConfig.publishableKey) {
        stripeInstance = window.Stripe(sdkConfig.publishableKey);
        stripePublishableKey = sdkConfig.publishableKey;
      }

      if (expressCheckoutElement) {
        container.style.display = "none";
        return;
      }

      const effectiveCurrency = (config.currency || sdkConfig.currency || "").trim().toUpperCase();
      if (!effectiveCurrency) {
        container.style.display = "none";
        return;
      }

      const decimals = getCurrencyDecimalPlaces(
        effectiveCurrency,
        Number.isFinite(config.decimalPlaces) ? Math.max(0, config.decimalPlaces) : 2,
      );
      const minorAmount =
        typeof config.amount === "number" && Number.isFinite(config.amount)
          ? toStripeMinorUnits(config.amount, effectiveCurrency, decimals)
          : sdkConfig.amount ?? 0;

      if (!minorAmount || minorAmount <= 0) {
        container.style.display = "none";
        return;
      }

      elementsInstance = stripeInstance.elements({
        mode: "payment",
        amount: minorAmount,
        currency: effectiveCurrency.toLowerCase(),
        appearance: {
          theme: "stripe",
          variables: getStripeThemeVariables(),
        },
      });

      const paymentMethodsConfig = buildPaymentMethodsConfig(config.methods ?? []);
      const enabledCount = Object.values(paymentMethodsConfig).filter((v) => v !== "never").length;
      if (enabledCount === 0) {
        container.style.display = "none";
        return;
      }
      const globalStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };

      const elementContainer = document.createElement("div");
      elementContainer.id = "stripe-express-element";
      container.style.minHeight = `${Math.max(1, enabledCount) * (globalStyle.buttonHeight + 8)}px`;
      container.appendChild(elementContainer);

      const element = elementsInstance.create("expressCheckout", {
        buttonHeight: sdkConfig.buttonHeight || globalStyle.buttonHeight,
        buttonTheme: {
          applePay: "black",
          googlePay: "black",
          paypal: "gold",
        },
        paymentMethods: paymentMethodsConfig,
        layout: {
          maxColumns: 1,
          maxRows: 6,
          overflow: "auto",
        },
      });

      let latestSelectedShippingKey: string | undefined;
      let latestQuotedTotal = typeof config.amount === "number" && Number.isFinite(config.amount) ? config.amount : 0;
      let latestQuotedCurrency = effectiveCurrency;
      let lastShippingAddress: {
        country?: string;
        state?: string;
        postal_code?: string;
        city?: string;
      } | null = null;

      element.on("ready", (event) => {
        container.style.minHeight = "";
        const available = event.availablePaymentMethods as Record<string, boolean> | undefined;
        const hasAvailable = Boolean(available && Object.values(available).some(Boolean));
        container.style.display = hasAvailable ? "" : "none";
      });

      element.on("click", (event) => {
        const resolve = event.resolve as ((details?: Record<string, unknown>) => void) | undefined;
        if (!resolve) return;
        const requiresShipping = config.isDigitalOnly !== true;
        resolve({
          emailRequired: true,
          phoneNumberRequired: false,
          shippingAddressRequired: requiresShipping,
        });
      });

      element.on("shippingaddresschange", async (event) => {
        const resolve = event.resolve as ((details?: Record<string, unknown>) => void) | undefined;
        const reject = event.reject as (() => void) | undefined;
        const address = (event.address ?? {}) as {
          country?: string;
          state?: string;
          postal_code?: string;
          city?: string;
        };
        lastShippingAddress = address;

        const quote = await requestExpressQuote(
          {
            countryCode: address.country ?? config.country ?? "US",
            regionCode: address.state ?? null,
            postalCode: address.postal_code ?? null,
            townCity: address.city ?? null,
            providerAlias: "stripe",
          },
          checkout,
        );

        if (!quote.success || !quote.isShippable) {
          reject?.();
          return;
        }

        latestSelectedShippingKey = quote.selectedSelectionKey ?? undefined;
        latestQuotedTotal = quote.total;
        latestQuotedCurrency = (quote.currencyCode || effectiveCurrency).toUpperCase();
        const quotedMinor = toStripeMinorUnits(quote.total, latestQuotedCurrency, quote.decimalPlaces);
        elementsInstance?.update?.({ amount: quotedMinor });

        const shippingRates = mapQuoteShippingRates(quote.shippingOptions);
        resolve?.({
          shippingRates: shippingRates.length > 0 ? shippingRates : undefined,
        });
      });

      element.on("shippingratechange", async (event) => {
        const resolve = event.resolve as ((details?: Record<string, unknown>) => void) | undefined;
        const reject = event.reject as (() => void) | undefined;
        const rate = (event.shippingRate ?? {}) as { id?: string };

        const quote = await requestExpressQuote(
          {
            countryCode: lastShippingAddress?.country ?? config.country ?? "US",
            regionCode: lastShippingAddress?.state ?? null,
            postalCode: lastShippingAddress?.postal_code ?? null,
            townCity: lastShippingAddress?.city ?? null,
            selectedSelectionKey: rate.id ?? null,
            providerAlias: "stripe",
          },
          checkout,
        );

        if (!quote.success || !quote.isShippable) {
          reject?.();
          return;
        }

        latestSelectedShippingKey = quote.selectedSelectionKey ?? rate.id;
        latestQuotedTotal = quote.total;
        latestQuotedCurrency = (quote.currencyCode || effectiveCurrency).toUpperCase();
        const quotedMinor = toStripeMinorUnits(quote.total, latestQuotedCurrency, quote.decimalPlaces);
        elementsInstance?.update?.({ amount: quotedMinor });
        resolve?.();
      });

      element.on("confirm", async (event) => {
        if (!checkout || checkout.isProcessing || !stripeInstance || !elementsInstance) {
          return;
        }
        checkout.isProcessing = true;
        checkout.error = null;

        let paymentConfirmed = false;
        let confirmedPaymentIntentId = "";
        try {
          const expressType = String(event.expressPaymentType ?? "");
          const resolvedAlias = EXPRESS_TYPE_TO_ALIAS[expressType] || method.methodAlias;
          const customerData = extractCustomerData(event);

          // Pre-flight address/stock quote BEFORE charging card
          if (config.isDigitalOnly !== true && customerData.shippingAddress?.countryCode) {
            const quote = await requestExpressQuote(
              {
                countryCode: customerData.shippingAddress.countryCode,
                regionCode: customerData.shippingAddress.region || null,
                postalCode: customerData.shippingAddress.postalCode || null,
                townCity: customerData.shippingAddress.city || null,
                selectedSelectionKey: latestSelectedShippingKey ?? null,
                providerAlias: "stripe",
              },
              checkout,
            );
            if (!quote.success || !quote.isShippable) {
              checkout.error = quote.errorMessage || "Items cannot be shipped to this address.";
              checkout.isProcessing = false;
              return;
            }
            latestSelectedShippingKey = quote.selectedSelectionKey ?? latestSelectedShippingKey;
            latestQuotedTotal = quote.total;
            latestQuotedCurrency = (quote.currencyCode || effectiveCurrency).toUpperCase();
            const quotedMinor = toStripeMinorUnits(quote.total, latestQuotedCurrency, quote.decimalPlaces);
            elementsInstance.update?.({ amount: quotedMinor });
          }

          const submitResult = elementsInstance.submit ? await elementsInstance.submit() : {};
          if (submitResult.error) {
            checkout.error = submitResult.error.message || "Payment validation failed.";
            checkout.isProcessing = false;
            return;
          }

          const shippingAddr = customerData.shippingAddress;
          const consentCtx = getCustomerContext();
          const intentResponse = await fetchWithTimeout("/api/merchello/checkout/express-payment-intent", {
            method: "POST",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({
              providerAlias: "stripe",
              methodAlias: resolvedAlias,
              amount: latestQuotedTotal,
              currency: latestQuotedCurrency,
              selectedShippingKey: latestSelectedShippingKey ?? null,
              countryCode: shippingAddr?.countryCode || lastShippingAddress?.country || config.country || null,
              regionCode: shippingAddr?.region || lastShippingAddress?.state || null,
              postalCode: shippingAddr?.postalCode || lastShippingAddress?.postal_code || null,
              acceptedTerms: consentCtx?.acceptedTerms,
              acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
            }),
          });

          const parsedIntent = await parseJsonResponse<{
            clientSecret?: string;
            paymentIntentId?: string;
            errorMessage?: string;
          }>(intentResponse, `Failed to create Stripe PaymentIntent (${intentResponse.status}).`);

          const clientSecret = parsedIntent.data?.clientSecret;
          const paymentIntentId = parsedIntent.data?.paymentIntentId;
          if (!parsedIntent.ok || !clientSecret || !paymentIntentId) {
            throw new Error(
              parsedIntent.errorMessage || parsedIntent.data?.errorMessage || "Failed to create Stripe PaymentIntent.",
            );
          }

          if (!stripeInstance.confirmPayment) {
            throw new Error("Stripe.js confirmPayment is unavailable.");
          }
          const confirmResult = await stripeInstance.confirmPayment({
            elements: elementsInstance,
            clientSecret,
            confirmParams: {
              return_url: `${window.location.origin}/checkout/return?provider=stripe`,
            },
            redirect: "never",
          });

          let resolvedIntentId = confirmResult.paymentIntent?.id || paymentIntentId;
          if (confirmResult.error) {
            const recoveredIntent = confirmResult.error.payment_intent;
            if (recoveredIntent?.id && isConfirmedStripePaymentIntentStatus(recoveredIntent.status)) {
              resolvedIntentId = recoveredIntent.id;
            } else {
              checkout.error = confirmResult.error.message || "Payment authorization failed.";
              checkout.isProcessing = false;
              return;
            }
          }

          confirmedPaymentIntentId = resolvedIntentId;
          paymentConfirmed = true;

          const processResult = await checkout.processExpressCheckout(
            "stripe",
            resolvedAlias,
            confirmedPaymentIntentId,
            customerData,
            {
              paymentIntentId: confirmedPaymentIntentId,
              selectedShippingKey: latestSelectedShippingKey ?? "",
            },
          );

          if (!processResult?.success) {
            const detail = processResult?.errorMessage ? `${processResult.errorMessage} ` : "";
            checkout.error = `${detail}Your payment may have been authorized or charged (reference: ${confirmedPaymentIntentId}). Please contact support before trying again.`;
            checkout.isProcessing = false;
          }
        } catch (error) {
          const baseMessage = error instanceof Error ? error.message : "Payment failed. Please try again.";
          checkout.error = paymentConfirmed
            ? `${baseMessage} Your payment may have been authorized or charged (reference: ${confirmedPaymentIntentId}). Please contact support before trying again.`
            : baseMessage;
          checkout.isProcessing = false;
        }
      });

      element.on("cancel", () => {
        if (checkout) checkout.isProcessing = false;
      });

      element.mount(`#${elementContainer.id}`);
      expressCheckoutElement = element;
    } catch {
      container.style.display = "none";
    }
  },

  async teardownAll(): Promise<void> {
    await this.teardown?.();
  },

  async teardown(): Promise<void> {
    if (expressCheckoutElement) {
      try {
        expressCheckoutElement.destroy();
      } catch {
        // Ignore destroy errors
      }
      expressCheckoutElement = null;
    }
    elementsInstance = null;
  },
};

window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};
window.MerchelloExpressAdapters["stripe"] = stripeExpressAdapter;
window.MerchelloExpressAdapters["stripe:applepay"] = stripeExpressAdapter;
window.MerchelloExpressAdapters["stripe:googlepay"] = stripeExpressAdapter;
window.MerchelloExpressAdapters["stripe:link"] = stripeExpressAdapter;
window.MerchelloExpressAdapters["stripe:amazonpay"] = stripeExpressAdapter;
window.MerchelloExpressAdapters["stripe:paypal"] = stripeExpressAdapter;
window.MerchelloExpressAdapters["stripe:klarna"] = stripeExpressAdapter;

export default stripeExpressAdapter;
