import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  extractApplePayCustomerData,
  fetchWithTimeout,
  getPayPalDecimalPlaces,
  resolveAbsoluteCheckoutApiUrl,
  resolveCheckoutApiUrl,
  toStripeMinorUnits,
} from "./adapters/_shared.js";
import { loadScript } from "./utils/script-loader.js";
import paypalUnifiedAdapter from "./adapters/paypal-unified-adapter.js";
import stripeExpressAdapter from "./adapters/stripe-express-adapter.js";
import braintreePaymentAdapter from "./adapters/braintree-payment-adapter.js";
import braintreeLocalPaymentAdapter from "./adapters/braintree-local-payment-adapter.js";
import type { ExpressCheckoutConfigDto, ExpressCheckoutMethodDto, PaymentSessionResultDto } from "./types/checkout.types.js";
import type { ExpressHostApi } from "./types/payment-adapter.types.js";

describe("Payment & Express Adapters", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    document.head.innerHTML = "";
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("extracts flat ApplePayPaymentContact fields (Apple Pay JS spec)", () => {
    const extracted = extractApplePayCustomerData({
      token: { paymentData: {} },
      shippingContact: {
        emailAddress: "apple@example.com",
        givenName: "Tim",
        familyName: "Cook",
        phoneNumber: "+14085550199",
        addressLines: ["One Apple Park Way", "Suite 100"],
        locality: "Cupertino",
        administrativeArea: "CA",
        postalCode: "95014",
        countryCode: "us",
      },
      billingContact: {
        givenName: "Tim",
        familyName: "Cook",
        addressLines: ["1 Infinite Loop"],
        locality: "Cupertino",
        administrativeArea: "CA",
        postalCode: "95014",
        countryCode: "US",
      },
    });

    expect(extracted.email).toBe("apple@example.com");
    expect(extracted.fullName).toBe("Tim Cook");
    expect(extracted.shippingAddress).toEqual({
      line1: "One Apple Park Way",
      line2: "Suite 100",
      city: "Cupertino",
      region: "CA",
      postalCode: "95014",
      countryCode: "US",
    });
    expect(extracted.billingAddress?.line1).toBe("1 Infinite Loop");
  });

  it("PayPal Express adapter reads paymentIntentId fallback and quotes shipping on address change", async () => {
    let capturedButtonConfig: Record<string, unknown> = {};
    vi.stubGlobal("paypal", {
      FUNDING: { PAYPAL: "paypal", PAYLATER: "paylater" },
      Buttons: vi.fn((cfg: Record<string, unknown>) => {
        capturedButtonConfig = cfg;
        return {
          isEligible: () => true,
          render: vi.fn().mockResolvedValue(undefined),
          close: vi.fn().mockResolvedValue(undefined),
        };
      }),
    });

    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({
        ok: true,
        json: async () => ({ paymentIntentId: "PAYPAL-ORDER-999" }),
      }),
    );

    const quoteMock = vi.fn().mockResolvedValue({
      success: true,
      isShippable: true,
      currencyCode: "USD",
      decimalPlaces: 2,
      subTotal: 40,
      discount: 0,
      tax: 4,
      shipping: 10,
      total: 54,
      totalMinorUnits: 5400,
      selectedSelectionKey: "so:1",
      selectedShippingOptions: {},
      shippingOptions: [],
    });

    const host: ExpressHostApi = {
      isProcessing: false,
      error: null,
      config: null,
      quoteExpressCheckout: quoteMock,
      processExpressCheckout: vi.fn().mockResolvedValue({ success: true }),
    };

    const method: ExpressCheckoutMethodDto = {
      providerAlias: "paypal",
      methodAlias: "paylater",
      displayName: "PayPal Pay Later",
      methodType: "PayPal",
    };
    const config: ExpressCheckoutConfigDto = {
      methods: [method],
      amount: 45,
      subTotal: 40,
      shipping: 5,
      tax: 0,
      currency: "USD",
      country: "US",
      decimalPlaces: 2,
    };

    const container = document.createElement("div");
    document.body.appendChild(container);
    await paypalUnifiedAdapter.render(container, config, { isExpress: true, method, checkout: host });

    // Pay Later fundingSource must be set
    expect(capturedButtonConfig.fundingSource).toBe("paylater");

    // createOrder must accept paymentIntentId when orderId is absent
    const createOrder = capturedButtonConfig.createOrder as () => Promise<string>;
    const orderId = await createOrder();
    expect(orderId).toBe("PAYPAL-ORDER-999");

    // onShippingAddressChange calls /express/quote and patches PayPal order amount
    const patchMock = vi.fn().mockResolvedValue(undefined);
    const onShippingAddressChange = capturedButtonConfig.onShippingAddressChange as (
      data: unknown,
      actions: unknown,
    ) => Promise<void>;
    await onShippingAddressChange(
      { shippingAddress: { countryCode: "US", state: "NY", postalCode: "10001", city: "New York" } },
      { reject: vi.fn(), order: { patch: patchMock } },
    );

    expect(quoteMock).toHaveBeenCalledOnce();
    expect(patchMock).toHaveBeenCalledOnce();
    await paypalUnifiedAdapter.teardownAll?.();
  });

  it("Stripe Express adapter updates elements amount on shippingaddresschange via /express/quote", async () => {
    const handlers: Record<string, (evt: Record<string, unknown>) => Promise<void> | void> = {};
    const updateMock = vi.fn();

    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          update: updateMock,
          submit: vi.fn().mockResolvedValue({}),
          create: vi.fn(() => ({
            on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
              handlers[name] = fn;
            },
            mount: vi.fn(),
            destroy: vi.fn(),
          })),
        })),
        confirmPayment: vi.fn(),
      })),
    );

    const quoteMock = vi.fn().mockResolvedValue({
      success: true,
      isShippable: true,
      currencyCode: "GBP",
      decimalPlaces: 2,
      subTotal: 50,
      discount: 0,
      tax: 10,
      shipping: 6,
      total: 66,
      totalMinorUnits: 6600,
      selectedSelectionKey: "so:express",
      selectedShippingOptions: {},
      shippingOptions: [
        {
          groupId: "g1",
          groupName: "UK",
          selectionKey: "so:express",
          name: "Next Day",
          description: "Tomorrow",
          amount: 6,
          amountMinorUnits: 600,
          formattedAmount: "£6.00",
          isSelected: true,
        },
      ],
    });

    const host: ExpressHostApi = {
      isProcessing: false,
      error: null,
      config: null,
      quoteExpressCheckout: quoteMock,
      processExpressCheckout: vi.fn(),
    };

    const method: ExpressCheckoutMethodDto = {
      providerAlias: "stripe",
      methodAlias: "applepay",
      displayName: "Apple Pay",
      methodType: "ApplePay",
      sdkConfig: { publishableKey: "pk_test_123" },
    };
    const config: ExpressCheckoutConfigDto = {
      methods: [method],
      amount: 50,
      subTotal: 50,
      shipping: 0,
      tax: 0,
      currency: "GBP",
      country: "GB",
      decimalPlaces: 2,
    };

    const container = document.createElement("div");
    document.body.appendChild(container);
    await stripeExpressAdapter.render(container, method, config, host);

    const resolveMock = vi.fn();
    await handlers["shippingaddresschange"]?.({
      address: { country: "GB", postal_code: "SW1A 1AA", city: "London" },
      resolve: resolveMock,
      reject: vi.fn(),
    });

    expect(quoteMock).toHaveBeenCalledOnce();
    expect(updateMock).toHaveBeenCalledWith({ amount: 6600 });
    expect(resolveMock).toHaveBeenCalledWith(
      expect.objectContaining({
        shippingRates: [expect.objectContaining({ id: "so:express", amount: 600 })],
      }),
    );

    await stripeExpressAdapter.teardownAll?.();
  });

  it("Braintree Payment adapter fails closed when threeDSecureEnabled is true and 3DS SDK is missing", async () => {
    const sdkUrl = "https://js.braintreegateway.com/web/3.136.0/js/client.min.js";
    const script = document.createElement("script");
    script.src = sdkUrl;
    document.head.appendChild(script);

    vi.stubGlobal("braintree", {
      client: { create: vi.fn().mockResolvedValue({ teardown: vi.fn() }) },
      hostedFields: {
        create: vi.fn().mockResolvedValue({
          on: vi.fn(),
          getState: () => ({ fields: { number: { isValid: true } } }),
          tokenize: vi.fn().mockResolvedValue({ nonce: "fake-nonce" }),
          teardown: vi.fn(),
        }),
      },
      // threeDSecure intentionally missing
    });

    const session: PaymentSessionResultDto = {
      success: true,
      providerAlias: "braintree",
      methodAlias: "cards",
      integrationType: 10,
      clientToken: "token",
      javaScriptSdkUrl: sdkUrl,
      sdkConfiguration: { threeDSecureEnabled: true },
    };

    const container = document.createElement("div");
    document.body.appendChild(container);

    await expect(braintreePaymentAdapter.render(container, session)).rejects.toThrow(/3D Secure/i);
    await braintreePaymentAdapter.teardown?.();
  });

  it("Braintree Local Payment adapter uses invoice currency instead of hardcoding EUR/PLN", async () => {
    const sdkUrl = "https://js.braintreegateway.com/web/3.136.0/js/client.min.js";
    const script = document.createElement("script");
    script.src = sdkUrl;
    document.head.appendChild(script);

    const startPaymentMock = vi.fn().mockRejectedValue({ code: "LOCAL_PAYMENT_WINDOW_CLOSED" });
    vi.stubGlobal("braintree", {
      client: { create: vi.fn().mockResolvedValue({ teardown: vi.fn() }) },
      localPayment: { create: vi.fn().mockResolvedValue({ startPayment: startPaymentMock }) },
    });

    const session: PaymentSessionResultDto = {
      success: true,
      providerAlias: "braintree",
      methodAlias: "ideal",
      integrationType: 20,
      clientToken: "tok",
      javaScriptSdkUrl: sdkUrl,
      sdkConfiguration: { amount: "99.50", currency: "USD" },
    };

    const container = document.createElement("div");
    document.body.appendChild(container);
    await braintreeLocalPaymentAdapter.render(container, session);

    container.querySelector<HTMLButtonElement>("#braintree-local-payment-btn")?.click();
    await new Promise((r) => setTimeout(r, 0));

    expect(startPaymentMock).toHaveBeenCalledWith(
      expect.objectContaining({
        currencyCode: "USD",
        amount: "99.50",
      }),
    );

    await braintreeLocalPaymentAdapter.teardown?.();
  });

  it("computes Stripe minor units for UGX/ISK, zero-decimal JPY, standard USD, and 3-decimal KWD", () => {
    expect(toStripeMinorUnits(5000, "UGX", 0)).toBe(500000);
    expect(toStripeMinorUnits(1200, "ISK", 0)).toBe(120000);
    expect(toStripeMinorUnits(1500, "JPY", 0)).toBe(1500);
    expect(toStripeMinorUnits(19.99, "USD", 2)).toBe(1999);
    // Stripe requires 3-decimal currencies to end in 0
    expect(toStripeMinorUnits(12.346, "KWD", 3)).toBe(12350);
    expect(toStripeMinorUnits(12.344, "BHD", 3)).toBe(12340);
  });

  it("returns PayPal-specific zero-decimal places for HUF, TWD, JPY, KRW", () => {
    expect(getPayPalDecimalPlaces("HUF", 2)).toBe(0);
    expect(getPayPalDecimalPlaces("TWD", 2)).toBe(0);
    expect(getPayPalDecimalPlaces("JPY", 0)).toBe(0);
    expect(getPayPalDecimalPlaces("KRW", 0)).toBe(0);
    expect(getPayPalDecimalPlaces("EUR", 2)).toBe(2);
  });

  it("reloads PayPal SDK script cleanly when currency query parameter changes", async () => {
    const oldSrc = "https://www.paypal.com/sdk/js?client-id=abc&currency=GBP";
    const newSrc = "https://www.paypal.com/sdk/js?client-id=abc&currency=EUR";

    window.__merchelloScriptPromises?.clear();
    const existingScript = document.createElement("script");
    existingScript.setAttribute("src", oldSrc);
    document.head.appendChild(existingScript);
    (window as unknown as Record<string, unknown>).paypal = { Buttons: vi.fn() };

    const loadPromise = loadScript(newSrc);

    const remainingScripts = Array.from(document.head.querySelectorAll<HTMLScriptElement>("script"));
    // Old script must be removed and window.paypal reset before new script completes
    expect(remainingScripts.some((s) => s.getAttribute("src") === oldSrc)).toBe(false);
    expect((window as unknown as Record<string, unknown>).paypal).toBeUndefined();

    const appended = remainingScripts.find((s) => s.getAttribute("src") === newSrc || s.src === newSrc);
    expect(appended).toBeDefined();
    appended?.onload?.(new Event("load"));
    await loadPromise;
  });

  it("resolves cross-origin apiBaseUrl and defaults credentials to include in adapter fetchWithTimeout", async () => {
    const fetchMock = vi.fn().mockResolvedValue({ ok: true, json: async () => ({ success: true }) });
    vi.stubGlobal("fetch", fetchMock);

    window.MerchelloPayment = {
      apiBaseUrl: "https://api.store.example/",
    } as unknown as Window["MerchelloPayment"];

    expect(resolveCheckoutApiUrl("/api/merchello/checkout/process-payment")).toBe(
      "https://api.store.example/api/merchello/checkout/process-payment",
    );
    expect(resolveAbsoluteCheckoutApiUrl("/api/merchello/checkout/worldpay/3ds-return")).toBe(
      "https://api.store.example/api/merchello/checkout/worldpay/3ds-return",
    );

    await fetchWithTimeout("/api/merchello/checkout/process-payment", { method: "POST" });

    expect(fetchMock).toHaveBeenCalledWith(
      "https://api.store.example/api/merchello/checkout/process-payment",
      expect.objectContaining({
        method: "POST",
        credentials: "include",
      }),
    );

    delete window.MerchelloPayment;
    expect(resolveCheckoutApiUrl("/api/merchello/checkout/process-payment")).toBe(
      "/api/merchello/checkout/process-payment",
    );
  });
});
