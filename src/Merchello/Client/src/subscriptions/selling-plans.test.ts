import { afterEach, describe, expect, it, vi } from "vitest";
import { normalizeSellingPlanDiscountType } from "@subscriptions/types/subscription.types.js";
import { CheckoutApiClient } from "@checkout/api/checkout-api.js";
import { CheckoutEngine } from "@checkout/engine/checkout-engine.js";
import { IntegrationType } from "@checkout/engine/payment-host.js";
import type { CheckoutInitialPayload } from "@checkout/types/checkout.types.js";

function createTrialPayload(opts: {
  total: number;
  isZeroUpfrontTrial: boolean;
  isSubscription: boolean;
}): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "b-trial",
        lineItems: [
          {
            id: "li-trial",
            productId: "p-1",
            sku: "COFFEE-SUB",
            name: "Artisan Coffee",
            productRootName: "Artisan Coffee",
            selectedOptions: [],
            quantity: 1,
            unitPrice: opts.total,
            lineTotal: opts.total,
            formattedUnitPrice: `$${opts.total.toFixed(2)}`,
            formattedLineTotal: `$${opts.total.toFixed(2)}`,
            displayUnitPrice: opts.total,
            displayLineTotal: opts.total,
            formattedDisplayUnitPrice: `$${opts.total.toFixed(2)}`,
            formattedDisplayLineTotal: `$${opts.total.toFixed(2)}`,
            displayUnitPriceWithAddons: opts.total,
            displayLineTotalWithAddons: opts.total,
            formattedDisplayUnitPriceWithAddons: `$${opts.total.toFixed(2)}`,
            formattedDisplayLineTotalWithAddons: `$${opts.total.toFixed(2)}`,
            taxRate: 0,
            isTaxable: false,
            lineItemType: 0,
            isSubscription: opts.isSubscription,
            subscriptionBillingInterval: opts.isSubscription ? "Monthly" : null,
            subscriptionBillingIntervalCount: opts.isSubscription ? 1 : null,
            subscriptionTrialDays: opts.isZeroUpfrontTrial ? 14 : null,
            sellingPlanId: opts.isSubscription ? "sp-trial-1" : null,
            sellingPlanName: opts.isSubscription ? "14-day free trial, then monthly" : null,
            isZeroUpfrontTrial: opts.isZeroUpfrontTrial,
            displayRecurringUnitPrice: 24,
            formattedDisplayRecurringUnitPrice: "$24.00",
            displayRecurringLineTotal: 24,
            formattedDisplayRecurringLineTotal: "$24.00",
          },
        ],
        subTotal: opts.total,
        discount: 0,
        adjustedSubTotal: opts.total,
        tax: 0,
        shipping: 0,
        paymentFee: 0,
        total: opts.total,
        isTaxEstimated: false,
        formattedSubTotal: `$${opts.total.toFixed(2)}`,
        formattedDiscount: "$0.00",
        formattedAdjustedSubTotal: `$${opts.total.toFixed(2)}`,
        formattedTax: "$0.00",
        formattedShipping: "$0.00",
        formattedPaymentFee: "$0.00",
        formattedTotal: `$${opts.total.toFixed(2)}`,
        currency: "USD",
        currencySymbol: "$",
        displaySubTotal: opts.total,
        displayDiscount: 0,
        displayTax: 0,
        displayShipping: 0,
        displayPaymentFee: 0,
        displayTotal: opts.total,
        formattedDisplaySubTotal: `$${opts.total.toFixed(2)}`,
        formattedDisplayDiscount: "$0.00",
        formattedDisplayTax: "$0.00",
        formattedDisplayShipping: "$0.00",
        formattedDisplayPaymentFee: "$0.00",
        formattedDisplayTotal: `$${opts.total.toFixed(2)}`,
        displayCurrencyCode: "USD",
        displayCurrencySymbol: "$",
        exchangeRate: 1,
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: opts.total,
        formattedTaxInclusiveDisplaySubTotal: `$${opts.total.toFixed(2)}`,
        taxInclusiveDisplayDiscount: 0,
        formattedTaxInclusiveDisplayDiscount: "$0.00",
        appliedDiscounts: [],
        errors: [],
        isEmpty: false,
      },
      shippingGroups: [],
      selectedShippingOptions: {},
      selectedDeliveryDates: {},
      shippingSameAsBilling: true,
      email: "buyer@example.com",
      billingAddress: {
        name: "Ada Lovelace",
        company: "",
        addressOne: "1 Main St",
        addressTwo: "",
        townCity: "Austin",
        countyState: "TX",
        regionCode: "TX",
        postalCode: "78701",
        country: "United States",
        countryCode: "US",
        phone: "",
      },
      acceptsMarketing: false,
      currentStep: "payment",
      hasDigitalProducts: false,
      requiresShipping: false,
      isDigitalOnly: true,
      isLoggedIn: true,
      memberEmail: "buyer@example.com",
      hasActiveCodeDiscounts: false,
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
          integrationType: IntegrationType.DirectForm,
          supportsVaulting: true,
          isExpressCheckout: false,
          sortOrder: 1,
          showInCheckout: true,
        },
      ],
      savedPaymentMethods: [],
      canSavePaymentMethods: true,
      upsells: { inline: [], interstitial: [], orderBump: [] },
    },
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: {
      showCheckbox: false,
      checkboxRequired: false,
      checkboxText: "",
    },
    storeName: "Test Store",
  };
}

describe("Phase 18 — Selling Plans & $0 Upfront Free Trial UI", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("normalizes numeric and string SellingPlanDiscountType enum values", () => {
    expect(normalizeSellingPlanDiscountType(0)).toBe("None");
    expect(normalizeSellingPlanDiscountType(10)).toBe("Percentage");
    expect(normalizeSellingPlanDiscountType(20)).toBe("FixedAmount");
    expect(normalizeSellingPlanDiscountType(30)).toBe("FixedPrice");
    expect(normalizeSellingPlanDiscountType("Percentage")).toBe("Percentage");
    expect(normalizeSellingPlanDiscountType("FixedPrice")).toBe("FixedPrice");
    expect(normalizeSellingPlanDiscountType(undefined)).toBe("None");
  });

  it("CheckoutEngine distinguishes $0 upfront trial orders from regular $0 orders and requires payment vaulting", () => {
    const trialEngine = new CheckoutEngine(
      createTrialPayload({ total: 0, isZeroUpfrontTrial: true, isSubscription: true }),
      new CheckoutApiClient(),
    );
    expect(trialEngine.hasSubscriptionItems).toBe(true);
    expect(trialEngine.hasZeroUpfrontTrial).toBe(true);
    expect(trialEngine.isZeroTotalTrialOrder).toBe(true);
    // Still NOT a payment-free order because card vaulting is mandatory!
    expect(trialEngine.isZeroTotalOrder).toBe(false);

    const paidSubEngine = new CheckoutEngine(
      createTrialPayload({ total: 24, isZeroUpfrontTrial: false, isSubscription: true }),
      new CheckoutApiClient(),
    );
    expect(paidSubEngine.hasSubscriptionItems).toBe(true);
    expect(paidSubEngine.hasZeroUpfrontTrial).toBe(false);
    expect(paidSubEngine.isZeroTotalTrialOrder).toBe(false);
    expect(paidSubEngine.isZeroTotalOrder).toBe(false);

    // Non-trial $0 subscription (e.g. 100% discount without zeroUpfrontTrial) is NOT eligible for zero-total trial or zero-total bypass
    const nonTrialZeroSub = new CheckoutEngine(
      createTrialPayload({ total: 0, isZeroUpfrontTrial: false, isSubscription: true }),
      new CheckoutApiClient(),
    );
    expect(nonTrialZeroSub.isZeroTotalTrialOrder).toBe(false);
    expect(nonTrialZeroSub.isZeroTotalOrder).toBe(false);
  });
});
