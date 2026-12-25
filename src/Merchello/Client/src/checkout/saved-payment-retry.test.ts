import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import type { CheckoutInitialPayload } from "./types/checkout.types.js";

function createSavedPaymentPayload(): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "basket-saved-retry",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-1",
            name: "Jacket",
            productRootName: "Jacket",
            selectedOptions: [],
            quantity: 1,
            unitPrice: 100,
            lineTotal: 100,
            formattedUnitPrice: "$100.00",
            formattedLineTotal: "$100.00",
            displayUnitPrice: 100,
            displayLineTotal: 100,
            formattedDisplayUnitPrice: "$100.00",
            formattedDisplayLineTotal: "$100.00",
            displayUnitPriceWithAddons: 100,
            displayLineTotalWithAddons: 100,
            formattedDisplayUnitPriceWithAddons: "$100.00",
            formattedDisplayLineTotalWithAddons: "$100.00",
            taxRate: 0,
            isTaxable: true,
            lineItemType: 0,
          },
        ],
        subTotal: 100,
        discount: 0,
        adjustedSubTotal: 100,
        tax: 0,
        shipping: 0,
        paymentFee: 0,
        total: 100,
        isTaxEstimated: false,
        formattedSubTotal: "$100.00",
        formattedDiscount: "$0.00",
        formattedAdjustedSubTotal: "$100.00",
        formattedTax: "$0.00",
        formattedShipping: "$0.00",
        formattedPaymentFee: "$0.00",
        formattedTotal: "$100.00",
        currency: "USD",
        currencySymbol: "$",
        displaySubTotal: 100,
        displayDiscount: 0,
        displayTax: 0,
        displayShipping: 0,
        displayPaymentFee: 0,
        displayTotal: 100,
        formattedDisplaySubTotal: "$100.00",
        formattedDisplayDiscount: "$0.00",
        formattedDisplayTax: "$0.00",
        formattedDisplayShipping: "$0.00",
        formattedDisplayPaymentFee: "$0.00",
        formattedDisplayTotal: "$100.00",
        displayCurrencyCode: "USD",
        displayCurrencySymbol: "$",
        displayPricesIncTax: false,
        appliedDiscounts: [],
        appliedGiftCards: [],
        giftCardAmountApplied: 0,
        displayGiftCardAmountApplied: 0,
        remainingTotal: 100,
        displayRemainingTotal: 100,
        formattedRemainingTotal: "$100.00",
        formattedDisplayRemainingTotal: "$100.00",
        errors: [],
        isEmpty: false,
      },
      billingAddress: {
        name: "Jane Buyer",
        email: "jane@example.com",
        addressOne: "123 Market St",
        townCity: "Austin",
        countyState: "Texas",
        regionCode: "TX",
        postalCode: "78701",
        country: "United States",
        countryCode: "US",
        phone: "555-0100",
      },
      shippingAddress: {
        name: "Jane Buyer",
        email: "jane@example.com",
        addressOne: "123 Market St",
        townCity: "Austin",
        countyState: "Texas",
        regionCode: "TX",
        postalCode: "78701",
        country: "United States",
        countryCode: "US",
        phone: "555-0100",
      },
      email: "jane@example.com",
      shippingSameAsBilling: true,
      shippingGroups: [],
      selectedShippingOptions: {},
      selectedDeliveryDates: {},
      paymentMethods: [],
      savedPaymentMethods: [
        {
          id: "spm-1",
          providerAlias: "stripe",
          methodType: 0,
          cardBrand: "visa",
          last4: "4242",
          expiryFormatted: "12/2030",
          isExpired: false,
          displayLabel: "Visa 4242",
          isDefault: true,
        },
      ],
      isLoggedIn: true,
      requiresShipping: false,
      isDigitalOnly: true,
      defaultCountryCode: "US",
      defaultRegionCode: "TX",
    },
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    shippingRegions: [{ regionCode: "TX", name: "Texas" }],
    billingRegions: [{ regionCode: "TX", name: "Texas" }],
    orderTerms: { showCheckbox: false, checkboxText: "I agree to terms", checkboxRequired: false },
    storeName: "Test Store",
  } as unknown as CheckoutInitialPayload;
}

describe("XB-01: CheckoutEngine saved-payment idempotency stability", () => {
  afterEach(() => {
    sessionStorage.clear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("reuses the exact same idempotencyKey across network timeout retries and rotates after an explicit server decline", async () => {
    const api = new CheckoutApiClient();
    const sentKeys: string[] = [];

    vi.stubGlobal("fetch", vi.fn(async () => jsonFetchResponse({ success: true })));
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "getState").mockResolvedValue({} as never);
    let callCount = 0;
    vi.spyOn(api, "processSavedPayment").mockImplementation(async (req) => {
      sentKeys.push(req.idempotencyKey ?? "");
      callCount++;
      if (callCount === 1) {
        // Attempt 1: simulate cellular/proxy timeout
        throw new Error("Network timeout");
      }
      if (callCount === 2) {
        // Attempt 2: server explicitly declines card (rotates key for next try)
        return { success: false, errorMessage: "Your card was declined.", isPaymentAttemptOver: true };
      }
      // Attempt 3: succeeds with a fresh key
      return { success: true, invoiceId: "inv-ok", redirectUrl: "/checkout/confirmation/inv-ok" };
    });

    const engine = new CheckoutEngine(createSavedPaymentPayload(), api);

    await engine.submitOrder(); // Timeout
    await engine.submitOrder(); // The card may have been charged, so nothing is sent before the shopper decides
    expect(sentKeys.length).toBe(1);
    await engine.payAnotherWay();
    await engine.submitOrder(); // Retry after timeout -> must send SAME key; returns explicit decline
    await engine.submitOrder(); // Retry after explicit decline -> must send NEW key

    expect(sentKeys.length).toBe(3);
    expect(sentKeys[0]).toBeTruthy();
    expect(sentKeys[1]).toBe(sentKeys[0]);
    expect(sentKeys[2]).not.toBe(sentKeys[0]);

    engine.dispose();
  });
});

function jsonFetchResponse(payload: unknown): Response {
  return new Response(JSON.stringify(payload), { status: 200, headers: { "content-type": "application/json" } });
}

interface StubbedResponse {
  status: number;
  contentType: string;
  body: string;
}

function jsonResponse(status: number, payload: unknown, contentType = "application/json"): StubbedResponse {
  return { status, contentType, body: JSON.stringify(payload) };
}

/**
 * Stubs global fetch below `fetchJson` so the real CheckoutApiClient status/body handling is exercised.
 * Saved-payment requests consume `savedPaymentResponses` in order; every other checkout call succeeds.
 */
function stubCheckoutFetch(savedPaymentResponses: StubbedResponse[]): { sentKeys: string[] } {
  const sentKeys: string[] = [];
  const queue = [...savedPaymentResponses];

  vi.stubGlobal(
    "fetch",
    vi.fn(async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
      const url = typeof input === "string" ? input : input.toString();
      if (!url.includes("/process-saved-payment")) {
        return jsonFetchResponse({ success: true });
      }

      const requestBody = JSON.parse(String(init?.body ?? "{}")) as { idempotencyKey?: string };
      sentKeys.push(requestBody.idempotencyKey ?? "");

      const next = queue.shift();
      if (!next) {
        throw new Error("Unexpected saved-payment request");
      }
      return new Response(next.body, { status: next.status, headers: { "content-type": next.contentType } });
    }),
  );

  return { sentKeys };
}

describe("F2: saved-payment idempotency key survives ambiguous HTTP failures", () => {
  afterEach(() => {
    sessionStorage.clear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("reuses the same idempotencyKey after a 502 HTML page and a 500 ProblemDetails until the server answers", async () => {
    const { sentKeys } = stubCheckoutFetch([
      { status: 502, contentType: "text/html", body: "<html><body><h1>502 Bad Gateway</h1></body></html>" },
      jsonResponse(
        500,
        { type: "https://tools.ietf.org/html/rfc9110#section-15.6.1", title: "An error occurred.", status: 500 },
        "application/problem+json",
      ),
      jsonResponse(200, { success: true, invoiceId: "inv-ok", redirectUrl: "/checkout/confirmation/inv-ok" }),
    ]);

    const engine = new CheckoutEngine(createSavedPaymentPayload(), new CheckoutApiClient());

    await engine.submitOrder(); // Proxy 502 after the provider may already have charged
    expect(engine.state.paymentError).toBeTruthy();
    await engine.payAnotherWay();
    await engine.submitOrder(); // App 500 while persisting
    expect(engine.state.paymentError).toBeTruthy();
    await engine.payAnotherWay();
    await engine.submitOrder(); // Server replays the idempotent result

    expect(sentKeys.length).toBe(3);
    expect(sentKeys[0]).toBeTruthy();
    expect(sentKeys[1]).toBe(sentKeys[0]);
    expect(sentKeys[2]).toBe(sentKeys[0]);

    engine.dispose();
  });

  it("keeps the idempotencyKey on 429, 408, an unparseable JSON body, and a 5xx body that carries success:false", async () => {
    const { sentKeys } = stubCheckoutFetch([
      jsonResponse(429, { success: false, errorMessage: "Too many payment attempts. Please wait a moment and try again." }),
      jsonResponse(408, { success: false, errorMessage: "Request timed out." }),
      { status: 200, contentType: "application/json", body: '{"success":tr' },
      jsonResponse(503, { success: false, errorMessage: "Service unavailable." }),
      jsonResponse(401, { title: "Unauthorized", status: 401 }, "application/problem+json"),
      jsonResponse(200, { success: true, invoiceId: "inv-ok", redirectUrl: "/checkout/confirmation/inv-ok" }),
    ]);

    const engine = new CheckoutEngine(createSavedPaymentPayload(), new CheckoutApiClient());

    for (let attempt = 0; attempt < 6; attempt++) {
      await engine.submitOrder();
      await engine.payAnotherWay(); // Does nothing when the payment was refused and not lost
    }

    expect(sentKeys.length).toBe(6);
    expect(sentKeys[0]).toBeTruthy();
    expect(new Set(sentKeys).size).toBe(1);

    engine.dispose();
  });

  it("rotates the idempotencyKey after a well-formed 400 business rejection", async () => {
    const { sentKeys } = stubCheckoutFetch([
      jsonResponse(400, { success: false, errorMessage: "Your card was declined." }),
      jsonResponse(200, { success: true, invoiceId: "inv-ok", redirectUrl: "/checkout/confirmation/inv-ok" }),
    ]);

    const engine = new CheckoutEngine(createSavedPaymentPayload(), new CheckoutApiClient());

    await engine.submitOrder(); // Definitive decline
    expect(engine.state.paymentError).toBe("Your card was declined.");
    await engine.submitOrder(); // Shopper retries -> fresh key

    expect(sentKeys.length).toBe(2);
    expect(sentKeys[0]).toBeTruthy();
    expect(sentKeys[1]).toBeTruthy();
    expect(sentKeys[1]).not.toBe(sentKeys[0]);

    engine.dispose();
  });

  it("flags ambiguous failures on the saved-payment API result without changing well-formed rejections", async () => {
    const api = new CheckoutApiClient();
    const request = { savedPaymentMethodId: "spm-1", idempotencyKey: "key-1" };

    stubCheckoutFetch([
      { status: 502, contentType: "text/html", body: "<html>Bad Gateway</html>" },
      jsonResponse(500, { title: "An error occurred.", status: 500 }, "application/problem+json"),
      jsonResponse(429, { success: false, errorMessage: "Too many payment attempts." }),
      jsonResponse(504, "Gateway Timeout"),
      jsonResponse(400, { success: false, errorMessage: "Your card was declined." }),
      jsonResponse(200, { success: false, errorMessage: "Payment method is expired." }),
    ]);

    const badGateway = await api.processSavedPayment(request);
    expect(badGateway).toMatchObject({ success: false, httpStatus: 502, isAmbiguousFailure: true });

    const serverError = await api.processSavedPayment(request);
    expect(serverError).toMatchObject({
      success: false,
      errorMessage: "An error occurred.",
      httpStatus: 500,
      isAmbiguousFailure: true,
    });

    const rateLimited = await api.processSavedPayment(request);
    expect(rateLimited).toMatchObject({
      success: false,
      errorMessage: "Too many payment attempts.",
      httpStatus: 429,
      isAmbiguousFailure: true,
    });

    const bareJsonError = await api.processSavedPayment(request);
    expect(bareJsonError).toMatchObject({ success: false, httpStatus: 504, isAmbiguousFailure: true });

    const declined = await api.processSavedPayment(request);
    expect(declined).toMatchObject({ success: false, errorMessage: "Your card was declined.", httpStatus: 400 });
    expect(declined.isAmbiguousFailure).toBeFalsy();

    const rejected = await api.processSavedPayment(request);
    expect(rejected).toMatchObject({ success: false, errorMessage: "Payment method is expired." });
    expect(rejected.isAmbiguousFailure).toBeFalsy();
  });
});
