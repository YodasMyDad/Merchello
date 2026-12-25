import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";

function makeProfile() {
  return {
    customerId: "cust-1",
    email: "subscriber@example.com",
    firstName: "Ada",
    lastName: "Lovelace",
    acceptsMarketing: false,
  };
}

describe("Customer Account Portal — Subscriptions tab hardening", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("enforces provider capabilities, renders PayPal approval CTA, supports Resume on scheduled cancel, and expands billing history", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/subscriptions")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "sub-braintree",
                planName: "Coffee Box",
                paymentProviderAlias: "braintree",
                status: "Active",
                statusLabel: "Active",
                billingInterval: "Monthly",
                billingIntervalCount: 3,
                amount: 20,
                currencyCode: "USD",
                quantity: 2,
                cancelAtPeriodEnd: false,
                isPaused: false,
                capabilities: {
                  supportsPause: false,
                  supportsQuantityChange: true,
                  supportsCustomerPortal: false,
                  supportsTrialPeriods: true,
                  supportsCancelAtPeriodEnd: false,
                },
              },
              {
                id: "sub-paypal",
                planName: "Digital Mag",
                paymentProviderAlias: "paypal",
                status: "Unpaid",
                statusLabel: "Unpaid",
                billingInterval: "Monthly",
                billingIntervalCount: 1,
                amount: 12,
                currencyCode: "USD",
                quantity: 1,
                cancelAtPeriodEnd: false,
                isPaused: false,
                approvalRedirectUrl: "https://www.paypal.com/webapps/billing/subscriptions?ba_token=BA-123",
                capabilities: {
                  supportsPause: true,
                  supportsQuantityChange: true,
                  supportsCustomerPortal: false,
                  supportsTrialPeriods: true,
                  supportsCancelAtPeriodEnd: false,
                },
              },
              {
                id: "sub-stripe-scheduled",
                planName: "SaaS Pro",
                paymentProviderAlias: "stripe",
                status: "Active",
                statusLabel: "Active",
                billingInterval: "Yearly",
                billingIntervalCount: 1,
                amount: 100,
                currencyCode: "USD",
                quantity: 1,
                cancelAtPeriodEnd: true,
                isPaused: false,
                capabilities: {
                  supportsPause: true,
                  supportsQuantityChange: true,
                  supportsCustomerPortal: true,
                  supportsTrialPeriods: true,
                  supportsCancelAtPeriodEnd: true,
                },
              },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/subscriptions/sub-braintree") && method === "GET") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "sub-braintree",
              planName: "Coffee Box",
              paymentProviderAlias: "braintree",
              status: "Active",
              billingInterval: "Monthly",
              billingIntervalCount: 3,
              amount: 20,
              currencyCode: "USD",
              quantity: 2,
              cancelAtPeriodEnd: false,
              isPaused: false,
              invoices: [
                {
                  id: "si-1",
                  invoiceId: "inv-1",
                  invoiceNumber: "INV-2026-001",
                  total: 40,
                  currencyCode: "USD",
                  periodStart: "2026-01-01T00:00:00Z",
                  periodEnd: "2026-04-01T00:00:00Z",
                  dateCreated: "2026-01-01T00:00:00Z",
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/subscriptions/sub-braintree/cancel") && method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ id: "sub-braintree", status: "Cancelled" }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const subTab = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Subscriptions",
    ) as HTMLButtonElement;
    expect(subTab).toBeDefined();
    subTab.click();
    await el.updateComplete;

    const cards = Array.from(el.shadowRoot?.querySelectorAll("article.card") ?? []);
    expect(cards).toHaveLength(3);

    // Card 0: Braintree — no Pause, no Manage Billing, shows cadence + total (20 * 2 = $40), immediate cancel prompt
    const btCard = cards[0];
    expect(btCard.textContent).toContain("Every 3 months");
    expect(btCard.textContent).toContain("40.00");
    const btButtons = Array.from(btCard.querySelectorAll("button")).map((b) => b.textContent?.trim());
    expect(btButtons).not.toContain("Pause");
    expect(btButtons).not.toContain("Manage Billing");
    expect(btButtons).toContain("Cancel");

    // Click Cancel on Braintree -> immediate cancellation copy (not "end of billing period")
    const btCancelBtn = Array.from(btCard.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Cancel")!;
    btCancelBtn.click();
    await el.updateComplete;
    expect(btCard.textContent).toContain("Cancel this subscription immediately?");

    // Confirm cancel sends cancelAtPeriodEnd: false for Braintree
    const btConfirmBtn = Array.from(btCard.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Confirm cancel")!;
    btConfirmBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/subscriptions/sub-braintree/cancel",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({ cancelAtPeriodEnd: false }),
      }),
    );

    // Expand billing history on Braintree card
    const historyBtn = Array.from(btCard.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Billing history")!;
    historyBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(btCard.textContent).toContain("INV-2026-001");

    // Card 1: PayPal Unpaid — shows safe HTTPS approval CTA
    const ppCard = cards[1];
    const approvalLink = ppCard.querySelector<HTMLAnchorElement>("a[href*='paypal.com']");
    expect(approvalLink).not.toBeNull();
    expect(approvalLink!.getAttribute("rel")).toContain("noopener");

    // Card 2: Stripe Active with CancelAtPeriodEnd = true — shows Resume button and Manage Billing, hides redundant Cancel
    const stripeCard = cards[2];
    const stripeButtons = Array.from(stripeCard.querySelectorAll("button")).map((b) => b.textContent?.trim());
    expect(stripeButtons).toContain("Resume");
    expect(stripeButtons).toContain("Manage Billing");
    expect(stripeButtons).not.toContain("Cancel");
  });

  it("supports Phase 18 self-service: skip next delivery, update quantity, edit shipping address, and switch saved payment method", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify(makeProfile()), { status: 200 }));
      }
      if (url.endsWith("/addresses")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "addr-1",
                label: "Office",
                name: "Ada Lovelace",
                addressOne: "500 Congress Ave",
                townCity: "Austin",
                regionCode: "TX",
                postalCode: "78701",
                countryCode: "US",
                isDefault: true,
              },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/payment-methods")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "pm-stripe-1",
                providerAlias: "stripe",
                displayLabel: "Visa •••• 4242",
                isExpired: false,
                isDefault: true,
              },
              {
                id: "pm-stripe-2",
                providerAlias: "stripe",
                displayLabel: "Mastercard •••• 5555",
                isExpired: false,
                isDefault: false,
              },
              {
                id: "pm-braintree-1",
                providerAlias: "braintree",
                displayLabel: "Braintree Card",
                isExpired: false,
                isDefault: false,
              },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/subscriptions")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "sub-sns",
                planName: "Roaster's Choice",
                sellingPlanId: "sp-1",
                sellingPlanName: "Monthly (Save 15%)",
                paymentProviderAlias: "stripe",
                savedPaymentMethodId: "pm-stripe-1",
                savedPaymentMethodLabel: "Visa •••• 4242",
                status: "Active",
                statusLabel: "Active",
                billingInterval: "Monthly",
                billingIntervalCount: 1,
                amount: 25.5,
                currencyCode: "USD",
                quantity: 1,
                renewalTotal: 25.5,
                cancelAtPeriodEnd: false,
                isPaused: false,
                shippingAddress: {
                  name: "Ada Lovelace",
                  addressOne: "100 Main St",
                  townCity: "Austin",
                  regionCode: "TX",
                  postalCode: "78701",
                  countryCode: "US",
                },
                estimatedShippingCost: 5,
                capabilities: {
                  supportsPause: true,
                  supportsQuantityChange: true,
                  supportsCustomerPortal: true,
                  supportsTrialPeriods: true,
                  supportsCancelAtPeriodEnd: true,
                  supportsSkipNextBilling: true,
                  supportsPaymentMethodChange: true,
                },
              },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/subscriptions/sub-sns/skip") && method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ id: "sub-sns", skippedBillingCyclesCount: 1 }), { status: 200 }));
      }
      if (url.endsWith("/subscriptions/sub-sns/quantity") && method === "PUT") {
        return Promise.resolve(new Response(JSON.stringify({ id: "sub-sns", quantity: 3 }), { status: 200 }));
      }
      if (url.endsWith("/subscriptions/sub-sns/shipping-address") && method === "PUT") {
        return Promise.resolve(new Response(JSON.stringify({ id: "sub-sns" }), { status: 200 }));
      }
      if (url.endsWith("/subscriptions/sub-sns/payment-method") && method === "PUT") {
        return Promise.resolve(new Response(JSON.stringify({ id: "sub-sns", savedPaymentMethodId: "pm-stripe-2" }), { status: 200 }));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const subTab = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Subscriptions",
    ) as HTMLButtonElement;
    subTab.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const card = el.shadowRoot?.querySelector("article.card")!;
    expect(card.textContent).toContain("Monthly (Save 15%)");
    expect(card.textContent).toContain("Visa •••• 4242");
    expect(card.textContent).toContain("100 Main St");

    // 1. Skip Next Delivery (with confirm prompt)
    const skipBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Skip Next Delivery")!;
    skipBtn.click();
    await el.updateComplete;
    const confirmSkipBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Confirm skip")!;
    confirmSkipBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/subscriptions/sub-sns/skip",
      expect.objectContaining({ method: "POST" }),
    );

    // 2. Update Quantity
    const qtyBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Update Quantity")!;
    qtyBtn.click();
    await el.updateComplete;
    const qtyInput = card.querySelector<HTMLInputElement>("input[type='number']")!;
    qtyInput.value = "3";
    qtyInput.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;
    const saveQtyBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Save")!;
    saveQtyBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/subscriptions/sub-sns/quantity",
      expect.objectContaining({ method: "PUT", body: JSON.stringify({ quantity: 3, confirmedRenewalTotal: 25.5 }) }),
    );

    // 3. Edit Shipping Address
    const addrBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Shipping Address")!;
    addrBtn.click();
    await el.updateComplete;
    const saveAddrBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Save Address")!;
    saveAddrBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/subscriptions/sub-sns/shipping-address",
      expect.objectContaining({ method: "PUT" }),
    );

    // 4. Switch Payment Method — filters out Braintree and submits Stripe card 2
    const pmBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Switch Payment Method")!;
    pmBtn.click();
    await el.updateComplete;
    const pmSelect = card.querySelector<HTMLSelectElement>("select")!;
    const options = Array.from(pmSelect.options).map((o) => o.value);
    expect(options).toContain("pm-stripe-1");
    expect(options).toContain("pm-stripe-2");
    expect(options).not.toContain("pm-braintree-1");
    pmSelect.value = "pm-stripe-2";
    pmSelect.dispatchEvent(new Event("change", { bubbles: true }));
    await el.updateComplete;
    const savePmBtn = Array.from(card.querySelectorAll("button")).find((b) => b.textContent?.trim() === "Save")!;
    savePmBtn.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/subscriptions/sub-sns/payment-method",
      expect.objectContaining({ method: "PUT", body: JSON.stringify({ savedPaymentMethodId: "pm-stripe-2" }) }),
    );
  });
});
