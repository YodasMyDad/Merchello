import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { postCharge } from "./adapters/_shared.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, ProcessPaymentResultDto } from "./types/checkout.types.js";
import type { PaymentSubmitOptions } from "./types/payment-adapter.types.js";
import * as security from "./utils/security.js";

const US = { code: "US", name: "United States" };
const TEXAS = { regionCode: "TX", name: "Texas" };
const ADDRESS = {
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
};
const CARD = {
  providerAlias: "opayo",
  methodAlias: "cards",
  displayName: "Card",
  integrationType: 10,
  isExpressCheckout: false,
};
const SAVED_CARD = {
  id: "spm-1",
  providerAlias: "stripe",
  methodType: 0,
  cardBrand: "visa",
  last4: "4242",
  expiryFormatted: "12/2030",
  isExpired: false,
  displayLabel: "Visa 4242",
  isDefault: true,
};

function basket(quantity = 1): Record<string, unknown> {
  const total = 100 * quantity;
  return {
    id: "basket-1",
    lineItems: [{ id: "li-1", sku: "S", name: "Jacket", productRootName: "Jacket", selectedOptions: [], quantity, unitPrice: 100, lineTotal: total, displayUnitPrice: 100, displayLineTotal: total, taxRate: 0, isTaxable: true, lineItemType: 0 }],
    subTotal: total, discount: 0, adjustedSubTotal: total, tax: 0, shipping: 0, paymentFee: 0, total,
    currency: "USD", currencySymbol: "$", displaySubTotal: total, displayDiscount: 0, displayTax: 0, displayShipping: 0,
    displayPaymentFee: 0, displayTotal: total, displayCurrencyCode: "USD", displayCurrencySymbol: "$",
    appliedDiscounts: [], appliedGiftCards: [], giftCardAmountApplied: 0, displayGiftCardAmountApplied: 0,
    remainingTotal: total, displayRemainingTotal: total, errors: [], isEmpty: false,
  };
}

function emptyBasket(): Record<string, unknown> {
  return { ...basket(0), lineItems: [], isEmpty: true };
}

type Answer = { status: number; body: unknown } | "lost" | "unreadable";

const unconfirmed: Answer = { status: 200, body: { success: false, status: "unconfirmed", errorMessage: "?" } };
const declined: Answer = { status: 200, body: { success: false, errorMessage: "Your card was declined." } };
const failed: Answer = { status: 500, body: { title: "An error occurred.", status: 500 } };

interface Page {
  engine: CheckoutEngine;
  pay: () => Promise<void>;
}

describe("Paying again for the same order", () => {
  let charges: Array<Record<string, unknown>> = [];
  let answers: Answer[] = [];
  let hold: Record<string, unknown> = {};
  /** The basket the server has now. It is empty once the server has finished the order. */
  let serverState: Record<string, unknown> = {};

  /** Opens the checkout like a fresh page load. Only what the browser stores survives from the page before. */
  function openPage(options: { isSaved?: boolean; quantity?: number; adapterSteps?: string[]; isBasketEmpty?: boolean } = {}): Page {
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        const url = String(input);
        if (url.includes("/payment-session/hold")) {
          return new Response(JSON.stringify(hold), { status: 200, headers: { "content-type": "application/json" } });
        }
        if (!url.includes("/process-")) {
          return new Response(JSON.stringify({ success: true, isCurrent: true }), {
            status: 200,
            headers: { "content-type": "application/json" },
          });
        }
        charges.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
        const answer = answers.shift() ?? "lost";
        if (answer === "lost") {
          throw new DOMException("The operation was aborted.", "AbortError");
        }
        return answer === "unreadable"
          ? new Response("<html>Bad gateway</html>", { status: 200, headers: { "content-type": "application/json" } })
          : new Response(JSON.stringify(answer.body), {
              status: answer.status,
              headers: { "content-type": "application/json" },
            });
      }),
    );
    const api = new CheckoutApiClient();
    let invoices = 0;
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "getState").mockImplementation(async () => serverState as never);
    vi.spyOn(api, "initiatePayment").mockImplementation(
      async () =>
        ({ success: true, integrationType: 10, providerAlias: "opayo", methodAlias: "cards", invoiceId: `inv-${++invoices}` }) as never,
    );
    const host = new PaymentHost();
    const steps = options.adapterSteps ?? [""];
    const adapter = {
      submit: async (invoiceId: string, submitOptions: PaymentSubmitOptions = {}): Promise<ProcessPaymentResultDto> => {
        let result: ProcessPaymentResultDto = { success: false };
        for (const step of steps) {
          if (step === "closed") {
            return { success: false, errorMessage: "3D Secure verification cancelled by customer." };
          }
          result = await postCharge({ invoiceId, idempotencyKey: `${submitOptions.idempotencyKey}${step}` }, submitOptions);
        }
        return result;
      },
    };
    vi.spyOn(host, "handlePaymentFlow").mockImplementation(async () => {
      host.currentAdapter = adapter as never;
    });
    const payload = {
      state: {
        stateVersion: "v1",
        basket: options.isBasketEmpty ? emptyBasket() : basket(options.quantity),
        billingAddress: ADDRESS,
        shippingAddress: ADDRESS,
        email: "jane@example.com",
        shippingSameAsBilling: true,
        shippingGroups: [],
        selectedShippingOptions: {},
        selectedDeliveryDates: {},
        paymentMethods: options.isSaved ? [] : [CARD],
        savedPaymentMethods: options.isSaved ? [SAVED_CARD] : [],
        isLoggedIn: options.isSaved ?? false,
        requiresShipping: false,
        isDigitalOnly: true,
        defaultCountryCode: "US",
        defaultRegionCode: "TX",
      },
      shippingCountries: [US],
      billingCountries: [US],
      shippingRegions: [TEXAS],
      billingRegions: [TEXAS],
      orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
      storeName: "Test",
    } as unknown as CheckoutInitialPayload;
    const engine = new CheckoutEngine(payload, api, host);
    return { engine, pay: () => engine.submitOrder() };
  }

  const keys = (): unknown[] => charges.map((c) => c.idempotencyKey);

  afterEach(() => {
    charges = [];
    answers = [];
    hold = {};
    serverState = {};
    sessionStorage.clear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  for (const isSaved of [false, true]) {
    const kind = isSaved ? "saved card" : "new card";

    for (const [name, answer] of [
      ["the connection is lost", "lost"],
      ["the server fails", failed],
      ["the answer is unreadable", "unreadable"],
      ["the gateway gave no clear answer", unconfirmed],
    ] as Array<[string, Answer]>) {
      it(`${kind}: says the payment is being checked, and sends nothing until the shopper decides, when ${name}`, async () => {
        answers = [answer];
        const page = openPage({ isSaved });

        await page.pay();
        await page.pay();

        expect(charges).toHaveLength(1);
        expect(page.engine.state.paymentError).toContain("still being processed");
        expect(page.engine.isPaymentGivenUp).toBe(true);
        expect(page.engine.canPayAnotherWay).toBe(true);
        page.engine.dispose();
      });
    }

    it(`${kind}: uses the same key again after a lost answer, also after a reload`, async () => {
      answers = ["lost", failed, { status: 200, body: { success: false, errorMessage: "Declined." } }];
      const first = openPage({ isSaved });
      await first.pay();
      await first.engine.payAnotherWay();
      await first.pay();
      first.engine.dispose();

      const reloaded = openPage({ isSaved });
      await reloaded.pay();

      expect(charges).toHaveLength(3);
      expect(keys()[0]).toBeTruthy();
      expect(new Set(keys()).size).toBe(1);
      reloaded.engine.dispose();
    });

    it(`${kind}: uses a new key after a decline, and says it was declined`, async () => {
      answers = [declined, declined];
      const page = openPage({ isSaved });

      await page.pay();
      expect(page.engine.state.paymentError).toBe("Your card was declined.");
      expect(page.engine.isPaymentGivenUp).toBe(false);
      await page.pay();

      expect(new Set(keys()).size).toBe(2);
      page.engine.dispose();
    });

    it(`${kind}: keeps the key when the server refuses the retry because of the earlier payment`, async () => {
      answers = ["lost", { status: 400, body: { success: false, errorMessage: "Still being processed." } }, declined];
      const page = openPage({ isSaved });
      await page.pay();
      await page.engine.payAnotherWay();
      await page.pay();
      await page.pay();

      expect(charges).toHaveLength(3);
      expect(new Set(keys()).size).toBe(1);
      page.engine.dispose();
    });

    it(`${kind}: uses a new key when the order changed`, async () => {
      answers = ["lost", declined];
      const first = openPage({ isSaved });
      await first.pay();
      first.engine.dispose();

      const changed = openPage({ isSaved, quantity: 2 });
      await changed.pay();

      expect(new Set(keys()).size).toBe(2);
      changed.engine.dispose();
    });

    it(`${kind}: starts a new payment once the gateway could not find the first one twice`, async () => {
      answers = [unconfirmed, unconfirmed, declined];
      const page = openPage({ isSaved });
      await page.pay();
      await page.engine.payAnotherWay();
      await page.pay();
      await page.engine.payAnotherWay();
      await page.pay();

      const [first, second, third] = keys();
      expect(second).toBe(first);
      expect(third).not.toBe(first);
      page.engine.dispose();
    });
  }

  it("keeps the key while the server still holds the first payment", async () => {
    answers = [unconfirmed, unconfirmed, declined];
    const page = openPage();
    await page.pay();
    await page.engine.payAnotherWay();
    await page.pay();
    hold = { isHeld: true, message: "Still being processed.", canPayAnotherWay: false };
    await page.engine.payAnotherWay();
    await page.pay();

    expect(new Set(keys()).size).toBe(1);
    page.engine.dispose();
  });

  it("does not reuse the key of a card check that the shopper closed", async () => {
    answers = [{ status: 200, body: { success: false, status: "requiresAction" } }, declined];
    const page = openPage({ adapterSteps: ["", "closed"] });
    await page.pay();
    expect(page.engine.isPaymentGivenUp).toBe(false);
    await page.pay();

    expect(new Set(keys()).size).toBe(2);
    page.engine.dispose();
  });

  it("uses the same keys again when the answer after the card check is lost", async () => {
    const check: Answer = { status: 200, body: { success: false, status: "requiresAction" } };
    answers = [check, "lost", check, declined];
    const first = openPage({ adapterSteps: ["", "-3ds"] });
    await first.pay();
    expect(first.engine.isPaymentGivenUp).toBe(true);
    first.engine.dispose();

    const reloaded = openPage({ adapterSteps: ["", "-3ds"] });
    await reloaded.pay();

    const [firstKey, firstCheck, secondKey, secondCheck] = keys();
    expect(firstCheck).toBe(`${firstKey}-3ds`);
    expect(secondKey).toBe(firstKey);
    expect(secondCheck).toBe(firstCheck);
    reloaded.engine.dispose();
  });

  describe("when the server finished the order but its answer was lost", () => {
    const RETURN_URL = /\/checkout\/return\?invoiceId=inv-1&provider=opayo$/;
    let redirect: ReturnType<typeof vi.spyOn>;

    beforeEach(() => {
      redirect = vi.spyOn(security, "safeRedirect").mockImplementation(() => undefined);
    });

    it("takes the shopper to the page that looks the payment up, not to an empty basket", async () => {
      answers = ["lost"];
      serverState = { basket: emptyBasket() };
      const page = openPage();
      await page.pay();

      expect(redirect).toHaveBeenCalledTimes(1);
      expect(redirect.mock.calls[0]?.[0]).toMatch(RETURN_URL);
      page.engine.dispose();
    });

    it("does the same when the payment came through while the shopper decided to pay another way", async () => {
      answers = ["lost"];
      const page = openPage();
      await page.pay();
      expect(redirect).not.toHaveBeenCalled();

      serverState = { basket: emptyBasket() };
      await page.engine.payAnotherWay();

      expect(redirect).toHaveBeenCalledTimes(1);
      expect(redirect.mock.calls[0]?.[0]).toMatch(RETURN_URL);
      expect(charges).toHaveLength(1);
      page.engine.dispose();
    });

    it("keeps saying that a saved card is being checked when it came through meanwhile", async () => {
      answers = ["lost"];
      const page = openPage({ isSaved: true });
      await page.pay();

      serverState = { basket: emptyBasket() };
      await page.engine.payAnotherWay();

      expect(page.engine.state.paymentError).toContain("still being processed");
      expect(charges).toHaveLength(1);
      page.engine.dispose();
    });

    it("does the same after a reload, but only once", async () => {
      answers = ["lost"];
      const first = openPage();
      await first.pay();
      expect(redirect).not.toHaveBeenCalled(); // The basket is still there, so the shopper stays
      first.engine.dispose();

      for (let visit = 0; visit < 2; visit++) {
        const reloaded = openPage({ isBasketEmpty: true });
        await reloaded.engine.bootstrap();
        reloaded.engine.dispose();
      }

      expect(redirect).toHaveBeenCalledTimes(1);
      expect(redirect.mock.calls[0]?.[0]).toMatch(RETURN_URL);
    });

    for (const [name, answer] of [
      ["was declined", declined],
      ["is pending", { status: 200, body: { success: true, status: "pending" } }],
    ] as Array<[string, Answer]>) {
      it(`leaves an empty basket alone when the last payment ${name}`, async () => {
        answers = [answer];
        const first = openPage();
        await first.pay();
        first.engine.dispose();
        redirect.mockClear();

        const later = openPage({ isBasketEmpty: true });
        await later.engine.bootstrap();

        expect(redirect).not.toHaveBeenCalled();
        later.engine.dispose();
      });
    }

    it("says that the payment is being checked when the order is not known, as for a saved card", async () => {
      answers = ["lost"];
      serverState = { basket: emptyBasket() };
      const page = openPage({ isSaved: true });
      await page.pay();
      const checkout = new MerchelloCheckoutElement();
      checkout.engine = page.engine;
      document.body.append(checkout);
      await checkout.updateComplete;

      expect(checkout.textContent).toContain("still being processed");
      expect(checkout.textContent).not.toContain("Add items");
      checkout.remove();
      page.engine.dispose();
    });
  });

  it("does not call a rate limit an unconfirmed payment, but keeps the key", async () => {
    answers = [{ status: 429, body: { success: false, errorMessage: "Too many attempts." } }, declined];
    const page = openPage();
    await page.pay();
    expect(page.engine.state.paymentError).toBe("Too many attempts.");
    expect(page.engine.isPaymentGivenUp).toBe(false);
    await page.pay();

    expect(new Set(keys()).size).toBe(1);
    page.engine.dispose();
  });
});
