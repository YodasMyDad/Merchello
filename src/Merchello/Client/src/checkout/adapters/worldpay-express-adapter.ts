import type {
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
} from "../types/checkout.types.js";
import type {
  ExpressCustomerData,
  ExpressHostApi,
  IMerchelloExpressAdapter,
} from "../types/payment-adapter.types.js";
import {
  type ApplePayContactLike,
  extractApplePayCustomerData,
  fetchWithTimeout,
  formatFixedSdkAmount,
  getCustomerContext,
  getShownTotal,
  loadScript,
  requestExpressQuote,
  resolveAdapterCheckoutPath,
  safeAdapterRedirect,
  waitForGlobal,
} from "./_shared.js";

interface ApplePaySessionVersionedCtor {
  supportsVersion?(version: number): boolean;
}

interface ApplePayErrorCtor {
  new (code: string, contactField?: string, message?: string): unknown;
}

declare global {
  interface Window {
    ApplePayError?: ApplePayErrorCtor;
  }
}

const MAX_APPLE_PAY_VERSION = 14;
const MIN_APPLE_PAY_VERSION = 3;

function detectApplePayVersion(ctor: ApplePaySessionVersionedCtor): number {
  if (typeof ctor.supportsVersion !== "function") {
    return MIN_APPLE_PAY_VERSION;
  }

  for (let version = MAX_APPLE_PAY_VERSION; version >= MIN_APPLE_PAY_VERSION; version -= 1) {
    try {
      if (ctor.supportsVersion(version)) {
        return version;
      }
    } catch {
      // Try lower version
    }
  }

  return MIN_APPLE_PAY_VERSION;
}

function createApplePayShippingError(message: string): unknown[] {
  const ErrorCtor = window.ApplePayError;
  if (typeof ErrorCtor === "function") {
    try {
      return [new ErrorCtor("shippingContactInvalid", "postalAddress", message)];
    } catch {
      // Fallback to empty errors array if browser rejects constructor
    }
  }

  return [];
}

function extractGooglePayCustomerData(paymentData: Record<string, unknown>): ExpressCustomerData {
  const shipping = (paymentData.shippingAddress ?? {}) as Record<string, string>;
  const pmData = (paymentData.paymentMethodData ?? {}) as { info?: { billingAddress?: Record<string, string> } };
  const billing = pmData.info?.billingAddress ?? {};

  return {
    email: String(paymentData.email ?? ""),
    fullName: shipping.name || billing.name || "",
    phone: shipping.phoneNumber || billing.phoneNumber || "",
    shippingAddress: shipping.address1
      ? {
          line1: shipping.address1 ?? "",
          line2: [shipping.address2, shipping.address3].filter(Boolean).join(" "),
          city: shipping.locality ?? "",
          region: shipping.administrativeArea ?? "",
          postalCode: shipping.postalCode ?? "",
          countryCode: (shipping.countryCode ?? "").toUpperCase(),
        }
      : null,
    billingAddress: billing.address1
      ? {
          line1: billing.address1 ?? "",
          line2: [billing.address2, billing.address3].filter(Boolean).join(" "),
          city: billing.locality ?? "",
          region: billing.administrativeArea ?? "",
          postalCode: billing.postalCode ?? "",
          countryCode: (billing.countryCode ?? "").toUpperCase(),
        }
      : null,
  };
}

const worldpayExpressAdapter: IMerchelloExpressAdapter = {
  config: {
    name: "WorldPay Express",
    supportsStandard: false,
    supportsExpress: true,
  },

  async render(
    container: HTMLElement,
    methodOrConfig: ExpressCheckoutMethodDto | ExpressCheckoutConfigDto,
    configOrContext: ExpressCheckoutConfigDto | Record<string, unknown>,
    checkout?: ExpressHostApi,
  ): Promise<void> {
    const method = methodOrConfig as ExpressCheckoutMethodDto;
    const config = configOrContext as ExpressCheckoutConfigDto;
    const sdkConfig = (method.sdkConfig ?? {}) as Record<string, unknown>;
    const alias = method.methodAlias.toLowerCase();

    try {
      if (alias === "applepay" || alias === "worldpay-applepay") {
        await renderApplePay(container, method, config, checkout, sdkConfig);
      } else if (alias === "googlepay" || alias === "worldpay-googlepay") {
        await renderGooglePay(container, method, config, checkout, sdkConfig);
      } else {
        container.style.display = "none";
      }
    } catch (error) {
      console.warn("[Merchello WorldPay Express] Failed to render express checkout button:", error);
      container.style.display = "none";
    }
  },

  teardown(): void {
    // Stateless per button click
  },

  teardownAll(): void {
    // Stateless per button click
  },
};

async function renderApplePay(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout: ExpressHostApi | undefined,
  sdkConfig: Record<string, unknown>,
): Promise<void> {
  const ApplePayCtor = window.ApplePaySession;
  if (!ApplePayCtor || !ApplePayCtor.canMakePayments() || !sdkConfig.appleMerchantId) {
    container.style.display = "none";
    return;
  }

  const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
  container.replaceChildren();
  const button = document.createElement("apple-pay-button");
  button.setAttribute("buttonstyle", "black");
  button.setAttribute("type", "buy");
  button.style.cssText = `--apple-pay-button-width: 100%; --apple-pay-button-height: ${expressStyle.buttonHeight}px; display: block;`;
  container.appendChild(button);

  const storeLabel = String(sdkConfig.storeName || getCustomerContext()?.storeName || sdkConfig.displayName || "Store");
  const decimals = Number.isFinite(config.decimalPlaces) ? config.decimalPlaces : 2;

  const effectiveCurrency = String(config.currency || sdkConfig.currency || "").trim().toUpperCase();
  if (!effectiveCurrency) {
    container.style.display = "none";
    return;
  }

  button.addEventListener("click", () => {
    if (!checkout || checkout.isProcessing) return;

    let selectedShippingKey: string | undefined;
    let lastContact: ApplePayContactLike | undefined;
    let approved = getShownTotal(config);

    const paymentRequest: Record<string, unknown> = {
      countryCode: String(sdkConfig.countryCode || config.countryCode || config.country || "GB"),
      currencyCode: effectiveCurrency,
      merchantCapabilities: ["supports3DS"],
      supportedNetworks: ["visa", "masterCard", "amex", "discover"],
      total: {
        label: storeLabel,
        amount: formatFixedSdkAmount(config.amount, decimals),
        type: "final",
      },
      requiredBillingContactFields: ["postalAddress", "name"],
      requiredShippingContactFields:
        config.isDigitalOnly === true ? ["email", "name"] : ["email", "phone", "postalAddress", "name"],
    };

    const applePayVersion = detectApplePayVersion(ApplePayCtor as ApplePaySessionVersionedCtor);
    const session = new ApplePayCtor(applePayVersion, paymentRequest);

    session.onvalidatemerchant = async (event) => {
      try {
        const res = await fetchWithTimeout("/api/merchello/checkout/worldpay/apple-pay-validate", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            validationURL: event.validationURL,
            merchantId: sdkConfig.appleMerchantId,
          }),
        });
        if (!res.ok) throw new Error("Merchant validation failed.");
        session.completeMerchantValidation(await res.json());
      } catch {
        checkout.error = "Apple Pay merchant validation failed.";
        session.abort();
      }
    };

    session.onshippingcontactselected = async (event) => {
      lastContact = event.shippingContact;
      const quote = await requestExpressQuote(
        {
          countryCode: (event.shippingContact.countryCode ?? config.countryCode ?? config.country ?? "GB").toUpperCase(),
          regionCode: event.shippingContact.administrativeArea ?? null,
          postalCode: event.shippingContact.postalCode ?? null,
          townCity: event.shippingContact.locality ?? null,
          providerAlias: "worldpay",
        },
        checkout,
      );

      if (!quote.success || !quote.isShippable) {
        const unshippableMessage = quote.errorMessage || "Cannot ship to this address.";
        const errors = createApplePayShippingError(unshippableMessage);
        approved = getShownTotal(config);
        session.completeShippingContactSelection({
          status: ApplePayCtor.STATUS_FAILURE,
          ...(errors.length > 0 ? { errors } : {}),
          newTotal: { label: storeLabel, amount: formatFixedSdkAmount(config.amount, decimals) },
        });
        return;
      }

      selectedShippingKey = quote.selectedSelectionKey ?? undefined;
      approved = getShownTotal(config, quote.total);
      const orderedApplePayOptions = [...quote.shippingOptions].sort(
        (a, b) => Number(Boolean(b.isSelected)) - Number(Boolean(a.isSelected)),
      );
      session.completeShippingContactSelection({
        status: ApplePayCtor.STATUS_SUCCESS,
        newShippingMethods: orderedApplePayOptions.map((o) => ({
          label: o.name,
          detail: o.description || "",
          amount: formatFixedSdkAmount(o.amount, quote.decimalPlaces),
          identifier: o.selectionKey,
        })),
        newTotal: { label: storeLabel, amount: formatFixedSdkAmount(quote.total, quote.decimalPlaces) },
      });
    };

    session.onshippingmethodselected = async (event) => {
      selectedShippingKey = event.shippingMethod.identifier;
      const quote = await requestExpressQuote(
        {
          countryCode: (lastContact?.countryCode ?? config.countryCode ?? config.country ?? "GB").toUpperCase(),
          regionCode: lastContact?.administrativeArea ?? null,
          postalCode: lastContact?.postalCode ?? null,
          townCity: lastContact?.locality ?? null,
          selectedSelectionKey: selectedShippingKey,
          providerAlias: "worldpay",
        },
        checkout,
      );

      const isQuoteValid = quote.success && quote.isShippable;
      approved = isQuoteValid ? getShownTotal(config, quote.total) : getShownTotal(config);
      session.completeShippingMethodSelection({
        status: isQuoteValid ? ApplePayCtor.STATUS_SUCCESS : ApplePayCtor.STATUS_FAILURE,
        newTotal: {
          label: storeLabel,
          amount: formatFixedSdkAmount(
            isQuoteValid ? quote.total : config.amount,
            isQuoteValid ? quote.decimalPlaces : decimals,
          ),
        },
      });
    };

    session.onpaymentauthorized = async (event) => {
      checkout.isProcessing = true;
      checkout.error = null;
      try {
        const customerData = extractApplePayCustomerData(event.payment);
        const result = await checkout.processExpressCheckout(
          "worldpay",
          method.methodAlias,
          JSON.stringify(event.payment.token.paymentData),
          customerData,
          { selectedShippingKey: selectedShippingKey ?? "" },
          { deferRedirect: true, ...approved },
        );

        if (result?.success) {
          session.completePayment(ApplePayCtor.STATUS_SUCCESS);
          safeAdapterRedirect(
            result.redirectUrl || resolveAdapterCheckoutPath(`confirmation/${result.invoiceId}`),
          );
        } else {
          session.completePayment(ApplePayCtor.STATUS_FAILURE);
          checkout.error = result?.errorMessage || "Apple Pay failed. Please try again.";
          checkout.isProcessing = false;
        }
      } catch (error) {
        session.completePayment(ApplePayCtor.STATUS_FAILURE);
        checkout.error = error instanceof Error ? error.message : "Apple Pay failed.";
        checkout.isProcessing = false;
      }
    };

    session.oncancel = () => {
      checkout.isProcessing = false;
    };

    session.begin();
  });
}

async function renderGooglePay(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout: ExpressHostApi | undefined,
  sdkConfig: Record<string, unknown>,
): Promise<void> {
  if (method.sdkUrl) {
    await loadScript(method.sdkUrl);
    await waitForGlobal("google.payments.api.PaymentsClient");
  }

  const PaymentsClient = window.google?.payments?.api?.PaymentsClient;
  if (!PaymentsClient || !sdkConfig.googleMerchantId) {
    container.style.display = "none";
    return;
  }

  const isTestMode = sdkConfig.isTestMode !== false;
  const isDigitalOnly = config.isDigitalOnly === true;
  let selectedShippingKey: string | undefined;
  let approved = getShownTotal(config);

  const clientOptions: Record<string, unknown> = {
    environment: isTestMode ? "TEST" : "PRODUCTION",
  };

  if (!isDigitalOnly) {
    clientOptions.paymentDataCallbacks = {
      onPaymentDataChanged: async (intermediate: {
        shippingAddress?: { countryCode?: string; administrativeArea?: string; postalCode?: string; locality?: string };
        shippingOptionData?: { id?: string };
      }) => {
        const addr = intermediate.shippingAddress;
        const optId = intermediate.shippingOptionData?.id;
        const quote = await requestExpressQuote(
          {
            countryCode: (addr?.countryCode ?? config.countryCode ?? config.country ?? "GB").toUpperCase(),
            regionCode: addr?.administrativeArea ?? null,
            postalCode: addr?.postalCode ?? null,
            townCity: addr?.locality ?? null,
            selectedSelectionKey: optId && optId !== "shipping_option_unselected" ? optId : null,
            providerAlias: "worldpay",
          },
          checkout,
        );

        if (!quote.success || !quote.isShippable) {
          return {
            error: {
              reason: "SHIPPING_ADDRESS_UNSERVICEABLE",
              message: quote.errorMessage || "Cannot ship to this address.",
              intent: "SHIPPING_ADDRESS",
            },
          };
        }

        selectedShippingKey = quote.selectedSelectionKey ?? undefined;
        approved = { approvedTotal: quote.total, approvedCurrency: quote.currencyCode };
        return {
          newTransactionInfo: {
            currencyCode: quote.currencyCode,
            totalPriceStatus: "FINAL",
            totalPrice: formatFixedSdkAmount(quote.total, quote.decimalPlaces),
          },
          ...(quote.shippingOptions.length > 0
            ? {
                newShippingOptionParameters: {
                  defaultSelectedOptionId: quote.selectedSelectionKey || quote.shippingOptions[0].selectionKey,
                  shippingOptions: quote.shippingOptions.map((o) => ({
                    id: o.selectionKey,
                    label: `${o.formattedAmount}: ${o.name}`,
                    description: o.description || "",
                  })),
                },
              }
            : {}),
        };
      },
    };
  }

  const client = new PaymentsClient(clientOptions);

  const baseCardMethod = {
    type: "CARD",
    parameters: {
      allowedAuthMethods: ["CRYPTOGRAM_3DS", "PAN_ONLY"],
      allowedCardNetworks: ["AMEX", "DISCOVER", "JCB", "MASTERCARD", "VISA"],
      billingAddressRequired: true,
      billingAddressParameters: { format: "FULL", phoneNumberRequired: true },
    },
  };

  const ready = await client.isReadyToPay({
    apiVersion: 2,
    apiVersionMinor: 0,
    allowedPaymentMethods: [baseCardMethod],
  });
  if (!ready.result) {
    container.style.display = "none";
    return;
  }

  const storeLabel = String(sdkConfig.storeName || getCustomerContext()?.storeName || sdkConfig.displayName || "Store");
  const decimals = Number.isFinite(config.decimalPlaces) ? config.decimalPlaces : 2;
  const effectiveCurrency = String(config.currency || sdkConfig.currency || "").trim().toUpperCase();
  if (!effectiveCurrency) {
    container.style.display = "none";
    return;
  }

  const button = client.createButton({
    onClick: async () => {
      if (!checkout || checkout.isProcessing) return;
      approved = getShownTotal(config);
      try {
        const businessMerchantId =
          typeof sdkConfig.googlePayBusinessMerchantId === "string"
            ? sdkConfig.googlePayBusinessMerchantId.trim()
            : "";
        const merchantInfo: Record<string, string> = {
          merchantName: storeLabel,
        };
        if (!isTestMode && businessMerchantId) {
          merchantInfo.merchantId = businessMerchantId;
        }

        const paymentDataRequest: Record<string, unknown> = {
          apiVersion: 2,
          apiVersionMinor: 0,
          allowedPaymentMethods: [
            {
              ...baseCardMethod,
              tokenizationSpecification: {
                type: "PAYMENT_GATEWAY",
                parameters: {
                  gateway: "worldpay",
                  gatewayMerchantId: String(sdkConfig.googleMerchantId),
                },
              },
            },
          ],
          transactionInfo: {
            totalPriceStatus: "FINAL",
            totalPrice: formatFixedSdkAmount(config.amount, decimals),
            currencyCode: effectiveCurrency,
            countryCode: String(sdkConfig.countryCode || config.countryCode || config.country || "GB"),
          },
          merchantInfo,
          emailRequired: true,
          shippingAddressRequired: !isDigitalOnly,
          shippingOptionRequired: !isDigitalOnly,
        };
        if (!isDigitalOnly) {
          paymentDataRequest.callbackIntents = ["SHIPPING_ADDRESS", "SHIPPING_OPTION"];
          if (Array.isArray(config.allowedShippingCountries) && config.allowedShippingCountries.length > 0) {
            paymentDataRequest.shippingAddressParameters = {
              allowedCountryCodes: config.allowedShippingCountries,
            };
          }
        }

        const paymentData = await client.loadPaymentData(paymentDataRequest);

        checkout.isProcessing = true;
        checkout.error = null;

        const pmData = paymentData.paymentMethodData as { tokenizationData?: { token?: string } };
        const token = pmData?.tokenizationData?.token ?? "";
        const customerData = extractGooglePayCustomerData(paymentData);

        const result = await checkout.processExpressCheckout("worldpay", method.methodAlias, token, customerData, {
          selectedShippingKey: selectedShippingKey ?? "",
        }, approved);
        if (!result?.success) {
          checkout.error = result?.errorMessage || "Google Pay failed. Please try again.";
          checkout.isProcessing = false;
        }
      } catch (error) {
        if ((error as { statusCode?: string })?.statusCode === "CANCELED") {
          checkout.isProcessing = false;
          return;
        }
        checkout.error = error instanceof Error ? error.message : "Google Pay failed.";
        checkout.isProcessing = false;
      }
    },
    buttonType: "buy",
    buttonColor: "black",
    buttonSizeMode: "fill",
  });

  const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
  button.style.width = "100%";
  button.style.minHeight = `${expressStyle.buttonHeight}px`;
  container.replaceChildren(button);
}

window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};
window.MerchelloExpressAdapters["worldpay"] = worldpayExpressAdapter;
window.MerchelloExpressAdapters["worldpay:applepay"] = worldpayExpressAdapter;
window.MerchelloExpressAdapters["worldpay:googlepay"] = worldpayExpressAdapter;

export default worldpayExpressAdapter;
