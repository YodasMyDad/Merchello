import { afterEach, describe, expect, it, vi } from "vitest";
import "./account-portal.element.js";
import type { MerchelloAccountPortalElement } from "./account-portal.element.js";

const subscription = {
  id: "sub-1",
  planName: "Coffee",
  paymentProviderAlias: "stripe",
  status: "Active",
  statusLabel: "Active",
  billingInterval: "Monthly",
  billingIntervalCount: 1,
  amount: 10,
  currencyCode: "GBP",
  quantity: 2,
  renewalTotal: 24,
  estimatedShippingCost: 4,
  cancelAtPeriodEnd: false,
  isPaused: false,
  capabilities: { supportsPause: false, supportsQuantityChange: true, supportsCancelAtPeriodEnd: false },
};

function priceChange(total: number): Response {
  return new Response(
    JSON.stringify({
      error: "Each renewal would cost more.",
      currentRenewalTotal: 24,
      formattedCurrentRenewalTotal: "£24.00",
      newRenewalTotal: total,
      formattedNewRenewalTotal: `£${total}.00`,
      currencyCode: "GBP",
    }),
    { status: 409 },
  );
}

const saved = (): Response => new Response(JSON.stringify(subscription), { status: 200 });

async function openQuantityForm(answers: Response[]): Promise<{ el: HTMLElement; saves: Record<string, unknown>[] }> {
  const saves: Record<string, unknown>[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/quantity")) {
        saves.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
        return Promise.resolve(answers.shift());
      }
      const body = url.endsWith("/profile")
        ? { customerId: "c", email: "ada@example.com", firstName: "Ada", lastName: "L", acceptsMarketing: false }
        : url.endsWith("/subscriptions")
          ? [subscription]
          : [];
      return Promise.resolve(new Response(JSON.stringify(body), { status: 200 }));
    }),
  );
  const el = document.createElement("merchello-account-portal") as MerchelloAccountPortalElement;
  document.body.appendChild(el);
  const findButton = (text: string): HTMLButtonElement | undefined =>
    Array.from(el.shadowRoot?.querySelectorAll<HTMLButtonElement>("button") ?? []).find((b) => b.textContent?.includes(text));
  await vi.waitFor(() => expect(findButton("Subscriptions")).toBeDefined());
  findButton("Subscriptions")!.click();
  await vi.waitFor(() => expect(findButton("Quantity")).toBeDefined());
  findButton("Quantity")!.click();
  await vi.waitFor(() => expect(form(el)).toBeTruthy());
  return { el, saves };
}

const form = (el: HTMLElement): HTMLFormElement | null =>
  el.shadowRoot?.querySelector<HTMLFormElement>("[data-testid='sub-edit-quantity']") ?? null;
const question = (el: HTMLElement): string =>
  (el.shadowRoot?.querySelector("[data-testid='sub-quantity-price-change']")?.textContent ?? "").replace(/\s+/g, " ").trim();
const submitText = (el: HTMLElement): string => form(el)?.querySelector("button[type='submit']")?.textContent?.trim() ?? "";
const submit = (el: HTMLElement): boolean => form(el)!.dispatchEvent(new Event("submit", { cancelable: true }));

function enter(el: HTMLElement, quantity: number): void {
  const input = form(el)!.querySelector("input")!;
  input.value = String(quantity);
  input.dispatchEvent(new Event("input"));
}

describe("account portal: a higher quantity", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows the new total and saves only after the customer agrees", async () => {
    const { el, saves } = await openQuantityForm([priceChange(34), saved()]);
    enter(el, 3);

    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("from £24.00 to £34.00"));
    expect(submitText(el)).toContain("£34.00");

    submit(el);
    await vi.waitFor(() => expect(form(el)).toBeNull());
    expect(saves).toEqual([
      { quantity: 3, confirmedRenewalTotal: 24 },
      { quantity: 3, confirmedRenewalTotal: 34 },
    ]);
  });

  it("asks again for another quantity", async () => {
    const { el, saves } = await openQuantityForm([priceChange(34), priceChange(44)]);
    enter(el, 3);
    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("£34.00"));

    enter(el, 4);
    await vi.waitFor(() => expect(question(el)).toBe(""));
    expect(submitText(el)).toBe("Save");

    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("£44.00"));
    expect(saves[1]).toEqual({ quantity: 4, confirmedRenewalTotal: 24 });
  });

  it("asks nothing for a lower quantity", async () => {
    const { el, saves } = await openQuantityForm([saved()]);
    enter(el, 1);
    submit(el);
    await vi.waitFor(() => expect(form(el)).toBeNull());

    expect(saves).toEqual([{ quantity: 1 }]);
  });
});
