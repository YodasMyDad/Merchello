/**
 * The checkout of an AI agent, opened with its link. The agent can still pay it, so the page only shows it until the buyer
 * presses Pay. The fake server writes down every request, so a test can say that nothing was sent.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import "./components/merchello-express-checkout.js";
import type { MerchelloExpressCheckoutElement } from "./components/merchello-express-checkout.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload } from "./types/checkout.types.js";

const address = {
  name: "Jane Buyer", email: "jane@example.com", addressOne: "123 Market St", townCity: "Austin", countyState: "Texas",
  regionCode: "TX", postalCode: "78701", country: "United States", countryCode: "US", phone: "555-0100",
};

const group = {
  groupId: "g1", groupName: "Shipment", lineItems: [], selectedShippingOptionId: "so:std",
  shippingOptions: [{ selectionKey: "so:std", name: "Standard", cost: 5, allowsDeliveryDateSelection: false }],
};

function basket(displayTotal: number) {
  return {
    id: "b-1",
    lineItems: [{
      id: "li-1", sku: "S", name: "Jacket", productRootName: "Jacket", selectedOptions: [], quantity: 1, unitPrice: 100,
      lineTotal: 100, displayUnitPrice: 100, displayLineTotal: 100, taxRate: 0, isTaxable: true, lineItemType: 0,
    }],
    subTotal: 100, discount: 0, adjustedSubTotal: 100, tax: 0, shipping: 5, paymentFee: 0, total: displayTotal,
    currency: "USD", currencySymbol: "$", displaySubTotal: 100, displayDiscount: 0, displayTax: 0, displayShipping: 5,
    displayPaymentFee: 0, displayTotal, formattedDisplayTotal: `$${displayTotal}.00`, displayCurrencyCode: "USD",
    displayCurrencySymbol: "$", appliedDiscounts: [], appliedGiftCards: [], giftCardAmountApplied: 0,
    displayGiftCardAmountApplied: 0, remainingTotal: displayTotal, displayRemainingTotal: displayTotal, errors: [], isEmpty: false,
  };
}

const START = "/api/merchello/checkout/payment-session/start";

describe("checkout of an agent", () => {
  /** Every request that can change something on the server, in order. */
  let sent: string[];
  let total: number;
  let answer: () => Response;
  let engine: CheckoutEngine;
  let api: CheckoutApiClient;
  let charged: number[];

  const json = (body: unknown, status = 200): Response =>
    new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

  beforeEach(() => {
    sent = [];
    charged = [];
    total = 105;
    answer = () => json({ success: true });
    Element.prototype.scrollIntoView = vi.fn();
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if ((init?.method ?? "GET") !== "GET") {
        sent.push(url);
      }
      if (url === START) return answer();
      return json(url.includes("/payment-session/check") ? { isCurrent: true } : {});
    }));
  });

  afterEach(() => {
    engine?.dispose();
    sessionStorage.clear();
    document.body.replaceChildren();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  const state = (over: Record<string, unknown> = {}) => ({
    stateVersion: "v1", basket: basket(total), billingAddress: address, shippingAddress: address, email: "jane@example.com",
    shippingSameAsBilling: true, shippingGroups: [group], selectedShippingOptions: { g1: "so:std" }, selectedDeliveryDates: {},
    paymentMethods: [{ providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType: 0, isExpressCheckout: false }],
    savedPaymentMethods: [], isLoggedIn: false, requiresShipping: true, isDigitalOnly: false, defaultCountryCode: "US",
    defaultRegionCode: "TX", isAgentCheckout: true, appliedGiftCards: [], ...over,
  });

  function open(integrationType: number, over: Record<string, unknown> = {}): void {
    const paymentMethods = [{ providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType, isExpressCheckout: false }];
    const all = { paymentMethods, ...over };
    api = new CheckoutApiClient();
    const answers = {
      saveAddresses: () => ({ success: true, basket: basket(total) }),
      captureAddress: () => ({ success: true }),
      captureEmail: () => ({ success: true }),
      selectPaymentMethod: () => ({ success: true, basket: basket(total) }),
      initialize: () => ({ success: true, basket: basket(total), shippingGroups: [group] }),
      saveShipping: () => ({ success: true, basket: basket(total), shippingGroups: [group] }),
      initiatePayment: () => ({
        success: true, integrationType, providerAlias: "gateway", methodAlias: "pay", invoiceId: "inv-1", sessionId: "s-1",
        supportsSessionCheck: true,
      }),
    };
    for (const [name, result] of Object.entries(answers)) {
      vi.spyOn(api, name as "initialize").mockImplementation(async () => {
        sent.push(name);
        return result() as never;
      });
    }
    vi.spyOn(api, "getState").mockImplementation(async () => state(all) as never);

    const host = new PaymentHost();
    vi.spyOn(host, "handlePaymentFlow").mockImplementation(async () => {
      host.currentAdapter = {
        render: vi.fn(),
        submit: vi.fn(async () => {
          charged.push(total);
          return { success: false, errorMessage: "Declined" };
        }),
      } as never;
    });
    engine = new CheckoutEngine({
      state: state(all),
      shippingCountries: [{ code: "US", name: "United States" }], billingCountries: [{ code: "US", name: "United States" }],
      shippingRegions: [{ regionCode: "TX", name: "Texas" }], billingRegions: [{ regionCode: "TX", name: "Texas" }],
      orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false }, storeName: "Test",
    } as unknown as CheckoutInitialPayload, api, host);
  }

  const settle = (ms: number): Promise<void> => new Promise((r) => setTimeout(r, ms));

  it.each([
    [IntegrationType.HostedFields, false], [IntegrationType.HostedFields, true], [IntegrationType.Widget, false],
    [IntegrationType.Redirect, false], [IntegrationType.DirectForm, true],
  ])("sends nothing while it is only looked at (form type %s, signed in %s)", async (type, isLoggedIn) => {
    open(type, { isLoggedIn, memberEmail: isLoggedIn ? "member@example.com" : null });

    await engine.bootstrap();
    await engine.initializeSelectedPaymentForm();
    await settle(700); // Longer than the wait before a changed form is loaded again

    // Asking which fields a form of the shop itself has changes nothing on the server
    expect(sent.filter((request) => type !== IntegrationType.DirectForm || request !== "initiatePayment")).toEqual([]);
    expect(engine.isWidgetOwnedSubmit).toBe(false); // The first press is the page's own Pay button
  });

  it("opens the payment form of an ordinary checkout by itself, without telling the server that a buyer starts", async () => {
    open(IntegrationType.HostedFields, { isAgentCheckout: false });

    await engine.bootstrap();
    await engine.initializeSelectedPaymentForm();
    await engine.submitOrder();

    expect(sent).toContain("initiatePayment");
    expect(sent).not.toContain(START);
    expect(charged).toEqual([105]);
  });

  it("asks the server first, loads the payment form at the first press and charges at the second", async () => {
    open(IntegrationType.HostedFields);

    await engine.submitOrder();

    expect(sent[0]).toBe(START);
    expect(sent).toContain("initiatePayment");
    expect(charged).toEqual([]);
    expect(engine.state.paymentError).toBeNull();

    await engine.submitOrder();
    expect(charged).toEqual([105]);
    expect(sent.filter((request) => request === START)).toHaveLength(1);
  });

  it("shows a member their own total before anything is charged", async () => {
    open(IntegrationType.HostedFields, { isLoggedIn: true, memberEmail: "member@example.com" });
    answer = () => {
      total = 95; // The member pays no tax
      return json({ success: true, isTotalChanged: true });
    };

    await engine.submitOrder();

    expect(charged).toEqual([]);
    expect(engine.state.basket.displayTotal).toBe(95);
    expect(engine.state.paymentError).toContain("$95.00");

    await engine.submitOrder();
    expect(charged).toEqual([95]);
  });

  it("does not leave for the payment page of a gateway when the total has changed", async () => {
    open(IntegrationType.Redirect);
    answer = () => {
      total = 95;
      return json({ success: true, isTotalChanged: true });
    };

    await engine.submitOrder();

    expect(sent).not.toContain("initiatePayment");
    expect(engine.state.paymentError).toContain("$95.00");
  });

  it.each([
    ["the agent is paying", () => json({ success: false, errorMessage: "This order is being paid already." }, 409), "This order is being paid already."],
    ["the server does not answer", () => json("Bad gateway", 502), ""],
  ])("does not go on when %s, and asks again at the next press", async (_name, refused, message) => {
    open(IntegrationType.HostedFields);
    answer = refused;

    await engine.submitOrder();

    expect(sent).toEqual([START]);
    expect(engine.state.paymentError).toBeTruthy();
    expect(engine.state.paymentError).toContain(message);
    expect(engine.isWaitingForBuyer).toBe(true);

    await engine.submitOrder();
    expect(sent).toEqual([START, START]);
    expect(charged).toEqual([]);
  });

  it("starts once when Pay is pressed twice", async () => {
    open(IntegrationType.HostedFields);

    await Promise.all([engine.submitOrder(), engine.submitOrder()]);

    expect(sent.filter((request) => request === START)).toHaveLength(1);
    expect(sent.filter((request) => request === "initiatePayment")).toHaveLength(1);
    expect(charged).toEqual([]);
  });

  it.each([[true, false], [false, true]])(
    "offers a wallet only when it can show the right total (signed in %s: %s)",
    async (isLoggedIn, isOffered) => {
      open(IntegrationType.HostedFields, {
        isLoggedIn,
        memberEmail: isLoggedIn ? "member@example.com" : null,
        expressConfig: { methods: [{ providerAlias: "paypal", methodAlias: "paypal", displayName: "PayPal" }], amount: 105, currency: "USD", country: "US", decimalPlaces: 2 },
      });
      vi.spyOn(engine, "isWaitingForBuyer", "get").mockReturnValue(true);
      const element = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
      element.engine = engine;
      document.body.appendChild(element);
      await element.updateComplete;

      expect(element.childElementCount > 0).toBe(isOffered);
    },
  );
});
