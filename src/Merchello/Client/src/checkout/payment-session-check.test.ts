import { readFileSync } from "node:fs";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutShippingOptionDto, PaymentSessionResultDto } from "./types/checkout.types.js";

const STANDARD = { selectionKey: "so:std", name: "Standard", cost: 5, allowsDeliveryDateSelection: false };
const EXPRESS = { selectionKey: "so:exp", name: "Express", cost: 15, allowsDeliveryDateSelection: false };
const SAME_PRICE = { selectionKey: "so:same", name: "Locker", cost: 5, allowsDeliveryDateSelection: false };

function address(postalCode = "78701") {
  return {
    name: "Jane Buyer",
    email: "jane@example.com",
    addressOne: "123 Market St",
    townCity: "Austin",
    countyState: "Texas",
    regionCode: "TX",
    postalCode,
    country: "United States",
    countryCode: "US",
    phone: "555-0100",
  };
}

function basket(displayTotal: number) {
  return {
    id: "b-1",
    lineItems: [
      {
        id: "li-1", sku: "S", name: "Jacket", productRootName: "Jacket", selectedOptions: [], quantity: 1, unitPrice: 100,
        lineTotal: 100, displayUnitPrice: 100, displayLineTotal: 100, taxRate: 0, isTaxable: true, lineItemType: 0,
      },
    ],
    subTotal: 100, discount: 0, adjustedSubTotal: 100, tax: 0, shipping: displayTotal - 100, paymentFee: 0,
    total: displayTotal, currency: "USD", currencySymbol: "$", displaySubTotal: 100, displayDiscount: 0, displayTax: 0,
    displayShipping: displayTotal - 100, displayPaymentFee: 0, displayTotal, formattedDisplayTotal: `$${displayTotal}.00`,
    displayCurrencyCode: "USD", displayCurrencySymbol: "$", appliedDiscounts: [], appliedGiftCards: [],
    giftCardAmountApplied: 0, displayGiftCardAmountApplied: 0, remainingTotal: displayTotal,
    displayRemainingTotal: displayTotal, errors: [], isEmpty: false,
  };
}

const group = (selected: string) => ({
  groupId: "g1", groupName: "Shipment", lineItems: [], shippingOptions: [STANDARD, EXPRESS, SAME_PRICE], selectedShippingOptionId: selected,
});

const method = (integrationType: number) => ({
  providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType, isExpressCheckout: false,
});

/**
 * A pretend server that remembers what each payment session was opened for, so the check endpoint can answer honestly
 * and a charge can be compared with the order at that moment.
 */
class FakeServer {
  public total = 105;
  public postcode = "78701";
  public email = "jane@example.com";
  public selection = "so:std";
  public readonly log: string[] = [];
  public readonly sessions = new Map<string, string>();
  public shippingGate: Promise<void> | null = null;
  public checkResponse: (() => Response | Promise<Response>) | null = null;
  public redirectUrl: string | null = null;
  private _count = 0;

  public get order(): string {
    return [this.total, this.postcode, this.email, this.selection].join("|");
  }

  public get charges(): string[] {
    return this.log.filter((entry) => entry.startsWith("charge"));
  }

  public openSession(integrationType: number): PaymentSessionResultDto {
    const invoiceId = `inv-${++this._count}`;
    this.sessions.set(invoiceId, this.order);
    this.log.push(`open:${invoiceId}`);
    return {
      success: true, integrationType, providerAlias: "gateway", methodAlias: "pay", invoiceId, sessionId: `s-${invoiceId}`,
      redirectUrl: integrationType === IntegrationType.Redirect ? `https://pay.example/${invoiceId}` : null,
    } as PaymentSessionResultDto;
  }

  public charge(invoiceId: string): void {
    this.log.push(`charge:${invoiceId}:${this.sessions.get(invoiceId) === this.order ? "matches" : "STALE"}`);
  }
}

const settle = (ms: number): Promise<void> => new Promise((resolve) => setTimeout(resolve, ms));

describe("payment session check before charging", () => {
  let server: FakeServer;
  let engine: CheckoutEngine;
  let host: PaymentHost;
  let api: CheckoutApiClient;

  beforeEach(() => {
    server = new FakeServer();
    vi.stubGlobal(
      "fetch",
      vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
        if (!String(input).includes("/payment-session/check")) {
          return new Response("{}", { status: 200, headers: { "content-type": "application/json" } });
        }
        const body = JSON.parse(String(init?.body)) as { invoiceId: string; sessionId: string; providerAlias: string };
        server.log.push(`check:${body.invoiceId}`);
        expect(body.sessionId).toBe(`s-${body.invoiceId}`);
        return (
          (await server.checkResponse?.()) ??
          new Response(JSON.stringify({ isCurrent: server.sessions.get(body.invoiceId) === server.order }), {
            status: 200,
            headers: { "content-type": "application/json" },
          })
        );
      }),
    );
  });

  afterEach(() => {
    engine?.dispose();
    sessionStorage.clear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  function start(integrationType: number = IntegrationType.HostedFields, overrides: Record<string, unknown> = {}): void {
    api = new CheckoutApiClient();
    const save = (p: { email: string; shippingAddress: { postalCode?: string | null } }): void => {
      server.email = p.email;
      server.postcode = p.shippingAddress.postalCode ?? "";
    };
    vi.spyOn(api, "saveAddresses").mockImplementation(async (p) => {
      save(p as never);
      return { success: true, basket: basket(server.total) } as never;
    });
    vi.spyOn(api, "captureAddress").mockImplementation(async (p) => {
      save(p as never);
      return { success: true } as never;
    });
    vi.spyOn(api, "captureEmail").mockImplementation(async (email) => {
      server.email = email;
      return { success: true } as never;
    });
    vi.spyOn(api, "getState").mockResolvedValue({} as never);
    vi.spyOn(api, "initialize").mockImplementation(async (p) => {
      server.postcode = p.postalCode ?? "";
      return { success: true, basket: basket(server.total), shippingGroups: [group(server.selection)] } as never;
    });
    vi.spyOn(api, "saveShipping").mockImplementation(async (p) => {
      const gate = server.shippingGate;
      server.shippingGate = null;
      await gate;
      server.selection = p.selections.g1!;
      server.total = server.selection === "so:exp" ? server.total - (server.total % 100) + 15 : server.total;
      return { success: true, basket: basket(server.total), shippingGroups: [group(server.selection)] } as never;
    });
    vi.spyOn(api, "initiatePayment").mockImplementation(async () => server.openSession(integrationType));

    host = new PaymentHost();
    const adapter = {
      render: vi.fn(),
      submit: vi.fn(async (invoiceId: string) => {
        server.charge(invoiceId);
        return { success: false, errorMessage: "Declined" };
      }),
    };
    vi.spyOn(host, "handlePaymentFlow").mockImplementation(async () => {
      host.currentAdapter = adapter as never;
    });

    engine = new CheckoutEngine(
      {
        state: {
          stateVersion: "v1", basket: basket(server.total), billingAddress: address(), shippingAddress: address(),
          email: "jane@example.com", shippingSameAsBilling: true, shippingGroups: [group("so:std")],
          selectedShippingOptions: { g1: "so:std" }, selectedDeliveryDates: {}, paymentMethods: [method(integrationType)],
          savedPaymentMethods: [], isLoggedIn: false, requiresShipping: true, isDigitalOnly: false, defaultCountryCode: "US",
          defaultRegionCode: "TX", ...overrides,
        },
        shippingCountries: [{ code: "US", name: "United States" }],
        billingCountries: [{ code: "US", name: "United States" }],
        shippingRegions: [{ regionCode: "TX", name: "Texas" }],
        billingRegions: [{ regionCode: "TX", name: "Texas" }],
        orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
        storeName: "Test",
      } as unknown as CheckoutInitialPayload,
      api,
      host,
    );
  }

  it("charges an unchanged order once, after checking it", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    await engine.submitOrder();

    expect(server.log).toEqual(["open:inv-1", "check:inv-1", "charge:inv-1:matches"]);
    expect(engine.state.paymentError).toBe("Declined");
  });

  it.each([
    ["postcode", async (): Promise<void> => engine.updateAddressField("shipping", "postalCode", "78702")],
    ["email", async (): Promise<void> => {
      engine.setEmail("jane.buyer@example.com");
      await engine.onEmailBlur();
    }],
    ["delivery at the same price", (): Promise<void> => engine.selectShippingOption("g1", SAME_PRICE as CheckoutShippingOptionDto)],
    ["delivery at a new price", (): Promise<void> => engine.selectShippingOption("g1", EXPRESS as CheckoutShippingOptionDto)],
  ])("never charges a session opened before the %s changed", async (_name, change) => {
    for (const waitMs of [0, 1200]) {
      start();
      await engine.initializeSelectedPaymentForm();
      await change();
      await engine.captureCurrentAddresses();
      await settle(waitMs);

      await engine.submitOrder();
      if (server.charges.length === 0) {
        // Asked to check the new form first
        expect(engine.state.phase).toBe("idle");
        expect(engine.state.paymentError).toContain("You haven't been charged");
        await engine.submitOrder();
      }

      expect(server.charges).toHaveLength(1);
      expect(server.charges[0]).toMatch(/^charge:inv-[2-9]:matches$/);
      engine.dispose();
      server = new FakeServer();
    }
  });

  it("quotes delivery for a postcode typed just before Pay, and asks again when that changes the total", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    server.total = 112;
    engine.updateAddressField("shipping", "postalCode", "78702");

    await engine.submitOrder();

    expect(api.initialize).toHaveBeenCalledTimes(1);
    expect(server.charges).toEqual([]);
    expect(engine.state.basket.displayTotal).toBe(112);
    expect(engine.state.paymentError).toContain("$112.00");
    await engine.submitOrder();
    expect(server.charges).toEqual(["charge:inv-2:matches"]);
  });

  it("never quotes delivery for an older address than the one just saved, which would undo the shopper's correction", async () => {
    start();
    let release!: () => void;
    const slowSave = new Promise<void>((resolve) => {
      release = resolve;
    });
    vi.mocked(api.captureEmail).mockImplementationOnce(async () => {
      await slowSave;
      return { success: true } as never;
    });
    engine.setEmail("jane.buyer@example.com");
    const emailSaved = engine.onEmailBlur();
    const quoted = engine.recalculateShipping(); // waits behind the email
    engine.updateAddressField("shipping", "postalCode", "78702");
    release();
    await Promise.all([emailSaved, quoted]);

    expect(vi.mocked(api.initialize).mock.calls.map(([payload]) => payload.postalCode)).toEqual(["78702"]);
  });

  it("gets the delivery quote for a postcode just typed before it opens the payment form, not after", async () => {
    start();
    engine.updateAddressField("shipping", "postalCode", "78702"); // saving a new postcode clears the saved delivery choice
    vi.mocked(api.captureAddress).mockImplementationOnce(async () => {
      server.postcode = "78702";
      server.selection = "";
      return { success: true } as never;
    });
    vi.mocked(api.initialize).mockImplementation(async (p) => {
      server.postcode = p.postalCode ?? "";
      server.selection = "so:std";
      return { success: true, basket: basket(server.total), shippingGroups: [group("so:std")] } as never;
    });
    await engine.initializeSelectedPaymentForm();
    await settle(500);

    await engine.submitOrder();

    expect(api.initialize).toHaveBeenCalledTimes(1);
    expect(server.log).toEqual(["open:inv-1", "check:inv-1", "charge:inv-1:matches"]);
  });

  it("does not open the payment form when the new postcode cannot be delivered to", async () => {
    start();
    engine.updateAddressField("shipping", "postalCode", "99999");
    vi.mocked(api.initialize).mockResolvedValue({ success: false, message: "We don't deliver there", shippingGroups: [] } as never);

    await engine.initializeSelectedPaymentForm();

    expect(server.log).toEqual([]);
    expect(engine.state.isPaymentFormInitializing).toBe(false);
    expect(engine.state.phase).toBe("idle");
    expect(engine.state.shippingError).toContain("We don't deliver there");
  });

  it("does not submit the empty card form that replaced the one the shopper filled in", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    engine.updateAddressField("shipping", "postalCode", "78702");
    await engine.captureCurrentAddresses(); // saved, so the old form is gone and the new one is still on its way

    await engine.submitOrder();

    expect(server.charges).toEqual([]);
    expect(engine.state.phase).toBe("idle");
    expect(engine.state.paymentError).toContain("we've reloaded the payment form");
    await engine.submitOrder();
    expect(server.charges).toHaveLength(1);
    expect(server.charges[0]).toMatch(/:matches$/);
  });

  it("waits for a delivery save in flight, shows the new total and charges only after a second press", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    let release!: () => void;
    server.shippingGate = new Promise<void>((resolve) => {
      release = resolve;
    });
    void engine.selectShippingOption("g1", EXPRESS as CheckoutShippingOptionDto);
    await settle(10);
    expect(engine.isBusy).toBe(true); // the Pay button is off; Enter or a script can still submit

    const submitted = engine.submitOrder();
    await settle(20);
    expect(server.charges).toEqual([]);
    release();
    await submitted;

    expect(server.charges).toEqual([]);
    expect(engine.state.paymentError).toContain("$115.00");
    expect(engine.isBusy).toBe(false);
    await engine.submitOrder();
    expect(server.charges).toEqual(["charge:inv-2:matches"]);
  });

  it.each([
    ["the network fails", (): Response => { throw new TypeError("Failed to fetch"); }],
    ["the server fails", (): Response => new Response("<html>", { status: 502 })],
    ["the answer is unreadable", (): Response => new Response(JSON.stringify({ success: true }), { status: 200 })],
  ])("charges nothing when the check fails because %s, and can be tried again", async (_name, respond) => {
    start();
    await engine.initializeSelectedPaymentForm();
    server.checkResponse = respond;

    await engine.submitOrder();
    expect(server.charges).toEqual([]);
    expect(engine.state.phase).toBe("idle");
    expect(engine.state.paymentError).toContain("you haven't been charged");

    server.checkResponse = null;
    await engine.submitOrder();
    expect(server.charges).toEqual(["charge:inv-1:matches"]);
  });

  it("shows the server's reason, and opens no new session, while an earlier payment is still confirming", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    server.checkResponse = () =>
      new Response(JSON.stringify({ isCurrent: false, errorMessage: "Your earlier payment is still being processed" }), { status: 200 });

    await engine.submitOrder();

    expect(server.log).toEqual(["open:inv-1", "check:inv-1"]);
    expect(engine.state.paymentError).toBe("Your earlier payment is still being processed");
  });

  it("keeps the reason when the replacement session cannot be opened, and recovers on the next press", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    server.sessions.set("inv-1", "something else");
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({ success: false, errorMessage: "Out of stock" } as never);

    await engine.submitOrder();
    expect(server.charges).toEqual([]);
    expect(engine.state.paymentError).toBe("Out of stock");

    await engine.submitOrder();
    // This press loads the form. It is empty, so nothing is charged before the shopper has filled it in.
    expect(server.charges).toEqual([]);
    expect(engine.state.paymentError).toContain("we've reloaded the payment form");

    await engine.submitOrder();
    expect(server.charges).toEqual(["charge:inv-2:matches"]);
  });

  it("does not reload the form without end when the server keeps saying that an unchanged order changed", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    server.checkResponse = () => new Response(JSON.stringify({ isCurrent: false }), { status: 200 });

    await engine.submitOrder();
    expect(engine.state.paymentError).toContain("we've reloaded the payment form");
    for (let press = 0; press < 2; press++) {
      await engine.submitOrder();
      expect(engine.state.paymentError).toContain("Please reload the page and try again");
      expect(engine.state.phase).toBe("idle");
    }
    // The form was replaced once, so the card typed after that is still there
    expect(server.log.filter((entry) => entry.startsWith("open"))).toEqual(["open:inv-1", "open:inv-2"]);
    expect(server.charges).toEqual([]);

    server.checkResponse = null;
    await engine.submitOrder();
    expect(server.charges).toEqual(["charge:inv-2:matches"]);
  });

  it("reloads the form again for a real change after the check passed, and for another total", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    const changeInAnotherTab = (total: number): void => {
      server.sessions.forEach((_, invoiceId) => server.sessions.set(invoiceId, "changed"));
      server.total = total;
      vi.mocked(api.getState).mockResolvedValue({
        basket: basket(total), requiresShipping: true, shippingGroups: [group("so:std")], selectedShippingOptions: { g1: "so:std" },
        selectedDeliveryDates: {}, paymentMethods: engine.state.paymentMethods, savedPaymentMethods: [], isLoggedIn: false, appliedGiftCards: [],
      } as never);
    };

    changeInAnotherTab(105);
    await engine.submitOrder();
    expect(engine.state.paymentError).toContain("we've reloaded the payment form");
    changeInAnotherTab(120);
    await engine.submitOrder();
    expect(engine.state.paymentError).toContain("we've reloaded the payment form");
    expect(engine.state.paymentError).toContain("$120.00");
    await engine.submitOrder();
    expect(server.charges).toHaveLength(1);
    changeInAnotherTab(120);
    await engine.submitOrder();
    expect(engine.state.paymentError).toContain("we've reloaded the payment form");
  });

  it("charges once on a double click", async () => {
    start();
    await engine.initializeSelectedPaymentForm();
    await Promise.all([engine.submitOrder(), engine.submitOrder()]);
    expect(server.charges).toEqual(["charge:inv-1:matches"]);
  });

  it("opens a redirect page for the current order only, and asks first when the total changed", async () => {
    start(IntegrationType.Redirect);
    vi.mocked(api.saveAddresses).mockImplementationOnce(async () => {
      server.total = 109;
      return { success: true, basket: basket(109) } as never;
    });

    await engine.submitOrder();
    expect(server.log).toEqual([]);
    expect(engine.state.paymentError).toContain("$109.00");

    await engine.submitOrder();
    expect(server.log).toEqual(["open:inv-1"]);
    expect(server.sessions.get("inv-1")).toBe(server.order);
  });

  it("asks before charging a saved card a different total, and never sends an invoice made for old details", async () => {
    start(IntegrationType.HostedFields, {
      isLoggedIn: true,
      savedPaymentMethods: [
        { id: "spm-1", providerAlias: "gateway", methodType: 0, isExpired: false, displayLabel: "Visa", isDefault: true },
      ],
    });
    const sentInvoices: Array<string | null | undefined> = [];
    vi.spyOn(api, "processSavedPayment").mockImplementation(async (request) => {
      sentInvoices.push(request.invoiceId);
      return { success: false, invoiceId: `saved-${sentInvoices.length}`, errorMessage: "Declined" } as never;
    });
    expect(engine.state.selectedSavedMethodId).toBe("spm-1");

    server.total = 120;
    await engine.submitOrder();
    expect(sentInvoices).toEqual([]);
    expect(engine.state.paymentError).toContain("$120.00");

    await engine.submitOrder();
    await engine.submitOrder();
    engine.updateAddressField("shipping", "postalCode", "78702");
    await settle(1200);
    await engine.submitOrder();
    expect(sentInvoices).toEqual([undefined, "saved-1", undefined]);
  });

  describe("widgets that charge on their own (PayPal, Shop Pay, Braintree local)", () => {
    it("lets an unchanged order through", async () => {
      start(IntegrationType.Widget);
      await engine.initializeSelectedPaymentForm();
      await expect(host.flushPendingCheckoutData()).resolves.toBe(true);
      expect(host.beginExternalSubmit()).toBe(true);
      expect(server.log).toEqual(["open:inv-1", "check:inv-1"]);
    });

    it("saves pending edits before the wallet opens, then stops it and reloads the widget", async () => {
      start(IntegrationType.Widget);
      await engine.initializeSelectedPaymentForm();
      engine.updateAddressField("shipping", "postalCode", "78702");

      await expect(host.flushPendingCheckoutData()).rejects.toThrow("You haven't been charged");
      await settle(1200);

      expect(server.postcode).toBe("78702");
      expect(engine.state.paymentSession?.invoiceId).not.toBe("inv-1");
      await expect(host.flushPendingCheckoutData()).resolves.toBe(true);
      expect(host.beginExternalSubmit()).toBe(true);
    });

    it("refuses to start while an edit is unsaved or saving, and works once it is saved", async () => {
      start(IntegrationType.Widget);
      await engine.initializeSelectedPaymentForm();
      engine.updateAddressField("shipping", "postalCode", "78702");

      expect(host.beginExternalSubmit()).toBe(false);
      expect(engine.state.paymentError).toContain("saving your latest changes");
      await settle(1200);

      expect(host.beginExternalSubmit()).toBe(true);
      expect(server.sessions.get(engine.state.paymentSession!.invoiceId!)).toBe(server.order);
    });
  });
});

describe("payment check messages", () => {
  const here = dirname(fileURLToPath(import.meta.url));
  const engineSource = readFileSync(resolve(here, "engine/checkout-engine.ts"), "utf8");
  const english = JSON.parse(
    readFileSync(resolve(here, "../../../../Merchello.Core/Localization/Resources/checkout.en.json"), "utf8"),
  ) as Record<string, string>;

  // LocalizationIntegrationTests (C#) checks that every other language has the same keys and placeholders as English
  it.each([
    "checkout.savingLatestChanges",
    "checkout.totalChangedPayAgain",
    "checkout.orderDetailsChangedPayAgain",
    "checkout.paymentCheckFailed",
    "checkout.paymentCheckKeepsFailing",
    "checkout.widgetOrderChangedPayAgain",
    "checkout.saveChangesFailed",
    "checkout.paymentFormReloaded",
  ])("%s can be translated and matches the text in the engine", (key) => {
    expect(english[key]).toBeTruthy();
    expect(engineSource).toContain(`"${key}"`);
    expect(engineSource).toContain(JSON.stringify(english[key]));
  });
});
