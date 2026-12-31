import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto, ExpressCheckoutConfigDto } from "./types/checkout.types.js";
import { buildUpsellElementStyle } from "./utils/security.js";
import stripeExpressAdapter from "./adapters/stripe-express-adapter.js";
import "./components/merchello-address-form.js";
import "./components/merchello-billing-section.js";
import "./components/merchello-checkout.js";
import "./components/merchello-express-checkout.js";
import "./components/merchello-order-summary.js";
import "./components/merchello-password-reset.js";
import "./components/merchello-payment-return.js";
import "./components/merchello-payment-section.js";
import "./components/merchello-shipping-section.js";
import type { MerchelloAddressFormElement } from "./components/merchello-address-form.js";
import type { MerchelloBillingSectionElement } from "./components/merchello-billing-section.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";
import type { MerchelloExpressCheckoutElement } from "./components/merchello-express-checkout.js";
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
    delete window.MerchelloExpressAdapters;
    delete window.MerchelloExpressConfig;
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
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

  it("renders saved payment methods and clickable terms button in <merchello-payment-section>, with no billing block", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    // Saved cards and standard methods share one choice list (single radio group), so there is exactly
    // one way to pick how to pay.
    const choiceGroup = el.querySelector<HTMLElement>(".checkout-choice-group");
    expect(choiceGroup).not.toBeNull();
    expect(choiceGroup?.textContent).toContain("Visa ending in 4242");
    const radioNames = new Set(
      Array.from(choiceGroup?.querySelectorAll<HTMLInputElement>('input[type="radio"]') ?? []).map((r) => r.name),
    );
    expect(radioNames.size).toBe(1);
    // Billing is its own section ahead of payment: nothing address-related sits between the card form and Pay.
    expect(el.textContent).not.toContain("Use shipping address as billing address");
    expect(el.querySelector("merchello-address-form")).toBeNull();

    // The pay button lives in the form flow at every breakpoint (type=submit, full-width CTA).
    const payButton = el.querySelector<HTMLButtonElement>("button.checkout-button-cta");
    expect(payButton?.type).toBe("submit");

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
    payload.state.basket.lineItems[0].autoAddedForProductName = "Camera";

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const summaryEl = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summaryEl.engine = engine;
    document.body.appendChild(summaryEl);
    await summaryEl.updateComplete;

    expect(summaryEl.textContent).toContain("-$5.00");
    expect(summaryEl.textContent).toContain("Optional add-on");
    expect(summaryEl.textContent).toContain("1 added automatically with Camera");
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
    expect(leftColumn?.classList.contains("pb-12")).toBe(true);
    // No fixed mobile action bar: the form column needs no reserved dead space beneath it.
    expect(leftColumn?.classList.contains("pb-32")).toBe(false);
    expect(el.querySelector(".checkout-sticky-actions")).toBeNull();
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

  it("keeps the payment form host a positioned flex item and wraps any mounted provider form in the panel", async () => {
    const engine = new CheckoutEngine(
      makePayload({ isLoggedIn: false, savedPaymentMethods: [] }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const container = el.querySelector<HTMLElement>("#payment-form-container");
    expect(container).not.toBeNull();
    // `display: contents` would drop the CSS order and let SDK hosts jump under the first method row
    expect(container?.classList.contains("contents")).toBe(false);
    expect(container?.style.order).toBe("1");

    // A provider form that is still mounted (session being refreshed) must stay inside the panel
    el.querySelector<HTMLElement>("#hosted-fields-container")?.appendChild(document.createElement("iframe"));
    el.requestUpdate();
    await el.updateComplete;
    const refreshed = el.querySelector<HTMLElement>("#payment-form-container");
    expect(refreshed?.classList.contains("checkout-choice-panel")).toBe(true);
    expect(refreshed?.classList.contains("checkout-choice-panel-idle")).toBe(false);
    expect(refreshed?.style.order).toBe("1");
  });

  it("asks for the billing address before payment: a toggle for delivered orders, the full form for digital-only", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const billing = document.createElement("merchello-billing-section") as MerchelloBillingSectionElement;
    billing.engine = engine;
    document.body.appendChild(billing);
    await billing.updateComplete;

    expect(billing.querySelector("h2")?.textContent?.trim()).toBe("Billing address");
    const toggle = billing.querySelector<HTMLInputElement>('input[type="checkbox"]');
    expect(toggle?.checked).toBe(true);
    expect(toggle?.getAttribute("aria-expanded")).toBe("false");
    expect(billing.querySelector("merchello-address-form")).toBeNull();

    vi.spyOn(CheckoutApiClient.prototype, "captureAddress").mockResolvedValue({ success: true });
    engine.setBillingSameAsShipping(false);
    billing.requestUpdate();
    await billing.updateComplete;
    expect(billing.querySelector<HTMLInputElement>('input[type="checkbox"]')?.getAttribute("aria-expanded")).toBe("true");
    expect(billing.querySelector("#checkout-billing-address-panel merchello-address-form")).not.toBeNull();
    billing.remove();

    // Digital-only: no delivery address exists, so the billing form is always shown and has no toggle
    const digitalEngine = new CheckoutEngine(
      makePayload({ hasDigitalProducts: true, requiresShipping: false, isDigitalOnly: true, shippingGroups: [] }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    vi.spyOn(digitalEngine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const digitalBilling = document.createElement("merchello-billing-section") as MerchelloBillingSectionElement;
    digitalBilling.engine = digitalEngine;
    document.body.appendChild(digitalBilling);
    await digitalBilling.updateComplete;
    expect(digitalBilling.querySelector('input[type="checkbox"]')).toBeNull();
    expect(digitalBilling.querySelector("merchello-address-form")).not.toBeNull();
  });

  it("orders the sections by what depends on what: addresses first, then payment", async () => {
    const order = (root: HTMLElement): string[] =>
      Array.from(
        root.querySelectorAll(
          "merchello-contact-section, #checkout-delivery-heading, merchello-shipping-section, merchello-billing-section, merchello-payment-section",
        ),
      ).map((node) => (node.id === "checkout-delivery-heading" ? "delivery" : node.tagName.toLowerCase().replace("merchello-", "")));

    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;
    expect(order(el)).toEqual(["contact-section", "delivery", "shipping-section", "billing-section", "payment-section"]);
    el.remove();

    const digitalEngine = new CheckoutEngine(
      makePayload({ hasDigitalProducts: true, requiresShipping: false, isDigitalOnly: true, shippingGroups: [] }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    vi.spyOn(digitalEngine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const digitalEl = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    digitalEl.engine = digitalEngine;
    document.body.appendChild(digitalEl);
    await digitalEl.updateComplete;
    expect(order(digitalEl)).toEqual(["contact-section", "billing-section", "shipping-section", "payment-section"]);
  });

  it("states a lone shipping method instead of offering it as a radio, and keeps radios when there is a choice", async () => {
    const engine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-shipping-section") as MerchelloShippingSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const loneGroup = el.querySelector<HTMLElement>(".checkout-choice-group");
    expect(loneGroup?.getAttribute("role")).toBe("group");
    expect(loneGroup?.querySelector('input[type="radio"]')).toBeNull();
    const loneRow = loneGroup?.querySelector<HTMLElement>(".checkout-choice");
    expect(loneRow?.tagName).toBe("DIV");
    expect(loneRow?.classList.contains("checkout-choice--static")).toBe(true);
    expect(loneRow?.classList.contains("checkout-choice--selected")).toBe(false);
    expect(loneRow?.textContent).toContain("Scheduled Courier");
    expect(loneRow?.textContent).toContain("$5.00");
    // Its delivery date panel still hangs beneath the stated method
    expect(loneGroup?.querySelector("input[type='date']")).not.toBeNull();

    const base = makePayload().state.shippingGroups[0];
    const twoOptionEngine = new CheckoutEngine(
      makePayload({
        shippingGroups: [
          {
            ...base,
            shippingOptions: [
              ...base.shippingOptions,
              { ...base.shippingOptions[0], id: "opt-2", name: "Express", selectionKey: "so:opt-2", cost: 9, formattedCost: "$9.00" },
            ],
          },
        ],
      }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    el.engine = twoOptionEngine;
    await el.updateComplete;
    const choiceGroup = el.querySelector<HTMLElement>(".checkout-choice-group");
    expect(choiceGroup?.getAttribute("role")).toBe("radiogroup");
    expect(choiceGroup?.querySelectorAll('input[type="radio"]').length).toBe(2);
    expect(choiceGroup?.querySelector(".checkout-choice--static")).toBeNull();
    expect(choiceGroup?.querySelector(".checkout-choice--selected")?.textContent).toContain("Scheduled Courier");

    // A lone method that is not the active selection stays a radio so it can always be chosen
    const unselectedEngine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    (unselectedEngine as unknown as { _patch(patch: Record<string, unknown>): void })._patch({ shippingSelections: {} });
    el.engine = unselectedEngine;
    await el.updateComplete;
    expect(unselectedEngine.allShippingSelected).toBe(false);
    expect(el.querySelectorAll('.checkout-choice-group input[type="radio"]').length).toBe(1);
    expect(el.querySelector(".checkout-choice--static")).toBeNull();
  });

  it.each([
    [{ isShippingError: true }, "cannot be shipped to your selected address", "ship"],
    [{ isStockError: true }, "out of stock or unavailable", "ship"],
    [{ isShippingError: true }, "cannot be picked up at this location", "pickup"],
    [null, "Complete your contact email and", "ship"],
  ])("the payment box says why its form is not there yet (%o)", async (problem, expected, fulfillmentMode) => {
    const payload = makePayload({ isLoggedIn: false, savedPaymentMethods: [], fulfillmentMode: fulfillmentMode as "ship" | "pickup" });
    if (problem) {
      payload.state.basket.errors = [{ message: "Rug", isShippingError: false, isStockError: false, ...problem }];
    } else {
      payload.state.email = "";
    }
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.querySelector("[data-payment-details-prompt]")?.textContent).toContain(expected);
  });

  it("states a lone payment method instead of offering it as a radio, with its form panel still attached", async () => {
    const engine = new CheckoutEngine(
      makePayload({ isLoggedIn: false, savedPaymentMethods: [] }),
      new CheckoutApiClient(),
      new PaymentHost(),
    );
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const group = el.querySelector<HTMLElement>(".checkout-choice-group");
    expect(group?.getAttribute("role")).toBe("group");
    expect(group?.querySelector('input[type="radio"]')).toBeNull();
    const row = group?.querySelector<HTMLElement>(".checkout-choice");
    expect(row?.tagName).toBe("DIV");
    expect(row?.classList.contains("checkout-choice--static")).toBe(true);
    expect(row?.classList.contains("checkout-choice--selected")).toBe(false);
    expect(row?.textContent).toContain("Credit Card");
    expect(row?.style.order).toBe("0");
    expect(group?.querySelector<HTMLElement>("#payment-form-container")?.style.order).toBe("1");

    // Saved card + standard method = a real choice: both stay radios in one group
    const choiceEngine = new CheckoutEngine(makePayload(), new CheckoutApiClient(), new PaymentHost());
    vi.spyOn(choiceEngine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    el.engine = choiceEngine;
    await el.updateComplete;
    const choiceGroup = el.querySelector<HTMLElement>(".checkout-choice-group");
    expect(choiceGroup?.getAttribute("role")).toBe("radiogroup");
    expect(choiceGroup?.querySelectorAll('input[type="radio"]').length).toBe(2);
    expect(choiceGroup?.querySelector(".checkout-choice--static")).toBeNull();
  });

  it("offers a retry and hides the save-card option when the provider form failed to load", async () => {
    const engine = new CheckoutEngine(makePayload({ savedPaymentMethods: [] }), new CheckoutApiClient(), new PaymentHost());
    const initialize = vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    vi.spyOn(engine, "canInitializePaymentForm").mockReturnValue(true);
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    (engine as unknown as { _patch(patch: Record<string, unknown>): void })._patch({
      paymentError: "Payment provider 'stripe' is not available.",
      paymentSession: null,
      isPaymentFormInitializing: false,
    });
    el.requestUpdate();
    await el.updateComplete;

    expect(el.textContent).toContain("Payment provider 'stripe' is not available.");
    // No card form on screen, so nothing to save and no empty panel under the method
    expect(el.textContent).not.toContain("Save payment method");
    expect(el.querySelector("#payment-form-container")?.classList.contains("checkout-choice-panel-idle")).toBe(true);

    const retry = Array.from(el.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Try again");
    expect(retry).not.toBeUndefined();
    initialize.mockClear();
    retry?.click();
    expect(initialize).toHaveBeenCalledTimes(1);
  });

  it("keeps focus in the payment section when the account step gives way to the card form", async () => {
    const engine = new CheckoutEngine(makePayload({ savedPaymentMethods: [] }), new CheckoutApiClient(), new PaymentHost());
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    const canInitialize = vi.spyOn(engine, "canInitializePaymentForm").mockReturnValue(false);
    const waitingForAccount = vi.spyOn(engine, "isPaymentFormWaitingForAccount", "get").mockReturnValue(true);
    const el = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const accountButton = el.querySelector<HTMLButtonElement>("[data-payment-account-continue]");
    expect(accountButton?.type).toBe("submit");
    expect(el.textContent).toContain("This order needs an account.");
    accountButton?.focus();
    expect(document.activeElement).toBe(accountButton);

    // Account created: the prompt is replaced by the provider form
    waitingForAccount.mockReturnValue(false);
    canInitialize.mockReturnValue(true);
    el.requestUpdate();
    await el.updateComplete;

    expect(el.querySelector("[data-payment-account-continue]")).toBeNull();
    expect(document.activeElement).not.toBe(document.body);
    expect(el.contains(document.activeElement)).toBe(true);
  });

  it("renders a single visible Stripe express wrapper at full width with aligned skeleton and maxColumns=3 in Auto mode", async () => {
    const createElementMock = vi.fn(() => ({
      on: vi.fn(),
      mount: vi.fn(),
      update: vi.fn(),
      destroy: vi.fn(),
    }));
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: createElementMock,
        })),
      })),
    );
    let releaseRender!: () => void;
    const renderGate = new Promise<void>((resolve) => {
      releaseRender = resolve;
    });
    const gatedStripeAdapter: typeof stripeExpressAdapter = {
      ...stripeExpressAdapter,
      async render(wrapper, method, config, host) {
        await renderGate;
        await stripeExpressAdapter.render(wrapper, method, config, host);
      },
    };
    window.MerchelloExpressAdapters = {
      stripe: gatedStripeAdapter,
      "stripe:applepay": gatedStripeAdapter,
      "stripe:googlepay": gatedStripeAdapter,
      "stripe:link": gatedStripeAdapter,
    };

    const payload = makePayload({
      expressConfig: {
        currency: "USD",
        amount: 50,
        subTotal: 45,
        shipping: 5,
        tax: 0,
        decimalPlaces: 2,
        countryCode: "US",
        layout: "Auto",
        methods: [
          {
            providerAlias: "stripe",
            methodAlias: "applepay",
            displayName: "Apple Pay",
            methodType: "ApplePay",
            sdkConfig: { publishableKey: "pk_test_sole_auto" },
          },
          {
            providerAlias: "stripe",
            methodAlias: "googlepay",
            displayName: "Google Pay",
            methodType: "GooglePay",
            sdkConfig: { publishableKey: "pk_test_sole_auto" },
          },
          {
            providerAlias: "stripe",
            methodAlias: "link",
            displayName: "Link",
            methodType: "Link",
            sdkConfig: { publishableKey: "pk_test_sole_auto" },
          },
        ],
      },
    });
    payload.orderTerms = { showCheckbox: false, checkboxText: "", checkboxRequired: false };

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    // While Stripe consolidates 3 methods into 1 wrapper, the skeleton uses 1 full-width bar (no 2-column grid).
    const skeleton = el.querySelector<HTMLElement>("[data-express-skeleton]");
    expect(skeleton).not.toBeNull();
    expect(skeleton!.classList.contains("grid-cols-1")).toBe(true);
    expect(skeleton!.classList.contains("sm:grid-cols-2")).toBe(false);
    expect(skeleton!.querySelectorAll(".checkout-skeleton").length).toBe(1);

    releaseRender();
    await vi.waitFor(() => {
      expect(el.querySelector("[data-express-skeleton]")).toBeNull();
    });
    await el.updateComplete;

    const section = el.querySelector("section");
    expect(section?.classList.contains("hidden")).toBe(false);

    const container = el.querySelector<HTMLElement>("#express-buttons-container");
    expect(container?.classList.contains("grid-cols-1")).toBe(true);
    expect(container?.classList.contains("sm:grid-cols-2")).toBe(false);
    expect(container?.dataset.visibleCount).toBe("1");

    const wrappers = Array.from(container?.querySelectorAll<HTMLElement>(".express-button-wrapper") ?? []);
    expect(wrappers.length).toBe(3);
    expect(wrappers[0].style.display).not.toBe("none");
    expect(wrappers[1].style.display).toBe("none");
    expect(wrappers[2].style.display).toBe("none");

    expect(createElementMock).toHaveBeenCalledWith(
      "expressCheckout",
      expect.objectContaining({
        layout: expect.objectContaining({ maxColumns: 3 }),
      }),
    );

    await stripeExpressAdapter.teardownAll?.();
  });

  it("collapses from 2 columns to full width on async hide (updating Stripe maxColumns) and hides section at 0 visible wrappers", async () => {
    const stripeHandlers: Record<string, (evt: Record<string, unknown>) => void> = {};
    const stripeElementUpdate = vi.fn();
    const createElementMock = vi.fn(() => ({
      on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
        stripeHandlers[name] = fn;
      },
      mount: vi.fn(),
      update: stripeElementUpdate,
      destroy: vi.fn(),
    }));
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: createElementMock,
        })),
      })),
    );

    let paypalWrapperRef: HTMLElement | null = null;
    window.MerchelloExpressAdapters = {
      stripe: stripeExpressAdapter,
      "stripe:applepay": stripeExpressAdapter,
      "paypal:paypal": {
        render: vi.fn((wrapper: HTMLElement) => {
          paypalWrapperRef = wrapper;
          const btn = document.createElement("button");
          btn.textContent = "PayPal";
          wrapper.appendChild(btn);
        }),
      },
    };

    const payload = makePayload({
      expressConfig: {
        currency: "USD",
        amount: 50,
        subTotal: 45,
        shipping: 5,
        tax: 0,
        decimalPlaces: 2,
        countryCode: "US",
        layout: "Auto",
        methods: [
          {
            providerAlias: "stripe",
            methodAlias: "applepay",
            displayName: "Apple Pay",
            methodType: "ApplePay",
            sdkConfig: { publishableKey: "pk_test_async_hide" },
          },
          {
            providerAlias: "paypal",
            methodAlias: "paypal",
            displayName: "PayPal",
            methodType: "PayPal",
            sdkConfig: {},
          },
        ],
      },
    });
    payload.orderTerms = { showCheckbox: false, checkboxText: "", checkboxRequired: false };

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);

    await vi.waitFor(() => {
      expect(el.querySelector("#express-buttons-container")?.getAttribute("data-visible-count")).toBe("2");
    });
    await el.updateComplete;

    const container = el.querySelector<HTMLElement>("#express-buttons-container")!;
    expect(container.classList.contains("sm:grid-cols-2")).toBe(true);
    // Sharing the row with PayPal keeps Stripe at maxColumns: 1 initially
    expect(createElementMock).toHaveBeenCalledWith(
      "expressCheckout",
      expect.objectContaining({
        layout: expect.objectContaining({ maxColumns: 1 }),
      }),
    );

    // Async hide of PayPal reduces 2 visible wrappers -> 1 full-width Stripe wrapper and expands Stripe maxColumns
    paypalWrapperRef!.style.display = "none";
    await vi.waitFor(() => {
      expect(container.dataset.visibleCount).toBe("1");
    });
    await el.updateComplete;

    expect(container.classList.contains("sm:grid-cols-2")).toBe(false);
    expect(el.querySelector("section")?.classList.contains("hidden")).toBe(false);
    expect(stripeElementUpdate).toHaveBeenCalledWith({
      layout: { maxColumns: 3, maxRows: 6, overflow: "auto" },
    });

    // Stripe async `ready` with no eligible wallets reduces 1 -> 0 and hides the entire section including OR divider
    stripeHandlers["ready"]?.({ availablePaymentMethods: undefined });
    await vi.waitFor(() => {
      expect(container.dataset.visibleCount).toBe("0");
    });
    await el.updateComplete;

    expect(el.querySelector("section")?.classList.contains("hidden")).toBe(true);

    await stripeExpressAdapter.teardownAll?.();
  });

  it("supports Auto, SingleColumn, and TwoColumns express checkout layouts and Stripe maxColumns selection", async () => {
    const mountSimpleButton = vi.fn((wrapper: HTMLElement) => {
      const btn = document.createElement("button");
      btn.textContent = "Wallet";
      wrapper.appendChild(btn);
    });

    const threeMethods = [
      { providerAlias: "paypal", methodAlias: "paypal", displayName: "PayPal", methodType: "PayPal", sdkConfig: {} },
      { providerAlias: "paypal", methodAlias: "paylater", displayName: "Pay Later", methodType: "PayPal", sdkConfig: {} },
      { providerAlias: "braintree", methodAlias: "venmo", displayName: "Venmo", methodType: "Venmo", sdkConfig: {} },
    ];

    const mountWithLayout = async (layout: "Auto" | "SingleColumn" | "TwoColumns"): Promise<MerchelloExpressCheckoutElement> => {
      window.MerchelloExpressAdapters = {
        "paypal:paypal": { render: mountSimpleButton },
        "paypal:paylater": { render: mountSimpleButton },
        "braintree:venmo": { render: mountSimpleButton },
      };
      const payload = makePayload({
        expressConfig: {
          currency: "USD",
          amount: 50,
          subTotal: 45,
          shipping: 5,
          tax: 0,
          decimalPlaces: 2,
          countryCode: "US",
          layout,
          methods: threeMethods,
        },
      });
      payload.orderTerms = { showCheckbox: false, checkboxText: "", checkboxRequired: false };
      const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
      const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
      el.engine = engine;
      document.body.appendChild(el);
      await vi.waitFor(() => {
        expect(el.querySelector("#express-buttons-container")?.getAttribute("data-visible-count")).toBe("3");
      });
      await el.updateComplete;
      return el;
    };

    // 1. Auto with 3 visible wrappers: 2-column grid + odd 3rd wrapper spans full width (no half-width orphan)
    const autoEl = await mountWithLayout("Auto");
    const autoContainer = autoEl.querySelector<HTMLElement>("#express-buttons-container")!;
    const autoWrappers = Array.from(autoContainer.querySelectorAll<HTMLElement>(".express-button-wrapper"));
    expect(autoContainer.classList.contains("sm:grid-cols-2")).toBe(true);
    expect(autoWrappers[0].classList.contains("sm:col-span-2")).toBe(false);
    expect(autoWrappers[1].classList.contains("sm:col-span-2")).toBe(false);
    expect(autoWrappers[2].classList.contains("sm:col-span-2")).toBe(true);

    // Hiding wrapper 2 (3 -> 2) removes sm:col-span-2 from wrapper 3
    autoWrappers[1].style.display = "none";
    await vi.waitFor(() => expect(autoContainer.dataset.visibleCount).toBe("2"));
    expect(autoWrappers[2].classList.contains("sm:col-span-2")).toBe(false);
    expect(autoContainer.classList.contains("sm:grid-cols-2")).toBe(true);
    autoEl.remove();

    // 2. SingleColumn with 3 visible wrappers: always single full-width column
    const singleEl = await mountWithLayout("SingleColumn");
    const singleContainer = singleEl.querySelector<HTMLElement>("#express-buttons-container")!;
    expect(singleContainer.classList.contains("grid-cols-1")).toBe(true);
    expect(singleContainer.classList.contains("sm:grid-cols-2")).toBe(false);
    expect(window.MerchelloExpressConfig?.layout).toBe("SingleColumn");
    singleEl.remove();

    // 3. TwoColumns with 3 visible wrappers: strict 2-column grid, still collapsing to 1 column if reduced to 1 wrapper
    const twoColEl = await mountWithLayout("TwoColumns");
    const twoColContainer = twoColEl.querySelector<HTMLElement>("#express-buttons-container")!;
    const twoColWrappers = Array.from(twoColContainer.querySelectorAll<HTMLElement>(".express-button-wrapper"));
    expect(twoColContainer.classList.contains("sm:grid-cols-2")).toBe(true);
    expect(twoColWrappers[2].classList.contains("sm:col-span-2")).toBe(false);

    twoColWrappers[0].style.display = "none";
    twoColWrappers[1].style.display = "none";
    await vi.waitFor(() => expect(twoColContainer.dataset.visibleCount).toBe("1"));
    await twoColEl.updateComplete;
    expect(twoColContainer.classList.contains("sm:grid-cols-2")).toBe(false);
    twoColEl.remove();

    // 4. Stripe adapter maxColumns matrix: SingleColumn=1, TwoColumns(sole)=2, Auto(sole)=3, multi-provider=1
    const createMock = vi.fn((_type: string, _options?: Record<string, unknown>) => ({
      on: vi.fn(),
      mount: vi.fn(),
      update: vi.fn(),
      destroy: vi.fn(),
    }));
    vi.stubGlobal("Stripe", vi.fn(() => ({ elements: vi.fn(() => ({ create: createMock })) })));

    const stripeMethod = {
      providerAlias: "stripe",
      methodAlias: "applepay",
      displayName: "Apple Pay",
      methodType: "ApplePay",
      sdkConfig: { publishableKey: "pk_test_matrix" },
    };
    const baseCfg: ExpressCheckoutConfigDto = {
      methods: [stripeMethod],
      amount: 50,
      subTotal: 50,
      shipping: 0,
      tax: 0,
      currency: "USD",
      country: "US",
      decimalPlaces: 2,
    };

    const runStripeRender = async (cfg: ExpressCheckoutConfigDto): Promise<number> => {
      createMock.mockClear();
      const host = document.createElement("div");
      document.body.appendChild(host);
      await stripeExpressAdapter.render(host, stripeMethod, cfg);
      const createdOptions = (createMock.mock.calls[0]?.[1] ?? {}) as { layout?: { maxColumns?: number } };
      await stripeExpressAdapter.teardownAll?.();
      host.remove();
      return createdOptions.layout?.maxColumns ?? -1;
    };

    expect(await runStripeRender({ ...baseCfg, layout: "SingleColumn" })).toBe(1);
    expect(await runStripeRender({ ...baseCfg, layout: "TwoColumns" })).toBe(2);
    expect(await runStripeRender({ ...baseCfg, layout: "Auto" })).toBe(3);
    expect(
      await runStripeRender({
        ...baseCfg,
        layout: "TwoColumns",
        methods: [stripeMethod, threeMethods[0]],
      }),
    ).toBe(1);
  });

  it("hides the Express checkout heading visually with sr-only while keeping section aria-labelledby valid", async () => {
    window.MerchelloExpressAdapters = {
      "paypal:paypal": {
        render: (wrapper: HTMLElement) => {
          const btn = document.createElement("button");
          btn.textContent = "PayPal";
          wrapper.appendChild(btn);
        },
      },
    };
    const payload = makePayload({
      expressConfig: {
        currency: "GBP",
        amount: 40,
        subTotal: 35,
        shipping: 5,
        tax: 0,
        decimalPlaces: 2,
        countryCode: "GB",
        layout: "Auto",
        methods: [
          {
            providerAlias: "paypal",
            methodAlias: "paypal",
            displayName: "PayPal",
            methodType: "paypal",
            sdkConfig: {},
          },
        ],
      },
    });
    payload.orderTerms = { showCheckbox: false, checkboxText: "", checkboxRequired: false };

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);

    await vi.waitFor(() => {
      expect(el.querySelector("#express-buttons-container")?.getAttribute("data-visible-count")).toBe("1");
    });
    await el.updateComplete;

    const section = el.querySelector<HTMLElement>("section");
    const heading = el.querySelector<HTMLElement>("#checkout-express-heading");
    expect(section?.getAttribute("aria-labelledby")).toBe("checkout-express-heading");
    expect(heading).not.toBeNull();
    expect(heading?.classList.contains("sr-only")).toBe(true);
    engine.dispose();
  });

  it("hides Stripe Express wrapper on loaderror so PayPal collapses cleanly to full width", async () => {
    const stripeHandlers: Record<string, (evt: Record<string, unknown>) => void> = {};
    vi.stubGlobal(
      "Stripe",
      vi.fn(() => ({
        elements: vi.fn(() => ({
          create: vi.fn(() => ({
            on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
              stripeHandlers[name] = fn;
            },
            mount: vi.fn(),
            update: vi.fn(),
            destroy: vi.fn(),
          })),
        })),
      })),
    );

    window.MerchelloExpressAdapters = {
      stripe: stripeExpressAdapter,
      "stripe:applepay": stripeExpressAdapter,
      "paypal:paypal": {
        render: (wrapper: HTMLElement) => {
          const btn = document.createElement("button");
          btn.textContent = "PayPal";
          wrapper.appendChild(btn);
        },
      },
    };

    const payload = makePayload({
      expressConfig: {
        currency: "GBP",
        amount: 40,
        subTotal: 35,
        shipping: 5,
        tax: 0,
        decimalPlaces: 2,
        countryCode: "GB",
        layout: "Auto",
        methods: [
          {
            providerAlias: "stripe",
            methodAlias: "applepay",
            displayName: "Apple Pay",
            methodType: "apple-pay",
            sdkConfig: { publishableKey: "pk_test_loaderror" },
          },
          {
            providerAlias: "paypal",
            methodAlias: "paypal",
            displayName: "PayPal",
            methodType: "paypal",
            sdkConfig: {},
          },
        ],
      },
    });
    payload.orderTerms = { showCheckbox: false, checkboxText: "", checkboxRequired: false };

    const engine = new CheckoutEngine(payload, new CheckoutApiClient(), new PaymentHost());
    const el = document.createElement("merchello-express-checkout") as MerchelloExpressCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);

    await vi.waitFor(() => {
      expect(el.querySelector("#express-buttons-container")?.getAttribute("data-visible-count")).toBe("2");
    });

    const container = el.querySelector<HTMLElement>("#express-buttons-container")!;
    expect(container.classList.contains("sm:grid-cols-2")).toBe(true);

    stripeHandlers["loaderror"]?.({ error: { message: "Invalid key" } });
    await vi.waitFor(() => {
      expect(container.dataset.visibleCount).toBe("1");
    });
    await el.updateComplete;

    expect(container.classList.contains("sm:grid-cols-2")).toBe(false);
    expect(el.querySelector<HTMLElement>("#express-stripe-applepay-container")?.style.display).toBe("none");
    await stripeExpressAdapter.teardownAll?.();
    engine.dispose();
  });
});
