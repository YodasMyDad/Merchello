import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DiscountPreviewDto } from "@orders/types/order.types.js";
import { DiscountValueType } from "@orders/types/order.types.js";

const mocks = vi.hoisted(() => ({
  api: { getInvoiceForEdit: vi.fn(), getTaxGroups: vi.fn(), previewInvoiceEdit: vi.fn() },
  modalManagerToken: Symbol("modal"),
  askToDiscard: vi.fn(),
  reject: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_MODAL_MANAGER_CONTEXT: mocks.modalManagerToken,
    UMB_CONFIRM_MODAL: Symbol("confirm"),
    UmbModalToken: class {},
    UmbModalBaseElement: class extends LitElement {
      data = { invoiceId: "inv-1" };
      modalContext = { reject: mocks.reject };
      consumeContext(token: unknown, callback: (context: unknown) => void): void {
        if (token === mocks.modalManagerToken) callback({ open: () => ({ onSubmit: mocks.askToDiscard }) });
      }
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

async function open(ready = ".order-discounts-section"): Promise<MerchelloEditOrderModalElement> {
  const modal = new MerchelloEditOrderModalElement();
  document.body.append(modal);
  await vi.waitFor(() => expect(modal.shadowRoot!.querySelector(ready)).not.toBeNull());
  return modal;
}

const box = (modal: HTMLElement): string =>
  modal.shadowRoot!.querySelector(".order-discounts-section")!.textContent!.replace(/\s+/g, " ");
const line = (modal: HTMLElement): string => modal.shadowRoot!.querySelector(".line-item")!.textContent!.replace(/\s+/g, " ");

const summary = (modal: HTMLElement): string =>
  modal.shadowRoot!.querySelector(".payment-section")!.textContent!.replace(/\s+/g, " ");

describe("prices in the edit order window", () => {
  afterEach(() => document.body.replaceChildren());

  const invoiceForExemptBuyer = {
    id: "inv-1",
    canEdit: true,
    currencyCode: "GBP",
    currencySymbol: "£",
    storeCurrencyCode: "GBP",
    pricesIncludeTax: true,
    subTotal: 144, discountTotal: 12, adjustedSubTotal: 110,
    shownSubTotal: 120, shownDiscountTotal: 10, shownAdjustedSubTotal: 110, shownShippingTotal: 0, shownPaymentFee: 0, adjustmentsAfterTax: 0,
    total: 110,
    orderDiscounts: [],
    orders: [{
      id: "o1",
      shippingCost: 0,
      lineItems: [
        { id: "l1", orderId: "o1", name: "Hoodie", lineItemType: "Product", amount: 60, shownAmount: 50, quantity: 2, discounts: [] },
        { id: "l2", orderId: "o1", name: "Gift card", lineItemType: "GiftCard", amount: 24, shownAmount: 24, quantity: 1, discounts: [], canEdit: false, canRemove: false, canEditDiscount: false },
      ],
    }],
  };

  it("shows prices, discount and subtotal that add up to the total, before and after the preview", async () => {
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.getInvoiceForEdit.mockResolvedValue({ data: invoiceForExemptBuyer });
    let finish: (result: object) => void = () => {};
    mocks.api.previewInvoiceEdit.mockReturnValue(new Promise((resolve) => (finish = resolve)));
    const modal = await open(".line-item");

    expect(line(modal)).toContain("£50.00");
    expect(line(modal)).not.toContain("£60.00");
    expect(summary(modal)).toContain("Subtotal £120.00");
    expect(summary(modal)).toContain("-£10.00");

    finish({
      data: {
        ...invoiceForExemptBuyer,
        shownSubTotal: 121, shownDiscountTotal: 11,
        warnings: [],
        lineItems: [{ id: "l1", calculatedTotal: 120, discountedUnitPrice: 60, shownUnitPrice: 48.5, shownTotal: 97, shownDiscountedUnitPrice: 48.5 }],
      },
    });

    await vi.waitFor(() => expect(line(modal)).toContain("£97.00"));
    expect(line(modal)).toContain("£48.50");
    expect(summary(modal)).toContain("Subtotal £121.00");
    expect(summary(modal)).toContain("Tax (included)");
  });

  it("shows the payment fee and the shipping tax that the prices do not hold, so that the rows add up", async () => {
    const withShipping = {
      ...invoiceForExemptBuyer,
      shippingTotal: 10, shownShippingTotal: 12, shownPaymentFee: 3, tax: 22, total: 125,
      orders: [{ ...invoiceForExemptBuyer.orders[0], shippingCost: 10 }],
    };
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.getInvoiceForEdit.mockResolvedValue({ data: withShipping });
    mocks.api.previewInvoiceEdit.mockResolvedValue({ data: { ...withShipping, warnings: [], lineItems: [] } });
    const modal = await open(".shipping-tax-row");

    expect(summary(modal)).toContain("Tax on shipping £2.00");
    expect(summary(modal)).toContain("Payment Fee £3.00");
    expect(summary(modal)).not.toContain("Adjustments");
  });

  it("shows what was added or taken off after tax, before and after the preview", async () => {
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.getInvoiceForEdit.mockResolvedValue({ data: { ...invoiceForExemptBuyer, adjustmentsAfterTax: 2.5, total: 112.5 } });
    let finish: (result: object) => void = () => {};
    mocks.api.previewInvoiceEdit.mockReturnValue(new Promise((resolve) => (finish = resolve)));
    const modal = await open(".line-item");

    expect(summary(modal)).toMatch(/Tax \(included\).* Adjustments £2\.50 .*Total £112\.50/);

    finish({ data: { ...invoiceForExemptBuyer, adjustmentsAfterTax: -1.25, total: 108.75, warnings: [], lineItems: [] } });

    await vi.waitFor(() => expect(summary(modal)).toMatch(/Adjustments -£1\.25 .*Total £108\.75/));
  });

  it.each([true, false])("says that added items cannot be charged on an order that was refunded in full (%s)", async (isRefundedInFull) => {
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.getInvoiceForEdit.mockResolvedValue({ data: invoiceForExemptBuyer });
    mocks.api.previewInvoiceEdit.mockResolvedValue({ data: { ...invoiceForExemptBuyer, warnings: [], lineItems: [] } });
    const modal = new MerchelloEditOrderModalElement();
    modal.data = { invoiceId: "inv-1", isRefundedInFull };
    document.body.append(modal);
    await vi.waitFor(() => expect(modal.shadowRoot!.querySelector(".line-item")).not.toBeNull());

    const notice = modal.shadowRoot!.querySelector(".payment-impact-banner.refunded")?.textContent ?? "";
    expect(notice.includes("This order was refunded in full")).toBe(isRefundedInFull);
    expect(notice.includes("cannot be charged on this order")).toBe(isRefundedInFull);
  });

  it("shows gift cards, but does not let staff change them", async () => {
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.getInvoiceForEdit.mockResolvedValue({ data: invoiceForExemptBuyer });
    mocks.api.previewInvoiceEdit.mockResolvedValue({ data: { ...invoiceForExemptBuyer, warnings: [], lineItems: [] } });
    const modal = await open(".line-item");

    const giftCard = modal.shadowRoot!.querySelectorAll(".line-item")[1];
    expect(giftCard.textContent).toContain("£24.00");
    expect(giftCard.querySelectorAll("uui-input:not([disabled])").length).toBe(0);
    expect(giftCard.innerHTML).toContain("Gift cards cannot be changed here");
  });
});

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
      { id: "d1", amount: 6, value: 6, shownAmount: 6, shownValue: 6, isRemoved: false },
      { id: "d2", amount: 0, value: 0, shownAmount: 0, shownValue: 0, isRemoved: true },
      { id: "d3", amount: 4, value: 4, shownAmount: 4, shownValue: 4, isRemoved: false },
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

describe("closing the edit order window with Escape", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.api.getTaxGroups.mockResolvedValue({ data: [] });
    mocks.api.previewInvoiceEdit.mockResolvedValue(preview());
    mocks.api.getInvoiceForEdit.mockResolvedValue({
      data: {
        id: "inv-1", canEdit: true, currencyCode: "GBP", currencySymbol: "£", storeCurrencyCode: "GBP", orderDiscounts: [],
        orders: [{
          id: "o1",
          shippingCost: 0,
          lineItems: ["l1", "l2"].map((id) => ({ id, orderId: "o1", name: `Black ${id}`, productRootName: "Hoodie", amount: 60, quantity: 2, discounts: [], canRemove: true })),
        }],
      },
    });
  });
  afterEach(() => document.body.replaceChildren());

  /** The dialog as Umbraco builds it: the window in a sidebar, inside the shadow root of the modal. */
  async function openInDialog(): Promise<{ modal: MerchelloEditOrderModalElement; pressEscape: () => boolean }> {
    const host = document.createElement("div");
    const sidebar = document.createElement("uui-modal-sidebar");
    const modal = new MerchelloEditOrderModalElement();
    const closed = vi.fn();
    sidebar.append(modal);
    sidebar.addEventListener("uui:modal-close", closed);
    host.attachShadow({ mode: "open" }).append(sidebar);
    document.body.append(host);
    await vi.waitFor(() => expect(modal.shadowRoot!.querySelector(".line-item")).not.toBeNull());
    return {
      modal,
      pressEscape: () => {
        closed.mockClear();
        sidebar.dispatchEvent(new CustomEvent("uui:modal-close", { cancelable: true }));
        return closed.mock.calls.length > 0;
      },
    };
  }

  const removeFirstLine = async (modal: MerchelloEditOrderModalElement): Promise<void> => {
    (modal as unknown as { _lineItems: { isRemoved: boolean }[] })._lineItems[0].isRemoved = true;
    modal.requestUpdate();
    await modal.updateComplete;
  };

  it("closes at once when nothing changed", async () => {
    const { pressEscape } = await openInDialog();
    expect(pressEscape()).toBe(true);
    expect(mocks.askToDiscard).not.toHaveBeenCalled();
  });

  it("asks once when there are changes, and stays open when staff keep editing", async () => {
    const { modal, pressEscape } = await openInDialog();
    await removeFirstLine(modal);
    let keepEditing: () => void = () => {};
    mocks.askToDiscard.mockReturnValue(new Promise((_, reject) => (keepEditing = () => reject(new Error("no")))));

    expect(pressEscape()).toBe(false);
    expect(pressEscape()).toBe(false);
    expect(mocks.askToDiscard).toHaveBeenCalledTimes(1);

    keepEditing();
    await new Promise((resolve) => setTimeout(resolve));
    expect(mocks.reject).not.toHaveBeenCalled();
  });

  it("does not ask when a window on top of it closes", async () => {
    const { modal } = await openInDialog();
    await removeFirstLine(modal);
    const other = document.createElement("uui-modal-dialog");
    modal.closest("uui-modal-sidebar")!.parentNode!.append(other);
    const event = new CustomEvent("uui:modal-close", { cancelable: true });
    other.dispatchEvent(event);

    expect(event.defaultPrevented).toBe(false);
    expect(mocks.askToDiscard).not.toHaveBeenCalled();
  });

  it("names a removed line by its product and variant", async () => {
    const { modal } = await openInDialog();
    await removeFirstLine(modal);
    expect(modal.shadowRoot!.querySelector(".removed-item-name")!.textContent).toBe("Hoodie — Black l1");
  });

  it("stays open while it saves, so staff see the answer", async () => {
    const { modal, pressEscape } = await openInDialog();
    await removeFirstLine(modal);
    (modal as unknown as { _isSaving: boolean })._isSaving = true;

    expect(pressEscape()).toBe(false);
    expect(mocks.askToDiscard).not.toHaveBeenCalled();
    expect(mocks.reject).not.toHaveBeenCalled();
  });

  it("closes after staff discard the changes", async () => {
    const { modal, pressEscape } = await openInDialog();
    await removeFirstLine(modal);
    mocks.askToDiscard.mockResolvedValue(undefined);

    expect(pressEscape()).toBe(false);
    await vi.waitFor(() => expect(mocks.reject).toHaveBeenCalled());
    expect(pressEscape()).toBe(true);
  });

  it("keeps every line with its own picture when a line is removed", async () => {
    const { modal } = await openInDialog();
    const second = modal.shadowRoot!.querySelectorAll(".line-item")[1];
    await removeFirstLine(modal);

    expect(modal.shadowRoot!.querySelectorAll(".items-list .line-item")[0]).toBe(second);
  });
});
