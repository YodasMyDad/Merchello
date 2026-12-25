import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";

const postPurchaseScript = readFileSync(resolve(__dirname, "../../public/js/checkout/post-purchase.js"), "utf8");
const baseUrl = "/api/merchello/checkout/post-purchase/inv-123";

function json(body: unknown, status: number): Response {
  return new Response(JSON.stringify(body), { status, headers: { "content-type": "application/json" } });
}

function product(productId: string, name: string): Record<string, unknown> {
  return {
    productId,
    name,
    price: 19.99,
    formattedPrice: "$19.99",
    availableForPurchase: true,
    hasVariants: false,
    variants: [],
  };
}

const settle = (): Promise<unknown> => vi.advanceTimersByTimeAsync(50);

describe("post-purchase.js pending payment", () => {
  let posts: string[];
  let emit: ReturnType<typeof vi.fn>;

  beforeEach(async () => {
    vi.useFakeTimers();
    posts = [];
    emit = vi.fn();
    vi.stubGlobal("MerchelloCheckout", { emit });
    document.body.innerHTML = `
      <div data-post-purchase data-invoice-id="inv-123" data-confirmation-url="#confirmation">
        <p data-post-purchase-subtitle>Add a last item with one click.</p>
        <span data-post-purchase-card></span>
        <span data-post-purchase-timer></span>
        <div data-post-purchase-content></div>
        <button type="button" data-post-purchase-skip>Skip</button>
      </div>
    `;

    vi.stubGlobal("fetch", vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (init?.method === "POST") posts.push(url);
      if (url === baseUrl) {
        return json({
          timeRemainingSeconds: 60,
          savedPaymentMethod: { id: "spm-1", displayLabel: "Visa ending in 4242" },
          suggestions: [{ upsellRuleId: "rule-1", heading: "Extras", products: [product("p1", "Case"), product("p2", "Strap")] }],
        }, 200);
      }
      if (url === `${baseUrl}/preview`) return json({ isAvailable: true, total: 19.99, formattedTotal: "$19.99" }, 200);
      if (url === `${baseUrl}/add`) {
        return json({ success: false, isPending: true, errorMessage: "Server text", paymentTransactionId: "txn-1" }, 409);
      }
      return new Response(null, { status: 204 });
    }));

    // eslint-disable-next-line no-new-func
    new Function(postPurchaseScript)();
    await settle();
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  const content = (): HTMLElement => document.querySelector<HTMLElement>("[data-post-purchase-content]")!;
  const skip = (): HTMLButtonElement => document.querySelector<HTMLButtonElement>("[data-post-purchase-skip]")!;
  const addCount = (): number => posts.filter((url) => url.endsWith("/add")).length;

  async function addFirstProduct(): Promise<HTMLButtonElement[]> {
    const buttons = Array.from(content().querySelectorAll("button"));
    buttons[0].click();
    await settle();
    return buttons;
  }

  it("shows the payment as processing, not as an error or as added", async () => {
    await addFirstProduct();

    const panel = content().querySelector<HTMLElement>('[role="status"]');
    expect(panel?.textContent).toContain("Payment Processing");
    expect(panel?.textContent).toContain("Please do not pay again.");
    expect(document.activeElement).toBe(panel);
    expect(content().querySelector(".text-red-600, .text-green-600")).toBeNull();

    const events = emit.mock.calls.map(([name]) => name as string);
    expect(events).toContain("checkout:post_purchase_pending");
    expect(events).not.toContain("checkout:post_purchase_error");
    expect(events).not.toContain("checkout:post_purchase_add");
  });

  it("leaves nothing to submit again, including buttons from before the charge", async () => {
    const buttons = await addFirstProduct();
    expect(buttons.length).toBeGreaterThan(1);
    expect(content().querySelectorAll("button")).toHaveLength(0);

    for (const button of buttons) {
      button.disabled = false;
      button.click();
    }
    await settle();

    expect(addCount()).toBe(1);
  });

  it("no longer invites the shopper to add an item", async () => {
    const subtitle = document.querySelector<HTMLElement>("[data-post-purchase-subtitle]")!;
    expect(subtitle.hidden).toBe(false);

    await addFirstProduct();

    expect(subtitle.hidden).toBe(true);
  });

  it("stops the countdown and does not try to release the order", async () => {
    await addFirstProduct();
    await vi.advanceTimersByTimeAsync(120_000);
    expect(document.querySelector("[data-post-purchase-timer]")?.textContent).toBe("");

    expect(skip().disabled).toBe(false);
    skip().click();
    await settle();

    expect(posts.some((url) => url.endsWith("/skip"))).toBe(false);
    expect(skip().disabled).toBe(true);
  });
});
