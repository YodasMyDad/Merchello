import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { InvoicePaymentStatus, PaymentType } from "@orders/types/order.types.js";

const apiMocks = vi.hoisted(() => ({
  previewRefund: vi.fn(),
  processRefund: vi.fn(),
  getPaymentLinkProviders: vi.fn(),
  getPaymentLink: vi.fn(),
  getInvoicePayments: vi.fn(),
  getPaymentStatus: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalBaseElement: class extends LitElement {
      data: unknown;
      value: unknown;
      modalContext?: { submit: () => void; reject: () => void };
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

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({ refundQuickAmountPercentages: [50] }),
}));

vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn().mockResolvedValue({ permissions: ["Merchello.Orders.Write", "Merchello.Orders.Refund"] }),
  getCurrentPermissionsUserId: () => "user-1",
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));

if (typeof HTMLElement !== "undefined") {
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

import { MerchelloRefundModalElement } from "@orders/modals/refund-modal.element.js";
import { MerchelloPaymentLinkPanelElement } from "@orders/components/payment-link-panel.element.js";
import { MerchelloPaymentPanelElement } from "@orders/components/payment-panel.element.js";

describe("Phase 1 Chargeback & Dispute UI Guards (P1-01, P2-02, P2-06)", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.previewRefund.mockResolvedValue({
      data: {
        refundableAmount: 50,
        requestedAmount: 50,
        isRefundLimitExceeded: false,
      },
    });
    apiMocks.getPaymentLinkProviders.mockResolvedValue({
      data: [{ alias: "stripe", displayName: "Stripe" }],
    });
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("P2-02: refund modal displays Charged Back and Already Refunded separately without mislabeling chargebacks", async () => {
    const modal = new MerchelloRefundModalElement();
    modal.data = {
      payment: {
        id: "pay-mixed",
        invoiceId: "inv-mixed",
        paymentType: PaymentType.Payment,
        isPaymentSuccessful: true,
        dateCreated: "2026-06-01T00:00:00Z",
        amount: 100,
        refundableAmount: 50,
        refundedAmount: 10,
        chargedBackAmount: 40,
        currencyCode: "USD",
        currencySymbol: "$",
        paymentProviderAlias: "stripe",
        canRefundViaProvider: true,
        supportsPartialRefunds: true,
      },
    };

    document.body.appendChild(modal);
    await new Promise((r) => setTimeout(r, 0));
    await modal.updateComplete;

    const text = modal.shadowRoot?.textContent ?? "";
    expect(text).toContain("Already Refunded:");
    expect(text).toContain("-$10.00");
    expect(text).toContain("Charged Back:");
    expect(text).toContain("-$40.00");
    expect(text).not.toContain("-$50.00");
  });

  it("P2-02: refund modal hides Already Refunded row when reversal is purely a chargeback", async () => {
    const modal = new MerchelloRefundModalElement();
    modal.data = {
      payment: {
        id: "pay-chb-only",
        invoiceId: "inv-chb-only",
        paymentType: PaymentType.Payment,
        isPaymentSuccessful: true,
        dateCreated: "2026-06-01T00:00:00Z",
        amount: 100,
        refundableAmount: 60,
        refundedAmount: 0,
        chargedBackAmount: 40,
        currencyCode: "USD",
        currencySymbol: "$",
        paymentProviderAlias: "stripe",
        canRefundViaProvider: true,
        supportsPartialRefunds: true,
      },
    };

    document.body.appendChild(modal);
    await new Promise((r) => setTimeout(r, 0));
    await modal.updateComplete;

    const text = modal.shadowRoot?.textContent ?? "";
    expect(text).not.toContain("Already Refunded:");
    expect(text).toContain("Charged Back:");
    expect(text).toContain("-$40.00");
  });

  it("P1-01: payment link panel blocks generation and hides Charges badge for charged-back and refunded invoices", async () => {
    apiMocks.getPaymentLink.mockResolvedValue({
      data: {
        hasActiveLink: false,
        isPaid: false,
        isCancelled: false,
        isChargedBack: true,
        isRefunded: false,
      },
    });

    const panel = new MerchelloPaymentLinkPanelElement();
    panel.invoiceId = "inv-chb";
    panel.currencyCode = "USD";
    panel.currencySymbol = "$";
    panel.balanceDue = 100;
    panel.isChargedBack = true;

    document.body.appendChild(panel);
    await new Promise((r) => setTimeout(r, 0));
    await panel.updateComplete;

    const text = panel.shadowRoot?.textContent ?? "";
    expect(text).toContain("Payment links are unavailable for charged-back invoices.");
    expect(text).not.toContain("Generate Link");
    expect(panel.shadowRoot?.querySelector(".link-amount-badge")).toBeNull();
    expect(panel.shadowRoot?.querySelector(".charged-back-notice")).not.toBeNull();
  });

  it("P1-01 & P2-06: payment panel formats gateway dispute status/reason, shows lost chargeback alert, and hides Record Payment + Balance Due", async () => {
    apiMocks.getInvoicePayments.mockResolvedValue({
      data: [
        {
          id: "pay-1",
          invoiceId: "inv-chb-panel",
          paymentType: PaymentType.Payment,
          isPaymentSuccessful: true,
          dateCreated: "2026-06-01T00:00:00Z",
          amount: 100,
          refundableAmount: 0,
          currencyCode: "USD",
          currencySymbol: "$",
          paymentProviderAlias: "stripe",
          isDisputed: false,
          disputeStatus: "lost",
          disputeReason: "product_not_received",
          canRefundViaProvider: false,
          supportsPartialRefunds: false,
        },
      ],
    });
    apiMocks.getPaymentStatus.mockResolvedValue({
      data: {
        status: InvoicePaymentStatus.ChargedBack,
        statusDisplay: "Charged Back",
        statusCssClass: "charged-back",
        invoiceTotal: 100,
        totalPaid: 100,
        totalRefunded: 0,
        totalChargedBack: 100,
        netPayment: 0,
        balanceDue: 100,
        creditDue: 0,
        balanceStatus: "Charged Back",
        balanceStatusCssClass: "balanced",
        balanceStatusLabel: "",
        currencyCode: "USD",
        currencySymbol: "$",
        isCancelled: false,
        hasActiveDispute: false,
      },
    });

    const panel = new MerchelloPaymentPanelElement();
    panel.invoiceId = "inv-chb-panel";
    document.body.appendChild(panel);
    await new Promise((r) => setTimeout(r, 0));
    await panel.updateComplete;

    const text = panel.shadowRoot?.textContent ?? "";
    expect(text).toContain("Dispute: Lost");
    expect(text).toContain("Product not received");
    expect(text).not.toContain("product_not_received");
    expect(text).toContain("$100.00 was clawed back following a lost dispute.");
    expect(text).not.toContain("Record Payment");
    expect(text).not.toContain("Balance Due");
  });

  it.each([
    ["lost", false, true],
    ["won", false, true], // A later dispute was won. The first one still has its chargeback.
    ["resolved_unknown", false, false],
    ["open", true, false],
  ])("payment panel offers to win a lost dispute while its chargeback counts (%s)", async (disputeStatus, isDisputed, isOffered) => {
    apiMocks.getInvoicePayments.mockResolvedValue({
      data: [{
        id: "pay-1", paymentType: PaymentType.Payment, isPaymentSuccessful: true, amount: 100, chargedBackAmount: 40, refundableAmount: 0,
        currencyCode: "USD", dateCreated: "2026-01-01T12:00:00Z", isDisputed, disputeStatus, refunds: [],
      }],
    });
    apiMocks.getPaymentStatus.mockResolvedValue({ data: { status: InvoicePaymentStatus.Paid, statusDisplay: "Paid", currencyCode: "USD" } });

    const panel = new MerchelloPaymentPanelElement();
    panel.invoiceId = "inv-two-disputes";
    document.body.appendChild(panel);
    await new Promise((r) => setTimeout(r, 0));
    await panel.updateComplete;

    expect(panel.shadowRoot?.querySelector('uui-button[label="Mark Dispute Won"]') !== null).toBe(isOffered);
  });

  it.each([true, false])("payment panel offers Record Payment only when the server allows it (%s)", async (canRecordPayment) => {
    apiMocks.getInvoicePayments.mockResolvedValue({ data: [] });
    apiMocks.getPaymentStatus.mockResolvedValue({
      data: {
        // Unmatched money was given back: the order reads "Refunded" but can still be paid
        status: InvoicePaymentStatus.Refunded,
        statusDisplay: "Refunded",
        statusCssClass: "refunded",
        invoiceTotal: 100,
        totalPaid: 40,
        totalRefunded: 40,
        netPayment: 0,
        balanceDue: 100,
        creditDue: 0,
        balanceStatus: "Refunded",
        balanceStatusCssClass: "balanced",
        balanceStatusLabel: "",
        currencyCode: "USD",
        currencySymbol: "$",
        isCancelled: false,
        canRecordPayment,
      },
    });

    const panel = new MerchelloPaymentPanelElement();
    panel.invoiceId = "inv-unmatched-returned";
    document.body.appendChild(panel);
    await new Promise((r) => setTimeout(r, 0));
    await panel.updateComplete;

    const button = panel.shadowRoot?.querySelector('uui-button[label="Record Payment"]');
    expect(button !== null).toBe(canRecordPayment);
  });

  it.each([
    ["underpaid", "Balance Due", "$30.00"],
    ["balanced", "", "$0.00"],
  ])("payment panel shows a balance only when the order is underpaid (%s)", async (cssClass, label, shown) => {
    apiMocks.getInvoicePayments.mockResolvedValue({ data: [] });
    apiMocks.getPaymentStatus.mockResolvedValue({
      data: {
        status: InvoicePaymentStatus.PartiallyRefunded,
        statusDisplay: "Partially Refunded",
        statusCssClass: "partial",
        invoiceTotal: 80,
        totalPaid: 80,
        totalRefunded: 30,
        netPayment: 50,
        balanceDue: 30,
        creditDue: 0,
        balanceStatusCssClass: cssClass,
        balanceStatusLabel: label,
        currencyCode: "USD",
        currencySymbol: "$",
        isCancelled: false,
        canRecordPayment: true,
      },
    });

    const panel = new MerchelloPaymentPanelElement();
    panel.invoiceId = "inv-part-refund";
    document.body.appendChild(panel);
    await new Promise((r) => setTimeout(r, 0));
    await panel.updateComplete;

    const row = panel.shadowRoot?.querySelector(".status-row.total:last-child")?.textContent?.replace(/\s+/g, " ").trim();
    expect(row).toBe(`Balance Due ${shown}`);
  });
});
