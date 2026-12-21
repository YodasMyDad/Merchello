import { describe, expect, it, vi, beforeEach } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getDiscounts: vi.fn(),
  getStores: vi.fn(),
  getStore: vi.fn(),
  getWarehousesList: vi.fn(),
  getStoreManagementOptions: vi.fn(),
  getProducts: vi.fn(),
  getCurrencies: vi.fn(),
  getCountries: vi.fn(),
  getGiftCards: vi.fn(),
  createGiftCard: vi.fn(),
  getDraftOrders: vi.fn(),
  createDraftOrder: vi.fn(),
  capturePayment: vi.fn(),
  getInvoicePayments: vi.fn(),
  getInvoicePaymentStatus: vi.fn(),
}));

const permissionState = vi.hoisted(() => ({
  granted: new Set<string>(),
}));

const activeStoreState = vi.hoisted(() => ({
  isMultiStore: true,
  activeStoreId: "store-1",
  stores: [
    { id: "store-1", storeKey: "default", displayName: "US Store", isDefault: true, storeCurrencyCode: "USD" },
    { id: "store-2", storeKey: "uk", displayName: "UK Store", isDefault: false, storeCurrencyCode: "GBP" },
  ],
  activeStore: { id: "store-1", storeKey: "default", displayName: "US Store", isDefault: true, storeCurrencyCode: "USD" },
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    override get isConnected(): boolean {
      return true;
    }
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
    updateComplete = Promise.resolve();
    addController(): void {}
  }

  return {
    LitElement: TestLitElement,
    html: (strings: TemplateStringsArray, ...values: unknown[]) => ({
      strings: [...strings],
      values,
    }),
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
  UmbElementMixin: (Base: new (...args: any[]) => HTMLElement) =>
    class extends Base {
      consumeContext(): void {}
      observe(): void {}
    },
}));

vi.mock("@umbraco-cms/backoffice/lit-element", () => {
  class TestUmbLitElement extends HTMLElement {
    override get isConnected(): boolean {
      return true;
    }
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
    updateComplete = Promise.resolve();
    addController(): void {}
    consumeContext(): void {}
    observe(): void {}
  }
  return { UmbLitElement: TestUmbLitElement };
});

vi.mock("@umbraco-cms/backoffice/modal", () => {
  class TestModalBaseElement extends HTMLElement {
    data: any;
    value: any;
    modalContext = { submit: vi.fn(), reject: vi.fn() };
    override get isConnected(): boolean {
      return true;
    }
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
    addController(): void {}
  }
  class TestUmbModalToken {
    constructor(public alias: string) {}
  }
  return {
    UmbModalBaseElement: TestModalBaseElement,
    UmbModalToken: TestUmbModalToken,
    UMB_MODAL_MANAGER_CONTEXT: "UMB_MODAL_MANAGER_CONTEXT",
    UMB_CONFIRM_MODAL: "UMB_CONFIRM_MODAL",
  };
});

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: "UMB_NOTIFICATION_CONTEXT",
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  getCurrencyCode: () => "USD",
  getCurrencySymbol: () => "$",
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn().mockResolvedValue({ permissions: [] }),
  hasPermission: (verb: string) => permissionState.granted.has(verb),
  hasAnyPermission: (verbs: readonly string[]) => verbs.some((v) => permissionState.granted.has(v)),
  hasAllPermissions: (verbs: readonly string[]) => verbs.every((v) => permissionState.granted.has(v)),
  subscribePermissions: () => () => {},
}));

vi.mock("@stores/controllers/active-store.controller.js", () => ({
  MerchelloActiveStoreController: class {
    get isMultiStore() {
      return activeStoreState.isMultiStore;
    }
    get activeStoreId() {
      return activeStoreState.activeStoreId;
    }
    get stores() {
      return activeStoreState.stores;
    }
    get activeStore() {
      return activeStoreState.activeStore;
    }
  },
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
  MERCHELLO_STORE_CHANGED_EVENT: "merchello:store-changed",
  getActiveStoreId: () => "store-1",
  refreshAccessibleStores: vi.fn().mockResolvedValue(undefined),
  setActiveStore: vi.fn(),
}));

import { MERCHELLO_PERMISSIONS } from "@permissions/constants.js";
import { MerchelloAddDiscountModalElement } from "@orders/modals/add-discount-modal.element.js";
import { MerchelloProvidersWorkspaceEditorElement } from "@providers/components/providers-workspace-editor.element.js";
import { MerchelloStoresListElement } from "@stores/components/stores-list.element.js";
import { MerchelloGiftCardsListElement } from "@gift-cards/components/gift-cards-list.element.js";
import { MerchelloDraftOrdersListElement } from "@draft-orders/components/draft-orders-list.element.js";
import { MerchelloPaymentPanelElement } from "@orders/components/payment-panel.element.js";
import { PaymentCaptureStatus, PaymentType } from "@orders/types/order.types.js";

function flattenTemplate(node: unknown): string {
  if (node == null || typeof node === "boolean") return "";
  if (typeof node === "string" || typeof node === "number") return String(node);
  if (Array.isArray(node)) return node.map(flattenTemplate).join("");
  if (typeof node === "object" && "strings" in node && "values" in node) {
    const tpl = node as { strings: string[]; values: unknown[] };
    return tpl.strings.map((s, idx) => s + flattenTemplate(tpl.values[idx])).join("");
  }
  return "";
}

describe("B34b backoffice RBAC alignment, double-submit guards, and pagination", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    permissionState.granted.clear();
    apiMocks.getDiscounts.mockResolvedValue({ data: { items: [] } });
    apiMocks.getStores.mockResolvedValue({ data: [] });
    apiMocks.getWarehousesList.mockResolvedValue({ data: [] });
    apiMocks.getStoreManagementOptions.mockResolvedValue({ data: { userGroups: [], umbracoRoots: [] } });
    apiMocks.getCurrencies.mockResolvedValue({ data: [] });
    apiMocks.getCountries.mockResolvedValue({ data: [] });
    apiMocks.getGiftCards.mockResolvedValue({
      data: { items: [], pageIndex: 1, totalItems: 40, totalPages: 2 },
    });
    apiMocks.getDraftOrders.mockResolvedValue({
      data: { items: [], pageIndex: 1, totalItems: 50, totalPages: 2 },
    });
    apiMocks.getInvoicePayments.mockResolvedValue({ data: [] });
    apiMocks.getInvoicePaymentStatus.mockResolvedValue({ data: null });
  });

  it("S13-06: add-discount-modal skips getDiscounts when lacking Discounts.Read", async () => {
    permissionState.granted.add(MERCHELLO_PERMISSIONS.ordersWrite);
    const modal = new MerchelloAddDiscountModalElement();
    modal.data = { isOrderDiscount: true, currencySymbol: "$" };
    modal.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    expect(apiMocks.getDiscounts).not.toHaveBeenCalled();

    permissionState.granted.add(MERCHELLO_PERMISSIONS.discountsRead);
    const modalWithRead = new MerchelloAddDiscountModalElement();
    modalWithRead.data = { isOrderDiscount: true, currencySymbol: "$" };
    modalWithRead.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    expect(apiMocks.getDiscounts).toHaveBeenCalledTimes(1);
  });

  it("S13-06: providers workspace hides Stores navigation button without Settings.Read", () => {
    const editor = new MerchelloProvidersWorkspaceEditorElement();
    const withoutSettings = flattenTemplate(editor.render());
    expect(withoutSettings).not.toContain("Manage Store Provider Overrides");

    permissionState.granted.add(MERCHELLO_PERMISSIONS.settingsRead);
    const withSettings = flattenTemplate(editor.render());
    expect(withSettings).toContain("Manage Store Provider Overrides");
  });

  it("S13-06: stores-list does not call getProducts on init and hydrates assignedProducts from StoreDetailDto", async () => {
    permissionState.granted.add(MERCHELLO_PERMISSIONS.settingsRead);
    apiMocks.getStore.mockResolvedValue({
      data: {
        id: "store-2",
        storeKey: "uk",
        displayName: "UK Store",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        defaultShippingCountry: "GB",
        storeMode: 0,
        isDefault: false,
        isActive: true,
        sortOrder: 1,
        domainCount: 0,
        restrictCatalogToAssignedProducts: true,
        restrictWarehousesToAssigned: false,
        allowedUserGroupKeys: [],
        dateCreatedUtc: "2026-01-01T00:00:00Z",
        dateUpdatedUtc: "2026-01-01T00:00:00Z",
        storeName: "UK Store",
        storeEmail: null,
        storeWebsiteUrl: null,
        domains: [],
        assignedProductRootIds: ["root-250"],
        assignedProducts: [
          { productRootId: "root-250", name: "250th Catalog Product", sku: "SKU-250", productTypeName: "Apparel" },
        ],
        assignedWarehouseIds: [],
        providerOverrides: [],
      },
    });

    const el = new MerchelloStoresListElement();
    el.connectedCallback();
    await Promise.resolve();
    await Promise.resolve();

    expect(apiMocks.getProducts).not.toHaveBeenCalled();

    await (el as any)._selectStore("store-2");
    expect((el as any)._productInfoByRootId["root-250"]).toEqual({
      name: "250th Catalog Product",
      sku: "SKU-250",
      productTypeName: "Apparel",
    });
  });

  it("S13-07 & S13-08: gift-cards-list guards double-submit and paginates results", async () => {
    let resolveCreate!: (val: unknown) => void;
    apiMocks.createGiftCard.mockImplementation(
      () => new Promise((resolve) => { resolveCreate = resolve; }),
    );

    const el = new MerchelloGiftCardsListElement();
    el.connectedCallback();
    await Promise.resolve();
    expect(apiMocks.getGiftCards).toHaveBeenCalledWith(expect.objectContaining({ page: 1, pageSize: 25 }));

    const p1 = (el as any)._handleIssueCard();
    const p2 = (el as any)._handleIssueCard();
    expect(apiMocks.createGiftCard).toHaveBeenCalledTimes(1);

    resolveCreate({ data: { id: "gc-1", code: "GC-TEST", generatedPin: null } });
    await Promise.all([p1, p2]);

    (el as any)._handlePageChange(new CustomEvent("page-change", { detail: { page: 2 } }));
    await Promise.resolve();
    // The fixture's page 2 is empty while reporting 40 cards, so the list then steps back to page 1 (F3).
    expect(apiMocks.getGiftCards).toHaveBeenCalledWith(expect.objectContaining({ page: 2, pageSize: 25 }));
  });

  it("S13-07 & S13-08: draft-orders-list guards double-submit and paginates results", async () => {
    let resolveCreate!: (val: unknown) => void;
    apiMocks.createDraftOrder.mockImplementation(
      () => new Promise((resolve) => { resolveCreate = resolve; }),
    );

    const el = new MerchelloDraftOrdersListElement();
    el.connectedCallback();
    await Promise.resolve();
    expect(apiMocks.getDraftOrders).toHaveBeenCalledWith(expect.objectContaining({ page: 1, pageSize: 25 }));

    (el as any)._lineItems = [{ name: "Widget", sku: "W-1", quantity: 1, unitPrice: 10, isTaxable: true }];
    const p1 = (el as any)._handleSaveDraft();
    const p2 = (el as any)._handleSaveDraft();
    expect(apiMocks.createDraftOrder).toHaveBeenCalledTimes(1);

    resolveCreate({ data: { id: "draft-1", draftNumber: "DRAFT-001" } });
    await Promise.all([p1, p2]);

    (el as any)._handlePageChange(new CustomEvent("page-change", { detail: { page: 2 } }));
    await Promise.resolve();
    // The fixture's page 2 is empty while reporting 50 drafts, so the list then steps back to page 1 (F3).
    expect(apiMocks.getDraftOrders).toHaveBeenCalledWith(expect.objectContaining({ page: 2, pageSize: 25 }));
  });

  it("S13-07: payment-panel guards concurrent capture calls and passes reusable/rotatable idempotencyKey", async () => {
    let resolveFirst!: (val: unknown) => void;
    apiMocks.capturePayment.mockImplementationOnce(
      () => new Promise((resolve) => { resolveFirst = resolve; }),
    );

    const panel = new MerchelloPaymentPanelElement();
    panel.invoiceId = "inv-1";
    panel.connectedCallback();

    const payment = {
      id: "pay-auth-1",
      invoiceId: "inv-1",
      paymentType: PaymentType.Payment,
      captureStatus: PaymentCaptureStatus.Authorized,
      isPaymentSuccessful: true,
      amount: 100,
      authorizedAmount: 100,
      currencyCode: "USD",
      currencySymbol: "$",
      canCaptureViaProvider: true,
    } as any;

    (panel as any)._startCapture(payment);
    const c1 = (panel as any)._confirmCapture(payment, false);
    const c2 = (panel as any)._confirmCapture(payment, false);
    expect(apiMocks.capturePayment).toHaveBeenCalledTimes(1);

    const firstPayload = apiMocks.capturePayment.mock.calls[0][1];
    expect(firstPayload.idempotencyKey).toMatch(/^capture-/);

    resolveFirst({ error: { message: "Transient gateway timeout" } });
    await Promise.all([c1, c2]);

    // Retrying same payload reuses the exact same idempotencyKey
    apiMocks.capturePayment.mockResolvedValueOnce({ error: { message: "Still failing" } });
    await (panel as any)._confirmCapture(payment, false);
    expect(apiMocks.capturePayment.mock.calls[1][1].idempotencyKey).toBe(firstPayload.idempotencyKey);

    // Changing capture amount rotates the idempotencyKey
    (panel as any)._captureAmountInput = "50";
    apiMocks.capturePayment.mockResolvedValueOnce({ data: payment });
    await (panel as any)._confirmCapture(payment, false);
    expect(apiMocks.capturePayment.mock.calls[2][1].idempotencyKey).not.toBe(firstPayload.idempotencyKey);
  });
});
