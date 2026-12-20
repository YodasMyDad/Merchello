import { describe, it, expect, vi, beforeEach, afterEach } from "vitest";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";

const scriptPath = resolve(__dirname, "../../public/js/checkout/post-purchase.js");
const postPurchaseScript = readFileSync(scriptPath, "utf8");

describe("post-purchase.js errorMessage contract (XB-13)", () => {
  beforeEach(() => {
    document.body.innerHTML = `
      <div data-post-purchase data-invoice-id="inv-123" data-confirmation-url="/checkout/confirmation/inv-123">
        <span data-post-purchase-card></span>
        <span data-post-purchase-timer></span>
        <div data-post-purchase-content></div>
        <button type="button" data-post-purchase-skip>Skip</button>
      </div>
    `;
  });

  afterEach(() => {
    vi.restoreAllMocks();
    document.body.innerHTML = "";
  });

  it("renders CheckoutExceptionFilter errorMessage payload when preview POST fails with 500", async () => {
    const fetchMock = vi.fn(async (input: RequestInfo | URL) => {
      const url = String(input);
      if (url.endsWith("/api/merchello/checkout/post-purchase/inv-123")) {
        return new Response(
          JSON.stringify({
            invoiceId: "inv-123",
            timeRemainingSeconds: 300,
            savedPaymentMethod: { id: "spm-1", displayLabel: "Visa ending in 4242" },
            suggestions: [
              {
                upsellRuleId: "rule-1",
                heading: "Add a case",
                products: [
                  {
                    productId: "prod-1",
                    name: "Protective Case",
                    sku: "CASE-1",
                    price: 19.99,
                    formattedPrice: "$19.99",
                    availableForPurchase: true,
                    hasVariants: false,
                    variants: [],
                  },
                ],
              },
            ],
          }),
          { status: 200, headers: { "content-type": "application/json" } }
        );
      }

      if (url.endsWith("/api/merchello/checkout/post-purchase/inv-123/preview")) {
        return new Response(
          JSON.stringify({
            success: false,
            errorMessage: "Custom checkout failure from filter",
            errorCode: "CHECKOUT_INTERNAL_ERROR",
          }),
          { status: 500, headers: { "content-type": "application/json" } }
        );
      }

      return new Response(null, { status: 204 });
    });

    vi.stubGlobal("fetch", fetchMock);

    // Execute IIFE against DOM
    // eslint-disable-next-line no-new-func
    new Function(postPurchaseScript)();

    // Wait for initial loadUpsells + preview error to settle
    await new Promise((resolvePromise) => setTimeout(resolvePromise, 50));

    // If preview wasn't auto-triggered, click the add button to trigger preview/add
    const addButton = Array.from(document.querySelectorAll("button")).find(
      (btn) => !btn.hasAttribute("data-post-purchase-skip")
    );
    if (addButton && !document.body.textContent?.includes("Custom checkout failure from filter")) {
      addButton.click();
      await new Promise((resolvePromise) => setTimeout(resolvePromise, 50));
    }

    expect(document.body.textContent).toContain("Custom checkout failure from filter");
    expect(document.body.textContent).not.toContain("Request failed.");
  });

  it("XB-06: parses RFC 7807 application/problem+json errors cleanly and sends X-Requested-With: fetch on POST requests", async () => {
    const seenHeaders: Array<{ url: string; method: string; xRequestedWith: string | null }> = [];
    const fetchMock = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      const method = (init?.method ?? "GET").toUpperCase();
      const headers = new Headers(init?.headers);
      seenHeaders.push({ url, method, xRequestedWith: headers.get("X-Requested-With") });

      if (url.endsWith("/api/merchello/checkout/post-purchase/inv-123")) {
        return new Response(
          JSON.stringify({
            invoiceId: "inv-123",
            timeRemainingSeconds: 300,
            savedPaymentMethod: { id: "spm-1", displayLabel: "Visa ending in 4242" },
            suggestions: [
              {
                upsellRuleId: "rule-1",
                heading: "Add a case",
                products: [
                  {
                    productId: "prod-1",
                    name: "Protective Case",
                    sku: "CASE-1",
                    price: 19.99,
                    formattedPrice: "$19.99",
                    availableForPurchase: true,
                    hasVariants: false,
                    variants: [],
                  },
                ],
              },
            ],
          }),
          { status: 200, headers: { "content-type": "application/json" } },
        );
      }

      if (url.endsWith("/api/merchello/checkout/post-purchase/inv-123/preview")) {
        return new Response(
          JSON.stringify({
            type: "https://tools.ietf.org/html/rfc9110#section-15.5.1",
            title: "Validation failed",
            status: 400,
            detail: "Quantity must be positive.",
          }),
          { status: 400, headers: { "content-type": "application/problem+json; charset=utf-8" } },
        );
      }

      return new Response(null, { status: 204 });
    });

    vi.stubGlobal("fetch", fetchMock);

    // eslint-disable-next-line no-new-func
    new Function(postPurchaseScript)();
    await new Promise((resolvePromise) => setTimeout(resolvePromise, 50));

    const addButton = Array.from(document.querySelectorAll("button")).find(
      (btn) => !btn.hasAttribute("data-post-purchase-skip"),
    );
    expect(addButton).toBeTruthy();
    addButton?.click();
    await new Promise((resolvePromise) => setTimeout(resolvePromise, 50));

    expect(document.body.textContent).toContain("Quantity must be positive.");
    expect(document.body.textContent).not.toContain("https://tools.ietf.org");
    expect(document.body.textContent).not.toContain('"title"');

    const skipButton = document.querySelector<HTMLButtonElement>("[data-post-purchase-skip]");
    skipButton?.click();
    await new Promise((resolvePromise) => setTimeout(resolvePromise, 50));

    const previewCall = seenHeaders.find((c) => c.url.endsWith("/preview"));
    const skipCall = seenHeaders.find((c) => c.url.endsWith("/skip"));
    expect(previewCall?.xRequestedWith).toBe("fetch");
    expect(skipCall?.xRequestedWith).toBe("fetch");
  });
});
