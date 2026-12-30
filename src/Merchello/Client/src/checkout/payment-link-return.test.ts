import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient, type PaymentReturnResponse } from "./api/checkout-api.js";
import "./components/merchello-payment-return.js";
import type { MerchelloPaymentReturnElement } from "./components/merchello-payment-return.js";

describe("a visitor who comes back from the gateway in a browser that the checkout does not know", () => {
  beforeEach(() => vi.useFakeTimers());

  afterEach(() => {
    document.body.innerHTML = "";
    vi.restoreAllMocks();
    vi.useRealTimers();
  });

  async function openPage(result: PaymentReturnResponse): Promise<{ page: MerchelloPaymentReturnElement; checks: () => number }> {
    const check = vi.spyOn(CheckoutApiClient.prototype, "checkPaymentReturn").mockResolvedValue(result);
    const page = document.createElement("merchello-payment-return") as MerchelloPaymentReturnElement;
    document.body.appendChild(page);
    await vi.advanceTimersByTimeAsync(40_000);
    await page.updateComplete;
    return { page, checks: () => check.mock.calls.length };
  }

  it.each([
    { success: true, title: "Thank you" },
    { success: false, title: "We can't show your order here" },
  ])("is told '$title' and not to pay again", async ({ success, title }) => {
    const { page, checks } = await openPage({ success, isUnknownVisitor: true, message: "Unable to verify payment ownership." });

    expect(page.querySelector("h1")?.textContent?.trim()).toBe(title);
    expect(page.textContent).toContain("don't need to pay again");
    expect(page.textContent).not.toContain("Payment Failed");
    expect(page.textContent).not.toContain("ownership");
    expect(page.querySelector('a[href*="/payment"]')).toBeNull();
    expect(page.querySelector('[role="alert"]')).toBeNull();
    expect(checks(), "asking again changes nothing").toBe(1);
  });

  it("still shows a payment that failed in the shopper's own browser", async () => {
    const { page } = await openPage({ success: false, message: "Your payment was not completed." });

    expect(page.textContent).toContain("Payment Failed");
    expect(page.querySelector('a[href*="/payment"]')).not.toBeNull();
  });
});
