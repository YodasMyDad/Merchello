import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";
import "./components/merchello-order-summary.js";
import "./components/merchello-payment-section.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";

function makeStoreCreditPayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v19",
      basket: {
        id: "b19",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-19",
            name: "Merino Beanie",
            productRootName: "Merino Beanie",
            selectedOptions: [],
            quantity: 1,
            unitPrice: 40,
            lineTotal: 40,
            formattedUnitPrice: "$40.00",
            formattedLineTotal: "$40.00",
            displayUnitPrice: 40,
            displayLineTotal: 40,
            formattedDisplayUnitPrice: "$40.00",
            formattedDisplayLineTotal: "$40.00",
            displayUnitPriceWithAddons: 40,
            displayLineTotalWithAddons: 40,
            formattedDisplayUnitPriceWithAddons: "$40.00",
            formattedDisplayLineTotalWithAddons: "$40.00",
            isTaxable: true,
            taxRate: 0,
            lineItemType: "Product",
          },
        ],
        subTotal: 40,
        discount: 0,
        adjustedSubTotal: 40,
        shipping: 0,
        tax: 0,
        total: 40,
        currency: "USD",
        currencySymbol: "$",
        displayCurrencyCode: "USD",
        displayCurrencySymbol: "$",
        exchangeRate: 1,
        displaySubTotal: 40,
        displayDiscount: 0,
        displayShipping: 0,
        displayTax: 0,
        displayTotal: 40,
        formattedSubTotal: "$40.00",
        formattedDiscount: "$0.00",
        formattedAdjustedSubTotal: "$40.00",
        formattedShipping: "$0.00",
        formattedTax: "$0.00",
        formattedTotal: "$40.00",
        formattedDisplaySubTotal: "$40.00",
        formattedDisplayDiscount: "$0.00",
        formattedDisplayShipping: "$0.00",
        formattedDisplayTax: "$0.00",
        formattedDisplayTotal: "$40.00",
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: 40,
        formattedTaxInclusiveDisplaySubTotal: "$40.00",
        taxInclusiveDisplayDiscount: 0,
        formattedTaxInclusiveDisplayDiscount: "$0.00",
        taxIncludedMessage: null,
        isTaxEstimated: false,
        isEmpty: false,
        appliedDiscounts: [],
        errors: [],
      },
      shippingGroups: [],
      selectedShippingOptions: {},
      selectedDeliveryDates: {},
      shippingAddress: { countryCode: "US" },
      billingAddress: { countryCode: "US" },
      shippingSameAsBilling: true,
      email: "vip@example.com",
      acceptsMarketing: false,
      currentStep: "Information",
      isLoggedIn: true,
      memberEmail: "vip@example.com",
      hasDigitalProducts: false,
      requiresShipping: false,
      isDigitalOnly: false,
      hasActiveCodeDiscounts: true,
      showGiftCardInput: true,
      billingPhoneRequired: false,
      isSimpleMode: false,
      defaultCountryCode: "US",
      defaultRegionCode: "",
      currencyDecimalPlaces: 2,
      paymentMethods: [],
      savedPaymentMethods: [],
      canSavePaymentMethods: true,
      upsells: { inline: [], interstitial: [], orderBump: [] },
      appliedGiftCards: [],
      giftCardTotal: 0,
      formattedGiftCardTotal: "$0.00",
      remainingBalanceDue: 40,
      formattedRemainingBalanceDue: "$40.00",
      isFullyCoveredByGiftCards: false,
      availableStoreCredit: {
        totalBalance: 25,
        formattedTotalBalance: "$25.00",
        currencyCode: "USD",
        cardCount: 1,
        appliedAmount: 0,
        formattedAppliedAmount: "$0.00",
        remainingAvailableBalance: 25,
        formattedRemainingAvailableBalance: "$25.00",
        isApplied: false,
        canApply: true,
        unavailableReason: null,
      },
      ...overrides,
    },
    shippingCountries: [{ code: "US", name: "United States" }],
    billingCountries: [{ code: "US", name: "United States" }],
    orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
    storeName: "Test Store",
    strings: {},
  };
}

describe("Phase 19 — Checkout 1-Click Store Credit", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("renders 1-click Store Credit box, applies and removes store credit cleanly with CSRF header", async () => {
    const fetchMock = vi.fn().mockImplementation((url: string, init?: RequestInit) => {
      const headers = (init?.headers ?? {}) as Record<string, string>;
      expect(headers["X-Requested-With"]).toBe("fetch");

      if (url.endsWith("/gift-cards/apply-store-credit") && init?.method === "POST") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              success: true,
              appliedGiftCards: [
                {
                  giftCardId: "sc-1",
                  maskedCode: "****-1234",
                  currencyCode: "USD",
                  cardType: "StoreCredit",
                  isStoreCredit: true,
                  appliedAmount: 25,
                  formattedAppliedAmount: "$25.00",
                  availableBalance: 25,
                  formattedAvailableBalance: "$25.00",
                },
              ],
              giftCardTotal: 25,
              formattedGiftCardTotal: "$25.00",
              remainingBalanceDue: 15,
              formattedRemainingBalanceDue: "$15.00",
              isFullyCoveredByGiftCards: false,
              availableStoreCredit: {
                totalBalance: 25,
                formattedTotalBalance: "$25.00",
                currencyCode: "USD",
                cardCount: 1,
                appliedAmount: 25,
                formattedAppliedAmount: "$25.00",
                remainingAvailableBalance: 0,
                formattedRemainingAvailableBalance: "$0.00",
                isApplied: true,
                canApply: true,
                unavailableReason: null,
              },
            }),
            { status: 200, headers: { "Content-Type": "application/json" } },
          ),
        );
      }

      if (url.endsWith("/gift-cards/store-credit") && init?.method === "DELETE") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              success: true,
              appliedGiftCards: [],
              giftCardTotal: 0,
              formattedGiftCardTotal: "$0.00",
              remainingBalanceDue: 40,
              formattedRemainingBalanceDue: "$40.00",
              isFullyCoveredByGiftCards: false,
              availableStoreCredit: {
                totalBalance: 25,
                formattedTotalBalance: "$25.00",
                currencyCode: "USD",
                cardCount: 1,
                appliedAmount: 0,
                formattedAppliedAmount: "$0.00",
                remainingAvailableBalance: 25,
                formattedRemainingAvailableBalance: "$25.00",
                isApplied: false,
                canApply: true,
                unavailableReason: null,
              },
            }),
            { status: 200, headers: { "Content-Type": "application/json" } },
          ),
        );
      }

      return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200, headers: { "Content-Type": "application/json" } }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const engine = new CheckoutEngine(makeStoreCreditPayload(), new CheckoutApiClient(), new PaymentHost());
    const summary = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary.engine = engine;
    document.body.appendChild(summary);
    await summary.updateComplete;

    const box = summary.querySelector('[data-testid="checkout-store-credit-box"]');
    expect(box).not.toBeNull();
    expect(box?.textContent).toContain("$25.00 available on your account");

    await engine.applyStoreCredit();
    summary.requestUpdate();
    await summary.updateComplete;

    expect(engine.state.giftCardTotal).toBe(25);
    expect(engine.state.remainingBalanceDue).toBe(15);
    expect(summary.textContent).toContain("Store Credit ****-1234");
    expect(summary.textContent).toContain("$25.00 applied from $25.00 available");

    await engine.removeStoreCredit();
    summary.requestUpdate();
    await summary.updateComplete;

    expect(engine.state.giftCardTotal).toBe(0);
    expect(engine.state.availableStoreCredit?.isApplied).toBe(false);
    engine.dispose();
  });
});
