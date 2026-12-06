import { beforeEach, describe, expect, it, vi } from "vitest";
import type { OrderListItemDto } from "@orders/types/order.types.js";

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (..._args: unknown[]) => "",
    css: (..._args: unknown[]) => "",
    nothing: null,
    customElement: (tagName: string) => (target: CustomElementConstructor) => {
      if (!customElements.get(tagName)) {
        customElements.define(tagName, target);
      }

      return target;
    },
    property: () => (_proto: unknown, _key: string) => {},
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: () => "",
  formatDateTime: () => "",
  formatRelativeDate: () => "",
  formatItemCount: () => "",
}));

vi.mock("@shared/utils/navigation.js", () => ({
  getOrderDetailHref: () => "section/merchello/workspace/merchello-orders/edit/orders/order-1",
}));

vi.mock("@shared/styles/badge.styles.js", () => ({
  badgeStyles: "",
}));

import { MerchelloOrderTableElement } from "@orders/components/order-table.element.js";

function createOrder(): OrderListItemDto {
  return { id: "order-1" } as OrderListItemDto;
}

describe("order table row click behavior", () => {
  beforeEach(() => {
    vi.clearAllMocks();
  });

  it("does not dispatch order-click for anchor clicks", () => {
    const element = new MerchelloOrderTableElement();
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");
    const anchor = document.createElement("a");
    const anchorClickEvent = { composedPath: () => [anchor] } as unknown as Event;

    (element as unknown as { _handleRowClick(e: Event, order: OrderListItemDto): void })._handleRowClick(
      anchorClickEvent,
      createOrder()
    );

    expect(dispatchSpy).not.toHaveBeenCalled();
  });

  it("dispatches order-click once for non-anchor row clicks when clickable", () => {
    const element = new MerchelloOrderTableElement();
    element.clickable = true;
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");
    const rowClickEvent = { composedPath: () => [document.createElement("div")] } as unknown as Event;

    (element as unknown as { _handleRowClick(e: Event, order: OrderListItemDto): void })._handleRowClick(
      rowClickEvent,
      createOrder()
    );

    expect(dispatchSpy).toHaveBeenCalledTimes(1);
    const emittedEvent = dispatchSpy.mock.calls[0][0] as CustomEvent<{ orderId: string }>;
    expect(emittedEvent.type).toBe("order-click");
    expect(emittedEvent.detail.orderId).toBe("order-1");
  });

  it("does not dispatch order-click when table is not clickable", () => {
    const element = new MerchelloOrderTableElement();
    element.clickable = false;
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");
    const rowClickEvent = { composedPath: () => [document.createElement("div")] } as unknown as Event;

    (element as unknown as { _handleRowClick(e: Event, order: OrderListItemDto): void })._handleRowClick(
      rowClickEvent,
      createOrder()
    );

    expect(dispatchSpy).not.toHaveBeenCalled();
  });

  it("ignores Space keydown originating from checkbox controls so checkboxes remain toggleable", () => {
    const element = new MerchelloOrderTableElement();
    element.clickable = true;
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");
    const preventDefault = vi.fn();
    const checkbox = document.createElement("uui-checkbox");
    const keyEvent = {
      key: " ",
      preventDefault,
      composedPath: () => [checkbox],
    } as unknown as KeyboardEvent;

    (element as unknown as { _handleRowKeydown(e: KeyboardEvent, order: OrderListItemDto): void })._handleRowKeydown(
      keyEvent,
      createOrder()
    );

    expect(preventDefault).not.toHaveBeenCalled();
    expect(dispatchSpy).not.toHaveBeenCalled();
  });

  it("ignores Enter keydown originating from anchor links", () => {
    const element = new MerchelloOrderTableElement();
    element.clickable = true;
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");
    const preventDefault = vi.fn();
    const anchor = document.createElement("a");
    const keyEvent = {
      key: "Enter",
      preventDefault,
      composedPath: () => [anchor],
    } as unknown as KeyboardEvent;

    (element as unknown as { _handleRowKeydown(e: KeyboardEvent, order: OrderListItemDto): void })._handleRowKeydown(
      keyEvent,
      createOrder()
    );

    expect(preventDefault).not.toHaveBeenCalled();
    expect(dispatchSpy).not.toHaveBeenCalled();
  });

  it("dispatches order-click on Enter keydown on a non-interactive row target", () => {
    const element = new MerchelloOrderTableElement();
    element.clickable = true;
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");
    const preventDefault = vi.fn();
    const row = document.createElement("div");
    const keyEvent = {
      key: "Enter",
      preventDefault,
      composedPath: () => [row],
    } as unknown as KeyboardEvent;

    (element as unknown as { _handleRowKeydown(e: KeyboardEvent, order: OrderListItemDto): void })._handleRowKeydown(
      keyEvent,
      createOrder()
    );

    expect(preventDefault).toHaveBeenCalledOnce();
    expect(dispatchSpy).toHaveBeenCalledTimes(1);
    expect((dispatchSpy.mock.calls[0][0] as CustomEvent).type).toBe("order-click");
  });

  it("emits sort-change with toggled direction on active sort column and default direction on new column", () => {
    const element = new MerchelloOrderTableElement();
    element.sortBy = "date";
    element.sortDir = "desc";
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");

    (element as unknown as { _handleSortClick(col: "date" | "customer"): void })._handleSortClick("date");
    const firstEvent = dispatchSpy.mock.calls[0][0] as CustomEvent<{ sortBy: string; sortDir: string }>;
    expect(firstEvent.type).toBe("sort-change");
    expect(firstEvent.detail).toEqual({ sortBy: "date", sortDir: "asc" });

    (element as unknown as { _handleSortClick(col: "date" | "customer"): void })._handleSortClick("customer");
    const secondEvent = dispatchSpy.mock.calls[1][0] as CustomEvent<{ sortBy: string; sortDir: string }>;
    expect(secondEvent.detail).toEqual({ sortBy: "customer", sortDir: "asc" });
  });

  it("emits order-link-click on unmodified primary click and skips modified clicks", () => {
    const element = new MerchelloOrderTableElement();
    const dispatchSpy = vi.spyOn(element, "dispatchEvent");

    const ctrlClick = { metaKey: false, ctrlKey: true, shiftKey: false, altKey: false, button: 0, preventDefault: vi.fn() } as unknown as MouseEvent;
    (element as unknown as { _handleOrderLinkClick(e: MouseEvent, order: OrderListItemDto): void })._handleOrderLinkClick(
      ctrlClick,
      createOrder()
    );
    expect(dispatchSpy).not.toHaveBeenCalled();

    const normalClick = { metaKey: false, ctrlKey: false, shiftKey: false, altKey: false, button: 0, preventDefault: vi.fn() } as unknown as MouseEvent;
    (element as unknown as { _handleOrderLinkClick(e: MouseEvent, order: OrderListItemDto): void })._handleOrderLinkClick(
      normalClick,
      createOrder()
    );
    expect(dispatchSpy).toHaveBeenCalledTimes(1);
    expect((dispatchSpy.mock.calls[0][0] as CustomEvent).type).toBe("order-link-click");
  });
});
