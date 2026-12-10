import { afterEach, describe, expect, it, vi } from "vitest";
import "./widgets.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildSanitizedUpsellStyle,
  resolveProductUrl,
  resolveSafeImageUrl,
} from "./widget-utils.js";
import type { MerchelloAddToCartElement } from "./add-to-cart.element.js";
import type { MerchelloCountrySwitcherElement } from "./country-switcher.element.js";
import type { MerchelloGiftCardBalanceElement } from "./gift-card-balance.element.js";
import type { MerchelloMiniCartElement } from "./mini-cart.element.js";
import type { MerchelloProductAvailabilityElement } from "./product-availability.element.js";
import type { MerchelloProductGridElement } from "./product-grid.element.js";
import type { MerchelloProductSearchElement } from "./product-search.element.js";
import type { MerchelloUpsellsElement } from "./upsells.element.js";

describe("Storefront widgets utilities and extended components", () => {
  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
    delete (window as { merchelloStore?: unknown }).merchelloStore;
  });

  it("widget-utils validates URLs, GUID images, boolean attributes, and upsell styles safely", () => {
    expect(booleanAttrConverter.fromAttribute("")).toBe(true);
    expect(booleanAttrConverter.fromAttribute("true")).toBe(true);
    expect(booleanAttrConverter.fromAttribute("false")).toBe(false);
    expect(booleanAttrConverter.fromAttribute("0")).toBe(false);
    expect(booleanAttrConverter.fromAttribute(null)).toBe(false);

    expect(resolveProductUrl("classic-tee", "")).toBe("/classic-tee");
    expect(resolveProductUrl("classic-tee", "/uk")).toBe("/uk/classic-tee");
    expect(resolveProductUrl("/uk/classic-tee", "/uk")).toBe("/uk/classic-tee");
    expect(resolveProductUrl("javascript:alert(1)", "")).toBeNull();
    expect(resolveProductUrl("//evil.example/x", "")).toBeNull();

    expect(resolveSafeImageUrl("/media/abc/shirt.jpg")).toBe("/media/abc/shirt.jpg");
    expect(resolveSafeImageUrl("https://cdn.example.com/shirt.jpg")).toBe("https://cdn.example.com/shirt.jpg");
    expect(resolveSafeImageUrl("11111111-2222-3333-4444-555555555555")).toBeNull();
    expect(resolveSafeImageUrl("javascript:alert(1)")).toBeNull();

    const safeStyle = buildSanitizedUpsellStyle(
      {
        container: {
          textColor: "#111827",
          backgroundColor: "url(javascript:alert(1))",
          borderColor: "rgb(20, 30, 40)",
          borderWidth: 2,
          borderRadius: 12,
        },
      },
      "container",
    );
    expect(safeStyle).toContain("color: #111827");
    expect(safeStyle).not.toContain("javascript");
    expect(safeStyle).toContain("border-width: 2px");
    expect(safeStyle).toContain("border-radius: 12px");
  });

  it("merchello-add-to-cart posts to /basket/add, propagates store key, and respects open-cart=false", async () => {
    const fetchMock = vi.fn().mockResolvedValue(
      new Response(
        JSON.stringify({
          success: true,
          itemCount: 3,
          formattedDisplayTotal: "$75.00",
        }),
        { status: 200 },
      ),
    );
    vi.stubGlobal("fetch", fetchMock);

    const cartEvents: CustomEvent[] = [];
    const openEvents: CustomEvent[] = [];
    const onCart = (e: Event) => cartEvents.push(e as CustomEvent);
    const onOpen = (e: Event) => openEvents.push(e as CustomEvent);
    window.addEventListener(MERCHELLO_EVENTS.CART_UPDATED, onCart);
    window.addEventListener(MERCHELLO_EVENTS.OPEN_CART, onOpen);

    try {
      const el = document.createElement("merchello-add-to-cart") as MerchelloAddToCartElement;
      el.setAttribute("product-id", "prod-123");
      el.setAttribute("quantity", "2");
      el.setAttribute("open-cart", "false");
      el.setAttribute("store-key", "eu");
      document.body.appendChild(el);
      await el.updateComplete;

      expect(el.openCart).toBe(false);
      const btn = el.shadowRoot?.querySelector<HTMLButtonElement>("button.add-btn");
      expect(btn).not.toBeNull();
      btn!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;

      expect(fetchMock).toHaveBeenCalledWith(
        "/api/merchello/storefront/basket/add",
        expect.objectContaining({
          method: "POST",
          headers: expect.objectContaining({ "X-Merchello-Store": "eu" }),
          body: JSON.stringify({ productId: "prod-123", quantity: 2 }),
        }),
      );
      expect(cartEvents).toHaveLength(1);
      expect(openEvents).toHaveLength(0);
      expect(btn!.textContent?.trim()).toBe("Added!");
    } finally {
      window.removeEventListener(MERCHELLO_EVENTS.CART_UPDATED, onCart);
      window.removeEventListener(MERCHELLO_EVENTS.OPEN_CART, onOpen);
    }
  });

  it("merchello-country-switcher loads countries and broadcasts country/currency change", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/shipping/countries")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              countries: [
                { code: "US", name: "United States" },
                { code: "GB", name: "United Kingdom" },
              ],
              current: { code: "US", name: "United States" },
              currency: { currencyCode: "USD", currencySymbol: "$", decimalPlaces: 2 },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/shipping/country") && init?.method === "POST") {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              countryCode: "GB",
              countryName: "United Kingdom",
              currencyCode: "GBP",
              currencySymbol: "£",
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const countryEvents: CustomEvent[] = [];
    const onCountry = (e: Event) => countryEvents.push(e as CustomEvent);
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, onCountry);

    try {
      const el = document.createElement("merchello-country-switcher") as MerchelloCountrySwitcherElement;
      document.body.appendChild(el);
      await el.refresh();
      await el.updateComplete;

      expect(el.shadowRoot?.textContent).toContain("United States (USD)");

      const ok = await el.selectCountry("GB");
      await el.updateComplete;

      expect(ok).toBe(true);
      expect(el.shadowRoot?.textContent).toContain("United Kingdom (GBP)");
      expect(countryEvents).toHaveLength(1);
      expect(countryEvents[0].detail.countryCode).toBe("GB");
    } finally {
      window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, onCountry);
    }
  });

  it("merchello-product-search fetches search results and suggestions with safe store-prefixed links", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/search/suggest")) {
        return Promise.resolve(new Response(JSON.stringify(["hoodie", "heavyweight hoodie"]), { status: 200 }));
      }
      if (url.includes("/search?")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              totalCount: 1,
              items: [
                {
                  id: "root-1",
                  name: "Heavyweight Hoodie",
                  rootUrl: "heavyweight-hoodie",
                  imageUrl: "/media/hoodie.jpg",
                  minPrice: 68,
                  maxPrice: 68,
                  formattedMinPrice: "£68.00",
                  formattedMaxPrice: "£68.00",
                  inStock: true,
                  productTypeName: "Clothing",
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-search") as MerchelloProductSearchElement;
    el.storePrefix = "/uk";
    document.body.appendChild(el);
    await el.search("hood");
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Heavyweight Hoodie");
    expect(text).toContain("£68.00");
    expect(text).toContain("heavyweight hoodie");

    const link = el.shadowRoot?.querySelector<HTMLAnchorElement>("a.item");
    expect(link?.getAttribute("href")).toBe("/uk/heavyweight-hoodie");
  });

  it("merchello-product-grid loads collection products and distinguishes single vs multi-variant actions", async () => {
    const fetchMock = vi.fn().mockImplementation(() =>
      Promise.resolve(
        new Response(
          JSON.stringify({
            items: [
              {
                id: "r-1",
                defaultVariantId: "v-1",
                name: "Canvas Tote",
                rootUrl: "canvas-tote",
                imageUrl: "/media/tote.jpg",
                minPrice: 25,
                maxPrice: 25,
                formattedMinPrice: "$25.00",
                inStock: true,
                variantCount: 1,
              },
              {
                id: "r-2",
                defaultVariantId: "v-2",
                name: "Cotton Tee",
                rootUrl: "cotton-tee",
                imageUrl: "11111111-2222-3333-4444-555555555555",
                minPrice: 20,
                maxPrice: 24,
                formattedMinPrice: "$20.00",
                formattedMaxPrice: "$24.00",
                inStock: true,
                variantCount: 6,
              },
            ],
          }),
          { status: 200 },
        ),
      ),
    );
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-grid") as MerchelloProductGridElement;
    el.setAttribute("collection-slug", "clothing");
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(fetchMock).toHaveBeenCalledWith(
      expect.stringContaining("/api/merchello/storefront/catalog/collections/clothing/products"),
      expect.any(Object),
    );

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Canvas Tote");
    expect(text).toContain("From $20.00");
    expect(text).toContain("Add to Cart");
    expect(text).toContain("Select Options");
    // Raw GUID image must be rejected and rendered as monogram instead of broken <img>
    expect(el.shadowRoot?.querySelectorAll("img")).toHaveLength(1);
  });

  it("merchello-upsells fetches product suggestions and records deduplicated impressions", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/upsells/product/prod-9")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              {
                upsellRuleId: "rule-1",
                heading: "Complete the Look",
                message: "Pairs nicely with this item",
                products: [
                  {
                    productId: "up-1",
                    name: "Merino Socks",
                    formattedPrice: "$14.00",
                    url: "/merino-socks",
                    availableForPurchase: true,
                    hasVariants: false,
                  },
                ],
              },
            ]),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(null, { status: 204 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-upsells") as MerchelloUpsellsElement;
    el.productId = "prod-9";
    document.body.appendChild(el);
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Complete the Look");
    expect(text).toContain("Merino Socks");
    expect(text).toContain("$14.00");

    const eventCalls = fetchMock.mock.calls.filter(([u]) => String(u).endsWith("/upsells/events"));
    expect(eventCalls).toHaveLength(1);
  });

  it("merchello-gift-card-balance checks balance and surfaces 429 rate-limit feedback", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            isValid: true,
            maskedCode: "XXXX-XXXX-1234",
            currentBalance: 45.5,
            currencyCode: "USD",
          }),
          { status: 200 },
        ),
      )
      .mockResolvedValueOnce(new Response(JSON.stringify({ error: "Rate limited" }), { status: 429 }));
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-gift-card-balance") as MerchelloGiftCardBalanceElement;
    document.body.appendChild(el);
    await el.updateComplete;

    const codeInput = el.shadowRoot?.querySelector<HTMLInputElement>("#gc-code");
    expect(codeInput).not.toBeNull();
    codeInput!.value = "ABCD-EFGH-1234";
    codeInput!.dispatchEvent(new Event("input"));

    await el.checkBalance();
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("XXXX-XXXX-1234");
    expect(el.shadowRoot?.textContent).toContain("45.50");

    await el.checkBalance();
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Too many attempts");
  });

  it("merchello-product-availability displays stock status and refreshes on country change", async () => {
    const fetchMock = vi
      .fn()
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            canShipToLocation: true,
            hasStock: true,
            availableStock: 3,
            showStockLevels: true,
          }),
          { status: 200 },
        ),
      )
      .mockResolvedValueOnce(
        new Response(
          JSON.stringify({
            canShipToLocation: false,
            hasStock: true,
            availableStock: 3,
            showStockLevels: true,
            message: "Not available in AU",
          }),
          { status: 200 },
        ),
      );
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-availability") as MerchelloProductAvailabilityElement;
    el.productId = "p-1";
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(el.shadowRoot?.textContent).toContain("Only 3 left in stock");

    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.COUNTRY_CHANGED, { detail: { countryCode: "AU" } }));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledTimes(2);
    expect(el.shadowRoot?.textContent).toContain("Not available in AU");
  });

  it("merchello-mini-cart renders free-shipping progress, thumbnails, and opens on merchello:open-cart", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation(() =>
        Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "li-1",
                  name: "Wool Scarf",
                  lineItemType: "Product",
                  quantity: 1,
                  imageUrl: "/media/scarf.jpg",
                  formattedDisplayLineTotal: "$40.00",
                },
                {
                  id: "li-disc",
                  name: "SAVE10",
                  lineItemType: "Discount",
                  quantity: 1,
                  formattedDisplayLineTotal: "-$4.00",
                },
              ],
              itemCount: 1,
              displaySubTotal: 40,
              displayCurrencySymbol: "$",
              formattedDisplaySubTotal: "$40.00",
              formattedDisplayTotal: "$36.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        ),
      ),
    );

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    el.freeShippingThreshold = 50;
    el.basketUrl = "/basket";
    document.body.appendChild(el);
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.OPEN_CART));
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Wool Scarf");
    expect(text).not.toContain("SAVE10");
    expect(text).toContain("10.00");
    expect(el.shadowRoot?.querySelector("img")?.getAttribute("src")).toBe("/media/scarf.jpg");
    expect(el.shadowRoot?.querySelector("a.basket-link")?.getAttribute("href")).toBe("/basket");
  });
});
