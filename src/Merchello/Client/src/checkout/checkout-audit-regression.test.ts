import { describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import "./components/merchello-order-summary.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";

function createPayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-audit",
      lineItems: [
        {
          id: "li-1",
          sku: "PRO-MONTHLY",
          name: "Pro Plan",
          productRootName: "Pro Plan",
          selectedOptions: [],
          quantity: 1,
          unitPrice: 29,
          lineTotal: 29,
          formattedUnitPrice: "$29.00",
          formattedLineTotal: "$29.00",
          displayUnitPrice: 29,
          displayLineTotal: 29,
          formattedDisplayUnitPrice: "$29.00",
          formattedDisplayLineTotal: "$29.00",
          displayUnitPriceWithAddons: 29,
          displayLineTotalWithAddons: 29,
          formattedDisplayUnitPriceWithAddons: "$29.00",
          formattedDisplayLineTotalWithAddons: "$29.00",
          taxRate: 0,
          isTaxable: false,
          lineItemType: 0,
          isSubscription: true,
          subscriptionBillingInterval: "Month",
          subscriptionBillingIntervalCount: 1,
          customProperties: { Engraving: "Happy Birthday" },
        },
      ],
      subTotal: 29,
      discount: 0,
      adjustedSubTotal: 29,
      tax: 0,
      shipping: 0,
      paymentFee: 0,
      total: 29,
      isTaxEstimated: false,
      formattedSubTotal: "$29.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$29.00",
      formattedTax: "$0.00",
      formattedShipping: "$0.00",
      formattedPaymentFee: "$0.00",
      formattedTotal: "$29.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 29,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 0,
      displayPaymentFee: 0,
      displayTotal: 29,
      formattedDisplaySubTotal: "$29.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$0.00",
      formattedDisplayPaymentFee: "$0.00",
      formattedDisplayTotal: "$29.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 29,
      formattedTaxInclusiveDisplaySubTotal: "$29.00",
      taxInclusiveDisplayDiscount: 0,
      formattedTaxInclusiveDisplayDiscount: "$0.00",
      appliedDiscounts: [],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [],
    selectedShippingOptions: {},
    selectedDeliveryDates: {},
    billingAddress: {
      name: "Test Buyer",
      addressOne: "1 Main St",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
    },
    shippingAddress: null,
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
    paymentMethods: [],
    savedPaymentMethods: [],
    canSavePaymentMethods: true,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: { showCheckbox: true, checkboxText: "I agree to terms", checkboxRequired: true },
    storeName: "Audit Store",
  };
}

describe("Audit regression: checkout consents, gift-card refresh & mixed-cart summary", () => {
  it("requires member account creation and blocks canSubmit for guest subscription baskets without password", () => {
    const guestPayload = createPayload({ isLoggedIn: false });
    guestPayload.state.basket.total = 0;
    guestPayload.state.basket.displayTotal = 0;

    const guestEngine = new CheckoutEngine(guestPayload, new CheckoutApiClient(), new PaymentHost());
    expect(guestEngine.hasSubscriptionItems).toBe(true);
    expect(guestEngine.state.createAccount).toBe(true);

    // Trying to toggle createAccount off while guest has subscription keeps it enabled
    guestEngine.setCreateAccount(false);
    expect(guestEngine.state.createAccount).toBe(true);

    // Even with consents checked, guest without valid password cannot submit
    guestEngine.setAcceptedTerms(true);
    guestEngine.setAcceptedRecurringBilling(true);
    expect(guestEngine.canSubmit).toBe(false);

    // Subscription baskets are never zero-total orders even at $0 (a payment method is required for recurring billing)
    const memberNoMethodPayload = createPayload({ isLoggedIn: true, memberEmail: "buyer@example.com" });
    memberNoMethodPayload.state.basket.total = 0;
    memberNoMethodPayload.state.basket.displayTotal = 0;
    const memberNoMethodEngine = new CheckoutEngine(memberNoMethodPayload, new CheckoutApiClient(), new PaymentHost());
    memberNoMethodEngine.setAcceptedTerms(true);
    memberNoMethodEngine.setAcceptedRecurringBilling(true);
    expect(memberNoMethodEngine.isZeroTotalOrder).toBe(false);
    expect(memberNoMethodEngine.canSubmit).toBe(false);

    // Logged-in member with a payment method and both consents checked CAN submit subscription order
    const memberPayload = createPayload({
      isLoggedIn: true,
      memberEmail: "buyer@example.com",
      paymentMethods: [
        {
          providerAlias: "stripe",
          methodAlias: "cards",
          displayName: "Card",
          integrationType: 0,
          supportsVaulting: true,
          isExpressCheckout: false,
          showInCheckout: true,
          sortOrder: 0,
        },
      ],
    });
    const memberEngine = new CheckoutEngine(memberPayload, new CheckoutApiClient(), new PaymentHost());
    memberEngine.setAcceptedTerms(true);
    memberEngine.setAcceptedRecurringBilling(true);
    expect(memberEngine.canSubmit).toBe(true);
  });

  it("forwards acceptedTerms and acceptedRecurringBilling on completeFreeOrder", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    const freeSpy = vi.spyOn(api, "completeFreeOrder").mockResolvedValue({
      success: true,
      invoiceId: "inv-1",
      redirectUrl: "/checkout/confirmation/inv-1",
    });

    const payload = createPayload({ isLoggedIn: true, memberEmail: "buyer@example.com" });
    payload.state.basket.lineItems[0].isSubscription = false;
    payload.state.basket.total = 0;
    payload.state.basket.displayTotal = 0;

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    engine.setAcceptedTerms(true);
    engine.setAcceptedRecurringBilling(true);
    await engine.submitOrder();

    expect(freeSpy).toHaveBeenCalledTimes(1);
    const req = freeSpy.mock.calls[0]?.[0];
    expect(req).toBeDefined();
    expect(req?.acceptedTerms).toBe(true);
    expect(req?.acceptedRecurringBilling).toBe(true);
    expect(req?.idempotencyKey).toBeTruthy();
  });

  it("refreshes applied gift cards when checkout basket totals change", async () => {
    const api = new CheckoutApiClient();
    const refreshSpy = vi.spyOn(api, "getAppliedGiftCards").mockResolvedValue({
      success: true,
      appliedGiftCards: [
        {
          giftCardId: "gc-1",
          maskedCode: "****-9999",
          currencyCode: "USD",
          appliedAmount: 10,
          formattedAppliedAmount: "$10.00",
          availableBalance: 10,
          formattedAvailableBalance: "$10.00",
        },
      ],
      giftCardTotal: 10,
      formattedGiftCardTotal: "$10.00",
      remainingBalanceDue: 9,
      formattedRemainingBalanceDue: "$9.00",
      isFullyCoveredByGiftCards: false,
    });
    vi.spyOn(api, "applyDiscount").mockResolvedValue({
      success: true,
      basket: {
        ...createPayload().state.basket,
        total: 19,
        displayTotal: 19,
        formattedDisplayTotal: "$19.00",
        appliedDiscounts: [
          {
            id: "disc-1",
            name: "SAVE10",
            code: "SAVE10",
            amount: 10,
            formattedAmount: "$10.00",
            isAutomatic: false,
          },
        ],
      },
    });

    const payload = createPayload({
      isLoggedIn: true,
      memberEmail: "buyer@example.com",
      appliedGiftCards: [
        {
          giftCardId: "gc-1",
          maskedCode: "****-9999",
          currencyCode: "USD",
          appliedAmount: 10,
          formattedAppliedAmount: "$10.00",
          availableBalance: 10,
          formattedAvailableBalance: "$10.00",
        },
      ],
      giftCardTotal: 10,
      formattedGiftCardTotal: "$10.00",
      remainingBalanceDue: 19,
      formattedRemainingBalanceDue: "$19.00",
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    engine.setDiscountCodeInput("SAVE10");
    await engine.applyDiscountCode();

    expect(refreshSpy).toHaveBeenCalledTimes(1);
    expect(engine.state.remainingBalanceDue).toBe(9);
    expect(engine.state.formattedRemainingBalanceDue).toBe("$9.00");
  });

  it("renders customProperties and mixed-cart Due today / Recurring charges in merchello-order-summary", async () => {
    const payload = createPayload({ isLoggedIn: true, memberEmail: "buyer@example.com" });
    payload.state.basket.lineItems.push({
      ...payload.state.basket.lineItems[0],
      id: "li-oneoff",
      sku: "MUG-1",
      name: "Ceramic Mug",
      productRootName: "Ceramic Mug",
      isSubscription: false,
      subscriptionBillingInterval: null,
      subscriptionBillingIntervalCount: null,
      unitPrice: 15,
      lineTotal: 15,
      displayUnitPrice: 15,
      displayLineTotal: 15,
      formattedDisplayLineTotal: "$15.00",
      formattedDisplayLineTotalWithAddons: "$15.00",
      customProperties: null,
    });
    payload.state.basket.total = 44;
    payload.state.basket.displayTotal = 44;
    payload.state.basket.formattedDisplayTotal = "$44.00";

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const text = el.textContent ?? "";
    expect(text).toContain("Engraving:");
    expect(text).toContain("Happy Birthday");
    expect(text).toContain("Due today");
    expect(text).toContain("Recurring charges");
    el.remove();
  });
});
