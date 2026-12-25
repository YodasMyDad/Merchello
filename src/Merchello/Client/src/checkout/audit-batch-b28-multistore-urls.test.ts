import { afterEach, describe, expect, it, vi } from "vitest";
import {
  buildStripePendingReturnResult,
  resolveAdapterCheckoutPath,
  safeAdapterRedirect,
} from "./adapters/_shared.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload } from "./types/checkout.types.js";
import "./components/merchello-checkout.js";
import type { MerchelloCheckoutElement } from "./components/merchello-checkout.js";

function makeEmptyPayload(storeHomeUrl: string, checkoutBaseUrl: string): CheckoutInitialPayload {
  return {
    storeHomeUrl,
    checkoutBaseUrl,
    billingCountries: [{ code: "DE", name: "Germany" }],
    shippingCountries: [{ code: "DE", name: "Germany" }],
    orderTerms: {
      showCheckbox: false,
      checkboxText: "",
      checkboxRequired: false,
    },
    storeName: "EU Store",
    state: {
      stateVersion: "v1",
      basket: {
        id: "b-empty",
        lineItems: [],
        subTotal: 0,
        discount: 0,
        adjustedSubTotal: 0,
        tax: 0,
        shipping: 0,
        total: 0,
        isTaxEstimated: false,
        formattedSubTotal: "€0.00",
        formattedDiscount: "€0.00",
        formattedAdjustedSubTotal: "€0.00",
        formattedTax: "€0.00",
        formattedShipping: "€0.00",
        formattedTotal: "€0.00",
        currency: "EUR",
        currencySymbol: "€",
        displaySubTotal: 0,
        displayDiscount: 0,
        displayTax: 0,
        displayShipping: 0,
        displayTotal: 0,
        formattedDisplaySubTotal: "€0.00",
        formattedDisplayDiscount: "€0.00",
        formattedDisplayTax: "€0.00",
        formattedDisplayShipping: "€0.00",
        formattedDisplayTotal: "€0.00",
        displayCurrencyCode: "EUR",
        displayCurrencySymbol: "€",
        exchangeRate: 1,
        displayPricesIncTax: false,
        taxInclusiveDisplaySubTotal: 0,
        formattedTaxInclusiveDisplaySubTotal: "€0.00",
        taxInclusiveDisplayDiscount: 0,
        formattedTaxInclusiveDisplayDiscount: "€0.00",
        appliedDiscounts: [],
        errors: [],
        isEmpty: true,
      },
      shippingGroups: [],
      selectedShippingOptions: {},
      selectedDeliveryDates: {},
      shippingSameAsBilling: true,
      email: "",
      acceptsMarketing: false,
      currentStep: "Information",
      hasDigitalProducts: false,
      requiresShipping: false,
      isDigitalOnly: false,
      isLoggedIn: false,
      memberEmail: null,
      hasActiveCodeDiscounts: false,
      billingPhoneRequired: false,
      isSimpleMode: false,
      defaultCountryCode: "DE",
      defaultRegionCode: "",
      currencyDecimalPlaces: 2,
      paymentMethods: [],
      savedPaymentMethods: [],
      canSavePaymentMethods: false,
      upsells: { inline: [], interstitial: [], orderBump: [] },
    },
  };
}

describe("Batch B28 (S06-09): path-prefix multi-store checkout URLs and adapter fallbacks", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    delete window.MerchelloPayment;
    vi.restoreAllMocks();
  });

  it("restores a basket with a POST that carries the CSRF header", async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(JSON.stringify({ success: true }), { status: 200 }));
    vi.stubGlobal("fetch", fetchMock);

    await new CheckoutApiClient().recoverBasket("a token");

    const [url, init] = fetchMock.mock.calls[0] as [string, RequestInit];
    expect(url).toContain("/recover/a%20token");
    expect(init.method).toBe("POST");
    expect(new Headers(init.headers).get("X-Requested-With")).toBeTruthy();
    vi.unstubAllGlobals();
  });

  it("uses storeHomeUrl instead of hardcoded '/' for empty basket Return to store link", async () => {
    const api = new CheckoutApiClient();
    const host = new PaymentHost();
    const payload = makeEmptyPayload("/eu/", "/eu/checkout");
    const engine = new CheckoutEngine(payload, api, host);

    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.engine = engine;
    document.body.appendChild(el);
    await el.updateComplete;

    const returnLink = el.querySelector<HTMLAnchorElement>("a");
    expect(returnLink).not.toBeNull();
    expect(returnLink?.getAttribute("href")).toBe("/eu/");
  });

  it("uses window.MerchelloPayment.storeHomeUrl on boot error instead of hardcoded '/'", async () => {
    window.MerchelloPayment = {
      storeHomeUrl: "/uk/",
      checkoutBaseUrl: "/uk/checkout",
    } as typeof window.MerchelloPayment;

    const el = document.createElement("merchello-checkout") as MerchelloCheckoutElement;
    el.dataScriptId = "non-existent-payload-script-id";
    document.body.appendChild(el);
    await el.updateComplete;

    const returnLink = el.querySelector<HTMLAnchorElement>("a");
    expect(returnLink).not.toBeNull();
    expect(returnLink?.getAttribute("href")).toBe("/uk/");
  });

  it("prefixes adapter checkout fallback URLs and safeAdapterRedirect using checkoutBaseUrl without double prefixing", () => {
    const safeRedirectSpy = vi.fn();
    window.MerchelloPayment = {
      checkoutBaseUrl: "/eu/checkout",
      safeRedirect: safeRedirectSpy,
    } as unknown as typeof window.MerchelloPayment;

    expect(resolveAdapterCheckoutPath("confirmation/inv-1")).toBe("/eu/checkout/confirmation/inv-1");
    expect(resolveAdapterCheckoutPath("/checkout/confirmation/inv-1")).toBe("/eu/checkout/confirmation/inv-1");
    expect(resolveAdapterCheckoutPath("/eu/checkout/confirmation/inv-1")).toBe("/eu/checkout/confirmation/inv-1");

    const pending = buildStripePendingReturnResult("inv-2", "stripe");
    expect(pending.redirectUrl).toBe("/eu/checkout/return?invoiceId=inv-2&provider=stripe");

    safeAdapterRedirect("/checkout/confirmation/inv-3");
    expect(safeRedirectSpy).toHaveBeenCalledWith("/eu/checkout/confirmation/inv-3", { allowExternal: true });

    safeAdapterRedirect("https://checkout.stripe.com/pay/cs_test_123");
    expect(safeRedirectSpy).toHaveBeenCalledWith("https://checkout.stripe.com/pay/cs_test_123", {
      allowExternal: true,
    });
  });
});
