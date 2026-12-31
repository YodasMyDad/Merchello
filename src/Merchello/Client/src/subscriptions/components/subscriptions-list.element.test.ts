import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type {
  SubscriptionListItemDto,
  SubscriptionMetricsDto,
  SubscriptionPageDto,
} from "@subscriptions/types/subscription.types.js";

const { getSubscriptions, getSubscriptionMetrics, getSubscription, updateSubscriptionShippingAddress, updateSubscriptionQuantity, cancelSubscription, cancelStoppedSubscription, openModal } = vi.hoisted(() => ({
  getSubscriptions: vi.fn(),
  getSubscriptionMetrics: vi.fn(),
  getSubscription: vi.fn(),
  updateSubscriptionShippingAddress: vi.fn(),
  updateSubscriptionQuantity: vi.fn(),
  cancelSubscription: vi.fn(),
  cancelStoppedSubscription: vi.fn(),
  openModal: vi.fn(),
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
      consumeContext(token: symbol, receive: (context: unknown) => void): void {
        if (token.description === "UMB_MODAL_MANAGER_CONTEXT") receive({ open: openModal });
      }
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
    getSubscriptions,
    getSubscriptionMetrics,
    getSubscription,
    updateSubscriptionShippingAddress,
    updateSubscriptionQuantity,
    cancelSubscription,
    cancelStoppedSubscription,
    getCountries: vi.fn().mockResolvedValue({ data: [] }),
    getLocalityRegions: vi.fn().mockResolvedValue({ data: [] }),
  },
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: () => "$0.00",
  formatNumber: (v: number) => String(v),
}));

vi.mock("@shared/components/pagination.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));
vi.mock("@shared/controllers/save-shortcut.controller.js", () => ({
  MerchelloSaveShortcutController: class {},
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  getCurrentUserPermissions: vi.fn().mockResolvedValue({
    hasSectionAccess: true,
    isAdmin: true,
    permissions: [],
  }),
}));

import { CancelRefusedError } from "@subscriptions/types/cancel-refused-error.js";
import { RenewalPriceChangeError } from "@subscriptions/types/renewal-price-change-error.js";
import { MerchelloSubscriptionsListElement } from "@subscriptions/components/subscriptions-list.element.js";

interface SubscriptionsTestAccess {
  _items: SubscriptionListItemDto[];
  _metrics: SubscriptionMetricsDto | null;
  _totalItems: number;
  _loading: boolean;
  _errorMessage: string | null;
  _loadData(): Promise<void>;
  _selected: { id: string; quantity?: number; renewalTotal?: number } | null;
  _editQuantity: string;
  _editAddress: { countryCode?: string };
  _isEditingAddress: boolean;
  _busyId: string | null;
  _handleSaveShippingAddress(): Promise<void>;
  _handleUpdateQuantity(): Promise<void>;
  _handleCancel(sub: SubscriptionListItemDto, atPeriodEnd: boolean, reason?: string): Promise<void>;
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

function createSubscription(id: string, planName: string): SubscriptionListItemDto {
  return {
    id,
    customerId: "cust-1",
    customerEmail: "sub@example.com",
    customerName: "Sub Customer",
    productId: "prod-1",
    planName,
    paymentProviderAlias: "stripe",
    providerSubscriptionId: `sub_${id}`,
    status: "Active",
    statusLabel: "Active",
    billingInterval: "Monthly",
    billingIntervalCount: 1,
    amount: 25,
    currencyCode: "USD",
    quantity: 1,
    cancelAtPeriodEnd: false,
    isPaused: false,
    dateCreated: "2026-01-01T00:00:00Z",
  };
}

function createPage(items: SubscriptionListItemDto[], totalItems = items.length): { data: SubscriptionPageDto } {
  return {
    data: {
      items,
      pageIndex: 1,
      totalPages: 1,
      totalItems,
      hasPreviousPage: false,
      hasNextPage: false,
    },
  };
}

function createMetrics(activeCount: number): { data: SubscriptionMetricsDto } {
  return {
    data: {
      activeCount,
      trialingCount: 0,
      pastDueCount: 0,
      pausedCount: 0,
      cancelledCount: 0,
      monthlyRecurringRevenueInStoreCurrency: activeCount * 25,
      storeCurrencyCode: "USD",
    },
  };
}

describe("MerchelloSubscriptionsListElement out-of-order response handling", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    getSubscriptions.mockResolvedValue(createPage([]));
    getSubscriptionMetrics.mockResolvedValue(createMetrics(0));
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("discards older slow responses so newer items and metrics are preserved", async () => {
    const firstPage = createDeferred<{ data: SubscriptionPageDto }>();
    const secondPage = createDeferred<{ data: SubscriptionPageDto }>();
    const firstMetrics = createDeferred<{ data: SubscriptionMetricsDto }>();
    const secondMetrics = createDeferred<{ data: SubscriptionMetricsDto }>();

    getSubscriptions
      .mockReturnValueOnce(firstPage.promise)
      .mockReturnValueOnce(secondPage.promise);
    getSubscriptionMetrics
      .mockReturnValueOnce(firstMetrics.promise)
      .mockReturnValueOnce(secondMetrics.promise);

    const el = new MerchelloSubscriptionsListElement();
    document.body.appendChild(el);
    await flushMicrotasks();
    const access = el as unknown as SubscriptionsTestAccess;

    const secondLoad = access._loadData();

    secondPage.resolve(createPage([createSubscription("sub-new", "New Plan")], 1));
    secondMetrics.resolve(createMetrics(1));
    await secondLoad;

    expect(access._items.map((x) => x.id)).toEqual(["sub-new"]);
    expect(access._totalItems).toBe(1);
    expect(access._metrics?.activeCount).toBe(1);
    expect(access._loading).toBe(false);

    // Older slow request completes afterwards and must be discarded
    firstPage.resolve(createPage([createSubscription("sub-old", "Old Plan")], 99));
    firstMetrics.resolve(createMetrics(99));
    await Promise.all([firstPage.promise, firstMetrics.promise]);
    await flushMicrotasks();

    expect(access._items.map((x) => x.id)).toEqual(["sub-new"]);
    expect(access._totalItems).toBe(1);
    expect(access._metrics?.activeCount).toBe(1);
    expect(access._loading).toBe(false);
  });

  it("keeps loading true when a superseded request finishes before the active request", async () => {
    const firstPage = createDeferred<{ data?: SubscriptionPageDto; error?: { message: string } }>();
    const secondPage = createDeferred<{ data: SubscriptionPageDto }>();
    const firstMetrics = createDeferred<{ data: SubscriptionMetricsDto }>();
    const secondMetrics = createDeferred<{ data: SubscriptionMetricsDto }>();

    getSubscriptions
      .mockReturnValueOnce(firstPage.promise)
      .mockReturnValueOnce(secondPage.promise);
    getSubscriptionMetrics
      .mockReturnValueOnce(firstMetrics.promise)
      .mockReturnValueOnce(secondMetrics.promise);

    const el = new MerchelloSubscriptionsListElement();
    document.body.appendChild(el);
    await flushMicrotasks();
    const access = el as unknown as SubscriptionsTestAccess;

    const secondLoad = access._loadData();

    // Superseded first request finishes with an error while second is still pending
    firstPage.resolve({ error: { message: "Stale error" } });
    firstMetrics.resolve(createMetrics(5));
    await Promise.all([firstPage.promise, firstMetrics.promise]);
    await flushMicrotasks();

    expect(access._loading).toBe(true);
    expect(access._errorMessage).toBeNull();

    secondPage.resolve(createPage([createSubscription("sub-2", "Plan B")], 1));
    secondMetrics.resolve(createMetrics(1));
    await secondLoad;

    expect(access._loading).toBe(false);
    expect(access._errorMessage).toBeNull();
    expect(access._items.map((x) => x.id)).toEqual(["sub-2"]);
  });

  it("resets stale state and drops previous-store responses on merchello:store-changed", async () => {
    const storeAPage = createDeferred<{ data: SubscriptionPageDto }>();
    const storeBPage = createDeferred<{ data: SubscriptionPageDto }>();
    const storeAMetrics = createDeferred<{ data: SubscriptionMetricsDto }>();
    const storeBMetrics = createDeferred<{ data: SubscriptionMetricsDto }>();

    getSubscriptions
      .mockReturnValueOnce(storeAPage.promise)
      .mockReturnValueOnce(storeBPage.promise);
    getSubscriptionMetrics
      .mockReturnValueOnce(storeAMetrics.promise)
      .mockReturnValueOnce(storeBMetrics.promise);

    const el = new MerchelloSubscriptionsListElement();
    document.body.appendChild(el);
    await flushMicrotasks();
    const access = el as unknown as SubscriptionsTestAccess;
    access._items = [createSubscription("stale-a", "Store A")];

    window.dispatchEvent(new CustomEvent("merchello:store-changed"));
    expect(access._items).toEqual([]);
    expect(access._metrics).toBeNull();

    storeBPage.resolve(createPage([createSubscription("sub-b", "Store B")], 1));
    storeBMetrics.resolve(createMetrics(1));
    await Promise.all([storeBPage.promise, storeBMetrics.promise]);
    await flushMicrotasks();

    storeAPage.resolve(createPage([createSubscription("sub-a", "Store A")], 10));
    storeAMetrics.resolve(createMetrics(10));
    await Promise.all([storeAPage.promise, storeAMetrics.promise]);
    await flushMicrotasks();

    expect(access._items.map((x) => x.id)).toEqual(["sub-b"]);
    expect(access._metrics?.activeCount).toBe(1);
  });

  describe("an address that makes renewals cost more", () => {
    const address = { countryCode: "FR" };

    function refuseWith(total: number): { error: RenewalPriceChangeError } {
      return {
        error: new RenewalPriceChangeError({
          error: "Each renewal would cost more.",
          currentRenewalTotal: 14,
          formattedCurrentRenewalTotal: "£14.00",
          newRenewalTotal: total,
          formattedNewRenewalTotal: `£${total}.00`,
          currencyCode: "GBP",
        }),
      };
    }

    async function editAddress(): Promise<SubscriptionsTestAccess> {
      getSubscriptions.mockResolvedValue({ data: createPage([createSubscription("sub-1", "Coffee")], 1) });
      getSubscriptionMetrics.mockResolvedValue({ data: createMetrics(1) });
      const el = new MerchelloSubscriptionsListElement();
      document.body.appendChild(el);
      const access = el as unknown as SubscriptionsTestAccess;
      await access._loadData();
      access._selected = { id: "sub-1" };
      access._editAddress = address;
      access._isEditingAddress = true;
      updateSubscriptionShippingAddress.mockReset();
      openModal.mockReset();
      return access;
    }

    it("is saved only after staff confirm each new total", async () => {
      const access = await editAddress();
      openModal.mockReturnValue({ onSubmit: () => Promise.resolve() });
      updateSubscriptionShippingAddress
        .mockResolvedValueOnce(refuseWith(19))
        .mockResolvedValueOnce(refuseWith(24))
        .mockResolvedValueOnce({ data: { id: "sub-1", shippingAddress: address } });

      await access._handleSaveShippingAddress();

      expect(updateSubscriptionShippingAddress.mock.calls).toEqual([
        ["sub-1", address, undefined],
        ["sub-1", address, 19],
        ["sub-1", address, 24],
      ]);
      expect((openModal.mock.calls[0]![2] as { data: { content: string } }).data.content).toContain("£14.00 to £19.00");
      expect(access._isEditingAddress).toBe(false);
    });

    it("changes nothing when staff say no", async () => {
      const access = await editAddress();
      openModal.mockReturnValue({ onSubmit: () => Promise.reject(new Error("closed")) });
      updateSubscriptionShippingAddress.mockResolvedValueOnce(refuseWith(19));

      await access._handleSaveShippingAddress();

      expect(updateSubscriptionShippingAddress).toHaveBeenCalledTimes(1);
      expect(access._isEditingAddress).toBe(true);
      expect(access._busyId).toBeNull();
    });
  });

  describe("a subscription that the payment provider does not cancel", () => {
    const refused = { error: new CancelRefusedError("Payment provider 'old-pay' is unavailable.") };

    async function open(answers: boolean[]): Promise<SubscriptionsTestAccess> {
      getSubscriptions.mockResolvedValue({ data: createPage([createSubscription("sub-1", "Coffee")], 1) });
      getSubscriptionMetrics.mockResolvedValue({ data: createMetrics(1) });
      const el = new MerchelloSubscriptionsListElement();
      document.body.appendChild(el);
      const access = el as unknown as SubscriptionsTestAccess;
      await access._loadData();
      cancelSubscription.mockReset().mockResolvedValue(refused);
      cancelStoppedSubscription.mockReset().mockResolvedValue({ data: { id: "sub-1", status: "Cancelled" } });
      openModal.mockReset();
      for (const isConfirmed of answers) {
        openModal.mockReturnValueOnce({ onSubmit: () => (isConfirmed ? Promise.resolve() : Promise.reject(new Error("closed"))) });
      }
      return access;
    }

    it("is cancelled in the shop when staff say that they stopped it there", async () => {
      const access = await open([true, true]);

      await access._handleCancel(createSubscription("sub-1", "Coffee"), true, " Moved ");

      expect(cancelStoppedSubscription.mock.calls).toEqual([["sub-1", "Moved"]]);
      expect((openModal.mock.calls[1]![2] as { data: { content: string } }).data.content).toContain("'old-pay' is unavailable. If you have stopped");
      expect(access._busyId).toBeNull();
    });

    it("stays as it is when they did not", async () => {
      const access = await open([true, false]);

      await access._handleCancel(createSubscription("sub-1", "Coffee"), false);

      expect(cancelStoppedSubscription).not.toHaveBeenCalled();
      expect(access._busyId).toBeNull();
    });

    it("is not asked about after another error", async () => {
      const access = await open([true]);
      cancelSubscription.mockResolvedValue({ error: new Error("Subscription is already Cancelled.") });

      await access._handleCancel(createSubscription("sub-1", "Coffee"), false);

      expect(openModal).toHaveBeenCalledTimes(1);
      expect(cancelStoppedSubscription).not.toHaveBeenCalled();
    });
  });

  describe("a higher quantity", () => {
    const refuseWith = (total: number): { error: Error } => ({
      error: new RenewalPriceChangeError({
        error: "Each renewal would cost more.",
        currentRenewalTotal: 14,
        formattedCurrentRenewalTotal: "£14.00",
        newRenewalTotal: total,
        formattedNewRenewalTotal: `£${total}.00`,
        currencyCode: "GBP",
      }),
    });

    async function editQuantity(quantity: number): Promise<SubscriptionsTestAccess> {
      getSubscriptions.mockResolvedValue({ data: createPage([createSubscription("sub-1", "Coffee")], 1) });
      getSubscriptionMetrics.mockResolvedValue({ data: createMetrics(1) });
      const el = new MerchelloSubscriptionsListElement();
      document.body.appendChild(el);
      const access = el as unknown as SubscriptionsTestAccess;
      await access._loadData();
      access._selected = { id: "sub-1", quantity: 2, renewalTotal: 14 };
      access._editQuantity = String(quantity);
      updateSubscriptionQuantity.mockReset();
      openModal.mockReset();
      return access;
    }

    it("is saved only after staff confirm each new total", async () => {
      const access = await editQuantity(3);
      openModal.mockReturnValue({ onSubmit: () => Promise.resolve() });
      updateSubscriptionQuantity
        .mockResolvedValueOnce(refuseWith(19))
        .mockResolvedValueOnce(refuseWith(24))
        .mockResolvedValueOnce({ data: { id: "sub-1", quantity: 3 } });

      await access._handleUpdateQuantity();

      expect(updateSubscriptionQuantity.mock.calls).toEqual([
        ["sub-1", 3, 14],
        ["sub-1", 3, 19],
        ["sub-1", 3, 24],
      ]);
      expect((openModal.mock.calls[0]![2] as { data: { content: string } }).data.content).toContain(
        "This quantity raises each renewal from £14.00 to £19.00",
      );
      expect(access._selected).toEqual({ id: "sub-1", quantity: 3 });
    });

    it("changes nothing when staff say no", async () => {
      const access = await editQuantity(3);
      openModal.mockReturnValue({ onSubmit: () => Promise.reject(new Error("closed")) });
      updateSubscriptionQuantity.mockResolvedValueOnce(refuseWith(19));

      await access._handleUpdateQuantity();

      expect(updateSubscriptionQuantity).toHaveBeenCalledTimes(1);
      expect(access._selected).toMatchObject({ quantity: 2 });
      expect(access._busyId).toBeNull();
    });

    it("is not asked about when the quantity goes down", async () => {
      const access = await editQuantity(1);
      updateSubscriptionQuantity.mockResolvedValueOnce({ data: { id: "sub-1", quantity: 1 } });

      await access._handleUpdateQuantity();

      expect(updateSubscriptionQuantity.mock.calls).toEqual([["sub-1", 1, undefined]]);
      expect(openModal).not.toHaveBeenCalled();
    });
  });
});
