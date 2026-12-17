import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";
import { buildUpsellElementStyle } from "./utils/security.js";
import "./components/merchello-address-form.js";
import "./components/merchello-checkout.js";
import "./components/merchello-order-summary.js";
import "./components/merchello-password-reset.js";
import "./components/merchello-payment-return.js";
import "./components/merchello-payment-section.js";
import "./components/merchello-shipping-section.js";
import type { MerchelloAddressFormElement } from "./components/merchello-address-form.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";
import type { MerchelloPasswordResetElement } from "./components/merchello-password-reset.js";
import type { MerchelloPaymentReturnElement } from "./components/merchello-payment-return.js";
import type { MerchelloPaymentSectionElement } from "./components/merchello-payment-section.js";
import type { MerchelloShippingSectionElement } from "./components/merchello-shipping-section.js";

function makePayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "b1",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-1",
            name: "Blue / L",
            productRootName: "Hoodie",
            selectedOptions: [{ optionName: "Color", valueName: "Blue" }],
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
        discount: 5,
        adjustedSubTotal: 45,
        tax: 0,
        shipping: 5,
        total: 50,
        isTaxEstimated: false,
        formattedSubTotal: "$50.00",
        formattedDiscount: "$5.00",
        formattedAdjustedSubTotal: "$45.00",
        formattedTax: "$0.00",
        formattedShipping: "$5.00",
        formattedTotal: "$50.00",
        currency: "USD",
        currencySymbol: "$",
        displaySubTotal: 50,
        displayDiscount: 5,
        displayTax: 0,
        displayShipping: 5,
        displayTotal: 50,
        formattedDisplaySubTotal: "$50.00",
        formattedDisplayDiscount: "$5.00",
        formattedDisplayTax: "$0.00",
        formattedDisplayShipping: "$5.00",
        formattedDisplayTotal: "$50.00",
        displayCurrencyCode: "USD",
        displayCurrencySymbol: "$",
        exchangeRate: 1,
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: 50,
        formattedTaxInclusiveDisplaySubTotal: "$50.00",
        taxInclusiveDisplayDiscount: 5,
        formattedTaxInclusiveDisplayDiscount: "$5.00",
        appliedDiscounts: [
          {
            id: "d-auto",
            name: "VIP Auto",
            code: null,
            amount: 5,
            formattedAmount: "$5.00",
            isAutomatic: true,
          },
        ],
        errors: [],
        isEmpty: false,
      },
      shippingGroups: [
        {
          groupId: "g-1",
          groupName: "West Warehouse",
          lineItems: [
            {
              id: "li-1",
              sku: "SKU-1",
              name: "Hoodie",
              productRootName: "Hoodie",
              selectedOptions: [],
              quantity: 1,
              amount: 50,
              formattedAmount: "$50.00",
            },
          ],
          shippingOptions: [
            {
              id: "opt-1",
              name: "Scheduled Courier",
              daysFrom: 2,
              daysTo: 4,
              isNextDay: false,
              cost: 5,
              formattedCost: "$5.00",
              deliveryDescription: "Pick your preferred day",
              selectionKey: "so:opt-1",
              isFallbackRate: false,
              allowsDeliveryDateSelection: true,
              minDeliveryDays: 2,
              maxDeliveryDays: 10,
              isDeliveryDateGuaranteed: true,
            },
          ],
          selectedShippingOptionId: "so:opt-1",
          hasFallbackRates: false,
        },
      ],
      selectedShippingOptions: { "g-1": "so:opt-1" },
      selectedDeliveryDates: {},
      shippingSameAsBilling: true,
      email: "buyer@example.com",
      acceptsMarketing: false,
      currentStep: "Information",
      hasDigitalProducts: false,
      requiresShipping: true,
      isDigitalOnly: false,
      isLoggedIn: true,
      memberEmail: "buyer@example.com",
      hasActiveCodeDiscounts: true,
      billingPhoneRequired: false,
      isSimpleMode: false,
      defaultCountryCode: "US",
      defaultRegionCode: "CA",
      currencyDecimalPlaces: 2,
      paymentMethods: [
        {
          providerAlias: "stripe",
          methodAlias: "cards",
          displayName: "Credit Card",
          integrationType: IntegrationType.HostedFields,
          supportsVaulting: true,
          isExpressCheckout: false,
          sortOrder: 1,
          showInCheckout: true,
        },
      ],
      savedPaymentMethods: [
        {
          id: "sm-1",
          providerAlias: "stripe",
          methodType: 0,
          cardBrand: "Visa",
          last4: "4242",
          expiryFormatted: "12/29",
          isExpired: false,
          displayLabel: "Visa ending in 4242",
          isDefault: true,
        },
      ],
      canSavePaymentMethods: true,
      upsells: { inline: [], interstitial: [], orderBump: [] },
      ...overrides,
    },
    shippingCountries: [
      { code: "US", name: "United States" },
      { code: "GB", name: "United Kingdom" },
    ],
    billingCountries: [
      { code: "US", name: "United States" },
      { code: "GB", name: "United Kingdom" },
    ],
    orderTerms: {
      showCheckbox: true,
      checkboxText: "Accept {terms:Terms}",
      checkboxRequired: true,
    },
    storeName: "Test Store",
  };
}

describe("Light-DOM Lit Checkout Components", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    vi.restoreAllMocks();
  });

  it("renders live mobile total, automatic discount without remove button, and $0.00 tax in <merchello-order-summary>", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    // Mobile toggle button displays live total
    const toggleBtn = el.querySelector<HTMLButtonElement>("button[aria-controls='order-summary-content']");
    expect(toggleBtn?.textContent).toContain("$50.00");

    // Automatic discount shows "(Auto)" and has NO remove button
    expect(el.textContent).toContain("VIP Auto");
    expect(el.textContent).toContain("(Auto)");
    expect(el.querySelector("button[aria-label^='Remove discount']")).toBeNull();

    // Ex-tax zero shows $0.00, NOT false "Included in total"
    expect(el.textContent).toContain("$0.00");
    expect(el.textContent).not.toContain("Included in total");
  });

  it("renders delivery date picker when allowsDeliveryDateSelection is true and instant digital callout for digital-only orders", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-shipping-section") as MerchelloShippingSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const dateInput = el.querySelector<HTMLInputElement>("input[type='date']");
    expect(dateInput).not.toBeNull();
    expect(el.textContent).toContain("Guaranteed");

    // Digital-only rendering
    const digitalEngine = new CheckoutEngine(
      makePayload({ hasDigitalProducts: true, requiresShipping: false, isDigitalOnly: true, shippingGroups: [] }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    el.engine = digitalEngine;
    await el.updateComplete;
    expect(el.textContent).toContain("Instant digital delivery");
    expect(el.querySelector("input[type='date']")).toBeNull();
  });

  it("renders Country FIRST and localized ZIP/Postcode label in <merchello-address-form>", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-address-form") as MerchelloAddressFormElement;
    el.engine = engine;
    el.addressType = "shipping";
    document.body.appendChild(el);
    await el.updateComplete;

    const firstControl = el.querySelector("select, input");
    expect(firstControl?.id).toBe("shipping-country");
    expect(el.textContent).toContain("ZIP code");

    vi.spyOn(CheckoutApiClient.prototype, "getRegions").mockResolvedValue([]);
    vi.spyOn(CheckoutApiClient.prototype, "initialize").mockResolvedValue({ success: true });
    engine.updateAddressField("shipping", "countryCode", "GB");
    el.requestUpdate();
    await el.updateComplete;
    expect(el.textContent).toContain("Postcode");
  });

  it("renders saved payment methods, billing address toggle, and clickable terms button in <merchello-payment-section>", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.textContent).toContain("Saved payment methods");
    expect(el.textContent).toContain("Visa ending in 4242");
    expect(el.textContent).toContain("Use shipping address as billing address");

    const termsButton = Array.from(el.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Terms");
    expect(termsButton).not.toBeUndefined();
  });

  it("projects Razor data-checkout-slot elements into named Light-DOM slots on <merchello-checkout>", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;

    const beforeContact = document.createElement("div");
    beforeContact.setAttribute("data-checkout-slot", "before-contact");
    beforeContact.textContent = "Custom Storefront Notice";

    const afterShipping = document.createElement("div");
    afterShipping.setAttribute("data-checkout-slot", "after-shipping");
    afterShipping.textContent = "Custom Delivery Instructions";

    const summaryFooter = document.createElement("div");
    summaryFooter.setAttribute("data-checkout-slot", "summary-footer");
    summaryFooter.textContent = "30-Day Guarantee";

    el.append(beforeContact, afterShipping, summaryFooter);
    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.textContent).toContain("Custom Storefront Notice");
    expect(el.textContent).toContain("Custom Delivery Instructions");
    expect(el.textContent).toContain("30-Day Guarantee");
    expect(el.querySelector("aside")?.textContent).toContain("30-Day Guarantee");

    // Verify slots persist across state updates
    engine.setAcceptsMarketing(true);
    await el.updateComplete;
    expect(el.textContent).toContain("Custom Storefront Notice");
    expect(el.querySelector("aside")?.textContent).toContain("30-Day Guarantee");
  });

  it("renders discount formattedAmount, auto-added item badge/remove, and OrderBump checkbox", async () => {
    const payload = makePayload({
      upsells: {
        inline: [],
        interstitial: [],
        orderBump: [
          {
            upsellRuleId: "rule-bump-1",
            heading: "Add Shipping Protection",
            checkoutMode: "OrderBump",
            defaultChecked: false,
            displayStyles: {
              orderBump: {
                container: {
                  backgroundColor: "#f8fafc",
                  borderWidth: 2,
                  borderRadius: 12,
                },
              },
            },
            products: [
              {
                productId: "prod-prot-1",
                productRootId: "root-prot-1",
                name: "Package Protection",
                price: 3.99,
                formattedPrice: "$3.99",
                priceIncludesTax: false,
                taxRate: 0,
                taxAmount: 0,
                formattedTaxAmount: "$0.00",
                onSale: false,
                availableForPurchase: true,
                hasVariants: false,
              },
            ],
          },
        ],
      },
    });
    payload.state.basket.lineItems[0].isAutoAdded = true;

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const summaryEl = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summaryEl.engine = engine;
    document.body.appendChild(summaryEl);
    await summaryEl.updateComplete;

    expect(summaryEl.textContent).toContain("-$5.00");
    expect(summaryEl.textContent).toContain("Optional add-on");
    expect(summaryEl.querySelector('button[aria-label*="Remove optional add-on"]')).not.toBeNull();

    const paymentEl = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    paymentEl.engine = engine;
    document.body.appendChild(paymentEl);
    await paymentEl.updateComplete;

    const bumpCheckbox = paymentEl.querySelector<HTMLInputElement>('input[type="checkbox"][aria-label*="Package Protection"]');
    expect(bumpCheckbox).not.toBeNull();
    expect(bumpCheckbox?.checked).toBe(false);
  });

  it("sanitizes and clamps UpsellElementStyle values in buildUpsellElementStyle", () => {
    const safeStyle = buildUpsellElementStyle({
      textColor: "#112233",
      backgroundColor: "rgb(255 240 200 / 80%)",
      borderColor: "hsl(200 50% 40%)",
      borderStyle: "dashed",
      borderWidth: 99,
      borderRadius: 200,
    });
    expect(safeStyle).toContain("color: #112233");
    expect(safeStyle).toContain("background-color: rgb(255 240 200 / 80%)");
    expect(safeStyle).toContain("border-width: 12px");
    expect(safeStyle).toContain("border-radius: 64px");

    const maliciousStyle = buildUpsellElementStyle({
      textColor: "red; background:url(javascript:alert(1))",
      borderStyle: "expression(alert(1))",
    });
    expect(maliciousStyle).toBe("");
  });

  it("loads localized strings from JSON script for <merchello-password-reset> and <merchello-payment-return>", async () => {
    const resetScript = document.createElement("script");
    resetScript.id = "test-reset-i18n";
    resetScript.type = "application/json";
    resetScript.textContent = JSON.stringify({
      "checkout.newPassword": "Ny adgangskode",
      "checkout.confirmPassword": "Bekræft adgangskode",
      "checkout.resetPassword": "Nulstil adgangskode",
      "checkout.backToCheckout": "Tilbage til kassen",
    });
    document.body.appendChild(resetScript);

    const resetEl = document.createElement("merchello-password-reset") as MerchelloPasswordResetElement;
    resetEl.email = "user@example.dk";
    resetEl.token = "tok-1";
    resetEl.setAttribute("data-script-id", "test-reset-i18n");
    document.body.appendChild(resetEl);
    await resetEl.updateComplete;

    expect(resetEl.textContent).toContain("Ny adgangskode");
    expect(resetEl.textContent).toContain("Bekræft adgangskode");
    expect(resetEl.textContent).toContain("Nulstil adgangskode");
    expect(resetEl.textContent).toContain("Tilbage til kassen");

    vi.spyOn(CheckoutApiClient.prototype, "checkPaymentReturn").mockResolvedValue({
      success: false,
      message: "",
    });
    const returnScript = document.createElement("script");
    returnScript.id = "test-return-i18n";
    returnScript.type = "application/json";
    returnScript.textContent = JSON.stringify({
      "checkout.paymentFailed": "Betaling mislukt",
      "checkout.couldNotConfirmPayment": "We konden je betaling niet bevestigen.",
      "checkout.tryAgain": "Opnieuw proberen",
      "checkout.returnToStore": "Terug naar de winkel",
    });
    document.body.appendChild(returnScript);

    const returnEl = document.createElement("merchello-payment-return") as MerchelloPaymentReturnElement;
    returnEl.setAttribute("data-script-id", "test-return-i18n");
    document.body.appendChild(returnEl);
    await vi.waitFor(() => {
      expect(returnEl.textContent).toContain("Betaling mislukt");
    });
    expect(returnEl.textContent).toContain("We konden je betaling niet bevestigen.");
    expect(returnEl.textContent).toContain("Opnieuw proberen");
    expect(returnEl.textContent).toContain("Terug naar de winkel");
  });

  it("stretches desktop split-column sidebar flush to the footer without breaking mobile stacking", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const grid = el.querySelector<HTMLElement>(".grid.lg\\:grid-cols-12");
    expect(grid).not.toBeNull();
    // Desktop-only flex stretch avoids adding vertical gaps between stacked mobile rows
    expect(grid?.classList.contains("lg:grow")).toBe(true);
    expect(grid?.classList.contains("lg:shrink-0")).toBe(true);
    expect(grid?.classList.contains("grow")).toBe(false);
    expect(grid?.classList.contains("flex-1")).toBe(false);
    // Bottom padding must live inside the columns, never on the grid container, so <aside> reaches the footer
    expect(grid?.classList.contains("pb-10")).toBe(false);
    expect(grid?.classList.contains("pb-32")).toBe(false);
    expect(grid?.classList.contains("lg:pb-10")).toBe(false);

    const aside = grid?.querySelector<HTMLElement>("aside");
    expect(aside).not.toBeNull();
    expect(aside?.classList.contains("lg:border-s")).toBe(true);
    expect(aside?.classList.contains("lg:isolate")).toBe(true);
    expect(aside?.classList.contains("checkout-summary-border")).toBe(true);

    const bgLayer = aside?.querySelector<HTMLElement>(".checkout-summary-bg");
    expect(bgLayer).not.toBeNull();
    expect(bgLayer?.classList.contains("inset-y-0")).toBe(true);

    const stickyInner = aside?.querySelector<HTMLElement>(".lg\\:sticky");
    expect(stickyInner).not.toBeNull();
    expect(stickyInner?.classList.contains("lg:pb-10")).toBe(true);

    const leftColumn = grid?.querySelector<HTMLElement>(".lg\\:col-span-7");
    expect(leftColumn).not.toBeNull();
    expect(leftColumn?.classList.contains("pb-32")).toBe(true);
    expect(leftColumn?.classList.contains("lg:pb-10")).toBe(true);
  });

  it("Phase 1 (P2-04): merchello-contact-section renders accessible double opt-in hint when enabled and checked", async () => {
    const engine = new CheckoutEngine(
      makePayload({ requireMarketingDoubleOptIn: true, acceptsMarketing: false }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    await import("./components/merchello-contact-section.js");
    const el = document.createElement("merchello-contact-section") as HTMLElement & {
      engine: CheckoutEngine;
      updateComplete: Promise<boolean>;
      requestUpdate?: () => void;
    };
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const checkbox = el.querySelector<HTMLInputElement>("#checkout-accepts-marketing");
    expect(checkbox).not.toBeNull();
    expect(el.querySelector("#checkout-marketing-double-optin-hint")).toBeNull();
    expect(checkbox?.getAttribute("aria-describedby")).toBeNull();

    // Check the marketing box
    checkbox!.checked = true;
    checkbox!.dispatchEvent(new Event("change"));
    el.requestUpdate?.();
    await el.updateComplete;

    const hint = el.querySelector<HTMLElement>("#checkout-marketing-double-optin-hint");
    expect(hint).not.toBeNull();
    expect(hint?.textContent).toContain("confirmation link");
    expect(checkbox?.getAttribute("aria-describedby")).toBe("checkout-marketing-double-optin-hint");
  });
});
