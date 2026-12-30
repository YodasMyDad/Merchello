/** The page takes over the new total of the order before it asks for a payment, or the server refuses that payment. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutBasketDto, CheckoutInitialPayload, CheckoutShippingOptionDto } from "./types/checkout.types.js";

const address = {
  name: "Jane Buyer", email: "jane@example.com", addressOne: "1 High Street", townCity: "London", postalCode: "SW1A 1AA",
  country: "United Kingdom", countryCode: "GB", phone: "02000000000",
};

const createBasket = (total: number): CheckoutBasketDto =>
  ({
    id: "basket", lineItems: [{ id: "li", sku: "S", name: "Stand", productRootName: "Stand", selectedOptions: [], quantity: 1, lineItemType: 0 }],
    displaySubTotal: 100, displayDiscount: 0, displayTax: 0, displayShipping: total - 100, displayPaymentFee: 0, total, displayTotal: total,
    formattedDisplayTotal: `$${total}`, displayCurrencyCode: "USD", displayCurrencySymbol: "$", currency: "USD", currencySymbol: "$",
    appliedDiscounts: [], errors: [],
  }) as unknown as CheckoutBasketDto;

const option = (selectionKey: string): CheckoutShippingOptionDto =>
  ({ selectionKey, name: selectionKey, cost: 5, isNextDay: false, allowsDeliveryDateSelection: false }) as unknown as CheckoutShippingOptionDto;

describe("a payment that is asked for while a change of the order is saved", () => {
  let api: CheckoutApiClient;
  let engine: CheckoutEngine;

  beforeEach(() => {
    vi.stubGlobal("fetch", vi.fn(async () => new Response("{}", { status: 200, headers: { "content-type": "application/json" } })));
    api = new CheckoutApiClient();
    vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "initiatePayment").mockResolvedValue({ success: false, errorMessage: "Not now" } as never);
    engine = new CheckoutEngine(
      {
        state: {
          stateVersion: "v1", basket: createBasket(105), billingAddress: address, shippingAddress: address, email: "jane@example.com",
          shippingSameAsBilling: true,
          shippingGroups: [{ groupId: "g1", groupName: "Shipment", lineItems: [], shippingOptions: [option("post"), option("courier")] }],
          selectedShippingOptions: { g1: "post" }, selectedDeliveryDates: {}, currencyDecimalPlaces: 2,
          paymentMethods: [{ providerAlias: "gateway", methodAlias: "card", displayName: "Card", integrationType: IntegrationType.HostedFields, isExpressCheckout: false }],
          savedPaymentMethods: [], isLoggedIn: false, requiresShipping: true, isDigitalOnly: false, defaultCountryCode: "GB",
          upsells: { inline: [], interstitial: [], orderBump: [] },
        },
        shippingCountries: [{ code: "GB", name: "United Kingdom" }], billingCountries: [{ code: "GB", name: "United Kingdom" }],
        orderTerms: { showCheckbox: false }, storeName: "Shop", culture: "en", strings: {},
      } as unknown as CheckoutInitialPayload,
      api,
      new PaymentHost(),
    );
  });

  afterEach(() => {
    engine.dispose();
    sessionStorage.clear();
    vi.unstubAllGlobals();
    vi.restoreAllMocks();
  });

  it("is for the new total", async () => {
    await engine.initializeSelectedPaymentForm(); // From now on the server has the email and the address
    vi.mocked(api.initiatePayment).mockClear();
    let answer: (response: unknown) => void = () => {};
    vi.spyOn(api, "saveShipping").mockReturnValue(new Promise((resolve) => (answer = resolve)) as never);

    const saving = engine.selectShippingOption("g1", option("courier"));
    const loading = engine.initializeSelectedPaymentForm();
    await new Promise((resolve) => setTimeout(resolve));
    expect(api.initiatePayment).not.toHaveBeenCalled();

    answer({ success: true, basket: createBasket(112) });
    await Promise.all([saving, loading]);

    expect(vi.mocked(api.initiatePayment).mock.calls[0][0]).toMatchObject({ orderTotalShown: 112, orderCurrencyShown: "USD" });
  });

  it("is for the new total also when the change waited until a refused payment had ended", async () => {
    const queue = engine as unknown as {
      _isPaying: () => boolean;
      _makePayableAgain: () => void;
      _enqueueBasketWrite: <T>(write: () => Promise<T>) => Promise<T>;
    };
    const steps: string[] = [];
    const isPaying = vi.spyOn(queue, "_isPaying").mockReturnValue(true);
    const change = queue._enqueueBasketWrite(async () => "new total on the page").then((answer) => steps.push(answer));
    await Promise.resolve();
    isPaying.mockReturnValue(false);
    queue._makePayableAgain();

    await Promise.all([change, queue._enqueueBasketWrite(async () => steps.push("payment asked for"))]);

    expect(steps).toEqual(["new total on the page", "payment asked for"]);
  });
});
