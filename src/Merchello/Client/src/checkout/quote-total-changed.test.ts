/**
 * A quote can be open in two browsers. The server then refuses a payment whose total is not the one this page showed,
 * and the page shows the new total before the buyer presses Pay again.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import "./components/merchello-order-summary.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";
import "./components/merchello-shipping-section.js";
import type { MerchelloShippingSectionElement } from "./components/merchello-shipping-section.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload } from "./types/checkout.types.js";

const REFUSED = {
  success: false,
  status: "not_charged",
  errorMessage: "Your order total is now $112.00. You haven't been charged. Please check it, then press Pay again.",
  errorMessageKey: "checkout.totalChangedPayAgain",
};
const NEW_TOTAL = "Gesamtbetrag jetzt $112.00";

const address = {
  name: "Jane Buyer", email: "jane@example.com", addressOne: "1 High Street", townCity: "London", postalCode: "SW1A 1AA",
  country: "United Kingdom", countryCode: "GB", phone: "02000000000",
};

const basket = (total: number, over: Record<string, unknown> = {}): Record<string, unknown> => ({
  id: "quote", lineItems: [{ id: "li", sku: "S", name: "Stand", productRootName: "Stand", selectedOptions: [], quantity: 1, lineItemType: 0 }],
  displaySubTotal: total, displayDiscount: 0, displayTax: 0, displayShipping: 0, displayPaymentFee: 0, total, displayTotal: total, quoteTotal: total,
  formattedDisplayTotal: `$${total}.00`, displayCurrencyCode: "USD", displayCurrencySymbol: "$", currency: "USD", currencySymbol: "$",
  appliedDiscounts: [], errors: [], ...over,
});

const state = (total: number, over: Record<string, unknown> = {}): Record<string, unknown> => ({
  stateVersion: "v1", basket: basket(total), billingAddress: address, shippingAddress: address, email: "jane@example.com",
  shippingSameAsBilling: true, shippingGroups: [], selectedShippingOptions: {}, selectedDeliveryDates: {}, currencyDecimalPlaces: 2,
  paymentMethods: [], savedPaymentMethods: [], isLoggedIn: false, requiresShipping: false, isDigitalOnly: false, defaultCountryCode: "GB",
  upsells: { inline: [], interstitial: [], orderBump: [] }, ...over,
});

describe("a quote whose total changed outside this page", () => {
  let api: CheckoutApiClient;
  let host: PaymentHost;
  let engine: CheckoutEngine;
  let submit: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn();
    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 200, headers: { "content-type": "application/json" } })));
  });

  afterEach(() => {
    engine?.dispose();
    sessionStorage.clear();
    document.body.replaceChildren();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  function start(integrationType: number, total: number, over: Record<string, unknown> = {}): void {
    const opened = state(total, {
      paymentMethods: [{ providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType, isExpressCheckout: false }], ...over,
    });
    api = new CheckoutApiClient();
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "getState").mockResolvedValue({ ...opened, basket: basket(112) } as never);
    vi.spyOn(api, "initiatePayment").mockResolvedValue({ success: true, integrationType, providerAlias: "gateway", methodAlias: "pay" } as never);
    host = new PaymentHost();
    submit = vi.fn();
    vi.spyOn(host, "handlePaymentFlow").mockImplementation(async () => {
      host.currentAdapter = { render: vi.fn(), submit } as never;
    });
    engine = new CheckoutEngine({
      state: opened, shippingCountries: [{ code: "GB", name: "United Kingdom" }], billingCountries: [{ code: "GB", name: "United Kingdom" }],
      orderTerms: { showCheckbox: false }, storeName: "Test", culture: "de", strings: { "checkout.totalChangedPayAgain": "Gesamtbetrag jetzt {0}" },
    } as unknown as CheckoutInitialPayload, api, host);
  }

  function shouldShowTheNewTotal(): void {
    expect(engine.state.paymentError).toBe(NEW_TOTAL);
    expect(engine.state.basket.displayTotal).toBe(112);
    expect(engine.state.phase).toBe("idle");
  }

  it("shows it when a form that is paid at once is refused, and pays at the next press", async () => {
    start(IntegrationType.DirectForm, 105);
    await engine.initializeSelectedPaymentForm();
    submit.mockResolvedValueOnce(REFUSED).mockResolvedValue({ success: true, invoiceId: "inv", redirectUrl: "/checkout/confirmation/inv" });
    expect(engine.getPaymentCustomerContext().quoteTotal).toBe(105);

    await engine.submitOrder();
    shouldShowTheNewTotal();
    expect(engine.getPaymentCustomerContext().quoteTotal).toBe(112);
    await engine.submitOrder();

    expect(submit).toHaveBeenCalledTimes(2);
    expect(engine.state.phase).toBe("redirecting");
  });

  it("shows it when a saved card is refused", async () => {
    start(IntegrationType.Redirect, 105, { isLoggedIn: true, savedPaymentMethods: [{ id: "card", providerAlias: "gateway", displayLabel: "Visa" }] });
    engine.selectSavedPaymentMethod("card");
    const pay = vi.spyOn(api, "processSavedPayment").mockResolvedValue(REFUSED as never);

    await engine.submitOrder();

    expect(pay).toHaveBeenCalledTimes(1);
    expect(pay.mock.calls[0]![0].quoteTotalShown).toBe(105);
    shouldShowTheNewTotal();
  });

  it("shows it when an order that was free is not free any more", async () => {
    start(IntegrationType.Redirect, 0);
    vi.spyOn(api, "completeFreeOrder").mockResolvedValue(REFUSED as never);

    await engine.submitOrder();

    shouldShowTheNewTotal();
  });

  it("shows it instead of leaving for the gateway", async () => {
    start(IntegrationType.Redirect, 105);
    vi.mocked(api.initiatePayment).mockResolvedValue({ ...REFUSED, integrationType: IntegrationType.Redirect } as never);

    await engine.submitOrder();

    expect(engine.state.phase).not.toBe("redirecting");
    expect(engine.state.basket.displayTotal).toBe(112);
    await engine.submitOrder();
    expect(vi.mocked(api.initiatePayment).mock.calls.map(([payload]) => payload.quoteTotalShown)).toEqual([105, 112]);
  });

  it("shows it, and still opens the payment form, when the form is opened", async () => {
    start(IntegrationType.HostedFields, 105);
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ ...REFUSED, integrationType: IntegrationType.Redirect } as never);

    await engine.initializeSelectedPaymentForm();

    expect(vi.mocked(api.initiatePayment).mock.calls.map(([payload]) => payload.quoteTotalShown)).toEqual([105, 112]);
    expect(engine.state.paymentSession).not.toBeNull();
    shouldShowTheNewTotal();
  });

  it("has the new charge on the delivery card too", async () => {
    const delivery = (cost: number, formattedCost: string): unknown[] => [{
      groupId: "g1", groupName: "Delivery", lineItems: [], selectedShippingOptionId: "so:std",
      shippingOptions: [{ selectionKey: "so:std", name: "Standard", cost, formattedCost, isEstimated: false }],
    }];
    start(IntegrationType.DirectForm, 105, {
      requiresShipping: true, shippingGroups: delivery(14.28, "$14.28"), selectedShippingOptions: { g1: "so:std" },
    });
    await engine.initializeSelectedPaymentForm();
    vi.mocked(api.getState).mockRejectedValue(new TypeError("Failed to fetch"));
    vi.spyOn(api, "saveShipping").mockResolvedValue({
      success: true, basket: basket(112, { displayShipping: 13.2 }), shippingGroups: delivery(13.2, "$13.20"),
    } as never);
    const card = document.createElement("merchello-shipping-section") as MerchelloShippingSectionElement;
    card.engine = engine;
    document.body.appendChild(card);
    await card.updateComplete;
    expect(card.textContent).toContain("$14.28");

    await engine.submitOrder();

    card.requestUpdate(); // As the page around it does
    await card.updateComplete;
    expect(submit).not.toHaveBeenCalled();
    shouldShowTheNewTotal();
    expect(card.textContent).toContain("$13.20");
    expect(card.textContent).not.toContain("$14.28");
  });

  it("shows it, in the shopper's language, when a widget gets no order", async () => {
    start(IntegrationType.Widget, 105);
    await engine.initializeSelectedPaymentForm();

    expect(await host.describeWidgetRefusal({ ...REFUSED, formattedTotal: "$112.00" })).toBe(NEW_TOTAL);

    expect(engine.state.basket.displayTotal).toBe(112);
    expect(engine.getPaymentCustomerContext().quoteTotal).toBe(112);
    expect(await host.describeWidgetRefusal({ errorMessage: "Out of stock" })).toBe("Out of stock");
    expect(await host.describeWidgetRefusal({})).toBeNull();
  });

  it("shows the total for the address in the wallet when an express wallet is refused", async () => {
    start(IntegrationType.Redirect, 105);
    vi.spyOn(api, "processExpressCheckout").mockResolvedValue({ ...REFUSED, formattedTotal: "$119.00" } as never);
    const express = engine as unknown as {
      _processExpressCheckout: (
        provider: string, method: string, token: string, customer: unknown,
      ) => Promise<{ success: boolean; errorMessage?: string }>;
    };

    const answer = await express._processExpressCheckout("gateway", "applepay", "tok", { email: "jane@example.com" });

    expect(answer).toEqual({ success: false, errorMessage: "Gesamtbetrag jetzt $119.00" });
    expect(engine.state.generalError).toBe("Gesamtbetrag jetzt $119.00");
    expect(engine.state.basket.displayTotal).toBe(112); // The page has an address of its own
    expect(engine.state.phase).not.toBe("redirecting");
  });
});

describe("the delivery charge of a quote with only bespoke items", () => {
  afterEach(() => document.body.replaceChildren());

  async function render(
    tag: "merchello-order-summary" | "merchello-shipping-section",
    displayShipping: number,
  ): Promise<string> {
    const element = document.createElement(tag) as MerchelloOrderSummaryElement | MerchelloShippingSectionElement;
    element.engine = new CheckoutEngine({
      state: state(62, { basket: basket(62, { displayShipping, formattedDisplayShipping: `$${displayShipping}.00` }) }),
      shippingCountries: [], billingCountries: [], orderTerms: { showCheckbox: false }, storeName: "Test",
    } as unknown as CheckoutInitialPayload);
    document.body.appendChild(element);
    await element.updateComplete;
    return element.textContent!.replace(/\s+/g, " ");
  }

  it("is in the summary, so the amounts add up to the total", async () => {
    expect(await render("merchello-order-summary", 12)).toContain("Shipping $12.00");
  });

  it("is left out when nothing is delivered and nothing is charged for it", async () => {
    expect(await render("merchello-order-summary", 0)).not.toContain("Shipping");
  });

  it("does not stand beside a text that nothing is delivered", async () => {
    expect((await render("merchello-shipping-section", 12)).trim()).toBe("");
    expect(await render("merchello-shipping-section", 0)).toContain("No shipping required");
  });
});
