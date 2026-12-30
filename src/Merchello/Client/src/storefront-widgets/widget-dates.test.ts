import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import "./gift-card-balance.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";
import type { MerchelloGiftCardBalanceElement } from "./gift-card-balance.element.js";

const MIDNIGHT_UTC = "2026-12-31T00:00:00Z"; // 19:00 on 30 December in New York
const DAY_IN_NEW_YORK = new Date(2026, 11, 30).toLocaleDateString();
const DAY_OF_THE_SHOP = new Date(2026, 11, 31).toLocaleDateString();

function answer(body: unknown): Promise<Response> {
  return Promise.resolve(new Response(JSON.stringify(body), { status: 200 }));
}

describe("dates in the storefront widgets, seen from New York", () => {
  const timeZone = process.env.TZ;

  beforeEach(() => {
    process.env.TZ = "America/New_York";
  });

  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
    if (timeZone === undefined) {
      delete process.env.TZ;
    } else {
      process.env.TZ = timeZone;
    }
  });

  it("shows when an order was placed in local time, and an expiry or billing date as the day of the shop", async () => {
    vi.stubGlobal("fetch", (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return answer({ customerId: "c", email: "ada@example.com", firstName: "Ada", lastName: "L", acceptsMarketing: false });
      }
      if (url.includes("/orders")) {
        return answer({ orders: [{ id: "o", invoiceNumber: "INV-1", formattedTotal: "$10.00", itemCount: 1, dateCreated: MIDNIGHT_UTC, statusLabel: "Paid" }] });
      }
      if (url.endsWith("/subscriptions")) {
        return answer([
          { id: "s", planName: "Coffee", paymentProviderAlias: "braintree", status: "Active", statusLabel: "Active", billingInterval: "Monthly", billingIntervalCount: 1, amount: 20, currencyCode: "USD", quantity: 1, nextBillingDate: MIDNIGHT_UTC, capabilities: {} },
        ]);
      }
      if (url.endsWith("/gift-cards")) {
        return answer([{ id: "g", maskedCode: "****-1234", currentBalance: 5, initialBalance: 5, currencyCode: "USD", status: "Active", cardType: "GiftCard", expirationDate: MIDNIGHT_UTC }]);
      }
      return answer([]);
    });
    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(portal);
    await portal.refresh();
    await portal.updateComplete;

    const orders = portal.shadowRoot!.textContent!;
    const subscriptions = await openTab(portal, "Subscriptions");
    const giftCards = await openTab(portal, "Gift Card");

    expect(orders).toContain(DAY_IN_NEW_YORK);
    expect(subscriptions).toContain(`Next billing ${DAY_OF_THE_SHOP}`);
    expect(giftCards).toContain(`Expires ${DAY_OF_THE_SHOP}`);
  });

  it("shows the expiry day of a gift card", async () => {
    vi.stubGlobal("fetch", () => answer({ isValid: true, maskedCode: "****-1234", currentBalance: 5, currencyCode: "USD", expirationDate: MIDNIGHT_UTC }));
    const card = document.createElement("merchello-gift-card-balance") as MerchelloGiftCardBalanceElement;
    document.body.appendChild(card);
    await card.updateComplete;
    const code = card.shadowRoot!.querySelector<HTMLInputElement>("#gc-code")!;
    code.value = "ABCD-EFGH-1234";
    code.dispatchEvent(new Event("input"));

    await card.checkBalance();
    await card.updateComplete;

    expect(card.shadowRoot!.textContent).toContain(`Expires ${DAY_OF_THE_SHOP}`);
  });
});

async function openTab(portal: MerchelloAccountPortalElement, name: string): Promise<string> {
  const tab = Array.from(portal.shadowRoot!.querySelectorAll<HTMLButtonElement>("button.tab")).find((button) => button.textContent!.includes(name));
  expect(tab, name).toBeDefined();
  tab!.click();
  await portal.updateComplete;
  return portal.shadowRoot!.textContent!;
}
