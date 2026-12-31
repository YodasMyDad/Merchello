/**
 * The wallet shows a quote without the street, and the order with the street costs a little more. The first press is refused
 * with the new total. The sheet must show that total the second time, and then the payment goes through.
 */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import braintreeExpressAdapter from "./adapters/braintree-express-adapter.js";
import worldpayExpressAdapter from "./adapters/worldpay-express-adapter.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, ExpressCheckoutMethodDto } from "./types/checkout.types.js";
import type { IMerchelloExpressAdapter } from "./types/payment-adapter.types.js";

const QUOTED = 105;
const ORDER = 106;
const PLACE = { countryCode: "US", administrativeArea: "TX", postalCode: "78701", locality: "Austin" };
const CONTACT = { ...PLACE, addressLines: ["1 A St"], givenName: "Jane", familyName: "Doe", emailAddress: "jane@example.com" };

/** The last total that the shopper saw in the wallet. */
let shown = "";
/** Presses the button of the wallet that was rendered last and approves the payment. */
let press: () => Promise<unknown>;

class FakeApplePaySession {
  static STATUS_SUCCESS = 0;
  static STATUS_FAILURE = 1;
  static canMakePayments = (): boolean => true;
  static supportsVersion = (): boolean => true;
  static last: Record<string, (event: unknown) => Promise<void>>;
  completePayment = vi.fn();
  constructor(_version: number, request: { total: { amount: string } }) {
    shown = request.total.amount;
    FakeApplePaySession.last = this as unknown as typeof FakeApplePaySession.last;
  }
  completeShippingContactSelection({ newTotal }: { newTotal: { amount: string } }): void {
    shown = newTotal.amount;
  }
  begin = vi.fn();
}

class FakeGooglePay {
  constructor(private readonly options: { paymentDataCallbacks?: {
    onPaymentDataChanged(data: unknown): Promise<{ newTransactionInfo: { totalPrice: string } }>;
  } }) {}
  isReadyToPay = async (): Promise<unknown> => ({ result: true });
  createButton({ onClick }: { onClick: () => Promise<void> }): HTMLElement {
    press = onClick;
    return document.createElement("button");
  }
  async loadPaymentData(request: { transactionInfo: { totalPrice: string } }): Promise<unknown> {
    shown = request.transactionInfo.totalPrice;
    const answer = await this.options.paymentDataCallbacks?.onPaymentDataChanged({ shippingAddress: PLACE });
    shown = answer?.newTransactionInfo.totalPrice ?? shown;
    return { email: "jane@example.com", paymentMethodData: { tokenizationData: { token: "token" }, info: {} } };
  }
}

function stubPayPal(): void {
  vi.stubGlobal("paypal", {
    FUNDING: { PAYPAL: "paypal" },
    Buttons: (on: Record<string, (...args: unknown[]) => Promise<unknown>>) => {
      press = async () => {
        const paymentId = await on.createOrder!();
        await on.onShippingChange!({ paymentId, shipping_address: { country_code: "US", state: "TX", city: "Austin" } }, {});
        await on.onApprove!({});
      };
      return { isEligible: () => true, render: async () => undefined, close: async () => undefined };
    },
  });
}

const braintree = {
  client: { create: async () => ({}) },
  dataCollector: { create: async () => ({ deviceData: "device" }) },
  applePay: { create: async () => ({ createPaymentRequest: (o: unknown) => o, tokenize: async () => ({ nonce: "nonce" }) }) },
  googlePayment: {
    create: async () => ({ createPaymentDataRequest: (o?: object) => ({ allowedPaymentMethods: [], ...o }), parseResponse: async () => ({ nonce: "nonce" }) }),
  },
  paypalCheckout: {
    create: async () => ({
      loadPayPalSDK: async () => undefined,
      createPayment: async ({ amount }: { amount: string }) => {
        shown = amount;
        return "PAY-1";
      },
      updatePayment: async ({ amount }: { amount: string }) => {
        shown = amount;
      },
      tokenizePayment: async () => ({ nonce: "nonce", type: "PayPalAccount", details: { email: "jane@example.com" } }),
    }),
  },
  venmo: {
    create: async () => ({ isBrowserSupported: () => true, tokenize: async () => ({ nonce: "nonce", details: { email: "jane@example.com" } }) }),
  },
};

const createMethod = (providerAlias: string, methodAlias: string, sdkConfig: Record<string, unknown>): ExpressCheckoutMethodDto =>
  ({ providerAlias, methodAlias, displayName: methodAlias, methodType: methodAlias, sdkConfig }) as unknown as ExpressCheckoutMethodDto;

const createState = (method: ExpressCheckoutMethodDto, isDigital: boolean): unknown => ({
  stateVersion: "v1", billingAddress: {}, shippingAddress: {}, email: "", shippingSameAsBilling: true, shippingGroups: [],
  selectedShippingOptions: {}, selectedDeliveryDates: {}, currencyDecimalPlaces: 2, paymentMethods: [], savedPaymentMethods: [],
  isLoggedIn: false, requiresShipping: !isDigital, isDigitalOnly: isDigital, defaultCountryCode: "US", acceptsMarketing: true,
  upsells: { inline: [], interstitial: [], orderBump: [] },
  expressConfig: { methods: [method], amount: QUOTED, subTotal: 100, shipping: 5, tax: 0, currency: "USD", decimalPlaces: 2, requiresShipping: !isDigital },
  basket: {
    id: "b", lineItems: [], displaySubTotal: 100, displayDiscount: 0, displayTax: 0, displayShipping: 5, total: QUOTED, displayTotal: QUOTED,
    formattedDisplayTotal: "$105.00", displayCurrencyCode: "USD", displayCurrencySymbol: "$", currency: "USD", currencySymbol: "$",
    exchangeRate: 1, appliedDiscounts: [], errors: [],
  },
});

beforeEach(() => {
  shown = "";
  window.MerchelloPayment = undefined;
  vi.stubGlobal("braintree", braintree);
  vi.stubGlobal("ApplePaySession", FakeApplePaySession);
  vi.stubGlobal("google", { payments: { api: { PaymentsClient: FakeGooglePay } } });
  stubPayPal();
  vi.spyOn(HTMLScriptElement.prototype, "src", "set").mockImplementation(function (this: HTMLScriptElement) {
    queueMicrotask(() => this.dispatchEvent(new Event("load")));
  });
  vi.spyOn(window, "location", "get").mockReturnValue({ ...window.location, origin: "https://shop.example.com", assign: vi.fn() } as unknown as Location);
});

afterEach(async () => {
  await braintreeExpressAdapter.teardownAll?.();
  await worldpayExpressAdapter.teardownAll?.();
  document.body.replaceChildren();
  sessionStorage.clear();
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});

const BRAINTREE = { clientToken: "token", authorization: "token" };
const WALLETS: Array<[string, string, IMerchelloExpressAdapter, Record<string, unknown>]> = [
  ["braintree", "applepay", braintreeExpressAdapter, BRAINTREE],
  ["braintree", "googlepay", braintreeExpressAdapter, BRAINTREE],
  ["braintree", "paypal", braintreeExpressAdapter, BRAINTREE],
  ["braintree", "venmo", braintreeExpressAdapter, BRAINTREE],
  ["worldpay", "applepay", worldpayExpressAdapter, { appleMerchantId: "merchant.test" }],
  ["worldpay", "googlepay", worldpayExpressAdapter, { googleMerchantId: "merchant" }],
];

describe.each([["with a delivery", false], ["without a delivery", true]])("a basket %s", (_name, isDigital) => {
  it.each(WALLETS)("%s %s shows and pays the new total at the second press", async (providerAlias, methodAlias, adapter, sdkConfig) => {
    const method = createMethod(providerAlias, methodAlias, sdkConfig);
    const state = createState(method, isDigital);
    const api = new CheckoutApiClient();
    vi.spyOn(api, "getState").mockImplementation(async () => structuredClone({ ...(state as object), expressConfig: null }) as never);
    vi.spyOn(api, "quoteExpressCheckout").mockImplementation(async () => ({
      success: true, isShippable: true, total: QUOTED, shipping: 5, tax: 0, currencyCode: "USD", decimalPlaces: 2, selectedSelectionKey: "so:std",
      shippingOptions: [{ groupId: "g", selectionKey: "so:std", name: "Standard", amount: 5, formattedAmount: "$5.00", isSelected: true }],
    }) as never);
    const presses: unknown[] = [];
    vi.spyOn(api, "processExpressCheckout").mockImplementation(async ({ approvedTotal }) => {
      const isPaid = Number(approvedTotal) >= ORDER;
      presses.push({ shown, approvedTotal, isPaid });
      return isPaid
        ? { success: true, invoiceId: "inv", redirectUrl: "/checkout/confirmation/inv" }
        : { success: false, errorMessageKey: "checkout.totalChangedPayAgain", formattedTotal: "$106.00", total: ORDER, currency: "USD" };
    });
    const engine = new CheckoutEngine({
      state, shippingCountries: [{ code: "US", name: "United States" }], billingCountries: [{ code: "US", name: "United States" }],
      orderTerms: { showCheckbox: false }, storeName: "Test",
    } as unknown as CheckoutInitialPayload, api, new PaymentHost());

    for (let i = 0; i < 2; i++) {
      // The page renders the buttons again when the amount changes
      await adapter.teardownAll?.();
      const container = document.body.appendChild(document.createElement("div"));
      await adapter.render(container, method, engine.state.expressConfig!, engine.createExpressHost());
      expect(container.style.display).not.toBe("none");
      if (methodAlias === "applepay") {
        press = async () => {
          container.querySelector<HTMLElement>("apple-pay-button")!.click();
          if (!isDigital) {
            await FakeApplePaySession.last.onshippingcontactselected!({ shippingContact: PLACE });
          }
          await FakeApplePaySession.last.onpaymentauthorized!({ payment: { token: { paymentData: {} }, shippingContact: CONTACT, billingContact: CONTACT } });
        };
      } else if (methodAlias === "venmo") {
        press = async () => {
          container.querySelector("button")!.click();
          await vi.waitFor(() => expect(presses).toHaveLength(i + 1));
          await vi.waitFor(() => expect(engine.createExpressHost().isProcessing).toBe(i === 1));
        };
      }
      await press();
    }
    engine.dispose();

    const totals = methodAlias === "venmo" ? ["", ""] : ["105.00", "106.00"]; // Venmo shows no total
    expect(presses).toEqual([
      { shown: totals[0], approvedTotal: QUOTED, isPaid: false },
      { shown: totals[1], approvedTotal: ORDER, isPaid: true },
    ]);
  });
});
