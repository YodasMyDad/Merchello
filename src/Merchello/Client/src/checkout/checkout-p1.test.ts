import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";

function createP1Payload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-p1",
      lineItems: [
        {
          id: "li-1",
          sku: "FREE-ITEM",
          name: "Promo Tee",
          productRootName: "Promo Tee",
          selectedOptions: [],
          quantity: 1,
          unitPrice: 20,
          lineTotal: 20,
          formattedUnitPrice: "$20.00",
          formattedLineTotal: "$20.00",
          displayUnitPrice: 20,
          displayLineTotal: 20,
          formattedDisplayUnitPrice: "$20.00",
          formattedDisplayLineTotal: "$20.00",
          displayUnitPriceWithAddons: 20,
          displayLineTotalWithAddons: 20,
          formattedDisplayUnitPriceWithAddons: "$20.00",
          formattedDisplayLineTotalWithAddons: "$20.00",
          taxRate: 0,
          isTaxable: false,
          lineItemType: 0,
        },
      ],
      subTotal: 20,
      discount: 20,
      adjustedSubTotal: 0,
      tax: 0,
      shipping: 0,
      paymentFee: 0,
      total: 0,
      isTaxEstimated: false,
      formattedSubTotal: "$20.00",
      formattedDiscount: "$20.00",
      formattedAdjustedSubTotal: "$0.00",
      formattedTax: "$0.00",
      formattedShipping: "$0.00",
      formattedPaymentFee: "$0.00",
      formattedTotal: "$0.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 20,
      displayDiscount: 20,
      displayTax: 0,
      displayShipping: 0,
      displayPaymentFee: 0,
      displayTotal: 0,
      formattedDisplaySubTotal: "$20.00",
      formattedDisplayDiscount: "$20.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$0.00",
      formattedDisplayPaymentFee: "$0.00",
      formattedDisplayTotal: "$0.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 20,
      formattedTaxInclusiveDisplaySubTotal: "$20.00",
      taxInclusiveDisplayDiscount: 20,
      formattedTaxInclusiveDisplayDiscount: "$20.00",
      appliedDiscounts: [],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [],
    selectedShippingOptions: {},
    selectedDeliveryDates: {},
    shippingSameAsBilling: true,
    email: "",
    acceptsMarketing: false,
    currentStep: "information",
    hasDigitalProducts: false,
    requiresShipping: false,
    isDigitalOnly: true,
    isLoggedIn: false,
    memberEmail: null,
    hasActiveCodeDiscounts: true,
    billingPhoneRequired: false,
    isSimpleMode: false,
    defaultCountryCode: "US",
    defaultRegionCode: "TX",
    currencyDecimalPlaces: 2,
    paymentMethods: [
      {
        providerAlias: "stripe",
        methodAlias: "cards",
        displayName: "Card",
        integrationType: IntegrationType.Redirect,
        supportsVaulting: false,
        isExpressCheckout: false,
        sortOrder: 1,
        showInCheckout: true,
      },
      {
        providerAlias: "manual",
        methodAlias: "cod",
        displayName: "Cash on Delivery",
        integrationType: IntegrationType.DirectForm,
        supportsVaulting: false,
        isExpressCheckout: false,
        sortOrder: 2,
        showInCheckout: true,
        feeType: 1,
        feeAmount: 2.5,
        formattedFeeLabel: "+$2.50",
      },
    ],
    savedPaymentMethods: [],
    canSavePaymentMethods: false,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: {
      showCheckbox: false,
      checkboxRequired: false,
      checkboxText: "",
    },
    storeName: "Merchello Store",
  };
}

describe("CheckoutEngine Milestone P1 (Zero-Total & Payment Fees)", () => {
  let api: CheckoutApiClient;
  let engines: CheckoutEngine[];

  beforeEach(() => {
    api = new CheckoutApiClient();
    engines = [];
  });

  afterEach(() => {
    for (const engine of engines) {
      engine.dispose();
    }
    vi.restoreAllMocks();
  });

  it("identifies $0 non-empty orders and completes via completeFreeOrder without requiring a payment method", async () => {
    const payload = createP1Payload();
    const saveAddressesSpy = vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    const completeFreeSpy = vi.spyOn(api, "completeFreeOrder").mockResolvedValue({
      success: true,
      invoiceId: "inv-free-1",
      redirectUrl: "/checkout/confirmation/inv-free-1",
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    engines.push(engine);

    engine.setEmail("buyer@example.com");
    engine.updateAddressField("billing", "name", "Jane Buyer");
    engine.updateAddressField("billing", "addressOne", "123 Main St");
    engine.updateAddressField("billing", "townCity", "Austin");
    engine.updateAddressField("billing", "postalCode", "78701");

    expect(engine.isZeroTotalOrder).toBe(true);
    expect(engine.isWidgetOwnedSubmit).toBe(false);
    expect(engine.validateForSubmit()).toBe(true);

    await engine.submitOrder();

    expect(saveAddressesSpy).toHaveBeenCalledTimes(1);
    expect(completeFreeSpy).toHaveBeenCalledTimes(1);
    expect(engine.state.invoiceId).toBe("inv-free-1");
    expect(engine.state.phase).toBe("redirecting");
  });

  it("syncs payment method fee via /payment-method when selecting a fee-bearing payment method", async () => {
    const payload = createP1Payload();
    payload.state.basket.total = 40;
    payload.state.basket.displayTotal = 40;
    payload.state.basket.adjustedSubTotal = 40;
    payload.state.basket.discount = 0;

    const updatedBasket = {
      ...payload.state.basket,
      paymentFee: 2.5,
      displayPaymentFee: 2.5,
      formattedPaymentFee: "$2.50",
      formattedDisplayPaymentFee: "$2.50",
      total: 42.5,
      displayTotal: 42.5,
      formattedTotal: "$42.50",
      formattedDisplayTotal: "$42.50",
    };

    const captureEmailSpy = vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    const selectMethodSpy = vi.spyOn(api, "selectPaymentMethod").mockResolvedValue(updatedBasket);
    const initPaymentSpy = vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      sessionId: "sess-1",
      integrationType: IntegrationType.DirectForm,
      formFields: [],
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    engines.push(engine);
    engine.setEmail("buyer@example.com");
    engine.updateAddressField("billing", "name", "Jane Buyer");
    engine.updateAddressField("billing", "addressOne", "123 Main St");
    engine.updateAddressField("billing", "townCity", "Austin");
    engine.updateAddressField("billing", "postalCode", "78701");

    expect(engine.isZeroTotalOrder).toBe(false);

    await engine.selectPaymentMethod(payload.state.paymentMethods[1]);

    expect(selectMethodSpy).toHaveBeenCalledWith({
      providerAlias: "manual",
      methodAlias: "cod",
    });
    expect(captureEmailSpy).toHaveBeenCalled();
    expect(engine.state.basket.paymentFee).toBe(2.5);
    expect(engine.state.basket.total).toBe(42.5);
    expect(initPaymentSpy).toHaveBeenCalled();
  });
});
