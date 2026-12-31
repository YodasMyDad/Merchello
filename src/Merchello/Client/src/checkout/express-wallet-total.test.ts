/** An express wallet tells the server what its sheet showed, and never charges more than that. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import braintreeExpressAdapter from "./adapters/braintree-express-adapter.js";
import paypalUnifiedAdapter from "./adapters/paypal-unified-adapter.js";
import stripeExpressAdapter from "./adapters/stripe-express-adapter.js";
import worldpayExpressAdapter from "./adapters/worldpay-express-adapter.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, ExpressCheckoutConfigDto, ExpressCheckoutMethodDto } from "./types/checkout.types.js";
import type { ExpressHostApi, IMerchelloExpressAdapter } from "./types/payment-adapter.types.js";

type Handler = (event: Record<string, unknown>) => unknown;

const WHERE = { country: "US", state: "TX", postal_code: "78701", city: "Austin" };
const CONTACT = {
  countryCode: "US", administrativeArea: "TX", postalCode: "78701", locality: "Austin", addressLines: ["1 A St"],
  givenName: "Jane", familyName: "Doe", emailAddress: "jane@example.com",
};
const CONFIRM = {
  expressPaymentType: "apple_pay",
  billingDetails: { name: "Jane", email: "jane@example.com", address: { ...WHERE, line1: "1 A St" } },
  shippingAddress: { name: "Jane", address: { ...WHERE, line1: "1 A St" } },
};

const quote = (total: number): unknown => ({
  success: true, isShippable: true, total, shipping: 5, currencyCode: "USD", decimalPlaces: 2,
  shippingOptions: [{ groupId: "g", selectionKey: "so:std", name: "Standard", amount: 5, formattedAmount: "$5.00", isSelected: true }],
  selectedSelectionKey: "so:std",
});

const answer = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });

function describeMethod(providerAlias: string, methodAlias: string, sdkConfig: Record<string, unknown> = {}): ExpressCheckoutMethodDto {
  return { providerAlias, methodAlias, displayName: methodAlias, methodType: methodAlias, sdkConfig } as unknown as ExpressCheckoutMethodDto;
}

const createConfig = (method: ExpressCheckoutMethodDto): ExpressCheckoutConfigDto => ({
  methods: [method], amount: 100, subTotal: 100, shipping: 0, tax: 0, currency: "USD", country: "US", countryCode: "US",
  decimalPlaces: 2, requiresShipping: true,
}) as unknown as ExpressCheckoutConfigDto;

const createState = (total: number): unknown => ({
  stateVersion: "v1", billingAddress: {}, shippingAddress: {}, email: "", shippingSameAsBilling: true, shippingGroups: [],
  selectedShippingOptions: {}, selectedDeliveryDates: {}, currencyDecimalPlaces: 2, paymentMethods: [], savedPaymentMethods: [],
  isLoggedIn: false, requiresShipping: true, isDigitalOnly: false, defaultCountryCode: "US", acceptsMarketing: true,
  upsells: { inline: [], interstitial: [], orderBump: [] },
  basket: {
    id: "b", lineItems: [], displaySubTotal: total, displayDiscount: 0, displayTax: 0, displayShipping: 0, total, displayTotal: total,
    formattedDisplayTotal: `$${total}.00`, displayCurrencyCode: "USD", displayCurrencySymbol: "$", currency: "USD", currencySymbol: "$",
    appliedDiscounts: [], errors: [],
  },
});

const createEngine = (state: unknown, api: CheckoutApiClient): CheckoutEngine => new CheckoutEngine({
  state, shippingCountries: [{ code: "US", name: "United States" }], billingCountries: [{ code: "US", name: "United States" }],
  orderTerms: { showCheckbox: false }, storeName: "Test",
} as unknown as CheckoutInitialPayload, api, new PaymentHost());

async function show(adapter: IMerchelloExpressAdapter, method: ExpressCheckoutMethodDto, host: ExpressHostApi): Promise<HTMLElement> {
  const container = document.body.appendChild(document.createElement("div"));
  await adapter.render(container, method, createConfig(method), host);
  expect(container.style.display).not.toBe("none");
  return container;
}

beforeEach(() => {
  window.MerchelloPayment = undefined;
});

afterEach(async () => {
  for (const adapter of [stripeExpressAdapter, braintreeExpressAdapter, worldpayExpressAdapter]) {
    await adapter.teardownAll?.();
  }
  document.body.replaceChildren();
  sessionStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

describe("Stripe's wallets", () => {
  const method = describeMethod("stripe", "applepay", { publishableKey: "pk" });
  let on: Record<string, Handler>;
  let steps: string[];
  let sent: Record<string, unknown>;
  let intent: () => Response;
  let confirmPayment: ReturnType<typeof vi.fn>;
  let assign: ReturnType<typeof vi.fn>;
  let engine: CheckoutEngine;
  let api: CheckoutApiClient;

  beforeEach(() => {
    on = {};
    steps = [];
    sent = {};
    intent = () => answer({ success: true, clientSecret: "cs", paymentIntentId: "pi_1", invoiceId: "inv", amount: 105, currency: "USD" });
    confirmPayment = vi.fn(async () => {
      steps.push("pay");
      return { paymentIntent: { id: "pi_1", status: "succeeded" } };
    });
    vi.stubGlobal("Stripe", () => ({
      elements: () => ({
        create: () => ({ on: (name: string, handler: Handler) => { on[name] = handler; }, mount: vi.fn(), destroy: vi.fn(), update: vi.fn() }),
        update: (options: { amount: number }) => steps.push(`show ${options.amount}`),
        submit: async () => {
          steps.push("submit");
          return {};
        },
      }),
      confirmPayment,
    }));
    vi.stubGlobal("fetch", vi.fn(async (url: string, init?: RequestInit) => {
      if (String(url).endsWith("/express-payment-intent")) {
        steps.push("order");
        sent = JSON.parse(String(init?.body)) as Record<string, unknown>;
        return intent();
      }
      return answer({});
    }));
    assign = vi.fn();
    vi.spyOn(window, "location", "get").mockReturnValue({ ...window.location, origin: "https://shop.example.com", assign } as unknown as Location);

    api = new CheckoutApiClient();
    vi.spyOn(api, "getState").mockResolvedValue(createState(115) as never);
    vi.spyOn(api, "quoteExpressCheckout").mockResolvedValueOnce(quote(105) as never).mockResolvedValue(quote(120) as never);
    vi.spyOn(api, "saveOrderNotes").mockImplementation(async () => {
      steps.push("notes");
      return { success: true } as never;
    });
    engine = createEngine(createState(100), api);
  });

  afterEach(() => engine.dispose());

  async function openSheet(): Promise<void> {
    await show(stripeExpressAdapter, method, engine.createExpressHost());
    await on["shippingaddresschange"]!({ address: WHERE, resolve: vi.fn(), reject: vi.fn() });
    expect(steps).toEqual(["show 10500"]);
  }

  it("make the order first, with what the page still holds, and finish it on the return page", async () => {
    await openSheet();
    engine.setCustomerNote("Ring twice");

    await on["confirm"]!({ ...CONFIRM });

    expect(steps).toEqual(["show 10500", "submit", "notes", "order", "pay"]);
    expect(sent).toMatchObject({
      amount: 105, currency: "USD", selectedShippingKey: "so:std", acceptsMarketing: true,
      customerData: { email: "jane@example.com", fullName: "Jane", shippingAddress: { line1: "1 A St", countryCode: "US" } },
    });
    expect(confirmPayment.mock.calls[0]?.[0]).toMatchObject({
      confirmParams: { return_url: "https://shop.example.com/checkout/return?invoiceId=inv&provider=stripe" },
    });
    expect(assign).toHaveBeenCalledWith("/checkout/return?invoiceId=inv&provider=stripe&payment_intent=pi_1");
    expect(engine.createExpressHost().isProcessing).toBe(true);
  });

  it("are not charged when the order costs more now, and the shopper reads the new total", async () => {
    await openSheet();
    intent = () => answer({ success: false, errorMessage: "?", errorMessageKey: "checkout.totalChangedPayAgain", formattedTotal: "$120.00" }, 400);
    const paymentFailed = vi.fn();

    await on["confirm"]!({ ...CONFIRM, paymentFailed });

    expect(sent.amount).toBe(105); // Not the 120 that the page has just been told
    expect(steps).toEqual(["show 10500", "submit", "order"]);
    expect(paymentFailed).toHaveBeenCalled();
    expect(engine.state.generalError).toContain("$120.00");
    expect(engine.state.basket.displayTotal).toBe(115);
    expect(engine.createExpressHost().isProcessing).toBe(false);
  });

  it("show the total of the order with the street the second time, and are paid then", async () => {
    vi.spyOn(api, "getState").mockResolvedValue(createState(100) as never);
    vi.spyOn(api, "quoteExpressCheckout").mockReset().mockResolvedValue(quote(105) as never); // Always without the street
    const amounts: unknown[] = [];
    intent = () => {
      amounts.push(sent.amount);
      return Number(sent.amount) >= 106
        ? answer({ success: true, clientSecret: "cs", paymentIntentId: "pi_1", invoiceId: "inv", amount: 106, currency: "USD" })
        : answer({ success: false, errorMessageKey: "checkout.totalChangedPayAgain", formattedTotal: "$106.00", total: 106, currency: "USD" }, 400);
    };
    await openSheet();
    await on["confirm"]!({ ...CONFIRM, paymentFailed: vi.fn() });
    expect(steps[steps.length - 1]).toBe("show 10600");
    expect(steps).not.toContain("pay");
    on["cancel"]!({}); // Stripe closes the sheet

    await on["shippingaddresschange"]!({ address: WHERE, resolve: vi.fn(), reject: vi.fn() });
    expect(steps[steps.length - 1]).toBe("show 10600");
    await on["confirm"]!({ ...CONFIRM });

    expect(amounts).toEqual([105, 106]);
    expect(engine.createExpressHost().error).toBeNull();
    expect(steps.filter((step) => step === "pay")).toHaveLength(1);
  });

  it("charge less when the order costs less now", async () => {
    await openSheet();
    intent = () => answer({ success: true, clientSecret: "cs", paymentIntentId: "pi_1", invoiceId: "inv", amount: 95.5, currency: "USD" });

    await on["confirm"]!({ ...CONFIRM });

    expect(steps).toEqual(["show 10500", "submit", "order", "show 9550", "submit", "pay"]);
  });
});

describe("a wallet in another currency", () => {
  it("shows what the server charges, not the total of the page that is rounded in another way", async () => {
    const method = describeMethod("braintree", "applepay", { amount: 65.45, currency: "USD" });
    const createForeignState = (total: number, amount?: number): unknown => {
      const state = createState(total) as { basket: object };
      return { ...state, basket: { ...state.basket, exchangeRate: 0.93 }, expressConfig: amount && { ...createConfig(method), amount } };
    };
    const api = new CheckoutApiClient();
    const getState = vi.spyOn(api, "getState").mockResolvedValue(createForeignState(65.42, 65.45) as never);
    const engine = createEngine(createForeignState(65.42, 65.45), api);

    await engine.refreshStateFromServer();
    expect(engine.state.expressConfig).toMatchObject({ amount: 65.45, methods: [{ sdkConfig: { amount: 65.45 } }] });

    const ask = vi.spyOn(api, "getExpressConfig").mockResolvedValue({ ...createConfig(method), amount: 130.9 });
    getState.mockResolvedValue(createForeignState(130.84) as never); // Another basket, without a new amount for the wallets
    await engine.refreshStateFromServer();
    await vi.waitFor(() => expect(engine.state.expressConfig?.amount).toBe(130.9));
    expect(ask).toHaveBeenCalledTimes(1);
    engine.dispose();
  });
});

describe("a wallet that was refused because the order costs more", () => {
  let api: CheckoutApiClient;
  let engine: CheckoutEngine;
  let host: ExpressHostApi;

  beforeEach(async () => {
    api = new CheckoutApiClient();
    const state = { ...(createState(100) as object), expressConfig: createConfig(describeMethod("braintree", "venmo")) };
    vi.spyOn(api, "getState").mockResolvedValue(createState(100) as never);
    vi.spyOn(api, "quoteExpressCheckout").mockResolvedValue(quote(105) as never);
    vi.spyOn(api, "processExpressCheckout").mockResolvedValue({
      success: false, errorMessageKey: "checkout.totalChangedPayAgain", formattedTotal: "$106.00", total: 106, currency: "USD",
    });
    engine = createEngine(state, api);
    host = engine.createExpressHost();
    await getQuoted("US", "TX");
    await host.processExpressCheckout("braintree", "applepay", "nonce", {} as never, undefined, { approvedTotal: 105, approvedCurrency: "USD" });
  });

  afterEach(() => engine.dispose());

  const getQuoted = async (countryCode: string, regionCode: string): Promise<number> =>
    (await host.quoteExpressCheckout({ countryCode, regionCode })).total;

  it("shows the new total for the same place, and another place its own", async () => {
    expect(engine.state.generalError).toContain("$106.00");
    expect(await getQuoted("US", "TX")).toBe(106);
    expect(await getQuoted("us", "tx")).toBe(106);
    expect(await getQuoted("US", "CA")).toBe(105);
    vi.mocked(api.quoteExpressCheckout).mockResolvedValue(quote(120) as never);
    expect(await getQuoted("US", "TX")).toBe(120);
  });

  it("opens with the new total when it asks for no quote, until the order changes", async () => {
    expect(engine.state.expressConfig?.amount).toBe(106);

    vi.mocked(api.getState).mockResolvedValue(createState(90) as never);
    await engine.refreshStateFromServer();

    expect(engine.state.expressConfig?.amount).toBe(90);
    expect(await getQuoted("US", "TX")).toBe(105);
  });
});

describe("the wallets that the server charges", () => {
  let host: ExpressHostApi;
  let process: ReturnType<typeof vi.fn>;

  beforeEach(() => {
    process = vi.fn(async () => ({ success: false, errorMessage: "Declined" }));
    host = {
      isProcessing: false, error: null, config: null,
      quoteExpressCheckout: vi.fn(async () => quote(105)), processExpressCheckout: process,
    } as unknown as ExpressHostApi;
    vi.spyOn(HTMLScriptElement.prototype, "src", "set").mockImplementation(function (this: HTMLScriptElement) {
      queueMicrotask(() => this.dispatchEvent(new Event("load")));
    });
    vi.stubGlobal("braintree", {
      client: { create: async () => ({}) },
      dataCollector: { create: async () => ({ deviceData: "device" }) },
      applePay: {
        create: async () => ({ createPaymentRequest: (o: unknown) => o, tokenize: async () => ({ nonce: "nonce" }) }),
      },
      googlePayment: {
        create: async () => ({ createPaymentDataRequest: (o?: object) => ({ allowedPaymentMethods: [], ...o }), parseResponse: async () => ({ nonce: "nonce" }) }),
      },
    });
  });

  const shouldApprove = (approvedTotal: number): void => {
    expect(process).toHaveBeenCalledTimes(1);
    expect(process.mock.calls[0]?.[5]).toMatchObject({ approvedTotal, approvedCurrency: "USD" });
  };

  const applePay: Array<[string, IMerchelloExpressAdapter, Record<string, unknown>]> = [
    ["braintree", braintreeExpressAdapter, { clientToken: "token", authorization: "token" }],
    ["worldpay", worldpayExpressAdapter, { appleMerchantId: "merchant.test" }],
  ];

  it.each(applePay)("%s Apple Pay sends the total of the sheet", async (alias, adapter, sdkConfig) => {
    let session: Record<string, (event: unknown) => Promise<void>> = {};
    class FakeApplePaySession {
      static STATUS_SUCCESS = 0;
      static STATUS_FAILURE = 1;
      static canMakePayments = (): boolean => true;
      static supportsVersion = (): boolean => true;
      completeShippingContactSelection = vi.fn();
      completePayment = vi.fn();
      begin(): void {
        session = this as unknown as typeof session;
      }
    }
    vi.stubGlobal("ApplePaySession", FakeApplePaySession);
    const container = await show(adapter, describeMethod(alias, "applepay", sdkConfig), host);
    const pay = (): Promise<void> => session.onpaymentauthorized!({ payment: { token: { paymentData: {} }, shippingContact: CONTACT, billingContact: CONTACT } });

    container.querySelector<HTMLElement>("apple-pay-button")!.click();
    await pay();
    shouldApprove(100);

    process.mockClear();
    host.isProcessing = false;
    container.querySelector<HTMLElement>("apple-pay-button")!.click();
    await session.onshippingcontactselected!({ shippingContact: CONTACT });
    await pay();
    shouldApprove(105);
  });

  const googlePay: Array<[string, IMerchelloExpressAdapter, Record<string, unknown>]> = [
    ["braintree", braintreeExpressAdapter, { clientToken: "token", authorization: "token" }],
    ["worldpay", worldpayExpressAdapter, { googleMerchantId: "merchant" }],
  ];

  it.each(googlePay)("%s Google Pay sends the total of the sheet", async (alias, adapter, sdkConfig) => {
    let options: { paymentDataCallbacks?: { onPaymentDataChanged(data: unknown): Promise<unknown> } } = {};
    let click: () => Promise<void> = async () => undefined;
    let hasAddress = false;
    vi.stubGlobal("google", { payments: { api: { PaymentsClient: class {
      constructor(o: typeof options) { options = o; }
      isReadyToPay = async (): Promise<unknown> => ({ result: true });
      createButton = (o: { onClick: () => Promise<void> }): HTMLElement => {
        click = o.onClick;
        return document.createElement("button");
      };
      loadPaymentData = async (): Promise<unknown> => {
        if (hasAddress) {
          await options.paymentDataCallbacks!.onPaymentDataChanged({ shippingAddress: { countryCode: "US" } });
        }
        return { email: "jane@example.com", paymentMethodData: { tokenizationData: { token: "token" }, info: {} } };
      };
    } } } });
    await show(adapter, describeMethod(alias, "googlepay", sdkConfig), host);

    await click();
    shouldApprove(100);

    process.mockClear();
    hasAddress = true;
    await click();
    shouldApprove(105);
  });

  it("PayPal sends the total of the order that the shopper approved", async () => {
    let buttons: Record<string, (data: unknown, actions: unknown) => Promise<void>> = {};
    vi.stubGlobal("paypal", {
      FUNDING: { PAYPAL: "paypal" },
      Buttons: (config: typeof buttons) => {
        buttons = config;
        return { isEligible: () => true, render: async () => undefined, close: async () => undefined };
      },
    });
    const method = describeMethod("paypal", "paypal");
    await (paypalUnifiedAdapter as unknown as { render(...args: unknown[]): Promise<void> }).render(
      document.body.appendChild(document.createElement("div")),
      createConfig(method),
      { isExpress: true, method, checkout: host },
    );

    await buttons.onApprove!({ orderID: "O-1" }, { order: { get: async () => ({
      payer: { email_address: "jane@example.com" }, purchase_units: [{ amount: { value: "105.00", currency_code: "USD" } }],
    }) } });

    shouldApprove(105);
  });
});
