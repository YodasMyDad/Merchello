import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PaymentCaptureStatus, type OrderDetailDto, type OrderListItemDto, type PaymentDto } from "@orders/types/order.types.js";

const api = vi.hoisted(() => ({
  getInvoicePayments: vi.fn(),
  getPaymentStatus: vi.fn(),
  getManualPaymentFormFields: vi.fn(),
  recordManualPayment: vi.fn(),
  previewRefund: vi.fn(),
  processRefund: vi.fn(),
  resolveUnconfirmedRefund: vi.fn(),
  resolvePaymentDispute: vi.fn(),
  capturePayment: vi.fn(),
  cancelInvoice: vi.fn(),
  batchMarkAsPaid: vi.fn(),
  getCountries: vi.fn().mockResolvedValue({ data: [] }),
  getCustomOrderStatuses: vi.fn().mockResolvedValue({ data: [] }),
  getTagSuggestions: vi.fn().mockResolvedValue({ data: [] }),
}));

const contexts = vi.hoisted(() => ({
  modalManager: { open: vi.fn() },
  notifications: { peek: vi.fn() },
  workspace: { load: vi.fn(), reload: vi.fn() },
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      consumeContext(): void {}
      observe(): void {}
    },
    UmbModalToken: class {
      constructor(public alias: string) {}
    },
    UMB_MODAL_MANAGER_CONTEXT: "modalManager",
    UMB_CONFIRM_MODAL: Symbol("UMB_CONFIRM_MODAL"),
  };
});
vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(name: keyof typeof contexts, use: (context: unknown) => void): void {
        if (name === "modalManager" || name === "notifications") use(contexts[name]);
      }
      observe(): void {}
    },
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: "notifications" }));
vi.mock("@umbraco-cms/backoffice/workspace", () => ({ UMB_WORKSPACE_CONTEXT: "workspace" }));
vi.mock("@umbraco-cms/backoffice/current-user", () => ({ UMB_CURRENT_USER_CONTEXT: "currentUser" }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: api }));
vi.mock("@api/store-settings.js", () => ({
  isSimpleMode: () => false,
  getCurrencyCode: () => "GBP",
  getCurrencySymbol: () => "£",
  getStoreSettings: vi.fn().mockResolvedValue({ refundQuickAmountPercentages: [] }),
}));
vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn().mockResolvedValue({ permissions: [] }),
  getCurrentPermissionsUserId: () => "user-1",
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));
// Parts of the order page that have nothing to do with payments
vi.mock("@shared/presence/editing-presence.element.js", () => ({}));
vi.mock("@shared/components/actions-dropdown.element.js", () => ({}));
vi.mock("@orders/components/subscription-set-up-panel.element.js", () => ({}));
vi.mock("@orders/components/payment-link-panel.element.js", () => ({}));
vi.mock("@orders/components/waiting-gift-cards-panel.element.js", () => ({}));

vi.stubGlobal(
  "ResizeObserver",
  class {
    observe(): void {}
    unobserve(): void {}
    disconnect(): void {}
  },
);
HTMLElement.prototype.hidePopover = () => {};
HTMLElement.prototype.attachInternals = function () {
  return {
    setFormValue: () => {},
    setValidity: () => {},
    checkValidity: () => true,
    states: new Set(),
    validity: { valid: true },
  } as unknown as ElementInternals;
};

import { MerchelloOrderDetailElement } from "@orders/components/order-detail.element.js";
import { MerchelloPaymentPanelElement } from "@orders/components/payment-panel.element.js";
import { MerchelloCancelInvoiceModalElement } from "@orders/modals/cancel-invoice-modal.element.js";
import { MerchelloManualPaymentModalElement } from "@orders/modals/manual-payment-modal.element.js";
import { MerchelloRefundModalElement } from "@orders/modals/refund-modal.element.js";
import { MerchelloResolveDisputeModalElement } from "@orders/modals/resolve-dispute-modal.element.js";
import { MerchelloMarkAsPaidModalElement } from "@outstanding/modals/mark-as-paid-modal.element.js";
import { MerchelloOutstandingListElement } from "@outstanding/components/outstanding-list.element.js";
import { UnconfirmedRefundAction } from "@returns/types/return.types.js";

type Dialog = HTMLElement & { data?: unknown; value?: unknown; updateComplete: Promise<boolean>; modalContext?: unknown };
type Methods = Record<string, (...args: unknown[]) => unknown>;
const inside = (element: unknown): Methods => element as Methods;
const settle = (): Promise<void> => new Promise((resolve) => setTimeout(resolve, 0));

/** The dialogs that the page opened, as Umbraco keeps them: Escape removes the dialog whatever it is doing. */
const opened: Array<{ dialog: Dialog; pressEscape: () => void }> = [];

function useDialog(create: () => Dialog): void {
  contexts.modalManager.open.mockImplementation((_host: unknown, _token: unknown, args: { data: unknown }) => {
    const dialog = create();
    dialog.data = args.data;
    const closed = new Promise<unknown>((resolve, reject) => {
      const close = (settleModal: () => void) => (): void => {
        dialog.remove();
        settleModal();
      };
      dialog.modalContext = { submit: close(() => resolve(dialog.value)), reject: close(() => reject(undefined)) };
      opened.push({ dialog, pressEscape: close(() => reject(undefined)) });
    });
    document.body.append(dialog);
    return { onSubmit: () => closed };
  });
}

function pendingAnswer(call: ReturnType<typeof vi.fn>): (answer: unknown) => void {
  let answer!: (value: unknown) => void;
  call.mockReturnValueOnce(new Promise((resolve) => (answer = resolve)));
  return answer;
}

const notices = (): Array<[string, string]> =>
  contexts.notifications.peek.mock.calls.map(([color, args]) => [color as string, args.data.headline as string]);

const payment = {
  id: "payment-1",
  invoiceId: "invoice-1",
  amount: 100,
  refundableAmount: 100,
  refundedAmount: 0,
  currencyCode: "GBP",
  currencySymbol: "£",
  paymentProviderAlias: "stripe",
  canRefundViaProvider: true,
  supportsPartialRefunds: true,
} as unknown as PaymentDto;

const status = {
  balanceDue: 50,
  creditDue: 0,
  canRecordPayment: true,
  currencyCode: "GBP",
  currencySymbol: "£",
  storeCurrencyCode: "GBP",
  storeCurrencySymbol: "£",
};

beforeEach(() => {
  vi.clearAllMocks();
  opened.length = 0;
  api.getInvoicePayments.mockResolvedValue({ data: [payment] });
  api.getPaymentStatus.mockResolvedValue({ data: status });
  api.getManualPaymentFormFields.mockResolvedValue({ data: [] });
  api.previewRefund.mockResolvedValue({ data: { refundableAmount: 100, requestedAmount: 100 } });
});
afterEach(() => document.body.replaceChildren());

describe("the payment panel, when a dialog is closed before the server answered", () => {
  const onRecorded = vi.fn();
  const onRefunded = vi.fn();

  async function showPanel(): Promise<MerchelloPaymentPanelElement> {
    const panel = new MerchelloPaymentPanelElement();
    panel.invoiceId = "invoice-1";
    panel.addEventListener("payment-recorded", onRecorded);
    panel.addEventListener("refund-processed", onRefunded);
    document.body.append(panel);
    await settle();
    await panel.updateComplete;
    api.getInvoicePayments.mockClear();
    return panel;
  }

  async function openManualPayment(panel: MerchelloPaymentPanelElement): Promise<Dialog> {
    useDialog(() => new MerchelloManualPaymentModalElement());
    void inside(panel)._openManualPaymentModal();
    await settle();
    return opened[opened.length - 1].dialog;
  }

  const recordButton = (panel: MerchelloPaymentPanelElement): Element =>
    panel.shadowRoot!.querySelector('uui-button[label="Record Payment"]')!;

  it("shows a manual payment that was recorded after all", async () => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.recordManualPayment);
    void inside(await openManualPayment(panel))._handleSave();
    opened[0].pressEscape();
    await settle();
    expect(notices()).toEqual([]);

    answer({ data: payment });
    await settle();

    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
    expect(notices()).toEqual([["positive", "Payment Recorded"]]);
    expect(onRecorded).toHaveBeenCalledTimes(1);
  });

  it("does not record the same payment twice while the first answer is still to come", async () => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.recordManualPayment);
    void inside(await openManualPayment(panel))._handleSave();
    opened[0].pressEscape();
    await settle();
    await panel.updateComplete;

    expect(recordButton(panel).hasAttribute("disabled")).toBe(true);
    void inside(panel)._openManualPaymentModal();
    void inside(panel)._openRefundModal(payment);
    await settle();
    expect(opened).toHaveLength(1);

    answer({ data: payment });
    await settle();
    await panel.updateComplete;
    expect(recordButton(panel).hasAttribute("disabled")).toBe(false);
  });

  it("says that a manual payment failed, and shows the invoice as it is now", async () => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.recordManualPayment);
    void inside(await openManualPayment(panel))._handleSave();
    opened[0].pressEscape();
    await settle();
    answer({ error: new Error("No answer") });
    await settle();

    expect(contexts.notifications.peek).toHaveBeenCalledTimes(1);
    expect(contexts.notifications.peek.mock.calls[0][0]).toBe("danger");
    expect(contexts.notifications.peek.mock.calls[0][1].data.message).toBe("No answer");
    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
    expect(onRecorded).toHaveBeenCalledTimes(1);
  });

  it("stays as it is when the dialog is cancelled without a request", async () => {
    const panel = await showPanel();
    await openManualPayment(panel);
    opened[0].pressEscape();
    await settle();

    expect(api.getInvoicePayments).not.toHaveBeenCalled();
    expect(notices()).toEqual([]);
    expect(onRecorded).not.toHaveBeenCalled();
  });

  it("shows one notice when the answer was seen", async () => {
    const panel = await showPanel();
    api.recordManualPayment.mockResolvedValueOnce({ data: payment });
    void inside(await openManualPayment(panel))._handleSave();
    await settle();

    expect(notices()).toEqual([["positive", "Payment Recorded"]]);
    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
  });

  async function openRefund(panel: MerchelloPaymentPanelElement, of = payment): Promise<Dialog> {
    useDialog(() => new MerchelloRefundModalElement());
    void inside(panel)._openRefundModal(of);
    await settle();
    const { dialog } = opened[opened.length - 1];
    Object.assign(dialog, { _reason: "Damaged" });
    return dialog;
  }

  it("shows a refund that was made after all", async () => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.processRefund);
    void inside(await openRefund(panel))._handleSave();
    opened[0].pressEscape();
    await settle();
    answer({ data: payment });
    await settle();

    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
    expect(notices()).toEqual([["positive", "Refund Processed"]]);
    expect(onRefunded).toHaveBeenCalledTimes(1);
  });

  it("says that a refund failed", async () => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.processRefund);
    void inside(await openRefund(panel))._handleSave();
    opened[0].pressEscape();
    await settle();
    answer({ error: new Error("Card expired"), statusCode: 400 });
    await settle();

    expect(contexts.notifications.peek.mock.calls[0][0]).toBe("danger");
    expect(contexts.notifications.peek.mock.calls[0][1].data.message).toBe("Card expired");
    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
  });

  it.each([
    [UnconfirmedRefundAction.RecordAsRefunded, [["positive", "Refund Processed"]]],
    [UnconfirmedRefundAction.TreatAsNotRefunded, []],
  ])("follows the answer about an earlier refund (%s)", async (action, expected) => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.resolveUnconfirmedRefund);
    const dialog = await openRefund(panel, { ...payment, hasUnconfirmedRefund: true });
    Object.assign(dialog, { _unconfirmedAnswers: { "refund-1": action } });
    void inside(dialog)._handleResolve({ id: "refund-1", paymentId: "payment-1" });
    opened[0].pressEscape();
    await settle();
    answer({});
    await settle();

    expect(notices()).toEqual(expected);
    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
    expect(onRefunded).toHaveBeenCalledTimes(1);
  });

  it("does not say that it captures a payment while another dialog is open", async () => {
    const panel = await showPanel();
    const authorized = { ...payment, isPaymentSuccessful: true, captureStatus: PaymentCaptureStatus.Authorized, authorizedAmount: 100, canCaptureViaProvider: true };
    api.getInvoicePayments.mockResolvedValue({ data: [authorized] });
    await panel.reload();
    inside(panel)._startCapture(authorized);
    await openManualPayment(panel);
    await panel.updateComplete;

    const capture = panel.shadowRoot!.querySelector('uui-button[label="Confirm provider capture"]')!;
    expect(capture.hasAttribute("disabled")).toBe(true);
    expect(capture.textContent!.trim()).toBe("Capture via Provider");
  });

  it("shows how a dispute ended", async () => {
    const panel = await showPanel();
    const answer = pendingAnswer(api.resolvePaymentDispute);
    useDialog(() => new MerchelloResolveDisputeModalElement());
    void inside(panel)._openResolveDisputeModal(payment, true);
    await settle();
    void inside(opened[0].dialog)._handleConfirm();
    opened[0].pressEscape();
    await settle();
    answer({ data: payment });
    await settle();

    expect(notices()).toEqual([["positive", "Dispute Updated"]]);
    expect(contexts.notifications.peek.mock.calls[0][1].data.message).toContain("won");
    expect(api.getInvoicePayments).toHaveBeenCalledTimes(1);
  });
});

describe("the order page, when a dialog is closed before the server answered", () => {
  function showOrder(): MerchelloOrderDetailElement {
    const page = new MerchelloOrderDetailElement();
    // Only the parts that open the dialogs are of interest here
    Object.assign(page, { render: () => undefined });
    document.body.append(page);
    const order = { ...status, id: "invoice-1", invoiceNumber: "INV-1", orders: [], notes: [] } as unknown as OrderDetailDto;
    Object.assign(page, { _order: order, _isLoading: false, _reloadOrderAndPanels: reload });
    return page;
  }
  const reload = vi.fn().mockResolvedValue(undefined);

  it("shows a payment that was recorded after all", async () => {
    const page = showOrder();
    const answer = pendingAnswer(api.recordManualPayment);
    useDialog(() => new MerchelloManualPaymentModalElement());
    void inside(page)._openQuickManualPaymentModal();
    await settle();
    void inside(opened[0].dialog)._handleSave();
    opened[0].pressEscape();
    await settle();

    void inside(page)._openQuickManualPaymentModal();
    await settle();
    expect(opened).toHaveLength(1);

    answer({ data: payment });
    await settle();
    expect(notices()).toEqual([["positive", "Payment Recorded"]]);
    expect(reload).toHaveBeenCalledTimes(1);
  });

  it.each([
    [{ data: { success: true, cancelledOrderCount: 2 } }, "positive", "2 orders cancelled and stock released."],
    [{ data: { success: false, cancelledOrderCount: 0, errorMessage: "Already shipped" } }, "danger", "Already shipped"],
    [{ error: new Error("No answer") }, "danger", "No answer"],
  ])("tells how the cancellation ended", async (result, color, message) => {
    const page = showOrder();
    const answer = pendingAnswer(api.cancelInvoice);
    useDialog(() => new MerchelloCancelInvoiceModalElement());
    void inside(page)._openCancelInvoiceModal();
    await settle();
    Object.assign(opened[0].dialog, { _reason: "Changed their mind" });
    void inside(opened[0].dialog)._handleConfirm();
    opened[0].pressEscape();
    await settle();
    answer(result);
    await settle();

    expect(contexts.notifications.peek).toHaveBeenCalledTimes(1);
    expect(contexts.notifications.peek.mock.calls[0][0]).toBe(color);
    expect(contexts.notifications.peek.mock.calls[0][1].data.message).toBe(message);
    expect(reload).toHaveBeenCalledWith("invoice-1");
  });
});

describe("the payments tab of the order page, when staff leave it before the server answered", () => {
  const order = {
    ...status,
    id: "invoice-1",
    invoiceNumber: "INV-1",
    orders: [],
    notes: [],
    shipments: [],
    tags: [],
    canRecordPayment: true,
  } as unknown as OrderDetailDto;
  const reload = vi.fn().mockResolvedValue(undefined);

  async function show(page: MerchelloOrderDetailElement, tab: string): Promise<void> {
    Object.assign(page, { _activePath: `tab/${tab}` });
    await settle();
    await page.updateComplete;
    await settle();
  }

  async function showPayments(): Promise<{ page: MerchelloOrderDetailElement; panel: MerchelloPaymentPanelElement }> {
    const page = new MerchelloOrderDetailElement();
    Object.assign(page, { _onRouterChange: () => {} }); // The tests choose the tab
    document.body.append(page);
    Object.assign(page, { _order: order, _isLoading: false, _reloadOrderAndPanels: reload });
    await show(page, "payments");
    return { page, panel: page.shadowRoot!.querySelector("merchello-payment-panel")! };
  }

  async function saveAndEscape(panel: MerchelloPaymentPanelElement): Promise<void> {
    useDialog(() => new MerchelloManualPaymentModalElement());
    void inside(panel)._openManualPaymentModal();
    await settle();
    void inside(opened[0].dialog)._handleSave();
    opened[0].pressEscape();
    await settle();
  }

  it("records no second payment on another tab, and shows the answer there", async () => {
    const { page, panel } = await showPayments();
    const answer = pendingAnswer(api.recordManualPayment);
    await saveAndEscape(panel);
    await show(page, "details");
    expect(panel.isConnected).toBe(false);

    void inside(page)._openQuickManualPaymentModal();
    void inside(page)._openCancelInvoiceModal();
    await settle();
    expect(opened).toHaveLength(1);

    api.getInvoicePayments.mockClear();
    answer({ data: payment });
    await settle();
    expect(notices()).toEqual([["positive", "Payment Recorded"]]);
    expect(reload).toHaveBeenCalledTimes(1);
    expect(api.getInvoicePayments).not.toHaveBeenCalled();

    void inside(page)._openQuickManualPaymentModal();
    await settle();
    expect(opened).toHaveLength(2);
  });

  it("offers no second payment when they come back", async () => {
    const { page, panel } = await showPayments();
    const answer = pendingAnswer(api.recordManualPayment);
    await saveAndEscape(panel);
    await show(page, "details");
    await show(page, "payments");
    const next = page.shadowRoot!.querySelector("merchello-payment-panel")!;
    const button = next.shadowRoot!.querySelector('uui-button[label="Record Payment"]')!;
    expect(next).not.toBe(panel);
    expect(button.hasAttribute("disabled")).toBe(true);

    answer({ error: new Error("No answer") });
    await settle();
    await next.updateComplete;
    expect(contexts.notifications.peek.mock.calls.map(([, args]) => args.data.message)).toEqual(["No answer"]);
    expect(button.hasAttribute("disabled")).toBe(false);
  });

  it("says that a capture failed", async () => {
    const authorized = { ...payment, amount: 0, authorizedAmount: 100, captureStatus: 0 } as unknown as PaymentDto;
    const { page, panel } = await showPayments();
    const answer = pendingAnswer(api.capturePayment);
    inside(panel)._startCapture(authorized);
    void inside(panel)._confirmCapture(authorized, false);
    await show(page, "details");
    answer({ error: new Error("Card expired") });
    await settle();
    expect(notices()).toEqual([["danger", "Capture Failed"]]);
  });

  it("says nothing when the whole order was closed", async () => {
    const { page, panel } = await showPayments();
    const answer = pendingAnswer(api.recordManualPayment);
    await saveAndEscape(panel);
    page.remove();
    answer({ data: payment });
    await settle();
    expect(notices()).toEqual([]);
    expect(reload).not.toHaveBeenCalled();
  });
});

describe("the outstanding invoices, when the dialog is closed before the server answered", () => {
  it.each([
    [{ data: { successCount: 2, messages: ["2 invoices marked as paid."] } }, "positive", "Payments recorded"],
    [
      { data: { successCount: 1, messages: ["INV-2 is cancelled.", "1 invoice marked as paid."] } },
      "warning",
      "Marked 1 invoice as paid with warnings",
    ],
    [{ data: { successCount: 0, messages: ["INV-1 is cancelled."] } }, "danger", "Error"],
    [{ error: new Error("No answer") }, "danger", "Error"],
  ])("tells what became of them", async (result, color, headline) => {
    const list = new MerchelloOutstandingListElement();
    const load = vi.fn();
    Object.assign(list, { render: () => undefined, _loadInvoices: load });
    document.body.append(list);
    await settle();
    load.mockClear();
    Object.assign(list, {
      _invoices: ["invoice-1", "invoice-2"].map((id) => ({ ...status, id }) as unknown as OrderListItemDto),
      _selectedInvoiceIds: new Set(["invoice-1", "invoice-2"]),
    });
    const answer = pendingAnswer(api.batchMarkAsPaid);
    useDialog(() => new MerchelloMarkAsPaidModalElement());
    void inside(list)._handleMarkAsPaid();
    await settle();
    void inside(opened[0].dialog)._handleConfirm();
    opened[0].pressEscape();
    await settle();

    void inside(list)._handleMarkAsPaid();
    await settle();
    expect(opened).toHaveLength(1);

    answer(result);
    await settle();
    expect(notices()).toEqual([[color, headline]]);
    expect(load).toHaveBeenCalledTimes(1);
  });
});
