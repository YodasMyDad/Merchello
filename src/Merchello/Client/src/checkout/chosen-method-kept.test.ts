/** The payment method that the shopper chose stays chosen when the page reads the order again. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutBasketDto, CheckoutInitialPayload, CheckoutStateDto, PaymentMethodDto } from "./types/checkout.types.js";

const address = {
  name: "Jane Buyer", email: "jane@example.com", addressOne: "1 High Street", townCity: "London", postalCode: "SW1A 1AA",
  country: "United Kingdom", countryCode: "GB", phone: "02000000000",
};
const createMethod = (providerAlias: string): PaymentMethodDto =>
  ({ providerAlias, methodAlias: "pay", displayName: providerAlias, integrationType: IntegrationType.Redirect, isExpressCheckout: false }) as PaymentMethodDto;
const visa = { id: "visa", providerAlias: "stripe", displayLabel: "Visa ending 4242", isDefault: true, isExpired: false };
const addOn = { productId: "p2", productRootId: "r2", name: "Cable", hasVariants: false, availableForPurchase: true, price: 5, formattedPrice: "$5.00" };

const createBasket = (total: number): CheckoutBasketDto =>
  ({
    id: "basket", lineItems: [{ id: "li", sku: "S", name: "Stand", productRootName: "Stand", selectedOptions: [], quantity: 1, lineItemType: 0 }],
    displaySubTotal: total, displayDiscount: 0, displayTax: 0, displayShipping: 0, displayPaymentFee: 0, total, displayTotal: total,
    formattedDisplayTotal: `$${total}`, displayCurrencyCode: "USD", displayCurrencySymbol: "$", currency: "USD", currencySymbol: "$",
    appliedDiscounts: [], errors: [],
  }) as unknown as CheckoutBasketDto;

const createState = (total: number, changes: Record<string, unknown> = {}): CheckoutStateDto =>
  ({
    stateVersion: "v1", basket: createBasket(total), billingAddress: address, shippingAddress: address, email: "jane@example.com",
    shippingSameAsBilling: true, shippingGroups: [], selectedShippingOptions: {}, selectedDeliveryDates: {}, currencyDecimalPlaces: 2,
    paymentMethods: [createMethod("bank"), createMethod("klarna")], savedPaymentMethods: [visa], isLoggedIn: true,
    requiresShipping: false, isDigitalOnly: false, defaultCountryCode: "GB",
    upsells: { inline: [], interstitial: [], orderBump: [{ upsellRuleId: "u1", heading: "Add", products: [addOn] }] },
    ...changes,
  }) as unknown as CheckoutStateDto;

describe("the payment method that the shopper chose", () => {
  let api: CheckoutApiClient;
  let engine: CheckoutEngine;

  function open(state: CheckoutStateDto): void {
    engine = new CheckoutEngine(
      {
        state, shippingCountries: [{ code: "GB", name: "United Kingdom" }], billingCountries: [{ code: "GB", name: "United Kingdom" }],
        orderTerms: { showCheckbox: false }, storeName: "Shop", culture: "en", strings: {},
      } as unknown as CheckoutInitialPayload,
      api,
      new PaymentHost(),
    );
  }

  const choose = (alias: string): Promise<void> =>
    engine.selectPaymentMethod(engine.state.paymentMethods.find((m) => m.providerAlias === alias)!);

  beforeEach(() => {
    Element.prototype.scrollIntoView = vi.fn();
    vi.stubGlobal("fetch", vi.fn(async () =>
      new Response(JSON.stringify({ isCurrent: true, success: true }), { status: 200, headers: { "content-type": "application/json" } })));
    api = new CheckoutApiClient();
    for (const name of ["saveAddresses", "captureAddress", "captureEmail", "trackUpsellEvents", "addProductToBasket"] as const) {
      vi.spyOn(api, name).mockResolvedValue({ success: true } as never);
    }
    vi.spyOn(api, "signIn").mockResolvedValue({ success: true } as never);
    vi.spyOn(api, "selectPaymentMethod").mockResolvedValue(createBasket(105) as never);
    vi.spyOn(api, "getState").mockResolvedValue(createState(110));
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true, integrationType: IntegrationType.Redirect, providerAlias: "klarna", methodAlias: "pay", invoiceId: "inv",
      sessionId: "s1", redirectUrl: "https://pay.test/",
    });
    vi.spyOn(api, "processSavedPayment").mockResolvedValue({ success: true, invoiceId: "inv", redirectUrl: "/checkout/confirmation/inv" });
    open(createState(105));
  });

  afterEach(() => {
    engine.dispose();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    sessionStorage.clear();
  });

  function expectKlarna(): void {
    expect(engine.state.selectedPaymentMethodKey).toBe("klarna:pay");
    expect(engine.state.selectedSavedMethodId).toBeNull();
  }

  it("starts with the saved card", () => {
    expect(engine.state.selectedSavedMethodId).toBe("visa");
  });

  it("stays after an add-on, and Pay does not charge the saved card", async () => {
    await choose("klarna");
    await engine.toggleOrderBump(addOn as never, "u1", true);
    expectKlarna();

    await engine.submitOrder();

    expect(api.processSavedPayment).not.toHaveBeenCalled();
    expect(api.initiatePayment).toHaveBeenCalledWith(expect.objectContaining({ providerAlias: "klarna" }));
  });

  it("stays after Pay was refused because the total changed", async () => {
    await choose("klarna");
    vi.mocked(api.initiatePayment).mockResolvedValueOnce({
      success: false, errorMessage: "x", errorMessageKey: "checkout.totalChangedPayAgain", orderTotal: 110, orderCurrency: "USD",
      formattedTotal: "$110.00", integrationType: IntegrationType.Redirect,
    });
    const emit = vi.fn();
    vi.stubGlobal("MerchelloCheckout", { emit });
    await engine.submitOrder();
    expectKlarna();
    expect(emit).toHaveBeenCalledWith("checkout:error", expect.objectContaining({
      error_type: "payment_refused", error_message: expect.stringContaining("$110"), step: "payment", stage: "payment",
    }));

    await engine.submitOrder();

    expect(api.processSavedPayment).not.toHaveBeenCalled();
  });

  it("stays after the back button", async () => {
    await choose("klarna");
    await engine.submitOrder();
    await engine.recoverFromBfcache();
    expectKlarna();
  });

  it("stays when it is the saved card", async () => {
    vi.mocked(api.getState).mockResolvedValue(createState(110, { savedPaymentMethods: [{ ...visa, isDefault: false }, { ...visa, id: "other" }] }));
    await engine.refreshStateFromServer();
    expect(engine.state.selectedSavedMethodId).toBe("visa");
  });

  it("changes when the shop no longer offers it, and the shopper is told", async () => {
    await choose("klarna");
    const announce = vi.spyOn(engine, "announce");
    vi.mocked(api.getState).mockResolvedValue(createState(110, { paymentMethods: [createMethod("bank")] }));

    await engine.refreshStateFromServer();

    expect(engine.state.selectedPaymentMethodKey).toBe("");
    expect(engine.state.selectedSavedMethodId).toBe("visa");
    expect(announce).toHaveBeenCalledWith(expect.stringContaining("no longer available"));
    expect(engine.state.paymentError).toContain("no longer available");
    expect(api.selectPaymentMethod).toHaveBeenLastCalledWith(expect.objectContaining({ providerAlias: "stripe" }));
  });

  it("is replaced by another method when the saved card has expired", async () => {
    const announce = vi.spyOn(engine, "announce");
    vi.mocked(api.getState).mockResolvedValue(createState(110, { savedPaymentMethods: [{ ...visa, isExpired: true }] }));

    await engine.refreshStateFromServer();

    expect(engine.state.selectedSavedMethodId).toBeNull();
    expect(engine.state.selectedPaymentMethodKey).toBe("bank:pay");
    expect(announce).toHaveBeenCalledWith(expect.stringContaining("no longer available"));
  });

  it.each([
    ["card fields", IntegrationType.HostedFields],
    ["the fields of a purchase order", IntegrationType.DirectForm],
  ])("shows the form of the method that replaces it: %s", async (_, integrationType) => {
    const teardown = vi.spyOn(PaymentHost.prototype, "teardownCurrentAdapter");
    vi.mocked(api.getState).mockResolvedValue(createState(105, {
      paymentMethods: [{ ...createMethod("bank"), integrationType }], savedPaymentMethods: [{ ...visa, isExpired: true }],
    }));
    vi.useFakeTimers();
    try {
      await engine.refreshStateFromServer();
      await vi.advanceTimersByTimeAsync(500);
    } finally {
      vi.useRealTimers();
    }

    expect(engine.state.selectedPaymentMethodKey).toBe("bank:pay");
    expect(teardown).toHaveBeenCalled();
    expect(api.initiatePayment).toHaveBeenCalledWith(expect.objectContaining({ providerAlias: "bank" }));
  });

  it("stays when the shop offers nothing at the moment", async () => {
    await choose("klarna");
    vi.mocked(api.getState).mockResolvedValue(createState(110, { paymentMethods: [], savedPaymentMethods: [] }));
    await engine.refreshStateFromServer();
    vi.mocked(api.getState).mockResolvedValue(createState(110));
    await engine.refreshStateFromServer();
    expectKlarna();
  });

  it("gives way to the saved card when the shopper signs in", async () => {
    engine.dispose();
    open(createState(105, { isLoggedIn: false, savedPaymentMethods: [] }));
    expect(engine.state.selectedPaymentMethodKey).toBe("bank:pay");

    engine.setSignInPassword("secret");
    await engine.signIn();

    expect(engine.state.isLoggedIn).toBe(true);
    expect(engine.state.selectedSavedMethodId).toBe("visa");
  });
});
