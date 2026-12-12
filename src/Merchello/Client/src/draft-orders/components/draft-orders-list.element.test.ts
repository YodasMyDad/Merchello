import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DraftOrderListItemDto, DraftOrderPageDto } from "@draft-orders/types/draft-order.types.js";

const { getDraftOrders, getDraftOrder } = vi.hoisted(() => ({
  getDraftOrders: vi.fn(),
  getDraftOrder: vi.fn(),
}));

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
    state: () => (_proto: unknown, _key: string) => {},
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

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getDraftOrders,
    getDraftOrder,
  },
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: () => "$0.00",
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

import { MerchelloDraftOrdersListElement } from "@draft-orders/components/draft-orders-list.element.js";

interface DraftOrdersTestAccess {
  _items: DraftOrderListItemDto[];
  _isLoading: boolean;
  _search: string;
  _loadDrafts(): Promise<void>;
  _scheduleSearch(): void;
}

interface Deferred<T> {
  promise: Promise<T>;
  resolve: (value: T) => void;
}

function createDeferred<T>(): Deferred<T> {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>((res) => {
    resolve = res;
  });
  return { promise, resolve };
}

async function flushMicrotasks(): Promise<void> {
  await Promise.resolve();
  await Promise.resolve();
}

function createDraft(id: string, draftNumber: string): DraftOrderListItemDto {
  return {
    id,
    draftNumber,
    status: "Open",
    statusLabel: "Open",
    statusCssClass: "default",
    currencyCode: "USD",
    currencySymbol: "$",
    total: 100,
    formattedTotal: "$100.00",
    itemCount: 1,
    reserveInventory: false,
    dateCreated: "2026-01-01T00:00:00Z",
    dateUpdated: "2026-01-01T00:00:00Z",
  };
}

function createPage(items: DraftOrderListItemDto[]): { data: DraftOrderPageDto } {
  return {
    data: {
      items,
      pageIndex: 1,
      totalItems: items.length,
      totalPages: 1,
    },
  };
}

describe("MerchelloDraftOrdersListElement concurrency and search debounce", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getDraftOrders.mockResolvedValue(createPage([]));
  });

  afterEach(() => {
    vi.useRealTimers();
    document.body.innerHTML = "";
  });

  it("discards out-of-order responses so slower earlier requests do not overwrite newer results", async () => {
    const first = createDeferred<{ data: DraftOrderPageDto }>();
    const second = createDeferred<{ data: DraftOrderPageDto }>();
    getDraftOrders
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const el = new MerchelloDraftOrdersListElement();
    document.body.appendChild(el);
    const access = el as unknown as DraftOrdersTestAccess;

    // Trigger a newer load before the initial one finishes
    const secondLoad = access._loadDrafts();

    // Newer request finishes first
    second.resolve(createPage([createDraft("new-1", "DRAFT-NEW")]));
    await secondLoad;
    expect(access._items.map((x) => x.id)).toEqual(["new-1"]);
    expect(access._isLoading).toBe(false);

    // Slower earlier request resolves afterwards and must be ignored
    first.resolve(createPage([createDraft("old-1", "DRAFT-OLD")]));
    await first.promise;
    await flushMicrotasks();

    expect(access._items.map((x) => x.id)).toEqual(["new-1"]);
    expect(access._isLoading).toBe(false);
  });

  it("keeps loading state active when a superseded request resolves before the active request", async () => {
    const first = createDeferred<{ data: DraftOrderPageDto }>();
    const second = createDeferred<{ data: DraftOrderPageDto }>();
    getDraftOrders
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const el = new MerchelloDraftOrdersListElement();
    document.body.appendChild(el);
    const access = el as unknown as DraftOrdersTestAccess;

    const secondLoad = access._loadDrafts();

    // Superseded first request resolves while second is still pending
    first.resolve(createPage([createDraft("old-1", "DRAFT-OLD")]));
    await first.promise;
    await flushMicrotasks();

    expect(access._isLoading).toBe(true);
    expect(access._items).toEqual([]);

    // Active second request resolves
    second.resolve(createPage([createDraft("new-2", "DRAFT-2")]));
    await secondLoad;

    expect(access._isLoading).toBe(false);
    expect(access._items.map((x) => x.id)).toEqual(["new-2"]);
  });

  it("clears stale rows and ignores in-flight responses from the previous store on merchello:store-changed", async () => {
    const storeA = createDeferred<{ data: DraftOrderPageDto }>();
    const storeB = createDeferred<{ data: DraftOrderPageDto }>();
    getDraftOrders
      .mockReturnValueOnce(storeA.promise)
      .mockReturnValueOnce(storeB.promise);

    const el = new MerchelloDraftOrdersListElement();
    document.body.appendChild(el);
    const access = el as unknown as DraftOrdersTestAccess;
    access._items = [createDraft("stale-a", "DRAFT-A")];

    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect(access._items).toEqual([]);

    storeB.resolve(createPage([createDraft("b-1", "DRAFT-B")]));
    await storeB.promise;
    await flushMicrotasks();

    storeA.resolve(createPage([createDraft("a-1", "DRAFT-A")]));
    await storeA.promise;
    await flushMicrotasks();

    expect(access._items.map((x) => x.id)).toEqual(["b-1"]);
  });

  it("debounces search input and clears pending search timer on disconnect", async () => {
    vi.useFakeTimers();
    const el = new MerchelloDraftOrdersListElement();
    document.body.appendChild(el);
    await Promise.resolve();
    getDraftOrders.mockClear();

    const access = el as unknown as DraftOrdersTestAccess;
    access._search = "A";
    access._scheduleSearch();
    vi.advanceTimersByTime(100);
    access._search = "AB";
    access._scheduleSearch();
    vi.advanceTimersByTime(100);
    access._search = "ABC";
    access._scheduleSearch();

    expect(getDraftOrders).not.toHaveBeenCalled();

    vi.advanceTimersByTime(250);
    expect(getDraftOrders).toHaveBeenCalledTimes(1);
    expect(getDraftOrders).toHaveBeenCalledWith(expect.objectContaining({ search: "ABC" }));

    // Pending search timer is cancelled when element disconnects
    getDraftOrders.mockClear();
    access._search = "ABCD";
    access._scheduleSearch();
    el.remove();
    vi.advanceTimersByTime(500);

    expect(getDraftOrders).not.toHaveBeenCalled();
  });
});
