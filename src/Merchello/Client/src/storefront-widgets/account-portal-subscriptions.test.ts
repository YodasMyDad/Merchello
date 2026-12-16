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
});
