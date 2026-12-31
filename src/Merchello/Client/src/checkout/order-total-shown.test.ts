/**
 * The page sends the total it shows with every payment. When the order costs something else, for example because the shop
 * raised its delivery price, nothing is charged, the page shows the total of the order, and the next press pays that.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload } from "./types/checkout.types.js";

const refuse = (orderTotal: number, orderCurrency = "USD"): Record<string, unknown> => ({
  success: false,
  errorMessage: "Your order total is now something else.",
  errorMessageKey: "checkout.totalChangedPayAgain",
  orderTotal,
  orderCurrency,
  formattedTotal: `$${orderTotal.toFixed(2)}`,
});

const address = {
  name: "Jane Buyer", email: "jane@example.com", addressOne: "1 High Street", townCity: "London", postalCode: "SW1A 1AA",
  country: "United Kingdom", countryCode: "GB", phone: "02000000000",
};

const basket = (total: number): Record<string, unknown> => ({
  id: "basket", lineItems: [{ id: "li", sku: "S", name: "Stand", productRootName: "Stand", selectedOptions: [], quantity: 1, lineItemType: 0 }],
  displaySubTotal: total, displayDiscount: 0, displayTax: 0, displayShipping: 0, displayPaymentFee: 0, total, displayTotal: total,
  formattedDisplayTotal: `$${total.toFixed(2)}`, displayCurrencyCode: "USD", displayCurrencySymbol: "$", currency: "USD", currencySymbol: "$",
  appliedDiscounts: [], errors: [],
});

const state = (total: number, over: Record<string, unknown> = {}): Record<string, unknown> => ({
  stateVersion: "v1", basket: basket(total), billingAddress: address, shippingAddress: address, email: "jane@example.com",
  shippingSameAsBilling: true, shippingGroups: [], selectedShippingOptions: {}, selectedDeliveryDates: {}, currencyDecimalPlaces: 2,
  paymentMethods: [], savedPaymentMethods: [], isLoggedIn: false, requiresShipping: false, isDigitalOnly: false, defaultCountryCode: "GB",
  upsells: { inline: [], interstitial: [], orderBump: [] }, ...over,
});

describe("the total that is sent with a payment", () => {
  let api: CheckoutApiClient;
  let host: PaymentHost;
  let engine: CheckoutEngine;
  let requests: { url: string; body: Record<string, unknown> }[];

  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn();
    requests = [];
    vi.stubGlobal("fetch", vi.fn(async (url: string, options?: RequestInit) => {
      requests.push({ url, body: JSON.parse((options?.body as string) || "{}") as Record<string, unknown> });
      return new Response(JSON.stringify({ isCurrent: true }), { status: 200, headers: { "content-type": "application/json" } });
    }));
  });

  afterEach(() => {
    engine?.dispose();
    sessionStorage.clear();
    document.body.replaceChildren();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  /** The page opens with `total`; `reloaded` is what the server has after a refusal. */
  function start(integrationType: number, total: number, reloaded: number, over: Record<string, unknown> = {}): void {
    const opened = state(total, {
      paymentMethods: [{ providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType, isExpressCheckout: false }], ...over,
    });
    api = new CheckoutApiClient();
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "getState").mockResolvedValue({ ...opened, basket: basket(reloaded) } as never);
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true, integrationType, providerAlias: "gateway", methodAlias: "pay", invoiceId: "inv", sessionId: "s1", redirectUrl: "https://pay.test/",
    } as never);
    host = new PaymentHost();
    vi.spyOn(host, "handlePaymentFlow").mockImplementation(async () => {
      host.currentAdapter = {
        render: vi.fn(),
        submit: vi.fn(async () => ({ success: true, invoiceId: "inv", redirectUrl: "/checkout/confirmation/inv" })),
      } as never;
    });
    engine = new CheckoutEngine({
      state: opened, shippingCountries: [{ code: "GB", name: "United Kingdom" }], billingCountries: [{ code: "GB", name: "United Kingdom" }],
      orderTerms: { showCheckbox: false }, storeName: "Test", culture: "en", strings: {},
    } as unknown as CheckoutInitialPayload, api, host);
  }

  const sent = (): unknown[] => vi.mocked(api.initiatePayment).mock.calls.map(([p]) => [p.orderTotalShown, p.orderCurrencyShown]);

  it("goes with a new form and with the check before it is charged", async () => {
    start(IntegrationType.HostedFields, 105, 105);
    await engine.initializeSelectedPaymentForm();
    await engine.submitOrder();

    expect(sent()).toEqual([[105, "USD"]]);
    const check = requests.find((r) => r.url.includes("payment-session/check"));
    expect(check?.body).toMatchObject({ invoiceId: "inv", orderTotalShown: 105, orderCurrencyShown: "USD" });
    expect(engine.state.phase).toBe("redirecting");
  });

  it("is known to forms and widgets that ask for an order themselves", () => {
    start(IntegrationType.DirectForm, 105, 105);

    expect(engine.getPaymentCustomerContext()).toMatchObject({ orderTotalShown: 105, orderCurrencyShown: "USD" });
  });

  it("is the new one after a saved card was refused", async () => {
    start(IntegrationType.Redirect, 105, 108, {
      isLoggedIn: true, savedPaymentMethods: [{ id: "card", providerAlias: "gateway", displayLabel: "Visa" }],
    });
    engine.selectSavedPaymentMethod("card");
    const pay = vi.spyOn(api, "processSavedPayment")
      .mockResolvedValueOnce({ ...refuse(108), status: "notCharged" } as never)
      .mockResolvedValue({ success: true, invoiceId: "inv", redirectUrl: "/checkout/confirmation/inv" } as never);

    await engine.submitOrder();
    expect(engine.state.paymentError).toContain("$108.00");
    expect(engine.state.phase).toBe("idle");
    await engine.submitOrder();

    expect(pay.mock.calls.map(([p]) => p.orderTotalShown)).toEqual([105, 108]);
    expect(engine.state.phase).toBe("redirecting");
  });

  it("is the order's when the basket stays a cent off, so the shopper isn't refused forever", async () => {
    start(IntegrationType.Redirect, 105, 105);
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ ...refuse(105.01), integrationType: 0 } as never);

    await engine.submitOrder();
    expect(engine.state.basket).toMatchObject({ displayTotal: 105.01, formattedDisplayTotal: "$105.01" });
    expect(engine.state.paymentError).toContain("$105.01");
    await engine.refreshStateFromServer();
    expect(engine.state.basket.displayTotal).toBe(105.01);
    await engine.submitOrder();

    expect(sent()).toEqual([[105, "USD"], [105.01, "USD"]]);
    expect(engine.state.phase).toBe("redirecting");
  });

  it("is the order's too when a gift card pays a part", async () => {
    const cards = {
      appliedGiftCards: [{ giftCardId: "gc", maskedCode: "**1", amountApplied: 20 }], giftCardTotal: 20, remainingBalanceDue: 85,
      formattedRemainingBalanceDue: "$85.00", isFullyCoveredByGiftCards: false,
    };
    start(IntegrationType.Redirect, 105, 105, cards);
    vi.spyOn(api, "getAppliedGiftCards").mockResolvedValue({ success: true, ...cards } as never);
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ ...refuse(105.01), integrationType: 0 } as never);

    await engine.submitOrder();
    expect(engine.state.remainingBalanceDue).toBe(85.01);
    expect(engine.state.paymentError).toContain("$85.01");
    await engine.submitOrder();

    expect(sent()).toEqual([[105, "USD"], [105.01, "USD"]]);
    expect(engine.state.remainingBalanceDue).toBe(85.01);
    expect(engine.state.phase).toBe("redirecting");
  });

  it("leaves an open card form alone when the page loads its state again", async () => {
    start(IntegrationType.HostedFields, 105, 105);
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ ...refuse(105.01), integrationType: 0 } as never);
    await engine.initializeSelectedPaymentForm();
    const session = engine.state.paymentSession;
    expect(session).not.toBeNull();

    await engine.refreshStateFromServer();

    expect(engine.state.paymentSession).toBe(session);
  });

  it("is the basket's again when the basket changes", async () => {
    start(IntegrationType.Redirect, 105, 105);
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ ...refuse(105.01), integrationType: 0 } as never);
    await engine.submitOrder();

    vi.mocked(api.getState).mockResolvedValue({ ...state(50), stateVersion: "v2" } as never);
    await engine.refreshStateFromServer();

    expect(engine.state.basket).toMatchObject({ displayTotal: 50, formattedDisplayTotal: "$50.00" });
  });

  it("opens the form with the new total when the order changed before it", async () => {
    start(IntegrationType.HostedFields, 105, 108);
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ ...refuse(108), integrationType: 0 } as never);

    await engine.initializeSelectedPaymentForm();

    expect(sent()).toEqual([[105, "USD"], [108, "USD"]]);
    expect(engine.state.paymentSession).not.toBeNull();
    expect(engine.state.paymentError).toContain("$108.00");
  });
});
