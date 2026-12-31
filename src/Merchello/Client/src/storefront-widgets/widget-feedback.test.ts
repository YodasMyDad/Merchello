import { afterEach, describe, expect, it, vi } from "vitest";
import "./mini-cart.element.js";
import "./product-availability.element.js";
import type { MerchelloMiniCartElement } from "./mini-cart.element.js";
import type { MerchelloProductAvailabilityElement } from "./product-availability.element.js";
import { MERCHELLO_EVENTS } from "./widget-utils.js";

const json = (body: unknown, status = 200): Response =>
  new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, 0));

afterEach(() => {
  vi.unstubAllGlobals();
  document.body.replaceChildren();
});

describe("the notice in the mini cart about a discount that will apply later", () => {
  async function openCart(): Promise<MerchelloMiniCartElement> {
    const basket = {
      items: [{ id: "line-1", name: "Wool Scarf", lineItemType: "Product", quantity: 1, formattedDisplayLineTotal: "$10.00" }],
      itemCount: 1,
      isEmpty: false,
      pendingDiscountCode: "WELCOME10",
      displaySubTotal: 10,
      formattedDisplaySubTotal: "$10.00",
      formattedDisplayTotal: "$10.00",
    };
    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL) =>
      String(input).endsWith("/discount/apply")
        ? json({ success: false, message: "Discount code is not valid." }, 400)
        : json(basket),
    ));
    const cart = document.createElement("merchello-mini-cart") as MerchelloMiniCartElement;
    document.body.append(cart);
    window.dispatchEvent(new CustomEvent(MERCHELLO_EVENTS.OPEN_CART));
    await settle();
    await cart.updateComplete;
    return cart;
  }

  const notices = (cart: MerchelloMiniCartElement): number =>
    cart.shadowRoot!.querySelectorAll(".pending-discount-banner").length;

  it("is shown once, and is no part of an error message", async () => {
    const cart = await openCart();
    expect(notices(cart)).toBe(1);

    Object.assign(cart, { _message: "Discount code is not valid.", _messageType: "error" });
    await cart.updateComplete;

    expect(notices(cart)).toBe(1);
    expect(cart.shadowRoot!.querySelector(".feedback")!.textContent!.trim()).toBe("Discount code is not valid.");
  });
});

describe("the stock from which the availability badge says that a product is low", () => {
  async function show(
    attributes: Record<string, string>,
    availability: Record<string, unknown>,
  ): Promise<string> {
    vi.stubGlobal("fetch", vi.fn(async () =>
      json({ canShipToLocation: true, hasStock: true, availableStock: 8, showStockLevels: true, ...availability }),
    ));
    const badge = document.createElement("merchello-product-availability") as MerchelloProductAvailabilityElement;
    badge.setAttribute("product-id", "product-1");
    for (const [name, value] of Object.entries(attributes)) badge.setAttribute(name, value);
    document.body.append(badge);
    await settle();
    await badge.updateComplete;
    return badge.shadowRoot!.querySelector(".badge")!.classList[1];
  }

  it.each([
    ["is the one of the store settings", {}, { lowStockThreshold: 10 }, "low"],
    ["is five for a server that does not send it", {}, {}, "available"],
    ["is never reached when the store settings say 0", {}, { lowStockThreshold: 0, availableStock: 1 }, "available"],
    ["can be set on the page", { "low-stock-threshold": "3" }, { lowStockThreshold: 10 }, "available"],
    ["can be set higher on the page", { "low-stock-threshold": "9" }, { lowStockThreshold: 2 }, "low"],
    ["ignores a value that makes no sense", { "low-stock-threshold": "0" }, { lowStockThreshold: 10 }, "low"],
    ["does not matter when the store hides its stock", { "low-stock-threshold": "9" }, { showStockLevels: false, availableStock: null }, "available"],
  ])("%s", async (_name, attributes, availability, expected) => {
    expect(await show(attributes as Record<string, string>, availability)).toBe(expected);
  });
});
