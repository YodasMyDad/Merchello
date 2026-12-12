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
});
