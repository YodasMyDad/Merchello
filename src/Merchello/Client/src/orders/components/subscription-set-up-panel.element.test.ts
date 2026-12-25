import { afterEach, describe, expect, it, vi } from "vitest";

const api = vi.hoisted(() => ({ getSubscriptionSetUp: vi.fn(), setUpSubscription: vi.fn() }));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));
vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: new (...args: never[]) => HTMLElement) =>
    class extends base {
      consumeContext(): void {}
    },
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));

import "@orders/components/subscription-set-up-panel.element.js";
import type { MerchelloSubscriptionSetUpPanelElement } from "@orders/components/subscription-set-up-panel.element.js";
import type { SubscriptionSetUpLineDto } from "@subscriptions/types/subscription.types.js";

const line = {
  lineItemId: "line-1",
  name: "Coffee",
  quantity: 1,
  statusLabel: "Not set up",
  statusCssClass: "danger",
  message: "The card was declined.",
  canSetUp: true,
  requiresProviderCheck: false,
} as SubscriptionSetUpLineDto;

async function show(row: SubscriptionSetUpLineDto | null, canSetUp = true): Promise<MerchelloSubscriptionSetUpPanelElement> {
  api.getSubscriptionSetUp.mockResolvedValue({ data: { lines: row ? [row] : [] } });
  const el = document.createElement("merchello-subscription-set-up-panel") as MerchelloSubscriptionSetUpPanelElement;
  el.invoiceId = "invoice-1";
  el.canSetUp = canSetUp;
  document.body.appendChild(el);
  await vi.waitFor(() => expect(api.getSubscriptionSetUp).toHaveBeenCalled());
  await new Promise((resolve) => setTimeout(resolve));
  await el.updateComplete;
  return el;
}

const button = (el: HTMLElement): HTMLButtonElement | null | undefined => el.shadowRoot?.querySelector("uui-button") as HTMLButtonElement | null;

describe("merchello-subscription-set-up-panel", () => {
  afterEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = "";
  });

  it("stays away when every subscription was set up", async () => {
    const el = await show(null);
    expect(el.shadowRoot?.querySelector("section")).toBeNull();
  });

  it("shows why a subscription is missing, and sets it up", async () => {
    const el = await show(line);
    expect(el.shadowRoot?.textContent).toContain("The card was declined.");
    api.setUpSubscription.mockResolvedValue({ data: { lines: [] } });

    button(el)!.click();
    await vi.waitFor(() => expect(el.shadowRoot?.querySelector("section")).toBeNull());

    expect(api.setUpSubscription).toHaveBeenCalledWith("invoice-1", "line-1", false);
  });

  it("waits until staff have looked at the provider when the answer was unclear", async () => {
    const el = await show({ ...line, requiresProviderCheck: true });
    expect(button(el)!.hasAttribute("disabled")).toBe(true);

    const checkbox = el.shadowRoot!.querySelector("uui-checkbox")!;
    checkbox.checked = true;
    checkbox.dispatchEvent(new Event("change"));
    await el.updateComplete;

    expect(button(el)!.hasAttribute("disabled")).toBe(false);
  });

  it("offers nothing to staff who may only look", async () => {
    const el = await show(line, false);
    expect(el.shadowRoot?.textContent).toContain("Coffee");
    expect(button(el)).toBeNull();
  });
});
