import { afterEach, describe, expect, it } from "vitest";
import "@checkout/components/merchello-payment-section.js";
import type { MerchelloPaymentSectionElement } from "@checkout/components/merchello-payment-section.js";
import { CheckoutEngine } from "@checkout/engine/checkout-engine.js";
import type { CheckoutInitialPayload } from "@checkout/types/checkout.types.js";

async function renderPayment(formattedChangedQuoteTax: string | null): Promise<MerchelloPaymentSectionElement> {
  const payload = {
    state: {
      stateVersion: "v1",
      basket: {
        id: "quote-1",
        lineItems: [],
        appliedDiscounts: [],
        errors: [],
        displayTotal: 1190,
        formattedDisplayTotal: "€1,190.00",
        displayCurrencySymbol: "€",
        formattedChangedQuoteTax,
      },
      shippingGroups: [],
      selectedShippingOptions: {},
      selectedDeliveryDates: {},
      currencyDecimalPlaces: 2,
      paymentMethods: [],
      savedPaymentMethods: [],
      upsells: { inline: [], interstitial: [], orderBump: [] },
    },
    shippingCountries: [{ code: "DE", name: "Germany" }],
    billingCountries: [{ code: "DE", name: "Germany" }],
    orderTerms: { showCheckbox: false },
    culture: "de",
    strings: { "checkout.quoteTaxChanged": "Die Steuer beträgt jetzt {0}." },
  } as unknown as CheckoutInitialPayload;
  const section = document.createElement("merchello-payment-section") as MerchelloPaymentSectionElement;
  section.engine = new CheckoutEngine(payload);
  document.body.appendChild(section);
  await section.updateComplete;
  return section;
}

describe("a quote that goes to another country or region", () => {
  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("tells the buyer the new tax beside the payment methods, in their language", async () => {
    const notice = (await renderPayment("€190.00")).querySelector("[data-quote-tax-notice]");

    expect(notice?.getAttribute("role")).toBe("status");
    expect(notice?.textContent).toContain("Die Steuer beträgt jetzt €190.00.");
  });

  it("says nothing while the quoted tax applies", async () => {
    expect((await renderPayment(null)).querySelector("[data-quote-tax-notice]")).toBeNull();
  });
});
