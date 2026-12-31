import { afterEach, describe, expect, it, vi } from "vitest";
import "./widgets.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  buildSanitizedUpsellStyle,
  defineCustomElement,
  resolveProductUrl,
  resolveSafeImageUrl,
  resolveSafeUrl,
} from "./widget-utils.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";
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
    expect(resolveProductUrl("/\\evil.example/x", "")).toBeNull();
    expect(resolveSafeUrl("/\\evil.example/login", true)).toBeNull();
    expect(resolveSafeUrl("/foo\\bar", true)).toBeNull();
    expect(resolveSafeImageUrl("/\\evil.example/img.jpg")).toBeNull();

    // defineCustomElement is idempotent and does not throw when re-registering an existing tag
    expect(() => defineCustomElement("merchello-mini-cart", class extends HTMLElement {})).not.toThrow();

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

  it("merchello-mini-cart uses tax-inclusive discount, exchangeRate threshold scaling, zero-decimal currency, and busy discount guard", async () => {
    let resolveDiscount: ((res: Response) => void) | null = null;
    let discountCalls = 0;

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "li-1",
                  name: "Matcha Set",
                  lineItemType: "Product",
                  quantity: 1,
                  formattedDisplayLineTotal: "¥5,000",
                },
              ],
              itemCount: 1,
              displaySubTotal: 5000,
              taxInclusiveDisplaySubTotal: 5500,
              displayDiscount: 500,
              taxInclusiveDisplayDiscount: 550,
              displayCurrencyCode: "JPY",
              displayCurrencySymbol: "¥",
              exchangeRate: 100,
              displayPricesIncTax: true,
              taxIncludedMessage: "Includes ¥500 tax",
              formattedDisplaySubTotal: "¥5,000",
              formattedTaxInclusiveDisplaySubTotal: "¥5,500",
              formattedDisplayDiscount: "¥500",
              formattedTaxInclusiveDisplayDiscount: "¥550",
              formattedDisplayTotal: "¥4,950",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/discount/apply")) {
        discountCalls += 1;
        return new Promise<Response>((resolve) => {
          resolveDiscount = resolve;
        });
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    // $75 USD threshold * 100 JPY/USD exchangeRate = ¥7,500 -> remaining ¥2,000 (0 decimals, no .00)
    el.freeShippingThreshold = 75;
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("-¥550");
    expect(text).toContain("Includes ¥500 tax");
    expect(text).toContain("2,000");
    expect(text).not.toContain("2,000.00");

    const promoInput = el.shadowRoot?.querySelector<HTMLInputElement>("form.promo-row input");
    const promoForm = el.shadowRoot?.querySelector<HTMLFormElement>("form.promo-row");
    expect(promoInput).not.toBeNull();
    promoInput!.value = "SAVE10";
    promoInput!.dispatchEvent(new Event("input"));
    promoForm!.dispatchEvent(new Event("submit", { cancelable: true }));
    promoForm!.dispatchEvent(new Event("submit", { cancelable: true }));
    await el.updateComplete;
    expect(discountCalls).toBe(1);

    resolveDiscount!(new Response(JSON.stringify({ success: true }), { status: 200 }));
    await new Promise((r) => setTimeout(r, 0));
  });

  it("merchello-mini-cart coalesces concurrent locale/cart events and only opens on add actions when open-on-add is true", async () => {
    const fetchMock = vi.fn().mockImplementation(() =>
      Promise.resolve(new Response(JSON.stringify({ items: [], itemCount: 0, isEmpty: true }), { status: 200 })),
    );
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    el.openOnAdd = true;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    fetchMock.mockClear();

    // Non-add locale events should coalesce into 1 fetch and NOT pop open the drawer
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.COUNTRY_CHANGED, { detail: { source: "country-switcher" } }));
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.CURRENCY_CHANGED, { detail: { source: "country-switcher" } }));
    window.dispatchEvent(
      new CustomEvent(MERCHELLO_EVENTS.CART_UPDATED, { detail: { source: "country-switcher", action: "locale" } }),
    );
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenCalledTimes(1);
    expect(el.shadowRoot?.querySelector(".drawer")).toBeNull();

    // Add event with explicit openCart: false must NOT open even when openOnAdd is true
    window.dispatchEvent(
      new CustomEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        detail: { source: "add-to-cart", action: "add", productId: "p-1", openCart: false },
      }),
    );
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".drawer")).toBeNull();

    // Add event without openCart: false opens drawer and Escape closes it
    window.dispatchEvent(
      new CustomEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        detail: { source: "add-to-cart", action: "add", productId: "p-1" },
      }),
    );
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".drawer")).not.toBeNull();

    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".drawer")).toBeNull();
  });

  it.each([
    [{ left: -28, right: 212 }, "translateX(36px)"], // The button is at the left of a phone
    [{ left: 200, right: 440 }, "translateX(-58px)"], // Right-to-left languages open the other way
    [{ left: 100, right: 340 }, ""],
  ])("the country list stays on a screen of 390 pixels (%o)", async (place, transform) => {
    vi.stubGlobal("fetch", vi.fn(async () =>
      new Response(JSON.stringify({ countries: [{ code: "GB", name: "United Kingdom" }], current: { code: "GB", name: "United Kingdom" } }), { status: 200 })));
    vi.spyOn(document.documentElement, "clientWidth", "get").mockReturnValue(390);
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue(place as DOMRect);
    const el = document.createElement("merchello-country-switcher") as MerchelloCountrySwitcherElement;
    document.body.append(el);
    await el.refresh();
    await el.updateComplete;
    el.shadowRoot!.querySelector<HTMLButtonElement>(".trigger")!.click();
    await el.updateComplete;

    expect(el.shadowRoot!.querySelector<HTMLElement>(".menu")!.style.transform).toBe(transform);
    vi.restoreAllMocks();
  });

  it("sibling merchello-country-switcher instances sync via originId and support keyboard navigation", async () => {
    let currentCountry = { code: "US", name: "United States" };
    let currentCurrency = { currencyCode: "USD", currencySymbol: "$", decimalPlaces: 2 };

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/shipping/countries")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              countries: [
                { code: "US", name: "United States" },
                { code: "GB", name: "United Kingdom" },
                { code: "DE", name: "Germany" },
              ],
              current: currentCountry,
              currency: currentCurrency,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/shipping/country") && init?.method === "POST") {
        currentCountry = { code: "GB", name: "United Kingdom" };
        currentCurrency = { currencyCode: "GBP", currencySymbol: "£", decimalPlaces: 2 };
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

    const desktop = document.createElement("merchello-country-switcher") as MerchelloCountrySwitcherElement;
    const mobile = document.createElement("merchello-country-switcher") as MerchelloCountrySwitcherElement;
    document.body.append(desktop, mobile);
    await Promise.all([desktop.refresh(), mobile.refresh()]);
    await Promise.all([desktop.updateComplete, mobile.updateComplete]);

    // Open menu via ArrowDown and close via Escape
    const trigger = desktop.shadowRoot?.querySelector<HTMLButtonElement>(".trigger");
    trigger!.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown", bubbles: true }));
    await desktop.updateComplete;
    expect(desktop.shadowRoot?.querySelector(".menu")).not.toBeNull();

    window.dispatchEvent(new KeyboardEvent("keydown", { key: "Escape" }));
    await desktop.updateComplete;
    expect(desktop.shadowRoot?.querySelector(".menu")).toBeNull();

    // Selecting GB on desktop updates sibling mobile switcher via originId-tagged event
    await desktop.selectCountry("GB");
    await new Promise((r) => setTimeout(r, 0));
    await mobile.updateComplete;
    expect(mobile.shadowRoot?.textContent).toContain("United Kingdom (GBP)");
  });

  it("merchello-product-search avoids No products found flash during debounce and wires aria-controls / aria-activedescendant", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/search/suggest")) {
        return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
      }
      return Promise.resolve(
        new Response(
          JSON.stringify({
            totalCount: 1,
            items: [
              {
                id: "r-1",
                name: "Alpaca Beanie",
                rootUrl: "alpaca-beanie",
                minPrice: 35,
                maxPrice: 35,
                formattedMinPrice: "$35.00",
                inStock: true,
              },
            ],
          }),
          { status: 200 },
        ),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-search") as MerchelloProductSearchElement;
    el.debounceMs = 200;
    document.body.appendChild(el);
    await el.updateComplete;

    const input = el.shadowRoot?.querySelector<HTMLInputElement>("input.search-input");
    input!.value = "alp";
    input!.dispatchEvent(new Event("input"));
    await el.updateComplete;

    // During debounce window, must display Searching... rather than No products found
    expect(el.shadowRoot?.textContent).toContain("Searching...");
    expect(el.shadowRoot?.textContent).not.toContain("No products found");

    await el.search("alp");
    await el.updateComplete;

    const listbox = el.shadowRoot?.querySelector<HTMLUListElement>("ul.results");
    expect(listbox?.id).toBeTruthy();
    expect(input!.getAttribute("aria-controls")).toBe(listbox!.id);

    input!.dispatchEvent(new KeyboardEvent("keydown", { key: "ArrowDown" }));
    await el.updateComplete;
    const firstOption = el.shadowRoot?.querySelector<HTMLLIElement>("ul.results li");
    expect(firstOption?.id).toBeTruthy();
    expect(input!.getAttribute("aria-activedescendant")).toBe(firstOption!.id);
  });

  it("merchello-product-grid passes productTypeAlias with collectionSlug and surfaces add-to-cart errors", async () => {
    const fetchMock = vi.fn().mockImplementation((_input: RequestInfo | URL, init?: RequestInit) => {
      if (init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: false, errorMessage: "Out of stock" }), { status: 400 }));
      }
      return Promise.resolve(
        new Response(
          JSON.stringify({
            items: [
              {
                id: "r-1",
                defaultVariantId: "v-1",
                name: "Canvas Tote",
                rootUrl: "canvas-tote",
                minPrice: 25,
                maxPrice: 25,
                formattedMinPrice: "$25.00",
                inStock: true,
                variantCount: 1,
              },
            ],
          }),
          { status: 200 },
        ),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-grid") as MerchelloProductGridElement;
    el.setAttribute("collection-slug", "bags");
    el.setAttribute("product-type", "totes");
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const firstUrl = String(fetchMock.mock.calls[0][0]);
    expect(firstUrl).toContain("/collections/bags/products");
    expect(firstUrl).toContain("productTypeAlias=totes");

    const addBtn = el.shadowRoot?.querySelector<HTMLButtonElement>("button.action-btn");
    addBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Out of stock");
  });

  it("merchello-upsells resolves multi-store store-prefix links and coalesces refresh events", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/upsells/events")) {
        return Promise.resolve(new Response(null, { status: 204 }));
      }
      return Promise.resolve(
        new Response(
          JSON.stringify([
            {
              upsellRuleId: "rule-1",
              heading: "Pairs Well",
              products: [
                {
                  productId: "up-1",
                  name: "Merino Socks",
                  formattedPrice: "£14.00",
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
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-upsells") as MerchelloUpsellsElement;
    el.setAttribute("store-prefix", "/uk");
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const link = el.shadowRoot?.querySelector<HTMLAnchorElement>("h3.name a");
    expect(link?.getAttribute("href")).toBe("/uk/merino-socks");

    const beforeRefreshCalls = fetchMock.mock.calls.filter(([u]) => !String(u).includes("/events")).length;
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.COUNTRY_CHANGED));
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.CURRENCY_CHANGED));
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.CART_UPDATED));
    await new Promise((r) => setTimeout(r, 0));
    const afterRefreshCalls = fetchMock.mock.calls.filter(([u]) => !String(u).includes("/events")).length;
    expect(afterRefreshCalls - beforeRefreshCalls).toBe(1);
  });

  it("merchello-account-portal rejects unsafe loginUrl and downloadUrl values", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(new Response(JSON.stringify({ error: "Unauthorized" }), { status: 401 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const unauthEl = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    unauthEl.loginUrl = "/\\evil.example/phish";
    document.body.appendChild(unauthEl);
    await unauthEl.refresh();
    await unauthEl.updateComplete;

    const loginLink = unauthEl.shadowRoot?.querySelector<HTMLAnchorElement>("a.btn.primary");
    expect(loginLink?.getAttribute("href")).toBe("/login");

    // Authenticated member with unsafe downloadUrl should render Unavailable instead of an anchor
    const authFetch = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/profile")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({ id: "c-1", email: "dl@example.com", acceptsMarketing: false, dateCreated: "2026-01-01T00:00:00Z" }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/downloads")) {
        return Promise.resolve(
          new Response(
            JSON.stringify([
              { id: "d-1", fileName: "safe.pdf", downloadUrl: "/downloads/safe-token", isExpired: false, isDownloadLimitReached: false },
              { id: "d-2", fileName: "bad.pdf", downloadUrl: "javascript:alert(1)", isExpired: false, isDownloadLimitReached: false },
              { id: "d-3", fileName: "redir.pdf", downloadUrl: "/\\evil.example/dl", isExpired: false, isDownloadLimitReached: false },
            ]),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders")) {
        return Promise.resolve(new Response(JSON.stringify({ orders: [] }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", authFetch);

    const authEl = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(authEl);
    await authEl.refresh();
    await authEl.updateComplete;

    const dlTab = Array.from(authEl.shadowRoot?.querySelectorAll("button.tab") ?? []).find(
      (b) => b.textContent?.trim() === "Downloads",
    ) as HTMLButtonElement | undefined;
    dlTab!.click();
    await authEl.updateComplete;

    const anchors = Array.from(authEl.shadowRoot?.querySelectorAll<HTMLAnchorElement>("ul.list a") ?? []);
    expect(anchors).toHaveLength(1);
    expect(anchors[0].getAttribute("href")).toBe("/downloads/safe-token");
  });

  it("merchello-product-availability ignores stale out-of-order responses when productId changes rapidly", async () => {
    let resolveFirst: ((res: Response) => void) | null = null;
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/products/p-old/")) {
        return new Promise<Response>((resolve) => {
          resolveFirst = resolve;
        });
      }
      return Promise.resolve(
        new Response(
          JSON.stringify({ canShipToLocation: true, hasStock: true, availableStock: 12, showStockLevels: true }),
          { status: 200 },
        ),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-availability") as MerchelloProductAvailabilityElement;
    el.productId = "p-old";
    document.body.appendChild(el);
    await el.updateComplete;

    el.productId = "p-new";
    await el.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("12 in stock");

    // Stale first response resolves later -> must NOT overwrite p-new state
    resolveFirst!(
      new Response(
        JSON.stringify({ canShipToLocation: false, hasStock: false, availableStock: 0, showStockLevels: true, message: "Old out of stock" }),
        { status: 200 },
      ),
    );
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("12 in stock");
    expect(el.shadowRoot?.textContent).not.toContain("Old out of stock");
  });

  it("S10-14 buildRequestInit and merchello-account-portal send X-Requested-With CSRF header on mutating requests", async () => {
    const getInit = buildRequestInit(null, "same-origin");
    expect(getInit.headers).toBeUndefined();

    const postInit = buildRequestInit(null, "same-origin", { method: "POST" });
    expect((postInit.headers as Record<string, string>)["X-Requested-With"]).toBe("fetch");

    const customCsrfInit = buildRequestInit("uk", "include", {
      method: "PUT",
      headers: { "X-Merchello-Csrf": "1", "Content-Type": "application/json" },
    });
    const customHeaders = customCsrfInit.headers as Record<string, string>;
    expect(customHeaders["X-Merchello-Store"]).toBe("uk");
    expect(customHeaders["X-Merchello-Csrf"]).toBe("1");
    expect(customHeaders["X-Requested-With"]).toBeUndefined();

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/profile") && (!init?.method || init.method === "GET")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-1",
              email: "buyer@example.com",
              firstName: "Ada",
              lastName: "Lovelace",
              acceptsMarketing: false,
              dateCreated: "2026-01-01T00:00:00Z",
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders?page=")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-csrf-1",
                  invoiceNumber: "INV-2001",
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
      if (url.endsWith("/orders/inv-csrf-1/reorder") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true, addedItemCount: 1 }), { status: 200 }));
      }
      return Promise.resolve(new Response(JSON.stringify([]), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    document.body.appendChild(portal);
    await portal.refresh();
    await portal.updateComplete;

    const reorderBtn = Array.from(portal.shadowRoot?.querySelectorAll("button") ?? []).find((b) =>
      (b.textContent ?? "").toLowerCase().includes("reorder"),
    ) as HTMLButtonElement | undefined;
    expect(reorderBtn).toBeDefined();
    reorderBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await portal.updateComplete;

    const reorderCall = fetchMock.mock.calls.find(([u]) => String(u).endsWith("/orders/inv-csrf-1/reorder"));
    expect(reorderCall).toBeDefined();
    const reorderHeaders = (reorderCall![1] as RequestInit).headers as Record<string, string>;
    expect(reorderHeaders["X-Requested-With"]).toBe("fetch");
  });

  it("S06-01 merchello-account-portal transitions to sign-in CTA and clears cached state on mid-session 401", async () => {
    let sessionExpired = false;
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (sessionExpired) {
        return Promise.resolve(new Response(JSON.stringify({ error: "Sign in required." }), { status: 401 }));
      }
      if (url.endsWith("/profile") && (!init?.method || init.method === "GET")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "c-1",
              email: "buyer@example.com",
              firstName: "Ada",
              lastName: "Lovelace",
              acceptsMarketing: false,
              dateCreated: "2026-01-01T00:00:00Z",
            }),
            { status: 200 },
          ),
        );
      }
      if (url.includes("/orders?page=")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              orders: [
                {
                  id: "inv-401-1",
                  invoiceNumber: "INV-4010",
                  dateCreated: "2026-05-01T00:00:00Z",
                  currencyCode: "USD",
                  currencySymbol: "$",
                  total: 99,
                  formattedTotal: "$99.00",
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

    const portal = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
    portal.setAttribute("login-url", "/member-login");
    document.body.appendChild(portal);
    await portal.refresh();
    await portal.updateComplete;

    // Authenticated initially and showing order INV-4010
    expect(portal.shadowRoot?.textContent).toContain("INV-4010");
    expect(portal.shadowRoot?.querySelector(".auth-card")).toBeNull();

    // Expire session mid-interaction and trigger reorder (POST /orders/inv-401-1/reorder -> 401)
    sessionExpired = true;
    const reorderBtn = Array.from(portal.shadowRoot?.querySelectorAll("button") ?? []).find((b) =>
      (b.textContent ?? "").toLowerCase().includes("reorder"),
    ) as HTMLButtonElement | undefined;
    expect(reorderBtn).toBeDefined();
    reorderBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await portal.updateComplete;

    // Must render Sign-In CTA card and clear stale order/profile data
    const authCard = portal.shadowRoot?.querySelector(".auth-card");
    expect(authCard).not.toBeNull();
    expect(authCard?.querySelector("a")?.getAttribute("href")).toBe("/member-login");
    expect(portal.shadowRoot?.textContent).not.toContain("INV-4010");
  });

  it("merchello-mini-cart renders applied-discount chips, hides remove on automatic discounts, and removes manual promo codes", async () => {
    let discounts = [
      {
        id: "disc-manual-1",
        name: "Summer 10%",
        code: "SAVE10",
        amount: 5,
        formattedAmount: "$5.00",
        isAutomatic: false,
      },
      {
        id: "disc-auto-2",
        name: "VIP Auto",
        code: null,
        amount: 3,
        formattedAmount: "$3.00",
        isAutomatic: true,
      },
    ];

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [{ id: "li-1", name: "Canvas Tote", quantity: 1, formattedDisplayLineTotal: "$50.00" }],
              appliedDiscounts: discounts,
              itemCount: 1,
              displaySubTotal: 50,
              displayDiscount: discounts.reduce((sum, d) => sum + d.amount, 0),
              formattedDisplaySubTotal: "$50.00",
              formattedDisplayDiscount: discounts.length === 2 ? "$8.00" : "$3.00",
              formattedDisplayTotal: discounts.length === 2 ? "$42.00" : "$47.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/checkout/discount/disc-manual-1") && init?.method === "DELETE") {
        discounts = discounts.filter((d) => d.id !== "disc-manual-1");
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const cartEvents: CustomEvent[] = [];
    const onCart = (e: Event) => cartEvents.push(e as CustomEvent);
    window.addEventListener(MERCHELLO_EVENTS.CART_UPDATED, onCart);

    try {
      const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
      el.setAttribute("store-key", "us");
      document.body.appendChild(el);
      el.open();
      await el.refresh();
      await el.updateComplete;

      const chips = Array.from(el.shadowRoot?.querySelectorAll(".discount-chip") ?? []);
      expect(chips).toHaveLength(2);
      expect(chips[0].textContent).toContain("SAVE10");
      expect(chips[0].textContent).toContain("-$5.00");
      expect(chips[0].querySelector("button.discount-chip-remove")).not.toBeNull();

      expect(chips[1].textContent).toContain("VIP Auto");
      expect(chips[1].textContent).toContain("(Auto)");
      expect(chips[1].querySelector("button.discount-chip-remove")).toBeNull();

      const removeBtn = chips[0].querySelector<HTMLButtonElement>("button.discount-chip-remove");
      removeBtn!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;

      expect(fetchMock).toHaveBeenCalledWith(
        "/api/merchello/checkout/discount/disc-manual-1",
        expect.objectContaining({
          method: "DELETE",
          credentials: "same-origin",
          headers: expect.objectContaining({
            "X-Merchello-Store": "us",
            "X-Requested-With": "fetch",
          }),
        }),
      );
      expect(el.shadowRoot?.querySelectorAll(".discount-chip")).toHaveLength(1);
      expect(el.shadowRoot?.textContent).not.toContain("SAVE10");
      expect(el.shadowRoot?.textContent).toContain("$47.00");
      expect(cartEvents.some((ev) => ev.detail?.action === "discount-remove")).toBe(true);
    } finally {
      window.removeEventListener(MERCHELLO_EVENTS.CART_UPDATED, onCart);
    }
  });

  it("merchello-product-grid renders sale badges, compare-at prices, and interactive pagination", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      const parsed = new URL(url, "https://store.example");
      const page = Number(parsed.searchParams.get("page") || "1");
      if (page === 2) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              pageIndex: 2,
              totalPages: 3,
              totalItems: 5,
              items: [
                {
                  id: "r-3",
                  defaultVariantId: "v-3",
                  name: "Merino Beanie",
                  rootUrl: "merino-beanie",
                  minPrice: 28,
                  maxPrice: 28,
                  formattedMinPrice: "$28.00",
                  onSale: true,
                  inStock: true,
                  variantCount: 1,
                },
              ],
            }),
            { status: 200 },
          ),
        );
      }

      return Promise.resolve(
        new Response(
          JSON.stringify({
            pageIndex: 1,
            totalPages: 3,
            totalItems: 5,
            items: [
              {
                id: "r-1",
                defaultVariantId: "v-1",
                name: "Winter Parka",
                rootUrl: "winter-parka",
                minPrice: 75,
                maxPrice: 75,
                formattedMinPrice: "$75.00",
                compareAtPrice: 100,
                formattedCompareAtPrice: "$100.00",
                onSale: true,
                discountPercentage: 25,
                inStock: true,
                variantCount: 1,
              },
              {
                id: "r-2",
                defaultVariantId: "v-2",
                name: "Canvas Tote",
                rootUrl: "canvas-tote",
                minPrice: 25,
                maxPrice: 25,
                formattedMinPrice: "$25.00",
                onSale: false,
                inStock: true,
                variantCount: 1,
              },
            ],
          }),
          { status: 200 },
        ),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-grid") as MerchelloProductGridElement;
    el.pageSize = 2;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    // Sale badge (-25%) + compare-at strikethrough on Winter Parka, none on Canvas Tote
    const saleBadges = el.shadowRoot?.querySelectorAll(".badge-sale");
    expect(saleBadges).toHaveLength(1);
    expect(saleBadges![0].textContent?.trim()).toBe("-25%");

    const comparePrice = el.shadowRoot?.querySelector(".price-compare");
    expect(comparePrice?.textContent).toContain("$100.00");
    expect(el.shadowRoot?.querySelector(".price-current.is-sale")?.textContent).toContain("$75.00");

    // Pagination bar renders for multi-page response (Page 1 of 3)
    const nav = el.shadowRoot?.querySelector("nav.pagination");
    expect(nav).not.toBeNull();
    expect(nav?.textContent).toContain("Page 1 of 3");
    expect(el.currentPage).toBe(1);
    expect(el.totalPages).toBe(3);

    // Clicking Next loads page 2
    const nextBtn = Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>("nav.pagination button") ?? []).find(
      (b) => b.textContent?.trim() === "Next",
    );
    expect(nextBtn).toBeDefined();
    nextBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    expect(fetchMock).toHaveBeenLastCalledWith(
      expect.stringContaining("page=2"),
      expect.any(Object),
    );
    expect(el.currentPage).toBe(2);
    expect(el.shadowRoot?.textContent).toContain("Merino Beanie");
    expect(el.shadowRoot?.querySelector(".badge-sale")?.textContent?.trim()).toBe("Sale");
    expect(el.shadowRoot?.querySelector("nav.pagination")?.textContent).toContain("Page 2 of 3");

    // Changing sort resets back to page 1
    el.sortBy = "price-asc";
    await el.updateComplete;
    await new Promise((r) => setTimeout(r, 0));
    expect(fetchMock).toHaveBeenLastCalledWith(
      expect.stringContaining("page=1"),
      expect.any(Object),
    );

    // show-pagination="false" hides the pagination bar
    el.setAttribute("show-pagination", "false");
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector("nav.pagination")).toBeNull();
  });

  it("merchello-product-grid omits sortBy by default for collections and renders show-collection-header", async () => {
    const fetchMock = vi.fn((input: RequestInfo | URL) => {
      const url = typeof input === "string" ? input : input.toString();
      if (url.endsWith("/collections/summer-sale")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              id: "col-1",
              name: "Summer Sale",
              slug: "summer-sale",
              description: "Warm weather picks",
              imageUrl: "/media/summer.jpg",
              defaultSortOrder: "Featured",
              collectionType: "Manual",
              productCount: 1,
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(
        new Response(
          JSON.stringify({
            page: 1,
            pageSize: 12,
            totalItems: 1,
            totalPages: 1,
            items: [
              {
                id: "p-1",
                name: "Sun Hat",
                rootUrl: "sun-hat",
                minPrice: 30,
                maxPrice: 30,
                formattedMinPrice: "$30.00",
                onSale: false,
                inStock: true,
                variantCount: 1,
              },
            ],
          }),
          { status: 200 },
        ),
      );
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-grid") as MerchelloProductGridElement;
    el.setAttribute("collection-slug", "summer-sale");
    el.setAttribute("show-collection-header", "");
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const productCallUrl = fetchMock.mock.calls
      .map((c) => String(c[0]))
      .find((u) => u.includes("/collections/summer-sale/products"));
    expect(productCallUrl).toBeDefined();
    expect(productCallUrl).not.toContain("sortBy=");

    const header = el.shadowRoot?.querySelector(".collection-header");
    expect(header).not.toBeNull();
    expect(header?.textContent).toContain("Summer Sale");
    expect(header?.textContent).toContain("Warm weather picks");
    expect(header?.querySelector("img")?.getAttribute("src")).toBe("/media/summer.jpg");
  });

  it("merchello-mini-cart masks 32-hex upload tokens with checkout.uploadedFile, formats alias keys, and sends X-Requested-With on all mutations", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: "fr-FR",
              direction: "ltr",
              strings: {
                "checkout.uploadedFile": "Fichier téléversé",
              },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "li-custom",
                  name: "Custom Plaque",
                  quantity: 1,
                  formattedDisplayLineTotal: "$40.00",
                  customProperties: {
                    artwork_file: "4f9c2a8b1d0e4f6a9c3b2a1e0d8c7b6a.png",
                    gift_note: "Happy Anniversary!",
                    logoFile: "merchello-upload:abc123:crest.jpg",
                  },
                },
              ],
              itemCount: 1,
              formattedDisplayTotal: "$40.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/basket/update") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      if (url.endsWith("/discount/apply") && init?.method === "POST") {
        return Promise.resolve(new Response(JSON.stringify({ success: true }), { status: 200 }));
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    el.culture = "fr-FR";
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Artwork File: Fichier téléversé (PNG)");
    expect(text).toContain("Gift Note: Happy Anniversary!");
    expect(text).toContain("Logo File: crest.jpg");
    expect(text).not.toContain("4f9c2a8b1d0e4f6a9c3b2a1e0d8c7b6a");

    // Increment quantity sends X-Requested-With: fetch
    const incBtn = el.shadowRoot?.querySelector<HTMLButtonElement>('button[aria-label^="Increase quantity"]');
    expect(incBtn).not.toBeNull();
    incBtn!.click();
    await new Promise((r) => setTimeout(r, 0));

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/storefront/basket/update",
      expect.objectContaining({
        method: "POST",
        headers: expect.objectContaining({ "X-Requested-With": "fetch" }),
      }),
    );
  });

  it("merchello-mini-cart renders alert error with retry on refresh failure and danger alert on remove-discount error", async () => {
    let shouldFailBasket = true;
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/basket")) {
        if (shouldFailBasket) {
          return Promise.resolve(new Response("Server error", { status: 500 }));
        }
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [{ id: "li-1", name: "Canvas Tote", quantity: 1, formattedDisplayLineTotal: "$25.00" }],
              appliedDiscounts: [
                { id: "disc-1", name: "Promo", code: "BADRM", amount: 5, formattedAmount: "$5.00", isAutomatic: false },
              ],
              itemCount: 1,
              formattedDisplayTotal: "$20.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/checkout/discount/disc-1") && init?.method === "DELETE") {
        return Promise.resolve(
          new Response(JSON.stringify({ success: false, errorMessage: "Discount locked on order" }), { status: 400 }),
        );
      }
      return Promise.resolve(new Response("{}", { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    el.open();
    await el.refresh();
    await el.updateComplete;

    // Must NOT claim cart is empty when /basket failed with 500
    expect(el.shadowRoot?.querySelector(".empty-state")).toBeNull();
    const errorState = el.shadowRoot?.querySelector(".load-error-state[role='alert']");
    expect(errorState).not.toBeNull();
    const retryBtn = errorState?.querySelector<HTMLButtonElement>("button.retry-btn");
    expect(retryBtn).not.toBeNull();

    // Clicking Try again recovers cleanly
    shouldFailBasket = false;
    retryBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;
    expect(el.shadowRoot?.textContent).toContain("Canvas Tote");

    // Failed remove-discount renders role="alert" with feedback-error styling
    const removeBtn = el.shadowRoot?.querySelector<HTMLButtonElement>("button.discount-chip-remove");
    expect(removeBtn).not.toBeNull();
    removeBtn!.click();
    await new Promise((r) => setTimeout(r, 0));
    await el.updateComplete;

    const feedback = el.shadowRoot?.querySelector("p.feedback.feedback-error[role='alert']");
    expect(feedback).not.toBeNull();
    expect(feedback?.textContent).toContain("Discount locked on order");
  });

  it("merchello-product-grid renders pagination ellipses, keeps grid mounted on page change, supports retry, respects hasRequiredOptions, and loads en-GB localization", async () => {
    let failInitial = true;
    let resolvePage6: (() => void) | null = null;
    const prevLang = document.documentElement.lang;
    document.documentElement.lang = "en-GB";

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: "en-GB",
              direction: "ltr",
              strings: {
                "widget.addToCart": "Add to Basket",
                "widget.selectOptions": "Choose Options",
                "checkout.tryAgain": "Try again",
              },
            }),
            { status: 200 },
          ),
        );
      }

      if (failInitial) {
        return Promise.resolve(new Response("Boom", { status: 500 }));
      }

      const parsed = new URL(url, "https://store.example");
      const page = Number(parsed.searchParams.get("page") || "1");
      const makePayload = (pageNum: number) =>
        new Response(
          JSON.stringify({
            pageIndex: pageNum,
            totalPages: 12,
            totalItems: 96,
            items: [
              {
                id: `r-plain-${pageNum}`,
                defaultVariantId: `v-plain-${pageNum}`,
                name: `Plain Mug P${pageNum}`,
                rootUrl: `plain-mug-p${pageNum}`,
                minPrice: 12,
                maxPrice: 12,
                formattedMinPrice: "£12.00",
                inStock: true,
                variantCount: 1,
                hasRequiredOptions: false,
              },
              {
                id: `r-custom-${pageNum}`,
                defaultVariantId: `v-custom-${pageNum}`,
                name: `Engraved Mug P${pageNum}`,
                rootUrl: `engraved-mug-p${pageNum}`,
                minPrice: 18,
                maxPrice: 18,
                formattedMinPrice: "£18.00",
                inStock: true,
                variantCount: 1,
                hasRequiredOptions: true,
              },
            ],
          }),
          { status: 200 },
        );

      if (page === 6) {
        return new Promise<Response>((resolve) => {
          resolvePage6 = () => resolve(makePayload(6));
        });
      }
      return Promise.resolve(makePayload(page));
    });
    vi.stubGlobal("fetch", fetchMock);

    try {
      const el = document.createElement("merchello-product-grid") as MerchelloProductGridElement;
      document.body.appendChild(el);
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;

      // Error state renders retry button
      const retryBtn = el.shadowRoot?.querySelector<HTMLButtonElement>("button.retry-btn");
      expect(retryBtn).not.toBeNull();

      // Retry recovers and loads en-GB localization
      failInitial = false;
      retryBtn!.click();
      await new Promise((r) => setTimeout(r, 0));
      await el.updateComplete;

      // Plain single-variant product uses localized UK "Add to Basket"; personalized single-variant uses "Choose Options" link
      const cards = Array.from(el.shadowRoot?.querySelectorAll(".card") ?? []);
      expect(cards).toHaveLength(2);
      expect(cards[0].querySelector("button.action-btn")?.textContent?.trim()).toBe("Add to Basket");
      expect(cards[1].querySelector("button.action-btn")).toBeNull();
      expect(cards[1].querySelector("a.action-btn")?.textContent?.trim()).toBe("Choose Options");

      // Navigating to page 6 keeps .grid mounted (no DOM teardown) with aria-busy="true" while loading
      const goToPage6Promise = el.goToPage(6);
      await el.updateComplete;
      const gridWhileLoading = el.shadowRoot?.querySelector(".grid");
      expect(gridWhileLoading).not.toBeNull();
      expect(gridWhileLoading?.getAttribute("aria-busy")).toBe("true");
      expect(gridWhileLoading?.classList.contains("is-loading")).toBe(true);

      resolvePage6!();
      await goToPage6Promise;
      await el.updateComplete;

      // Page 6 of 12 renders BOTH leading and trailing ellipses
      const ellipses = el.shadowRoot?.querySelectorAll(".page-ellipsis");
      expect(ellipses?.length).toBe(2);
      expect(el.shadowRoot?.querySelector(".sr-only[aria-live='polite']")?.textContent).toContain("Page 6 of 12");
    } finally {
      document.documentElement.lang = prevLang;
    }
  });

  it("merchello-product-grid.goToPage works before initial load completes", async () => {
    const deferred: { resolvePage1: (() => void) | null } = { resolvePage1: null };
    const requestedPages: string[] = [];

    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const parsed = new URL(String(input), "https://store.example");
      const page = parsed.searchParams.get("page") || "1";
      requestedPages.push(page);
      const payload = new Response(
        JSON.stringify({
          pageIndex: Number(page),
          totalPages: 5,
          totalItems: 20,
          items: [
            {
              id: `r-${page}`,
              defaultVariantId: `v-${page}`,
              name: `Item Page ${page}`,
              rootUrl: `item-page-${page}`,
              minPrice: 10,
              maxPrice: 10,
              formattedMinPrice: "$10.00",
              inStock: true,
              variantCount: 1,
            },
          ],
        }),
        { status: 200 },
      );

      if (page === "1") {
        return new Promise<Response>((resolve) => {
          deferred.resolvePage1 = () => resolve(payload);
        });
      }
      return Promise.resolve(payload);
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-product-grid") as MerchelloProductGridElement;
    document.body.appendChild(el);
    // Call goToPage(3) immediately while initial load (page 1) is still in flight
    await el.goToPage(3);
    deferred.resolvePage1?.();
    await el.updateComplete;

    expect(requestedPages).toContain("3");
    expect(el.currentPage).toBe(3);
    expect(el.shadowRoot?.textContent).toContain("Item Page 3");
  });

  it("merchello-mini-cart renders localized Backorder and Pre-Order badges with UTC release dates", async () => {
    const fetchMock = vi.fn().mockImplementation((input: RequestInfo | URL) => {
      const url = String(input);
      if (url.includes("/localization")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              culture: "en",
              strings: {
                "checkout.preOrderExpected": "Pre-Order — Expected {0}",
                "checkout.availableOnBackorder": "Available on Backorder",
              },
            }),
            { status: 200 },
          ),
        );
      }
      if (url.endsWith("/basket")) {
        return Promise.resolve(
          new Response(
            JSON.stringify({
              items: [
                {
                  id: "li-1",
                  name: "Collector Vinyl",
                  sku: "LP-01",
                  quantity: 1,
                  formattedDisplayLineTotal: "$35.00",
                  isBackorder: true,
                  isPreOrder: true,
                  expectedReleaseDateUtc: "2027-06-01T00:00:00Z",
                },
                {
                  id: "li-2",
                  name: "Backordered Mug",
                  sku: "MUG-01",
                  quantity: 2,
                  formattedDisplayLineTotal: "$24.00",
                  isBackorder: true,
                  isPreOrder: false,
                  expectedReleaseDateUtc: null,
                },
              ],
              itemCount: 3,
              formattedDisplayTotal: "$59.00",
              isEmpty: false,
            }),
            { status: 200 },
          ),
        );
      }
      return Promise.resolve(new Response(JSON.stringify({}), { status: 200 }));
    });
    vi.stubGlobal("fetch", fetchMock);

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 10));
    await el.open();
    await el.updateComplete;

    const text = el.shadowRoot?.textContent ?? "";
    expect(text).toContain("Pre-Order — Expected");
    expect(text).toContain("2027");
    expect(text).not.toContain("May 31");
    expect(text).toContain("Available on Backorder");
  });

  it("merchello-mini-cart says which product brought an item along", async () => {
    const basket = {
      items: [
        { id: "li-1", name: "Camera", quantity: 1, formattedDisplayLineTotal: "$100.00", isAutoAdded: false, autoAddedForProductName: null },
        { id: "li-2", name: "Memory card", quantity: 1, formattedDisplayLineTotal: "$5.00", isAutoAdded: true, autoAddedForProductName: "Camera" },
      ],
      itemCount: 2,
      formattedDisplayTotal: "$105.00",
      isEmpty: false,
    };
    vi.stubGlobal(
      "fetch",
      vi.fn().mockImplementation((input: RequestInfo | URL) =>
        Promise.resolve(new Response(JSON.stringify(String(input).endsWith("/basket") ? basket : {}), { status: 200 })),
      ),
    );

    const el = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.appendChild(el);
    await new Promise((r) => setTimeout(r, 10));
    await el.open();
    await el.updateComplete;

    const items = [...(el.shadowRoot?.querySelectorAll("li.item") ?? [])].map((item) => item.textContent ?? "");
    expect(items).toHaveLength(2);
    expect(items[0]).not.toContain("added automatically");
    expect(items[1]).toContain("1 added automatically with Camera");
  });
});
