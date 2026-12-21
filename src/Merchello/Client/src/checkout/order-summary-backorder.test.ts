import { afterEach, describe, expect, it } from "vitest";
import "@checkout/components/merchello-order-summary.js";
import type { MerchelloOrderSummaryElement } from "@checkout/components/merchello-order-summary.js";
import { CheckoutEngine } from "@checkout/engine/checkout-engine.js";
import type { CheckoutInitialPayload } from "@checkout/types/checkout.types.js";

describe("Phase 8: merchello-order-summary backorder & pre-order disclosure", () => {
  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("renders per-item Pre-Order / Backorder badges with UTC release date and pre-payment disclosure banner", async () => {
    const payload: CheckoutInitialPayload = {
      state: {
        stateVersion: "v1",
        basket: {
          id: "basket-1",
          lineItems: [
            {
              id: "li-1",
              sku: "LP-01",
              name: "Collector Vinyl",
              productRootName: "Collector Vinyl",
              selectedOptions: [],
              quantity: 1,
              unitPrice: 35,
              lineTotal: 35,
              formattedUnitPrice: "$35.00",
              formattedLineTotal: "$35.00",
              displayUnitPrice: 35,
              displayLineTotal: 35,
              formattedDisplayUnitPrice: "$35.00",
              formattedDisplayLineTotal: "$35.00",
              displayUnitPriceWithAddons: 35,
              displayLineTotalWithAddons: 35,
              formattedDisplayUnitPriceWithAddons: "$35.00",
              formattedDisplayLineTotalWithAddons: "$35.00",
              taxRate: 0,
              isTaxable: true,
              lineItemType: 0,
              isBackorder: true,
              isPreOrder: true,
              expectedReleaseDateUtc: "2027-06-01T00:00:00Z",
            },
            {
              id: "li-2",
              sku: "MUG-01",
              name: "Studio Mug",
              productRootName: "Studio Mug",
              selectedOptions: [],
              quantity: 2,
              unitPrice: 25,
              lineTotal: 50,
              formattedUnitPrice: "$25.00",
              formattedLineTotal: "$50.00",
              displayUnitPrice: 25,
              displayLineTotal: 50,
              formattedDisplayUnitPrice: "$25.00",
              formattedDisplayLineTotal: "$50.00",
              displayUnitPriceWithAddons: 25,
              displayLineTotalWithAddons: 50,
              formattedDisplayUnitPriceWithAddons: "$25.00",
              formattedDisplayLineTotalWithAddons: "$50.00",
              taxRate: 0,
              isTaxable: true,
              lineItemType: 0,
              isBackorder: true,
              isPreOrder: false,
              expectedReleaseDateUtc: null,
            },
          ],
          subTotal: 85,
          discount: 0,
          adjustedSubTotal: 85,
          tax: 0,
          shipping: 5,
          total: 90,
          isTaxEstimated: false,
          formattedSubTotal: "$85.00",
          formattedDiscount: "$0.00",
          formattedAdjustedSubTotal: "$85.00",
          formattedTax: "$0.00",
          formattedShipping: "$5.00",
          formattedTotal: "$90.00",
          currency: "USD",
          currencySymbol: "$",
          displaySubTotal: 85,
          displayDiscount: 0,
          displayTax: 0,
          displayShipping: 5,
          displayTotal: 90,
          formattedDisplaySubTotal: "$85.00",
          formattedDisplayDiscount: "$0.00",
          formattedDisplayTax: "$0.00",
          formattedDisplayShipping: "$5.00",
          formattedDisplayTotal: "$90.00",
          displayCurrencyCode: "USD",
          displayCurrencySymbol: "$",
          exchangeRate: 1,
          displayPricesIncTax: false,
          taxInclusiveDisplaySubTotal: 85,
          formattedTaxInclusiveDisplaySubTotal: "$85.00",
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
        acceptsMarketing: false,
        currentStep: "Information",
        hasDigitalProducts: false,
        requiresShipping: true,
        isDigitalOnly: false,
        isLoggedIn: false,
        memberEmail: null,
        hasActiveCodeDiscounts: false,
        billingPhoneRequired: false,
        isSimpleMode: false,
        defaultCountryCode: "US",
        defaultRegionCode: "CA",
        currencyDecimalPlaces: 2,
        paymentMethods: [],
        savedPaymentMethods: [],
        canSavePaymentMethods: false,
        upsells: { inline: [], interstitial: [], orderBump: [] },
      } as unknown as CheckoutInitialPayload["state"],
      shippingCountries: [{ code: "US", name: "United States" }],
      billingCountries: [{ code: "US", name: "United States" }],
      localization: {
        culture: "en",
        strings: {
          "checkout.preOrderExpected": "Pre-Order — Expected {0}",
          "checkout.availableOnBackorder": "Available on Backorder",
          "checkout.backorderOrderNotice":
            "One or more items in your order are on backorder or pre-order and will ship as soon as stock arrives.",
        },
      },
    } as unknown as CheckoutInitialPayload;

    const engine = new CheckoutEngine(payload);
    const el = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const text = el.textContent ?? "";
    expect(text).toContain("Pre-Order — Expected");
    expect(text).toContain("2027");
    expect(text).not.toContain("May 31");
    expect(text).toContain("Available on Backorder");
    expect(text).toContain("backorder or pre-order");
  });
});
