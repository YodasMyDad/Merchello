/** What the shopper reads when the shop does not answer: the page's own words, and never the browser's. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient, fetchWithTimeout } from "./api/checkout-api.js";
import { ConnectionLostError } from "./api/connection-lost-error.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType } from "./engine/payment-host.js";
import type { CheckoutInitialPayload } from "./types/checkout.types.js";

const NO_ANSWER = "We couldn't reach the shop. Please check your connection and try again. You won't be charged twice.";

const address = {
  name: "Jane Buyer", email: "jane@example.com", addressOne: "123 Market St", townCity: "Austin", countyState: "Texas",
  regionCode: "TX", postalCode: "78701", country: "United States", countryCode: "US", phone: "555-0100",
};

const payload = {
  state: {
    stateVersion: "v1", billingAddress: address, shippingAddress: address, email: "jane@example.com", shippingSameAsBilling: true,
    shippingGroups: [], selectedShippingOptions: {}, selectedDeliveryDates: {}, savedPaymentMethods: [], isLoggedIn: false,
    requiresShipping: false, isDigitalOnly: true, defaultCountryCode: "US", defaultRegionCode: "TX",
    paymentMethods: [{
      providerAlias: "gateway", methodAlias: "pay", displayName: "Card", integrationType: IntegrationType.HostedFields,
      isExpressCheckout: false, sortOrder: 0,
    }],
    basket: {
      id: "b-1", subTotal: 100, total: 100, currency: "USD", currencySymbol: "$", displaySubTotal: 100, displayDiscount: 0,
      displayTax: 0, displayShipping: 0, displayTotal: 100, displayCurrencyCode: "USD", displayCurrencySymbol: "$",
      appliedDiscounts: [], errors: [],
      lineItems: [{ id: "li-1", sku: "S", name: "Book", selectedOptions: [], quantity: 1, unitPrice: 100, lineTotal: 100, lineItemType: 0 }],
    },
  },
  shippingCountries: [{ code: "US", name: "United States" }],
  billingCountries: [{ code: "US", name: "United States" }],
  shippingRegions: [{ regionCode: "TX", name: "Texas" }],
  billingRegions: [{ regionCode: "TX", name: "Texas" }],
  orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
  storeName: "Shop",
} as unknown as CheckoutInitialPayload;

describe("the shop does not answer", () => {
  let engine: CheckoutEngine;
  /** The part of the address of the request that gets no answer. */
  let silent: string;
  let failure: Error;
  let sent: string[];

  beforeEach(() => {
    sent = [];
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      sent.push(url);
      if (url.includes(silent)) throw failure;
      return new Response(JSON.stringify({ success: true }), { status: 200, headers: { "content-type": "application/json" } });
    }));
    engine = new CheckoutEngine(payload, new CheckoutApiClient());
  });

  afterEach(() => {
    engine.dispose();
    sessionStorage.clear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it.each([
    ["Chromium and Firefox after 30 seconds", new DOMException("Request timed out", "TimeoutError")],
    ["WebKit after 30 seconds", new DOMException("Fetch is aborted", "AbortError")],
    ["a lost connection", new TypeError("Failed to fetch")],
  ])("says so in its own words before anything is charged: %s", async (_, error) => {
    failure = error;
    silent = "/checkout/addresses";

    await engine.submitOrder();

    expect(engine.state.generalError).toBe(NO_ANSWER);
    expect(engine.state.phase).toBe("idle");
    expect(sent.some((url) => url.endsWith("/checkout/pay"))).toBe(false);
  });

  it("says so in the payment box when the payment form cannot be prepared", async () => {
    failure = new DOMException("Request timed out", "TimeoutError");
    silent = "/checkout/pay";

    await engine.submitOrder();

    expect(sent.some((url) => url.endsWith("/checkout/pay"))).toBe(true);
    expect(engine.state.paymentError).toBe(NO_ANSWER);
  });

  it("never asks to pay again when a wallet may have been charged", async () => {
    failure = new DOMException("Request timed out", "TimeoutError");
    silent = "/checkout/express";
    const pay = (engine as unknown as Record<string, (...args: unknown[]) => Promise<{ errorMessage?: string }>>)["_processExpressCheckout"]!;

    const result = await pay.call(engine, "gateway", "wallet", "token", { email: "jane@example.com" });

    expect(result.errorMessage).toContain("hasn't been confirmed yet");
    expect(result.errorMessage).not.toContain("try again");
    expect(engine.state.generalError).toBe(result.errorMessage);
  });

  describe("a wallet payment", () => {
    const returnPage = "/checkout/return?provider=gateway";
    let assign: ReturnType<typeof vi.fn>;
    let answer: () => Response;
    let isBasketEmpty: boolean;

    beforeEach(() => {
      isBasketEmpty = false;
      assign = vi.fn();
      vi.spyOn(window, "location", "get").mockReturnValue({ ...window.location, origin: window.location.origin, assign } as unknown as Location);
      const json = (body: unknown): Response => new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
      vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) => {
        const url = String(input);
        if (url.endsWith("/checkout/express")) return answer();
        if (url.includes("/checkout/state")) {
          return json({ ...payload.state, basket: { ...payload.state.basket, isEmpty: isBasketEmpty } });
        }
        return json({ success: true });
      }));
    });

    const pay = (): Promise<{ success: boolean; errorMessage?: string }> =>
      (engine as unknown as Record<string, (...args: unknown[]) => Promise<{ success: boolean; errorMessage?: string }>>)
        ["_processExpressCheckout"]!.call(engine, "gateway", "wallet", "token", { email: "jane@example.com" });

    it.each([
      ["a page of the proxy", () => new Response("<html>Gateway timeout</html>", { status: 504, headers: { "content-type": "text/html" } })],
      ["a lost connection", () => { throw new TypeError("Failed to fetch"); }],
      ["the server that does not know either", () => new Response(JSON.stringify({ success: false, status: "unconfirmed", errorMessage: "x" }), { status: 200, headers: { "content-type": "application/json" } })],
    ])("is never shown as failed, and nothing else can be paid, after %s", async (_, response) => {
      answer = response as () => Response;

      const result = await pay();

      expect(result.success).toBe(false);
      expect(result.errorMessage).toContain("hasn't been confirmed yet");
      expect(result.errorMessage).not.toContain("try again");
      expect(engine.state.generalError).toBe(result.errorMessage);
      expect(engine.isPaymentGivenUp).toBe(true);
      expect(assign).not.toHaveBeenCalled();
    });

    it("goes to the return page when the order was finished without the page knowing", async () => {
      answer = () => new Response("", { status: 504, headers: { "content-type": "text/html" } });
      isBasketEmpty = true;

      const settled = vi.fn();
      void pay().then(settled);
      await vi.waitFor(() => expect(assign).toHaveBeenCalled());

      expect(String(assign.mock.calls[0]?.[0])).toContain(returnPage);
      expect(settled).not.toHaveBeenCalled(); // The wallet would show an error for a payment that worked
    });

    it("is shown as failed when the gateway said no", async () => {
      answer = () => new Response(JSON.stringify({ success: false, errorMessage: "Card declined" }), { status: 200, headers: { "content-type": "application/json" } });

      expect((await pay()).errorMessage).toBe("Card declined");
      expect(engine.isPaymentGivenUp).toBe(false);
    });
  });

  it("tells analytics scripts what went wrong, in the documented fields", async () => {
    const emit = vi.fn();
    vi.stubGlobal("MerchelloCheckout", { emit });
    failure = new TypeError("Failed to fetch");
    silent = "/checkout/addresses";

    await engine.submitOrder();

    expect(emit).toHaveBeenCalledWith("checkout:error", {
      error_type: "checkout_failed", error_message: NO_ANSWER, step: "checkout", stage: "checkout", message: NO_ANSWER,
    });
  });

  it("leaves a request alone that the page gave up itself", async () => {
    silent = "/checkout/state";
    failure = new DOMException("The page moved on", "AbortError");
    const page = new AbortController();
    page.abort();

    await expect(fetchWithTimeout("/checkout/state", { signal: page.signal })).rejects.toBe(failure);
    await expect(fetchWithTimeout("/checkout/state")).rejects.toBeInstanceOf(ConnectionLostError);
  });
});
