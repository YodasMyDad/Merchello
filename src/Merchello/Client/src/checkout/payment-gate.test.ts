/**
 * The gate in front of every charge: Pay button, saved cards and wallets. The fake server remembers what each payment
 * session was opened for, so every charge can be compared with the order at that moment.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import braintreeLocalPaymentAdapter from "./adapters/braintree-local-payment-adapter.js";
import paypalUnifiedAdapter from "./adapters/paypal-unified-adapter.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import "./components/merchello-checkout.js";
import "./components/merchello-payment-section.js";
import type { MerchelloPaymentSectionElement } from "./components/merchello-payment-section.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutShippingOptionDto, PaymentSessionResultDto } from "./types/checkout.types.js";
import type { ExpressCheckoutConfigDto, ExpressCheckoutMethodDto } from "./types/checkout.types.js";

const STANDARD = { selectionKey: "so:std", name: "Standard", cost: 5, allowsDeliveryDateSelection: false };
const LOCKER = { selectionKey: "so:locker", name: "Locker", cost: 5, allowsDeliveryDateSelection: false };

const address = (over: Record<string, unknown> = {}) => ({
  name: "Jane Buyer", email: "jane@example.com", addressOne: "123 Market St", townCity: "Austin", countyState: "Texas",
  regionCode: "TX", postalCode: "78701", country: "United States", countryCode: "US", phone: "555-0100", ...over,
});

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

const group = (selected: string) => ({
  groupId: "g1", groupName: "Shipment", lineItems: [], shippingOptions: [STANDARD, LOCKER], selectedShippingOptionId: selected,
});

/** Remembers what each session was opened for, exactly like the real check endpoint. */
class FakeServer {
  public total = 105;
  public street = "123 Market St";
  public postcode = "78701";
  public email = "jane@example.com";
  public selection = "so:std";
  public readonly log: string[] = [];
  public readonly sessions = new Map<string, string>();
  public checkGate: Promise<void> | null = null;
  public checkStatus: number | null = null;
  public supportsCheck = true;
  private _count = 0;

  /** Mirrors CheckoutPaymentStateFingerprint: the street is not part of it. */
  public get order(): string {
    return [this.total, this.postcode, this.email, this.selection].join("|");
  }
  public get charges(): string[] {
    return this.log.filter((e) => e.startsWith("charge"));
  }
  public open(integrationType: number): PaymentSessionResultDto {
    const invoiceId = `inv-${++this._count}`;
    this.sessions.set(invoiceId, this.order);
    this.log.push(`open:${invoiceId}`);
    return { success: true, integrationType, providerAlias: "gateway", methodAlias: "pay", invoiceId, sessionId: `s-${invoiceId}`, supportsSessionCheck: this.supportsCheck } as PaymentSessionResultDto;
  }
  public charge(invoiceId: string): void {
    this.log.push(`charge:${invoiceId}:${this.sessions.get(invoiceId) === this.order ? "matches" : "STALE"}`);
  }
}

/**
 * Lets the page's own clock run on by this many milliseconds, and finishes everything that starts meanwhile. Timers are
 * fake in this file, so a busy computer cannot make a delay of the page end too early or too late.
 */
async function settle(ms: number): Promise<void> {
  for (let left = ms; left >= 0; left -= CLOCK_STEP) {
    await vi.advanceTimersByTimeAsync(Math.min(left, CLOCK_STEP));
    // Fake answers of the server need a few turns, but no time.
    for (let turn = 0; turn < 5; turn++) await new Promise((resolve) => setImmediate(resolve));
  }
}
const CLOCK_STEP = 50;
function gate(): { promise: Promise<void>; open: () => void } {
  let open!: () => void;
  const promise = new Promise<void>((r) => (open = r));
  return { promise, open };
}

describe("payment gate", () => {
  let server: FakeServer;
  let engine: CheckoutEngine;
  let host: PaymentHost;
  let api: CheckoutApiClient;
  let adapter: { render: ReturnType<typeof vi.fn>; submit: ReturnType<typeof vi.fn> };
  /** True once the shopper has typed a card into the form that is mounted now. */
  let isCardTyped = false;

  beforeEach(() => {
    vi.useFakeTimers({ toFake: ["setTimeout", "clearTimeout"] });
    vi.stubGlobal("requestAnimationFrame", (draw: (time: number) => void) => void setImmediate(() => draw(0)));
    server = new FakeServer();
    isCardTyped = false;
    Element.prototype.scrollIntoView = vi.fn();
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const json = (body: unknown, status = 200): Response =>
        new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
      if (String(input).includes("/express-payment-intent")) {
        server.log.push("express-order");
        return json({ success: true, paymentIntentId: "PAYPAL-1" });
      }
      if (!String(input).includes("/payment-session/check")) return json({});
      if (server.checkStatus) return json({ title: "Not Found", status: server.checkStatus }, server.checkStatus);
      const body = JSON.parse(String(init?.body)) as { invoiceId: string };
      const isCurrent = server.sessions.get(body.invoiceId) === server.order;
      server.log.push(`check:${body.invoiceId}`);
      await server.checkGate;
      return json({ isCurrent });
    }));
  });

  afterEach(() => {
    engine?.dispose();
    sessionStorage.clear();
    document.body.replaceChildren();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  function start(integrationType: number, overrides: Record<string, unknown> = {}): void {
    api = new CheckoutApiClient();
    const save = (p: { email: string; shippingAddress: { addressOne?: string | null; postalCode?: string | null } }): void => {
      server.email = p.email;
      server.street = p.shippingAddress.addressOne ?? "";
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
      server.selection = p.selections.g1!;
      return { success: true, basket: basket(server.total), shippingGroups: [group(server.selection)] } as never;
    });
    vi.spyOn(api, "initiatePayment").mockImplementation(async () => server.open(integrationType));

    host = new PaymentHost();
    adapter = {
      render: vi.fn(),
      submit: vi.fn(async (invoiceId: string) => {
        if (!isCardTyped) return { success: false, errorMessage: "Your card number is incomplete." };
        server.charge(invoiceId);
        return { success: false, errorMessage: "Declined" };
      }),
    };
    vi.spyOn(host, "handlePaymentFlow").mockImplementation(async () => {
      isCardTyped = false; // a new form is an empty form
      host.currentAdapter = adapter as never;
    });
    engine = new CheckoutEngine({
      state: {
        stateVersion: "v1", basket: basket(server.total), billingAddress: address(), shippingAddress: address(),
        email: "jane@example.com", shippingSameAsBilling: true, shippingGroups: [group("so:std")],
        selectedShippingOptions: { g1: "so:std" }, selectedDeliveryDates: {},
        paymentMethods: [{ providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType, isExpressCheckout: false }],
        savedPaymentMethods: [], isLoggedIn: false, requiresShipping: true, isDigitalOnly: false, defaultCountryCode: "US",
        defaultRegionCode: "TX", ...overrides,
      },
      shippingCountries: [{ code: "US", name: "United States" }], billingCountries: [{ code: "US", name: "United States" }],
      shippingRegions: [{ regionCode: "TX", name: "Texas" }], billingRegions: [{ regionCode: "TX", name: "Texas" }],
      orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false }, storeName: "Test",
    } as unknown as CheckoutInitialPayload, api, host);
  }

  interface FakePayPalButtons {
    createOrder?: () => Promise<string>;
    onApprove?: (data: { orderID?: string }) => Promise<unknown>;
    onError?: () => void;
  }

  /** Stands in for the PayPal SDK. Each rendered button adds its callbacks to the list. */
  function stubPayPal(): FakePayPalButtons[] {
    const rendered: FakePayPalButtons[] = [];
    vi.stubGlobal("paypal", {
      FUNDING: { PAYPAL: "paypal", PAYLATER: "paylater" },
      Buttons: (config: FakePayPalButtons) => {
        rendered.push(config);
        return { isEligible: () => true, render: async () => undefined, close: async () => undefined };
      },
    });
    return rendered;
  }

  async function renderPayPalExpress(rendered: FakePayPalButtons[]): Promise<FakePayPalButtons> {
    const method = { providerAlias: "paypal", methodAlias: "paypal", displayName: "PayPal", methodType: "PayPal" } as unknown as ExpressCheckoutMethodDto;
    const config = { methods: [method], amount: 105, currency: "USD", country: "US", decimalPlaces: 2 } as unknown as ExpressCheckoutConfigDto;
    const container = document.body.appendChild(document.createElement("div"));
    await paypalUnifiedAdapter.render(container, config, { isExpress: true, method, checkout: engine.createExpressHost() } as never);
    return rendered[rendered.length - 1]!;
  }

  /** The PayPal button of the selected payment method, for the session that is open now. */
  async function renderPayPalStandard(rendered: FakePayPalButtons[]): Promise<{ button: FakePayPalButtons; container: HTMLElement }> {
    const container = document.body.appendChild(document.createElement("div"));
    const session = { ...engine.state.paymentSession!, sdkConfiguration: { orderId: `ORDER-${engine.state.paymentSession!.invoiceId}` } };
    await paypalUnifiedAdapter.render(container, session as never);
    return { button: rendered[rendered.length - 1]!, container };
  }

  it("PayPal Express opens on a fresh checkout when the selected standard method is a widget", async () => {
    const rendered = stubPayPal();
    // New shopper, nothing typed yet: the whole point of an express button.
    const blank = address({ name: "", email: "", addressOne: "", townCity: "", postalCode: "", phone: "" });
    start(IntegrationType.Widget, { email: "", billingAddress: blank, shippingAddress: blank, shippingGroups: [], selectedShippingOptions: {} });
    expect(engine.isWidgetOwnedSubmit).toBe(true);
    const express = await renderPayPalExpress(rendered);

    await expect(express.createOrder!()).resolves.toBe("PAYPAL-1");
    expect(engine.state.paymentError).toBeNull();
  });

  it("judges an express button on its own order when the selected widget is out of date", async () => {
    const rendered = stubPayPal();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const standard = await renderPayPalStandard(rendered);
    const express = await renderPayPalExpress(rendered);
    server.total = 120; // the basket changed in another tab
    vi.mocked(api.captureAddress).mockResolvedValue({ success: false, message: "Too many requests." } as never);
    engine.updateAddressField("shipping", "addressOne", "9 New Street");

    await expect(express.createOrder!()).resolves.toBe("PAYPAL-1");
    expect(engine.state.paymentError).toBeNull();
    await expect(standard.button.createOrder!()).rejects.toThrow("haven't been charged");
  });

  it("does not open an express button while the delivery choice on the page cannot be saved, and says why", async () => {
    const rendered = stubPayPal();
    start(IntegrationType.Widget);
    vi.mocked(api.saveShipping).mockRejectedValue(new TypeError("Failed to fetch"));
    await engine.selectShippingOption("g1", LOCKER as CheckoutShippingOptionDto);
    const express = await renderPayPalExpress(rendered);

    await expect(express.createOrder!()).rejects.toThrow("couldn't save your latest changes");
    express.onError!(); // PayPal reports every refused order as an error of its own
    expect(engine.state.generalError).toBe("");
    expect(server.log).not.toContain("express-order");
    expect(engine.state.paymentError).toContain("couldn't save your latest changes");
  });

  it("no PayPal button makes an order while the order notes cannot be saved, and the page says why", async () => {
    const rendered = stubPayPal();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const standard = await renderPayPalStandard(rendered);
    const express = await renderPayPalExpress(rendered);
    const save = vi.spyOn(api, "saveOrderNotes").mockResolvedValue({ success: false, message: "Too long." } as never);
    engine.setDeliveryInstructions("Leave with the neighbour");

    await expect(express.createOrder!()).rejects.toThrow("couldn't save your latest changes");
    await expect(standard.button.createOrder!()).rejects.toThrow("couldn't save your latest changes");
    expect(server.log).not.toContain("express-order");
    expect(engine.state.paymentError).toContain("Too long.");

    save.mockResolvedValue({ success: true } as never);
    await expect(express.createOrder!()).resolves.toBe("PAYPAL-1");
    expect(save).toHaveBeenLastCalledWith(expect.objectContaining({ deliveryInstructions: "Leave with the neighbour" }));
  });

  it("never charges a session when the shopper corrects the postcode while it is being checked", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    const check = gate();
    server.checkGate = check.promise;

    const submitted = engine.submitOrder();
    await vi.waitFor(() => expect(server.log).toContain("check:inv-1"));
    // The address inputs stay enabled while paying; leaving the field saves it (merchello-address-form _onFieldBlur).
    engine.updateAddressField("shipping", "postalCode", "78702");
    await engine.captureCurrentAddresses();
    check.open();
    await submitted;

    expect(server.charges).toEqual([]);
    await vi.waitFor(() => expect(server.postcode).toBe("78702")); // the correction is kept and saved afterwards
    expect(engine.state.paymentError).toContain("reloaded the payment form");
  });

  it("does not charge while a correction is typed but not saved, and keeps the card when only the street changed", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    const check = gate();
    server.checkGate = check.promise;
    const submitted = engine.submitOrder();
    await vi.waitFor(() => expect(server.log).toContain("check:inv-1"));
    engine.updateAddressField("shipping", "addressOne", "9 New Street"); // still in the field: no blur, no save
    check.open();
    await submitted;

    expect(server.charges).toEqual([]);
    expect(engine.state.paymentError).toContain("order details changed");
    expect(isCardTyped).toBe(true);

    await engine.submitOrder();
    expect(server.street).toBe("9 New Street");
    expect(server.charges).toEqual(["charge:inv-1:matches"]);
  });

  it("holds back address saves while the gateway is confirming, because the server cancels the invoice for them", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    const confirm = gate();
    adapter.submit.mockImplementation(async (invoiceId: string) => {
      await confirm.promise; // confirmPayment, possibly with a 3D Secure step
      server.charge(invoiceId);
      return { success: false, errorMessage: "Declined" };
    });
    const submitted = engine.submitOrder();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());
    engine.updateAddressField("shipping", "postalCode", "78702");
    void engine.captureCurrentAddresses();
    await settle(50);
    confirm.open();
    await submitted;

    expect(server.charges).toEqual(["charge:inv-1:matches"]);
    await vi.waitFor(() => expect(server.postcode).toBe("78702")); // declined, so the correction is saved now
  });

  it("holds every other basket change during a payment, and makes it afterwards", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    const confirm = gate();
    adapter.submit.mockImplementation(async () => {
      await confirm.promise;
      return { success: false, errorMessage: "Declined" };
    });
    const promo = vi.spyOn(api, "applyDiscount").mockResolvedValue({ success: true, basket: basket(95) } as never);
    const submitted = engine.submitOrder();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());
    vi.mocked(api.captureEmail).mockClear();
    vi.mocked(api.saveShipping).mockClear();
    vi.mocked(api.initialize).mockClear();
    engine.setDiscountCodeInput("TEN");
    void engine.applyDiscountCode();
    engine.setEmail("jane.buyer@example.com");
    void engine.onEmailBlur();
    void engine.selectShippingOption("g1", LOCKER as CheckoutShippingOptionDto);
    engine.updateAddressField("shipping", "postalCode", "78702");
    await settle(700);
    for (const call of [promo, api.captureEmail, api.saveShipping, api.initialize]) {
      expect(call).not.toHaveBeenCalled();
    }

    confirm.open();
    await submitted;
    await settle(700);
    for (const call of [promo, api.captureEmail, api.saveShipping, api.initialize]) {
      expect(call).toHaveBeenCalledTimes(1);
    }
    expect([server.email, server.postcode, server.selection]).toEqual(["jane.buyer@example.com", "78702", "so:locker"]);
  });

  it("a wallet never charges an order whose address could not be saved", async () => {
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    vi.mocked(api.captureAddress).mockResolvedValue({ success: false, message: "Too many requests." } as never);
    engine.updateAddressField("shipping", "addressOne", "9 New Street");
    await engine.captureCurrentAddresses(); // blur

    const mayOpen = await host.flushPendingCheckoutData().then(() => true, () => false);
    const mayCharge = mayOpen && host.beginExternalSubmit();

    expect(server.street).toBe("123 Market St"); // the correction never arrived
    expect(mayCharge).toBe(false);
    expect(engine.state.paymentError).toBe(
      "We couldn't save your latest changes, so you haven't been charged. Please try again. (Too many requests.)",
    );

    vi.mocked(api.captureAddress).mockImplementation(async (p) => {
      server.street = p.shippingAddress.addressOne ?? "";
      return { success: true } as never;
    });
    await expect(host.flushPendingCheckoutData()).resolves.toBe(true);
    expect(server.street).toBe("9 New Street");
    expect(engine.state.paymentError).toBeNull();
  });

  it("a wallet never charges for a delivery choice that could not be saved", async () => {
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    vi.mocked(api.saveShipping).mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await engine.selectShippingOption("g1", LOCKER as CheckoutShippingOptionDto);
    expect(engine.state.shippingSelections.g1).toBe("so:locker"); // what the page shows

    await host.flushPendingCheckoutData().catch(() => undefined); // first press: "check it, then try again"
    await settle(500);
    await host.flushPendingCheckoutData();
    const mayCharge = host.beginExternalSubmit();

    expect(mayCharge && server.selection !== engine.state.shippingSelections.g1).toBe(false);
  });

  it("a Braintree local button works again after a delivery save failed", async () => {
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    vi.mocked(api.saveShipping).mockRejectedValueOnce(new TypeError("Failed to fetch"));
    await engine.selectShippingOption("g1", LOCKER as CheckoutShippingOptionDto);

    // An adapter that only calls beginExternalSubmit()
    const presses: boolean[] = [];
    for (let i = 0; i < 4; i++) {
      presses.push(host.beginExternalSubmit());
      await settle(700); // "try again in a moment"
    }
    expect(presses).toContain(true);
  });

  it("shows the new total before a wallet can charge an order that was changed in another tab", async () => {
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    server.total = 120;
    server.postcode = "90210";
    vi.mocked(api.getState).mockResolvedValue({
      basket: basket(120), requiresShipping: true, shippingGroups: [group("so:std")], selectedShippingOptions: { g1: "so:std" },
      selectedDeliveryDates: {}, paymentMethods: engine.state.paymentMethods, savedPaymentMethods: [], isLoggedIn: false, appliedGiftCards: [],
    } as never);

    await expect(host.flushPendingCheckoutData()).rejects.toThrow("$120.00");
    expect(engine.state.basket.displayTotal).toBe(120);
    await vi.waitFor(() => expect(engine.state.paymentSession?.invoiceId).toBe("inv-2"));
    await settle(500);

    expect(server.postcode).toBe("78701"); // the address this page shows
    await expect(host.flushPendingCheckoutData()).resolves.toBe(true);
    expect(host.beginExternalSubmit()).toBe(true);
    expect(server.sessions.get(engine.state.paymentSession!.invoiceId!)).toBe(server.order);
  });

  /** Behaves like Braintree's own SDK: the window opens inside startPayment(), and waits there until goToBank() is called. */
  function stubBraintreeLocal(options: { isBlocked?: () => boolean } = {}): { bank: ReturnType<typeof vi.fn>; closeByShopper: () => void } {
    const bank = vi.fn();
    let close = (): void => undefined;
    const fail = (code: string): Error => Object.assign(new Error(code), { code });
    const startPayment = (o: { onPaymentStart: (data: unknown, goToBank: () => void) => void }): Promise<never> =>
      new Promise((_, reject) => {
        if (options.isBlocked?.()) return reject(fail("LOCAL_PAYMENT_WINDOW_OPEN_FAILED"));
        close = (): void => reject(fail("LOCAL_PAYMENT_WINDOW_CLOSED"));
        setTimeout(() => o.onPaymentStart({}, bank), 5);
      });
    vi.stubGlobal("braintree", {
      client: { create: async () => ({}) },
      localPayment: { create: async () => ({ startPayment, closeWindow: () => close() }) },
    });
    return { bank, closeByShopper: () => close() };
  }

  async function renderLocalButton(): Promise<{ button: HTMLButtonElement; container: HTMLElement }> {
    const container = document.body.appendChild(document.createElement("div"));
    const session = { ...engine.state.paymentSession!, methodAlias: "ideal", clientToken: "t", sdkConfiguration: { amount: server.total, currency: "EUR" } };
    await braintreeLocalPaymentAdapter.render(container, session as never, host);
    return { button: container.querySelector("button")!, container };
  }

  it("a Braintree local button only goes to the bank after the server checked the session", async () => {
    const { bank, closeByShopper } = stubBraintreeLocal();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    server.total = 120; // the basket changed in another tab
    let { button } = await renderLocalButton();
    button.click();
    expect(button.disabled).toBe(true);
    await vi.waitFor(() => expect(button.disabled).toBe(false)); // the adapter closed the window again
    expect(bank).not.toHaveBeenCalled();
    expect(engine.state.paymentError).toContain("order details changed");

    await vi.waitFor(() => expect(engine.state.paymentSession?.invoiceId).toBe("inv-2"));
    ({ button } = await renderLocalButton());
    button.click();
    await vi.waitFor(() => expect(bank).toHaveBeenCalledTimes(1));
    expect(engine.isPaying).toBe(true);
    closeByShopper();
    await vi.waitFor(() => expect(button.disabled).toBe(false));
    expect(engine.isPaying).toBe(false);
  });

  it("opens the bank window in the click, says when the browser blocked it, and lets the next click work at once", async () => {
    let isBlocked = true;
    const { bank } = stubBraintreeLocal({ isBlocked: () => isBlocked });
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const slow = gate();
    server.checkGate = slow.promise;
    const { button, container } = await renderLocalButton();
    button.click();
    await settle(0);
    expect(container.textContent).toContain("blocked the payment window");
    expect(button.disabled).toBe(false);

    isBlocked = false;
    button.click(); // while the first check is still running
    await settle(20);
    expect(bank).not.toHaveBeenCalled();
    slow.open();
    await vi.waitFor(() => expect(bank).toHaveBeenCalledTimes(1));
    expect(container.textContent).not.toContain("blocked");
  });

  it("gives the real reason, and only that one, when an edit was not saved as PayPal was approved", async () => {
    const rendered = stubPayPal();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const { button, container } = await renderPayPalStandard(rendered);
    const teardown = vi.spyOn(host, "teardownCurrentAdapter");
    await expect(button.createOrder!()).resolves.toBe("ORDER-inv-1");
    engine.updateAddressField("shipping", "postalCode", "78702"); // while the PayPal window is open

    await expect(button.onApprove!({ orderID: "ORDER-inv-1" })).resolves.toMatchObject({ success: false });
    expect(engine.state.paymentError).toContain("saving your latest changes");
    expect(container.textContent).toBe("");
    await vi.waitFor(() => expect(engine.state.paymentSession?.invoiceId).toBe("inv-2"));

    expect(teardown).toHaveBeenCalled();
    expect(engine.state.paymentError).toContain("order details changed");
    expect(server.postcode).toBe("78702");
    expect(vi.mocked(fetch).mock.calls.some(([url]) => String(url).includes("capture-order"))).toBe(false);
  });

  it("shows one PayPal error at a time, and removes it when the shopper tries again", async () => {
    const rendered = stubPayPal();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const { button, container } = await renderPayPalStandard(rendered);
    button.onError!();
    expect(container.textContent).toContain("PayPal encountered an error");
    await expect(button.createOrder!()).resolves.toBe("ORDER-inv-1");
    expect(container.textContent).toBe("");

    // Refused by the gate: the reason is above the payment methods, so PayPal adds nothing
    vi.mocked(api.captureAddress).mockResolvedValue({ success: false, message: "Too many requests." } as never);
    engine.updateAddressField("shipping", "addressOne", "9 New Street");
    await expect(button.createOrder!()).rejects.toThrow("Too many requests");
    button.onError!();
    expect(container.textContent).toBe("");
    expect(engine.state.paymentError).toContain("Too many requests");
  });

  it("tells a wallet why it may not charge, in the shopper's language", async () => {
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    vi.spyOn(engine, "t").mockImplementation((key: string) => `[${key}]`);

    expect(host.beginExternalSubmit()).toBe(true);
    expect(host.error).toBeNull();
    expect(host.beginExternalSubmit()).toBe(false);
    expect(host.error).toBe("[checkout.paymentInProgress]");
    host.endExternalSubmit();

    engine.updateAddressField("shipping", "postalCode", "78702");
    expect(host.beginExternalSubmit()).toBe(false);
    expect(host.error).toBe("[checkout.savingLatestChanges]");
    expect(engine.state.paymentError).toBe("[checkout.savingLatestChanges]");
  });

  it("offers another way to pay after an earlier payment was never confirmed, and only then", async () => {
    start(IntegrationType.HostedFields);
    const open = vi.mocked(api.initiatePayment);
    // What the server really sends: a refusal names no provider, and its integration type is the default, Redirect
    open.mockResolvedValue({
      success: false,
      integrationType: IntegrationType.Redirect,
      providerAlias: null,
      errorMessage: "Your earlier payment is still being processed.",
    } as never);
    let hold = { isHeld: true, message: "Your earlier payment is still being processed.", canPayAnotherWay: false };
    const calls: string[] = [];
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      calls.push(`${init?.method ?? "GET"} ${String(input)}`);
      if (String(input).endsWith("/hold/release")) hold = { isHeld: false, message: "", canPayAnotherWay: false };
      return new Response(JSON.stringify(hold), { status: 200 });
    }));

    await engine.initializeSelectedPaymentForm();
    await vi.waitFor(() => expect(calls).toHaveLength(1));
    await settle(0);
    expect(engine.state.paymentError).toBe("Your earlier payment is still being processed.");
    expect(engine.state.paymentSession).toBeNull();
    expect(engine.canPayAnotherWay).toBe(false);
    await engine.payAnotherWay(); // not offered, so it does nothing
    expect(calls).toHaveLength(1);

    hold.canPayAnotherWay = true;
    await engine.initializeSelectedPaymentForm();
    await vi.waitFor(() => expect(engine.canPayAnotherWay).toBe(true));
    const section = document.createElement("merchello-payment-section") as HTMLElement & { engine: CheckoutEngine; updateComplete: Promise<unknown> };
    section.engine = engine;
    document.body.appendChild(section);
    await section.updateComplete;
    const offer = section.querySelector<HTMLElement>("[data-pay-another-way]")!;
    expect(offer.textContent).toContain("charged twice");

    open.mockImplementation(async () => server.open(IntegrationType.HostedFields));
    offer.querySelector("button")!.click();
    await vi.waitFor(() => expect(engine.state.paymentSession?.invoiceId).toBe("inv-1"));
    expect(calls[calls.length - 1]).toContain("POST /api/merchello/checkout/payment-session/hold/release");
    expect(engine.canPayAnotherWay).toBe(false);
    expect(engine.state.paymentError).toBeNull();
  });

  it("explains the empty card form when a promo code changed the total just before Pay", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    vi.spyOn(api, "applyDiscount").mockImplementation(async () => {
      server.total = 95;
      return { success: true, basket: { ...basket(95), appliedDiscounts: [{ id: "d", code: "TEN", name: "TEN" }] } } as never;
    });
    engine.setDiscountCodeInput("TEN");
    await engine.applyDiscountCode();
    await engine.submitOrder(); // within the 300 ms reload delay

    expect(engine.state.paymentError).toContain("reloaded the payment form");
  });

  it("tells the shopper when correcting the email wipes a card they had already typed", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    const announced: string[] = [];
    engine.subscribe((s) => s.announcement && announced.push(s.announcement));
    engine.setEmail("jane.buyer@example.com");
    await engine.onEmailBlur();
    await settle(700);

    expect(isCardTyped).toBe(false); // the form was reloaded
    const message = "We've updated the payment form. Please enter your card details again.";
    expect(announced).toEqual([message]);
    expect(engine.paymentFormNotice).toBe(message);
    const section = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    section.engine = engine;
    document.body.appendChild(section);
    await section.updateComplete;
    expect(section.querySelector("[data-payment-form-notice]")?.textContent?.trim()).toBe(message);
    expect(engine.state.paymentError).toBeNull();
  });

  it("asks again when the total changed and the gift card balance could not be refreshed", async () => {
    start(IntegrationType.HostedFields, {
      isLoggedIn: true,
      savedPaymentMethods: [{ id: "spm-1", providerAlias: "gateway", methodType: 0, isExpired: false, displayLabel: "Visa", isDefault: true }],
      appliedGiftCards: [{ giftCardId: "gc", maskedCode: "**1", amountApplied: 20 }],
      giftCardTotal: 20, remainingBalanceDue: 85, formattedRemainingBalanceDue: "$85.00",
    });
    const saved = vi.spyOn(api, "processSavedPayment").mockResolvedValue({ success: false, errorMessage: "Declined" } as never);
    vi.spyOn(api, "getAppliedGiftCards").mockRejectedValue(new TypeError("Failed to fetch"));
    server.total = 125; // tax for the corrected address: 105 due after the gift card, not 85

    await engine.submitOrder();

    expect(saved).not.toHaveBeenCalled();
    expect(engine.state.paymentError).toContain("couldn't check your order");
  });

  it("says why at once when the total changed, not only after the new form has loaded", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    server.total = 112;
    const slow = gate();
    vi.mocked(api.initiatePayment).mockImplementationOnce(async () => {
      await slow.promise;
      return server.open(IntegrationType.HostedFields);
    });
    const submitted = engine.submitOrder();
    await settle(50);
    const seen = { isBusy: engine.isBusy, paymentError: engine.state.paymentError };
    slow.open();
    await submitted;
    // The Pay button is already back (with the new total) here
    expect(seen.isBusy || seen.paymentError !== null).toBe(true);
  });

  it("opens one new payment session, not two, when the email is corrected", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    engine.setEmail("jane.buyer@example.com");
    await engine.onEmailBlur();
    await settle(700);
    expect(server.log.filter((e) => e.startsWith("open:"))).toEqual(["open:inv-1", "open:inv-2"]);
  });

  it("pays as before when the server has no check endpoint yet, as during an update", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    server.checkStatus = 404;
    await engine.submitOrder();
    expect(server.charges).toEqual([]); // This server has the check, so the 404 comes from something in between

    server.supportsCheck = false;
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    await engine.submitOrder();
    expect(server.charges).toEqual(["charge:inv-2:matches"]);
  });

  it("CONTROL: any other failed answer from the check still stops the payment", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    server.checkStatus = 500;
    await engine.submitOrder();
    expect(server.charges).toEqual([]);
    expect(engine.state.paymentError).toContain("couldn't check your order");
  });

  it.each([
    ["yen, which has no decimals", { displayCurrencyCode: "JPY", currency: "JPY", displayCurrencySymbol: "¥" }, 10500, 10500, true],
    ["yen that went up by the smallest amount", { displayCurrencyCode: "JPY", currency: "JPY", displayCurrencySymbol: "¥" }, 10500, 10501, false],
    ["a tax-inclusive total with float noise", {}, 0.1 + 0.2 + 119.7, 120, true],
    ["a tax-inclusive total that changed by a cent", {}, 119.99, 120, false],
  ])("compares %s exactly", async (_name, currency, shown, final, isCharged) => {
    server.total = shown;
    start(IntegrationType.HostedFields);
    vi.mocked(api.saveAddresses).mockImplementation(async () => ({ success: true, basket: { ...basket(final), ...currency } }) as never);
    vi.mocked(api.saveShipping).mockImplementation(async () => ({ success: true, basket: { ...basket(final), ...currency } }) as never);
    (engine as unknown as { _patch(p: unknown): void })._patch({ basket: { ...basket(shown), ...currency } });
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;

    await engine.submitOrder();

    expect(server.charges).toHaveLength(isCharged ? 1 : 0);
  });

  // =========================================================
  // Every way a payment can end without leaving the page
  // =========================================================

  interface CheckoutPage extends HTMLElement {
    engine: CheckoutEngine;
    updateComplete: Promise<unknown>;
  }

  async function openPage(): Promise<CheckoutPage> {
    const page = document.createElement("merchello-checkout") as CheckoutPage;
    page.engine = engine;
    document.body.appendChild(page);
    await page.updateComplete;
    vi.mocked(host.handlePaymentFlow).mockImplementation(async () => {
      isCardTyped = false;
      page.querySelector("#hosted-fields-container, #widget-container")!.innerHTML = '<input id="card">';
      host.currentAdapter = adapter as never;
    });
    // What an SDK does when its form is taken off the page
    const submit = adapter.submit.getMockImplementation()!;
    adapter.submit.mockImplementation(async (invoiceId: string) => {
      if (!page.querySelector("#card")) throw new Error("Element is not mounted");
      return submit(invoiceId);
    });
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    return page;
  }

  /** Autofill and scripts can still change a locked page. */
  const editDuringPayment = (): void => {
    engine.updateAddressField("shipping", "postalCode", "78702");
    void engine.captureCurrentAddresses();
  };
  const neverEnds = new Promise<never>(() => undefined);
  const HOLD_MESSAGE = "Your earlier payment is still being processed. You can pay another way.";

  /** The server while an earlier payment is unconfirmed. */
  function holdPayments(hold: { isHeld: boolean; message: string; messageKey?: string; canPayAnotherWay: boolean }): void {
    const original = fetch;
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/hold/release")) Object.assign(hold, { isHeld: false, message: "", messageKey: undefined, canPayAnotherWay: false });
      if (url.includes("/payment-session/hold")) return new Response(JSON.stringify(hold), { status: 200 });
      if (hold.isHeld && url.includes("/payment-session/check")) {
        return new Response(JSON.stringify({ isCurrent: false, errorMessage: hold.message, errorMessageKey: hold.messageKey }), { status: 200 });
      }
      if (hold.isHeld && url.includes("/express-payment-intent")) {
        return new Response(JSON.stringify({ success: false, errorMessage: hold.message }), { status: 400 });
      }
      return original(input, init);
    }));
  }

  type Ending = [name: string, type: number, run: (page: CheckoutPage) => Promise<void>, reason: string | null];
  const failCard = (result: () => unknown) => async (): Promise<void> => {
    adapter.submit.mockImplementationOnce(async () => {
      editDuringPayment();
      return result();
    });
    await engine.submitOrder();
  };
  const express = (end: (host: ReturnType<CheckoutEngine["createExpressHost"]>) => Promise<unknown>) => async (): Promise<void> => {
    const expressHost = engine.createExpressHost();
    expressHost.isProcessing = true;
    editDuringPayment();
    await end(expressHost);
    expressHost.isProcessing = false;
  };

  const endings: Ending[] = [
    ["the card is declined", IntegrationType.HostedFields, failCard(() => ({ success: false, errorMessage: "Your card was declined." })), "Your card was declined."],
    ["the gateway throws", IntegrationType.HostedFields, failCard(() => Promise.reject(new Error("Gateway error"))), "Gateway error"],
    ["3D Secure is cancelled", IntegrationType.HostedFields, failCard(() => Promise.reject(Object.assign(new Error("3DS cancelled"), { name: "AbortError" }))), "3DS cancelled"],
    ["the card fields are incomplete", IntegrationType.HostedFields, failCard(() => ({ success: false, isFieldValidationError: true, errorMessage: "Incomplete" })), null],
    ["the check has no answer", IntegrationType.HostedFields, async () => {
      server.checkStatus = 500;
      const slow = gate();
      server.checkGate = slow.promise;
      const submitted = engine.submitOrder();
      editDuringPayment();
      await submitted;
      server.checkStatus = null;
      server.checkGate = null;
    }, null],
    ["the order changed in another tab", IntegrationType.HostedFields, async () => {
      server.selection = "so:locker";
      vi.mocked(api.saveShipping).mockImplementationOnce(async () => ({ success: true, basket: basket(105) }) as never);
      const submitted = engine.submitOrder();
      await settle(0);
      editDuringPayment();
      await submitted;
    }, "You haven't been charged"],
    ["the address cannot be saved", IntegrationType.HostedFields, async () => {
      vi.mocked(api.saveAddresses).mockImplementationOnce(async () => {
        editDuringPayment();
        return { success: false, errorMessage: "Address refused." } as never;
      });
      await engine.submitOrder();
    }, "Address refused."],
    ["the delivery quote fails", IntegrationType.HostedFields, async () => {
      engine.updateAddressField("shipping", "postalCode", "78702"); // typed just before Pay
      vi.mocked(api.initialize).mockRejectedValueOnce(new TypeError("Failed to fetch"));
      await engine.submitOrder();
    }, "Failed to fetch"],
    ["an earlier payment is unconfirmed, and they pay another way", IntegrationType.HostedFields, async (page) => {
      holdPayments({ isHeld: true, message: HOLD_MESSAGE, canPayAnotherWay: true });
      const submitted = engine.submitOrder();
      editDuringPayment();
      await submitted;
      await vi.waitFor(() => expect(page.querySelector("[data-pay-another-way] button:not([disabled])")).not.toBeNull());
      page.querySelector<HTMLButtonElement>("[data-pay-another-way] button")!.click();
      await vi.waitFor(() => expect(engine.canPayAnotherWay).toBe(false));
    }, null],
    ["the bank page never reports back and the shopper stops waiting", IntegrationType.HostedFields, async (page) => {
      adapter.submit.mockImplementationOnce(() => neverEnds);
      void engine.submitOrder();
      await settle(55_000);
      editDuringPayment();
      expect(page.querySelector("[data-stop-waiting]")).toBeNull();
      await settle(10_000);
      page.querySelector<HTMLButtonElement>("[data-stop-waiting] button")!.click();
      await vi.waitFor(() => expect(engine.isPaying).toBe(false));
      await vi.waitFor(() => expect(page.querySelector("[data-pay-another-way] button:not([disabled])")).not.toBeNull());
      page.querySelector<HTMLButtonElement>("[data-pay-another-way] button")!.click();
    }, null],
    ["the page comes back from the back/forward cache", IntegrationType.HostedFields, async () => {
      adapter.submit.mockImplementationOnce(() => neverEnds);
      void engine.submitOrder();
      await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());
      editDuringPayment();
      window.dispatchEvent(Object.assign(new Event("pageshow"), { persisted: true }));
      await vi.waitFor(() => expect(engine.isPaying).toBe(false));
    }, null],
    ["a wallet is declined, closed or cancelled", IntegrationType.Widget, async () => {
      expect(host.beginExternalSubmit()).toBe(true);
      editDuringPayment();
      host.endExternalSubmit();
    }, null],
    ["a wallet is refused because something changed", IntegrationType.Widget, async () => {
      editDuringPayment();
      expect(host.beginExternalSubmit()).toBe(false);
    }, "You haven't been charged"],
    ["the bank window is blocked", IntegrationType.Widget, async () => {
      stubBraintreeLocal({ isBlocked: () => true });
      const { button } = await renderLocalButton();
      button.click();
      editDuringPayment();
      await vi.waitFor(() => expect(button.disabled).toBe(false));
    }, null],
    ["the bank window is closed", IntegrationType.Widget, async () => {
      const { bank, closeByShopper } = stubBraintreeLocal();
      const { button } = await renderLocalButton();
      button.click();
      await vi.waitFor(() => expect(bank).toHaveBeenCalled());
      editDuringPayment();
      closeByShopper();
      await vi.waitFor(() => expect(button.disabled).toBe(false));
    }, null],
    ["an express wallet is declined", IntegrationType.HostedFields, express(async (e) => {
      vi.spyOn(api, "processExpressCheckout").mockResolvedValue({ success: false, errorMessage: "Express declined." } as never);
      await e.processExpressCheckout("stripe", "applepay", "pi_1", { email: "a@b.c" } as never);
    }), "Express declined."],
    ["an express wallet fails to answer, and they pay another way", IntegrationType.HostedFields, async (page) => {
      vi.spyOn(api, "processExpressCheckout").mockRejectedValue(new Error("Network down"));
      await express(async (e) => {
        const result = await e.processExpressCheckout("stripe", "applepay", "pi_1", { email: "a@b.c" } as never);
        expect(result.errorMessage).toContain("hasn't been confirmed yet");
      })();
      await engine.submitOrder();
      expect(server.charges).toHaveLength(0); // The wallet may have been charged, so paying again is a choice of its own
      await vi.waitFor(() => expect(page.querySelector("[data-pay-another-way] button:not([disabled])")).not.toBeNull());
      page.querySelector<HTMLButtonElement>("[data-pay-another-way] button")!.click();
      await vi.waitFor(() => expect(engine.isPaymentGivenUp).toBe(false));
    }, null],
    ["an express wallet is cancelled", IntegrationType.HostedFields, express(async () => undefined), null],
    ["an express order is refused for an unconfirmed payment", IntegrationType.HostedFields, async (page) => {
      const rendered = stubPayPal();
      holdPayments({ isHeld: true, message: HOLD_MESSAGE, canPayAnotherWay: true });
      const button = await renderPayPalExpress(rendered);
      editDuringPayment();
      await expect(button.createOrder!()).rejects.toThrow("pay another way");
      button.onError!();
      await vi.waitFor(() => expect(page.querySelector("[data-pay-another-way] button:not([disabled])")).not.toBeNull());
      page.querySelector<HTMLButtonElement>("[data-pay-another-way] button")!.click();
      await vi.waitFor(() => expect(engine.canPayAnotherWay).toBe(false));
    }, null],
  ];

  it.each(endings)("the shopper can pay after %s", async (_name, type, run, reason) => {
    start(type);
    const page = await openPage();
    await run(page);
    await vi.waitFor(() => expect(engine.isPaying).toBe(false));
    await settle(1300); // everything that waited for the payment has run by now
    await page.updateComplete;

    expect(page.querySelectorAll("[inert]")).toHaveLength(0);
    expect(page.querySelector("#card")).not.toBeNull();
    expect(engine.isBusy).toBe(false);
    if (reason) expect(page.textContent).toContain(reason);
    expect(server.postcode).toBe("78702");
    if (type === IntegrationType.Widget) {
      expect(await host.flushPendingCheckoutData()).toBe(true);
      expect(host.beginExternalSubmit()).toBe(true);
      expect(server.sessions.get(engine.state.paymentSession!.invoiceId!)).toBe(server.order);
      return;
    }
    isCardTyped = true;
    await engine.submitOrder();
    expect(server.charges, engine.state.paymentError ?? engine.state.generalError).toHaveLength(1);
    expect(server.charges[0]).toContain(":matches");
  });

  it("quotes a country picked while an express wallet was confirming", async () => {
    start(IntegrationType.HostedFields);
    vi.mocked(api.initialize).mockClear();
    await express(async () => engine.updateAddressField("shipping", "countryCode", "CA"))();
    await settle(500);
    expect(vi.mocked(api.initialize).mock.calls.map(([p]) => p.countryCode)).toEqual(["CA"]);
  });

  it.each([
    ["about to reload", 0],
    ["reloading", 350],
  ])("loads the payment form that was %s when an express wallet took over", async (_name, waitMs) => {
    start(IntegrationType.HostedFields);
    await openPage();
    const opened = gate();
    vi.mocked(api.initiatePayment).mockImplementationOnce(async () => {
      await opened.promise;
      return server.open(IntegrationType.HostedFields);
    });
    vi.spyOn(api, "processExpressCheckout").mockResolvedValue({ success: false, errorMessage: "Express declined." } as never);
    vi.spyOn(api, "removeLineItemFromBasket").mockResolvedValue({ success: true } as never);
    await engine.removeBasketLineItem("li-2"); // drops the open session
    await settle(waitMs);
    const wallet = engine.createExpressHost();
    wallet.isProcessing = true;
    const ended = wallet.processExpressCheckout("stripe", "applepay", "pi_1", { email: "a@b.c" } as never);
    opened.open();
    await ended;
    wallet.isProcessing = false;
    await settle(700);

    expect(engine.state.paymentSession).not.toBeNull();
    isCardTyped = true;
    await engine.submitOrder();
    expect(server.charges).toHaveLength(1);
  });

  it("shows both why the card was declined and that the form was reloaded", async () => {
    start(IntegrationType.HostedFields);
    const page = await openPage();
    await failCard(() => ({ success: false, errorMessage: "Your card was declined." }))();
    await settle(1300);
    await page.updateComplete;
    expect(page.querySelector('[role="alert"]')!.textContent).toContain("Your card was declined.");
    expect(page.querySelector("[data-payment-form-notice]")!.textContent).toContain("enter your card details again");

    isCardTyped = true;
    await engine.submitOrder(); // the next try starts clean
    expect(engine.state.paymentError).toBe("Declined");
    expect(engine.paymentFormNotice).toBe("");
  });

  it("can pay after a failed delivery save when the only item to deliver is then removed", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    vi.mocked(api.saveShipping).mockRejectedValue(new TypeError("Failed to fetch"));
    await engine.selectShippingOption("g1", LOCKER as CheckoutShippingOptionDto);
    vi.spyOn(api, "removeLineItemFromBasket").mockResolvedValue({ success: true } as never);
    vi.mocked(api.getState).mockResolvedValue({
      basket: basket(105), requiresShipping: false, isDigitalOnly: true, shippingGroups: [], selectedShippingOptions: {},
      selectedDeliveryDates: {}, paymentMethods: engine.state.paymentMethods, savedPaymentMethods: [], isLoggedIn: false, appliedGiftCards: [],
    } as never);
    await engine.removeBasketLineItem("li-2");
    await settle(700);
    isCardTyped = true;
    await engine.submitOrder();
    expect(server.charges).toHaveLength(1);
  });

  describe("when the order could not be placed as the page opened, and the total stays the same", () => {
    const UNAVAILABLE = [{ message: "Selected pickup location is no longer available.", isShippingError: true, isStockError: false }];
    const PICKUP = { ...STANDARD, selectionKey: "pickup:w2", isLocalPickup: true, pickupWarehouseId: "w2", isAvailable: true };
    const pickupPage = { fulfillmentMode: "pickup", hasPickupLocations: true, shippingGroups: [], selectedShippingOptions: {} };

    function open(overrides: Record<string, unknown> = {}): void {
      start(IntegrationType.HostedFields, { basket: { ...basket(105), errors: UNAVAILABLE }, ...overrides });
      vi.spyOn(api, "setFulfillmentMode").mockImplementation(async (p) => ({
        success: true, basket: basket(105), fulfillmentMode: p.fulfillmentMode, shippingAddress: address(), shippingSameAsBilling: true,
        selectedPickupWarehouseId: p.pickupWarehouseId, pickupLocations: [PICKUP],
        shippingGroups: [{ ...group("pickup:w2"), shippingOptions: [PICKUP] }],
      }) as never);
      expect(engine.canInitializePaymentForm()).toBe(false);
    }

    afterEach(async () => {
      await settle(700);
      expect(engine.state.paymentSession?.invoiceId).toBe("inv-1");
      expect(server.log.filter((e) => e.startsWith("open"))).toHaveLength(1);
    });

    it("opens the payment form after a change from pickup to delivery", async () => {
      open(pickupPage);
      await engine.setFulfillmentMode("ship");
    });

    it("opens the payment form after choosing another pickup location", async () => {
      open(pickupPage);
      await engine.selectPickupLocation("w2");
    });

    it("opens the payment form after removing the item that is not available", async () => {
      open();
      vi.spyOn(api, "removeLineItemFromBasket").mockResolvedValue({ success: true } as never);
      await engine.removeBasketLineItem("li-2");
    });

    it("opens the payment form when a new look at the order finds it available", async () => {
      open();
      vi.mocked(api.getState).mockResolvedValue({
        basket: basket(105), requiresShipping: true, isDigitalOnly: false, shippingGroups: [group("so:std")],
        selectedShippingOptions: { g1: "so:std" }, selectedDeliveryDates: {}, paymentMethods: engine.state.paymentMethods,
        savedPaymentMethods: [], isLoggedIn: false, appliedGiftCards: [],
      } as never);
      await engine.refreshStateFromServer();
    });
  });

  it("loads the form for the changed order right after a change to pickup, also when the total stays the same", async () => {
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    vi.spyOn(api, "setFulfillmentMode").mockResolvedValue({
      success: true, basket: basket(105), fulfillmentMode: "pickup", selectedPickupWarehouseId: "w2",
      shippingGroups: [{ ...group("pickup:w2"), shippingOptions: [{ ...STANDARD, selectionKey: "pickup:w2" }] }],
    } as never);
    await engine.setFulfillmentMode("pickup", "w2");
    await settle(700);
    expect(engine.state.paymentSession?.invoiceId).toBe("inv-2");
  });

  describe("after an item could not be delivered to the new address", () => {
    beforeEach(async () => {
      start(IntegrationType.HostedFields);
      vi.mocked(api.initialize).mockImplementation(async (p) => {
        server.postcode = p.postalCode ?? "";
        const isBlocked = p.postalCode === "10115" && !server.log.includes("removed");
        const current = basket(server.total);
        return (isBlocked
          ? { success: false, basket: { ...current, errors: [{ message: "Not to this address", isShippingError: true }] }, shippingGroups: [] }
          : { success: true, basket: current, shippingGroups: [group(server.selection)] }) as never;
      });
      await engine.initializeSelectedPaymentForm();
      isCardTyped = true;
      await changePostcode("10115");
      expect(engine.canInitializePaymentForm()).toBe(false);
      expect(engine.state.paymentSession).toBeNull();
    });

    async function changePostcode(postcode: string): Promise<void> {
      engine.updateAddressField("shipping", "postalCode", postcode);
      await engine.captureCurrentAddresses();
      await settle(700);
    }

    async function payWithTheFormOnThePage(): Promise<void> {
      isCardTyped = true;
      await engine.submitOrder();
      expect(engine.state.paymentError).toBe("Declined"); // By the gateway, so the press was not refused before it
      expect(server.charges).toEqual(["charge:inv-2:matches"]);
    }

    it("the first press on Pay works once that item is removed", async () => {
      vi.spyOn(api, "removeLineItemFromBasket").mockImplementation(async () => {
        server.log.push("removed");
        return { success: true } as never;
      });
      await engine.removeBasketLineItem("li-2");
      await settle(700);
      await payWithTheFormOnThePage();
    });

    it("the first press on Pay works once the address is one it can be delivered to", async () => {
      engine.updateAddressField("shipping", "postalCode", "78702");
      await engine.recalculateShipping(); // The answer arrives without a blur, as after picking a country
      await settle(700);
      await payWithTheFormOnThePage();
    });

    it("the first press on Pay works when the server refused a form that was loading as the address changed", async () => {
      engine.updateAddressField("shipping", "postalCode", "78702");
      await engine.recalculateShipping();
      vi.mocked(api.initiatePayment).mockResolvedValueOnce({ success: false, errorMessage: "An item cannot be delivered." } as never);
      await engine.initializeSelectedPaymentForm();
      expect(engine.state.paymentSession).toBeNull();

      await engine.recalculateShipping(); // The next change, for example without that item
      await settle(700);
      await payWithTheFormOnThePage();
    });

    it("CONTROL: an order that changed in another tab is still not charged at the first press", async () => {
      await changePostcode("78702");
      server.total = 120;
      isCardTyped = true;
      await engine.submitOrder();
      expect(server.charges).toEqual([]);
    });
  });

  it("shows the fee of a payment method in the new currency after another country is chosen", async () => {
    const method = { providerAlias: "gateway", methodAlias: "pay", displayName: "Pay", integrationType: IntegrationType.HostedFields, isExpressCheckout: false };
    start(IntegrationType.HostedFields, { paymentMethods: [{ ...method, formattedFeeLabel: "+$1.50 fee" }] });
    const inEuro = { ...basket(105), currency: "USD", displayCurrencyCode: "EUR", displayCurrencySymbol: "€" };
    vi.mocked(api.initialize).mockResolvedValue({ success: true, basket: inEuro, shippingGroups: [group("so:std")] } as never);
    vi.mocked(api.getState).mockImplementation(async (query) =>
      (query?.includePaymentOptions ? { paymentMethods: [{ ...method, displayName: "", formattedFeeLabel: "+€1.35 fee" }] } : {}) as never);

    engine.updateAddressField("shipping", "countryCode", "DE");
    await settle(700);

    expect(engine.state.paymentMethods).toEqual([{ ...method, formattedFeeLabel: "+€1.35 fee" }]);
  });

  it("locks the page while a payment runs, keeps keyboard focus on it, and moves focus to the reason", async () => {
    start(IntegrationType.HostedFields);
    const page = await openPage();
    const street = page.querySelector<HTMLInputElement>('merchello-address-form input[autocomplete*="address-line1"]')!;
    street.focus();
    street.value = "9 New Street";
    street.dispatchEvent(new Event("input", { bubbles: true })); // typed, and Enter pressed without leaving the field
    const answer = gate();
    adapter.submit.mockImplementationOnce(async () => {
      await answer.promise;
      return { success: false, errorMessage: "Your card was declined." };
    });
    page.querySelector("form")!.dispatchEvent(new Event("submit", { cancelable: true }));
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());
    await page.updateComplete;

    expect(server.street).toBe("9 New Street");
    for (const section of ["merchello-contact-section", "merchello-address-form", "merchello-shipping-section", "merchello-billing-section", "merchello-order-notes-section", "merchello-order-summary"]) {
      expect(page.querySelector(section)!.closest("[inert]"), section).not.toBeNull();
    }
    expect(page.querySelector("merchello-payment-section")!.closest("[inert]")).toBeNull(); // 3D Secure can appear there
    expect(document.activeElement?.id).toBe("checkout-payment-heading");
    expect(engine.state.announcement).toContain("Processing");

    answer.open();
    await vi.waitFor(() => expect(document.activeElement?.textContent).toContain("Your card was declined."));
    expect(page.querySelectorAll("[inert]")).toHaveLength(0);
  });

  it("keeps keyboard focus when Pay is pressed, because the button is then disabled", async () => {
    start(IntegrationType.HostedFields);
    const page = await openPage();
    const pay = page.querySelector<HTMLButtonElement>("button.checkout-button-cta")!;
    pay.focus();
    adapter.submit.mockImplementationOnce(() => new Promise<never>(() => undefined));
    pay.click();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());
    await page.updateComplete;
    expect(pay.disabled).toBe(true);
    expect(document.activeElement?.id).toBe("checkout-payment-heading");

    await engine.recoverFromBfcache();
    await settle(400);
    expect([pay, page.querySelector("#checkout-payment-heading")]).toContain(document.activeElement);
  });

  it("ignores the late failure of a payment the shopper gave up, but still follows its success", async () => {
    start(IntegrationType.HostedFields);
    await openPage();
    const late: Array<(result: unknown) => void> = [];
    const wait = (): Promise<never> => new Promise((resolve) => late.push(resolve as never));
    const giveUp = async (): Promise<void> => {
      adapter.submit.mockImplementationOnce(wait);
      const tries = adapter.submit.mock.calls.length;
      void engine.submitOrder();
      await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalledTimes(tries + 1));
      await engine.recoverFromBfcache();
      await settle(400);
    };
    await giveUp();
    adapter.submit.mockImplementationOnce(wait);
    void engine.submitOrder();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalledTimes(2));
    late[0]!({ success: false, errorMessage: "Too late" });
    host.endExternalSubmit(); // an old wallet reports in too
    await settle(20);
    expect(engine.state.phase).toBe("submitting");
    expect(engine.state.paymentError).toBeNull();
    await engine.recoverFromBfcache();
    late[1]!({ success: true, invoiceId: "inv-2" });
    await vi.waitFor(() => expect(engine.state.phase).toBe("redirecting"));
  });

  /** Presses "Go back to my order" once the payment has run for a minute. */
  async function goBackToOrder(): Promise<void> {
    (engine as unknown as { _canStopWaiting: boolean })._canStopWaiting = true;
    await engine.stopWaitingForPayment();
    await settle(500);
  }

  /** Every press opens a bank window that stays open until the test approves or closes it. */
  function stubBankWindows(): Array<{ approve: () => void; close: () => void }> {
    const windows: Array<{ approve: () => void; close: () => void }> = [];
    const startPayment = (o: { onPaymentStart: (data: unknown, goToBank: () => void) => void }): Promise<unknown> =>
      new Promise((resolve, reject) => {
        windows.push({
          approve: () => resolve({ nonce: "n-1" }),
          close: () => reject(Object.assign(new Error("closed"), { code: "LOCAL_PAYMENT_WINDOW_CLOSED" })),
        });
        setTimeout(() => o.onPaymentStart({}, () => undefined), 5);
      });
    vi.stubGlobal("braintree", { client: { create: async () => ({}) }, localPayment: { create: async () => ({ startPayment }) } });
    return windows;
  }
  const sentPayments = (): string[] =>
    vi.mocked(fetch).mock.calls.filter(([url]) => String(url).includes("/process-payment")).map(([, init]) => String(init?.body));

  it("a payment the shopper gave up needs a second, clear choice before anything can charge again", async () => {
    start(IntegrationType.HostedFields);
    const rendered = stubPayPal();
    const page = await openPage();
    const bank = gate();
    adapter.submit.mockImplementationOnce(async (invoiceId: string) => {
      await bank.promise;
      server.charge(invoiceId);
      return { success: true, invoiceId };
    });
    page.querySelector<HTMLInputElement>('merchello-address-form input[autocomplete*="address-line1"]')!.focus(); // Enter in a field
    void engine.submitOrder();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalledTimes(1));
    Object.assign(engine, { _canStopWaiting: true });
    engine.announce(""); // renders the page
    await vi.waitFor(() => expect(page.querySelector("[data-stop-waiting]")).not.toBeNull());
    const stop = page.querySelector<HTMLElement>("[data-stop-waiting]")!;
    expect(stop.textContent).toContain("charged twice");
    stop.querySelector("button")!.focus();
    stop.querySelector("button")!.click();
    await settle(500);

    const offer = page.querySelector<HTMLElement>("[data-pay-another-way]")!;
    expect(offer.textContent).toContain("charged twice");
    expect(document.activeElement?.id).toBe("checkout-payment-heading");
    expect(page.querySelector('button.checkout-button-cta, input[name="checkout-payment-choice"], #card, merchello-express-checkout')).toBeNull();
    page.querySelector("form")!.dispatchEvent(new Event("submit", { cancelable: true })); // Enter in a field
    expect(host.beginExternalSubmit()).toBe(false); // a PayPal window that was still open
    expect(host.error).toContain("charged twice");
    await expect(host.flushPendingCheckoutData()).rejects.toThrow("charged twice");
    const express = await renderPayPalExpress(rendered);
    await expect(express.createOrder!()).rejects.toThrow();
    engine.updateAddressField("shipping", "postalCode", "78702"); // reloads the form in every other case
    await settle(800);
    expect(engine.state.paymentSession).toBeNull();
    expect(server.charges).toEqual([]);

    offer.querySelector("button")!.click();
    await vi.waitFor(() => expect(page.querySelector("#card")).not.toBeNull());
    expect(engine.canPayAnotherWay).toBe(false);
    isCardTyped = true;
    await engine.submitOrder();
    expect(server.charges).toHaveLength(1);
    bank.open(); // the first one goes through after all: the shopper was warned
    await vi.waitFor(() => expect(engine.state.phase).toBe("redirecting"));
  });

  it("asks the shopper to wait when the server knows that the payment they gave up is still running", async () => {
    start(IntegrationType.HostedFields);
    const page = await openPage();
    adapter.submit.mockImplementationOnce(() => neverEnds);
    void engine.submitOrder();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());
    await goBackToOrder();
    const original = fetch;
    let isReachable = false;
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (!String(input).endsWith("/hold/release")) return original(input, init);
      if (!isReachable) throw new TypeError("Failed to fetch");
      return new Response(JSON.stringify({ isHeld: true, message: "Please wait.", canPayAnotherWay: false }), { status: 200 });
    }));
    vi.mocked(api.initiatePayment).mockClear();

    await engine.payAnotherWay();
    expect(engine.isPaymentGivenUp).toBe(true); // no answer, so the choice stays
    expect(engine.canPayAnotherWay).toBe(true);
    isReachable = true;
    await engine.payAnotherWay();
    await page.updateComplete;
    expect(page.textContent).toContain("Please wait.");
    expect(engine.canPayAnotherWay).toBe(false);
    expect(api.initiatePayment).not.toHaveBeenCalled();
  });

  it("a wallet the shopper gave up cannot unlock the page under the next wallet, and an old adapter still can", async () => {
    const windows = stubBankWindows();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    let { button } = await renderLocalButton();
    button.click();
    await vi.waitFor(() => expect(engine.isPaying).toBe(true));
    await goBackToOrder();
    expect(engine.isPaying).toBe(false);
    await engine.payAnotherWay();
    ({ button } = await renderLocalButton());
    button.click();
    await vi.waitFor(() => expect(engine.isPaying).toBe(true));
    const states: string[] = [];
    engine.subscribe((s) => states.push(s.phase));

    windows[0]!.close();
    await settle(20);
    expect(states).toEqual([]);
    expect(engine.isPaying).toBe(true);
    expect(host.isProcessing).toBe(true);

    windows[1]!.close();
    await vi.waitFor(() => expect(engine.isPaying).toBe(false));

    // An adapter from before externalSubmitId passes nothing, and ends the payment that runs now
    expect(host.beginExternalSubmit()).toBe(true);
    expect(engine.isPaying).toBe(true);
    host.endExternalSubmit();
    expect(engine.isPaying).toBe(false);
    expect(host.isProcessing).toBe(false);
  });

  it("the late failure of a PayPal payment that was given up does not unlock the page either", async () => {
    const rendered = stubPayPal();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const { button } = await renderPayPalStandard(rendered);
    const slow = gate();
    const original = fetch;
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      if (!String(input).includes("/capture-order")) return original(input, init);
      await slow.promise;
      return new Response(JSON.stringify({ success: false, errorMessage: "Declined" }), { status: 400 });
    }));
    const approval = button.onApprove!({ orderID: "O" });
    expect(engine.isPaying).toBe(true);
    await goBackToOrder();
    await engine.payAnotherWay();
    expect(host.beginExternalSubmit()).toBe(true); // the next one
    slow.open();
    await approval;
    expect(engine.isPaying).toBe(true);
  });

  it("sends an approved bank payment to the server, also when its form is gone from the page", async () => {
    const windows = stubBankWindows();
    start(IntegrationType.Widget);
    await engine.initializeSelectedPaymentForm();
    const { button } = await renderLocalButton();
    const paid = engine.state.paymentSession!.invoiceId!;
    host.currentAdapter = braintreeLocalPaymentAdapter;
    button.click();
    await vi.waitFor(() => expect(engine.isPaying).toBe(true));
    await goBackToOrder();
    expect(host.currentAdapter).toBeNull();

    windows[0]!.approve();
    await vi.waitFor(() => expect(sentPayments()).toHaveLength(1));
    expect(JSON.parse(sentPayments()[0]!)).toMatchObject({ invoiceId: paid, providerAlias: "gateway", methodAlias: "ideal", paymentMethodToken: "n-1" });
  });

  it("locks the payment choices while a payment runs", async () => {
    const windows = stubBankWindows();
    const transfer = { providerAlias: "manual", methodAlias: "bank", displayName: "Transfer", integrationType: IntegrationType.Redirect, isExpressCheckout: false };
    start(IntegrationType.Widget);
    engine.dispose();
    start(IntegrationType.Widget, { paymentMethods: [...engine.state.paymentMethods, transfer] });
    const page = await openPage();
    const { button } = await renderLocalButton();
    host.currentAdapter = braintreeLocalPaymentAdapter;
    const choices = (): HTMLInputElement[] => [...page.querySelectorAll<HTMLInputElement>('input[name="checkout-payment-choice"]')];
    const selected = engine.state.selectedPaymentMethodKey;
    choices()[0]!.focus();
    button.click();
    await vi.waitFor(() => expect(engine.isPaying).toBe(true));
    await page.updateComplete;
    await vi.waitFor(() => expect(choices().every((c) => c.disabled)).toBe(true));
    expect(document.activeElement?.id).toBe("checkout-payment-heading");
    choices()[1]!.click();
    await engine.selectPaymentMethod(engine.state.paymentMethods[1]!); // a script
    expect(engine.state.selectedPaymentMethodKey).toBe(selected);

    windows[0]!.approve();
    await vi.waitFor(() => expect(sentPayments()).toHaveLength(1));
    await vi.waitFor(() => expect(engine.isPaying).toBe(false)); // the fake answer is not a success
    await page.updateComplete;
    await vi.waitFor(() => expect(choices().some((c) => c.disabled)).toBe(false));
  });

  it.each([true, false])("an express payment that ends after 'Go back to my order' (success: %s)", async (isPaid) => {
    const rendered = stubPayPal();
    start(IntegrationType.HostedFields);
    await engine.initializeSelectedPaymentForm();
    const button = await renderPayPalExpress(rendered);
    const slow = gate();
    vi.spyOn(api, "processExpressCheckout").mockImplementation(async () => {
      await slow.promise;
      return (isPaid ? { success: true, invoiceId: "inv-x", redirectUrl: "/checkout/confirmation/inv-x" } : { success: false, errorMessage: "Declined" }) as never;
    });
    void (button.onApprove as unknown as (data: unknown, actions: unknown) => Promise<void>)({ orderID: "O" }, { order: { get: async () => ({}) } });
    await vi.waitFor(() => expect(api.processExpressCheckout).toHaveBeenCalled());
    await goBackToOrder();
    await engine.payAnotherWay();
    adapter.submit.mockImplementationOnce(() => neverEnds);
    isCardTyped = true;
    void engine.submitOrder();
    await vi.waitFor(() => expect(adapter.submit).toHaveBeenCalled());

    slow.open();
    await settle(50);
    expect(engine.state.generalError).toBe("");
    expect(engine.state.phase).toBe(isPaid ? "redirecting" : "submitting");
  });

  it.each([IntegrationType.HostedFields, IntegrationType.Widget])(
    "finishes the order when a gift card covers all of it just before Pay (form type %s)",
    async (type) => {
      start(type, {
        appliedGiftCards: [{ giftCardId: "gc", maskedCode: "**1", amountApplied: 20 }],
        giftCardTotal: 20, remainingBalanceDue: 85, formattedRemainingBalanceDue: "$85.00",
      });
      await engine.initializeSelectedPaymentForm();
      isCardTyped = true;
      vi.spyOn(api, "getAppliedGiftCards").mockResolvedValue({
        success: true, appliedGiftCards: [{ giftCardId: "gc", maskedCode: "**1", amountApplied: 105 }], giftCardTotal: 105,
        remainingBalanceDue: 0, formattedRemainingBalanceDue: "$0.00", isFullyCoveredByGiftCards: true,
      } as never);
      const free = vi.spyOn(api, "completeFreeOrder").mockResolvedValue({ success: true, invoiceId: "f" } as never);
      if (type === IntegrationType.Widget) {
        await host.flushPendingCheckoutData().catch(() => undefined);
      } else {
        await engine.submitOrder();
      }
      await settle(400);

      expect(engine.state.paymentError).toBe("Your order total is now $0.00. You haven't been charged. Please check it, then press Pay again.");
      expect(engine.isWidgetOwnedSubmit).toBe(false); // the Pay button is there
      expect(engine.isBusy).toBe(false);
      await engine.submitOrder();
      expect(free).toHaveBeenCalledTimes(1);
      expect(server.charges).toEqual([]);
    },
  );

  it("shows the server's reasons in the shopper's language, also when a payment SDK only passes on the English", async () => {
    start(IntegrationType.HostedFields, { strings: undefined });
    const translate = engine.t.bind(engine);
    vi.spyOn(engine, "t").mockImplementation((key, fallback, ...args) => (key === "checkout.paymentUnconfirmed" ? "Noch nicht bestätigt." : translate(key, fallback, ...args)));
    const hold = { isHeld: true, message: HOLD_MESSAGE, messageKey: "checkout.paymentUnconfirmed", canPayAnotherWay: true };
    holdPayments(hold);
    await engine.initializeSelectedPaymentForm();
    isCardTyped = true;
    await engine.submitOrder();
    expect(engine.state.paymentError).toBe("Noch nicht bestätigt.");

    engine.createExpressHost().setError!(HOLD_MESSAGE);
    await vi.waitFor(() => expect(engine.state.generalError).toBe("Noch nicht bestätigt."));

    hold.messageKey = "checkout.addedInALaterVersion"; // no translation here: the server's own text
    engine.createExpressHost().setError!(HOLD_MESSAGE);
    await settle(20);
    expect(engine.state.generalError).toBe(HOLD_MESSAGE);
  });
});
