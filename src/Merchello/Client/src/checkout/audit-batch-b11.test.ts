import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { fetchWithTimeout as adapterFetchWithTimeout } from "./adapters/_shared.js";
import "./components/merchello-express-checkout.js";
import type { MerchelloExpressCheckoutElement } from "./components/merchello-express-checkout.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto, PaymentSessionResultDto } from "./types/checkout.types.js";

function createB11Payload(
  overrides: Partial<CheckoutStateDto> = {},
  orderTermsOverride?: CheckoutInitialPayload["orderTerms"],
): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-b11",
      lineItems: [
        {
          id: "li-1",
          sku: "SUB-TRIAL-1",
          name: "Pro Plan",
          productRootName: "Pro Plan",
          selectedOptions: [],
          quantity: 1,
          unitPrice: 0,
          lineTotal: 0,
          formattedUnitPrice: "$0.00",
          formattedLineTotal: "$0.00",
          displayUnitPrice: 0,
          displayLineTotal: 0,
          formattedDisplayUnitPrice: "$0.00",
          formattedDisplayLineTotal: "$0.00",
          displayUnitPriceWithAddons: 0,
          displayLineTotalWithAddons: 0,
          formattedDisplayUnitPriceWithAddons: "$0.00",
          formattedDisplayLineTotalWithAddons: "$0.00",
          taxRate: 0,
          isTaxable: false,
          lineItemType: 0,
          isSubscription: true,
          subscriptionBillingInterval: "Monthly",
          subscriptionBillingIntervalCount: 1,
          subscriptionTrialDays: 14,
        },
      ],
      subTotal: 0,
      discount: 0,
      adjustedSubTotal: 0,
      tax: 0,
      shipping: 0,
      total: 0,
      isTaxEstimated: false,
      formattedSubTotal: "$0.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$0.00",
      formattedTax: "$0.00",
      formattedShipping: "$0.00",
      formattedTotal: "$0.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 0,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 0,
      displayTotal: 0,
      formattedDisplaySubTotal: "$0.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$0.00",
      formattedDisplayTotal: "$0.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 0,
      formattedTaxInclusiveDisplaySubTotal: "$0.00",
      taxInclusiveDisplayDiscount: 0,
      formattedTaxInclusiveDisplayDiscount: "$0.00",
      appliedDiscounts: [],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [],
    selectedShippingOptions: {},
    selectedDeliveryDates: {},
    shippingSameAsBilling: true,
    email: "alice@example.com",
    acceptsMarketing: false,
    currentStep: "Payment",
    hasDigitalProducts: false,
    requiresShipping: false,
    isDigitalOnly: true,
    isLoggedIn: true,
    hasActiveCodeDiscounts: false,
    billingPhoneRequired: false,
    isSimpleMode: false,
    defaultCountryCode: "US",
    defaultRegionCode: "TX",
    currencyDecimalPlaces: 2,
    billingAddress: {
      name: "Alice Buyer",
      addressOne: "100 Main St",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      countryCode: "US",
      email: "alice@example.com",
    },
    shippingAddress: {
      name: "Alice Buyer",
      addressOne: "100 Main St",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      countryCode: "US",
      email: "alice@example.com",
    },
    paymentMethods: [
      {
        providerAlias: "paypal",
        methodAlias: "paypal",
        displayName: "PayPal",
        integrationType: IntegrationType.Widget,
        isExpressCheckout: false,
        supportsVaulting: true,
        sortOrder: 1,
        showInCheckout: true,
      },
    ],
    savedPaymentMethods: [],
    canSavePaymentMethods: true,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    expressConfig: {
      currency: "USD",
      amount: 45,
      subTotal: 45,
      shipping: 0,
      tax: 0,
      decimalPlaces: 2,
      countryCode: "US",
      requiresShipping: false,
      isDigitalOnly: true,
      methods: [
        {
          providerAlias: "stripe",
          methodAlias: "applepay",
          displayName: "Apple Pay",
          methodType: "applepay",
          sdkConfig: {},
        },
      ],
    },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: orderTermsOverride ?? {
      showCheckbox: true,
      checkboxRequired: true,
      checkboxText: "I agree to the terms",
    },
    storeName: "Merchello Store",
  };
}

describe("Audit Batch B11 — Checkout payment races, PayPal $0 trial consent & adapter CSRF headers", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    delete window.MerchelloPayment;
    delete window.merchelloStore;
    delete window.MerchelloExpressAdapters;
  });

  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
    delete window.MerchelloPayment;
    delete window.merchelloStore;
    delete window.MerchelloExpressAdapters;
  });

  it("S06-02: gates expressHost.isProcessing and locks #express-buttons-container during active standard submission", async () => {
    const api = new CheckoutApiClient();
    const paymentHost = new PaymentHost();

    let resolveInitiate!: (value: PaymentSessionResultDto) => void;
    const initiatePromise = new Promise<PaymentSessionResultDto>((resolve) => {
      resolveInitiate = resolve;
    });

    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "initiatePayment").mockImplementation(() => initiatePromise);

    const base = createB11Payload();
    const payload = createB11Payload(
      {
        basket: {
          ...base.state.basket,
          total: 45,
          subTotal: 45,
          adjustedSubTotal: 45,
          lineItems: [
            {
              ...base.state.basket.lineItems[0],
              unitPrice: 45,
              lineTotal: 45,
              isSubscription: false,
            },
          ],
        },
        paymentMethods: [
          {
            providerAlias: "stripe",
            methodAlias: "cards",
            displayName: "Card",
            integrationType: IntegrationType.Redirect,
            isExpressCheckout: false,
            supportsVaulting: false,
            sortOrder: 1,
            showInCheckout: true,
          },
        ],
      },
      { showCheckbox: false, checkboxRequired: false, checkboxText: "" },
    );

    const engine = new CheckoutEngine(payload, api, paymentHost);
    const expressHost = engine.createExpressHost();

    window.MerchelloExpressAdapters = {
      stripe: {
        render: vi.fn((container: HTMLElement) => {
          const btn = document.createElement("button");
          btn.textContent = "Apple Pay";
          container.appendChild(btn);
        }),
      },
    };

    const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    expect(expressHost.isProcessing).toBe(false);

    // Start standard submitOrder() — stays in phase === "submitting" while initiatePayment is pending
    const submitTask = engine.submitOrder();
    await new Promise((r) => setTimeout(r, 15));
    await el.updateComplete;

    expect(engine.state.phase).toBe("submitting");
    expect(expressHost.isProcessing).toBe(true);

    const container = el.querySelector<HTMLElement>("#express-buttons-container");
    expect(container).not.toBeNull();
    expect(container?.className).toContain("pointer-events-none");
    expect(container?.getAttribute("aria-disabled")).toBe("true");

    resolveInitiate({
      success: false,
      integrationType: IntegrationType.Redirect,
      errorMessage: "Cancelled in test",
    });
    await submitTask;
    await el.updateComplete;

    expect(expressHost.isProcessing).toBe(false);
    expect(container?.className).not.toContain("pointer-events-none");

    // External widget submit lock also blocks concurrent express & second external submit
    expect(paymentHost.beginExternalSubmit()).toBe(true);
    expect(engine.state.phase).toBe("submitting");
    expect(expressHost.isProcessing).toBe(true);
    expect(paymentHost.beginExternalSubmit()).toBe(false);

    paymentHost.endExternalSubmit();
    expect(engine.state.phase).toBe("idle");
    expect(expressHost.isProcessing).toBe(false);
  });

  it("S06-03: does not auto-redirect on Widget initializeSelectedPaymentForm when provider returns Redirect and enforces consent on submitOrder", async () => {
    const api = new CheckoutApiClient();
    const paymentHost = new PaymentHost();
    const safeRedirectSpy = vi.spyOn(paymentHost, "safeRedirect").mockImplementation(() => {});

    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    const initiateSpy = vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      invoiceId: "inv-trial-1",
      sessionId: "setup_tok_123",
      providerAlias: "paypal",
      methodAlias: "paypal",
      integrationType: IntegrationType.Redirect,
      redirectUrl: "https://www.paypal.com/agreements/approve?approval_session_id=abc",
    });

    const payload = createB11Payload();
    const engine = new CheckoutEngine(payload, api, paymentHost);
    engine.selectPaymentMethod(payload.state.paymentMethods[0]);

    // Background form initialization MUST NOT redirect to PayPal before user grants consent & clicks submit
    await engine.initializeSelectedPaymentForm();

    expect(safeRedirectSpy).not.toHaveBeenCalled();
    expect(engine.state.phase).toBe("idle");
    expect(engine.isWidgetOwnedSubmit).toBe(false);

    // Explicit submit WITHOUT accepting mandatory Order Terms & Recurring Billing MUST fail validation and NOT redirect
    initiateSpy.mockClear();
    await engine.submitOrder();

    expect(initiateSpy).not.toHaveBeenCalled();
    expect(safeRedirectSpy).not.toHaveBeenCalled();
    expect(engine.state.errors.acceptedTerms).toBeTruthy();
    expect(engine.state.errors.acceptedRecurringBilling).toBeTruthy();
  });

  it("XB-06: adapters/_shared fetchWithTimeout adds X-Requested-With: fetch on POST even when storeKey is empty", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({ ok: true }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);

    await adapterFetchWithTimeout("/api/merchello/checkout/paypal/create-order", {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ sessionId: "s1" }),
    });

    expect(fetchMock).toHaveBeenCalledOnce();
    const [, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    const headers = new Headers(init.headers);
    expect(headers.get("X-Requested-With")).toBe("fetch");
    expect(headers.get("Content-Type")).toBe("application/json");
    expect(headers.get("X-Merchello-Store")).toBeNull();
  });
});
