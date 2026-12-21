import { afterEach, describe, expect, it, vi } from "vitest";
import "./back-in-stock.element.js";
import "./account-portal.element.js";
import type { MerchelloBackInStockElement } from "./back-in-stock.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";
import { validateVariant } from "@products/utils/validation.js";

describe("Phase 19 — Back-in-Stock Widget, Account Portal Store Credit & Scheduled Sale Validation", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("merchello-back-in-stock renders form when out of stock and submits subscription", async () => {
    const fetchMock = vi.fn().mockImplementation((url: string, init?: RequestInit) => {
      if (url.includes("/back-in-stock/product/prod-1/status")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              productId: "prod-1",
              isWaitlistEnabled: true,
              canSubscribe: true,
              isInStock: false,
            }),
            { status: 200, headers: { "Content-Type": "application/json" } },
          ),
        );
      }
      if (url.endsWith("/back-in-stock/subscribe") && init?.method === "POST") {
        const body = JSON.parse(String(init.body));
        expect(body.productId).toBe("prod-1");
        expect(body.email).toBe("waiter@example.com");
        return Promise.resolve(
          new Response(
            JSON.stringify({
              success: true,
              alreadySubscribed: false,
              isWaitlistEnabled: true,
              message: "You're on the list!",
            }),
            { status: 200, headers: { "Content-Type": "application/json" } },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify({}), { status: 404 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-back-in-stock") as MerchelloBackInStockElement;
    el.productId = "prod-1";
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const input = el.shadowRoot?.querySelector<HTMLInputElement>("input[type='email']");
    expect(input).not.toBeNull();
    input!.value = "waiter@example.com";
    input!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    const form = el.shadowRoot?.querySelector<HTMLFormElement>("form");
    form!.dispatchEvent(new Event("submit", { bubbles: true, cancelable: true }));
    await new Promise((r) => setTimeout(r, 10));
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("You're on the list!");
  });

  it("merchello-back-in-stock hides cleanly when product is in stock", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        new Response(
          JSON.stringify({
            productId: "prod-2",
            isWaitlistEnabled: true,
            canSubscribe: false,
            isInStock: true,
          }),
          { status: 200, headers: { "Content-Type": "application/json" } },
        ),
      ),
    );

    const el = document.createElement("merchello-back-in-stock") as MerchelloBackInStockElement;
    el.productId = "prod-2";
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector("form")).toBeNull();
  });

  it("merchello-account-portal renders Available Store Credit summary grouped by currency", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((url: string) => {
        if (url.endsWith("/profile")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                id: "c-19",
                email: "credit@example.com",
                firstName: "Ada",
                lastName: "Lovelace",
                acceptsMarketing: false,
                dateCreated: "2026-01-01T00:00:00Z",
              }),
              { status: 200 },
            ),
          );
        }
        if (url.endsWith("/gift-cards")) {
          return Promise.resolve(
            new Response(
              JSON.stringify([
                {
                  id: "sc-1",
                  maskedCode: "****-SC01",
                  status: "Active",
                  cardType: "StoreCredit",
                  cardTypeLabel: "Store Credit",
                  isStoreCredit: true,
                  isReloadable: true,
                  currentBalance: 30,
                  formattedBalance: "$30.00",
                  currencyCode: "USD",
                },
                {
                  id: "gc-1",
                  maskedCode: "****-GC01",
                  status: "Active",
                  cardType: "Standard",
                  cardTypeLabel: "Gift Card",
                  isStoreCredit: false,
                  isReloadable: false,
                  currentBalance: 50,
                  formattedBalance: "$50.00",
                  currencyCode: "USD",
                },
              ]),
              { status: 200 },
            ),
          );
        }
        return Promise.resolve(new Response(JSON.stringify({ orders: [], totalOrders: 0, page: 1, pageSize: 25 }), { status: 200 }));
      }),
    );

    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(portal);
    await portal.refresh();
    await portal.updateComplete;

    const giftCardTab = Array.from(portal.shadowRoot?.querySelectorAll("button") ?? []).find((b) =>
      b.textContent?.includes("Gift Cards"),
    );
    expect(giftCardTab).toBeDefined();
    giftCardTab!.click();
    await portal.updateComplete;

    const creditSummary = portal.shadowRoot?.querySelector('[data-testid="account-store-credit-summary"]');
    expect(creditSummary).not.toBeNull();
    expect(creditSummary?.textContent).toContain("Available Store Credit");
    expect(creditSummary?.textContent).toContain("$30.00");
    expect(portal.shadowRoot?.textContent).toContain("Store Credit");
    expect(portal.shadowRoot?.textContent).toContain("Gift Card");
  });

  it("validateVariant enforces scheduled sale end date after start date and previous price > sale price", () => {
    const invalidDates = validateVariant({
      sku: "SALE-1",
      price: 50,
      onSale: true,
      previousPrice: 80,
      saleStartUtc: "2026-12-25T10:00:00.000Z",
      saleEndUtc: "2026-12-24T10:00:00.000Z",
    });
    expect(invalidDates.isValid).toBe(false);
    expect(invalidDates.errors.saleEndUtc).toBeDefined();

    const missingPrev = validateVariant({
      sku: "SALE-2",
      price: 50,
      onSale: true,
      previousPrice: 50,
      saleStartUtc: "2026-12-24T10:00:00.000Z",
    });
    expect(missingPrev.isValid).toBe(false);
    expect(missingPrev.errors.previousPrice).toBeDefined();

    const validScheduled = validateVariant({
      sku: "SALE-3",
      price: 50,
      onSale: true,
      previousPrice: 80,
      saleStartUtc: "2026-12-24T10:00:00.000Z",
      saleEndUtc: "2026-12-26T10:00:00.000Z",
    });
    expect(validScheduled.isValid).toBe(true);
  });
});
