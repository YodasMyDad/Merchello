import { beforeEach, describe, expect, it, vi } from "vitest";
import { InvoicePaymentStatus, type OrderDetailDto } from "@orders/types/order.types.js";

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      consumeContext(): void {}
      observe(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
    UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({
  UMB_WORKSPACE_CONTEXT: Symbol("UMB_WORKSPACE_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: {} }));

import { render } from "@umbraco-cms/backoffice/external/lit";
import { MerchelloShipmentsViewElement } from "@orders/components/shipments-view.element.js";
import { MerchelloFulfillmentModalElement } from "@orders/modals/fulfillment-modal.element.js";
import { getShippingWarningState } from "@orders/utils/shipping-warning.utils.js";

interface WithWarning {
  _renderOutstandingPaymentWarning(): unknown;
}

function getWarning(element: unknown): string {
  const container = document.createElement("div");
  render((element as WithWarning)._renderOutstandingPaymentWarning(), container);
  return (container.textContent ?? "").replace(/\s+/g, " ").trim();
}

describe("warning before an order is shipped", () => {
  const order = {
    balanceDue: 0,
    paymentStatus: InvoicePaymentStatus.Refunded,
    paymentStatusDisplay: "Refunded",
    canRecordPayment: false,
    isCancelled: false,
    currencyCode: "USD",
    currencySymbol: "$",
  } as OrderDetailDto;
  let changed: OrderDetailDto;

  beforeEach(() => {
    changed = { ...order };
  });

  function getWarnings(): string[] {
    const view = new MerchelloShipmentsViewElement();
    (view as unknown as { _syncPaymentState(order: OrderDetailDto): void })._syncPaymentState(changed);
    const modal = new MerchelloFulfillmentModalElement();
    modal.data = { invoiceId: "inv", ...getShippingWarningState(changed), balanceDue: changed.balanceDue, currencyCode: "USD", currencySymbol: "$" };
    return [getWarning(view), getWarning(modal)];
  }

  it.each([0, 9])("says that a refunded order was refunded, without an amount, also with an item added later (%s)", (balanceDue) => {
    changed = { ...order, balanceDue };
    for (const warning of getWarnings()) {
      expect(warning).toContain("This order was refunded in full");
      expect(warning).not.toContain("$");
      expect(warning).not.toContain("outstanding");
    }
  });

  it("still says how much is due on an unpaid order", () => {
    changed = { ...order, balanceDue: 60, paymentStatus: InvoicePaymentStatus.PartiallyPaid };
    for (const warning of getWarnings()) {
      expect(warning).toContain("Outstanding balance: $60.00.");
      expect(warning).not.toContain("refunded in full");
    }
  });

  it("is absent on a paid order", () => {
    changed = { ...order, paymentStatus: InvoicePaymentStatus.Paid };
    expect(getWarnings()).toEqual(["", ""]);
  });
});
