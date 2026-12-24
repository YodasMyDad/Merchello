import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DiscountPreviewDto } from "@orders/types/order.types.js";
import { DiscountValueType } from "@orders/types/order.types.js";

const mocks = vi.hoisted(() => ({
  api: { getInvoiceForEdit: vi.fn(), getTaxGroups: vi.fn(), previewInvoiceEdit: vi.fn() },
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_MODAL_MANAGER_CONTEXT: Symbol("modal"),
    UMB_CONFIRM_MODAL: Symbol("confirm"),
    UmbModalToken: class {},
    UmbModalBaseElement: class extends LitElement {
      data = { invoiceId: "inv-1" };
      consumeContext(): void {}
    },
  };
});
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: mocks.api }));
vi.mock("@shared/components/line-item-identity.element.js", () => ({}));

import { MerchelloEditOrderModalElement } from "@orders/modals/edit-order-modal.element.js";

const promotion = (id: string, name: string, amount: number): object => ({
  id, name, amount, type: DiscountValueType.FixedAmount, value: amount, reason: null, isVisibleToCustomer: true,
});
const preview = (discounts?: DiscountPreviewDto[]): object => ({ data: { lineItems: [], warnings: [], discounts } });

async function open(): Promise<MerchelloEditOrderModalElement> {
  const modal = new MerchelloEditOrderModalElement();
  document.body.append(modal);
  await vi.waitFor(() => expect(modal.shadowRoot!.querySelector(".order-discounts-section")).not.toBeNull());
  return modal;
}

const box = (modal: HTMLElement): string =>
  modal.shadowRoot!.querySelector(".order-discounts-section")!.textContent!.replace(/\s+/g, " ");
const line = (modal: HTMLElement): string => modal.shadowRoot!.querySelector(".line-item")!.textContent!.replace(/\s+/g, " ");

describe("discounts in the edit order window", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.getInvoiceForEdit.mockResolvedValue({
      data: {
        id: "inv-1",
        canEdit: true,
        currencyCode: "GBP",
        currencySymbol: "£",
        storeCurrencyCode: "GBP",
        orderDiscounts: [promotion("d1", "Ten percent", 12), promotion("d2", "Goodwill", 5)],
        orders: [{
          id: "o1",
          shippingCost: 0,
          lineItems: [{ id: "l1", orderId: "o1", name: "Hoodie", amount: 60, quantity: 2, discounts: [promotion("d3", "Hoodie sale", 8)] }],
        }],
      },
    });
  });
  afterEach(() => document.body.replaceChildren());

  it("shows the previewed amount of every discount, and which one goes", async () => {
    mocks.api.previewInvoiceEdit.mockResolvedValue(preview([
      { id: "d1", amount: 6, value: 6, isRemoved: false },
      { id: "d2", amount: 0, value: 0, isRemoved: true },
      { id: "d3", amount: 4, value: 4, isRemoved: false },
    ]));
    const modal = await open();

    await vi.waitFor(() => expect(box(modal)).toContain("-£6.00"));
    expect(box(modal)).not.toContain("12.00");
    expect(box(modal)).toContain("Goodwill Removed when you save");
    expect(box(modal)).not.toContain("5.00");
    expect(line(modal)).toContain("£4.00");
    expect(line(modal)).not.toContain("£8.00");
  });

  it("shows no old amount while the preview is loading or after it failed", async () => {
    let finish: (result: object) => void = () => {};
    mocks.api.previewInvoiceEdit.mockReturnValue(new Promise((resolve) => (finish = resolve)));
    const modal = await open();
    expect(box(modal)).toContain("...");
    expect(box(modal)).not.toContain("£");

    finish({ error: new Error("No connection") });

    await vi.waitFor(() => expect(box(modal)).toContain("–"));
    expect(box(modal)).not.toContain("£");
  });

  it("shows the stored amounts when the server does not send the list", async () => {
    mocks.api.previewInvoiceEdit.mockResolvedValue(preview());
    const modal = await open();

    await vi.waitFor(() => expect(box(modal)).toContain("-£12.00"));
    expect(line(modal)).toContain("£8.00");
  });
});
