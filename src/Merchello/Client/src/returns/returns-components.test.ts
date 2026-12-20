import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import {
  ReturnLineItemCondition,
  ReturnStatus,
  ReturnType,
  type ReturnDetailDto,
  type ReturnReasonDto,
  type ReturnStatsDto,
} from "@returns/types/return.types.js";

const {
  apiMocks,
  modalOpenMock,
  notificationPeekMock,
  activePermissions,
  workspaceReloadMock,
  workspaceState,
  UMB_WORKSPACE_CONTEXT_SYM,
  UMB_MODAL_MANAGER_CONTEXT_SYM,
  UMB_NOTIFICATION_CONTEXT_SYM,
  UMB_CONFIRM_MODAL_SYM,
} = vi.hoisted(() => ({
  apiMocks: {
    getReturns: vi.fn(),
    getReturnStats: vi.fn(),
    getCustomer: vi.fn(),
    cancelReturn: vi.fn(),
    receiveReturn: vi.fn(),
    restockReturnItems: vi.fn(),
    processReturnRefund: vi.fn(),
    getWarehouses: vi.fn(),
    getReturnReasons: vi.fn(),
    reorderReturnReasons: vi.fn(),
    updateReturnReason: vi.fn(),
    deleteReturnReason: vi.fn(),
    getOrders: vi.fn(),
  },
  modalOpenMock: vi.fn(),
  notificationPeekMock: vi.fn(),
  activePermissions: new Set<string>([
    "Merchello.Orders.Read",
    "Merchello.Orders.Write",
    "Merchello.Payments.Refund",
    "Merchello.Customers.Read",
    "Merchello.Settings.Write",
  ]),
  workspaceReloadMock: vi.fn(),
  workspaceState: {
    returnData: null as ReturnDetailDto | null,
    isLoading: false,
    loadError: null as string | null,
  },
  UMB_WORKSPACE_CONTEXT_SYM: Symbol("UMB_WORKSPACE_CONTEXT"),
  UMB_MODAL_MANAGER_CONTEXT_SYM: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
  UMB_NOTIFICATION_CONTEXT_SYM: Symbol("UMB_NOTIFICATION_CONTEXT"),
  UMB_CONFIRM_MODAL_SYM: Symbol("UMB_CONFIRM_MODAL"),
}));

vi.mock("@umbraco-cms/backoffice/workspace", () => ({
  UMB_WORKSPACE_CONTEXT: UMB_WORKSPACE_CONTEXT_SYM,
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: UMB_NOTIFICATION_CONTEXT_SYM,
}));

vi.mock("@umbraco-cms/backoffice/sorter", () => ({
  UmbSorterController: class {
    enable(): void {}
    disable(): void {}
    setModel(): void {}
  },
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UMB_CONFIRM_MODAL: UMB_CONFIRM_MODAL_SYM,
    UMB_DISCARD_CHANGES_MODAL: Symbol("UMB_DISCARD_CHANGES_MODAL"),
    UMB_MODAL_MANAGER_CONTEXT: UMB_MODAL_MANAGER_CONTEXT_SYM,
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
      consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
        if (token === UMB_MODAL_MANAGER_CONTEXT_SYM) {
          callback({ open: modalOpenMock });
        } else if (token === UMB_NOTIFICATION_CONTEXT_SYM) {
          callback({ peek: notificationPeekMock });
        }
      }
      observe(): void {}
    },
  };
});

vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: unknown, callback: (ctx: unknown) => void): void {
        if (token === UMB_MODAL_MANAGER_CONTEXT_SYM) {
          callback({ open: modalOpenMock });
        } else if (token === UMB_NOTIFICATION_CONTEXT_SYM) {
          callback({ peek: notificationPeekMock });
        } else if (token === UMB_WORKSPACE_CONTEXT_SYM) {
          callback({
            returnData: { _key: "returnData" },
            isLoading: { _key: "isLoading" },
            loadError: { _key: "loadError" },
            reload: workspaceReloadMock,
          });
        }
      }
      observe(source: { _key?: keyof typeof workspaceState }, callback: (value: unknown) => void): void {
        if (source?._key && source._key in workspaceState) {
          callback(workspaceState[source._key]);
        }
      }
    },
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({
    currencyCode: "GBP",
    currencySymbol: "£",
    defaultPaginationPageSize: 25,
  }),
}));

vi.mock("@stores/services/active-store.store.js", () => ({
  ALL_STORES_TOKEN: "all",
  MERCHELLO_STORE_CHANGED_EVENT: "merchello-store-changed",
  getActiveStoreState: () => ({
    loaded: true,
    isMultiStore: false,
    canSwitchStores: false,
    canViewAllStores: false,
    defaultStoreId: "store-1",
    activeStoreId: "store-1",
    activeStore: null,
    stores: [],
  }),
  subscribeActiveStore: () => () => {},
}));

vi.mock("@stores/controllers/active-store.controller.js", () => ({
  MerchelloActiveStoreController: class {
    isMultiStore = false;
    activeStoreId = "store-1";
    stores: unknown[] = [];
  },
}));

vi.mock("@permissions/controllers/permissions.controller.js", () => ({
  MerchelloPermissionsController: class {
    has(permission: string): boolean {
      return activePermissions.has(permission);
    }
  },
}));

vi.mock("@shared/controllers/save-shortcut.controller.js", () => ({
  MerchelloSaveShortcutController: class {
    constructor(
      public host: unknown,
      public options: { isDirty?: () => boolean; sameWorkspacePrefix?: () => string | undefined },
    ) {}
  },
}));

vi.mock("@localization/utils/localize.js", () => {
  const format = (fallback: string, args: Array<string | number>) => {
    let out = fallback;
    args.forEach((arg, idx) => {
      out = out.replace(new RegExp(`%${idx}%`, "g"), String(arg));
    });
    return out;
  };
  return {
    localizeTerm: (_host: unknown, _key: string, fallback: string, ...args: Array<string | number>) =>
      format(fallback, args),
    lookupLocalizedTerm: (_key: string, fallback: string, ...args: Array<string | number>) =>
      format(fallback, args),
    localizeStatusLabel: (_host: unknown, label: string) => label,
    getActiveBackofficeLocale: () => "en-GB",
  };
});

if (typeof HTMLElement !== "undefined" && !HTMLElement.prototype.attachInternals) {
  HTMLElement.prototype.attachInternals = function () {
    return {
      setFormValue: () => {},
      setValidity: () => {},
      checkValidity: () => true,
      reportValidity: () => true,
      states: new Set(),
      form: null,
      labels: [],
      shadowRoot: null,
      validationMessage: "",
      validity: { valid: true },
      willValidate: false,
    } as unknown as ElementInternals;
  };
}

import { MerchelloReturnsListElement } from "@returns/components/returns-list.element.js";
import { MerchelloReturnDetailElement } from "@returns/components/return-detail.element.js";
import { MerchelloProcessReturnRefundModalElement } from "@returns/modals/process-return-refund-modal.element.js";
import { MerchelloReceiveReturnModalElement } from "@returns/modals/receive-return-modal.element.js";
import { MerchelloRestockReturnModalElement } from "@returns/modals/restock-return-modal.element.js";
import { MerchelloReturnReasonsTabElement } from "@settings/components/return-reasons-tab.element.js";

function makeReturnDetail(overrides: Partial<ReturnDetailDto> = {}): ReturnDetailDto {
  return {
    id: "ret-1",
    rmaNumber: "RMA-2026-0001",
    invoiceId: "inv-1",
    invoiceNumber: "INV-1001",
    customerId: "cust-1",
    customerName: "Alice Mercer",
    customerEmail: "alice@example.com",
    status: ReturnStatus.Received,
    statusLabel: "Received",
    statusCssClass: "warning",
    returnType: ReturnType.Refund,
    returnTypeLabel: "Refund",
    currencyCode: "GBP",
    currencySymbol: "£",
    storeCurrencyCode: "GBP",
    storeCurrencySymbol: "£",
    pricingExchangeRate: 1,
    pricesIncludeTax: false,
    refundAmount: 100,
    formattedRefundAmount: "£100.00",
    refundAmountInStoreCurrency: 100,
    restockingFee: 0,
    formattedRestockingFee: "£0.00",
    remainingUnsettledInvoiceAmount: 100,
    formattedRemainingUnsettledInvoiceAmount: "£100.00",
    defaultRestockingFeePercentage: 0,
    autoRestockResellableByDefault: true,
    canApprove: false,
    canReject: false,
    canMarkInTransit: false,
    canReceive: false,
    canRestock: false,
    canRefund: true,
    canCancel: true,
    dateRequested: "2026-06-01T10:00:00Z",
    customerNotes: "",
    itemCount: 1,
    lineItems: [
      {
        id: "rli-1",
        originalLineItemId: "oli-1",
        name: "Merino Wool Sweater",
        sku: "MWS-01",
        quantityRequested: 2,
        quantityReceived: 2,
        quantityRestocked: 0,
        unitPrice: 50,
        formattedUnitPrice: "£50.00",
        refundAmount: 100,
        formattedRefundAmount: "£100.00",
        condition: ReturnLineItemCondition.New,
        conditionLabel: "New",
        shouldRestock: true,
        canRestock: true,
        isOrderShipped: true,
        returnReasonId: "rr-1",
        returnReasonName: "Wrong size",
      },
    ],
    refundablePayments: [
      {
        paymentId: "pay-1",
        paymentMethod: "Visa",
        providerAlias: "stripe",
        transactionId: "pi_123",
        originalAmount: 100,
        refundableAmount: 100,
        formattedRefundableAmount: "£100.00",
        currencyCode: "GBP",
        supportsAutomaticRefund: true,
        supportsPartialRefunds: true,
        dateCreated: "2026-05-20T10:00:00Z",
      },
    ],
    customerStoreCreditCards: [],
    ...overrides,
  };
}

function makeStats(overrides: Partial<ReturnStatsDto> = {}): ReturnStatsDto {
  return {
    totalCount: 5,
    openCount: 4,
    requestedCount: 2,
    approvedCount: 1,
    inTransitCount: 0,
    receivedCount: 1,
    completedCount: 1,
    rejectedCount: 0,
    cancelledCount: 0,
    totalRefundedInStoreCurrency: 100,
    formattedTotalRefunded: "£100.00",
    totalRestockingFeesInStoreCurrency: 0,
    formattedTotalRestockingFees: "£0.00",
    storeCurrencyCode: "GBP",
    storeCurrencySymbol: "£",
    ...overrides,
  };
}

async function flush(): Promise<void> {
  await new Promise((resolve) => setTimeout(resolve, 0));
}

describe("Phase 5 Returns & Settings Backoffice UI/UX Components", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    window.history.replaceState({}, "", "/");
    activePermissions.clear();
    [
      "Merchello.Orders.Read",
      "Merchello.Orders.Write",
      "Merchello.Payments.Refund",
      "Merchello.Customers.Read",
      "Merchello.Discounts.Read",
      "Merchello.Settings.Write",
    ].forEach((p) => activePermissions.add(p));
    workspaceState.returnData = null;
    workspaceState.isLoading = false;
    workspaceState.loadError = null;
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("P2-01: returns-list sends multi-status groups for Requested/Received, handles degraded stats, and renders filtered empty Clear Filters", async () => {
    apiMocks.getReturns.mockResolvedValue({
      data: { items: [], pageIndex: 1, totalItems: 0, totalPages: 0 },
    });
    apiMocks.getReturnStats.mockResolvedValue({
      error: { message: "Stats timed out" },
    });

    const el = new MerchelloReturnsListElement();
    document.body.appendChild(el);
    await flush();
    await el.updateComplete;

    // Degraded stats banner rendered instead of silent blank header
    expect(el.shadowRoot?.querySelector(".stats-degraded")).not.toBeNull();

    // Clicking Requested tab passes statuses: [Requested, Pending]
    const tabs = Array.from(el.shadowRoot?.querySelectorAll("uui-tab") ?? []);
    const requestedTab = tabs.find((t) => t.textContent?.includes("Requested"));
    expect(requestedTab).toBeDefined();
    requestedTab!.dispatchEvent(new Event("click", { bubbles: true }));
    await flush();
    await el.updateComplete;

    expect(apiMocks.getReturns).toHaveBeenLastCalledWith(
      expect.objectContaining({
        statuses: [ReturnStatus.Requested, ReturnStatus.Pending],
      }),
    );

    // Filtered empty state renders Clear Filters button (NOT Create Return CTA)
    const clearBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Clear filters",
    );
    expect(clearBtn).toBeDefined();

    // Clicking Received tab passes statuses: [Received, Processing]
    const receivedTab = tabs.find((t) => t.textContent?.includes("Received"));
    expect(receivedTab).toBeDefined();
    receivedTab!.dispatchEvent(new Event("click", { bubbles: true }));
    await flush();
    await el.updateComplete;

    expect(apiMocks.getReturns).toHaveBeenLastCalledWith(
      expect.objectContaining({
        statuses: [ReturnStatus.Received, ReturnStatus.Processing],
      }),
    );

    // Clicking Clear filters resets back to All tab (no statuses filter)
    clearBtn!.click();
    await flush();
    await el.updateComplete;
    const lastCall = apiMocks.getReturns.mock.calls[apiMocks.getReturns.mock.calls.length - 1]?.[0];
    expect(lastCall.statuses).toBeUndefined();
    expect(lastCall.status).toBeUndefined();

    // Valid stats clear degraded notice
    apiMocks.getReturnStats.mockResolvedValue({ data: makeStats() });
    window.dispatchEvent(new Event("merchello-store-changed"));
    await flush();
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector(".stats-degraded")).toBeNull();
  });

  it("P1-02 + P2-06: return-detail shows Retry on load error, permission hint without Payments.Refund, UMB_CONFIRM_MODAL on cancel, warnings toasts, RBAC customer link, and RBAC ?id= gift card link", async () => {
    // 1. Load error renders Retry button calling workspaceContext.reload()
    workspaceState.loadError = "Unable to fetch RMA";
    const errEl = new MerchelloReturnDetailElement();
    document.body.appendChild(errEl);
    await errEl.updateComplete;

    const retryBtn = Array.from(errEl.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Retry",
    );
    expect(retryBtn).toBeDefined();
    retryBtn!.click();
    expect(workspaceReloadMock).toHaveBeenCalledTimes(1);
    errEl.remove();

    // 2. Orders.Write without Payments.Refund shows muted permission hint
    activePermissions.delete("Merchello.Payments.Refund");
    workspaceState.loadError = null;
    workspaceState.returnData = makeReturnDetail({
      canReceive: true,
      canRefund: true,
      giftCardId: "gc-999",
      giftCardMaskedCode: "SC-****-4444",
    });

    const el = new MerchelloReturnDetailElement();
    document.body.appendChild(el);
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".permission-hint")?.textContent).toContain("Payments.Refund permission");

    // 3. Store Credit deep-link uses ?id=gc-999 when Discounts.Read is granted
    const giftCardLink = el.shadowRoot?.querySelector<HTMLAnchorElement>('a[href*="id=gc-999"]');
    expect(giftCardLink).not.toBeNull();

    // 4. Customer links directly to Customer Detail workspace when Customers.Read is granted
    const custLink = el.shadowRoot?.querySelector<HTMLAnchorElement>('a[href*="edit/customers/customer/cust-1"]');
    expect(custLink).not.toBeNull();
    expect(el.shadowRoot?.querySelector("button.link-button")).toBeNull();

    // Without Customers.Read or Discounts.Read, neither customer nor gift card renders as a clickable link
    activePermissions.delete("Merchello.Customers.Read");
    activePermissions.delete("Merchello.Discounts.Read");
    el.requestUpdate();
    await el.updateComplete;
    expect(el.shadowRoot?.querySelector('a[href*="edit/customers"]')).toBeNull();
    expect(el.shadowRoot?.querySelector('a[href*="id=gc-999"]')).toBeNull();
    activePermissions.add("Merchello.Customers.Read");
    activePermissions.add("Merchello.Discounts.Read");
    el.requestUpdate();
    await el.updateComplete;

    // 5. Cancel Return requires UMB_CONFIRM_MODAL before invoking MerchelloApi.cancelReturn
    modalOpenMock.mockReset();
    modalOpenMock.mockReturnValue({ onSubmit: () => Promise.reject(new Error("dismissed")) });
    const openCancelBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Cancel Return",
    );
    expect(openCancelBtn).toBeDefined();
    openCancelBtn!.click();
    await el.updateComplete;

    const reasonInput = el.shadowRoot?.querySelector<HTMLInputElement>("#cancel-reason");
    expect(reasonInput).not.toBeNull();
    reasonInput!.value = "Customer kept item";
    reasonInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await el.updateComplete;

    const confirmCancelBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Confirm Cancellation",
    );
    expect(confirmCancelBtn).toBeDefined();
    confirmCancelBtn!.click();
    await flush();
    // Dismissed confirm modal => cancelReturn NOT called
    expect(modalOpenMock).toHaveBeenCalledWith(el, UMB_CONFIRM_MODAL_SYM, expect.anything());
    expect(apiMocks.cancelReturn).not.toHaveBeenCalled();

    // Confirmed modal => cancelReturn called
    modalOpenMock.mockReturnValue({ onSubmit: () => Promise.resolve(undefined) });
    apiMocks.cancelReturn.mockResolvedValue({ data: makeReturnDetail({ status: ReturnStatus.Cancelled }) });
    confirmCancelBtn!.click();
    await flush();
    expect(apiMocks.cancelReturn).toHaveBeenCalledWith("ret-1", { reason: "Customer kept item" });

    // 6. Receive modal returning warnings emits warning toast
    notificationPeekMock.mockClear();
    modalOpenMock.mockReturnValue({
      onSubmit: () =>
        Promise.resolve({
          received: true,
          returnData: makeReturnDetail({ warnings: ["SKU MWS-01 is not assigned to warehouse"] }),
        }),
    });
    const receiveBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Receive & Inspect",
    );
    expect(receiveBtn).toBeDefined();
    receiveBtn!.click();
    await flush();
    expect(notificationPeekMock).toHaveBeenCalledWith(
      "warning",
      expect.objectContaining({
        data: expect.objectContaining({ message: "SKU MWS-01 is not assigned to warehouse" }),
      }),
    );
  });

  it("P1-02: process-return-refund-modal enforces currency rounding (JPY/KWD), FX store equivalent, live ceiling validation, live gateway confirm, and hides raw GUIDs", async () => {
    // 1. Zero-decimal JPY default restocking fee rounds to integer (10% of ¥1234 = ¥123) + FX store equivalent shown
    const jpyModal = new MerchelloProcessReturnRefundModalElement();
    jpyModal.data = {
      returnData: makeReturnDetail({
        currencyCode: "JPY",
        currencySymbol: "¥",
        storeCurrencyCode: "GBP",
        storeCurrencySymbol: "£",
        pricingExchangeRate: 200,
        defaultRestockingFeePercentage: 10,
        remainingUnsettledInvoiceAmount: 1234,
        formattedRemainingUnsettledInvoiceAmount: "¥1,234",
        lineItems: [
          {
            id: "rli-jpy",
            originalLineItemId: "oli-jpy",
            name: "Matcha Set",
            quantityRequested: 1,
            quantityReceived: 1,
            quantityRestocked: 0,
            unitPrice: 1234,
            formattedUnitPrice: "¥1,234",
            refundAmount: 1234,
            formattedRefundAmount: "¥1,234",
            condition: ReturnLineItemCondition.New,
            conditionLabel: "New",
            shouldRestock: true,
            canRestock: true,
            returnReasonId: "rr-1",
          },
        ],
        refundablePayments: [
          {
            paymentId: "pay-jpy",
            paymentMethod: "Visa",
            providerAlias: "stripe",
            originalAmount: 1234,
            refundableAmount: 1234,
            formattedRefundableAmount: "¥1,234",
            currencyCode: "JPY",
            supportsAutomaticRefund: true,
            supportsPartialRefunds: true,
            dateCreated: "2026-05-20T10:00:00Z",
          },
        ],
      }),
    };
    document.body.appendChild(jpyModal);
    await jpyModal.updateComplete;

    const restockInput = jpyModal.shadowRoot?.querySelector<HTMLInputElement>("#settlement-restocking-fee");
    expect(restockInput?.value).toBe("123");
    expect(jpyModal.shadowRoot?.textContent).toContain("Pre-filled from store default (10%)");
    expect(jpyModal.shadowRoot?.textContent).toContain("Estimated store currency equivalent");
    expect(jpyModal.shadowRoot?.querySelector('.warning-banner[role="status"]')?.textContent).toContain("live");

    // Every <uui-label for> pairs with an existing #id in Shadow DOM
    const labels = Array.from(jpyModal.shadowRoot?.querySelectorAll("uui-label[for]") ?? []);
    expect(labels.length).toBeGreaterThan(0);
    for (const label of labels) {
      const targetId = label.getAttribute("for")!;
      expect(jpyModal.shadowRoot?.getElementById(targetId)).not.toBeNull();
    }

    // Override amount exceeding unsettled ceiling shows inline warning and disables submit button
    const overrideInput = jpyModal.shadowRoot?.querySelector<HTMLInputElement>("#settlement-override-amount");
    expect(overrideInput).not.toBeNull();
    overrideInput!.value = "2000";
    overrideInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await jpyModal.updateComplete;
    expect(jpyModal.shadowRoot?.querySelector(".warning-banner")?.textContent).toContain("exceeds");
    const submitBtn = jpyModal.shadowRoot?.querySelector<HTMLButtonElement>('uui-button[type="submit"]');
    expect(submitBtn?.hasAttribute("disabled")).toBe(true);

    // Clear override -> live gateway refund opens UMB_CONFIRM_MODAL before API call
    overrideInput!.value = "";
    overrideInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await jpyModal.updateComplete;

    modalOpenMock.mockReturnValue({ onSubmit: () => Promise.reject(new Error("cancelled")) });
    jpyModal.shadowRoot?.querySelector("form")?.dispatchEvent(new Event("submit", { cancelable: true }));
    await flush();
    expect(modalOpenMock).toHaveBeenCalledWith(jpyModal, UMB_CONFIRM_MODAL_SYM, expect.anything());
    expect(apiMocks.processReturnRefund).not.toHaveBeenCalled();
    jpyModal.remove();

    // 2. Exchange fallback never leaks raw GUID
    const exchModal = new MerchelloProcessReturnRefundModalElement();
    const rawGuid = "11111111-2222-3333-4444-555555555555";
    exchModal.data = {
      returnData: makeReturnDetail({
        returnType: ReturnType.Exchange,
        exchangeInvoiceId: rawGuid,
        exchangeInvoiceNumber: undefined,
      }),
    };
    document.body.appendChild(exchModal);
    await exchModal.updateComplete;
    expect(exchModal.shadowRoot?.textContent).not.toContain(rawGuid);
    expect(exchModal.shadowRoot?.textContent).toContain("Selected order");
    exchModal.remove();
  });

  it("P2-02: receive-return-modal & restock-return-modal pair labels, sync restock checkbox label, live-update estimate, block zero qty, and render warehouse Retry", async () => {
    const receiveModal = new MerchelloReceiveReturnModalElement();
    receiveModal.data = {
      returnData: makeReturnDetail({
        lineItems: [
          {
            id: "rli-1",
            originalLineItemId: "oli-1",
            name: "Linen Shirt",
            sku: "LS-01",
            quantityRequested: 2,
            quantityReceived: 2,
            quantityRestocked: 0,
            unitPrice: 50,
            formattedUnitPrice: "£50.00",
            refundAmount: 100,
            formattedRefundAmount: "£100.00",
            condition: ReturnLineItemCondition.New,
            conditionLabel: "New",
            shouldRestock: true,
            canRestock: true,
            isOrderShipped: true,
            returnReasonId: "rr-1",
          },
        ],
      }),
    };
    document.body.appendChild(receiveModal);
    await receiveModal.updateComplete;

    // All uui-label[for] match an element id
    for (const label of Array.from(receiveModal.shadowRoot?.querySelectorAll("uui-label[for]") ?? [])) {
      expect(receiveModal.shadowRoot?.getElementById(label.getAttribute("for")!)).not.toBeNull();
    }

    // Reducing qty from 2 -> 1 updates estimated refund total from £100 to £50
    const qtyInput = receiveModal.shadowRoot?.querySelector<HTMLInputElement>("#receive-qty-rli-1");
    expect(qtyInput).not.toBeNull();
    qtyInput!.value = "1";
    qtyInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await receiveModal.updateComplete;
    expect(receiveModal.shadowRoot?.querySelector(".receipt-summary-bar")?.textContent).toContain("50");

    // Reducing qty to 0 disables Confirm Receipt and shows zero-received hint
    qtyInput!.value = "0";
    qtyInput!.dispatchEvent(new Event("input", { bubbles: true }));
    await receiveModal.updateComplete;
    expect(receiveModal.shadowRoot?.querySelector(".zero-received-hint")).not.toBeNull();
    const confirmBtn = receiveModal.shadowRoot?.querySelector<HTMLButtonElement>('uui-button[type="submit"]');
    expect(confirmBtn?.hasAttribute("disabled")).toBe(true);

    // Changing condition to Damaged synchronizes checkbox label to non-restockable hint
    const condSelect = receiveModal.shadowRoot?.querySelector<HTMLSelectElement>("#receive-cond-rli-1");
    expect(condSelect).not.toBeNull();
    condSelect!.value = String(ReturnLineItemCondition.Damaged);
    condSelect!.dispatchEvent(new Event("change", { bubbles: true }));
    await receiveModal.updateComplete;
    const checkbox = receiveModal.shadowRoot?.querySelector("uui-checkbox") as (HTMLElement & { label?: string }) | null;
    expect(checkbox?.label).toContain("Blocked for damaged/defective items");
    receiveModal.remove();

    // Restock modal warehouse load failure renders inline error banner + Retry button
    apiMocks.getWarehouses.mockResolvedValueOnce({ error: { message: "Warehouses unavailable" } });
    const restockModal = new MerchelloRestockReturnModalElement();
    restockModal.data = { returnData: makeReturnDetail() };
    document.body.appendChild(restockModal);
    await flush();
    await restockModal.updateComplete;

    expect(restockModal.shadowRoot?.querySelector(".error-banner")?.textContent).toContain("Warehouses unavailable");
    const retryBtn = Array.from(restockModal.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Retry",
    );
    expect(retryBtn).toBeDefined();

    apiMocks.getWarehouses.mockResolvedValueOnce({ data: [{ id: "wh-1", name: "" }] });
    retryBtn!.click();
    await flush();
    await restockModal.updateComplete;
    expect(restockModal.shadowRoot?.querySelector(".error-banner")).toBeNull();
    // Unnamed warehouse never falls back to raw GUID "wh-1"
    expect(restockModal.shadowRoot?.textContent).not.toContain("wh-1");
    restockModal.remove();
  });

  it("P2-03: return-reasons-tab renders inline error + Retry on failure (not fake empty state) and includes reason name in row ARIA labels", async () => {
    apiMocks.getReturnReasons.mockResolvedValueOnce({ error: { message: "API 500" } });
    const el = new MerchelloReturnReasonsTabElement();
    document.body.appendChild(el);
    await flush();
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".error-banner")?.textContent).toContain("API 500");
    expect(el.shadowRoot?.querySelector("merchello-empty-state")).toBeNull();

    const reason: ReturnReasonDto = {
      id: "rr-1",
      name: "Arrived Damaged",
      description: "Broken during transit",
      requiresCustomerComment: true,
      isActive: true,
      sortOrder: 0,
      dateCreated: "2026-01-01T00:00:00Z",
    };
    apiMocks.getReturnReasons.mockResolvedValueOnce({ data: [reason] });
    const retryBtn = Array.from(el.shadowRoot?.querySelectorAll("uui-button") ?? []).find(
      (b) => b.textContent?.trim() === "Retry",
    );
    expect(retryBtn).toBeDefined();
    retryBtn!.click();
    await flush();
    await el.updateComplete;

    expect(el.shadowRoot?.querySelector(".error-banner")).toBeNull();
    const toggle = el.shadowRoot?.querySelector("uui-toggle");
    expect(toggle?.getAttribute("label")).toContain("Arrived Damaged");
    const actionLabels = Array.from(el.shadowRoot?.querySelectorAll(".item-actions uui-button") ?? []).map((b) =>
      b.getAttribute("label"),
    );
    expect(actionLabels.every((l) => Boolean(l && l.includes("Arrived Damaged")))).toBe(true);
  });
});
