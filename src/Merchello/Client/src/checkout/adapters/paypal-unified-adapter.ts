import type {
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  ExpressCustomerData,
  ExpressHostApi,
  IMerchelloExpressAdapter,
  IMerchelloPaymentAdapter,
  PaymentHostApi,
  PaymentTokenizeResult,
} from "../types/payment-adapter.types.js";
import {
  fetchWithTimeout,
  formatFixedSdkAmount,
  getPayPalDecimalPlaces,
  getCustomerContext,
  getVaultSettings,
  parseJsonResponse,
  renderAdapterError,
  requestExpressQuote,
  safeAdapterRedirect,
} from "./_shared.js";

interface PayPalButtonsInstance {
  isEligible(): boolean;
  render(target: string | HTMLElement): Promise<void>;
  close?(): Promise<void>;
}

interface PayPalGlobal {
  FUNDING?: {
    PAYPAL?: string;
    PAYLATER?: string;
  };
  Buttons(config: Record<string, unknown>): PayPalButtonsInstance;
}

declare global {
  interface Window {
    paypal?: PayPalGlobal;
  }
}

interface PayPalExpressEntry {
  button: PayPalButtonsInstance;
  containerId: string;
}

const expressRenderedButtons: Record<string, PayPalExpressEntry> = {};
let standardButtonsInstance: PayPalButtonsInstance | null = null;
let currentContainer: HTMLElement | null = null;

function showInlineError(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#paypal-errors");
  if (el) {
    el.textContent = message;
    el.classList.remove("hidden");
  }
}

function extractPayPalCustomerData(
  payer: Record<string, unknown>,
  shipping: Record<string, unknown>,
): ExpressCustomerData {
  const name = (payer.name ?? {}) as { given_name?: string; surname?: string };
  const phoneObj = payer.phone as { phone_number?: { national_number?: string } } | undefined;
  const shippingName = shipping.name as { full_name?: string } | undefined;
  const address = (shipping.address ?? {}) as {
    address_line_1?: string;
    address_line_2?: string;
    admin_area_2?: string;
    admin_area_1?: string;
    postal_code?: string;
    country_code?: string;
  };

  return {
    email: typeof payer.email_address === "string" ? payer.email_address : "",
    fullName: shippingName?.full_name || `${name.given_name ?? ""} ${name.surname ?? ""}`.trim(),
    phone: phoneObj?.phone_number?.national_number ?? "",
    shippingAddress: address.address_line_1
      ? {
          line1: address.address_line_1,
          line2: address.address_line_2 ?? "",
          city: address.admin_area_2 ?? "",
          region: address.admin_area_1 ?? "",
          postalCode: address.postal_code ?? "",
          countryCode: (address.country_code ?? "").toUpperCase(),
        }
      : null,
    billingAddress: null,
  };
}

async function createStandardOrder(session: PaymentSessionResultDto): Promise<string> {
  const config = (session.sdkConfiguration ?? {}) as { orderId?: string };
  if (config.orderId) {
    return config.orderId;
  }

  const providerAlias = session.providerAlias || "paypal";
  const vault = getVaultSettings();

  const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/create-order`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      sessionId: session.sessionId,
      methodAlias: session.methodAlias,
      savePaymentMethod: vault.savePaymentMethod,
    }),
  });

  const parsed = await parseJsonResponse<{
    success?: boolean;
    invoiceId?: string;
    orderId?: string;
    paymentIntentId?: string;
    errorMessage?: string;
  }>(response, `Failed to create PayPal order (${response.status}).`);
  const result = parsed.data;
  const orderId = result?.orderId || result?.paymentIntentId;
  if (!parsed.ok || !result?.success || !orderId) {
    throw new Error(parsed.errorMessage || result?.errorMessage || "Failed to create PayPal order.");
  }
  if (!session.invoiceId && result.invoiceId) {
    session.invoiceId = result.invoiceId;
  }
  return orderId;
}

async function createExpressOrder(
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
): Promise<string> {
  const consentCtx = getCustomerContext();
  const response = await fetchWithTimeout("/api/merchello/checkout/express-payment-intent", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      providerAlias: method.providerAlias || "paypal",
      methodAlias: method.methodAlias,
      amount: config.amount,
      currency: config.currency,
      acceptedTerms: consentCtx?.acceptedTerms,
      acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
    }),
  });

  const parsed = await parseJsonResponse<{
    orderId?: string;
    paymentIntentId?: string;
    errorMessage?: string;
  }>(response, `Failed to create PayPal order (${response.status}).`);
  // Backend returns paymentIntentId (and/or orderId) for PayPal express intents
  const orderId = parsed.data?.orderId || parsed.data?.paymentIntentId;
  if (!parsed.ok || !orderId) {
    throw new Error(parsed.errorMessage || parsed.data?.errorMessage || "Failed to create PayPal order.");
  }
  return orderId;
}

async function handleStandardApproval(
  data: { orderID?: string },
  session: PaymentSessionResultDto,
): Promise<ProcessPaymentResultDto> {
  const providerAlias = session.providerAlias || "paypal";
  const vault = getVaultSettings();

  try {
    const consentCtx = getCustomerContext();
    const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/capture-order`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        orderId: data.orderID,
        sessionId: session.sessionId,
        invoiceId: session.invoiceId,
        savePaymentMethod: vault.savePaymentMethod,
        setAsDefaultMethod: vault.setAsDefaultMethod,
        acceptedTerms: consentCtx?.acceptedTerms,
        acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
      }),
    });

    const parsed = await parseJsonResponse<ProcessPaymentResultDto>(
      response,
      `PayPal payment capture failed (${response.status}).`,
    );

    if (!parsed.ok || !parsed.data) {
      const msg = parsed.errorMessage || "PayPal payment capture failed.";
      showInlineError(msg);
      return { success: false, error: msg, errorMessage: msg };
    }

    const result = parsed.data;
    if (result.success) {
      safeAdapterRedirect(result.redirectUrl || `/checkout/confirmation/${result.invoiceId || session.invoiceId}`);
    } else {
      showInlineError(result.errorMessage || "PayPal payment capture failed.");
    }
    return result;
  } catch (error) {
    const msg = error instanceof Error ? error.message : "PayPal payment capture failed.";
    showInlineError(msg);
    return { success: false, error: msg, errorMessage: msg };
  }
}

const paypalUnifiedAdapter: IMerchelloPaymentAdapter & IMerchelloExpressAdapter = {
  config: {
    name: "PayPal",
    supportsStandard: true,
    supportsExpress: true,
  },

  async render(
    container: HTMLElement,
    configOrSession: PaymentSessionResultDto | ExpressCheckoutConfigDto | ExpressCheckoutMethodDto,
    hostOrContext?: PaymentHostApi | ExpressCheckoutConfigDto | Record<string, unknown>,
  ): Promise<void> {
    const context = (hostOrContext ?? {}) as {
      isExpress?: boolean;
      method?: ExpressCheckoutMethodDto;
      checkout?: ExpressHostApi;
    };

    if (context.isExpress === true && context.method) {
      await renderExpressButton(
        container,
        context.method,
        configOrSession as ExpressCheckoutConfigDto,
        context.checkout,
      );
      return;
    }

    await renderStandardButton(container, configOrSession as PaymentSessionResultDto);
  },

  async tokenize(): Promise<PaymentTokenizeResult> {
    const msg = "PayPal uses a button-based flow. Click the PayPal button to complete payment.";
    return { success: false, error: msg, errorMessage: msg, isButtonFlow: true };
  },

  async submit(): Promise<ProcessPaymentResultDto> {
    const msg = "Please click the PayPal button to complete payment.";
    return { success: false, error: msg, errorMessage: msg };
  },

  async teardown(methodAlias?: string): Promise<void> {
    if (methodAlias) {
      await teardownExpress(methodAlias);
    } else {
      await teardownStandard();
    }
  },

  async teardownAll(): Promise<void> {
    for (const alias of Object.keys(expressRenderedButtons)) {
      await teardownExpress(alias);
    }
  },
};

async function renderStandardButton(
  container: HTMLElement,
  session: PaymentSessionResultDto,
): Promise<void> {
  try {
    await teardownStandard();
    currentContainer = container;
    const config = (session.sdkConfiguration ?? {}) as Record<string, string>;

    if (!window.paypal) {
      throw new Error("PayPal SDK not loaded. Ensure the SDK URL is configured correctly.");
    }

    container.replaceChildren();
    const wrapper = document.createElement("div");
    wrapper.className = "paypal-button-wrapper";

    const buttonHost = document.createElement("div");
    buttonHost.id = "paypal-button-container";

    const errorHost = document.createElement("div");
    errorHost.id = "paypal-errors";
    errorHost.className = "text-red-600 text-sm mt-2 hidden";
    errorHost.setAttribute("role", "alert");

    wrapper.appendChild(buttonHost);
    wrapper.appendChild(errorHost);
    container.appendChild(wrapper);

    const methodAlias = (session.methodAlias || "").toLowerCase();
    const isPayLater = methodAlias === "paylater" || methodAlias === "pay-later";
    const fundingSource = isPayLater
      ? window.paypal.FUNDING?.PAYLATER
      : window.paypal.FUNDING?.PAYPAL;

    const buttonsConfig: Record<string, unknown> = {
      style: {
        layout: config.buttonLayout || "vertical",
        color: isPayLater ? "blue" : config.buttonColor || "gold",
        shape: config.buttonShape || "rect",
        label: isPayLater ? "paylater" : config.buttonLabel || "paypal",
      },
      createOrder: () => createStandardOrder(session),
      onApprove: (data: { orderID?: string }) => handleStandardApproval(data, session),
      onCancel: () => undefined,
      onError: () => {
        showInlineError("PayPal encountered an error. Please try again.");
      },
    };
    if (fundingSource) {
      buttonsConfig.fundingSource = fundingSource;
    }

    const buttons = window.paypal.Buttons(buttonsConfig);
    await buttons.render(buttonHost);
    standardButtonsInstance = buttons;
  } catch (error) {
    const message = error instanceof Error ? error.message : "Failed to initialize PayPal.";
    renderAdapterError(container, message);
    throw error;
  }
}

async function renderExpressButton(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout?: ExpressHostApi,
): Promise<void> {
  try {
    if (!window.paypal) {
      container.style.display = "none";
      return;
    }

    const uniqueId = `paypal-express-${method.methodAlias}-${Date.now()}`;
    const elementContainer = document.createElement("div");
    elementContainer.id = uniqueId;
    elementContainer.style.width = "100%";
    container.appendChild(elementContainer);

    const aliasLower = (method.methodAlias || "").toLowerCase();
    const isPayLater = aliasLower === "paylater" || aliasLower === "pay-later";
    const fundingSource = isPayLater
      ? window.paypal.FUNDING?.PAYLATER
      : window.paypal.FUNDING?.PAYPAL;

    const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
    let selectedShippingKey: string | undefined;
    let lastShippingAddress: {
      countryCode?: string;
      state?: string;
      postalCode?: string;
      city?: string;
    } | null = null;

    const buildPayPalAmountPatch = (quote: {
      currencyCode: string;
      decimalPlaces: number;
      total: number;
      subTotal: number;
      discount: number;
      shipping: number;
      tax: number;
    }): Record<string, unknown> => {
      const ppDecimals = getPayPalDecimalPlaces(quote.currencyCode, quote.decimalPlaces);
      const factor = Math.pow(10, ppDecimals);
      const roundPp = (v: number): number => Math.round(v * factor) / factor;

      const totalVal = roundPp(quote.total);
      const shippingVal = roundPp(quote.shipping);
      const taxVal = roundPp(quote.tax);
      let itemTotalVal = roundPp(Math.max(0, quote.subTotal - quote.discount));

      const sumParts = roundPp(itemTotalVal + shippingVal + taxVal);
      const delta = roundPp(totalVal - sumParts);
      if (delta !== 0 && itemTotalVal + delta >= 0) {
        itemTotalVal = roundPp(itemTotalVal + delta);
      }

      const reconciledSum = roundPp(itemTotalVal + shippingVal + taxVal);
      const amountValue: Record<string, unknown> = {
        currency_code: quote.currencyCode,
        value: formatFixedSdkAmount(totalVal, ppDecimals),
      };

      if (reconciledSum === totalVal) {
        amountValue.breakdown = {
          item_total: {
            currency_code: quote.currencyCode,
            value: formatFixedSdkAmount(itemTotalVal, ppDecimals),
          },
          shipping: {
            currency_code: quote.currencyCode,
            value: formatFixedSdkAmount(shippingVal, ppDecimals),
          },
          tax_total: {
            currency_code: quote.currencyCode,
            value: formatFixedSdkAmount(taxVal, ppDecimals),
          },
        };
      }

      return {
        op: "replace",
        path: "/purchase_units/@reference_id=='default'/amount",
        value: amountValue,
      };
    };

    const buttonConfig: Record<string, unknown> = {
      style: {
        layout: "horizontal",
        color: isPayLater ? "blue" : "gold",
        shape: "rect",
        label: isPayLater ? "paylater" : "paypal",
        height: expressStyle.buttonHeight,
      },
      createOrder: () => createExpressOrder(method, config),
      onShippingAddressChange: async (
        data: { shippingAddress?: { countryCode?: string; state?: string; postalCode?: string; city?: string } },
        actions: { reject(): Promise<void>; order?: { patch(ops: unknown[]): Promise<void> } },
      ) => {
        const addr = data.shippingAddress;
        if (!addr?.countryCode) {
          return;
        }
        lastShippingAddress = addr;
        const quote = await requestExpressQuote(
          {
            countryCode: addr.countryCode,
            regionCode: addr.state ?? null,
            postalCode: addr.postalCode ?? null,
            townCity: addr.city ?? null,
            selectedSelectionKey: selectedShippingKey ?? null,
            providerAlias: "paypal",
          },
          checkout,
        );
        if (!quote.success || !quote.isShippable) {
          await actions.reject();
          return;
        }
        selectedShippingKey = quote.selectedSelectionKey ?? undefined;
        if (actions.order?.patch) {
          const amountPatch = buildPayPalAmountPatch(quote);
          const ppDecimals = getPayPalDecimalPlaces(quote.currencyCode, quote.decimalPlaces);
          const patches: Record<string, unknown>[] = [amountPatch];
          if (quote.shippingOptions.length > 0) {
            const shippingOptionsValue = quote.shippingOptions.map((opt) => ({
              id: opt.selectionKey,
              label: opt.name,
              type: "SHIPPING",
              selected: opt.selectionKey === selectedShippingKey || opt.isSelected,
              amount: {
                currency_code: quote.currencyCode,
                value: formatFixedSdkAmount(opt.amount, ppDecimals),
              },
            }));
            patches.push({
              op: "replace",
              path: "/purchase_units/@reference_id=='default'/shipping/options",
              value: shippingOptionsValue,
            });
          }

          try {
            await actions.order.patch(patches);
          } catch {
            // Fallback to amount-only patch if PayPal rejects shipping options replacement on this order
            await actions.order.patch([amountPatch]);
          }
        }
      },
      onShippingOptionsChange: async (
        data: { selectedShippingOption?: { id?: string } },
        actions: { reject(): Promise<void>; order?: { patch(ops: unknown[]): Promise<void> } },
      ) => {
        if (!data.selectedShippingOption?.id) {
          return;
        }
        selectedShippingKey = data.selectedShippingOption.id;
        const quote = await requestExpressQuote(
          {
            countryCode: lastShippingAddress?.countryCode || config.country || "US",
            regionCode: lastShippingAddress?.state ?? null,
            postalCode: lastShippingAddress?.postalCode ?? null,
            townCity: lastShippingAddress?.city ?? null,
            selectedSelectionKey: selectedShippingKey,
            providerAlias: "paypal",
          },
          checkout,
        );
        if (!quote.success || !quote.isShippable) {
          await actions.reject();
          return;
        }
        if (actions.order?.patch) {
          await actions.order.patch([buildPayPalAmountPatch(quote)]);
        }
      },
      onApprove: async (
        data: { orderID?: string; payerID?: string; facilitatorAccessToken?: string },
        actions: { order: { get(): Promise<Record<string, unknown>> } },
      ) => {
        if (checkout?.isProcessing) return;
        if (checkout) {
          checkout.isProcessing = true;
          checkout.error = null;
        }
        try {
          const orderDetails = await actions.order.get();
          const payer = (orderDetails.payer ?? {}) as Record<string, unknown>;
          const purchaseUnits = (orderDetails.purchase_units ?? []) as Record<string, unknown>[];
          const shipping = (purchaseUnits[0]?.shipping ?? {}) as Record<string, unknown>;
          const customerData = extractPayPalCustomerData(payer, shipping);

          if (checkout) {
            const result = await checkout.processExpressCheckout(
              "paypal",
              method.methodAlias,
              data.orderID ?? "",
              customerData,
              {
                payerId: data.payerID ?? "",
                facilitatorAccessToken: data.facilitatorAccessToken ?? "",
                selectedShippingKey: selectedShippingKey ?? "",
              },
            );
            if (!result?.success) {
              checkout.error = result?.errorMessage || "PayPal checkout failed. Please try again.";
              checkout.isProcessing = false;
            }
          }
        } catch (error) {
          if (checkout) {
            checkout.error = error instanceof Error ? error.message : "PayPal checkout failed.";
            checkout.isProcessing = false;
          }
        }
      },
      onCancel: () => {
        if (checkout) checkout.isProcessing = false;
      },
      onError: () => {
        if (checkout) {
          checkout.error = "PayPal encountered an error. Please try again.";
          checkout.isProcessing = false;
        }
      },
    };

    if (fundingSource) {
      buttonConfig.fundingSource = fundingSource;
    }

    const buttons = window.paypal.Buttons(buttonConfig);
    if (!buttons.isEligible()) {
      container.style.display = "none";
      return;
    }

    await buttons.render(`#${elementContainer.id}`);
    expressRenderedButtons[method.methodAlias] = {
      button: buttons,
      containerId: elementContainer.id,
    };
  } catch {
    container.style.display = "none";
  }
}

async function teardownExpress(methodAlias: string): Promise<void> {
  const entry = expressRenderedButtons[methodAlias];
  if (!entry) return;
  try {
    await entry.button.close?.();
  } catch {
    // Ignore PayPal close errors
  }
  document.getElementById(entry.containerId)?.remove();
  delete expressRenderedButtons[methodAlias];
}

async function teardownStandard(): Promise<void> {
  if (standardButtonsInstance) {
    try {
      await standardButtonsInstance.close?.();
    } catch {
      // Ignore close errors
    }
    standardButtonsInstance = null;
  }
  const host = currentContainer?.querySelector("#paypal-button-container");
  if (host) {
    host.replaceChildren();
  }
  currentContainer = null;
}

window.MerchelloPaymentAdapters = window.MerchelloPaymentAdapters || {};
window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};

window.MerchelloPaymentAdapters["paypal"] = paypalUnifiedAdapter;
window.MerchelloPaymentAdapters["paypal:paypal"] = paypalUnifiedAdapter;
window.MerchelloPaymentAdapters["paypal:paylater"] = paypalUnifiedAdapter;

window.MerchelloExpressAdapters["paypal"] = paypalUnifiedAdapter;
window.MerchelloExpressAdapters["paypal:paypal"] = paypalUnifiedAdapter;
window.MerchelloExpressAdapters["paypal:paylater"] = paypalUnifiedAdapter;

export default paypalUnifiedAdapter;
