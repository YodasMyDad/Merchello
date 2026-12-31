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
  quantity: 1,
  renewalTotal: 14,
  estimatedShippingCost: 4,
  cancelAtPeriodEnd: false,
  isPaused: false,
  shippingAddress: { addressOne: "1 High Street", townCity: "London", postalCode: "SW1A 1AA", countryCode: "GB" },
  capabilities: { supportsPause: false, supportsQuantityChange: true, supportsCancelAtPeriodEnd: false },
};

function priceChange(total: number): Response {
  return new Response(
    JSON.stringify({
      error: "Each renewal would cost more.",
      currentRenewalTotal: 14,
      formattedCurrentRenewalTotal: "£14.00",
      newRenewalTotal: total,
      formattedNewRenewalTotal: `£${total}.00`,
      currencyCode: "GBP",
    }),
    { status: 409 },
  );
}

const saved = (): Response => new Response(JSON.stringify(subscription), { status: 200 });

async function openAddressForm(answers: Response[]): Promise<{ el: HTMLElement; saves: Record<string, unknown>[] }> {
  const saves: Record<string, unknown>[] = [];
  vi.stubGlobal(
    "fetch",
    vi.fn().mockImplementation((input: RequestInfo | URL, init?: RequestInit) => {
      const url = String(input);
      if (url.endsWith("/shipping-address")) {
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
  await vi.waitFor(() => expect(findButton("Address")).toBeDefined());
  Array.from(el.shadowRoot!.querySelectorAll<HTMLButtonElement>("article.card button"))
    .find((b) => b.textContent?.includes("Address"))!
    .click();
  await vi.waitFor(() => expect(form(el)).toBeTruthy());
  return { el, saves };
}

const form = (el: HTMLElement): HTMLFormElement | null =>
  el.shadowRoot?.querySelector<HTMLFormElement>("[data-testid='sub-edit-shipping-address']") ?? null;
const question = (el: HTMLElement): string =>
  (el.shadowRoot?.querySelector("[data-testid='sub-address-price-change']")?.textContent ?? "").replace(/\s+/g, " ").trim();
const submitText = (el: HTMLElement): string => form(el)?.querySelector("button[type='submit']")?.textContent?.trim() ?? "";
const submit = (el: HTMLElement): boolean => form(el)!.dispatchEvent(new Event("submit", { cancelable: true }));

describe("account portal: a delivery address that makes renewals cost more", () => {
  afterEach(() => {
    vi.unstubAllGlobals();
    document.body.innerHTML = "";
  });

  it("shows the new total and saves only after the customer agrees", async () => {
    const { el, saves } = await openAddressForm([priceChange(19), saved()]);

    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("from £14.00 to £19.00"));
    expect(submitText(el)).toContain("£19.00");
    expect(saves).toHaveLength(1);
    expect(saves[0]).not.toHaveProperty("confirmedRenewalTotal");

    submit(el);
    await vi.waitFor(() => expect(form(el)).toBeNull());
    expect(saves[1]!.confirmedRenewalTotal).toBe(19);
  });

  it("asks again after the address is edited", async () => {
    const { el, saves } = await openAddressForm([priceChange(19), priceChange(24)]);
    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("£19.00"));

    const postcode = form(el)!.querySelector<HTMLInputElement>("#sub-addr-postal-sub-1")!;
    postcode.value = "BT1 1AA";
    postcode.dispatchEvent(new Event("input"));
    await vi.waitFor(() => expect(question(el)).toBe(""));
    expect(submitText(el)).toBe("Save Address");

    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("£24.00"));
    expect(saves[1]).not.toHaveProperty("confirmedRenewalTotal");
  });

  it("asks again when the price changed in the meantime", async () => {
    const { el, saves } = await openAddressForm([priceChange(19), priceChange(24), saved()]);
    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("£19.00"));
    submit(el);
    await vi.waitFor(() => expect(question(el)).toContain("£24.00"));
    submit(el);
    await vi.waitFor(() => expect(form(el)).toBeNull());

    expect(saves.map((save) => save.confirmedRenewalTotal)).toEqual([undefined, 19, 24]);
  });

  it("asks nothing when the price stays the same", async () => {
    const { el, saves } = await openAddressForm([saved()]);
    submit(el);
    await vi.waitFor(() => expect(form(el)).toBeNull());

    expect(saves).toHaveLength(1);
  });
});
