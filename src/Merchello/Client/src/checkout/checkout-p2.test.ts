import { describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";

function createP2Payload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-p2",
      lineItems: [
        {
          id: "li-1",
          sku: "JACKET-1",
          name: "Winter Jacket",
          productRootName: "Winter Jacket",
          selectedOptions: [],
          quantity: 1,
          unitPrice: 100,
          lineTotal: 100,
          formattedUnitPrice: "$100.00",
          formattedLineTotal: "$100.00",
          displayUnitPrice: 100,
          displayLineTotal: 100,
          formattedDisplayUnitPrice: "$100.00",
          formattedDisplayLineTotal: "$100.00",
          displayUnitPriceWithAddons: 100,
          displayLineTotalWithAddons: 100,
          formattedDisplayUnitPriceWithAddons: "$100.00",
          formattedDisplayLineTotalWithAddons: "$100.00",
          taxRate: 0,
          isTaxable: false,
          lineItemType: 0,
        },
      ],
      subTotal: 100,
      discount: 0,
      adjustedSubTotal: 100,
      tax: 0,
      shipping: 0,
      paymentFee: 0,
      total: 100,
      isTaxEstimated: false,
      formattedSubTotal: "$100.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$100.00",
      formattedTax: "$0.00",
      formattedShipping: "$0.00",
      formattedPaymentFee: "$0.00",
      formattedTotal: "$100.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 100,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 0,
      displayPaymentFee: 0,
      displayTotal: 100,
      formattedDisplaySubTotal: "$100.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$0.00",
      formattedDisplayPaymentFee: "$0.00",
      formattedDisplayTotal: "$100.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 100,
      formattedTaxInclusiveDisplaySubTotal: "$100.00",
      taxInclusiveDisplayDiscount: 0,
      formattedTaxInclusiveDisplayDiscount: "$0.00",
      appliedDiscounts: [],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [],
    selectedShippingOptions: {},
    selectedDeliveryDates: {},
    billingAddress: null,
    shippingAddress: null,
    shippingSameAsBilling: true,
    email: "buyer@example.com",
    acceptsMarketing: false,
    currentStep: "payment",
    hasDigitalProducts: false,
    requiresShipping: false,
    isDigitalOnly: true,
    isLoggedIn: true,
    memberEmail: "buyer@example.com",
    hasActiveCodeDiscounts: true,
    billingPhoneRequired: false,
    isSimpleMode: true,
    defaultCountryCode: "US",
    currencyDecimalPlaces: 2,
    paymentMethods: [],
    savedPaymentMethods: [],
    canSavePaymentMethods: false,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
    storeName: "Test Store",
  };
}

describe("Milestone P2 checkout gift cards & saved addresses", () => {
  it("applies a partial gift card and tracks remaining balance due, then treats 100% gift card coverage as zero-total", async () => {
    const api = new CheckoutApiClient();
    const applySpy = vi.spyOn(api, "applyGiftCard").mockResolvedValueOnce({
      success: true,
      appliedGiftCards: [
        {
          giftCardId: "gc-1",
          maskedCode: "****-1234",
          currencyCode: "USD",
          appliedAmount: 40,
          formattedAppliedAmount: "$40.00",
          availableBalance: 40,
          formattedAvailableBalance: "$40.00",
        },
      ],
      giftCardTotal: 40,
      formattedGiftCardTotal: "$40.00",
      remainingBalanceDue: 60,
      formattedRemainingBalanceDue: "$60.00",
      isFullyCoveredByGiftCards: false,
    });

    const engine = new CheckoutEngine(createP2Payload(), api, new PaymentHost());
    engine.setGiftCardCodeInput("GC-TEST-1234");
    await engine.applyGiftCard();

    expect(applySpy).toHaveBeenCalledWith("GC-TEST-1234", null);
    expect(engine.state.appliedGiftCards).toHaveLength(1);
    expect(engine.state.remainingBalanceDue).toBe(60);
    expect(engine.isZeroTotalOrder).toBe(false);

    // Apply second card covering remaining $60
    applySpy.mockResolvedValueOnce({
      success: true,
      appliedGiftCards: [
        {
          giftCardId: "gc-1",
          maskedCode: "****-1234",
          currencyCode: "USD",
          appliedAmount: 40,
          formattedAppliedAmount: "$40.00",
          availableBalance: 40,
          formattedAvailableBalance: "$40.00",
        },
        {
          giftCardId: "gc-2",
          maskedCode: "****-5678",
          currencyCode: "USD",
          appliedAmount: 60,
          formattedAppliedAmount: "$60.00",
          availableBalance: 100,
          formattedAvailableBalance: "$100.00",
        },
      ],
      giftCardTotal: 100,
      formattedGiftCardTotal: "$100.00",
      remainingBalanceDue: 0,
      formattedRemainingBalanceDue: "$0.00",
      isFullyCoveredByGiftCards: true,
    });

    engine.setGiftCardCodeInput("GC-TEST-5678");
    await engine.applyGiftCard();

    expect(engine.state.isFullyCoveredByGiftCards).toBe(true);
    expect(engine.isZeroTotalOrder).toBe(true);

    // Removing card restores balance due
    vi.spyOn(api, "removeGiftCard").mockResolvedValueOnce({
      success: true,
      appliedGiftCards: [],
      giftCardTotal: 0,
      formattedGiftCardTotal: "$0.00",
      remainingBalanceDue: 100,
      formattedRemainingBalanceDue: "$100.00",
      isFullyCoveredByGiftCards: false,
    });

    await engine.removeGiftCard("gc-2");
    expect(engine.state.isFullyCoveredByGiftCards).toBe(false);
    expect(engine.isZeroTotalOrder).toBe(false);
    engine.dispose();
  });

  it("loads and applies a saved customer address for logged-in members", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "getSavedAddresses").mockResolvedValue([
      {
        id: "addr-1",
        label: "HQ",
        addressType: "Both",
        isDefault: true,
        name: "Ada Lovelace",
        addressOne: "10 Downing St",
        townCity: "London",
        postalCode: "SW1A 2AA",
        countryCode: "GB",
      },
    ]);
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true });

    const engine = new CheckoutEngine(createP2Payload({ isDigitalOnly: true }), api, new PaymentHost());
    await engine.loadSavedAddresses();
    expect(engine.state.savedAddresses).toHaveLength(1);

    await engine.applySavedAddress("billing", "addr-1");
    expect(engine.state.billingAddress.name).toBe("Ada Lovelace");
    expect(engine.state.billingAddress.addressOne).toBe("10 Downing St");
    expect(engine.state.billingAddress.countryCode).toBe("GB");
    engine.dispose();
  });
});
