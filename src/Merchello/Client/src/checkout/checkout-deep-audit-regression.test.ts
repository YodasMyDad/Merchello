import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";
import {
  buildDeliveryDateConstraints,
  formatCurrency,
  formatCustomPropertyValue,
} from "./utils/formatting.js";
import {
  hasCompleteAddress,
  isPostalCodeRequired,
  isValidPhone,
  validateAddressFields,
} from "./utils/validation.js";
import "./components/merchello-address-form.js";
import "./components/merchello-checkout.js";
import "./components/merchello-express-checkout.js";
import "./components/merchello-forgot-password-modal.js";
import "./components/merchello-order-summary.js";
import "./components/merchello-payment-return.js";
import "./components/merchello-payment-section.js";
import "./components/merchello-shipping-section.js";
import "./components/merchello-terms-modal.js";
import type { MerchelloAddressFormElement } from "./components/merchello-address-form.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import type { MerchelloExpressCheckoutElement } from "./components/merchello-express-checkout.js";
import type { MerchelloForgotPasswordModalElement } from "./components/merchello-forgot-password-modal.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";
import type { MerchelloPaymentReturnElement } from "./components/merchello-payment-return.js";
import type { MerchelloPaymentSectionElement } from "./components/merchello-payment-section.js";
import type { MerchelloTermsModalElement } from "./components/merchello-terms-modal.js";

function createPayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-deep-audit",
      lineItems: [
        {
          id: "li-1",
          sku: "SKU-1",
          name: "Canvas Tote",
          productRootName: "Canvas Tote",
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
          isTaxable: true,
          lineItemType: 0,
        },
      ],
      subTotal: 50,
      discount: 0,
      adjustedSubTotal: 50,
      tax: 0,
      shipping: 5,
      paymentFee: 0,
      total: 55,
      isTaxEstimated: false,
      formattedSubTotal: "$50.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$50.00",
      formattedTax: "$0.00",
      formattedShipping: "$5.00",
      formattedPaymentFee: "$0.00",
      formattedTotal: "$55.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 50,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 5,
      displayPaymentFee: 0,
      displayTotal: 55,
      formattedDisplaySubTotal: "$50.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$5.00",
      formattedDisplayPaymentFee: "$0.00",
      formattedDisplayTotal: "$55.00",
      displayCurrencyCode: "USD",
      displayCurrencySymbol: "$",
      exchangeRate: 1,
      displayPricesIncTax: false,
      taxInclusiveDisplaySubTotal: 50,
      formattedTaxInclusiveDisplaySubTotal: "$50.00",
      taxInclusiveDisplayDiscount: 0,
      formattedTaxInclusiveDisplayDiscount: "$0.00",
      appliedDiscounts: [],
      errors: [],
      isEmpty: false,
    },
    shippingGroups: [
      {
        groupId: "g-1",
        groupName: "Main Warehouse",
        lineItems: [],
        shippingOptions: [
          {
            id: "opt-1",
            name: "Standard",
            daysFrom: 2,
            daysTo: 4,
            isNextDay: false,
            cost: 5,
            formattedCost: "$5.00",
            deliveryDescription: "2-4 days",
            selectionKey: "so:opt-1",
            isFallbackRate: false,
            allowsDeliveryDateSelection: true,
            minDeliveryDays: 2,
            maxDeliveryDays: 7,
            isDeliveryDateGuaranteed: false,
            minDeliveryDate: "2026-12-12",
            maxDeliveryDate: "2026-12-17",
          },
        ],
        selectedShippingOptionId: "so:opt-1",
        hasFallbackRates: false,
      },
    ],
    selectedShippingOptions: { "g-1": "so:opt-1" },
    selectedDeliveryDates: {},
    billingAddress: {
      name: "Alex Buyer",
      addressOne: "123 Market St",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
    },
    shippingAddress: {
      name: "Alex Buyer",
      addressOne: "123 Market St",
      townCity: "Austin",
      countyState: "Texas",
      regionCode: "TX",
      postalCode: "78701",
      country: "United States",
      countryCode: "US",
    },
    shippingSameAsBilling: true,
    email: "alex@example.com",
    acceptsMarketing: false,
    currentStep: "Information",
    hasDigitalProducts: false,
    requiresShipping: true,
    isDigitalOnly: false,
    isLoggedIn: false,
    memberEmail: null,
    hasActiveCodeDiscounts: true,
    billingPhoneRequired: false,
    isSimpleMode: false,
    defaultCountryCode: "US",
    currencyDecimalPlaces: 2,
    paymentMethods: [
      {
        providerAlias: "stripe",
        methodAlias: "cards",
        displayName: "Credit Card",
        integrationType: IntegrationType.Redirect,
        supportsVaulting: true,
        isExpressCheckout: false,
        showInCheckout: true,
        sortOrder: 0,
      },
    ],
    savedPaymentMethods: [],
    canSavePaymentMethods: true,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [
      { code: "US", name: "United States" },
      { code: "HK", name: "Hong Kong" },
      { code: "IE", name: "Ireland" },
    ],
    billingCountries: [
      { code: "US", name: "United States" },
      { code: "HK", name: "Hong Kong" },
      { code: "IE", name: "Ireland" },
    ],
    orderTerms: { showCheckbox: false, checkboxText: "I agree to terms", checkboxRequired: false },
    storeName: "Deep Audit Store",
  };
}

afterEach(() => {
  document.body.innerHTML = "";
  document.body.style.overflow = "";
  vi.restoreAllMocks();
  delete (window as unknown as Record<string, unknown>).Stripe;
});

describe("Checkout deep audit regression suite (Waves 1-3)", () => {
  it("C10: treats requiresShipping=false, isDigitalOnly=false (e.g. gift card only) as non-shipping", async () => {
    const payload = createPayload({
      requiresShipping: false,
      isDigitalOnly: false,
      shippingGroups: [],
      selectedShippingOptions: {},
    });
    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());

    const checkoutEl = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    checkoutEl.engine = engine;
    document.body.appendChild(checkoutEl);
    await checkoutEl.updateComplete;

    // Should NOT show delivery address form or Delivery heading when requiresShipping is false
    expect(checkoutEl.querySelector('merchello-address-form[addressType="shipping"]')).toBeNull();
    expect(checkoutEl.querySelector("#checkout-delivery-heading")).toBeNull();
    // Payment section should expose billing address directly
    const paymentSection = checkoutEl.querySelector("merchello-payment-section");
    expect(paymentSection).not.toBeNull();
    engine.dispose();
  });

  it("C2/M16/L2/L7: renders GiftCard line items, remaining due on mobile header, tax estimation reason, and upload tokens", async () => {
    const payload = createPayload();
    payload.state.basket.lineItems = [
      {
        ...payload.state.basket.lineItems[0],
        id: "li-gc",
        sku: "GC-100",
        name: "$100 E-Gift Card",
        productRootName: "E-Gift Card",
        lineItemType: 5, // LineItemType.GiftCard
        customProperties: {
          Artwork: "merchello-upload:tok_abc123:holiday-card.png",
        },
      },
    ];
    payload.state.basket.isTaxEstimated = true;
    payload.state.basket.taxEstimationReason = "Enter shipping address for exact tax.";

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    // Apply gift card state directly via refresh mock
    vi.spyOn(engine["_api"], "applyGiftCard").mockResolvedValue({
      success: true,
      appliedGiftCards: [
        {
          giftCardId: "gc-1",
          maskedCode: "****-1234",
          currencyCode: "USD",
          appliedAmount: 20,
          formattedAppliedAmount: "$20.00",
          availableBalance: 20,
          formattedAvailableBalance: "$20.00",
        },
      ],
      giftCardTotal: 20,
      formattedGiftCardTotal: "$20.00",
      remainingBalanceDue: 35,
      formattedRemainingBalanceDue: "$35.00",
      isFullyCoveredByGiftCards: false,
    });
    engine.setGiftCardCodeInput("TEST-GC");
    await engine.applyGiftCard();

    const summaryEl = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summaryEl.engine = engine;
    document.body.appendChild(summaryEl);
    await summaryEl.updateComplete;

    expect(summaryEl.textContent).toContain("E-Gift Card");
    expect(summaryEl.textContent).toContain("holiday-card.png");
    expect(summaryEl.textContent).not.toContain("tok_abc123");
    expect(summaryEl.textContent).toContain("Enter shipping address for exact tax.");
    // Mobile header displays remaining balance due ($35.00) rather than gross total ($55.00)
    const mobileHeader = summaryEl.querySelector('button[aria-controls="order-summary-content"]');
    expect(mobileHeader?.textContent).toContain("$35.00");
    expect(formatCustomPropertyValue("merchello-upload:secret-id:logo.svg")).toBe("logo.svg");
    engine.dispose();
  });

  it("H20: completes saved-card 3DS RequiresAction via Stripe confirmCardPayment and resubmits confirmedPaymentIntentId", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });

    const processSavedSpy = vi
      .spyOn(api, "processSavedPayment")
      .mockResolvedValueOnce({
        success: false,
        status: "RequiresAction",
        invoiceId: "inv-3ds",
        actionRequired: {
          type: "3ds",
          clientSecret: "pi_3ds_secret",
          publishableKey: "pk_test_123",
        },
      })
      .mockResolvedValueOnce({
        success: true,
        status: "Completed",
        invoiceId: "inv-3ds",
        redirectUrl: "/checkout/confirmation/inv-3ds",
      });

    const confirmCardPayment = vi.fn().mockResolvedValue({
      paymentIntent: { id: "pi_3ds_confirmed", status: "succeeded" },
    });
    (window as unknown as Record<string, unknown>).Stripe = vi.fn().mockReturnValue({
      confirmCardPayment,
    });

    const payload = createPayload({
      isLoggedIn: true,
      memberEmail: "alex@example.com",
      savedPaymentMethods: [
        {
          id: "spm-1",
          providerAlias: "stripe",
          methodType: "Card",
          displayLabel: "Visa ending in 4242",
          isDefault: true,
          isExpired: false,
        },
      ],
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    await engine.submitOrder();

    expect(confirmCardPayment).toHaveBeenCalledWith("pi_3ds_secret");
    expect(processSavedSpy).toHaveBeenCalledTimes(2);
    expect(processSavedSpy.mock.calls[1]?.[0]?.confirmedPaymentIntentId).toBe("pi_3ds_confirmed");
    expect(processSavedSpy.mock.calls[1]?.[0]?.invoiceId).toBe("inv-3ds");
    engine.dispose();
  });

  it("H19/H30: hides express checkout for subscription carts and gates express on required order terms", async () => {
    // 1. Subscription cart suppresses express checkout completely
    const subPayload = createPayload({
      expressConfig: {
        amount: 55,
        subTotal: 50,
        shipping: 5,
        tax: 0,
        currency: "USD",
        decimalPlaces: 2,
        country: "US",
        isDigitalOnly: false,
        methods: [
          {
            providerAlias: "stripe",
            methodAlias: "applepay",
            methodType: "ApplePay",
            displayName: "Apple Pay",
            adapterUrl: "/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js",
            sdkConfig: {},
          },
        ],
      },
    });
    subPayload.state.basket.lineItems[0].isSubscription = true;
    const subEngine = new CheckoutEngine(subPayload, new CheckoutApiClient(), new PaymentHost());
    const subExpress = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    subExpress.engine = subEngine;
    document.body.appendChild(subExpress);
    await subExpress.updateComplete;
    expect(subExpress.textContent?.trim()).toBe("");
    subEngine.dispose();

    // 2. Required terms gate renders inline checkbox when unchecked
    const termsPayload = createPayload({
      expressConfig: {
        amount: 55,
        subTotal: 50,
        shipping: 5,
        tax: 0,
        currency: "USD",
        decimalPlaces: 2,
        country: "US",
        isDigitalOnly: false,
        methods: [
          {
            providerAlias: "stripe",
            methodAlias: "applepay",
            methodType: "ApplePay",
            displayName: "Apple Pay",
            adapterUrl: "/App_Plugins/Merchello/js/checkout/adapters/stripe-express-adapter.js",
            sdkConfig: {},
          },
        ],
      },
    });
    termsPayload.orderTerms = {
      showCheckbox: true,
      checkboxText: "Accept store terms",
      checkboxRequired: true,
    };
    const termsEngine = new CheckoutEngine(termsPayload, new CheckoutApiClient(), new PaymentHost());
    const termsExpress = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    termsExpress.engine = termsEngine;
    document.body.appendChild(termsExpress);
    await termsExpress.updateComplete;
    expect(termsExpress.querySelector('input[type="checkbox"]')).not.toBeNull();
    expect(termsExpress.querySelector("[data-express-container]")).toBeNull();

    // Terms ticked beside the Pay button while this block is scrolled out of view above: its box must not
    // change (that would move the Pay button under the shopper's pointer), so the wallets wait until it is seen.
    const observer: { callback: ((entries: Array<{ isIntersecting: boolean }>) => void) | null } = { callback: null };
    class FakeIntersectionObserver {
      public constructor(callback: (entries: Array<{ isIntersecting: boolean }>) => void) {
        observer.callback = callback;
      }
      public observe(): void {}
      public disconnect(): void {}
    }
    vi.stubGlobal("IntersectionObserver", FakeIntersectionObserver);
    const termsPanel = termsExpress.firstElementChild as HTMLElement;
    vi.spyOn(termsPanel, "getBoundingClientRect").mockReturnValue({
      top: -400,
      bottom: -340,
      height: 60,
      width: 600,
      left: 0,
      right: 600,
      x: 0,
      y: -400,
      toJSON: () => ({}),
    });
    termsEngine.setAcceptedTerms(true);
    await termsExpress.updateComplete;
    expect(termsExpress.querySelector<HTMLInputElement>("#express-accept-terms")?.checked).toBe(true);
    expect(termsExpress.querySelector("#express-buttons-container")).toBeNull();
    expect(observer.callback).not.toBeNull();

    // Scrolled back into view: the wallets load in place of the prompt
    observer.callback?.([{ isIntersecting: true }]);
    await termsExpress.updateComplete;
    expect(termsExpress.querySelector("#express-accept-terms")).toBeNull();
    expect(termsExpress.querySelector("#express-buttons-container")).not.toBeNull();
    vi.unstubAllGlobals();
    termsEngine.dispose();
  });

  it("H22/H23: honors server UTC delivery date bounds, sends {} when cleared, and drops stale shipping selection keys", async () => {
    const constraints = buildDeliveryDateConstraints({
      id: "opt-1",
      name: "Scheduled",
      daysFrom: 1,
      daysTo: 3,
      isNextDay: true,
      cost: 10,
      formattedCost: "$10.00",
      deliveryDescription: "Next day",
      selectionKey: "so:opt-1",
      isFallbackRate: false,
      allowsDeliveryDateSelection: true,
      minDeliveryDays: 1,
      maxDeliveryDays: 5,
      isDeliveryDateGuaranteed: false,
      minDeliveryDate: "2026-12-12",
      maxDeliveryDate: "2026-12-17",
    });
    expect(constraints.minDate).toBe("2026-12-12");
    expect(constraints.maxDate).toBe("2026-12-17");

    const api = new CheckoutApiClient();
    const saveShippingSpy = vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      shippingGroups: [
        {
          groupId: "g-1",
          groupName: "Main Warehouse",
          lineItems: [],
          shippingOptions: [
            {
              id: "opt-new",
              name: "Ground",
              daysFrom: 3,
              daysTo: 5,
              isNextDay: false,
              cost: 8,
              formattedCost: "$8.00",
              deliveryDescription: "3-5 days",
              selectionKey: "so:opt-new",
              isFallbackRate: false,
              allowsDeliveryDateSelection: false,
              isDeliveryDateGuaranteed: false,
            },
            {
              id: "opt-fast",
              name: "Express",
              daysFrom: 1,
              daysTo: 2,
              isNextDay: false,
              cost: 18,
              formattedCost: "$18.00",
              deliveryDescription: "1-2 days",
              selectionKey: "so:opt-fast",
              isFallbackRate: false,
              allowsDeliveryDateSelection: false,
              isDeliveryDateGuaranteed: false,
            },
          ],
          selectedShippingOptionId: "dyn:fedex:STALE_CODE",
          hasFallbackRates: false,
        },
      ],
    });

    const payload = createPayload({ selectedDeliveryDates: { "g-1": "2026-12-14" } });
    const engine = new CheckoutEngine(payload, api, new PaymentHost());

    // Clearing delivery date still passes explicit deliveryDates: {} to server
    await engine.selectDeliveryDate("g-1", "");
    expect(saveShippingSpy).toHaveBeenCalled();
    expect(saveShippingSpy.mock.calls[0]?.[0]?.deliveryDates).toEqual({});

    // Stale selectedShippingOptionId not in shippingOptions is dropped (never kept as dyn:fedex:STALE_CODE)
    await engine.recalculateShipping();
    expect(engine.state.shippingSelections["g-1"]).not.toBe("dyn:fedex:STALE_CODE");
    expect(engine.state.shippingSelections["g-1"]).toBe("so:opt-new");
    engine.dispose();
  });

  it("H28/M21: skips mandatory postal code for HK/IE, validates optional phone format, and remaps billing.* to shipping.*", async () => {
    expect(isPostalCodeRequired("HK")).toBe(false);
    expect(isPostalCodeRequired("IE")).toBe(false);
    expect(isPostalCodeRequired("US")).toBe(true);
    expect(isValidPhone("+44 (0) 20 7946 0958")).toBe(true);
    expect(isValidPhone("not-a-phone")).toBe(false);

    const hkAddress = {
      name: "Mei Ling",
      company: "",
      addressOne: "88 Queensway",
      addressTwo: "",
      townCity: "Central",
      countyState: "",
      regionCode: "",
      postalCode: "",
      country: "Hong Kong",
      countryCode: "HK",
      phone: "",
    };
    expect(validateAddressFields("shipping", hkAddress, { requirePhone: false, requireRegion: false })).toEqual({});
    expect(hasCompleteAddress(hkAddress, false)).toBe(true);

    // Invalid optional phone produces error
    const badPhoneErrors = validateAddressFields(
      "shipping",
      { ...hkAddress, phone: "abc-invalid" },
      { requirePhone: false, requireRegion: false },
    );
    expect(badPhoneErrors["shipping.phone"]).toBeTruthy();

    // Server billing.* errors remap to shipping.* when billingSameAsShipping is true
    const api = new CheckoutApiClient();
    vi.spyOn(api, "saveAddresses").mockResolvedValue({
      success: false,
      errors: { "billing.postalCode": "Invalid postcode." },
    });
    const payload = createPayload({ shippingSameAsBilling: true });
    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    await engine.submitOrder();
    expect(engine.state.errors["shipping.postalCode"]).toBe("Invalid postcode.");
    engine.dispose();
  });

  it("H29/M17/M13: signOut wipes PII, empty basket renders fallback, return times out cleanly, and basket warnings surface", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "signOut").mockResolvedValue({ success: true });
    vi.spyOn(api, "getPaymentOptions").mockResolvedValue({
      providers: [],
      savedPaymentMethods: [],
      canSavePaymentMethods: false,
    });
    vi.spyOn(api, "removeLineItemFromBasket").mockResolvedValue({
      success: true,
      warnings: ["Coupon SAVE10 removed because minimum spend is no longer met."],
    });
    vi.spyOn(api, "getState").mockResolvedValue({
      ...createPayload().state,
      email: "",
      isLoggedIn: false,
      memberEmail: null,
      billingAddress: null,
      shippingAddress: null,
    });
    vi.spyOn(api, "initialize").mockResolvedValue({ success: true });

    const payload = createPayload({
      isLoggedIn: true,
      memberEmail: "member@example.com",
      email: "member@example.com",
    });
    const engine = new CheckoutEngine(payload, api, new PaymentHost());

    // M13: removal warnings surface into discountWarnings
    await engine.removeBasketLineItem("li-1");
    expect(engine.state.discountWarnings).toContain(
      "Coupon SAVE10 removed because minimum spend is no longer met.",
    );

    // H29: signOut wipes PII
    await engine.signOut();
    expect(engine.state.isLoggedIn).toBe(false);
    expect(engine.state.email).toBe("");
    expect(engine.state.shippingAddress.name).toBe("");
    expect(engine.state.billingAddress.addressOne).toBe("");
    engine.dispose();

    // H29: empty basket renders recovery CTA
    const emptyPayload = createPayload();
    emptyPayload.state.basket.isEmpty = true;
    emptyPayload.state.basket.lineItems = [];
    const emptyEngine = new CheckoutEngine(emptyPayload, new CheckoutApiClient(), new PaymentHost());
    const checkoutEl = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    checkoutEl.engine = emptyEngine;
    document.body.appendChild(checkoutEl);
    await checkoutEl.updateComplete;
    expect(checkoutEl.textContent).toContain("Your basket is empty");
    emptyEngine.dispose();

    // M17: return component transitions to timed_out instead of spinning forever
    vi.useFakeTimers();
    try {
      const checkReturnSpy = vi
        .spyOn(CheckoutApiClient.prototype, "checkPaymentReturn")
        .mockResolvedValue({ success: true, message: "Pending" });
      const returnEl = document.createElement("merchello-payment-return") as MerchelloPaymentReturnElement;
      document.body.appendChild(returnEl);
      for (let i = 0; i < 12; i++) {
        await vi.advanceTimersByTimeAsync(3100);
      }
      await returnEl.updateComplete;
      expect(checkReturnSpy.mock.calls.length).toBeGreaterThanOrEqual(10);
      expect(returnEl.textContent).toContain("Payment Confirmation Delayed");
      expect(returnEl.querySelector("button")).not.toBeNull();
    } finally {
      vi.useRealTimers();
    }
  });

  it("keeps waiting instead of reporting a failed payment when only the status check fails", async () => {
    vi.useFakeTimers();
    const checkReturn = vi.spyOn(CheckoutApiClient.prototype, "checkPaymentReturn");
    try {
      checkReturn.mockRejectedValueOnce(new Error("offline"));
      checkReturn.mockResolvedValue({ success: false, isAmbiguousFailure: true });
      const element = document.createElement("merchello-payment-return") as MerchelloPaymentReturnElement;
      document.body.appendChild(element);
      for (let i = 0; i < 12; i++) {
        await vi.advanceTimersByTimeAsync(3100);
        expect(element.textContent).not.toContain("Payment Failed");
      }
      await element.updateComplete;
      expect(element.textContent).toContain("Payment Confirmation Delayed");

      checkReturn.mockResolvedValue({ success: false, message: "Declined" });
      const declined = document.createElement("merchello-payment-return") as MerchelloPaymentReturnElement;
      document.body.appendChild(declined);
      await vi.advanceTimersByTimeAsync(100);
      expect(declined.textContent).toContain("Payment Failed");
    } finally {
      checkReturn.mockRestore();
      vi.useRealTimers();
    }
  });

  it("H31/M26/M23/H33/H34: modal focus/scroll trap, combobox ARIA & wildcard, PaymentHost tel/email, custom style, locale formatting", async () => {
    const payload = createPayload({
      addressLookup: {
        isEnabled: true,
        supportedCountries: ["*"],
        minQueryLength: 3,
        maxSuggestions: 5,
      },
      paymentMethods: [
        {
          providerAlias: "stripe",
          methodAlias: "cards",
          displayName: "Brand Card",
          integrationType: IntegrationType.Redirect,
          supportsVaulting: true,
          isExpressCheckout: false,
          showInCheckout: true,
          sortOrder: 0,
          checkoutStyle: {
            backgroundColor: "#111827",
            textColor: "#FFFFFF",
          },
        },
      ],
    });
    payload.strings = {
      "checkout.payNow": "Complete payment ({amount})",
    };
    payload.culture = "en-US";
    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());

    // H34: formatPayButtonLabel & locale-aware formatCurrency
    expect(engine.formatPayButtonLabel("$55.00")).toBe("Complete payment ($55.00)");
    expect(formatCurrency(1234.5, "$", 2, "en-US")).toBe("$1,234.50");

    // H31: terms & forgot password modals lock body overflow and restore focus on close
    const triggerBtn = document.createElement("button");
    triggerBtn.textContent = "Trigger";
    document.body.appendChild(triggerBtn);
    triggerBtn.focus();

    const forgotModal = document.createElement("merchello-forgot-password-modal") as MerchelloForgotPasswordModalElement;
    forgotModal.engine = engine;
    document.body.appendChild(forgotModal);
    await forgotModal.updateComplete;

    engine.openForgotPasswordModal();
    forgotModal.requestUpdate();
    await forgotModal.updateComplete;
    expect(document.body.style.overflow).toBe("hidden");
    expect(forgotModal.contains(document.activeElement)).toBe(true);

    engine.closeForgotPasswordModal();
    forgotModal.requestUpdate();
    await forgotModal.updateComplete;
    expect(document.body.style.overflow).toBe("");
    expect(document.activeElement).toBe(triggerBtn);

    const termsModal = document.createElement("merchello-terms-modal") as MerchelloTermsModalElement;
    termsModal.engine = engine;
    document.body.appendChild(termsModal);
    await termsModal.updateComplete;
    vi.spyOn(engine["_api"], "getTermsContent").mockResolvedValue({ success: true, html: "<p>Hello</p>" });
    await engine.openTermsModal("terms");
    termsModal.requestUpdate();
    await termsModal.updateComplete;
    expect(document.body.style.overflow).toBe("hidden");
    engine.closeTermsModal();
    termsModal.requestUpdate();
    await termsModal.updateComplete;
    expect(document.body.style.overflow).toBe("");

    // M26/H31: address form wildcard country lookup & aria-activedescendant & aria-describedby
    engine.updateAddressField("shipping", "countryCode", "HK");
    const addrForm = document.createElement("merchello-address-form") as MerchelloAddressFormElement;
    addrForm.engine = engine;
    addrForm.addressType = "shipping";
    document.body.appendChild(addrForm);
    await addrForm.updateComplete;
    const combobox = addrForm.querySelector<HTMLInputElement>("#shipping-lookup");
    expect(combobox).not.toBeNull();
    expect(addrForm.textContent).toContain("(optional)"); // HK postal code optional

    // M23: PaymentHost phone->tel, email validation, aria-describedby
    const host = new PaymentHost();
    const formContainer = document.createElement("div");
    formContainer.id = "direct-form-container";
    const fields = [
      { key: "poPhone", label: "Contact Phone", fieldType: "phone", isRequired: false },
      { key: "poEmail", label: "Billing Email", fieldType: "email", isRequired: true },
    ];
    formContainer.appendChild(host.createFormFields(fields));
    document.body.appendChild(formContainer);

    const phoneInput = formContainer.querySelector<HTMLInputElement>("#poPhone");
    expect(phoneInput?.type).toBe("tel");

    const emailInput = formContainer.querySelector<HTMLInputElement>("#poEmail")!;
    emailInput.value = "bad-email";
    const validation = host.validateFormData(fields);
    expect(validation.isValid).toBe(false);
    expect(validation.errors.poEmail).toBeTruthy();

    host.displayErrors(validation.errors);
    expect(emailInput.getAttribute("aria-describedby")).toBe("poEmail-error");
    expect(formContainer.querySelector("#poEmail-error")).not.toBeNull();

    // H33: payment method button preserves checkoutStyle.textColor
    const paymentEl = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    paymentEl.engine = engine;
    document.body.appendChild(paymentEl);
    await paymentEl.updateComplete;
    const methodLabel = Array.from(paymentEl.querySelectorAll<HTMLElement>("span")).find((el) =>
      el.textContent?.includes("Brand Card"),
    );
    expect(methodLabel).toBeDefined();
    expect(methodLabel?.className ?? "").not.toContain("text-gray-900");
    engine.dispose();
  });
});
