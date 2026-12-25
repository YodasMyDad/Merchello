import type {
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
  ExpressQuoteResponseDto,
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "../types/checkout.types.js";
import type {
  ExpressCustomerData,
  ExpressHostApi,
  ExpressRefusal,
  IMerchelloExpressAdapter,
  IMerchelloPaymentAdapter,
  PaymentHostApi,
  PaymentTokenizeResult,
} from "../types/payment-adapter.types.js";
import {
  describeExpressRefusal,
  describeWidgetRefusal,
  fetchWithTimeout,
  getCustomerContext,
  getVaultSettings,
  parseJsonResponse,
  renderAdapterError,
  resolveAdapterCheckoutPath,
  safeAdapterRedirect,
} from "./_shared.js";

interface PatchPayPalExpressOrderRequest {
  orderId: string;
  countryCode: string;
  regionCode?: string | null;
  postalCode?: string | null;
  townCity?: string | null;
  selectedSelectionKey?: string | null;
}

interface PayPalButtonsInstance {
  isEligible?(): boolean;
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
let consumedInitialOrderId: string | null = null;

function buildCaptureIdempotencyKey(orderId?: string): string {
  if (orderId && orderId.trim().length > 0) {
    return `paypal-capture-${orderId.trim()}`;
  }
  if (typeof crypto !== "undefined" && typeof crypto.randomUUID === "function") {
    return crypto.randomUUID();
  }
  return `paypal-capture-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
}

async function patchPayPalExpressOrder(
  request: PatchPayPalExpressOrderRequest,
): Promise<ExpressQuoteResponseDto> {
  const response = await fetchWithTimeout("/api/merchello/checkout/paypal/patch-order", {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(request),
  });

  const parsed = await parseJsonResponse<ExpressQuoteResponseDto>(
    response,
    "Unable to update PayPal order for this shipping destination.",
  );

  if (!parsed.ok || !parsed.data) {
    return {
      success: false,
      isShippable: false,
      errorMessage: parsed.errorMessage || "Unable to update PayPal order for this shipping destination.",
      errorCode: "PATCH_FAILED",
      currencyCode: "USD",
      decimalPlaces: 2,
      subTotal: 0,
      discount: 0,
      tax: 0,
      shipping: 0,
      total: 0,
      totalMinorUnits: 0,
      selectedShippingOptions: {},
      shippingOptions: [],
    };
  }

  return parsed.data;
}

const PAYPAL_ERROR_MESSAGE = "PayPal encountered an error. Please try again.";

function showInlineError(message: string): void {
  const el = currentContainer?.querySelector<HTMLElement>("#paypal-errors");
  if (el) {
    el.textContent = message;
    el.classList.remove("hidden");
  }
}

function clearInlineError(): void {
  const el = currentContainer?.querySelector<HTMLElement>("#paypal-errors");
  if (el) {
    el.textContent = "";
    el.classList.add("hidden");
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
  await window.MerchelloPayment?.flushPendingCheckoutData?.();
  const config = (session.sdkConfiguration ?? {}) as {
    orderId?: string;
    savePaymentMethod?: boolean;
  };
  const vault = getVaultSettings();
  const vaultChanged = Boolean(config.savePaymentMethod) !== Boolean(vault.savePaymentMethod);

  // Only reuse the initial session orderId on the first attempt when vaulting selection has not changed
  if (config.orderId && consumedInitialOrderId !== config.orderId && !vaultChanged) {
    consumedInitialOrderId = config.orderId;
    return config.orderId;
  }

  const providerAlias = session.providerAlias || "paypal";
  const consentCtx = getCustomerContext();
  const returnUrl = new URL(resolveAdapterCheckoutPath("return"), window.location.origin).toString();
  const cancelUrl = new URL(resolveAdapterCheckoutPath("cancel"), window.location.origin).toString();

  const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/create-order`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({
      sessionId: session.sessionId,
      methodAlias: session.methodAlias,
      savePaymentMethod: vault.savePaymentMethod,
      returnUrl,
      cancelUrl,
      acceptedTerms: consentCtx?.acceptedTerms,
      acceptedRecurringBilling: consentCtx?.acceptedRecurringBilling,
      orderTotalShown: consentCtx?.orderTotalShown,
      orderCurrencyShown: consentCtx?.orderCurrencyShown,
    }),
  });

  const parsed = await parseJsonResponse<{
    success?: boolean;
    invoiceId?: string;
    orderId?: string;
    paymentIntentId?: string;
    redirectUrl?: string;
    errorMessage?: string;
    errorMessageKey?: string | null;
    formattedTotal?: string | null;
    orderTotal?: number | null;
    orderCurrency?: string | null;
  }>(response, `Failed to create PayPal order (${response.status}).`);
  const result = parsed.data;
  if (parsed.ok && result?.success && result.redirectUrl) {
    if (!session.invoiceId && result.invoiceId) {
      session.invoiceId = result.invoiceId;
    }
    safeAdapterRedirect(result.redirectUrl);
    // Keep the PayPal SDK promise pending while the browser navigates to the vault approval URL
    return new Promise<string>(() => {});
  }
  const orderId = result?.orderId || result?.paymentIntentId;
  if (!parsed.ok || !result?.success || !orderId) {
    throw new Error(parsed.errorMessage || (await describeWidgetRefusal(result, "Failed to create PayPal order.")));
  }
  if (!session.invoiceId && result.invoiceId) {
    session.invoiceId = result.invoiceId;
  }
  return orderId;
}

async function createExpressOrder(
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout?: ExpressHostApi,
): Promise<string> {
  await window.MerchelloPayment?.flushPendingCheckoutData?.();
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

  const parsed = await parseJsonResponse<ExpressRefusal & {
    orderId?: string;
    paymentIntentId?: string;
  }>(response, `Failed to create PayPal order (${response.status}).`);
  // Backend returns paymentIntentId (and/or orderId) for PayPal express intents
  const orderId = parsed.data?.orderId || parsed.data?.paymentIntentId;
  if (!parsed.ok || !orderId) {
    throw new Error(await describeExpressRefusal(parsed, "Failed to create PayPal order.", checkout));
  }
  return orderId;
}

async function handleStandardApproval(
  data: { orderID?: string },
  session: PaymentSessionResultDto,
): Promise<ProcessPaymentResultDto> {
  clearInlineError();
  if (window.MerchelloPayment?.beginExternalSubmit && !window.MerchelloPayment.beginExternalSubmit()) {
    // Checkout shows its own reason above the payment methods
    const checkoutReason = window.MerchelloPayment.error;
    const busyMsg = checkoutReason || "Another payment is already in progress.";
    if (!checkoutReason) {
      showInlineError(busyMsg);
    }
    return { success: false, error: busyMsg, errorMessage: busyMsg };
  }

  const submitId = window.MerchelloPayment?.externalSubmitId;
  const providerAlias = session.providerAlias || "paypal";
  const vault = getVaultSettings();
  let didRedirect = false;

  try {
    const consentCtx = getCustomerContext();
    const response = await fetchWithTimeout(`/api/merchello/checkout/${providerAlias}/capture-order`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({
        orderId: data.orderID,
        sessionId: session.sessionId,
        invoiceId: session.invoiceId,
        methodAlias: session.methodAlias || "paypal",
        idempotencyKey: buildCaptureIdempotencyKey(data.orderID),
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
      didRedirect = true;
      safeAdapterRedirect(
        result.redirectUrl || resolveAdapterCheckoutPath(`confirmation/${result.invoiceId || session.invoiceId}`),
      );
    } else {
      showInlineError(result.errorMessage || "PayPal payment capture failed.");
    }
    return result;
  } catch (error) {
    const msg = error instanceof Error ? error.message : "PayPal payment capture failed.";
    showInlineError(msg);
    return { success: false, error: msg, errorMessage: msg };
  } finally {
    if (!didRedirect) {
      window.MerchelloPayment?.endExternalSubmit?.(submitId);
    }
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
    errorHost.className = "checkout-error hidden";
    errorHost.setAttribute("role", "alert");

    wrapper.appendChild(buttonHost);
    wrapper.appendChild(errorHost);
    container.appendChild(wrapper);

    const methodAlias = (session.methodAlias || "").toLowerCase();
    const isPayLater = methodAlias === "paylater" || methodAlias === "pay-later";
    const fundingSource = isPayLater
      ? window.paypal.FUNDING?.PAYLATER
      : window.paypal.FUNDING?.PAYPAL;

    const buttonStyle: Record<string, unknown> = {
      layout: config.buttonLayout || "vertical",
      color: isPayLater ? "blue" : config.buttonColor || "gold",
      shape: config.buttonShape || "rect",
    };
    if (!isPayLater) {
      buttonStyle.label = config.buttonLabel || "paypal";
    }

    let hasShownReason = false;
    const buttonsConfig: Record<string, unknown> = {
      style: buttonStyle,
      createOrder: async (): Promise<string> => {
        clearInlineError();
        hasShownReason = false;
        try {
          return await createStandardOrder(session);
        } catch (error) {
          hasShownReason = true;
          // Checkout shows its own reason above the payment methods
          if (!window.MerchelloPayment?.error) {
            showInlineError(error instanceof Error ? error.message : PAYPAL_ERROR_MESSAGE);
          }
          throw error;
        }
      },
      onApprove: (data: { orderID?: string }) => handleStandardApproval(data, session),
      onCancel: () => undefined,
      onError: () => {
        // PayPal also reports an order we did not create. The reason is already on the page then.
        if (!hasShownReason) {
          showInlineError(PAYPAL_ERROR_MESSAGE);
        }
      },
    };
    if (fundingSource) {
      buttonsConfig.fundingSource = fundingSource;
    }

    const buttons = window.paypal.Buttons(buttonsConfig);
    if (typeof buttons.isEligible === "function" && !buttons.isEligible()) {
      renderAdapterError(
        container,
        isPayLater
          ? "PayPal Pay Later is not available for this order or currency."
          : "PayPal is not available for this order or currency.",
      );
      return;
    }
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
    let activeOrderId: string | undefined;
    let selectedShippingKey: string | undefined;
    let lastShippingAddress: {
      countryCode?: string;
      state?: string;
      postalCode?: string;
      city?: string;
    } | null = null;

    const buttonStyle: Record<string, unknown> = {
      layout: "horizontal",
      color: isPayLater ? "blue" : "gold",
      shape: "rect",
      height: expressStyle.buttonHeight,
    };
    if (!isPayLater) {
      buttonStyle.label = "paypal";
    }

    let hasShownReason = false;
    const buttonConfig: Record<string, unknown> = {
      style: buttonStyle,
      createOrder: async () => {
        hasShownReason = false;
        if (checkout?.isProcessing) {
          hasShownReason = true; // Checkout is visibly busy with the other payment
          throw new Error("Another payment is already in progress.");
        }
        activeOrderId = undefined;
        selectedShippingKey = undefined;
        lastShippingAddress = null;
        if (checkout) {
          checkout.error = null;
        }
        try {
          const orderId = await createExpressOrder(method, config, checkout);
          activeOrderId = orderId;
          return orderId;
        } catch (error) {
          hasShownReason = true;
          // Checkout shows its own reason above the payment methods
          if (checkout && !window.MerchelloPayment?.error) {
            checkout.error = error instanceof Error ? error.message : PAYPAL_ERROR_MESSAGE;
          }
          throw error;
        }
      },
      onShippingAddressChange: async (
        data: {
          orderID?: string;
          orderId?: string;
          shippingAddress?: { countryCode?: string; state?: string; postalCode?: string; city?: string };
          selectedShippingOption?: { id?: string };
          errors?: { ADDRESS_ERROR?: string; COUNTRY_ERROR?: string; METHOD_UNAVAILABLE?: string };
        },
        actions: { reject(error?: string): Promise<void> },
      ) => {
        const addr = data.shippingAddress;
        if (!addr?.countryCode) {
          return;
        }
        lastShippingAddress = addr;
        const orderId = data.orderID || data.orderId || activeOrderId;
        if (!orderId) {
          await (data.errors?.ADDRESS_ERROR ? actions.reject(data.errors.ADDRESS_ERROR) : actions.reject());
          return;
        }
        const patched = await patchPayPalExpressOrder({
          orderId,
          countryCode: addr.countryCode,
          regionCode: addr.state ?? null,
          postalCode: addr.postalCode ?? null,
          townCity: addr.city ?? null,
          selectedSelectionKey: data.selectedShippingOption?.id ?? selectedShippingKey ?? null,
        });
        if (!patched.success || !patched.isShippable) {
          await (data.errors?.ADDRESS_ERROR ? actions.reject(data.errors.ADDRESS_ERROR) : actions.reject());
          return;
        }
        selectedShippingKey = patched.selectedSelectionKey ?? undefined;
      },
      onShippingOptionsChange: async (
        data: {
          orderID?: string;
          orderId?: string;
          selectedShippingOption?: { id?: string };
          errors?: { METHOD_UNAVAILABLE?: string };
        },
        actions: { reject(error?: string): Promise<void> },
      ) => {
        if (!data.selectedShippingOption?.id) {
          return;
        }
        selectedShippingKey = data.selectedShippingOption.id;
        const orderId = data.orderID || data.orderId || activeOrderId;
        if (!orderId) {
          await (data.errors?.METHOD_UNAVAILABLE ? actions.reject(data.errors.METHOD_UNAVAILABLE) : actions.reject());
          return;
        }
        const patched = await patchPayPalExpressOrder({
          orderId,
          countryCode: lastShippingAddress?.countryCode || config.countryCode || config.country || "US",
          regionCode: lastShippingAddress?.state ?? null,
          postalCode: lastShippingAddress?.postalCode ?? null,
          townCity: lastShippingAddress?.city ?? null,
          selectedSelectionKey: selectedShippingKey,
        });
        if (!patched.success || !patched.isShippable) {
          await (data.errors?.METHOD_UNAVAILABLE ? actions.reject(data.errors.METHOD_UNAVAILABLE) : actions.reject());
          return;
        }
        selectedShippingKey = patched.selectedSelectionKey ?? undefined;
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
          const approved = purchaseUnits[0]?.amount as { value?: string; currency_code?: string } | undefined;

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
              approved?.value
                ? { approvedTotal: Number(approved.value), approvedCurrency: approved.currency_code }
                : undefined,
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
        activeOrderId = undefined;
        selectedShippingKey = undefined;
        lastShippingAddress = null;
        if (checkout) checkout.isProcessing = false;
      },
      onError: () => {
        if (checkout) {
          if (!hasShownReason) {
            checkout.error = PAYPAL_ERROR_MESSAGE;
          }
          checkout.isProcessing = false;
        }
      },
    };

    if (fundingSource) {
      buttonConfig.fundingSource = fundingSource;
    }

    const buttons = window.paypal.Buttons(buttonConfig);
    if (typeof buttons.isEligible === "function" && !buttons.isEligible()) {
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
  consumedInitialOrderId = null;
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
