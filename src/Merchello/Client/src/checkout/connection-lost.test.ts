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

  it("leaves a request alone that the page gave up itself", async () => {
    silent = "/checkout/state";
    failure = new DOMException("The page moved on", "AbortError");
    const page = new AbortController();
    page.abort();

    await expect(fetchWithTimeout("/checkout/state", { signal: page.signal })).rejects.toBe(failure);
    await expect(fetchWithTimeout("/checkout/state")).rejects.toBeInstanceOf(ConnectionLostError);
  });
});
