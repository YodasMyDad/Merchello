import { describe, expect, it, vi, beforeEach, afterEach } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import { MerchelloSaveShortcutController } from "../shared/controllers/save-shortcut.controller.js";
import "../storefront-widgets/mini-cart.element.js";
import type { MerchelloMiniCartElement } from "../storefront-widgets/mini-cart.element.js";
import type { CheckoutInitialPayload, CheckoutStateDto, PaymentMethodDto } from "./types/checkout.types.js";

function createPayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-reg-1",
      lineItems: [
        {
          id: "li-1",
          sku: "SKU-1",
          name: "Coffee",
          productRootName: "Coffee",
          selectedOptions: [],
          quantity: 1,
          unitPrice: 50,
          lineTotal: 50,
          formattedUnitPrice: "$50.00",
          formattedLineTotal: "$50.00",
          displayUnitPrice: 50,
          displayLineTotal: 50,
          formattedDisplayUnitPrice: "$50.00",
          formattedDisplayLineTotal: "$50.00",
          displayUnitPriceWithAddons: 50,
          displayLineTotalWithAddons: 50,
          formattedDisplayUnitPriceWithAddons: "$50.00",
          formattedDisplayLineTotalWithAddons: "$50.00",
          taxRate: 0,
          isTaxable: false,
          lineItemType: 0,
        },
      ],
      subTotal: 50,
      discount: 0,
      adjustedSubTotal: 50,
      tax: 0,
      shipping: 0,
      paymentFee: 0,
      total: 50,
      isTaxEstimated: false,
      formattedSubTotal: "$50.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$50.00",
      formattedTax: "$0.00",
      formattedShipping: "$0.00",
      formattedPaymentFee: "$0.00",
      formattedTotal: "$50.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 50,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 0,
      displayPaymentFee: 0,
      displayTotal: 50,
      formattedDisplaySubTotal: "$50.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$0.00",
      formattedDisplayPaymentFee: "$0.00",
      formattedDisplayTotal: "$50.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 50,
      formattedTaxInclusiveDisplaySubTotal: "$50.00",
      taxInclusiveDisplayDiscount: 0,
      formattedTaxInclusiveDisplayDiscount: "$0.00",
      appliedDiscounts: [
        {
          id: "disc-1",
          code: "SAVE10",
          name: "Save 10",
          amount: 10,
          formattedAmount: "$10.00",
          isAutomatic: false,
        },
      ],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [],
    selectedShippingOptions: {},
    selectedDeliveryDates: {},
    billingAddress: {
      name: "Buyer",
      addressOne: "1 Main St",
      townCity: "Austin",
      countyState: "TX",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
      email: "buyer@example.com",
      phone: "555-1234",
    },
    shippingAddress: {
      name: "Buyer",
      addressOne: "1 Main St",
      townCity: "Austin",
      countyState: "TX",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
      email: "buyer@example.com",
      phone: "555-1234",
    },
    shippingSameAsBilling: true,
    email: "buyer@example.com",
    acceptsMarketing: false,
    currentStep: "payment",
    hasDigitalProducts: false,
    requiresShipping: false,
    isDigitalOnly: true,
    isLoggedIn: false,
    memberEmail: null,
    hasActiveCodeDiscounts: true,
    billingPhoneRequired: false,
    isSimpleMode: true,
    defaultCountryCode: "US",
    currencyDecimalPlaces: 2,
    paymentMethods: [
      {
        providerAlias: "stripe",
        methodAlias: "cards",
        displayName: "Card",
        integrationType: 20, // HostedFields
        isExpressCheckout: false,
        showInCheckout: true,
        supportsVaulting: true,
        sortOrder: 0,
      },
      {
        providerAlias: "paypal",
        methodAlias: "paypal",
        displayName: "PayPal",
        integrationType: 10, // Redirect
        isExpressCheckout: false,
        showInCheckout: true,
        supportsVaulting: false,
        sortOrder: 1,
      },
    ],
    savedPaymentMethods: [],
    canSavePaymentMethods: true,
    expressConfig: {
      methods: [
        {
          providerAlias: "stripe",
          methodAlias: "applepay",
          displayName: "Apple Pay",
          methodType: "applepay",
          sdkConfig: { amount: 5000, currency: "usd" },
        },
      ],
      amount: 50,
      subTotal: 50,
      shipping: 0,
      tax: 0,
      currency: "USD",
      country: "US",
      decimalPlaces: 2,
    },
    appliedGiftCards: [
      {
        giftCardId: "gc-1",
        maskedCode: "****-1234",
        currencyCode: "USD",
        appliedAmount: 50,
        formattedAppliedAmount: "$50.00",
        availableBalance: 50,
        formattedAvailableBalance: "$50.00",
      },
    ],
    giftCardTotal: 50,
    formattedGiftCardTotal: "$50.00",
    remainingBalanceDue: 0,
    formattedRemainingBalanceDue: "$0.00",
    isFullyCoveredByGiftCards: true,
    upsells: { interstitial: [], inline: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: { showCheckbox: false, checkboxRequired: false, checkboxText: "" },
    storeName: "Test Store",
  };
}

describe("Pre-v19 Parity Audit Frontend Regressions", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("suppresses payment form initialization on zero-total / gift-card-covered orders and uses remainingBalanceDue in payment context", async () => {
    const api = new CheckoutApiClient();
    const payload = createPayload();
    const engine = new CheckoutEngine(payload, api, new PaymentHost());

    expect(engine.isZeroTotalOrder).toBe(true);
    expect(engine.canInitializePaymentForm()).toBe(false);
    expect(engine.getPaymentCustomerContext().amount).toBe(0);

    // Removing the gift card restores balance to $50 and syncs express amounts
    vi.spyOn(api, "removeGiftCard").mockResolvedValue({
      success: true,
      appliedGiftCards: [],
      giftCardTotal: 0,
      formattedGiftCardTotal: "$0.00",
      remainingBalanceDue: 50,
      formattedRemainingBalanceDue: "$50.00",
      isFullyCoveredByGiftCards: false,
    });

    await engine.removeGiftCard("gc-1");

    expect(engine.isZeroTotalOrder).toBe(false);
    expect(engine.canInitializePaymentForm()).toBe(true);
    expect(engine.getPaymentCustomerContext().amount).toBe(50);
    expect(engine.state.expressConfig?.methods[0]?.sdkConfig?.amount).toBe(5000);
    engine.dispose();
  });

  it("refreshes applied gift cards on removeDiscount and syncs payment method unconditionally for PaymentMethodDiscountRule", async () => {
    const api = new CheckoutApiClient();
    const payload = createPayload({
      appliedGiftCards: [
        {
          giftCardId: "gc-partial",
          maskedCode: "****-9999",
          currencyCode: "USD",
          appliedAmount: 20,
          formattedAppliedAmount: "$20.00",
          availableBalance: 20,
          formattedAvailableBalance: "$20.00",
        },
      ],
      giftCardTotal: 20,
      remainingBalanceDue: 30,
      formattedRemainingBalanceDue: "$30.00",
      isFullyCoveredByGiftCards: false,
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());

    vi.spyOn(api, "removeDiscount").mockResolvedValue({
      success: true,
      basket: { ...payload.state.basket, total: 60, displayTotal: 60, appliedDiscounts: [] },
      warnings: [],
    });
    const getAppliedSpy = vi.spyOn(api, "getAppliedGiftCards").mockResolvedValue({
      success: true,
      appliedGiftCards: payload.state.appliedGiftCards ?? [],
      giftCardTotal: 20,
      formattedGiftCardTotal: "$20.00",
      remainingBalanceDue: 40,
      formattedRemainingBalanceDue: "$40.00",
      isFullyCoveredByGiftCards: false,
    });

    await engine.removeDiscount("disc-1");
    expect(getAppliedSpy).toHaveBeenCalledTimes(1);
    expect(engine.state.remainingBalanceDue).toBe(40);
    expect(engine.getPaymentCustomerContext().amount).toBe(40);

    // Selecting a zero-fee payment method MUST still call /payment-method for PaymentMethodDiscountRule
    const selectMethodSpy = vi.spyOn(api, "selectPaymentMethod").mockResolvedValue(payload.state.basket);
    await engine.selectPaymentMethod(payload.state.paymentMethods[1] as PaymentMethodDto);
    expect(selectMethodSpy).toHaveBeenCalledWith({ providerAlias: "paypal", methodAlias: "paypal" });

    engine.dispose();
  });

  it("loads saved addresses after inline signIn and clears them on signOut", async () => {
    const api = new CheckoutApiClient();
    const payload = createPayload({ isLoggedIn: false });
    const engine = new CheckoutEngine(payload, api, new PaymentHost());

    engine.setEmail("member@example.com");
    engine.setSignInPassword("ValidPass123!");
    vi.spyOn(api, "signIn").mockResolvedValue({ success: true });
    vi.spyOn(api, "getState").mockResolvedValue({ ...payload.state, isLoggedIn: true, memberEmail: "member@example.com" });
    const savedAddrSpy = vi.spyOn(api, "getSavedAddresses").mockResolvedValue([
      { id: "addr-1", label: "Home", addressType: "Shipping", addressOne: "99 Oak Ave", townCity: "Austin", postalCode: "78701", countryCode: "US", isDefault: true },
    ]);
    vi.spyOn(api, "signOut").mockResolvedValue({ success: true });

    await engine.signIn();
    await new Promise((r) => setTimeout(r, 0));
    expect(savedAddrSpy).toHaveBeenCalledTimes(1);
    expect(engine.state.savedAddresses.length).toBe(1);

    vi.spyOn(api, "getState").mockResolvedValue({ ...payload.state, isLoggedIn: false, memberEmail: null });
    await engine.signOut();
    expect(engine.state.savedAddresses).toEqual([]);
    engine.dispose();
  });

  it("MerchelloSaveShortcutController cancels merchello:before-store-change when workspace is dirty", () => {
    const host = {
      addController: vi.fn(),
      removeController: vi.fn(),
      requestUpdate: vi.fn(),
      updateComplete: Promise.resolve(true),
    };
    let dirty = true;
    const controller = new MerchelloSaveShortcutController(host, {
      onSave: vi.fn(),
      isDirty: () => dirty,
    });
    controller.hostConnected();

    const detail = { isDirty: false };
    const event = new CustomEvent("merchello:before-store-change", { cancelable: true, detail });
    const notCancelled = window.dispatchEvent(event);
    expect(notCancelled).toBe(false);
    expect(detail.isDirty).toBe(true);

    dirty = false;
    const cleanDetail = { isDirty: false };
    const cleanEvent = new CustomEvent("merchello:before-store-change", { cancelable: true, detail: cleanDetail });
    expect(window.dispatchEvent(cleanEvent)).toBe(true);
    expect(cleanDetail.isDirty).toBe(false);

    controller.hostDisconnected();
  });

  it("merchello-mini-cart derives discount endpoint from api-base and honors credentials attribute", async () => {
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({ items: [], itemCount: 0, isEmpty: true, success: true }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    el.setAttribute("api-base", "https://api.example.com/api/merchello/storefront");
    el.setAttribute("credentials", "include");
    document.body.appendChild(el);
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "https://api.example.com/api/merchello/storefront/basket",
      expect.objectContaining({ credentials: "include" }),
    );
  });
});
