import { describe, expect, it, vi, beforeEach } from "vitest";
import {
  formatSubscriptionCadence,
  getSubscriptionStatusColor,
} from "@subscriptions/components/subscriptions-list.element.js";
import { manifests as subscriptionManifests } from "@subscriptions/manifest.js";
import { manifests as sectionManifests } from "@section/manifest.js";
import { MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE } from "@tree/types/tree.types.js";
import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { CheckoutApiClient } from "@checkout/api/checkout-api.js";
import { CheckoutEngine } from "@checkout/engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "@checkout/engine/payment-host.js";
import type { CheckoutInitialPayload } from "@checkout/types/checkout.types.js";

function createPayload(isSubscription: boolean): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "b-1",
        lineItems: [
          {
            id: "li-1",
            productId: "p-1",
            sku: "SUB-BOX",
            name: "Coffee Club",
            productRootName: "Coffee Club",
            selectedOptions: [],
            quantity: 1,
            unitPrice: 29.99,
            lineTotal: 29.99,
            formattedUnitPrice: "$29.99",
            formattedLineTotal: "$29.99",
            displayUnitPrice: 29.99,
            displayLineTotal: 29.99,
            formattedDisplayUnitPrice: "$29.99",
            formattedDisplayLineTotal: "$29.99",
            displayUnitPriceWithAddons: 29.99,
            displayLineTotalWithAddons: 29.99,
            formattedDisplayUnitPriceWithAddons: "$29.99",
            formattedDisplayLineTotalWithAddons: "$29.99",
            taxRate: 0,
            isTaxable: false,
            lineItemType: 0,
            isSubscription,
            subscriptionBillingInterval: isSubscription ? "Monthly" : null,
            subscriptionBillingIntervalCount: isSubscription ? 1 : null,
          },
        ],
        subTotal: 29.99,
        discount: 0,
        adjustedSubTotal: 29.99,
        tax: 0,
        shipping: 0,
        paymentFee: 0,
        total: 29.99,
        isTaxEstimated: false,
        formattedSubTotal: "$29.99",
        formattedDiscount: "$0.00",
        formattedAdjustedSubTotal: "$29.99",
        formattedTax: "$0.00",
        formattedShipping: "$0.00",
        formattedPaymentFee: "$0.00",
        formattedTotal: "$29.99",
        currency: "USD",
        currencySymbol: "$",
        displaySubTotal: 29.99,
        displayDiscount: 0,
        displayTax: 0,
        displayShipping: 0,
        displayPaymentFee: 0,
        displayTotal: 29.99,
        formattedDisplaySubTotal: "$29.99",
        formattedDisplayDiscount: "$0.00",
        formattedDisplayTax: "$0.00",
        formattedDisplayShipping: "$0.00",
        formattedDisplayPaymentFee: "$0.00",
        formattedDisplayTotal: "$29.99",
        displayCurrencyCode: "USD",
        displayCurrencySymbol: "$",
        exchangeRate: 1,
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: 29.99,
        formattedTaxInclusiveDisplaySubTotal: "$29.99",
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
        name: "Jane Doe",
        company: "",
        addressOne: "123 Main St",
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
          integrationType: IntegrationType.Redirect,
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

describe("Milestone P5 Subscriptions, Account Portal & Checkout UI", () => {
  beforeEach(() => {
    vi.restoreAllMocks();
  });

  it("formats subscription billing cadences cleanly", () => {
    expect(formatSubscriptionCadence("Monthly", 1)).toBe("Monthly");
    expect(formatSubscriptionCadence("Monthly", 3)).toBe("Every 3 months");
    expect(formatSubscriptionCadence("Yearly", 1)).toBe("Yearly");
    expect(formatSubscriptionCadence("Weekly", 2)).toBe("Every 2 weeks");
  });

  it("maps subscription status badges to semantic UUI colors", () => {
    expect(getSubscriptionStatusColor("Active")).toBe("positive");
    expect(getSubscriptionStatusColor("Trialing")).toBe("warning");
    expect(getSubscriptionStatusColor("Paused")).toBe("warning");
    expect(getSubscriptionStatusColor("PastDue")).toBe("danger");
    expect(getSubscriptionStatusColor("Cancelled")).toBe("danger");
    expect(getSubscriptionStatusColor("Ended")).toBe("default");
  });

  it("registers the Subscriptions workspace and RBAC-gated Sales menu item", () => {
    const workspace = subscriptionManifests.find((m) => m.alias === "Merchello.Subscriptions.Workspace");
    expect(workspace).toBeDefined();
    expect((workspace as { meta?: { entityType?: string } }).meta?.entityType).toBe(
      MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE,
    );

    const menuItem = sectionManifests.find((m) => m.alias === "Merchello.MenuItem.Subscriptions") as
      | { meta?: { icon?: string; entityType?: string }; conditions?: Array<{ match?: string }> }
      | undefined;
    expect(menuItem).toBeDefined();
    expect(menuItem?.meta?.icon).toBe("icon-refresh");
    expect(menuItem?.meta?.entityType).toBe(MERCHELLO_SUBSCRIPTIONS_ENTITY_TYPE);
    expect(menuItem?.conditions?.some((c) => c.match === MERCHELLO_PERMISSIONS.ordersRead)).toBe(true);
  });

  it("requires recurring billing consent in CheckoutEngine only when cart contains subscription items", () => {
    const api = new CheckoutApiClient();
    const regularEngine = new CheckoutEngine(createPayload(false), api, new PaymentHost());
    expect(regularEngine.hasSubscriptionItems).toBe(false);
    expect(regularEngine.canSubmit).toBe(true);

    const subEngine = new CheckoutEngine(createPayload(true), api, new PaymentHost());
    expect(subEngine.hasSubscriptionItems).toBe(true);
    expect(subEngine.canSubmit).toBe(false);

    subEngine.setAcceptedRecurringBilling(true);
    expect(subEngine.canSubmit).toBe(true);
  });
});
