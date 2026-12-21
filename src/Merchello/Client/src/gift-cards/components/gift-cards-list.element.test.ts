import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { GiftCardListItemDto, GiftCardPageDto } from "@gift-cards/types/gift-card.types.js";

const { getGiftCards, getGiftCard } = vi.hoisted(() => ({
  getGiftCards: vi.fn(),
  getGiftCard: vi.fn(),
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
    live: (v: unknown) => v,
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
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getGiftCards,
    getGiftCard,
  },
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: () => "$0.00",
  formatShortDate: () => "Jan 1, 2026",
  formatDateTime: () => "1 January 2026 at 00:00",
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  getActiveStoreId: () => undefined,
}));

vi.mock("@extensions/components/merchello-extension-slots.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));
vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));

import { MerchelloGiftCardsListElement } from "@gift-cards/components/gift-cards-list.element.js";

interface GiftCardsTestAccess {
  _items: GiftCardListItemDto[];
  _isLoading: boolean;
  _loadGiftCards(): Promise<void>;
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

function createGiftCard(id: string, maskedCode: string): GiftCardListItemDto {
  return {
    id,
    code: maskedCode,
    maskedCode,
    cardType: "Digital",
    status: "Active",
    statusLabel: "Active",
    statusCssClass: "positive",
    initialBalance: 50,
    currentBalance: 50,
    currencyCode: "USD",
    isReloadable: true,
    hasPin: false,
    dateCreated: "2026-01-01T00:00:00Z",
  };
}

function createPage(items: GiftCardListItemDto[]): { data: GiftCardPageDto } {
  return {
    data: {
      items,
      pageIndex: 1,
      totalItems: items.length,
      totalPages: 1,
    },
  };
}

describe("MerchelloGiftCardsListElement out-of-order response handling", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getGiftCards.mockResolvedValue(createPage([]));
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("discards older slow response that resolves after a newer request", async () => {
    const first = createDeferred<{ data: GiftCardPageDto }>();
    const second = createDeferred<{ data: GiftCardPageDto }>();
    getGiftCards
      .mockReturnValueOnce(first.promise)
      .mockReturnValueOnce(second.promise);

    const el = new MerchelloGiftCardsListElement();
    document.body.appendChild(el);
    const access = el as unknown as GiftCardsTestAccess;

    const secondLoad = access._loadGiftCards();

    second.resolve(createPage([createGiftCard("gc-new", "GC-NEW")]));
    await secondLoad;
    expect(access._items.map((x) => x.id)).toEqual(["gc-new"]);
    expect(access._isLoading).toBe(false);

    first.resolve(createPage([createGiftCard("gc-old", "GC-OLD")]));
    await first.promise;
    await flushMicrotasks();

    expect(access._items.map((x) => x.id)).toEqual(["gc-new"]);
    expect(access._isLoading).toBe(false);
  });

  it("drops stale store response on merchello:store-changed", async () => {
    const storeA = createDeferred<{ data: GiftCardPageDto }>();
    const storeB = createDeferred<{ data: GiftCardPageDto }>();
    getGiftCards
      .mockReturnValueOnce(storeA.promise)
      .mockReturnValueOnce(storeB.promise);

    const el = new MerchelloGiftCardsListElement();
    document.body.appendChild(el);
    const access = el as unknown as GiftCardsTestAccess;
    access._items = [createGiftCard("gc-stale", "GC-STALE")];

    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect(access._items).toEqual([]);

    storeB.resolve(createPage([createGiftCard("gc-b", "GC-B")]));
    await storeB.promise;
    await flushMicrotasks();

    storeA.resolve(createPage([createGiftCard("gc-a", "GC-A")]));
    await storeA.promise;
    await flushMicrotasks();

    expect(access._items.map((x) => x.id)).toEqual(["gc-b"]);
  });
});
