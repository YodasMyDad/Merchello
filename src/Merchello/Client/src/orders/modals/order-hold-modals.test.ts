import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  placeOrderHold: vi.fn(),
  releaseOrderHold: vi.fn(),
  assignOrderCustomStatus: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => ({
  html: (strings: TemplateStringsArray, ...values: unknown[]) => ({ strings: [...strings], values }),
  css: () => "",
  nothing: null,
  customElement: (tagName: string) => (target: CustomElementConstructor) => {
    if (!customElements.get(tagName)) customElements.define(tagName, target);
    return target;
  },
  state: () => () => {},
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UmbModalToken: class {},
  UmbModalBaseElement: class extends HTMLElement {
    data: unknown;
    value: unknown;
    modalContext = { submit: vi.fn(), reject: vi.fn() };
    override get isConnected(): boolean {
      return true;
    }
    _rejectModal(): void {
      this.modalContext.reject();
    }
  },
}));

vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: apiMocks }));

import { MerchelloCustomStatusModalElement } from "@orders/modals/custom-status-modal.element.js";
import { MerchelloOrderHoldModalElement } from "@orders/modals/order-hold-modal.element.js";
import { followModal } from "@orders/utils/follow-modal.js";
import {
  OrderStatus,
  type CustomOrderStatusDto,
  type FulfillmentOrderDto,
  type OrderHoldDto,
} from "@orders/types/order.types.js";

interface Internals {
  modalContext: { submit: ReturnType<typeof vi.fn> };
  _reason: string;
  _handleConfirm: () => Promise<void>;
  _assign: (isOrderStatusChanged: boolean) => Promise<void>;
}

const internals = (modal: unknown): Internals => modal as Internals;

/** Everything a template shows, as one text. */
function textOf(template: unknown): string {
  if (Array.isArray(template)) return template.map(textOf).join(" ");
  if (template && typeof template === "object" && "strings" in template) {
    const { strings, values } = template as { strings: string[]; values: unknown[] };
    return strings.map((part, i) => part + textOf(values[i])).join("");
  }
  return typeof template === "string" ? template : "";
}

const heldBy = (hold: Partial<OrderHoldDto> = {}): OrderHoldDto => ({
  version: "2026-01-01T10:00:00Z",
  source: "Dispute",
  reason: "Payment disputed",
  releaseStatus: OrderStatus.ReadyToFulfill,
  releaseStatusLabel: "Ready to Fulfill",
  submitsToFulfilmentProvider: false,
  warnings: [],
  ...hold,
});

const orderWith = (order: Partial<FulfillmentOrderDto>): FulfillmentOrderDto =>
  ({ id: "order-1", status: OrderStatus.OnHold, statusLabel: "On Hold", ...order }) as FulfillmentOrderDto;

describe("order hold modal", () => {
  beforeEach(() => vi.clearAllMocks());

  function openModal(action: "place" | "release", order: FulfillmentOrderDto): MerchelloOrderHoldModalElement {
    const modal = new MerchelloOrderHoldModalElement();
    modal.data = { action, order };
    return modal;
  }

  it("shows every warning before a risky release, and sends back what it showed", async () => {
    const modal = openModal("release", orderWith({ hold: heldBy({ warnings: ["OpenDispute", "MissingStock"] }) }));
    const text = textOf(modal.render());
    expect(text).toContain("The dispute is still open");
    expect(text).toContain("not enough stock");
    expect(text).toContain("Release anyway");

    apiMocks.releaseOrderHold.mockResolvedValue({ data: { statusLabel: "Ready to Fulfill" } });
    internals(modal)._reason = "  Bank confirmed  ";
    await internals(modal)._handleConfirm();

    expect(apiMocks.releaseOrderHold).toHaveBeenCalledWith("order-1", {
      holdVersion: "2026-01-01T10:00:00Z",
      acknowledgedWarnings: ["OpenDispute", "MissingStock"],
      reason: "Bank confirmed",
    });
    expect(modal.value).toEqual({ statusLabel: "Ready to Fulfill" });
    expect(internals(modal).modalContext.submit).toHaveBeenCalledOnce();
  });

  it("says when the release sends the order to its provider, and does not warn without a risk", () => {
    const text = textOf(
      openModal(
        "release",
        orderWith({ fulfilmentProviderName: "ShipBob", hold: heldBy({ submitsToFulfilmentProvider: true }) }),
      ).render(),
    );
    expect(text).toContain("sent to ShipBob at once");
    expect(text).not.toContain("Release anyway");
    expect(text).not.toContain("warning-box");
  });

  it("does nothing without a reason, and asks only once on a double click", async () => {
    const modal = openModal("release", orderWith({ hold: heldBy() }));
    internals(modal)._reason = "   ";
    await internals(modal)._handleConfirm();
    expect(apiMocks.releaseOrderHold).not.toHaveBeenCalled();

    apiMocks.releaseOrderHold.mockResolvedValue({ data: { statusLabel: "Processing" } });
    internals(modal)._reason = "Checked";
    await Promise.all([internals(modal)._handleConfirm(), internals(modal)._handleConfirm()]);
    expect(apiMocks.releaseOrderHold).toHaveBeenCalledOnce();
  });

  it("asks to reload when the order changed, and cannot be sent again", async () => {
    const modal = openModal("release", orderWith({ hold: heldBy() }));
    apiMocks.releaseOrderHold.mockResolvedValue({ error: new Error("Conflict"), statusCode: 409 });
    internals(modal)._reason = "Checked";
    await internals(modal)._handleConfirm();

    expect(textOf(modal.render())).toContain("This order changed since you opened it");
    expect(internals(modal).modalContext.submit).not.toHaveBeenCalled();
    await internals(modal)._handleConfirm();
    expect(apiMocks.releaseOrderHold).toHaveBeenCalledOnce();
  });

  it("shows another error and lets staff try again", async () => {
    const modal = openModal("place", orderWith({ status: OrderStatus.Processing, fulfilmentProviderReference: "SB-1", fulfilmentProviderName: "ShipBob" }));
    expect(textOf(modal.render())).toContain("ShipBob already has this order");
    expect(textOf(modal.render())).toContain("A hold does not stop gift cards or subscriptions");
    apiMocks.placeOrderHold.mockResolvedValueOnce({ error: new Error("Server unavailable"), statusCode: 500 });
    internals(modal)._reason = "Wait";
    await internals(modal)._handleConfirm();
    expect(textOf(modal.render())).toContain("Server unavailable");

    apiMocks.placeOrderHold.mockResolvedValueOnce({ data: { statusLabel: "On Hold" } });
    await internals(modal)._handleConfirm();
    expect(apiMocks.placeOrderHold).toHaveBeenLastCalledWith("order-1", { reason: "Wait" });
    expect(modal.value).toEqual({ statusLabel: "On Hold" });
  });
});

describe("followModal", () => {
  const answer = { error: new Error("Conflict"), statusCode: 409 };
  const closed = (): Promise<never> => Promise.reject(new Error("closed"));

  it("has nothing to follow when the dialog is closed without a request", async () => {
    expect(await followModal(closed)).toEqual({ value: undefined, response: undefined, isAnswerUnseen: false });
  });

  it("waits for the answer when the dialog is closed during the request", async () => {
    let finish: (response: typeof answer) => void = () => {};
    const followed = followModal<unknown, typeof answer>((onRequest) => {
      onRequest(new Promise((resolve) => (finish = resolve)));
      return closed();
    });
    await new Promise((resolve) => setTimeout(resolve));
    finish(answer);
    expect(await followed).toEqual({ value: undefined, response: answer, isAnswerUnseen: true });
  });

  it("returns a refusal the dialog has already shown", async () => {
    const followed = await followModal<unknown, typeof answer>(async (onRequest) => {
      const request = Promise.resolve(answer);
      onRequest(request);
      await request;
      await new Promise((resolve) => setTimeout(resolve));
      throw new Error("closed");
    });
    expect(followed).toEqual({ value: undefined, response: answer, isAnswerUnseen: false });
  });

  it("gives the page every request of both dialogs", async () => {
    const onRequest = vi.fn();
    const hold = new MerchelloOrderHoldModalElement();
    hold.data = { action: "place", order: orderWith({}), onRequest };
    internals(hold)._reason = "Wait";
    apiMocks.placeOrderHold.mockResolvedValue(answer);
    await internals(hold)._handleConfirm();
    const custom = new MerchelloCustomStatusModalElement();
    custom.data = { order: orderWith({}), customStatus: { id: "status-1" } as CustomOrderStatusDto, onRequest };
    apiMocks.assignOrderCustomStatus.mockResolvedValue({ data: {} });
    await internals(custom)._assign(false);

    expect(onRequest).toHaveBeenCalledTimes(2);
    expect(await onRequest.mock.calls[0][0]).toBe(answer);
  });
});

describe("custom status modal", () => {
  beforeEach(() => vi.clearAllMocks());

  function openModal(order: Partial<FulfillmentOrderDto>, mapped: Partial<CustomOrderStatusDto>): MerchelloCustomStatusModalElement {
    const modal = new MerchelloCustomStatusModalElement();
    modal.data = {
      order: orderWith(order),
      customStatus: { id: "status-1", name: "Packing", ...mapped } as CustomOrderStatusDto,
    };
    return modal;
  }

  const ready = { status: OrderStatus.ReadyToFulfill, statusLabel: "Ready to Fulfill" };
  const processing = { mappedOrderStatus: OrderStatus.Processing, mappedOrderStatusLabel: "Processing" };

  it.each([true, false])("changes the order status only when staff choose it (%s)", async (isOrderStatusChanged) => {
    const modal = openModal(ready, processing);
    expect(textOf(modal.render())).toContain("Change the order status too");
    apiMocks.assignOrderCustomStatus.mockResolvedValue({ data: {} });

    await internals(modal)._assign(isOrderStatusChanged);

    expect(apiMocks.assignOrderCustomStatus).toHaveBeenCalledWith("order-1", {
      customOrderStatusId: "status-1",
      syncMappedOrderStatus: isOrderStatusChanged,
      expectedOrderStatus: OrderStatus.ReadyToFulfill,
    });
    expect(modal.value).toEqual({ isOrderStatusChanged });
  });

  it("does not offer to end a hold, because that would skip its warnings", () => {
    const text = textOf(openModal({}, processing).render());
    expect(text).toContain("use Release hold");
    expect(text).toContain("Change the label only");
    expect(text).not.toContain("Change the order status too");
  });

  it("explains that a held order can be cancelled this way", () => {
    const text = textOf(openModal({}, { mappedOrderStatus: OrderStatus.Cancelled, mappedOrderStatusLabel: "Cancelled" }).render());
    expect(text).toContain("the order is cancelled and its stock is released");
    expect(text).toContain("Change the order status too");
  });

  it("stays open with the message when the change is refused", async () => {
    const modal = openModal(ready, processing);
    apiMocks.assignOrderCustomStatus.mockResolvedValue({ error: new Error("Cannot transition order") });

    await internals(modal)._assign(true);

    expect(textOf(modal.render())).toContain("Cannot transition order");
    expect(internals(modal).modalContext.submit).not.toHaveBeenCalled();
  });
});
