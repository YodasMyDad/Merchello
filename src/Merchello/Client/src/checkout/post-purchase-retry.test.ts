import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";

const postPurchaseScript = readFileSync(resolve(__dirname, "../../public/js/checkout/post-purchase.js"), "utf8");
const baseUrl = "/api/merchello/checkout/post-purchase/inv-123";
const taxUnknown = "The tax on this item cannot be worked out right now.";

function json(body: unknown): Response {
  return new Response(JSON.stringify(body), { status: 200, headers: { "content-type": "application/json" } });
}

const settle = (): Promise<unknown> => vi.advanceTimersByTimeAsync(50);

describe("post-purchase.js item that is unavailable for a moment", () => {
  let posts: string[];
  let addBody: Record<string, unknown> | null;
  let refusal: string | null;
  let isOffline = false;
  let preview: Record<string, unknown> | null;
  let errorPage: Response | null;

  beforeEach(() => {
    vi.useFakeTimers();
    posts = [];
    addBody = null;
    refusal = null;
    isOffline = false;
    errorPage = null;
    vi.stubGlobal("MerchelloCheckout", { emit: vi.fn() });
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
      if (init?.method === "POST" && url.startsWith(baseUrl)) posts.push(url.slice(baseUrl.length));
      if (isOffline) throw new TypeError("Failed to fetch");
      if (url === baseUrl) {
        return json({
          timeRemainingSeconds: 600,
          savedPaymentMethod: { id: "spm-1", displayLabel: "Visa ending in 4242" },
          suggestions: [{
            upsellRuleId: "rule-1",
            heading: "Add this",
            products: [{
              productId: "prod-1",
              name: "Phone Case",
              price: 10,
              formattedPrice: "$10.00",
              availableForPurchase: true,
              hasVariants: false,
              variants: [],
            }],
          }],
        });
      }
      if (url.endsWith("/preview")) return preview ? json(preview) : new Response("{}", { status: 500, headers: { "content-type": "application/json" } });
      if (url.endsWith("/add")) addBody = JSON.parse(String(init?.body)) as Record<string, unknown>;
      if (url.endsWith("/add") && errorPage) return errorPage.clone();
      if (url.endsWith("/add") && refusal) {
        return new Response(JSON.stringify(refusal), { status: 400, headers: { "content-type": "application/json" } });
      }
      if (url.endsWith("/add")) return json({ success: true, formattedAmountCharged: "$11.40" });
      return new Response(null, { status: 204 });
    }));
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  const content = (): HTMLElement => document.querySelector<HTMLElement>("[data-post-purchase-content]")!;
  const button = (): HTMLButtonElement => content().querySelector<HTMLButtonElement>("button")!;

  async function openPage(): Promise<void> {
    // eslint-disable-next-line no-new-func
    new Function(postPurchaseScript)();
    await settle();
  }

  it("lets the shopper try again, and shows the total before anything is charged", async () => {
    preview = { isAvailable: false, canRetry: true, unavailableReason: taxUnknown };
    await openPage();

    expect(content().textContent).toContain(taxUnknown);
    expect(button().disabled).toBe(false);
    expect(button().textContent).toBe("Try again");

    button().click();
    await settle();
    expect(posts).toEqual(["/preview", "/preview"]);
    expect(button().disabled).toBe(false);
    expect(button().textContent).toBe("Try again");

    preview = { isAvailable: true, formattedSubTotal: "$10.00", formattedTotal: "$11.40" };
    button().click();
    await settle();
    expect(posts).not.toContain("/add");
    expect(content().textContent).not.toContain(taxUnknown);
    expect(button().textContent).toContain("$11.40");

    button().click();
    await settle();
    expect(posts.filter((url) => url === "/add")).toHaveLength(1);
  });

  it("shows the total first when it could not be fetched at all", async () => {
    preview = null;
    await openPage();
    expect(button().textContent).toBe("Add to order");

    preview = { isAvailable: true, formattedSubTotal: "$10.00", formattedTotal: "$11.40" };
    button().click();
    await settle();

    expect(posts).not.toContain("/add");
    expect(button().textContent).toContain("$11.40");
  });

  it.each([
    [504, "text/html", "<html><head><title>504 Gateway Time-out</title></head></html>", "You won't be charged twice"],
    [502, "text/plain", "upstream connect error", "You won't be charged twice"],
    [500, "application/json", "not json at all", "You won't be charged twice"],
    [500, "application/json", '{"errorMessage":"The payment provider is busy."}', "The payment provider is busy."],
    [403, "text/html", "<html>Blocked by the firewall</html>", "Request failed."],
    [400, "text/plain; charset=utf-8", "The total has changed.", "The total has changed."],
  ])("never shows the error page of a server in between (%s %s)", async (status, contentType, body, expected) => {
    preview = { isAvailable: true, formattedSubTotal: "$10.00", formattedTotal: "$11.40" };
    errorPage = new Response(body, { status, headers: { "content-type": contentType } });
    await openPage();
    button().click();
    await settle();

    expect(document.body.textContent).toContain(expected);
    expect(document.body.textContent).not.toMatch(/<html>|upstream|not json/);
  });

  it("keeps the focus on the button and announces the new total", async () => {
    preview = { isAvailable: false, canRetry: true, unavailableReason: taxUnknown };
    await openPage();
    preview = { isAvailable: true, formattedSubTotal: "$10.00", formattedTotal: "$11.40" };

    button().focus();
    button().click();
    expect(document.activeElement).toBe(button());
    await settle();

    expect(document.activeElement).toBe(button());
    expect(button().hasAttribute("aria-disabled")).toBe(false);
    expect(content().querySelector('[role="status"]')?.textContent).toBe("Total to charge: $11.40");
  });

  it("sends the total that was shown, and after a refusal shows the new one before it can be charged", async () => {
    preview = { isAvailable: true, total: 14.4, formattedSubTotal: "$12.00", formattedTotal: "$14.40" };
    await openPage();
    refusal = "The total has changed. You have not been charged.";
    button().click();
    await settle();

    expect(addBody?.shownTotal).toBe(14.4);
    expect(content().textContent).toContain(refusal);
    expect(content().textContent).not.toContain("$14.40");
    expect(button().disabled).toBe(false);

    preview = { isAvailable: true, total: 18, formattedSubTotal: "$15.00", formattedTotal: "$18.00" };
    refusal = null;
    button().click();
    await settle();
    expect(posts.filter((url) => url === "/add")).toHaveLength(1);
    expect(button().textContent).toContain("$18.00");

    button().click();
    await settle();
    expect(posts.filter((url) => url === "/add")).toHaveLength(2);
    expect(addBody?.shownTotal).toBe(18);
  });

  it("moves the focus to the reason when the item turns out to be unavailable", async () => {
    preview = { isAvailable: false, canRetry: true, unavailableReason: taxUnknown };
    await openPage();
    preview = { isAvailable: false, canRetry: false, unavailableReason: "Out of stock" };

    button().focus();
    button().click();
    await settle();

    expect(button().disabled).toBe(true);
    expect(document.activeElement?.textContent).toBe("Out of stock");
  });

  it("says what to do when the shop cannot be reached, and the button works again", async () => {
    preview = { isAvailable: true, total: 11.4, formattedTotal: "$11.40" };
    // eslint-disable-next-line no-new-func
    new Function(postPurchaseScript)();
    await settle();
    const button = content().querySelector("button")!;
    for (const lost of ["/add", "/preview"]) {
      isOffline = true;
      button.click();
      await settle();
      expect(posts[posts.length - 1]).toBe(lost);
      expect(content().textContent).toContain("We couldn't reach the shop.");
      expect(content().textContent).not.toContain("Failed to fetch");
      expect(button.disabled).toBe(false);
      expect(button.getAttribute("aria-disabled")).toBeNull();
    }

    isOffline = false;
    button.click(); // Shows the total again
    await settle();
    button.click();
    await settle();
    expect(content().textContent).toContain("Added ($11.40)");
  });

  it("keeps the button off for an item that stays unavailable", async () => {
    preview = { isAvailable: false, canRetry: false, unavailableReason: "Out of stock" };
    await openPage();

    expect(button().disabled).toBe(true);
    expect(button().textContent).toBe("Unavailable");
  });
});
