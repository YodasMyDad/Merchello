import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";

const subscription = {
  id: "sub-1",
  planName: "Coffee",
  paymentProviderAlias: "paypal",
  status: "Active",
  statusLabel: "Active",
  billingInterval: "Monthly",
  billingIntervalCount: 1,
  amount: 10,
  currencyCode: "GBP",
  quantity: 2,
  renewalTotal: 24,
  estimatedShippingCost: 4,
  cancelAtPeriodEnd: false,
  isPaused: false,
  capabilities: {
    supportsPause: false,
    supportsQuantityChange: true,
    supportsCustomerPortal: false,
    supportsTrialPeriods: true,
    supportsCancelAtPeriodEnd: false,
  },
};

async function showSubscriptions(row: object): Promise<HTMLElement> {
  vi.stubGlobal(
    "fetch",
    vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      const body = url.endsWith("/profile")
        ? { customerId: "c", email: "ada@example.com", firstName: "Ada", lastName: "L", acceptsMarketing: false }
        : url.endsWith("/subscriptions")
          ? [row]
          : [];
      return Promise.resolve(new Response(JSON.stringify(body), { status: 200 }));
    }),
  );
  const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
  document.body.appendChild(el);
  const findTab = (): HTMLButtonElement | undefined =>
    Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>("[role='tab']") ?? []).find((tab) =>
      tab.textContent?.includes("Subscriptions"),
    );
  await vi.waitFor(() => expect(findTab()).toBeDefined());
  findTab()!.click();
  await vi.waitFor(() => expect(el.shadowRoot?.querySelector("article.card")).toBeTruthy());
  return el;
}

function textOf(el: HTMLElement): string {
  return (el.shadowRoot?.querySelector("article.card")?.textContent ?? "").replace(/\s+/g, " ");
}

describe("account portal: what a renewal charges", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows the full amount with its delivery", async () => {
    const text = textOf(await showSubscriptions(subscription));

    expect(text).toContain("£24.00");
    expect(text).toContain("Includes £4.00 shipping");
  });

  it("says that delivery is free", async () => {
    const text = textOf(
      await showSubscriptions({ ...subscription, renewalTotal: 20, estimatedShippingCost: null, hasFreeRenewalShipping: true }),
    );

    expect(text).toContain("£20.00");
    expect(text).toContain("Free shipping on renewals");
  });

  it("does not present a change as done while it waits for approval", async () => {
    const el = await showSubscriptions({ ...subscription, pendingRenewalTotal: 34 });

    expect(textOf(el)).toContain("£24.00");
    expect(el.shadowRoot?.querySelector("[data-testid='pending-renewal']")?.textContent).toContain("£34.00");
  });
});
