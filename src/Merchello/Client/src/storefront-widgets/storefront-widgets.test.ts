import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import "./mini-cart.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";
import type { MerchelloMiniCartElement } from "./mini-cart.element.js";

describe("Drop-in storefront web components", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("merchello-account-portal renders sign-in prompt when API returns 401", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(new Response(JSON.stringify({ error: "Sign in required." }), { status: 401 })),
    );

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    el.loginUrl = "/sign-in";
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Sign in to view your account");
    const link = el.shadowRoot?.querySelector<HTMLAnchorElement>("a[href='/sign-in']");
    expect(link).not.toBeNull();
  });

  it("merchello-account-portal renders profile & orders for signed-in member", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((url: string) => {
        if (url.endsWith("/profile")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                id: "c-1",
                email: "vip@example.com",
                firstName: "Grace",
                lastName: "Hopper",
                acceptsMarketing: true,
                dateCreated: "2026-01-01T00:00:00Z",
              }),
              { status: 200 },
            ),
          );
        }
        if (url.includes("/orders")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                orders: [
                  {
                    id: "inv-1",
                    invoiceNumber: "INV-1001",
                    dateCreated: "2026-05-01T00:00:00Z",
                    currencyCode: "USD",
                    currencySymbol: "$",
                    total: 99,
                    formattedTotal: "$99.00",
                    paymentStatus: "Paid",
                    fulfillmentStatus: "Fulfilled",
                    itemCount: 2,
                  },
                ],
                totalOrders: 1,
                page: 1,
                pageSize: 25,
              }),
              { status: 200 },
            ),
          );
        }
        return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
      }),
    );

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("vip@example.com");
    expect(text).toContain("INV-1001");
    expect(text).toContain("$99.00");
  });

  it("merchello-mini-cart opens slide-out drawer and displays basket items", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation(() =>
        Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                { id: "li-1", name: "Merino Beanie", quantity: 2, formattedDisplayLineTotal: "$50.00" },
              ],
              itemCount: 2,
              formattedDisplayTotal: "$50.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        ),
      ),
    );

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Your Cart (2)");
    expect(text).toContain("Merino Beanie");
    expect(text).toContain("$50.00");
  });

  it("merchello-account-portal renders Subscriptions tab and displays customer subscriptions", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((input: RequestInfo | URL) => {
        const url = String(input);
        if (url.endsWith("/profile")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                id: "c-1",
                email: "sub@example.com",
                firstName: "Sub",
                lastName: "User",
                acceptsMarketing: false,
                dateCreated: "2026-01-01T00:00:00Z",
              }),
              { status: 200 },
            ),
          );
        }
        if (url.endsWith("/subscriptions")) {
          return Promise.resolve(
            new Response(
              JSON.stringify([
                {
                  id: "sub-1",
                  planName: "Monthly Coffee Box",
                  paymentProviderAlias: "stripe",
                  status: 20,
                  statusLabel: "Active",
                  billingInterval: 30,
                  billingIntervalCount: 1,
                  amount: 29.99,
                  currencyCode: "USD",
                  quantity: 1,
                  cancelAtPeriodEnd: false,
                  isPaused: false,
                },
              ]),
              { status: 200 },
            ),
          );
        }
        if (url.includes("/orders")) {
          return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
        }
        return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
      }),
    );

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const tabs = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []);
    const subTab = tabs.find((b) => b.textContent?.trim() === "Subscriptions") as HTMLButtonElement | undefined;
    expect(subTab).toBeDefined();
    subTab!.click();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Monthly Coffee Box");
    expect(text).toContain("$29.99");
    expect(text).toContain("Pause");
  });

  it("merchello-mini-cart calls POST /basket/update and POST /api/merchello/checkout/discount/apply with same-origin credentials", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "li-1",
                  name: "Variant A",
                  productRootName: "Engraved Tumbler",
                  quantity: 1,
                  customProperties: { Engraving: "L.M." },
                  formattedDisplayLineTotal: "$30.00",
                },
              ],
              itemCount: 1,
              formattedDisplayTotal: "$30.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    expect(el.shadowRoot?.textContent).toContain("Engraved Tumbler");
    expect(el.shadowRoot?.textContent).toContain("Engraving: L.M.");

    const incBtn = el.shadowRoot?.querySelector<HTMLButtonElement>('button[aria-label="Increase quantity"]');
    incBtn?.click();
    await new Promise((r) => setTimeout(r, 0));

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/basket/update",
      expect.objectContaining({
        method: "POST",
        credentials: "same-origin",
        body: JSON.stringify({ lineItemId: "li-1", quantity: 2 }),
      }),
    );

    const promoInput = el.shadowRoot?.querySelector<HTMLInputElement>("form.promo-row input");
    if (promoInput) {
      promoInput.value = "SAVE10";
      promoInput.dispatchEvent(new Event("input"));
    }
    el.shadowRoot?.querySelector<HTMLFormElement>("form.promo-row")?.dispatchEvent(new Event("submit"));
    await new Promise((r) => setTimeout(r, 0));

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/checkout/discount/apply",
      expect.objectContaining({
        method: "POST",
        credentials: "same-origin",
        body: JSON.stringify({ code: "SAVE10" }),
      }),
    );
  });

  it("merchello-mini-cart and merchello-account-portal propagate X-Merchello-Store when store-key is set", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(JSON.stringify({ items: [], itemCount: 0, isEmpty: true }), { status: 200 }),
        );
      }
      return Promise.resolve(new Response(JSON.stringify({ error: "Sign in required." }), { status: 401 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const miniCart = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    miniCart.setAttribute("store-key", "uk");
    document.body.appendChild(miniCart);
    await miniCart.refresh();

    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    portal.setAttribute("store-key", "uk");
    document.body.appendChild(portal);
    await portal.refresh();

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/basket",
      expect.objectContaining({
        headers: expect.objectContaining({ "X-Merchello-Store": "uk" }),
      }),
    );
    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/account/profile",
      expect.objectContaining({
        headers: expect.objectContaining({ "X-Merchello-Store": "uk" }),
      }),
    );
  });
});
