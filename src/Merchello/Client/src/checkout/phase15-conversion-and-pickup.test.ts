import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type {
  CheckoutInitialPayload,
  CheckoutShippingOptionDto,
  CheckoutStateDto,
} from "./types/checkout.types.js";
import "./components/merchello-checkout.js";
import "./components/merchello-order-summary.js";
import "./components/merchello-order-notes-section.js";
import "./components/merchello-billing-section.js";
import "./components/merchello-shipping-section.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";

const PICKUP_AVAILABLE: CheckoutShippingOptionDto = {
  id: "wh-soho",
  name: "SoHo Flagship",
  daysFrom: 0,
  daysTo: 0,
  isNextDay: false,
  cost: 0,
  formattedCost: "Free",
  deliveryDescription: "Usually ready in 2 hours",
  selectionKey: "pickup:wh-soho",
  isFallbackRate: false,
  allowsDeliveryDateSelection: false,
  isDeliveryDateGuaranteed: false,
  isLocalPickup: true,
  pickupWarehouseId: "wh-soho",
  pickupAddressSummary: "100 Mercer St, New York, NY 10012",
  pickupInstructions: "Bring photo ID to the pickup desk.",
  expectedReadyTimeLabel: "Usually ready in 2 hours",
  pickupOperatingHours: [
    { dayOfWeek: 1, isOpen: true, openTime: "09:00", closeTime: "18:00" },
  ],
  isAvailable: true,
};

const PICKUP_OOS: CheckoutShippingOptionDto = {
  id: "wh-brooklyn",
  name: "Brooklyn Outlet",
  daysFrom: 0,
  daysTo: 0,
  isNextDay: false,
  cost: 0,
  formattedCost: "Free",
  deliveryDescription: "Out of stock",
  selectionKey: "pickup:wh-brooklyn",
  isFallbackRate: false,
  allowsDeliveryDateSelection: false,
  isDeliveryDateGuaranteed: false,
  isLocalPickup: true,
  pickupWarehouseId: "wh-brooklyn",
  pickupAddressSummary: "55 Bedford Ave, Brooklyn, NY 11211",
  isAvailable: false,
  unavailableReason: "Out of stock at this location",
};

function makePayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "b15",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-15",
            name: "Waxed Jacket",
            productRootName: "Waxed Jacket",
            selectedOptions: [],
            quantity: 1,
            unitPrice: 120,
            lineTotal: 120,
            formattedUnitPrice: "£120.00",
            formattedLineTotal: "£120.00",
            displayUnitPrice: 120,
            displayLineTotal: 120,
            formattedDisplayUnitPrice: "£120.00",
            formattedDisplayLineTotal: "£120.00",
            displayUnitPriceWithAddons: 120,
            displayLineTotalWithAddons: 120,
            formattedDisplayUnitPriceWithAddons: "£120.00",
            formattedDisplayLineTotalWithAddons: "£120.00",
            taxRate: 20,
            isTaxable: true,
            lineItemType: 0,
          },
        ],
        subTotal: 120,
        discount: 0,
        adjustedSubTotal: 120,
        tax: 24,
        shipping: 5,
        total: 149,
        isTaxEstimated: false,
        formattedSubTotal: "£120.00",
        formattedDiscount: "£0.00",
        formattedAdjustedSubTotal: "£120.00",
        formattedTax: "£24.00",
        formattedShipping: "£5.00",
        formattedTotal: "£149.00",
        currency: "GBP",
        currencySymbol: "£",
        displaySubTotal: 120,
        displayDiscount: 0,
        displayTax: 24,
        displayShipping: 5,
        displayTotal: 149,
        formattedDisplaySubTotal: "£120.00",
        formattedDisplayDiscount: "£0.00",
        formattedDisplayTax: "£24.00",
        formattedDisplayShipping: "£5.00",
        formattedDisplayTotal: "£149.00",
        displayCurrencyCode: "GBP",
        displayCurrencySymbol: "£",
        exchangeRate: 1,
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: 120,
        formattedTaxInclusiveDisplaySubTotal: "£120.00",
        taxInclusiveDisplayDiscount: 0,
        formattedTaxInclusiveDisplayDiscount: "£0.00",
        taxIncludedMessage: null,
        appliedDiscounts: [],
        errors: [],
        isEmpty: false,
      },
      shippingGroups: [
        {
          groupId: "g1",
          groupName: "Standard",
          warehouseId: "wh-soho",
          lineItems: [],
          shippingOptions: [
            {
              id: "so-1",
              name: "Standard Delivery",
              daysFrom: 2,
              daysTo: 4,
              isNextDay: false,
              cost: 5,
              formattedCost: "£5.00",
              deliveryDescription: "2-4 business days",
              selectionKey: "so:so-1",
              isFallbackRate: false,
              allowsDeliveryDateSelection: false,
              isDeliveryDateGuaranteed: false,
            },
          ],
          selectedShippingOptionId: "so:so-1",
          hasFallbackRates: false,
        },
      ],
      selectedShippingOptions: { g1: "so:so-1" },
      selectedDeliveryDates: {},
      shippingSameAsBilling: true,
      email: "shopper@example.com",
      acceptsMarketing: false,
      customerNote: null,
      deliveryInstructions: null,
      isGift: false,
      giftMessage: null,
      currentStep: "Information",
      hasDigitalProducts: false,
      requiresShipping: true,
      isDigitalOnly: false,
      isLoggedIn: false,
      memberEmail: null,
      hasActiveCodeDiscounts: true,
      billingPhoneRequired: false,
      guestCheckoutPolicy: "AllowGuest",
      companyFieldMode: "Optional",
      showAddressTwoField: true,
      showMarketingOptIn: true,
      defaultMarketingOptIn: false,
      showGiftCardInput: true,
      showOrderNotes: true,
      showDeliveryInstructions: true,
      showGiftOptions: false,
      isSimpleMode: false,
      defaultCountryCode: "GB",
      defaultRegionCode: "",
      currencyDecimalPlaces: 2,
      paymentMethods: [],
      savedPaymentMethods: [],
      canSavePaymentMethods: false,
      upsells: { inline: [], interstitial: [], orderBump: [] },
      fulfillmentMode: "ship",
      hasPickupLocations: true,
      selectedPickupWarehouseId: null,
      pickupLocations: [PICKUP_AVAILABLE, PICKUP_OOS],
      ...overrides,
    },
    shippingCountries: [{ code: "GB", name: "United Kingdom" }],
    billingCountries: [{ code: "GB", name: "United Kingdom" }],
    orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
    storeName: "Merchello Flagship",
  };
}

describe("Phase 15: Unified Promo Input & Click-and-Collect Checkout UI", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    vi.restoreAllMocks();
  });

  it("renders a single unified promo code box, reveals optional PIN only on toggle, and dispatches promo-code/apply", async () => {
    const api = new CheckoutApiClient();
    const applyPromoSpy = vi.spyOn(api, "applyPromoCode").mockResolvedValue({
      success: true,
      appliedType: "gift_card",
      message: "Gift card applied successfully.",
      giftCardResult: {
        success: true,
        appliedGiftCards: [
          {
            giftCardId: "gc-1",
            maskedCode: "••••-9876",
            currencyCode: "GBP",
            appliedAmount: 40,
            formattedAppliedAmount: "£40.00",
            availableBalance: 40,
            formattedAvailableBalance: "£40.00",
          },
        ],
        giftCardTotal: 40,
        formattedGiftCardTotal: "£40.00",
        remainingBalanceDue: 109,
        formattedRemainingBalanceDue: "£109.00",
        isFullyCoveredByGiftCards: false,
      },
    });

    const engine = new CheckoutEngine(makePayload({ hasActiveCodeDiscounts: true, showGiftCardInput: true }), api, new PaymentHost());
    const summary = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary.engine = engine;
    document.body.appendChild(summary);
    await summary.updateComplete;

    // Single unified input (no separate gift-card-code input)
    expect(summary.querySelector("#checkout-discount-code")).not.toBeNull();
    expect(summary.querySelector("#checkout-gift-card-code")).toBeNull();
    expect(summary.querySelector("#checkout-gift-card-pin")).toBeNull();

    // Clicking "Have a gift card PIN?" reveals optional PIN input
    const pinToggle = summary.querySelector<HTMLButtonElement>("#checkout-gift-card-pin-toggle");
    expect(pinToggle).not.toBeNull();
    pinToggle!.click();
    summary.requestUpdate();
    await summary.updateComplete;

    const pinInput = summary.querySelector<HTMLInputElement>("#checkout-gift-card-pin");
    expect(pinInput).not.toBeNull();

    engine.setDiscountCodeInput("GC-9876");
    engine.setGiftCardPinInput("1234");
    await engine.applyPromoCode();

    expect(applyPromoSpy).toHaveBeenCalledWith("GC-9876", "1234");
    expect(engine.state.appliedGiftCards).toHaveLength(1);
    expect(engine.state.remainingBalanceDue).toBe(109);
    expect(engine.state.discountSuccess).toContain("Gift card");
  });

  it("hides PIN toggle when showGiftCardInput is false and hides entire promo box when both discounts & gift cards are disabled", async () => {
    const discountOnlyEngine = new CheckoutEngine(
      makePayload({ hasActiveCodeDiscounts: true, showGiftCardInput: false }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const summary1 = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary1.engine = discountOnlyEngine;
    document.body.appendChild(summary1);
    await summary1.updateComplete;

    expect(summary1.querySelector("#checkout-discount-code")).not.toBeNull();
    expect(summary1.querySelector("#checkout-gift-card-pin-toggle")).toBeNull();

    const noneEngine = new CheckoutEngine(
      makePayload({ hasActiveCodeDiscounts: false, showGiftCardInput: false }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const summary2 = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary2.engine = noneEngine;
    document.body.appendChild(summary2);
    await summary2.updateComplete;

    expect(summary2.querySelector("#checkout-discount-code")).toBeNull();
  });

  it("toggles Ship vs Pick up in store, renders pickup locations, hides shipping/express/delivery instructions, and requires billing address", async () => {
    const api = new CheckoutApiClient();
    const payload = makePayload();
    const pickupBasket = {
      ...payload.state.basket,
      shipping: 0,
      displayShipping: 0,
      formattedShipping: "£0.00",
      formattedDisplayShipping: "£0.00",
      total: 144,
      displayTotal: 144,
      formattedTotal: "£144.00",
      formattedDisplayTotal: "£144.00",
    };

    const setModeSpy = vi.spyOn(api, "setFulfillmentMode").mockResolvedValue({
      success: true,
      basket: pickupBasket,
      shippingGroups: [
        {
          groupId: "g-pickup",
          groupName: "SoHo Flagship",
          warehouseId: "wh-soho",
          lineItems: [],
          shippingOptions: [PICKUP_AVAILABLE],
          selectedShippingOptionId: "pickup:wh-soho",
          hasFallbackRates: false,
        },
      ],
      combinedShippingTotal: 0,
      formattedCombinedShippingTotal: "£0.00",
      shippingAutoSelected: true,
      fulfillmentMode: "pickup",
      hasPickupLocations: true,
      selectedPickupWarehouseId: "wh-soho",
      pickupLocations: [PICKUP_AVAILABLE, PICKUP_OOS],
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    // Ship mode initially: Ship/Pickup radio toggle present, shipping address form rendered, express checkout rendered
    expect(el.querySelector("#checkout-fulfillment-ship")).not.toBeNull();
    expect(el.querySelector("#checkout-fulfillment-pickup")).not.toBeNull();
    expect(el.querySelector('merchello-address-form[addressType="shipping"]')).not.toBeNull();
    expect(el.querySelector("merchello-express-checkout")).not.toBeNull();
    expect(el.querySelector("#checkout-delivery-instructions")).not.toBeNull();

    // Switch to Pick up in store
    await engine.setFulfillmentMode("pickup");
    await el.updateComplete;
    const billingEl = el.querySelector("merchello-billing-section");
    const notesEl = el.querySelector("merchello-order-notes-section");
    await Promise.all([
      (billingEl as { updateComplete?: Promise<boolean> } | null)?.updateComplete,
      (notesEl as { updateComplete?: Promise<boolean> } | null)?.updateComplete,
    ]);

    expect(setModeSpy).toHaveBeenCalledWith({ fulfillmentMode: "pickup", pickupWarehouseId: null });
    expect(engine.isLocalPickup).toBe(true);
    expect(engine.state.selectedPickupWarehouseId).toBe("wh-soho");
    expect(engine.state.billingSameAsShipping).toBe(false);

    // Pickup location radio cards rendered: available location enabled, out-of-stock location disabled
    expect(el.querySelector("[data-pickup-locations]")).not.toBeNull();
    const pickupRadios = Array.from(el.querySelectorAll<HTMLInputElement>('input[name="checkout-pickup-location"]'));
    expect(pickupRadios).toHaveLength(2);
    expect(pickupRadios[0].value).toBe("wh-soho");
    expect(pickupRadios[0].disabled).toBe(false);
    expect(pickupRadios[0].checked).toBe(true);
    expect(pickupRadios[1].value).toBe("wh-brooklyn");
    expect(pickupRadios[1].disabled).toBe(true);

    // Delivery-method segmented switcher cards (2 cards, with FREE badge on pickup) and pickup location rows
    const modeCards = Array.from(el.querySelectorAll<HTMLElement>(".checkout-choice-cards .checkout-choice-card"));
    expect(modeCards).toHaveLength(2);
    expect(modeCards[1].querySelector(".checkout-choice-card-badge")?.textContent?.trim()).toBe("FREE");

    const choiceRows = Array.from(el.querySelectorAll<HTMLElement>(".checkout-choice-group .checkout-choice"));
    expect(choiceRows.length).toBeGreaterThanOrEqual(2);
    for (const row of choiceRows) {
      expect(row.querySelector(".checkout-choice-title")).not.toBeNull();
    }
    const pickupRows = Array.from(el.querySelectorAll<HTMLElement>("[data-pickup-location]"));
    expect(pickupRows[0].querySelector(".checkout-choice-price")?.textContent?.trim()).toBe("FREE");
    expect(pickupRows[1].classList.contains("checkout-choice--disabled")).toBe(true);
    const selects = Array.from(el.querySelectorAll("select"));
    expect(selects.length).toBeGreaterThan(0);
    for (const select of selects) {
      const siblings = Array.from(select.parentElement?.children ?? []);
      expect(siblings.some((sibling) => sibling.classList.contains("checkout-field-chevron"))).toBe(true);
    }

    // Shipping address form, express checkout wallets, and delivery instructions are hidden in pickup mode
    expect(el.querySelector('merchello-address-form[addressType="shipping"]')).toBeNull();
    expect(el.querySelector("merchello-express-checkout")).toBeNull();
    expect(el.querySelector("#checkout-delivery-instructions")).toBeNull();

    // Billing address form IS shown directly without the "Use shipping address" checkbox
    expect(el.querySelector('merchello-address-form[addressType="billing"]')).not.toBeNull();
    expect(el.querySelector("#checkout-billing-same-as-shipping")).toBeNull();
  });

  it.each([
    { isShippingError: true, isStockError: false, message: "Selected pickup location is no longer available." },
    { isShippingError: true, isStockError: true, message: "Brooklyn: Out of stock" },
  ])("says after Pay, and in the payment box, that the order cannot be picked up there ($message)", async (problem) => {
    const base = makePayload();
    const engine = new CheckoutEngine(
      makePayload({
        fulfillmentMode: "pickup",
        selectedPickupWarehouseId: null,
        shippingGroups: [],
        basket: { ...base.state.basket, errors: [problem] },
      }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;
    const alerts = (): string[] =>
      Array.from(el.querySelectorAll("[data-pickup-locations] [role=alert]")).map((a) => a.textContent!.trim());

    expect(engine.availabilityProblem).toContain("cannot be picked up at this location");
    expect(alerts()).toHaveLength(1);
    expect(engine.validateForSubmit()).toBe(false);
    await el.updateComplete;

    expect(alerts()).toHaveLength(2);
    expect(alerts()[0]).toContain("Choose another pickup location or delivery");
    expect(el.textContent).not.toContain("shipped to your selected address");
  });

  it("asks for a pickup location after Pay when none is chosen", async () => {
    const engine = new CheckoutEngine(
      makePayload({ fulfillmentMode: "pickup", selectedPickupWarehouseId: null, shippingGroups: [] }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    expect(engine.validateForSubmit()).toBe(false);
    await el.updateComplete;

    expect(el.querySelector("[data-pickup-locations] [role=alert]")?.textContent).toContain("Select pickup location");
  });

  it("never treats the pickup location as the shopper's delivery address, and re-quotes for the delivery form on return to Ship", async () => {
    const api = new CheckoutApiClient();
    // A reload while in pickup mode: the session's shipping address is the pickup location (plus contact name).
    const payload = makePayload({
      fulfillmentMode: "pickup",
      selectedPickupWarehouseId: "wh-soho",
      shippingSameAsBilling: false,
      shippingAddress: {
        name: "Sam Shopper",
        company: "Merchello Flagship",
        addressOne: "100 Mercer St",
        addressTwo: "",
        townCity: "New York",
        countyState: "New York",
        regionCode: "NY",
        postalCode: "10012",
        country: "United States",
        countryCode: "US",
        phone: "",
      },
    });

    const engine = new CheckoutEngine(payload, api, new PaymentHost());

    expect(engine.isLocalPickup).toBe(true);
    expect(engine.state.shippingAddress.addressOne).toBe("");
    expect(engine.state.shippingAddress.company).toBe("");
    expect(engine.state.shippingAddress.postalCode).toBe("");
    expect(engine.state.shippingAddress.countryCode).toBe("GB");

    const shipGroups = payload.state.shippingGroups;
    vi.spyOn(api, "setFulfillmentMode").mockResolvedValue({
      success: true,
      basket: payload.state.basket,
      shippingGroups: shipGroups,
      fulfillmentMode: "ship",
      hasPickupLocations: true,
      selectedPickupWarehouseId: null,
      pickupLocations: [PICKUP_AVAILABLE, PICKUP_OOS],
    } as Awaited<ReturnType<CheckoutApiClient["setFulfillmentMode"]>>);
    const initializeSpy = vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: payload.state.basket,
      shippingGroups: shipGroups,
    } as Awaited<ReturnType<CheckoutApiClient["initialize"]>>);

    await engine.setFulfillmentMode("ship");

    expect(engine.isLocalPickup).toBe(false);
    // Delivery is priced for the address the delivery form shows, not the pickup location the session held.
    expect(initializeSpy).toHaveBeenCalledTimes(1);
    expect(initializeSpy.mock.calls[0][0]).toMatchObject({ countryCode: "GB", postalCode: null });
    expect(engine.state.shippingAddress.addressOne).toBe("");
    expect(engine.state.shippingGroups).toEqual(shipGroups);
    expect(engine.state.isShippingLoading).toBe(false);
  });

  it("restores stashed shippingAddress from server on Pickup -> Ship, groups consecutive pickup hours, shows backorder notice, and uses Local pickup summary label", async () => {
    const api = new CheckoutApiClient();
    const backorderPickup: CheckoutShippingOptionDto = {
      ...PICKUP_AVAILABLE,
      expectedReadyTimeLabel: null,
      hasBackorderedItems: true,
      pickupOperatingHours: [
        { dayOfWeek: 1, isOpen: true, openTime: "09:00", closeTime: "17:00" },
        { dayOfWeek: 2, isOpen: true, openTime: "09:00", closeTime: "17:00" },
        { dayOfWeek: 3, isOpen: true, openTime: "09:00", closeTime: "17:00" },
        { dayOfWeek: 4, isOpen: true, openTime: "09:00", closeTime: "17:00" },
        { dayOfWeek: 5, isOpen: true, openTime: "09:00", closeTime: "17:00" },
        { dayOfWeek: 6, isOpen: true, openTime: "10:00", closeTime: "16:00" },
      ],
    };

    const payload = makePayload({
      fulfillmentMode: "pickup",
      selectedPickupWarehouseId: "wh-soho",
      shippingSameAsBilling: false,
      pickupLocations: [backorderPickup],
      shippingGroups: [
        {
          groupId: "g-pickup",
          groupName: "SoHo Flagship",
          warehouseId: "wh-soho",
          lineItems: [],
          shippingOptions: [backorderPickup],
          selectedShippingOptionId: "pickup:wh-soho",
          hasFallbackRates: false,
        },
      ],
      selectedShippingOptions: { "g-pickup": "pickup:wh-soho" },
    });
    payload.culture = "en-GB";

    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    // Backorder notice displayed and consecutive Mon–Fri hours grouped into a single compact range
    const locationCard = el.querySelector<HTMLElement>('[data-pickup-location="wh-soho"]');
    expect(locationCard).not.toBeNull();
    expect(locationCard!.textContent).toContain("backorder");
    expect(locationCard!.textContent).toMatch(/Mon–Fri:\s*09:00–17:00/);
    expect(locationCard!.textContent).toMatch(/Sat:\s*10:00–16:00/);

    // Order summary displays "Local pickup" label instead of "Shipping"
    const summary = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary.engine = engine;
    document.body.appendChild(summary);
    await summary.updateComplete;
    expect(summary.textContent).toContain("Local pickup");

    // Returning to Ship syncs the server-restored shippingAddress & shippingSameAsBilling
    vi.spyOn(api, "setFulfillmentMode").mockResolvedValue({
      success: true,
      basket: payload.state.basket,
      shippingGroups: payload.state.shippingGroups,
      fulfillmentMode: "ship",
      hasPickupLocations: true,
      selectedPickupWarehouseId: null,
      pickupLocations: [backorderPickup],
      shippingAddress: {
        name: "Dana Shopper",
        addressOne: "12 River Road",
        townCity: "Bristol",
        postalCode: "BS1 5AB",
        countryCode: "GB",
      },
      shippingSameAsBilling: true,
    } as Awaited<ReturnType<CheckoutApiClient["setFulfillmentMode"]>>);
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: payload.state.basket,
      shippingGroups: payload.state.shippingGroups,
    } as Awaited<ReturnType<CheckoutApiClient["initialize"]>>);

    await engine.setFulfillmentMode("ship");
    expect(engine.state.shippingAddress.addressOne).toBe("12 River Road");
    expect(engine.state.shippingAddress.townCity).toBe("Bristol");
    expect(engine.state.billingSameAsShipping).toBe(true);
  });

  it("keeps what the shopper typed in the delivery form on Ship -> Pickup -> Ship instead of the server's older copy", async () => {
    const api = new CheckoutApiClient();
    const payload = makePayload();
    const engine = new CheckoutEngine(payload, api, new PaymentHost());
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: payload.state.basket,
      shippingGroups: payload.state.shippingGroups,
    } as Awaited<ReturnType<CheckoutApiClient["initialize"]>>);

    // Company, city and phone are not saved on their own, so the server never saw them.
    engine.updateAddressField("shipping", "company", "Acme Ltd");
    engine.updateAddressField("shipping", "townCity", "Leeds");
    engine.updateAddressField("shipping", "phone", "07700900123");

    const setModeSpy = vi.spyOn(api, "setFulfillmentMode");
    setModeSpy.mockResolvedValueOnce({
      success: true,
      basket: payload.state.basket,
      shippingGroups: [],
      fulfillmentMode: "pickup",
      hasPickupLocations: true,
      selectedPickupWarehouseId: "wh-soho",
      pickupLocations: [PICKUP_AVAILABLE, PICKUP_OOS],
    } as Awaited<ReturnType<CheckoutApiClient["setFulfillmentMode"]>>);
    await engine.setFulfillmentMode("pickup");
    expect(engine.isLocalPickup).toBe(true);

    // The stash the server restores only holds the country it knew about.
    setModeSpy.mockResolvedValueOnce({
      success: true,
      basket: payload.state.basket,
      shippingGroups: payload.state.shippingGroups,
      fulfillmentMode: "ship",
      hasPickupLocations: true,
      selectedPickupWarehouseId: null,
      pickupLocations: [PICKUP_AVAILABLE, PICKUP_OOS],
      shippingAddress: { countryCode: "GB" },
      shippingSameAsBilling: true,
    } as Awaited<ReturnType<CheckoutApiClient["setFulfillmentMode"]>>);
    await engine.setFulfillmentMode("ship");

    expect(engine.isLocalPickup).toBe(false);
    expect(engine.state.shippingAddress.company).toBe("Acme Ltd");
    expect(engine.state.shippingAddress.townCity).toBe("Leeds");
    expect(engine.state.shippingAddress.phone).toBe("07700900123");
    expect(engine.state.billingSameAsShipping).toBe(true);
  });
});
