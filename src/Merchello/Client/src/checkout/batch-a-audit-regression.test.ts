import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import stripeExpressAdapter from "./adapters/stripe-express-adapter.js";
import paypalUnifiedAdapter from "./adapters/paypal-unified-adapter.js";
import worldpayExpressAdapter from "./adapters/worldpay-express-adapter.js";
import "./components/merchello-checkout.js";
import "./components/merchello-payment-section.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import type { MerchelloPaymentSectionElement } from "./components/merchello-payment-section.js";
import type {
  CheckoutInitialPayload,
  CheckoutStateDto,
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
} from "./types/checkout.types.js";

function createPayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-batch-a",
      lineItems: [
        {
          id: "li-1",
          sku: "SKU-1",
          name: "Standard Shirt",
          productRootName: "Standard Shirt",
          selectedOptions: [],
          quantity: 1,
          unitPrice: 40,
          lineTotal: 40,
          formattedUnitPrice: "$40.00",
          formattedLineTotal: "$40.00",
          displayUnitPrice: 40,
          displayLineTotal: 40,
          formattedDisplayUnitPrice: "$40.00",
          formattedDisplayLineTotal: "$40.00",
          displayUnitPriceWithAddons: 40,
          displayLineTotalWithAddons: 40,
          formattedDisplayUnitPriceWithAddons: "$40.00",
          formattedDisplayLineTotalWithAddons: "$40.00",
          taxRate: 0,
          isTaxable: true,
          lineItemType: 0,
        },
      ],
      subTotal: 40,
      discount: 0,
      adjustedSubTotal: 40,
      tax: 0,
      shipping: 5,
      total: 45,
      isTaxEstimated: false,
      formattedSubTotal: "$40.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$40.00",
      formattedTax: "$0.00",
      formattedShipping: "$5.00",
      formattedTotal: "$45.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 40,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 5,
      displayTotal: 45,
      formattedDisplaySubTotal: "$40.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$5.00",
      formattedDisplayTotal: "$45.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 40,
      formattedTaxInclusiveDisplaySubTotal: "$40.00",
      taxInclusiveDisplayDiscount: 0,
      formattedTaxInclusiveDisplayDiscount: "$0.00",
      appliedDiscounts: [],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [
      {
        groupId: "group-1",
        groupName: "Main Warehouse",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-1",
            name: "Standard Shirt",
            productRootName: "Standard Shirt",
            selectedOptions: [],
            quantity: 1,
            amount: 40,
            formattedAmount: "$40.00",
          },
        ],
        shippingOptions: [
          {
            id: "opt-1",
            name: "Standard Shipping",
            daysFrom: 3,
            daysTo: 5,
            isNextDay: false,
            cost: 5,
            formattedCost: "$5.00",
            deliveryDescription: "3-5 days",
            selectionKey: "so:opt-1",
            isFallbackRate: false,
            allowsDeliveryDateSelection: false,
            isDeliveryDateGuaranteed: false,
          },
        ],
        selectedShippingOptionId: "so:opt-1",
        hasFallbackRates: false,
      },
    ],
    selectedShippingOptions: { "group-1": "so:opt-1" },
    selectedDeliveryDates: {},
    shippingAddress: {
      name: "Jane Doe",
      company: "",
      addressOne: "123 Main St",
      addressTwo: "",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
      email: "jane@example.com",
      phone: "",
    },
    billingAddress: {
      name: "Jane Doe",
      company: "",
      addressOne: "123 Main St",
      addressTwo: "",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
      email: "jane@example.com",
      phone: "",
    },
    shippingSameAsBilling: true,
    email: "jane@example.com",
    acceptsMarketing: false,
    currentStep: "Information",
    hasDigitalProducts: false,
    requiresShipping: true,
    isDigitalOnly: false,
    isLoggedIn: false,
    hasActiveCodeDiscounts: false,
    billingPhoneRequired: false,
    isSimpleMode: false,
    defaultCountryCode: "US",
    defaultRegionCode: "TX",
    currencyDecimalPlaces: 2,
    paymentMethods: [
      {
        providerAlias: "stripe",
        methodAlias: "checkout",
        displayName: "Stripe Checkout",
        integrationType: IntegrationType.Redirect,
        supportsVaulting: false,
        isExpressCheckout: false,
        sortOrder: 1,
        showInCheckout: true,
      },
    ],
    savedPaymentMethods: [],
    canSavePaymentMethods: false,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
    storeName: "Audit Store",
  };
}

function createJsonResponse(body: unknown, status = 200): Response {
  const ok = status >= 200 && status < 300;
  return {
    ok,
    status,
    headers: new Headers({ "content-type": "application/json" }),
    json: async () => body,
  } as unknown as Response;
}

function createPageShowEvent(persisted: boolean): Event {
  const event = new Event("pageshow");
  Object.defineProperty(event, "persisted", { value: persisted });
  return event;
}

describe("Batch A Audit Regressions (FE-01, FE-05, FE-08)", () => {
  let engines: CheckoutEngine[];

  const createEngine = (
    payload: CheckoutInitialPayload = createPayload(),
    api: CheckoutApiClient = new CheckoutApiClient(),
    host: PaymentHost = new PaymentHost(),
  ): CheckoutEngine => {
    const engine = new CheckoutEngine(payload, api, host);
    engines.push(engine);
    return engine;
  };

  beforeEach(() => {
    document.body.innerHTML = "";
    document.head.innerHTML = "";
    engines = [];
  });

  afterEach(async () => {
    await stripeExpressAdapter.teardownAll?.();
    await paypalUnifiedAdapter.teardownAll?.();
    await worldpayExpressAdapter.teardownAll?.();
    for (const engine of engines) {
      engine.dispose();
    }
    engines = [];
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("FE-01: real Stripe Express adapter through real engine.createExpressHost() posts /api/merchello/checkout/express and handles failures cleanly", async () => {
    const handlers: Record<string, (evt: Record<string, unknown>) => Promise<void> | void> = {};
    const confirmPaymentMock = vi.fn().mockResolvedValue({
      paymentIntent: { id: "pi_real_express_1", status: "succeeded" },
    });

    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          update: vi.fn(),
          submit: vi.fn().mockResolvedValue({}),
          create: vi.fn(() => ({
            on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
              handlers[name] = fn;
            },
            mount: vi.fn(),
            destroy: vi.fn(),
          })),
        })),
        confirmPayment: confirmPaymentMock,
      })),
    );

    const assignMock = vi.fn();
    vi.spyOn(window, "location", "get").mockReturnValue({
      ...window.location,
      origin: "https://shop.example.com",
      assign: assignMock,
    } as unknown as Location);

    const postedExpressBodies: Array<Record<string, unknown>> = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/api/merchello/checkout/express/quote")) {
        return createJsonResponse({
          success: true,
          isShippable: true,
          currencyCode: "USD",
          decimalPlaces: 2,
          subTotal: 40,
          discount: 0,
          tax: 0,
          shipping: 5,
          total: 45,
          totalMinorUnits: 4500,
          selectedSelectionKey: "so:opt-1",
          selectedShippingOptions: { "group-1": "so:opt-1" },
          shippingOptions: [],
        });
      }
      if (url.endsWith("/api/merchello/checkout/express-payment-intent")) {
        return createJsonResponse({
          success: true,
          clientSecret: "pi_real_express_1_secret",
          paymentIntentId: "pi_real_express_1",
        });
      }
      if (url.endsWith("/api/merchello/checkout/express")) {
        postedExpressBodies.push(JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>);
        return createJsonResponse({
          success: true,
          invoiceId: "inv-stripe-express-1",
          redirectUrl: "/checkout/confirmation/inv-stripe-express-1",
        });
      }
      throw new Error(`Unexpected fetch URL: ${url}`);
    });
    vi.stubGlobal("fetch", fetchMock);

    const api = new CheckoutApiClient();
    const engine = createEngine(createPayload(), api, new PaymentHost());
    const realHost = engine.createExpressHost();

    const method: ExpressCheckoutMethodDto = {
      providerAlias: "stripe",
      methodAlias: "applepay",
      displayName: "Apple Pay",
      methodType: "ApplePay",
      sdkConfig: { publishableKey: "pk_test_real_host" },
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
    await stripeExpressAdapter.render(container, method, config, realHost);

    // 1. Happy path: adapter sets host.isProcessing = true, confirms Stripe PaymentIntent, and POST /express MUST reach server
    await handlers["confirm"]?.({
      expressPaymentType: "apple_pay",
      billingDetails: { email: "buyer@example.com", name: "Jane Doe" },
      shippingAddress: {
        name: "Jane Doe",
        address: {
          line1: "123 Main St",
          city: "Austin",
          state: "TX",
          postal_code: "78701",
          country: "US",
        },
      },
    });

    expect(postedExpressBodies.length).toBe(1);
    expect(postedExpressBodies[0]?.providerAlias).toBe("stripe");
    expect(postedExpressBodies[0]?.paymentToken).toBe("pi_real_express_1");
    expect(engine.state.phase).toBe("redirecting");
    expect(assignMock).toHaveBeenCalledWith("/checkout/confirmation/inv-stripe-express-1");

    // 2. Failure path: server rejects /express after confirmPayment already succeeded -> resets isProcessing and warns to contact support
    await stripeExpressAdapter.teardownAll?.();
    const engine2 = createEngine(createPayload(), new CheckoutApiClient(), new PaymentHost());
    const realHost2 = engine2.createExpressHost();
    confirmPaymentMock.mockResolvedValueOnce({
      paymentIntent: { id: "pi_real_express_fail", status: "succeeded" },
    });
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.endsWith("/api/merchello/checkout/express/quote")) {
          return createJsonResponse({
            success: true,
            isShippable: true,
            currencyCode: "USD",
            decimalPlaces: 2,
            subTotal: 40,
            discount: 0,
            tax: 0,
            shipping: 5,
            total: 45,
            totalMinorUnits: 4500,
            selectedSelectionKey: "so:opt-1",
            selectedShippingOptions: {},
            shippingOptions: [],
          });
        }
        if (url.endsWith("/api/merchello/checkout/express-payment-intent")) {
          return createJsonResponse({
            success: true,
            clientSecret: "pi_real_express_fail_secret",
            paymentIntentId: "pi_real_express_fail",
          });
        }
        if (url.endsWith("/api/merchello/checkout/express")) {
          return createJsonResponse({
            success: false,
            errorMessage: "Item out of stock.",
          });
        }
        throw new Error(`Unexpected fetch URL: ${url}`);
      }),
    );

    const container2 = document.createElement("div");
    document.body.appendChild(container2);
    await stripeExpressAdapter.render(container2, method, config, realHost2);

    await handlers["confirm"]?.({
      expressPaymentType: "apple_pay",
      billingDetails: { email: "buyer@example.com", name: "Jane Doe" },
      shippingAddress: {
        name: "Jane Doe",
        address: {
          line1: "123 Main St",
          city: "Austin",
          state: "TX",
          postal_code: "78701",
          country: "US",
        },
      },
    });

    expect(realHost2.isProcessing).toBe(false);
    expect(engine2.isBusy).toBe(false);
    expect(realHost2.error).toContain("Item out of stock.");
    expect(realHost2.error).toContain("pi_real_express_fail");
    expect(realHost2.error).toMatch(/contact support/i);
    expect(engine2.state.generalError).toContain("pi_real_express_fail");
  });

  it("FE-01: real PayPal Express adapter through real engine.createExpressHost() posts /api/merchello/checkout/express and resets isProcessing on failure", async () => {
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

    const assignMock = vi.fn();
    vi.spyOn(window, "location", "get").mockReturnValue({
      ...window.location,
      origin: "https://shop.example.com",
      assign: assignMock,
    } as unknown as Location);

    const expressCalls: Array<Record<string, unknown>> = [];
    let shouldSucceed = true;
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.endsWith("/api/merchello/checkout/express")) {
          expressCalls.push(JSON.parse(String(init?.body ?? "{}")) as Record<string, unknown>);
          return createJsonResponse(
            shouldSucceed
              ? {
                  success: true,
                  invoiceId: "inv-pp-exp-1",
                  redirectUrl: "/checkout/confirmation/inv-pp-exp-1",
                }
              : {
                  success: false,
                  errorMessage: "PayPal capture declined.",
                },
          );
        }
        throw new Error(`Unexpected fetch URL: ${url}`);
      }),
    );

    const method: ExpressCheckoutMethodDto = {
      providerAlias: "paypal",
      methodAlias: "paypal",
      displayName: "PayPal",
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

    // 1. Success path through real createExpressHost()
    const engine1 = createEngine(createPayload(), new CheckoutApiClient(), new PaymentHost());
    const host1 = engine1.createExpressHost();
    const container1 = document.createElement("div");
    document.body.appendChild(container1);
    await paypalUnifiedAdapter.render(container1, config, { isExpress: true, method, checkout: host1 });

    const onApprove1 = capturedButtonConfig.onApprove as (
      data: { orderID?: string; payerID?: string },
      actions: { order: { get(): Promise<Record<string, unknown>> } },
    ) => Promise<void>;

    await onApprove1(
      { orderID: "PP-REAL-1", payerID: "PAYER-1" },
      {
        order: {
          get: async () => ({
            payer: { email_address: "pp@example.com", name: { given_name: "Pat", surname: "Buyer" } },
            purchase_units: [
              {
                shipping: {
                  name: { full_name: "Pat Buyer" },
                  address: {
                    address_line_1: "1 Main St",
                    admin_area_2: "Austin",
                    admin_area_1: "TX",
                    postal_code: "78701",
                    country_code: "US",
                  },
                },
              },
            ],
          }),
        },
      },
    );

    expect(expressCalls.length).toBe(1);
    expect(expressCalls[0]?.providerAlias).toBe("paypal");
    expect(expressCalls[0]?.paymentToken).toBe("PP-REAL-1");
    expect(assignMock).toHaveBeenCalledWith("/checkout/confirmation/inv-pp-exp-1");

    // 2. Failure path resets isProcessing and displays error
    await paypalUnifiedAdapter.teardownAll?.();
    shouldSucceed = false;
    const engine2 = createEngine(createPayload(), new CheckoutApiClient(), new PaymentHost());
    const host2 = engine2.createExpressHost();
    const container2 = document.createElement("div");
    document.body.appendChild(container2);
    await paypalUnifiedAdapter.render(container2, config, { isExpress: true, method, checkout: host2 });

    const onApprove2 = capturedButtonConfig.onApprove as (
      data: { orderID?: string; payerID?: string },
      actions: { order: { get(): Promise<Record<string, unknown>> } },
    ) => Promise<void>;

    await onApprove2(
      { orderID: "PP-REAL-FAIL", payerID: "PAYER-2" },
      {
        order: {
          get: async () => ({
            payer: { email_address: "pp@example.com" },
            purchase_units: [],
          }),
        },
      },
    );

    expect(expressCalls.length).toBe(2);
    expect(host2.isProcessing).toBe(false);
    expect(engine2.isBusy).toBe(false);
    expect(host2.error).toBe("PayPal capture declined.");
    expect(engine2.state.generalError).toBe("PayPal capture declined.");
  });

  it("FE-01: WorldPay Apple Pay (deferRedirect) through real engine.createExpressHost() resets isProcessing and reports error on /express failure", async () => {
    const completePaymentMock = vi.fn();
    let capturedSession: {
      onpaymentauthorized: ((event: { payment: unknown }) => Promise<void> | void) | null;
      begin: () => void;
      completePayment: (status: number) => void;
    } | null = null;

    class MockApplePaySession {
      public static readonly STATUS_SUCCESS = 0;
      public static readonly STATUS_FAILURE = 1;
      public static canMakePayments(): boolean {
        return true;
      }
      public onvalidatemerchant: ((event: { validationURL: string }) => void) | null = null;
      public onshippingcontactselected: ((event: unknown) => void) | null = null;
      public onshippingmethodselected: ((event: unknown) => void) | null = null;
      public onpaymentauthorized: ((event: { payment: unknown }) => Promise<void> | void) | null = null;
      public oncancel: (() => void) | null = null;
      public completeMerchantValidation(): void {}
      public completeShippingContactSelection(): void {}
      public completeShippingMethodSelection(): void {}
      public completePayment(status: number): void {
        completePaymentMock(status);
      }
      public abort(): void {}
      public begin(): void {
        capturedSession = this;
      }
    }

    vi.stubGlobal("ApplePaySession", MockApplePaySession);
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(createJsonResponse({ success: false, errorMessage: "WorldPay declined." })),
    );

    const engine = createEngine(createPayload(), new CheckoutApiClient(), new PaymentHost());
    const host = engine.createExpressHost();
    const method: ExpressCheckoutMethodDto = {
      providerAlias: "worldpay",
      methodAlias: "applepay",
      displayName: "Apple Pay",
      methodType: "ApplePay",
      sdkConfig: { appleMerchantId: "merchant.test" },
    };
    const config: ExpressCheckoutConfigDto = {
      methods: [method],
      amount: 45,
      subTotal: 40,
      shipping: 5,
      tax: 0,
      currency: "GBP",
      country: "GB",
      decimalPlaces: 2,
    };

    const container = document.createElement("div");
    document.body.appendChild(container);
    await worldpayExpressAdapter.render(container, method, config, host);

    const button = container.querySelector("apple-pay-button");
    expect(button).not.toBeNull();
    button?.dispatchEvent(new MouseEvent("click"));
    expect(capturedSession).not.toBeNull();

    await capturedSession!.onpaymentauthorized?.({
      payment: {
        token: { paymentData: { data: "enc" } },
        shippingContact: {
          emailAddress: "apple@example.com",
          givenName: "Ada",
          familyName: "Lovelace",
          addressLines: ["10 Downing St"],
          locality: "London",
          postalCode: "SW1A 2AA",
          countryCode: "GB",
        },
      },
    });

    expect(completePaymentMock).toHaveBeenCalledWith(MockApplePaySession.STATUS_FAILURE);
    expect(host.isProcessing).toBe(false);
    expect(engine.isBusy).toBe(false);
    expect(host.error).toBe("WorldPay declined.");
  });

  it("FE-01: engine prevents concurrent duplicate POST /express calls while a request is genuinely in flight", async () => {
    let resolveFirst!: (val: { success: boolean; invoiceId: string }) => void;
    const api = new CheckoutApiClient();
    const processSpy = vi.spyOn(api, "processExpressCheckout").mockImplementation(
      () =>
        new Promise((resolve) => {
          resolveFirst = resolve;
        }),
    );
    vi.spyOn(window, "location", "get").mockReturnValue({
      ...window.location,
      origin: "https://shop.example.com",
      assign: vi.fn(),
    } as unknown as Location);

    const engine = createEngine(createPayload(), api, new PaymentHost());
    const host = engine.createExpressHost();
    const customer = {
      email: "buyer@example.com",
      fullName: "Jane Doe",
      phone: "",
      shippingAddress: null,
      billingAddress: null,
    };

    host.isProcessing = true;
    const firstPromise = host.processExpressCheckout("stripe", "applepay", "pi_first", customer);
    const secondResult = await host.processExpressCheckout("stripe", "applepay", "pi_second", customer);

    expect(secondResult.success).toBe(false);
    expect(secondResult.stale).toBe(true);
    expect(processSpy).toHaveBeenCalledTimes(1);

    resolveFirst({ success: true, invoiceId: "inv-1" });
    const firstResult = await firstPromise;
    expect(firstResult.success).toBe(true);
  });

  it("FE-05: pageshow with persisted=true unfreezes <merchello-checkout> from phase redirecting and refreshes state", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      invoiceId: "inv-redirect-1",
      providerAlias: "stripe",
      methodAlias: "checkout",
      integrationType: IntegrationType.Redirect,
      redirectUrl: "https://checkout.stripe.com/pay/cs_test_123",
    });
    const freshState = createPayload().state;
    const getStateSpy = vi.spyOn(api, "getState").mockResolvedValue(freshState);
    vi.spyOn(api, "getAppliedGiftCards").mockResolvedValue({
      success: true,
      appliedGiftCards: [],
      giftCardTotal: 0,
      formattedGiftCardTotal: "$0.00",
      remainingBalanceDue: 45,
      formattedRemainingBalanceDue: "$45.00",
      isFullyCoveredByGiftCards: false,
    });

    vi.spyOn(window, "location", "get").mockReturnValue({
      ...window.location,
      origin: "https://shop.example.com",
      assign: vi.fn(),
    } as unknown as Location);

    const engine = createEngine(createPayload(), api, new PaymentHost());
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    // Submit redirect order -> checkout enters phase "redirecting" and becomes busy
    await engine.submitOrder();
    expect(engine.state.phase).toBe("redirecting");
    expect(engine.isBusy).toBe(true);
    expect(engine.canSubmit).toBe(false);

    // Simulate shopper pressing browser Back button (bfcache restore via pageshow persisted=true)
    window.dispatchEvent(createPageShowEvent(true));
    await new Promise((resolve) => setTimeout(resolve, 0));

    expect(engine.state.phase).toBe("idle");
    expect(engine.isBusy).toBe(false);
    expect(engine.canSubmit).toBe(true);
    expect(getStateSpy).toHaveBeenCalledTimes(1);

    // Removing the element detaches the pageshow listener cleanly
    el.remove();
    getStateSpy.mockClear();
    window.dispatchEvent(createPageShowEvent(true));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(getStateSpy).not.toHaveBeenCalled();
  });

  it("FE-08: refreshPaymentOptions surfaces an error state on HTTP 429/5xx instead of showing 'no payment methods'", async () => {
    const api = new CheckoutApiClient();
    const payload = createPayload({ paymentMethods: [], savedPaymentMethods: [] });
    const engine = createEngine(payload, api, new PaymentHost());

    const paymentSection = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    paymentSection.engine = engine;
    document.body.appendChild(paymentSection);
    await paymentSection.updateComplete;

    // 1. HTTP 429 JSON ProblemDetails response
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(createJsonResponse({ title: "Too Many Requests", status: 429 }, 429)),
    );
    await engine.refreshPaymentOptions();
    paymentSection.requestUpdate();
    await paymentSection.updateComplete;

    expect(engine.state.isPaymentLoading).toBe(false);
    expect(engine.state.paymentError).toBeTruthy();
    expect(paymentSection.textContent).toContain("Unable to load payment methods");
    expect(paymentSection.textContent).not.toContain("No payment methods are currently available");

    // 2. HTTP 502 non-JSON HTML response
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue({
        ok: false,
        status: 502,
        headers: new Headers({ "content-type": "text/html" }),
        json: async () => {
          throw new SyntaxError("Unexpected token <");
        },
      }),
    );
    await engine.refreshPaymentOptions();
    expect(engine.state.isPaymentLoading).toBe(false);
    expect(engine.state.paymentError).toBeTruthy();

    // 3. Legitimate empty providers response (HTTP 200 with providers: []) still shows empty state without error
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        createJsonResponse({
          providers: [],
          savedPaymentMethods: [],
          canSavePaymentMethods: false,
        }),
      ),
    );
    await engine.refreshPaymentOptions();
    paymentSection.requestUpdate();
    await paymentSection.updateComplete;

    expect(engine.state.paymentError).toBeNull();
    expect(paymentSection.textContent).toContain("No payment methods are currently available");

    paymentSection.remove();
  });
});
