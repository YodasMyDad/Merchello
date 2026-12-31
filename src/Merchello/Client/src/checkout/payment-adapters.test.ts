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
import stripePaymentAdapter from "./adapters/stripe-payment-adapter.js";
import stripeCardElementsAdapter from "./adapters/stripe-card-elements-adapter.js";
import braintreePaymentAdapter from "./adapters/braintree-payment-adapter.js";
import braintreeLocalPaymentAdapter from "./adapters/braintree-local-payment-adapter.js";
import worldpayPaymentAdapter from "./adapters/worldpay-payment-adapter.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import { checkoutApi } from "./api/checkout-api.js";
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

  it("PayPal Express adapter reads paymentIntentId fallback and patches order server-side on address change", async () => {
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

    const fetchMock = vi.fn().mockImplementation(async (url: string) => {
      if (url.includes("/paypal/patch-order")) {
        return {
          ok: true,
          json: async () => ({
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
          }),
        };
      }
      return {
        ok: true,
        json: async () => ({ paymentIntentId: "PAYPAL-ORDER-999" }),
      };
    });
    vi.stubGlobal("fetch", fetchMock);

    const quoteMock = vi.fn();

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

    // onShippingAddressChange calls server-side /paypal/patch-order (actions.order.patch is undefined in PayPal JS SDK v5)
    const rejectMock = vi.fn();
    const onShippingAddressChange = capturedButtonConfig.onShippingAddressChange as (
      data: unknown,
      actions: unknown,
    ) => Promise<void>;
    await onShippingAddressChange(
      { orderID: "PAYPAL-ORDER-999", shippingAddress: { countryCode: "US", state: "NY", postalCode: "10001", city: "New York" } },
      { reject: rejectMock },
    );

    const patchCall = fetchMock.mock.calls.find(([url]) => String(url).includes("/paypal/patch-order"));
    expect(patchCall).toBeDefined();
    expect(rejectMock).not.toHaveBeenCalled();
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

  it("Stripe Payment Element starts from the checkout billing address and never asks for country / postcode again", async () => {
    const createMock = vi.fn((_type: string, _options?: Record<string, unknown>) => {
      const handlers: Record<string, (evt: Record<string, unknown>) => void> = {};
      return {
        on: (event: string, fn: (evt: Record<string, unknown>) => void) => {
          handlers[event] = fn;
        },
        mount: () => {
          queueMicrotask(() => handlers["ready"]?.({}));
        },
        destroy: vi.fn(),
      };
    });
    const confirmPaymentMock = vi.fn().mockResolvedValue({ paymentIntent: { id: "pi_fields_1", status: "succeeded" } });
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({ elements: vi.fn(() => ({ create: createMock })), confirmPayment: confirmPaymentMock })),
    );
    vi.stubGlobal(
      "fetch",
      vi.fn(async () => ({ ok: true, status: 200, json: async () => ({ success: true, invoiceId: "inv-fields" }) })),
    );
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({
      width: 300,
      height: 100,
      top: 0,
      left: 0,
      bottom: 100,
      right: 300,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });

    let billingAddress: Record<string, string> | null = {
      name: "Stella Stripe",
      line1: "10 Card Street",
      city: "London",
      postalCode: "SW1A 1AA",
      countryCode: "GB",
      phone: "07123456789",
    };
    window.MerchelloPayment = {
      getCustomerContext: () => ({ email: "stella@example.com", billingAddress }),
    } as unknown as Window["MerchelloPayment"];

    const session = {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards-elements",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "pi_secret_fields",
      sdkConfiguration: { publishableKey: "pk_test_fields" },
    };

    const container = document.createElement("div");
    document.body.appendChild(container);
    await stripePaymentAdapter.render(container, session);

    expect(createMock).toHaveBeenLastCalledWith("payment", {
      layout: "tabs",
      defaultValues: {
        billingDetails: {
          name: "Stella Stripe",
          email: "stella@example.com",
          phone: "07123456789",
          address: { line1: "10 Card Street", city: "London", postal_code: "SW1A 1AA", country: "GB" },
        },
      },
      fields: { billingDetails: { address: { country: "never", postalCode: "never" } } },
    });

    // A later correction to the billing address is what the charge is confirmed with.
    billingAddress = { name: "Stella Stripe", line1: "77 Corrected Avenue", city: "Leeds", countryCode: "GB" };
    await stripePaymentAdapter.submit("inv-fields", {});
    const confirmArgs = confirmPaymentMock.mock.calls[0]?.[0] as {
      confirmParams: {
        setup_future_usage?: string;
        payment_method_data: { billing_details: { address: Record<string, string> } };
      };
    };
    // Stripe rejects setup_future_usage at confirm time; it is only ever set when the session is created.
    await stripePaymentAdapter.submit("inv-fields", { savePaymentMethod: true });
    const saveArgs = confirmPaymentMock.mock.calls[1]?.[0] as { confirmParams: { setup_future_usage?: string } };
    expect(confirmArgs.confirmParams.setup_future_usage).toBeUndefined();
    expect(saveArgs.confirmParams.setup_future_usage).toBeUndefined();
    // Stripe rejects the confirm when a hidden field's key is missing, so the postcode key is always sent.
    expect(confirmArgs.confirmParams.payment_method_data.billing_details.address).toEqual({
      line1: "77 Corrected Avenue",
      city: "Leeds",
      country: "GB",
      postal_code: "",
    });
    stripePaymentAdapter.teardown?.();

    // Without a billing country yet, Stripe keeps its own country / postcode inputs.
    billingAddress = null;
    const container2 = document.createElement("div");
    document.body.appendChild(container2);
    await stripePaymentAdapter.render(container2, session);
    expect(createMock).toHaveBeenLastCalledWith("payment", {
      layout: "tabs",
      defaultValues: { billingDetails: { email: "stella@example.com" } },
    });
    stripePaymentAdapter.teardown?.();
    delete window.MerchelloPayment;
  });

  it("Stripe Payment Element re-reads a changed PaymentIntent in place and reports when it cannot", async () => {
    const fetchUpdatesMock = vi.fn().mockResolvedValue({});
    const createMock = vi.fn(() => {
      const handlers: Record<string, (evt: Record<string, unknown>) => void> = {};
      return {
        on: (event: string, fn: (evt: Record<string, unknown>) => void) => {
          handlers[event] = fn;
        },
        mount: () => {
          queueMicrotask(() => handlers["ready"]?.({}));
        },
        destroy: vi.fn(),
      };
    });
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({ create: createMock, fetchUpdates: fetchUpdatesMock })),
        confirmPayment: vi.fn(),
      })),
    );
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({
      width: 300,
      height: 100,
      top: 0,
      left: 0,
      bottom: 100,
      right: 300,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });

    // Nothing mounted: there is no session to refresh, so the engine must fall back to a new one.
    await expect(stripePaymentAdapter.refreshSession?.()).rejects.toThrow();

    const container = document.createElement("div");
    document.body.appendChild(container);
    await stripePaymentAdapter.render(container, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards-elements",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "pi_secret_refresh",
      sdkConfiguration: { publishableKey: "pk_test_refresh" },
    });

    await stripePaymentAdapter.refreshSession?.();
    expect(fetchUpdatesMock).toHaveBeenCalledTimes(1);
    // The mounted element is kept: no second create, so typed card details survive.
    expect(createMock).toHaveBeenCalledTimes(1);

    fetchUpdatesMock.mockResolvedValueOnce({ error: { message: "Could not load the PaymentIntent." } });
    await expect(stripePaymentAdapter.refreshSession?.()).rejects.toThrow("Could not load the PaymentIntent.");

    stripePaymentAdapter.teardown?.();
  });

  describe("WorldPay device data collection", () => {
    const sdkUrl = "https://try.access.worldpay.com/access-checkout/v2/checkout.js";
    let bodies: Array<{ metadata?: Record<string, string> }> = [];

    const startPayment = async (challengeUrl: string): Promise<Promise<{ success: boolean; errorMessage?: string | null }>[]> => {
      vi.spyOn(HTMLFormElement.prototype, "submit").mockImplementation(() => undefined);
      const script = document.createElement("script");
      script.src = sdkUrl;
      document.head.appendChild(script);
      vi.stubGlobal("Worldpay", {
        checkout: {
          init: vi.fn((_opts: unknown, cb: (err: null, checkout: unknown) => void) =>
            cb(null, {
              generateSessionState: (gcb: (err: null, state: string) => void) => gcb(null, "session"),
              clear: vi.fn(),
            }),
          ),
        },
      });
      bodies = [];
      vi.stubGlobal(
        "fetch",
        vi.fn(async (_url: string, init?: RequestInit) => {
          bodies.push(JSON.parse(String(init?.body)));
          return {
            ok: true,
            status: 200,
            json: async () =>
              bodies.length === 1
                ? {
                    success: false,
                    status: "requiresAction",
                    actionRequired: {
                      type: "3ds_device_data",
                      challengeUrl,
                      challengeData: { jwt: "jwt", bin: "400000", continuation: "3dsDeviceData.link.mac" },
                    },
                  }
                : { success: true },
          };
        }),
      );
      const container = document.createElement("div");
      document.body.appendChild(container);
      await worldpayPaymentAdapter.render(container, {
        success: true,
        providerAlias: "worldpay",
        methodAlias: "cards",
        integrationType: IntegrationType.HostedFields,
        javaScriptSdkUrl: sdkUrl,
        sdkConfiguration: { merchantId: "merch-1" },
      });
      vi.useFakeTimers();
      return [worldpayPaymentAdapter.submit("inv", { idempotencyKey: "key" })];
    };

    afterEach(() => {
      worldpayPaymentAdapter.teardown?.();
      vi.useRealTimers();
    });

    it("continues without a collection reference when the issuer never answers", async () => {
      const [payment] = await startPayment("https://ddc.worldpay.test/collect");
      await vi.advanceTimersByTimeAsync(9_900);
      expect(bodies).toHaveLength(1);
      await vi.advanceTimersByTimeAsync(200);

      expect((await payment).success).toBe(true);
      expect(bodies[1].metadata?.ddcCollectionReference).toBe("");
      expect(document.querySelector("#worldpay-3ds-ddc-iframe")).toBeNull();
    });

    it("continues without a collection reference when collection fails", async () => {
      const [payment] = await startPayment("https://ddc.worldpay.test/collect");
      await vi.advanceTimersByTimeAsync(0);
      window.dispatchEvent(
        new MessageEvent("message", {
          origin: "https://ddc.worldpay.test",
          data: { MessageType: "profile.completed", SessionId: "0_ignored", Status: false },
        }),
      );

      expect((await payment).success).toBe(true);
      expect(bodies[1].metadata?.ddcCollectionReference).toBe("");
    });

    it("never opens an unsafe collection URL", async () => {
      const [payment] = await startPayment("javascript:alert(1)");

      expect((await payment).success).toBe(true);
      expect(document.querySelector("#worldpay-3ds-ddc-iframe")).toBeNull();
      expect(bodies[1].metadata?.ddcCollectionReference).toBe("");
    });

    it("does not send the payment when the shopper leaves the form during collection", async () => {
      const [payment] = await startPayment("https://ddc.worldpay.test/collect");
      await vi.advanceTimersByTimeAsync(0);
      worldpayPaymentAdapter.teardown?.();

      expect((await payment).success).toBe(false);
      expect(bodies).toHaveLength(1);
    });
  });

  it("FE-02: hosted-field adapters and DirectForm forward idempotencyKey (including WorldPay 3DS suffix)", async () => {
    const capturedBodies: Array<Record<string, unknown>> = [];
    const okJsonResponse = (body: Record<string, unknown>) => ({
      ok: true,
      status: 200,
      json: async () => body,
    });

    // 1. Stripe Elements
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => {
            const handlers: Record<string, (evt: Record<string, unknown>) => void> = {};
            return {
              on: (event: string, fn: (evt: Record<string, unknown>) => void) => {
                handlers[event] = fn;
              },
              mount: () => {
                queueMicrotask(() => handlers["ready"]?.({}));
              },
              destroy: vi.fn(),
            };
          }),
        })),
        confirmPayment: vi.fn().mockResolvedValue({
          paymentIntent: { id: "pi_elements_1", status: "succeeded" },
        }),
      })),
    );

    const fetchMock = vi.fn(async (_url: string, init?: RequestInit) => {
      capturedBodies.push(JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>);
      return okJsonResponse({ success: true, invoiceId: "inv-1" });
    });
    vi.stubGlobal("fetch", fetchMock);

    const container1 = document.createElement("div");
    Object.defineProperty(container1, "getBoundingClientRect", {
      value: () => ({ width: 300, height: 100 }),
    });
    document.body.appendChild(container1);
    const origGetBCR = HTMLElement.prototype.getBoundingClientRect;
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({
      width: 300,
      height: 100,
      top: 0,
      left: 0,
      bottom: 100,
      right: 300,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });

    await stripePaymentAdapter.render(container1, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "pi_secret_1",
      sdkConfiguration: { publishableKey: "pk_test_1" },
    });
    await stripePaymentAdapter.submit("inv-1", { idempotencyKey: "pay-stripe-el-1" });
    expect(capturedBodies[capturedBodies.length - 1]?.idempotencyKey).toBe("pay-stripe-el-1");
    stripePaymentAdapter.teardown?.();

    // 2. Stripe Card Elements
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => ({
            on: vi.fn(),
            mount: vi.fn(),
            destroy: vi.fn(),
          })),
        })),
        confirmCardPayment: vi.fn().mockResolvedValue({
          paymentIntent: { id: "pi_card_1", status: "succeeded" },
        }),
      })),
    );
    const container2 = document.createElement("div");
    document.body.appendChild(container2);
    await stripeCardElementsAdapter.render(container2, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards-hosted",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "pi_secret_2",
      sdkConfiguration: { publishableKey: "pk_test_2" },
    });
    const cardholderInput = container2.querySelector<HTMLInputElement>("#stripe-cardholder-name");
    if (cardholderInput) cardholderInput.value = "Jane Doe";
    await stripeCardElementsAdapter.submit("inv-2", { idempotencyKey: "pay-stripe-card-2" });
    expect(capturedBodies[capturedBodies.length - 1]?.idempotencyKey).toBe("pay-stripe-card-2");
    stripeCardElementsAdapter.teardown?.();

    // 3. Braintree
    const btSdkUrl = "https://js.braintreegateway.com/web/3.136.0/js/client.min.js";
    const btScript = document.createElement("script");
    btScript.src = btSdkUrl;
    document.head.appendChild(btScript);
    vi.stubGlobal("braintree", {
      client: { create: vi.fn().mockResolvedValue({ teardown: vi.fn() }) },
      hostedFields: {
        create: vi.fn().mockResolvedValue({
          on: vi.fn(),
          getState: () => ({ fields: { number: { isValid: true } } }),
          tokenize: vi.fn().mockResolvedValue({ nonce: "bt-nonce-1" }),
          teardown: vi.fn(),
        }),
      },
    });
    const container3 = document.createElement("div");
    document.body.appendChild(container3);
    await braintreePaymentAdapter.render(container3, {
      success: true,
      providerAlias: "braintree",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
      clientToken: "bt-tok",
      javaScriptSdkUrl: btSdkUrl,
      sdkConfiguration: { threeDSecureEnabled: false },
    });
    await braintreePaymentAdapter.submit("inv-3", { idempotencyKey: "pay-bt-3" });
    expect(capturedBodies[capturedBodies.length - 1]?.idempotencyKey).toBe("pay-bt-3");
    await braintreePaymentAdapter.teardown?.();

    // 4. WorldPay (initial + 3DS device data + 3DS challenge)
    vi.spyOn(HTMLFormElement.prototype, "submit").mockImplementation(() => undefined);
    const wpSdkUrl = "https://try.access.worldpay.com/access-checkout/v2/checkout.js";
    const wpScript = document.createElement("script");
    wpScript.src = wpSdkUrl;
    document.head.appendChild(wpScript);
    vi.stubGlobal("Worldpay", {
      checkout: {
        init: vi.fn((_opts: unknown, cb: (err: null, checkout: unknown) => void) => {
          cb(null, {
            generateSessionState: (gcb: (err: null, state: string) => void) => gcb(null, "wp-session-1"),
            clear: vi.fn(),
          });
        }),
      },
    });
    let wpCall = 0;
    vi.stubGlobal(
      "fetch",
      vi.fn(async (_url: string, init?: RequestInit) => {
        wpCall++;
        capturedBodies.push(JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>);
        if (wpCall === 1) {
          return okJsonResponse({
            success: false,
            status: "requiresAction",
            actionRequired: {
              type: "3ds_device_data",
              challengeUrl: "https://ddc.worldpay.test/collect",
              challengeData: { jwt: "ddc-jwt", bin: "400000", continuation: "3dsDeviceData.link.mac" },
            },
          });
        }
        if (wpCall === 2) {
          return okJsonResponse({
            success: false,
            status: "requiresAction",
            actionRequired: {
              type: "3ds_challenge",
              challengeUrl: "https://challenge.worldpay.test/3ds",
              challengeData: { jwt: "jwt-token", reference: "ref-123", continuation: "3dsChallenges.link.mac" },
            },
          });
        }
        return okJsonResponse({ success: true, invoiceId: "inv-4" });
      }),
    );

    const container4 = document.createElement("div");
    document.body.appendChild(container4);
    await worldpayPaymentAdapter.render(container4, {
      success: true,
      providerAlias: "worldpay",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
      javaScriptSdkUrl: wpSdkUrl,
      sdkConfiguration: { merchantId: "merch-1" },
    });
    const wpSubmitPromise = worldpayPaymentAdapter.submit("inv-4", { idempotencyKey: "pay-wp-4" });
    await new Promise((r) => setTimeout(r, 10));
    const ddcForm = document.querySelector<HTMLFormElement>("#worldpay-3ds-ddc-form");
    expect(ddcForm?.action).toBe("https://ddc.worldpay.test/collect");
    expect(ddcForm?.querySelector<HTMLInputElement>("[name=Bin]")?.value).toBe("400000");
    expect(ddcForm?.querySelector<HTMLInputElement>("[name=JWT]")?.value).toBe("ddc-jwt");
    const profileCompleted = JSON.stringify({ MessageType: "profile.completed", SessionId: "0_session", Status: true });
    window.dispatchEvent(new MessageEvent("message", { origin: "https://evil.test", data: profileCompleted }));
    await new Promise((r) => setTimeout(r, 10));
    expect(wpCall).toBe(1);
    window.dispatchEvent(new MessageEvent("message", { origin: "https://ddc.worldpay.test", data: profileCompleted }));
    await new Promise((r) => setTimeout(r, 10));
    expect(document.querySelector("#worldpay-3ds-ddc-iframe")).toBeNull();
    const threeDsIframe = document.querySelector<HTMLIFrameElement>("#worldpay-3ds-iframe");
    window.dispatchEvent(
      new MessageEvent("message", {
        origin: "https://challenge.worldpay.test",
        source: threeDsIframe?.contentWindow ?? null,
        data: { type: "3ds-challenge-complete" },
      }),
    );
    const wpResult = await wpSubmitPromise;
    expect(wpResult.success).toBe(true);
    const [wpFirst, wpDevice, wpChallenge] = capturedBodies.slice(-3);
    expect(wpFirst.idempotencyKey).toBe("pay-wp-4");
    expect(wpFirst.metadata).not.toHaveProperty("threeDSContinuation");
    expect(wpDevice.idempotencyKey).toBe("pay-wp-4-3ds-device");
    expect(wpDevice.metadata).toMatchObject({
      threeDSContinuation: "3dsDeviceData.link.mac",
      ddcCollectionReference: "0_session",
    });
    expect(wpChallenge.idempotencyKey).toBe("pay-wp-4-3ds");
    expect(wpChallenge.metadata).toMatchObject({ threeDSContinuation: "3dsChallenges.link.mac" });
    worldpayPaymentAdapter.teardown?.();

    // 5. DirectForm via PaymentHost
    const directSpy = vi.spyOn(checkoutApi, "processDirectPayment").mockResolvedValue({ success: true });
    const directContainer = document.createElement("div");
    directContainer.id = "direct-form-container";
    document.body.appendChild(directContainer);
    const host = new PaymentHost();
    const customer = host.getCustomerContext();
    host.setCallbacks({
      getVaultSettings: () => ({ savePaymentMethod: false, setAsDefaultMethod: false }),
      getCustomerContext: () => ({ ...customer, quoteTotal: 112 }),
    });
    await host.handlePaymentFlow({
      success: true,
      providerAlias: "manual",
      methodAlias: "purchaseorder",
      integrationType: IntegrationType.DirectForm,
      formFields: [],
    });
    await host.submitPayment("inv-5", { idempotencyKey: "pay-direct-5" });
    expect(directSpy).toHaveBeenCalledWith(
      expect.objectContaining({
        idempotencyKey: "pay-direct-5",
        quoteTotalShown: 112,
      }),
    );

    HTMLElement.prototype.getBoundingClientRect = origGetBCR;
  });

  it("FE-03: Stripe Elements, Stripe Card Elements, Stripe Express, and PayPal handle HTTP 502 HTML and 400 ProblemDetails cleanly", async () => {
    const html502Response = () => ({
      ok: false,
      status: 502,
      json: async () => {
        throw new SyntaxError("Unexpected token < in JSON");
      },
    });
    const problem400Response = () => ({
      ok: false,
      status: 400,
      json: async () => ({ title: "Bad Request", status: 400 }),
    });

    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({
      width: 300,
      height: 100,
      top: 0,
      left: 0,
      bottom: 100,
      right: 300,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });

    // 1. Stripe Elements: 502 HTML (unconfirmed intent) + 400 ProblemDetails
    let stripeStatus = "requires_confirmation";
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => {
            const handlers: Record<string, (evt: Record<string, unknown>) => void> = {};
            return {
              on: (event: string, fn: (evt: Record<string, unknown>) => void) => {
                handlers[event] = fn;
              },
              mount: () => queueMicrotask(() => handlers["ready"]?.({})),
              destroy: vi.fn(),
            };
          }),
        })),
        confirmPayment: vi.fn(async () => ({
          paymentIntent: { id: "pi_err_1", status: stripeStatus },
        })),
      })),
    );
    const c1 = document.createElement("div");
    document.body.appendChild(c1);
    await stripePaymentAdapter.render(c1, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "sec_1",
      sdkConfiguration: { publishableKey: "pk_1" },
    });

    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(html502Response()));
    const stripe502 = await stripePaymentAdapter.submit("inv-502");
    expect(stripe502.success).toBe(false);
    expect(stripe502.errorMessage).toContain("502");

    stripeStatus = "succeeded";
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(problem400Response()));
    const stripe400 = await stripePaymentAdapter.submit("inv-400");
    expect(stripe400.success).toBe(false);
    expect(stripe400.errorMessage).toBe("Bad Request");
    stripePaymentAdapter.teardown?.();

    // 2. Stripe Card Elements: 502 HTML (unconfirmed intent), 400 ProblemDetails, and processing redirect
    let cardStatus = "requires_confirmation";
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => ({ on: vi.fn(), mount: vi.fn(), destroy: vi.fn() })),
        })),
        confirmCardPayment: vi.fn(async () => ({
          paymentIntent: { id: "pi_card_err", status: cardStatus },
        })),
      })),
    );
    const c2 = document.createElement("div");
    document.body.appendChild(c2);
    await stripeCardElementsAdapter.render(c2, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards-hosted",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "sec_2",
      sdkConfiguration: { publishableKey: "pk_2" },
    });
    const holder = c2.querySelector<HTMLInputElement>("#stripe-cardholder-name");
    if (holder) holder.value = "Jane Doe";

    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(html502Response()));
    const card502 = await stripeCardElementsAdapter.submit("inv-c502");
    expect(card502.success).toBe(false);
    expect(card502.errorMessage).toContain("502");

    cardStatus = "succeeded";
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(problem400Response()));
    const card400 = await stripeCardElementsAdapter.submit("inv-c400");
    expect(card400.success).toBe(false);
    expect(card400.errorMessage).toBe("Bad Request");

    cardStatus = "processing";
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(problem400Response()));
    const cardProcessing = await stripeCardElementsAdapter.submit("inv-cproc");
    expect(cardProcessing.success).toBe(true);
    expect(cardProcessing.status).toBe("pending");
    expect(cardProcessing.redirectUrl).toContain("/checkout/return?invoiceId=inv-cproc");
    stripeCardElementsAdapter.teardown?.();

    // 3. Stripe Express: 502 HTML + 400 ProblemDetails on express-payment-intent
    const expressHandlers: Record<string, (evt: Record<string, unknown>) => Promise<void> | void> = {};
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          update: vi.fn(),
          submit: vi.fn().mockResolvedValue({}),
          create: vi.fn(() => ({
            on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
              expressHandlers[name] = fn;
            },
            mount: vi.fn(),
            destroy: vi.fn(),
          })),
        })),
        confirmPayment: vi.fn(),
      })),
    );
    const expressHost: ExpressHostApi = {
      isProcessing: false,
      error: null,
      config: null,
      quoteExpressCheckout: vi.fn(),
      processExpressCheckout: vi.fn(),
    };
    const expressMethod: ExpressCheckoutMethodDto = {
      providerAlias: "stripe",
      methodAlias: "applepay",
      displayName: "Apple Pay",
      methodType: "ApplePay",
      sdkConfig: { publishableKey: "pk_exp" },
    };
    const expressConfig: ExpressCheckoutConfigDto = {
      methods: [expressMethod],
      amount: 25,
      subTotal: 25,
      shipping: 0,
      tax: 0,
      currency: "USD",
      country: "US",
      decimalPlaces: 2,
    };
    const c3 = document.createElement("div");
    document.body.appendChild(c3);
    await stripeExpressAdapter.render(c3, expressMethod, expressConfig, expressHost);

    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(html502Response()));
    await expressHandlers["confirm"]?.({
      billingDetails: { email: "a@b.com", name: "Jane" },
      paymentFailed: vi.fn(),
    });
    expect(expressHost.error).toContain("502");
    expect(expressHost.isProcessing).toBe(false);

    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(problem400Response()));
    await expressHandlers["confirm"]?.({
      billingDetails: { email: "a@b.com", name: "Jane" },
      paymentFailed: vi.fn(),
    });
    expect(expressHost.error).toBe("Bad Request");
    await stripeExpressAdapter.teardownAll?.();

    // 4. PayPal standard onApprove: 502 HTML + 400 ProblemDetails + network rejection (no uncaught throw)
    let capturedPaypalCfg: Record<string, unknown> = {};
    vi.stubGlobal("paypal", {
      FUNDING: { PAYPAL: "paypal", PAYLATER: "paylater" },
      Buttons: vi.fn((cfg: Record<string, unknown>) => {
        capturedPaypalCfg = cfg;
        return { render: vi.fn().mockResolvedValue(undefined), close: vi.fn().mockResolvedValue(undefined) };
      }),
    });
    const c4 = document.createElement("div");
    document.body.appendChild(c4);
    await paypalUnifiedAdapter.render(c4, {
      success: true,
      invoiceId: "inv-pp",
      sessionId: "sess-pp",
      providerAlias: "paypal",
      methodAlias: "paypal",
      integrationType: IntegrationType.Widget,
    });
    const onApprove = capturedPaypalCfg.onApprove as (data: { orderID?: string }) => Promise<{
      success: boolean;
      errorMessage?: string;
    }>;

    const paypalErrors = (): string => c4.querySelector("#paypal-errors")?.textContent?.trim() ?? "";
    const assign = vi.fn();
    const endExternalSubmit = vi.fn();
    vi.stubGlobal("MerchelloPayment", { beginExternalSubmit: () => true, endExternalSubmit, safeRedirect: assign });

    // PayPal may have taken the money: the return page finds out, and the page stays locked until then
    for (const answer of [vi.fn().mockResolvedValue(html502Response()), vi.fn().mockRejectedValue(new Error("Network offline"))]) {
      assign.mockClear();
      vi.stubGlobal("fetch", answer);
      expect((await onApprove({ orderID: "PP-1" })).success).toBe(false);
      expect(assign.mock.calls[0]?.[0]).toBe("/checkout/return?invoiceId=inv-pp&provider=paypal");
      expect(paypalErrors()).toBe("");
      expect(endExternalSubmit).not.toHaveBeenCalled();
    }

    assign.mockClear();
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(problem400Response()));
    const pp400 = await onApprove({ orderID: "PP-2" });
    expect(pp400.success).toBe(false);
    expect(pp400.errorMessage).toBe("Bad Request");
    expect(paypalErrors()).toBe("Bad Request");
    expect(assign).not.toHaveBeenCalled();
    expect(endExternalSubmit).toHaveBeenCalledTimes(1);
    await paypalUnifiedAdapter.teardown?.();
  });

  it("FE-02: Stripe Payment Element redirects to /checkout/return on transport/5xx failure after succeeded or requires_capture, and recovers already-confirmed error.payment_intent on retry", async () => {
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({
      width: 300,
      height: 100,
      top: 0,
      left: 0,
      bottom: 100,
      right: 300,
      x: 0,
      y: 0,
      toJSON: () => ({}),
    });

    const confirmPaymentMock = vi.fn();
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => {
            const handlers: Record<string, (evt: Record<string, unknown>) => void> = {};
            return {
              on: (event: string, fn: (evt: Record<string, unknown>) => void) => {
                handlers[event] = fn;
              },
              mount: () => queueMicrotask(() => handlers["ready"]?.({})),
              destroy: vi.fn(),
            };
          }),
        })),
        confirmPayment: confirmPaymentMock,
      })),
    );

    const container = document.createElement("div");
    document.body.appendChild(container);
    await stripePaymentAdapter.render(container, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "pi_sec_fe02",
      sdkConfiguration: { publishableKey: "pk_test_fe02" },
    });

    // 1. Succeeded PaymentIntent + network error on /process-payment -> pending return redirect
    confirmPaymentMock.mockResolvedValueOnce({
      paymentIntent: { id: "pi_fe02_net", status: "succeeded" },
    });
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new Error("Network timeout")));
    const netResult = await stripePaymentAdapter.submit("inv-fe02-net");
    expect(netResult.success).toBe(true);
    expect(netResult.status).toBe("pending");
    expect(netResult.redirectUrl).toBe("/checkout/return?invoiceId=inv-fe02-net&provider=stripe");

    // 2. requires_capture PaymentIntent + HTTP 502 HTML -> pending return redirect
    confirmPaymentMock.mockResolvedValueOnce({
      paymentIntent: { id: "pi_fe02_502", status: "requires_capture" },
    });
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({
        ok: false,
        status: 502,
        json: async () => {
          throw new SyntaxError("Unexpected token <");
        },
      }),
    );
    const serverErrResult = await stripePaymentAdapter.submit("inv-fe02-502");
    expect(serverErrResult.success).toBe(true);
    expect(serverErrResult.status).toBe("pending");
    expect(serverErrResult.redirectUrl).toBe("/checkout/return?invoiceId=inv-fe02-502&provider=stripe");

    // 3. Retry where confirmPayment returns payment_intent_unexpected_state with already-succeeded payment_intent
    confirmPaymentMock.mockResolvedValueOnce({
      error: {
        code: "payment_intent_unexpected_state",
        message: "You cannot confirm this PaymentIntent because it has already succeeded.",
        payment_intent: { id: "pi_fe02_retry", status: "succeeded" },
      },
    });
    const processFetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        invoiceId: "inv-fe02-retry",
        redirectUrl: "/checkout/confirmation/inv-fe02-retry",
      }),
    });
    vi.stubGlobal("fetch", processFetchMock);
    const retryResult = await stripePaymentAdapter.submit("inv-fe02-retry");
    expect(retryResult.success).toBe(true);
    expect(retryResult.redirectUrl).toBe("/checkout/confirmation/inv-fe02-retry");
    expect(processFetchMock).toHaveBeenCalledOnce();
    const sentBody = JSON.parse(String(processFetchMock.mock.calls[0]?.[1]?.body ?? "{}")) as Record<string, unknown>;
    expect(sentBody.paymentMethodToken).toBe("pi_fe02_retry");
    expect(sentBody.transactionId).toBe("pi_fe02_retry");

    // 4. Genuine card decline (status requires_payment_method) still fails without posting /process-payment
    confirmPaymentMock.mockResolvedValueOnce({
      error: {
        code: "card_declined",
        message: "Your card was declined.",
        payment_intent: { id: "pi_fe02_declined", status: "requires_payment_method" },
      },
    });
    const declinedFetchMock = vi.fn();
    vi.stubGlobal("fetch", declinedFetchMock);
    const declinedResult = await stripePaymentAdapter.submit("inv-fe02-dec");
    expect(declinedResult.success).toBe(false);
    expect(declinedResult.errorMessage).toBe("Your card was declined.");
    expect(declinedFetchMock).not.toHaveBeenCalled();

    stripePaymentAdapter.teardown?.();
  });

  it("FE-02: Stripe Card Elements redirects to /checkout/return on transport/5xx failure after succeeded and recovers already-confirmed error.payment_intent on retry", async () => {
    const confirmCardPaymentMock = vi.fn();
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => ({ on: vi.fn(), mount: vi.fn(), destroy: vi.fn() })),
        })),
        confirmCardPayment: confirmCardPaymentMock,
      })),
    );

    const container = document.createElement("div");
    document.body.appendChild(container);
    await stripeCardElementsAdapter.render(container, {
      success: true,
      providerAlias: "stripe",
      methodAlias: "cards-hosted",
      integrationType: IntegrationType.HostedFields,
      clientSecret: "pi_card_sec_fe02",
      sdkConfiguration: { publishableKey: "pk_test_card_fe02" },
    });
    const holder = container.querySelector<HTMLInputElement>("#stripe-cardholder-name");
    if (holder) holder.value = "Jane Doe";

    // 1. Succeeded PaymentIntent + 503 error on /process-payment -> pending return redirect
    confirmCardPaymentMock.mockResolvedValueOnce({
      paymentIntent: { id: "pi_card_fe02_503", status: "succeeded" },
    });
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({
        ok: false,
        status: 503,
        json: async () => ({ title: "Service Unavailable" }),
      }),
    );
    const serverErrResult = await stripeCardElementsAdapter.submit("inv-card-503");
    expect(serverErrResult.success).toBe(true);
    expect(serverErrResult.status).toBe("pending");
    expect(serverErrResult.redirectUrl).toBe("/checkout/return?invoiceId=inv-card-503&provider=stripe");

    // 2. Succeeded PaymentIntent + thrown fetch timeout -> pending return redirect
    confirmCardPaymentMock.mockResolvedValueOnce({
      paymentIntent: { id: "pi_card_fe02_timeout", status: "requires_capture" },
    });
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new DOMException("Request timed out", "TimeoutError")));
    const timeoutResult = await stripeCardElementsAdapter.submit("inv-card-timeout");
    expect(timeoutResult.success).toBe(true);
    expect(timeoutResult.status).toBe("pending");
    expect(timeoutResult.redirectUrl).toBe("/checkout/return?invoiceId=inv-card-timeout&provider=stripe");

    // 3. Retry where confirmCardPayment errors with already-succeeded payment_intent -> posts /process-payment directly
    confirmCardPaymentMock.mockResolvedValueOnce({
      error: {
        code: "payment_intent_unexpected_state",
        message: "Already succeeded",
        payment_intent: { id: "pi_card_fe02_retry", status: "requires_capture" },
      },
    });
    const processFetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        invoiceId: "inv-card-retry",
        redirectUrl: "/checkout/confirmation/inv-card-retry",
      }),
    });
    vi.stubGlobal("fetch", processFetchMock);
    const retryResult = await stripeCardElementsAdapter.submit("inv-card-retry");
    expect(retryResult.success).toBe(true);
    expect(retryResult.redirectUrl).toBe("/checkout/confirmation/inv-card-retry");
    expect(processFetchMock).toHaveBeenCalledOnce();
    const sentBody = JSON.parse(String(processFetchMock.mock.calls[0]?.[1]?.body ?? "{}")) as Record<string, unknown>;
    expect(sentBody.paymentMethodToken).toBe("pi_card_fe02_retry");
    expect(sentBody.transactionId).toBe("pi_card_fe02_retry");

    stripeCardElementsAdapter.teardown?.();
  });

  it("Stripe Express registers only non-redirect wallets (no dead amazonpay/paypal/klarna aliases)", () => {
    expect(window.MerchelloExpressAdapters?.["stripe"]).toBe(stripeExpressAdapter);
    expect(window.MerchelloExpressAdapters?.["stripe:applepay"]).toBe(stripeExpressAdapter);
    expect(window.MerchelloExpressAdapters?.["stripe:googlepay"]).toBe(stripeExpressAdapter);
    expect(window.MerchelloExpressAdapters?.["stripe:link"]).toBe(stripeExpressAdapter);
    expect(window.MerchelloExpressAdapters?.["stripe:amazonpay"]).toBeUndefined();
    expect(window.MerchelloExpressAdapters?.["stripe:paypal"]).toBeUndefined();
    expect(window.MerchelloExpressAdapters?.["stripe:klarna"]).toBeUndefined();
  });

  it("PayPal tells the shopper why the server made no order, in the words of the checkout", async () => {
    let buttons: Record<string, unknown> = {};
    vi.stubGlobal("paypal", {
      FUNDING: { PAYPAL: "paypal", PAYLATER: "paylater" },
      Buttons: vi.fn((config: Record<string, unknown>) => {
        buttons = config;
        return { render: vi.fn().mockResolvedValue(undefined), close: vi.fn().mockResolvedValue(undefined) };
      }),
    });
    const refusal = { success: false, errorMessage: "Your order total is now $112.00.", errorMessageKey: "checkout.totalChangedPayAgain", formattedTotal: "$112.00" };
    vi.stubGlobal("fetch", vi.fn(async () => new Response(JSON.stringify(refusal), { status: 200, headers: { "Content-Type": "application/json" } })));
    const describe = vi.fn().mockResolvedValue("Gesamtbetrag jetzt $112.00");
    window.MerchelloPayment = { describeWidgetRefusal: describe } as never;
    await paypalUnifiedAdapter.render(document.body.appendChild(document.createElement("div")), {
      success: true, providerAlias: "paypal", methodAlias: "paypal", integrationType: IntegrationType.Widget,
    });

    await expect((buttons.createOrder as () => Promise<string>)()).rejects.toThrow("Gesamtbetrag jetzt $112.00");

    expect(describe).toHaveBeenCalledWith(expect.objectContaining(refusal));
    await paypalUnifiedAdapter.teardown?.();
    delete window.MerchelloPayment;
  });

  it("PayPal adapter omits style.label for Pay Later in both standard and express flows while keeping label for PayPal", async () => {
    const capturedConfigs: Record<string, unknown>[] = [];
    vi.stubGlobal("paypal", {
      FUNDING: { PAYPAL: "paypal", PAYLATER: "paylater" },
      Buttons: vi.fn((cfg: Record<string, unknown>) => {
        capturedConfigs.push(cfg);
        return {
          isEligible: () => true,
          render: vi.fn().mockResolvedValue(undefined),
          close: vi.fn().mockResolvedValue(undefined),
        };
      }),
    });

    // 1. Standard Pay Later button omits style.label
    const standardPayLaterContainer = document.createElement("div");
    document.body.appendChild(standardPayLaterContainer);
    await paypalUnifiedAdapter.render(standardPayLaterContainer, {
      success: true,
      providerAlias: "paypal",
      methodAlias: "paylater",
      integrationType: IntegrationType.Widget,
      sessionId: "ORD-STD-PL",
      sdkConfiguration: { orderId: "ORD-STD-PL" },
    });
    const standardPayLaterStyle = (capturedConfigs[0]?.style ?? {}) as Record<string, unknown>;
    expect(capturedConfigs[0]?.fundingSource).toBe("paylater");
    expect(standardPayLaterStyle.color).toBe("blue");
    expect("label" in standardPayLaterStyle).toBe(false);

    // 2. Standard PayPal button keeps style.label = "paypal"
    const standardPayPalContainer = document.createElement("div");
    document.body.appendChild(standardPayPalContainer);
    await paypalUnifiedAdapter.render(standardPayPalContainer, {
      success: true,
      providerAlias: "paypal",
      methodAlias: "paypal",
      integrationType: IntegrationType.Widget,
      sessionId: "ORD-STD-PP",
      sdkConfiguration: { orderId: "ORD-STD-PP" },
    });
    const standardPayPalStyle = (capturedConfigs[1]?.style ?? {}) as Record<string, unknown>;
    expect(capturedConfigs[1]?.fundingSource).toBe("paypal");
    expect(standardPayPalStyle.label).toBe("paypal");

    // 3. Express Pay Later button omits style.label and Express PayPal button keeps style.label = "paypal"
    const host: ExpressHostApi = {
      isProcessing: false,
      error: null,
      config: null,
      quoteExpressCheckout: vi.fn(),
      processExpressCheckout: vi.fn().mockResolvedValue({ success: true }),
    };
    const payLaterMethod: ExpressCheckoutMethodDto = {
      providerAlias: "paypal",
      methodAlias: "paylater",
      displayName: "Pay Later",
      methodType: "bnpl",
    };
    const paypalMethod: ExpressCheckoutMethodDto = {
      providerAlias: "paypal",
      methodAlias: "paypal",
      displayName: "PayPal",
      methodType: "paypal",
    };
    const expressConfig: ExpressCheckoutConfigDto = {
      methods: [payLaterMethod, paypalMethod],
      amount: 50,
      subTotal: 45,
      shipping: 5,
      tax: 0,
      currency: "GBP",
      countryCode: "GB",
      decimalPlaces: 2,
    };

    const expressPayLaterContainer = document.createElement("div");
    document.body.appendChild(expressPayLaterContainer);
    await paypalUnifiedAdapter.render(expressPayLaterContainer, expressConfig, {
      isExpress: true,
      method: payLaterMethod,
      checkout: host,
    });
    const expressPayLaterStyle = (capturedConfigs[2]?.style ?? {}) as Record<string, unknown>;
    expect(capturedConfigs[2]?.fundingSource).toBe("paylater");
    expect("label" in expressPayLaterStyle).toBe(false);

    const expressPayPalContainer = document.createElement("div");
    document.body.appendChild(expressPayPalContainer);
    await paypalUnifiedAdapter.render(expressPayPalContainer, expressConfig, {
      isExpress: true,
      method: paypalMethod,
      checkout: host,
    });
    const expressPayPalStyle = (capturedConfigs[3]?.style ?? {}) as Record<string, unknown>;
    expect(capturedConfigs[3]?.fundingSource).toBe("paypal");
    expect(expressPayPalStyle.label).toBe("paypal");

    // 4. Express shipping callbacks support lowercase orderId and pass PayPal native rejection error codes
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({
        success: false,
        isShippable: false,
        errorCode: "INVALID_SHIPPING_ADDRESS",
        errorMessage: "Cannot ship here",
      }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const rejectAddr = vi.fn().mockResolvedValue(undefined);
    const onShippingAddressChange = capturedConfigs[3]?.onShippingAddressChange as (
      data: Record<string, unknown>,
      actions: { reject(err?: string): Promise<void> },
    ) => Promise<void>;
    await onShippingAddressChange(
      {
        orderId: "PP-LOWERCASE-ORDER",
        shippingAddress: { countryCode: "AQ", city: "McMurdo" },
        errors: { ADDRESS_ERROR: "ADDRESS_ERROR_TOKEN" },
      },
      { reject: rejectAddr },
    );
    expect(rejectAddr).toHaveBeenCalledWith("ADDRESS_ERROR_TOKEN");
    const sentPatchBody = JSON.parse(String(fetchMock.mock.calls[0]?.[1]?.body ?? "{}")) as Record<string, unknown>;
    expect(sentPatchBody.orderId).toBe("PP-LOWERCASE-ORDER");

    const rejectOpt = vi.fn().mockResolvedValue(undefined);
    const onShippingOptionsChange = capturedConfigs[3]?.onShippingOptionsChange as (
      data: Record<string, unknown>,
      actions: { reject(err?: string): Promise<void> },
    ) => Promise<void>;
    await onShippingOptionsChange(
      {
        orderId: "PP-LOWERCASE-ORDER",
        selectedShippingOption: { id: "so:unavailable" },
        errors: { METHOD_UNAVAILABLE: "METHOD_UNAVAILABLE_TOKEN" },
      },
      { reject: rejectOpt },
    );
    expect(rejectOpt).toHaveBeenCalledWith("METHOD_UNAVAILABLE_TOKEN");

    await paypalUnifiedAdapter.teardown?.();
    await paypalUnifiedAdapter.teardownAll?.();
  });

  it("Stripe Express sorts selected shipping rate first, handles multi-warehouse quotes, aligns buttonHeight to 44, and resets cleanly on cancel", async () => {
    const handlers: Record<string, (evt: Record<string, unknown>) => Promise<void> | void> = {};
    const updateMock = vi.fn();
    let capturedCreateOptions: Record<string, unknown> = {};

    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          update: updateMock,
          submit: vi.fn().mockResolvedValue({}),
          create: vi.fn((_type: string, opts: Record<string, unknown>) => {
            capturedCreateOptions = opts;
            return {
              on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
                handlers[name] = fn;
              },
              mount: vi.fn(),
              update: vi.fn(),
              destroy: vi.fn(),
            };
          }),
        })),
        confirmPayment: vi.fn(),
      })),
    );

    const quoteMock = vi
      .fn()
      .mockResolvedValueOnce({
        success: true,
        isShippable: true,
        currencyCode: "USD",
        decimalPlaces: 2,
        subTotal: 20,
        discount: 0,
        tax: 2,
        shipping: 4.99,
        total: 26.99,
        totalMinorUnits: 2699,
        selectedSelectionKey: "so:std",
        selectedShippingOptions: { g1: "so:std" },
        shippingOptions: [
          {
            groupId: "g1",
            groupName: "US",
            selectionKey: "so:exp",
            name: "Express Shipping",
            description: "Next Day",
            amount: 12.99,
            amountMinorUnits: 1299,
            formattedAmount: "$12.99",
            isSelected: false,
          },
          {
            groupId: "g1",
            groupName: "US",
            selectionKey: "so:std",
            name: "Standard Shipping",
            description: "3-5 days",
            amount: 4.99,
            amountMinorUnits: 499,
            formattedAmount: "$4.99",
            isSelected: true,
          },
        ],
      })
      .mockResolvedValueOnce({
        success: true,
        isShippable: true,
        currencyCode: "USD",
        decimalPlaces: 2,
        subTotal: 20,
        discount: 0,
        tax: 2,
        shipping: 15,
        total: 37,
        totalMinorUnits: 3700,
        selectedSelectionKey: null,
        selectedShippingOptions: { g1: "so:w1", g2: "so:w2" },
        shippingOptions: [
          { groupId: "g1", groupName: "WH1", selectionKey: "so:w1", name: "WH1 Std", amount: 7, amountMinorUnits: 700, formattedAmount: "$7.00", isSelected: true },
          { groupId: "g2", groupName: "WH2", selectionKey: "so:w2", name: "WH2 Std", amount: 8, amountMinorUnits: 800, formattedAmount: "$8.00", isSelected: true },
        ],
      });

    const host: ExpressHostApi = {
      isProcessing: false,
      error: null,
      config: null,
      quoteExpressCheckout: quoteMock,
      processExpressCheckout: vi.fn(),
    };

    window.MerchelloExpressConfig = { buttonHeight: 44, borderRadius: 8, layout: "Auto" };
    const method: ExpressCheckoutMethodDto = {
      providerAlias: "stripe",
      methodAlias: "link",
      displayName: "Link",
      methodType: "link",
      sdkConfig: { publishableKey: "pk_test_123", buttonHeight: 48 },
    };
    const config: ExpressCheckoutConfigDto = {
      methods: [method],
      amount: 22,
      subTotal: 20,
      shipping: 0,
      tax: 2,
      currency: "USD",
      countryCode: "US",
      decimalPlaces: 2,
    };

    const container = document.createElement("div");
    document.body.appendChild(container);
    await stripeExpressAdapter.render(container, method, config, host);

    // Global express buttonHeight (44) wins over legacy sdkConfig 48 so Stripe + PayPal align identically
    expect(capturedCreateOptions.buttonHeight).toBe(44);

    // 1. Single-warehouse shippingaddresschange places the selected option FIRST for Stripe's index-0 default
    const resolveAddr1 = vi.fn();
    await handlers["shippingaddresschange"]?.({
      address: { country: "US", state: "NY", postal_code: "10001", city: "New York" },
      resolve: resolveAddr1,
      reject: vi.fn(),
    });
    const rates1 = (resolveAddr1.mock.calls[0]?.[0] as { shippingRates?: Array<{ id: string; amount: number }> })?.shippingRates;
    expect(rates1?.map((r) => r.id)).toEqual(["so:std", "so:exp"]);
    expect(rates1?.[0]?.amount).toBe(499);

    // 2. Multi-warehouse quote collapses to a single combined shipping rate
    const resolveAddr2 = vi.fn();
    await handlers["shippingaddresschange"]?.({
      address: { country: "US", state: "CA", postal_code: "90001", city: "LA" },
      resolve: resolveAddr2,
      reject: vi.fn(),
    });
    const rates2 = (resolveAddr2.mock.calls[0]?.[0] as { shippingRates?: Array<{ id: string; amount: number }> })?.shippingRates;
    expect(rates2).toHaveLength(1);
    expect(rates2?.[0]?.id).toBe("multi-warehouse-combined");
    expect(rates2?.[0]?.amount).toBe(1500);

    // 3. Cancel resets Elements amount back to original basket config amount (2200) and clears processing
    updateMock.mockClear();
    host.isProcessing = true;
    handlers["cancel"]?.({});
    expect(host.isProcessing).toBe(false);
    expect(updateMock).toHaveBeenCalledWith({ amount: 2200 });

    await stripeExpressAdapter.teardownAll?.();
  });
});
