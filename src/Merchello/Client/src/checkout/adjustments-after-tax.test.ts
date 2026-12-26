import { afterEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import type { CheckoutInitialPayload, CheckoutStateDto, PaymentSessionResultDto } from "./types/checkout.types.js";
import shopPayPaymentAdapter from "./adapters/shoppay-payment-adapter.js";
import "./components/merchello-order-summary.js";
import type { MerchelloOrderSummaryElement } from "./components/merchello-order-summary.js";

function makePayload(basketOverrides: Partial<CheckoutStateDto["basket"]> = {}): CheckoutInitialPayload {
  return {
    state: {
      stateVersion: "v1",
      basket: {
        id: "b-adj",
        lineItems: [
          {
            id: "li-1",
            sku: "SKU-1",
            name: "Standard",
            productRootName: "Mug",
            selectedOptions: [],
            quantity: 1,
            unitPrice: 42,
            lineTotal: 42,
            formattedUnitPrice: "£42.00",
            formattedLineTotal: "£42.00",
            displayUnitPrice: 42,
            displayLineTotal: 42,
            formattedDisplayUnitPrice: "£42.00",
            formattedDisplayLineTotal: "£42.00",
            displayUnitPriceWithAddons: 42,
            displayLineTotalWithAddons: 42,
            formattedDisplayUnitPriceWithAddons: "£42.00",
            formattedDisplayLineTotalWithAddons: "£42.00",
            taxRate: 20,
            isTaxable: true,
            lineItemType: 0,
          },
        ],
        subTotal: 42,
        discount: 0,
        adjustedSubTotal: 42,
        tax: 8.4,
        shipping: 0,
        total: 51.24,
        isTaxEstimated: false,
        formattedSubTotal: "£42.00",
        formattedDiscount: "£0.00",
        formattedAdjustedSubTotal: "£42.00",
        formattedTax: "£8.40",
        formattedShipping: "£0.00",
        formattedTotal: "£51.24",
        currency: "GBP",
        currencySymbol: "£",
        displaySubTotal: 42,
        displayDiscount: 0,
        displayTax: 8.4,
        displayShipping: 0,
        displayTotal: 51.24,
        formattedDisplaySubTotal: "£42.00",
        formattedDisplayDiscount: "£0.00",
        formattedDisplayTax: "£8.40",
        formattedDisplayShipping: "£0.00",
        formattedDisplayTotal: "£51.24",
        displayCurrencyCode: "GBP",
        displayCurrencySymbol: "£",
        exchangeRate: 1,
        displayPricesIncTax: true,
        taxInclusiveDisplaySubTotal: 50.4,
        formattedTaxInclusiveDisplaySubTotal: "£50.40",
        taxInclusiveDisplayDiscount: 0,
        formattedTaxInclusiveDisplayDiscount: "£0.00",
        appliedDiscounts: [],
        errors: [],
        isEmpty: false,
        ...basketOverrides,
      },
      shippingGroups: [],
      requiresShipping: false,
      allShippingSelected: true,
      billingAddress: {},
      shippingAddress: {},
      billingSameAsShipping: true,
      paymentMethods: [],
      savedPaymentMethods: [],
      canVaultPaymentMethods: false,
      hasActiveCodeDiscounts: false,
      showGiftCardInput: false,
      appliedGiftCards: [],
      giftCardTotal: 0,
      formattedGiftCardTotal: "£0.00",
      remainingBalanceDue: 51.24,
      formattedRemainingBalanceDue: "£51.24",
      isFullyCoveredByGiftCards: false,
      isLoggedIn: false,
      isDigitalOnly: false,
      requiresAccount: false,
      hasSubscriptionItems: false,
      currencyDecimalPlaces: 2,
      culture: "en-GB",
    } as unknown as CheckoutStateDto,
    strings: {
      "checkout.adjustments": "Adjustments",
    },
    shippingCountries: [{ code: "GB", name: "United Kingdom" }],
    billingCountries: [{ code: "GB", name: "United Kingdom" }],
  } as unknown as CheckoutInitialPayload;
}

describe("checkout order summary after-tax adjustments row", () => {
  afterEach(() => {
    document.body.innerHTML = "";
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("renders the adjustments row when displayAdjustmentsAfterTax is non-zero", async () => {
    const engine = new CheckoutEngine(
      makePayload({
        adjustmentsAfterTax: 0.84,
        formattedAdjustmentsAfterTax: "£0.84",
        displayAdjustmentsAfterTax: 0.84,
        formattedDisplayAdjustmentsAfterTax: "£0.84",
      }),
      new CheckoutApiClient(),
    );

    const summary = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary.engine = engine;
    document.body.appendChild(summary);
    await summary.updateComplete;

    const row = summary.querySelector<HTMLElement>('[data-testid="checkout-adjustments-row"]');
    expect(row).not.toBeNull();
    expect(row?.textContent).toContain("Adjustments");
    expect(row?.textContent).toContain("£0.84");
  });

  it("omits the adjustments row when displayAdjustmentsAfterTax is zero", async () => {
    const engine = new CheckoutEngine(
      makePayload({
        adjustmentsAfterTax: 0,
        displayAdjustmentsAfterTax: 0,
        displayTotal: 50.4,
        formattedDisplayTotal: "£50.40",
      }),
      new CheckoutApiClient(),
    );

    const summary = document.createElement("merchello-order-summary") as MerchelloOrderSummaryElement;
    summary.engine = engine;
    document.body.appendChild(summary);
    await summary.updateComplete;

    expect(summary.querySelector('[data-testid="checkout-adjustments-row"]')).toBeNull();
  });

  it("forwards per-session sourceIdentifier in Shop Pay capture-order formData (S06-05)", async () => {
    const listeners = new Map<string, Array<(event: Record<string, unknown>) => void>>();
    const sessionInstance = {
      addEventListener: vi.fn((name: string, fn: (event: Record<string, unknown>) => void) => {
        const list = listeners.get(name) ?? [];
        list.push(fn);
        listeners.set(name, list);
      }),
      removeEventListener: vi.fn(),
      completeSessionRequest: vi.fn().mockResolvedValue(undefined),
      completePaymentConfirmationRequest: vi.fn().mockResolvedValue(undefined),
      destroy: vi.fn(),
    };
    vi.stubGlobal("ShopPay", {
      PaymentRequest: {
        configure: vi.fn(),
        createSession: vi.fn(() => sessionInstance),
        createButton: vi.fn(() => ({ render: vi.fn().mockResolvedValue(undefined), destroy: vi.fn() })),
      },
    });

    const capturedBodies: Array<Record<string, unknown>> = [];
    vi.stubGlobal(
      "fetch",
      vi.fn(async (_url: string, init?: RequestInit) => {
        if (init?.body && typeof init.body === "string") {
          capturedBodies.push(JSON.parse(init.body) as Record<string, unknown>);
        }
        return {
          ok: true,
          status: 200,
          json: async () => ({ success: true, invoiceId: "11111111-1111-1111-1111-111111111111" }),
        };
      }),
    );

    const session: PaymentSessionResultDto = {
      success: true,
      providerAlias: "shoppay",
      methodAlias: "shoppay",
      invoiceId: "11111111-1111-1111-1111-111111111111",
      sessionId: "sp_tok_abc",
      sdkConfiguration: {
        shopId: 123456,
        clientId: "client-1",
        token: "sp_tok_abc",
        checkoutUrl: "https://shop.app/checkout/sp_tok_abc",
        sourceIdentifier: "11111111-1111-1111-1111-111111111111-a1b2c3d4e5f6",
        amount: 50,
        currency: "GBP",
        locale: "en-GB",
      },
    } as unknown as PaymentSessionResultDto;

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, session);

    for (const fn of listeners.get("paymentconfirmationrequested") ?? []) {
      fn({ token: "sp_tok_abc", paymentMethod: "pm_tok_1" });
    }
    await vi.waitFor(() => expect(capturedBodies.length).toBeGreaterThan(0));

    expect((capturedBodies[0]!.formData as Record<string, unknown>).sourceIdentifier).toBe(
      "11111111-1111-1111-1111-111111111111-a1b2c3d4e5f6",
    );

    await shopPayPaymentAdapter.teardown?.();
  });
});
