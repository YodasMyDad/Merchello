import { afterEach, describe, expect, it, vi } from "vitest";
import { parseOrderTermsTokens } from "./utils/formatting.js";
import { validateAddressFields } from "./utils/validation.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";
import "./components/merchello-checkout.js";
import "./components/merchello-contact-section.js";
import "./components/merchello-order-notes-section.js";
import "./components/merchello-address-form.js";
import "./components/merchello-order-summary.js";
import "./components/merchello-express-checkout.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import type { MerchelloContactSectionElement } from "./components/merchello-contact-section.js";
import type { MerchelloOrderNotesSectionElement } from "./components/merchello-order-notes-section.js";
import type { MerchelloAddressFormElement } from "./components/merchello-address-form.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";
import type { MerchelloExpressCheckoutElement } from "./components/merchello-express-checkout.js";

function makePhase10Payload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "b1",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-1",
            name: "Classic Tee",
            productRootName: "Classic Tee",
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
        total: 55,
        isTaxEstimated: false,
        formattedSubTotal: "$50.00",
        formattedDiscount: "$0.00",
        formattedAdjustedSubTotal: "$50.00",
        formattedTax: "$0.00",
        formattedShipping: "$5.00",
        formattedTotal: "$55.00",
        currency: "USD",
        currencySymbol: "$",
        displaySubTotal: 50,
        displayDiscount: 0,
        displayTax: 0,
        displayShipping: 5,
        displayTotal: 55,
        formattedDisplaySubTotal: "$50.00",
        formattedDisplayDiscount: "$0.00",
        formattedDisplayTax: "$0.00",
        formattedDisplayShipping: "$5.00",
        formattedDisplayTotal: "$55.00",
        displayCurrencyCode: "USD",
        displayCurrencySymbol: "$",
        exchangeRate: 1,
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: 50,
        formattedTaxInclusiveDisplaySubTotal: "$50.00",
        taxInclusiveDisplayDiscount: 0,
        formattedTaxInclusiveDisplayDiscount: "$0.00",
        taxIncludedMessage: null,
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
      hasActiveCodeDiscounts: false,
      billingPhoneRequired: false,
      guestCheckoutPolicy: "AllowGuest",
      companyFieldMode: "Optional",
      showAddressTwoField: true,
      showMarketingOptIn: true,
      defaultMarketingOptIn: false,
      showGiftCardInput: true,
      showOrderNotes: false,
      showDeliveryInstructions: false,
      showGiftOptions: false,
      isSimpleMode: false,
      defaultCountryCode: "GB",
      defaultRegionCode: "",
      currencyDecimalPlaces: 2,
      paymentMethods: [],
      savedPaymentMethods: [],
      canSavePaymentMethods: false,
      upsells: { inline: [], interstitial: [], orderBump: [] },
      ...overrides,
    },
    shippingCountries: [{ code: "GB", name: "United Kingdom" }],
    billingCountries: [{ code: "GB", name: "United Kingdom" }],
    orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
    storeName: "Test Store",
  };
}

describe("Phase 10 Checkout Fields, Gift Mode & Policies", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    vi.restoreAllMocks();
  });

  it("parses {terms:...}, {privacy:...}, {refund:...}, and {shipping-policy:...} tokens cleanly", () => {
    const tokens = parseOrderTermsTokens(
      "I accept {terms:Terms}, {privacy:Privacy}, {refund:Refund Policy} and {shipping-policy:Shipping}.",
    );
    expect(tokens.filter((t) => t.isLink)).toEqual([
      { isLink: true, key: "terms", text: "Terms" },
      { isLink: true, key: "privacy", text: "Privacy" },
      { isLink: true, key: "refund", text: "Refund Policy" },
      { isLink: true, key: "shipping-policy", text: "Shipping" },
    ]);
  });

  it("enforces required company validation when requireCompany is enabled", () => {
    const baseAddress = {
      name: "Jane Doe",
      company: "",
      addressOne: "123 High St",
      addressTwo: "",
      townCity: "London",
      countyState: "",
      regionCode: "",
      postalCode: "SW1A 1AA",
      country: "United Kingdom",
      countryCode: "GB",
      phone: "",
    };

    const optionalErrors = validateAddressFields("billing", baseAddress, {
      requirePhone: false,
      requireRegion: false,
      requireCompany: false,
    });
    expect(optionalErrors["billing.company"]).toBeUndefined();

    const requiredErrors = validateAddressFields("billing", baseAddress, {
      requirePhone: false,
      requireRegion: false,
      requireCompany: true,
    });
    expect(requiredErrors["billing.company"]).toBeTruthy();

    const populatedErrors = validateAddressFields(
      "billing",
      { ...baseAddress, company: "Acme Ltd" },
      { requirePhone: false, requireRegion: false, requireCompany: true },
    );
    expect(populatedErrors["billing.company"]).toBeUndefined();
  });

  it("hides company and addressTwo inputs in merchello-address-form when configured off", async () => {
    const hiddenEngine = new CheckoutEngine(
      makePhase10Payload({ companyFieldMode: "Hidden", showAddressTwoField: false }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const elHidden = document.createElement("merchello-address-form") as MerchelloAddressFormElement;
    elHidden.engine = hiddenEngine;
    elHidden.addressType = "billing";
    document.body.appendChild(elHidden);
    await elHidden.updateComplete;

    expect(elHidden.querySelector("#billing-company")).toBeNull();
    expect(elHidden.querySelector("#billing-address-two")).toBeNull();

    const requiredEngine = new CheckoutEngine(
      makePhase10Payload({ companyFieldMode: "Required", showAddressTwoField: true }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const elRequired = document.createElement("merchello-address-form") as MerchelloAddressFormElement;
    elRequired.engine = requiredEngine;
    elRequired.addressType = "billing";
    document.body.appendChild(elRequired);
    await elRequired.updateComplete;

    const companyInput = elRequired.querySelector("#billing-company") as HTMLInputElement | null;
    expect(companyInput).not.toBeNull();
    expect(companyInput?.required).toBe(true);
    expect(elRequired.querySelector("#billing-address-two")).not.toBeNull();
  });

  it("renders order notes, delivery instructions, and gift message conditionally in merchello-order-notes-section", async () => {
    const offEngine = new CheckoutEngine(
      makePhase10Payload({
        showOrderNotes: false,
        showDeliveryInstructions: false,
        showGiftOptions: false,
      }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const elOff = document.createElement("merchello-order-notes-section") as MerchelloOrderNotesSectionElement;
    elOff.engine = offEngine;
    document.body.appendChild(elOff);
    await elOff.updateComplete;

    expect(elOff.querySelector("#checkout-customer-note")).toBeNull();
    expect(elOff.querySelector("#checkout-delivery-instructions")).toBeNull();
    expect(elOff.querySelector("#checkout-is-gift")).toBeNull();

    const onEngine = new CheckoutEngine(
      makePhase10Payload({
        showOrderNotes: true,
        showDeliveryInstructions: true,
        showGiftOptions: true,
        isGift: true,
      }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    const elOn = document.createElement("merchello-order-notes-section") as MerchelloOrderNotesSectionElement;
    elOn.engine = onEngine;
    document.body.appendChild(elOn);
    await elOn.updateComplete;

    expect(elOn.querySelector("#checkout-customer-note")).not.toBeNull();
    expect(elOn.querySelector("#checkout-delivery-instructions")).not.toBeNull();
    expect(elOn.querySelector("#checkout-is-gift")).not.toBeNull();
    expect(elOn.querySelector("#checkout-gift-message")).not.toBeNull();
  });

  it("hides gift card input and omits gift card mention in discount placeholder when showGiftCardInput is false", async () => {
    const payload = makePhase10Payload({
      showGiftCardInput: false,
      hasActiveCodeDiscounts: true,
    });
    payload.strings = {
      "checkout.discountCode": "Discount or gift card code",
      "cart.discountCodePlaceholder": "Discount code",
    };

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.querySelector("#checkout-gift-card-code")).toBeNull();
    const discountInput = el.querySelector("#checkout-discount-code") as HTMLInputElement | null;
    expect(discountInput).not.toBeNull();
    expect(discountInput?.placeholder).toBe("Discount code");
  });

  it("dynamically toggles gift message and notice inside merchello-checkout without reload", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "saveOrderNotes").mockResolvedValue({ success: true });
    const engine = new CheckoutEngine(
      makePhase10Payload({
        showGiftOptions: true,
        isGift: false,
      }),
      api,
      new PaymentHost(),
    );

    const checkoutEl = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    checkoutEl.engine = engine;
    document.body.appendChild(checkoutEl);
    await checkoutEl.updateComplete;

    const notesSection = checkoutEl.querySelector("merchello-order-notes-section") as MerchelloOrderNotesSectionElement | null;
    expect(notesSection).not.toBeNull();
    await notesSection!.updateComplete;

    expect(notesSection!.querySelector("#checkout-gift-message")).toBeNull();
    expect(notesSection!.querySelector("#checkout-is-gift-hint")).toBeNull();

    const checkbox = notesSection!.querySelector("#checkout-is-gift") as HTMLInputElement;
    checkbox.checked = true;
    checkbox.dispatchEvent(new Event("change", { bubbles: true }));
    await checkoutEl.updateComplete;
    await notesSection!.updateComplete;

    expect(notesSection!.querySelector("#checkout-gift-message")).not.toBeNull();
    expect(notesSection!.querySelector("#checkout-is-gift-hint")).not.toBeNull();

    checkbox.checked = false;
    checkbox.dispatchEvent(new Event("change", { bubbles: true }));
    await checkoutEl.updateComplete;
    await notesSection!.updateComplete;

    expect(notesSection!.querySelector("#checkout-gift-message")).toBeNull();
    expect(notesSection!.querySelector("#checkout-is-gift-hint")).toBeNull();
  });

  it("enforces GuestCheckoutPolicy.RequireAccount and flushes order notes in CheckoutEngine", async () => {
    const api = new CheckoutApiClient();
    const saveOrderNotesSpy = vi.spyOn(api, "saveOrderNotes").mockResolvedValue({
      success: true,
    });

    const engine = new CheckoutEngine(
      makePhase10Payload({
        guestCheckoutPolicy: "RequireAccount",
        companyFieldMode: "Required",
        showOrderNotes: true,
        showDeliveryInstructions: true,
        showGiftOptions: true,
      }),
      api,
      new PaymentHost(),
    );

    expect(engine.isAccountRequired).toBe(true);
    expect(engine.isCompanyRequired).toBe(true);
    expect(engine.state.createAccount).toBe(true);

    engine.setCustomerNote("Wrap carefully");
    engine.setDeliveryInstructions("Leave at back door");
    engine.setIsGift(true);
    engine.setGiftMessage("Happy Birthday!");

    const flushed = await engine.flushOrderNotes();
    expect(flushed).toBe(true);
    expect(saveOrderNotesSpy).toHaveBeenLastCalledWith({
      customerNote: "Wrap carefully",
      deliveryInstructions: "Leave at back door",
      isGift: true,
      giftMessage: "Happy Birthday!",
    });

    // RequireAccount keeps createAccount locked on even if toggled off or after sign-out
    engine.setCreateAccount(false);
    expect(engine.state.createAccount).toBe(true);
  });

  it("hides account prompts and decouples already-logged-in site members under GuestCheckoutPolicy.GuestOnly", async () => {
    const api = new CheckoutApiClient();
    const signInSpy = vi.spyOn(api, "signIn");
    const signOutSpy = vi.spyOn(api, "signOut");
    const forgotSpy = vi.spyOn(api, "forgotPassword");

    const engine = new CheckoutEngine(
      makePhase10Payload({
        guestCheckoutPolicy: "GuestOnly",
        isLoggedIn: true,
        memberEmail: "site-member@example.com",
        email: "guest@example.com",
        canSavePaymentMethods: true,
        savedPaymentMethods: [
          {
            id: "sm-1",
            providerAlias: "stripe",
            methodType: 0,
            displayLabel: "Visa ending in 4242",
            isDefault: true,
            isExpired: false,
          },
        ],
      }),
      api,
      new PaymentHost(),
    );

    expect(engine.isGuestOnlyMode).toBe(true);
    expect(engine.state.isLoggedIn).toBe(false);
    expect(engine.state.memberEmail).toBeNull();
    expect(engine.state.email).toBe("guest@example.com");
    expect(engine.state.savedPaymentMethods).toEqual([]);
    expect(engine.state.canSavePaymentMethods).toBe(false);

    const contactEl = document.createElement("merchello-contact-section") as MerchelloContactSectionElement;
    contactEl.engine = engine;
    document.body.appendChild(contactEl);
    await contactEl.updateComplete;

    // Guest email input is shown and editable; no sign-in, sign-out, signed-in banner, or create-account UI
    expect(contactEl.querySelector("#checkout-email")).not.toBeNull();
    expect(contactEl.querySelector("#checkout-signin-panel")).toBeNull();
    expect(contactEl.querySelector("#checkout-create-account-panel")).toBeNull();
    expect(contactEl.textContent).not.toContain("Have an account? Sign in");
    expect(contactEl.textContent).not.toContain("Sign out");
    expect(contactEl.textContent).not.toContain("Signed in as");
    expect(contactEl.textContent).not.toContain("Create an account");

    engine.setEmail("edited-guest@example.com");
    expect(engine.state.email).toBe("edited-guest@example.com");

    // Account mutations are blocked no-ops in strict GuestOnly mode
    engine.toggleSignInPanel(true);
    expect(engine.state.isSignInPanelOpen).toBe(false);
    engine.setCreateAccount(true);
    expect(engine.state.createAccount).toBe(false);
    engine.openForgotPasswordModal();
    expect(engine.state.isForgotPasswordModalOpen).toBe(false);
    await engine.signIn();
    await engine.signOut();
    await engine.sendForgotPasswordEmail();
    expect(signInSpy).not.toHaveBeenCalled();
    expect(signOutSpy).not.toHaveBeenCalled();
    expect(forgotSpy).not.toHaveBeenCalled();
  });

  it("still requires an account for digital products under GuestCheckoutPolicy.GuestOnly", async () => {
    const engine = new CheckoutEngine(
      makePhase10Payload({
        guestCheckoutPolicy: "GuestOnly",
        hasDigitalProducts: true,
        isLoggedIn: false,
      }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );

    expect(engine.isAccountRequired).toBe(true);
    expect(engine.isGuestOnlyMode).toBe(false);
    expect(engine.state.createAccount).toBe(true);

    const contactEl = document.createElement("merchello-contact-section") as MerchelloContactSectionElement;
    contactEl.engine = engine;
    document.body.appendChild(contactEl);
    await contactEl.updateComplete;

    expect(contactEl.querySelector("#checkout-new-password")).not.toBeNull();
    expect(contactEl.textContent).toContain("Have an account? Sign in");
    expect(contactEl.textContent).toContain("Account required for digital downloads.");
  });

  it("maps refund and shipping policy titles in openTermsModal and flushes pending notes via PaymentHost", async () => {
    const api = new CheckoutApiClient();
    vi.spyOn(api, "getTermsContent").mockResolvedValue({ success: true, html: "<p>Policy body</p>" });
    const saveNotesSpy = vi.spyOn(api, "saveOrderNotes").mockResolvedValue({ success: true });
    const paymentHost = new PaymentHost();

    const engine = new CheckoutEngine(
      makePhase10Payload({ showOrderNotes: true }),
      api,
      paymentHost,
    );

    await engine.openTermsModal("refund");
    expect(engine.state.termsModalTitle).toBe("Refund Policy");

    await engine.openTermsModal("shipping-policy");
    expect(engine.state.termsModalTitle).toBe("Shipping Policy");

    engine.setCustomerNote("Leave with reception");
    // Announcing an unrelated status message must NOT cancel pending order-note debounce
    engine.announce("Discount applied");
    const flushed = await paymentHost.flushPendingCheckoutData();
    expect(flushed).toBe(true);
    expect(saveNotesSpy).toHaveBeenCalledWith(
      expect.objectContaining({ customerNote: "Leave with reception" }),
    );
    engine.dispose();
  });

  it("shows account-required notice in merchello-express-checkout under GuestCheckoutPolicy.RequireAccount", async () => {
    const payload = makePhase10Payload({
      guestCheckoutPolicy: "RequireAccount",
      hasDigitalProducts: false,
      isLoggedIn: false,
      expressConfig: {
        currency: "USD",
        amount: 55,
        subTotal: 50,
        shipping: 5,
        tax: 0,
        decimalPlaces: 2,
        countryCode: "GB",
        methods: [
          {
            providerAlias: "stripe",
            methodAlias: "applepay",
            displayName: "Apple Pay",
            methodType: "applepay",
            sdkConfig: {},
          },
        ],
      },
    });
    payload.orderTerms = { showCheckbox: true, checkboxText: "Accept {terms:Terms}", checkboxRequired: true };

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.querySelector("[data-express-sign-in-notice]")).not.toBeNull();
    expect(el.querySelector("#express-accept-terms")).toBeNull();
    expect(el.textContent).toContain("requires an account");
  });
});
