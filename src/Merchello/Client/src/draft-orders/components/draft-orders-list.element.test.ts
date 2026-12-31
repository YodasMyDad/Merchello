import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { DraftOrderListItemDto, DraftOrderPageDto } from "@draft-orders/types/draft-order.types.js";

const {
  getDraftOrders,
  getDraftOrder,
  createDraftOrder,
  updateDraftOrder,
  getCustomerAddresses,
  getLocalityCountries,
  getLocalityRegions,
  getSettings,
  getTaxGroups,
  modalOpenMock,
} = vi.hoisted(() => ({
  getDraftOrders: vi.fn(),
  getDraftOrder: vi.fn(),
  createDraftOrder: vi.fn(),
  updateDraftOrder: vi.fn(),
  getCustomerAddresses: vi.fn(),
  getLocalityCountries: vi.fn(),
  getLocalityRegions: vi.fn(),
  getSettings: vi.fn(),
  getTaxGroups: vi.fn().mockResolvedValue({ data: [] }),
  modalOpenMock: vi.fn(),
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
    live: (value: unknown) => value,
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
      consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
        if (String(token) === "Symbol(UMB_MODAL_MANAGER_CONTEXT)") {
          callback({ open: modalOpenMock, peek: vi.fn() });
        }
      }
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  umbOpenModal: vi.fn(),
  UmbModalToken: class {
    constructor(public alias: string) {}
  },
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: {
    getDraftOrders,
    getDraftOrder,
    createDraftOrder,
    updateDraftOrder,
    getCustomerAddresses,
    getLocalityCountries,
    getLocalityRegions,
    getSettings,
    getTaxGroups,
  },
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: () => "$0.00",
  formatNumber: (v: number) => String(v),
  getSafeHttpUrl: (url: string | null | undefined) => url ?? null,
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  MERCHELLO_STORE_CHANGED_EVENT: "merchello:store-changed",
}));

vi.mock("@shared/components/merchello-empty-state.element.js", () => ({}));
vi.mock("@shared/components/merchello-status-badge.element.js", () => ({}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(): boolean {
      return true;
    }
  },
}));

import * as storeSettings from "@api/store-settings.js";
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
    vi.spyOn(storeSettings, "getStoreSettings").mockResolvedValue({
      currencyCode: "USD",
      currencySymbol: "$",
      defaultShippingCountry: "US",
    } as never);
    getSettings.mockResolvedValue({
      data: { currencyCode: "USD", currencySymbol: "$", defaultShippingCountry: "US" },
    });
    getDraftOrders.mockResolvedValue(createPage([]));
    getLocalityCountries.mockResolvedValue({
      data: [
        { code: "US", name: "United States" },
        { code: "GB", name: "United Kingdom" },
      ],
    });
    getLocalityRegions.mockResolvedValue({
      data: [{ regionCode: "NY", name: "New York" }],
    });
    getCustomerAddresses.mockResolvedValue({ data: [] });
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

describe("Phase 3: MerchelloDraftOrdersListElement pickers and addresses", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.spyOn(storeSettings, "getStoreSettings").mockResolvedValue({
      currencyCode: "USD",
      currencySymbol: "$",
      defaultShippingCountry: "US",
    } as never);
    getSettings.mockResolvedValue({
      data: { currencyCode: "USD", currencySymbol: "$", defaultShippingCountry: "US" },
    });
    getDraftOrders.mockResolvedValue(createPage([]));
    getLocalityCountries.mockResolvedValue({
      data: [
        { code: "US", name: "United States" },
        { code: "GB", name: "United Kingdom" },
      ],
    });
    getLocalityRegions.mockResolvedValue({
      data: [{ regionCode: "NY", name: "New York" }],
    });
    getCustomerAddresses.mockResolvedValue({ data: [] });
    createDraftOrder.mockResolvedValue({ data: createDraft("draft-new", "DRAFT-NEW") });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("picks a customer, loads saved addresses, and populates billing and shipping forms", async () => {
    getCustomerAddresses.mockResolvedValue({
      data: [
        {
          id: "addr-bill",
          customerId: "cust-1",
          label: "HQ Billing",
          addressType: 1,
          isDefault: true,
          name: "Acme Billing",
          company: "Acme Corp",
          addressOne: "100 Main St",
          addressTwo: "Suite 5",
          townCity: "New York",
          countyState: "New York",
          regionCode: "NY",
          postalCode: "10001",
          country: "United States",
          countryCode: "US",
          phone: "+1 212-555-0100",
        },
        {
          id: "addr-ship",
          customerId: "cust-1",
          label: "Warehouse",
          addressType: 2,
          isDefault: true,
          name: "Acme Receiving",
          company: "Acme Corp",
          addressOne: "200 Dock Rd",
          addressTwo: null,
          townCity: "London",
          countyState: null,
          regionCode: null,
          postalCode: "SW1A 1AA",
          country: "United Kingdom",
          countryCode: "GB",
          phone: "+44 20 7946 0958",
        },
      ],
    });

    modalOpenMock.mockReturnValue({
      onSubmit: () =>
        Promise.resolve({
          selectedCustomerIds: ["cust-1"],
          selectedCustomers: [
            {
              id: "cust-1",
              firstName: "Jane",
              lastName: "Doe",
              email: "jane@acme.example",
              taxExempt: true,
            },
          ],
        }),
    });

    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    const t = target as unknown as {
      _selectedCustomerId: string | null;
      _customerName: string;
      _customerEmail: string;
      _taxExempt: boolean;
      _billingAddress: { addressOne: string; countryCode: string; regionCode: string };
      _shippingAddress: { addressOne: string; countryCode: string };
      _shippingSameAsBilling: boolean;
      _openCustomerPicker(): Promise<void>;
    };

    await t._openCustomerPicker();

    expect(t._selectedCustomerId).toBe("cust-1");
    expect(t._customerName).toBe("Jane Doe");
    expect(t._customerEmail).toBe("jane@acme.example");
    expect(t._taxExempt).toBe(true);
    expect(getCustomerAddresses).toHaveBeenCalledWith("cust-1");
    expect(t._billingAddress.addressOne).toBe("100 Main St");
    expect(t._billingAddress.countryCode).toBe("US");
    expect(t._billingAddress.regionCode).toBe("NY");
    expect(t._shippingSameAsBilling).toBe(false);
    expect(t._shippingAddress.addressOne).toBe("200 Dock Rd");
    expect(t._shippingAddress.countryCode).toBe("GB");
  });

  it("picks catalog products and submits full billing and shipping addresses on createDraftOrder", async () => {
    modalOpenMock.mockReturnValue({
      onSubmit: () =>
        Promise.resolve({
          selections: [
            {
              productId: "prod-1",
              productRootId: "root-1",
              name: "Enterprise Mug",
              sku: "MUG-01",
              price: 24.5,
              isTaxable: true,
            },
          ],
        }),
    });

    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    const t = target as unknown as {
      _openCreateForm(): void;
      _openProductPicker(): Promise<void>;
      _handleSaveDraft(): Promise<void>;
      _lineItems: Array<{ productId?: string | null; sku?: string; name: string; quantity: number; unitPrice: number }>;
      _billingAddress: {
        name: string;
        company: string;
        addressOne: string;
        addressTwo: string;
        townCity: string;
        countyState: string;
        regionCode: string;
        postalCode: string;
        country: string;
        countryCode: string;
        phone: string;
      };
      _shippingSameAsBilling: boolean;
    };

    await flushMicrotasks();
    t._openCreateForm();
    await flushMicrotasks();
    expect(getLocalityRegions).toHaveBeenCalledWith("US");

    await t._openProductPicker();
    // Picking the same product again should increment quantity instead of duplicating
    await t._openProductPicker();

    expect(t._lineItems).toHaveLength(1);
    expect(t._lineItems[0]).toMatchObject({
      productId: "prod-1",
      sku: "MUG-01",
      name: "Enterprise Mug",
      quantity: 2,
      unitPrice: 24.5,
    });

    t._billingAddress = {
      name: "Alice Buyer",
      company: "Buyer Ltd",
      addressOne: "10 High St",
      addressTwo: "Floor 2",
      townCity: "London",
      countyState: "Greater London",
      regionCode: "",
      postalCode: "EC1A 1BB",
      country: "United Kingdom",
      countryCode: "GB",
      phone: "+44 20 1234 5678",
    };
    t._shippingSameAsBilling = true;

    await t._handleSaveDraft();

    expect(createDraftOrder).toHaveBeenCalledTimes(1);
    const payload = createDraftOrder.mock.calls[0][0];
    expect(payload.lineItems).toEqual([
      expect.objectContaining({
        productId: "prod-1",
        sku: "MUG-01",
        name: "Enterprise Mug",
        quantity: 2,
        unitPrice: 24.5,
        isTaxable: true,
      }),
    ]);
    expect(payload.billingAddress).toMatchObject({
      name: "Alice Buyer",
      company: "Buyer Ltd",
      addressOne: "10 High St",
      addressTwo: "Floor 2",
      townCity: "London",
      postalCode: "EC1A 1BB",
      countryCode: "GB",
    });
    expect(payload.shippingSameAsBilling).toBe(true);
    expect(payload.shippingAddress).toBeUndefined();
  });

  it("P0-01: sends the id of a saved line and never its tax rate, so the server knows which rates staff typed", async () => {
    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    const t = target as unknown as {
      _openEditForm(draft: unknown): Promise<void>;
      _handleSaveDraft(): Promise<void>;
      _lineItems: Array<{ name: string }>;
    };

    await t._openEditForm({
      id: "draft-edit-1",
      draftNumber: "DRF-0001",
      status: "Open",
      statusLabel: "Open",
      statusCssClass: "default",
      currencyCode: "USD",
      currencySymbol: "$",
      total: 100,
      formattedTotal: "$100.00",
      itemCount: 2,
      reserveInventory: false,
      taxExempt: true,
      shippingSameAsBilling: true,
      shippingAmount: 0,
      discountAmount: 0,
      subTotal: 100,
      tax: 0,
      billingAddress: { name: "B2B Buyer", countryCode: "US" },
      shippingAddress: { name: "B2B Buyer", countryCode: "US" },
      lineItems: [
        {
          id: "li-1",
          productId: "prod-1",
          taxGroupId: "tg-1",
          name: "Catalog Widget",
          quantity: 1,
          unitPrice: 80,
          cost: 30,
          isTaxable: true,
          taxRate: 0,
          lineTotal: 80,
        },
        {
          id: "li-2",
          productId: null,
          taxGroupId: null,
          name: "Custom Ad-hoc Fee",
          quantity: 1,
          unitPrice: 20,
          cost: 0,
          isTaxable: true,
          taxRate: 12.5,
          lineTotal: 20,
        },
      ],
    });

    t._lineItems = [t._lineItems[1], { ...t._lineItems[0], name: "Renamed Widget" }];
    updateDraftOrder.mockResolvedValue({ data: { id: "draft-edit-1", draftNumber: "DRF-0001" } });
    await t._handleSaveDraft();

    const { lineItems } = updateDraftOrder.mock.calls[0][1];
    expect(lineItems.map((li: { id: string; name: string }) => [li.id, li.name])).toEqual([
      ["li-2", "Custom Ad-hoc Fee"],
      ["li-1", "Renamed Widget"],
    ]);
    for (const line of lineItems) {
      expect(line).not.toHaveProperty("taxRate");
    }
  });

  it("sends the tax group that staff choose for an item of their own, and fills it in when the store has only one", async () => {
    const vat = { id: "tg-vat", name: "VAT", taxPercentage: 20 };
    const reduced = { id: "tg-low", name: "Reduced", taxPercentage: 5 };
    createDraftOrder.mockResolvedValue({ data: { id: "draft-new", draftNumber: "DRF-0002" } });

    for (const [groups, prefilled] of [[[vat], "tg-vat"], [[vat, reduced], null]] as const) {
      getTaxGroups.mockResolvedValue({ data: groups });
      const target = new MerchelloDraftOrdersListElement();
      document.body.appendChild(target);
      await flushMicrotasks();
      const t = target as unknown as {
        _openCreateForm(): void;
        _updateLineItem(index: number, patch: Record<string, unknown>): void;
        _handleSaveDraft(): Promise<void>;
        _isFormDirty(): boolean;
        _lineItems: Array<{ taxGroupId?: string | null }>;
      };
      t._openCreateForm();
      expect(t._lineItems[0].taxGroupId).toBe(prefilled);

      expect(t._isFormDirty()).toBe(false);
      t._updateLineItem(0, { taxGroupId: "tg-low" });
      expect(t._isFormDirty()).toBe(true);
      t._updateLineItem(0, { name: "Engraving", unitPrice: 10, unitPriceInput: "10" });
      await t._handleSaveDraft();

      expect(createDraftOrder.mock.lastCall?.[0].lineItems[0]).toMatchObject({ name: "Engraving", isTaxable: true, taxGroupId: "tg-low" });
    }
  });

  it("P1-03: syncs full guest name to billingAddress.name across multi-character typing without 1-char truncation", async () => {
    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    await flushMicrotasks();

    const t = target as unknown as {
      _openCreateForm(): void;
      _handleCustomerNameInput(value: string): void;
      _updateAddress(target: "billing" | "shipping", patch: Record<string, string>): void;
      _billingAddress: { name: string; countryCode: string };
      _lineItems: Array<{ name: string; quantity: number; unitPrice: number; isTaxable: boolean }>;
      _handleSaveDraft(): Promise<void>;
    };

    t._openCreateForm();
    // Simulate incremental typing via real handler: "A" -> "Al" -> "Alice Smith"
    t._handleCustomerNameInput("A");
    expect(t._billingAddress.name).toBe("A");
    t._handleCustomerNameInput("Al");
    expect(t._billingAddress.name).toBe("Al");
    t._handleCustomerNameInput("Alice Smith");
    expect(t._billingAddress.name).toBe("Alice Smith");

    t._lineItems = [{ name: "Consulting", quantity: 1, unitPrice: 100, isTaxable: false }];

    await t._handleSaveDraft();
    expect(createDraftOrder).toHaveBeenCalledTimes(1);
    expect(createDraftOrder.mock.calls[0][0].billingAddress.name).toBe("Alice Smith");

    // Once billing name is explicitly edited, further customer name edits do not clobber it
    t._openCreateForm();
    t._handleCustomerNameInput("Bob");
    t._updateAddress("billing", { name: "Accounts Payable" });
    t._handleCustomerNameInput("Bob Jones");
    expect(t._billingAddress.name).toBe("Accounts Payable");
  });

  it("P1-04: switching from Customer A to Customer B without addresses wipes Customer A PII, while manual guest address is preserved on link", async () => {
    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    await flushMicrotasks();

    const t = target as unknown as {
      _openCreateForm(): void;
      _openCustomerPicker(): Promise<void>;
      _updateAddress(target: "billing" | "shipping", patch: Record<string, string>): void;
      _billingAddress: { name: string; addressOne: string; phone: string; countryCode: string };
      _selectedCustomerId: string | null;
      _selectedCustomerLabel: string;
      _pendingCustomerAddressApply: boolean;
    };

    // 1. Pick Customer A who has a saved address and phone
    t._openCreateForm();
    getCustomerAddresses.mockResolvedValueOnce({
      data: [
        {
          id: "addr-a",
          customerId: "cust-a",
          addressType: 3,
          isDefault: true,
          name: "Customer A",
          addressOne: "10 Secret Lane",
          townCity: "Boston",
          postalCode: "02108",
          country: "United States",
          countryCode: "US",
          phone: "+1 617-555-0199",
        },
      ],
    });
    modalOpenMock.mockReturnValueOnce({
      onSubmit: () =>
        Promise.resolve({
          selectedCustomerIds: ["cust-a"],
          selectedCustomers: [{ id: "cust-a", firstName: "Alice", lastName: "A", email: "a@example.com", phone: "+1 617-555-0199", taxExempt: false }],
        }),
    });
    await t._openCustomerPicker();
    expect(t._billingAddress.addressOne).toBe("10 Secret Lane");
    expect(t._billingAddress.phone).toBe("+1 617-555-0199");

    // 2. Switch to Customer B who has NO saved addresses -> Customer A's address & phone MUST NOT leak!
    getCustomerAddresses.mockResolvedValueOnce({ data: [] });
    modalOpenMock.mockReturnValueOnce({
      onSubmit: () =>
        Promise.resolve({
          selectedCustomerIds: ["cust-b"],
          selectedCustomers: [{ id: "cust-b", firstName: "Bob", lastName: "B", email: "b@example.com", phone: null, taxExempt: false }],
        }),
    });
    await t._openCustomerPicker();
    expect(t._selectedCustomerId).toBe("cust-b");
    expect(t._billingAddress.addressOne).toBe("");
    expect(t._billingAddress.phone).toBe("");
    expect(t._billingAddress.name).toBe("Bob B");

    // 3. New guest draft with manually typed drop-ship address -> linking a customer preserves typed address & flags notice
    t._openCreateForm();
    t._updateAddress("billing", { addressOne: "99 Drop Ship Blvd", townCity: "Seattle", postalCode: "98101" });
    getCustomerAddresses.mockResolvedValueOnce({
      data: [
        {
          id: "addr-c",
          customerId: "cust-c",
          addressType: 3,
          isDefault: true,
          name: "Carol C",
          addressOne: "500 Corp Way",
          townCity: "Miami",
          postalCode: "33101",
          country: "United States",
          countryCode: "US",
        },
      ],
    });
    modalOpenMock.mockReturnValueOnce({
      onSubmit: () =>
        Promise.resolve({
          selectedCustomerIds: ["cust-c"],
          selectedCustomers: [{ id: "cust-c", firstName: "Carol", lastName: "C", email: "c@example.com", taxExempt: false }],
        }),
    });
    await t._openCustomerPicker();
    expect(t._billingAddress.addressOne).toBe("99 Drop Ship Blvd");
    expect(t._pendingCustomerAddressApply).toBe(true);
  });

  it("P2-01: respects store defaultShippingCountry, preserves raw decimal/qty input while typing, and avoids raw customer GUID fallback", async () => {
    vi.spyOn(storeSettings, "getStoreSettings").mockResolvedValueOnce({
      currencyCode: "GBP",
      currencySymbol: "£",
      defaultShippingCountry: "GB",
    } as never);

    const target = new MerchelloDraftOrdersListElement();
    document.body.appendChild(target);
    await flushMicrotasks();

    const t = target as unknown as {
      _openCreateForm(): void;
      _openCustomerPicker(): Promise<void>;
      _handleLineQuantityInput(index: number, raw: string): void;
      _handleLineQuantityCommit(index: number, raw: string): void;
      _handleLinePriceInput(index: number, raw: string): void;
      _handleLinePriceCommit(index: number, raw: string): void;
      _billingAddress: { countryCode: string };
      _selectedCustomerLabel: string;
      _lineItems: Array<{ quantity: number; unitPrice: number; quantityInput?: string; unitPriceInput?: string }>;
    };

    t._openCreateForm();
    expect(t._billingAddress.countryCode).toBe("GB");

    // Mid-keystroke typing of decimals & replacing qty must not snap back
    t._handleLineQuantityInput(0, "");
    expect(t._lineItems[0].quantityInput).toBe("");
    t._handleLineQuantityInput(0, "25");
    t._handleLineQuantityCommit(0, "25");
    expect(t._lineItems[0].quantity).toBe(25);

    t._handleLinePriceInput(0, "12.");
    expect(t._lineItems[0].unitPriceInput).toBe("12.");
    t._handleLinePriceInput(0, "12.50");
    t._handleLinePriceCommit(0, "12.50");
    expect(t._lineItems[0].unitPrice).toBe(12.5);

    // Zero-GUID check: missing customer details falls back to "Customer", never raw UUID
    modalOpenMock.mockReturnValueOnce({
      onSubmit: () =>
        Promise.resolve({
          selectedCustomerIds: ["550e8400-e29b-41d4-a716-446655440000"],
          selectedCustomers: [],
        }),
    });
    await t._openCustomerPicker();
    expect(t._selectedCustomerLabel).not.toContain("550e8400");
    expect(t._selectedCustomerLabel).toBe("Customer");
  });
});
