import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import "./gift-card-balance.element.js";
import "./mini-cart.element.js";
import { getSafeTrackingUrl, type MerchelloAccountPortalElement } from "./account-portal.element.js";
import type { MerchelloGiftCardBalanceElement } from "./gift-card-balance.element.js";
import type { MerchelloMiniCartElement } from "./mini-cart.element.js";
import { formatCurrencyFallback, formatCustomPropertyValue } from "./widget-utils.js";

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

    const overlay = el.shadowRoot?.querySelector<HTMLElement>(".overlay");
    expect(overlay).not.toBeNull();
    expect(overlay?.getAttribute("popover")).toBe("manual");
  });

  it("merchello-mini-cart promotes drawer overlay into browser top layer when Popover API is available", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation(() =>
        Promise.resolve(new Response(JSON.stringify({ items: [], itemCount: 0, isEmpty: true }), { status: 200 })),
      ),
    );

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    el.open();
    await el.updateComplete;

    const overlay = el.shadowRoot?.querySelector<HTMLElement>(".overlay");
    expect(overlay).not.toBeNull();

    const showPopover = vi.fn();
    const hidePopover = vi.fn();
    let isPopoverOpen = false;
    Object.defineProperty(overlay!, "showPopover", {
      configurable: true,
      value: () => {
        isPopoverOpen = true;
        showPopover();
      },
    });
    Object.defineProperty(overlay!, "hidePopover", {
      configurable: true,
      value: () => {
        isPopoverOpen = false;
        hidePopover();
      },
    });
    const origMatches = overlay!.matches.bind(overlay!);
    Object.defineProperty(overlay!, "matches", {
      configurable: true,
      value: (selector: string) => (selector === ":popover-open" ? isPopoverOpen : origMatches(selector)),
    });

    el.requestUpdate();
    await el.updateComplete;
    expect(showPopover).toHaveBeenCalledTimes(1);

    el.close();
    await el.updateComplete;
    expect(hidePopover).toHaveBeenCalledTimes(1);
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

    const incBtn = el.shadowRoot?.querySelector<HTMLButtonElement>('button[aria-label^="Increase quantity"]');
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

  it("merchello-account-portal omits addressType when editing an address and sends Both (3) on create", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = init?.method ?? "GET";
      if (url.endsWith("/profile")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-1",
              email: "addr@example.com",
              firstName: "Ada",
              lastName: "Lovelace",
              acceptsMarketing: false,
              dateCreated: "2026-01-01T00:00:00Z",
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/addresses") && method === "GET") {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                id: "addr-1",
                label: "Shipping",
                addressType: 2,
                isDefault: true,
                name: "Ada Lovelace",
                addressOne: "123 Ship Ln",
                townCity: "London",
                postalCode: "SW1A 1AA",
                country: "United Kingdom",
                countryCode: "GB",
              },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/addresses/addr-1") && method === "PUT") {
        return Promise.resolve(new Response(JSON.stringify({ id: "addr-1" }), { status: 200 }));
      }
      if (url.endsWith("/addresses") && method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ id: "addr-2" }), { status: 201 }));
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

    const tabs = Array.from(el.shadowRoot?.querySelectorAll("button.tab") ?? []);
    const addrTab = tabs.find((b) => b.textContent?.trim() === "Addresses") as HTMLButtonElement | undefined;
    expect(addrTab).toBeDefined();
    addrTab!.click();
    await el.updateComplete;

    const editBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Edit",
    ) as HTMLButtonElement | undefined;
    expect(editBtn).toBeDefined();
    editBtn!.click();
    await el.updateComplete;

    const editForm = el.shadowRoot?.querySelector<HTMLFormElement>("form.form");
    expect(editForm).not.toBeNull();
    editForm!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const putCall = fetchMock.mock.calls.find(
      ([u, init]) => String(u).endsWith("/addresses/addr-1") && (init as RequestInit | undefined)?.method === "PUT",
    );
    expect(putCall).toBeDefined();
    const putBody = JSON.parse(String((putCall![1] as RequestInit).body)) as Record<string, unknown>;
    expect("addressType" in putBody).toBe(false);
    expect(putBody.addressOne).toBe("123 Ship Ln");

    const addBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "+ Add Address",
    ) as HTMLButtonElement | undefined;
    expect(addBtn).toBeDefined();
    addBtn!.click();
    await el.updateComplete;

    const createForm = el.shadowRoot?.querySelector<HTMLFormElement>("form.form");
    expect(createForm).not.toBeNull();
    createForm!.dispatchEvent(new Event("submit", { cancelable: true }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const postCall = fetchMock.mock.calls.find(
      ([u, init]) => String(u).endsWith("/addresses") && (init as RequestInit | undefined)?.method === "POST",
    );
    expect(postCall).toBeDefined();
    const postBody = JSON.parse(String((postCall![1] as RequestInit).body)) as Record<string, unknown>;
    expect(postBody.addressType).toBe(3);
  });

  it("merchello-account-portal guards reorder against double-clicks and surfaces network errors", async () => {
    let resolveFirstReorder: ((res: Response) => void) | null = null;
    let reorderCallCount = 0;

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-1",
              email: "buyer@example.com",
              acceptsMarketing: false,
              dateCreated: "2026-01-01T00:00:00Z",
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-1/reorder")) {
        reorderCallCount++;
        if (reorderCallCount === 1) {
          return new Promise<Response>((resolve) => {
            resolveFirstReorder = resolve;
          });
        }
        return Promise.reject(new TypeError("Failed to fetch"));
      }
      if (url.includes("/orders")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-1",
                  invoiceNumber: "INV-2001",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 42,
                  formattedTotal: "$42.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Fulfilled",
                  itemCount: 1,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const reorderBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "Reorder",
    ) as HTMLButtonElement | undefined;
    expect(reorderBtn).toBeDefined();

    // Double-click synchronously (before re-render) and while disabled should only issue one POST
    reorderBtn!.click();
    reorderBtn!.click();
    await el.updateComplete;
    expect(reorderBtn!.disabled).toBe(true);
    reorderBtn!.click();
    expect(reorderCallCount).toBe(1);

    resolveFirstReorder!(new Response(JSON.stringify({ success: true, addedItemCount: 1 }), { status: 200 }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(reorderBtn!.disabled).toBe(false);
    expect(el.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("Added 1 item(s)");

    // Network failure should be caught and surfaced via error banner
    reorderBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(reorderCallCount).toBe(2);
    expect(reorderBtn!.disabled).toBe(false);
    expect(el.shadowRoot?.querySelector(".banner.error")?.textContent).toContain("Network error reordering items.");
  });

  it("merchello-account-portal requires inline confirmation before cancelling a subscription", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-1",
              email: "sub@example.com",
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
      if (url.endsWith("/subscriptions/sub-1/cancel")) {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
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
    ) as HTMLButtonElement | undefined;
    subTab!.click();
    await el.updateComplete;

    const findBtn = (label: string): HTMLButtonElement | undefined =>
      Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
        (b) => b.textContent?.trim() === label,
      ) as HTMLButtonElement | undefined;

    // First click opens inline confirmation without hitting the API
    findBtn("Cancel")!.click();
    await el.updateComplete;
    expect(findBtn("Confirm cancel")).toBeDefined();
    expect(findBtn("Keep subscription")).toBeDefined();
    expect(fetchMock.mock.calls.some(([u]) => String(u).includes("/cancel"))).toBe(false);

    // Dismissing keeps the subscription untouched
    findBtn("Keep subscription")!.click();
    await el.updateComplete;
    expect(findBtn("Confirm cancel")).toBeUndefined();
    expect(fetchMock.mock.calls.some(([u]) => String(u).includes("/cancel"))).toBe(false);

    // Confirming submits the cancellation request
    findBtn("Cancel")!.click();
    await el.updateComplete;
    findBtn("Confirm cancel")!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(fetchMock.mock.calls.filter(([u]) => String(u).endsWith("/subscriptions/sub-1/cancel"))).toHaveLength(1);
    expect(el.shadowRoot?.querySelector(".banner.ok")?.textContent).toContain("scheduled to cancel");
  });

  it("merchello-account-portal rejects unsafe trackingUrl schemes and only links http/https URLs", async () => {
    expect(getSafeTrackingUrl("https://track.ups.com/1Z999")).toBe("https://track.ups.com/1Z999");
    expect(getSafeTrackingUrl("http://example.com/track?id=1")).toBe("http://example.com/track?id=1");
    expect(getSafeTrackingUrl("javascript:alert(1)")).toBeNull();
    expect(getSafeTrackingUrl("data:text/html,<script>alert(1)</script>")).toBeNull();
    expect(getSafeTrackingUrl("vbscript:msgbox(1)")).toBeNull();
    expect(getSafeTrackingUrl("not-a-url")).toBeNull();
    expect(getSafeTrackingUrl("")).toBeNull();
    expect(getSafeTrackingUrl(null)).toBeNull();

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-1",
              email: "track@example.com",
              acceptsMarketing: false,
              dateCreated: "2026-01-01T00:00:00Z",
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/orders/inv-9")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "inv-9",
              invoiceNumber: "INV-9001",
              dateCreated: "2026-05-01T00:00:00Z",
              currencyCode: "USD",
              currencySymbol: "$",
              total: 50,
              formattedTotal: "$50.00",
              paymentStatus: "Paid",
              fulfillmentStatus: "Fulfilled",
              itemCount: 1,
              subTotal: 50,
              discount: 0,
              tax: 0,
              shipping: 0,
              lineItems: [{ id: "li-1", name: "Widget", quantity: 1, unitPrice: 50, formattedTotal: "$50.00" }],
              shipments: [
                {
                  id: "s-1",
                  carrier: "UPS",
                  trackingNumber: "SAFE-123",
                  trackingUrl: "https://track.ups.com/SAFE-123",
                  status: "Shipped",
                },
                {
                  id: "s-2",
                  carrier: "BadCarrier",
                  trackingNumber: "XSS-456",
                  trackingUrl: "javascript:alert(1)",
                  status: "Shipped",
                },
                {
                  id: "s-3",
                  carrier: "DataCarrier",
                  trackingNumber: "DATA-789",
                  trackingUrl: "data:text/html,<script>alert(1)</script>",
                  status: "Shipped",
                },
              ],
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
                  id: "inv-9",
                  invoiceNumber: "INV-9001",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 50,
                  formattedTotal: "$50.00",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Fulfilled",
                  itemCount: 1,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const viewDetailsBtn = Array.from(el.shadowRoot?.querySelectorAll("button") ?? []).find(
      (b) => b.textContent?.trim() === "View Details",
    ) as HTMLButtonElement | undefined;
    expect(viewDetailsBtn).toBeDefined();
    viewDetailsBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const anchors = Array.from(el.shadowRoot?.querySelectorAll<HTMLAnchorElement>("ul.list a") ?? []);
    expect(anchors).toHaveLength(1);
    expect(anchors[0].href).toBe("https://track.ups.com/SAFE-123");
    expect(anchors[0].rel).toBe("noopener noreferrer");

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("XSS-456");
    expect(text).toContain("DATA-789");
  });

  it("merchello-mini-cart loads localized Danish strings from /localization?culture=da-DK", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: "da-DK",
              strings: {
                "cart.trigger": "Kurv ({0})",
                "cart.title": "Din kurv",
                "cart.remove": "Fjern",
                "cart.discountCodePlaceholder": "Rabatkode",
                "cart.apply": "Anvend",
                "cart.total": "Total",
                "cart.checkout": "Gå til kassen",
              },
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(
        new Response(
          JSON.stringify({
            items: [{ id: "li-1", name: "Uldhue", quantity: 1, formattedDisplayLineTotal: "199,00 kr." }],
            itemCount: 1,
            formattedDisplayTotal: "199,00 kr.",
            isEmpty: false,
          }),
          { status: 200 },
        ),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    el.setAttribute("culture", "da-DK");
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/localization?culture=da-DK",
      expect.objectContaining({ credentials: "same-origin" }),
    );
    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Kurv (1)");
    expect(text).toContain("Din kurv (1)");
    expect(text).toContain("Fjern");
    expect(text).toContain("Anvend");
    expect(text).toContain("Gå til kassen");
  });

  it("merchello-account-portal loads localized Dutch strings from /localization?culture=nl-NL", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: "nl-NL",
              strings: {
                "account.title": "Mijn account",
                "account.orders": "Bestellingen",
                "account.subscriptions": "Abonnementen",
                "account.addresses": "Adressen",
                "account.profile": "Profiel",
                "account.giftCards": "Cadeaubonnen",
                "account.downloads": "Downloads",
                "account.savedCards": "Opgeslagen kaarten",
                "account.viewDetails": "Details bekijken",
                "account.reorder": "Opnieuw bestellen",
                "account.itemCount": "{0} artikel(en)",
              },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/profile")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-nl",
              email: "klant@voorbeeld.nl",
              acceptsMarketing: false,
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
                  id: "inv-nl-1",
                  invoiceNumber: "INV-NL-1",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "EUR",
                  currencySymbol: "€",
                  total: 49.95,
                  formattedTotal: "€49,95",
                  paymentStatus: "Paid",
                  fulfillmentStatus: "Fulfilled",
                  itemCount: 3,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    el.culture = "nl-NL";
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/localization?culture=nl-NL",
      expect.objectContaining({ credentials: "same-origin" }),
    );
    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Mijn account");
    expect(text).toContain("Bestellingen");
    expect(text).toContain("Abonnementen");
    expect(text).toContain("Adressen");
    expect(text).toContain("Opgeslagen kaarten");
    expect(text).toContain("3 artikel(en)");
    expect(text).toContain("Details bekijken");
    expect(text).toContain("Opnieuw bestellen");
  });

  it("storefront widgets fall back cleanly to English when /localization fails", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.reject(new TypeError("Localization endpoint offline"));
      }
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(JSON.stringify({ items: [], itemCount: 0, isEmpty: true }), { status: 200 }),
        );
      }
      return Promise.resolve(new Response(JSON.stringify({ error: "Sign in required." }), { status: 401 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const miniCart = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    miniCart.culture = "da-DK";
    document.body.appendChild(miniCart);
    miniCart.open();
    await miniCart.refresh();
    await miniCart.updateComplete;

    expect(miniCart.shadowRoot?.textContent).toContain("Your Cart (0)");
    expect(miniCart.shadowRoot?.textContent).toContain("Your cart is empty.");

    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    portal.culture = "nl-NL";
    document.body.appendChild(portal);
    await portal.refresh();
    await portal.updateComplete;

    expect(portal.shadowRoot?.textContent).toContain("Sign in to view your account");
  });

  it("storefront widgets apply dir=\"rtl\" for Arabic and Hebrew cultures", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: url.includes("he") ? "he-IL" : "ar-SA",
              direction: "rtl",
              isRtl: true,
              strings: {
                "cart.title": "سلة التسوق",
                "cart.empty": "سلتك فارغة.",
                "account.signInTitle": "התחבר כדי לצפות בחשבון שלך",
              },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(JSON.stringify({ items: [], itemCount: 0, isEmpty: true }), { status: 200 }),
        );
      }
      return Promise.resolve(new Response(JSON.stringify({ error: "Sign in required." }), { status: 401 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const miniCart = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    miniCart.culture = "ar-SA";
    document.body.appendChild(miniCart);
    miniCart.open();
    await miniCart.refresh();
    await miniCart.updateComplete;

    expect(miniCart.shadowRoot?.querySelector("aside.drawer")?.getAttribute("dir")).toBe("rtl");
    expect(miniCart.shadowRoot?.textContent).toContain("سلة التسوق");

    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    portal.culture = "he-IL";
    document.body.appendChild(portal);
    await portal.refresh();
    await portal.updateComplete;

    expect(portal.shadowRoot?.querySelector(".portal")?.getAttribute("dir")).toBe("rtl");
    expect(portal.shadowRoot?.textContent).toContain("התחבר כדי לצפות בחשבון שלך");
  });

  it("S06-03: merchello-mini-cart formats merchello-upload tokens as clean filenames", async () => {
    expect(formatCustomPropertyValue("merchello-upload:8f2e9c1b:company-logo.png")).toBe("company-logo.png");
    expect(formatCustomPropertyValue("merchello-upload:8f2e9c1b:", "Uploaded file")).toBe("Uploaded file");
    expect(formatCustomPropertyValue("Engraved text")).toBe("Engraved text");

    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((input: RequestInfo | URL) => {
        const url = String(input);
        if (url.endsWith("/basket")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                items: [
                  {
                    id: "li-upload-1",
                    name: "Custom Mug",
                    quantity: 1,
                    formattedDisplayLineTotal: "$25.00",
                    customProperties: {
                      Artwork: "merchello-upload:8f2e9c1b-1234:logo.png",
                      Note: "Gift wrap",
                    },
                  },
                ],
                itemCount: 1,
                formattedDisplayTotal: "$25.00",
                isEmpty: false,
              }),
              { status: 200 },
            ),
          );
        }
        return Promise.resolve(new Response(JSON.stringify({ strings: {} }), { status: 200 }));
      }),
    );

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Artwork: logo.png");
    expect(text).toContain("Note: Gift wrap");
    expect(text).not.toContain("merchello-upload:");
  });

  it("S06-04: formatCurrencyFallback and gift-card-balance forward resolved culture locale", async () => {
    const deFormatted = formatCurrencyFallback(12.5, "EUR", "de-DE");
    const enFormatted = formatCurrencyFallback(12.5, "EUR", "en-US");
    expect(deFormatted).toContain("12,50");
    expect(enFormatted).toContain("12.50");

    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((input: RequestInfo | URL) => {
        const url = String(input);
        if (url.includes("/check-balance")) {
          return Promise.resolve(
            new Response(
              JSON.stringify({
                isValid: true,
                maskedCode: "****-1234",
                currentBalance: 42.5,
                currencyCode: "EUR",
              }),
              { status: 200 },
            ),
          );
        }
        return Promise.resolve(new Response(JSON.stringify({ strings: {} }), { status: 200 }));
      }),
    );

    const card = document.createElement("merchello-gift-card-balance") as MerchelloGiftCardBalanceElement;
    card.culture = "de-DE";
    document.body.appendChild(card);
    await card.updateComplete;

    const input = card.shadowRoot?.querySelector<HTMLInputElement>("#gc-code");
    expect(input).not.toBeNull();
    input!.value = "TEST-1234";
    input!.dispatchEvent(new Event("input"));

    const form = card.shadowRoot?.querySelector<HTMLFormElement>("form");
    await card.checkBalance(new Event("submit"));
    await card.updateComplete;
    expect(form).not.toBeNull();

    const text = card.shadowRoot?.textContent ?? "";
    expect(text).toContain("42,50");
  });
});
