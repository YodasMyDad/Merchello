import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { PaymentLinkHoldReason } from "@payment-providers/types/payment-providers.types.js";

const mocks = vi.hoisted(() => ({
  modalContext: Symbol("modal"),
  open: vi.fn(),
  api: {
    getPaymentLinkProviders: vi.fn(),
    getPaymentLink: vi.fn(),
    createPaymentLink: vi.fn(),
    deactivatePaymentLink: vi.fn(),
    allowAnotherPayment: vi.fn(),
    confirmPaymentLinkClosed: vi.fn(),
  },
}));

vi.mock("@umbraco-cms/backoffice/modal", () => ({
  UMB_MODAL_MANAGER_CONTEXT: mocks.modalContext,
  UMB_CONFIRM_MODAL: Symbol("confirm"),
}));
vi.mock("@umbraco-cms/backoffice/element-api", () => ({
  UmbElementMixin: (base: typeof HTMLElement) =>
    class extends base {
      consumeContext(token: symbol, callback: (context: unknown) => void): void {
        if (token === mocks.modalContext) callback({ open: mocks.open });
      }
      observe(): void {}
    },
}));
vi.mock("@umbraco-cms/backoffice/notification", () => ({ UMB_NOTIFICATION_CONTEXT: Symbol("notification") }));
vi.mock("@api/merchello-api.js", () => ({ MerchelloApi: mocks.api }));
vi.mock("@permissions/services/permissions.store.js", () => ({
  arePermissionsLoaded: () => true,
  getCurrentUserPermissions: vi.fn().mockResolvedValue({ permissions: ["Merchello.Orders.Write"] }),
  getCurrentPermissionsUserId: () => "user-1",
  subscribePermissions: () => () => {},
  hasPermission: () => true,
  hasAnyPermission: () => true,
  hasAllPermissions: () => true,
}));

import { MerchelloPaymentLinkPanelElement } from "@orders/components/payment-link-panel.element.js";

const hold = {
  holdId: "hold-1",
  reason: PaymentLinkHoldReason.Unconfirmed,
  providerAlias: "stripe",
  invoiceNumber: "INV-7",
  message: "English",
  canAllowAnotherPayment: true,
};

async function show(info: object): Promise<MerchelloPaymentLinkPanelElement> {
  mocks.api.getPaymentLink.mockResolvedValue({ data: { isPaid: false, hasActiveLink: false, ...info } });
  const panel = new MerchelloPaymentLinkPanelElement();
  panel.invoiceId = "inv-1";
  panel.balanceDue = 100;
  panel.currencyCode = "GBP";
  document.body.append(panel);
  await vi.waitFor(() => expect(panel.shadowRoot!.querySelector(".payment-link-panel")).not.toBeNull());
  await panel.updateComplete;
  return panel;
}

const button = (panel: HTMLElement, label: string): HTMLElement | null =>
  panel.shadowRoot!.querySelector(`uui-button[label="${label}"]`);

describe("payment link panel", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.api.getPaymentLinkProviders.mockResolvedValue({ data: [{ alias: "stripe", displayName: "Stripe" }] });
    mocks.open.mockReturnValue({ onSubmit: () => Promise.resolve() });
  });
  afterEach(() => document.body.replaceChildren());

  it("explains why no link can be made, and offers no way to make one", async () => {
    const panel = await show({ paymentHold: { ...hold, reason: PaymentLinkHoldReason.InProgress, canAllowAnotherPayment: false } });

    expect(panel.shadowRoot!.textContent).toContain("still being processed");
    expect(button(panel, "Generate payment link")).toBeNull();
    expect(button(panel, "Allow Another Payment")).toBeNull();
  });

  it("offers a link again after unmatched money was given back, but not after an ordinary refund", async () => {
    for (const canBePaidAgain of [true, false]) {
      document.body.replaceChildren();
      const panel = await show({ canBePaidAgain, isRefunded: !canBePaidAgain });
      panel.isRefunded = true; // The status of the order
      await panel.updateComplete;

      expect(panel.shadowRoot!.textContent!.includes("Payment links are unavailable for refunded invoices.")).toBe(!canBePaidAgain);
      expect(button(panel, "Generate payment link") !== null).toBe(canBePaidAgain);
    }
  });

  it("allows another payment only after a confirmation, for the payment that was shown", async () => {
    mocks.api.allowAnotherPayment.mockResolvedValue({ data: { success: true } });
    const panel = await show({ paymentHold: hold });
    mocks.open.mockReturnValueOnce({ onSubmit: () => Promise.reject(new Error("closed")) });

    button(panel, "Allow Another Payment")!.click();
    await Promise.resolve();
    expect(mocks.api.allowAnotherPayment).not.toHaveBeenCalled();

    button(panel, "Allow Another Payment")!.click();
    await vi.waitFor(() => expect(mocks.api.allowAnotherPayment).toHaveBeenCalledWith("inv-1", "hold-1"));
  });

  it("shows a link that is still live, and what the server says when confirming fails", async () => {
    mocks.api.confirmPaymentLinkClosed.mockResolvedValue({ error: new Error("Reload the order.") });
    const panel = await show({ stillLiveLinks: [{ linkId: "plink_9", providerName: "Stripe" }] });
    expect(panel.shadowRoot!.textContent).toContain("plink_9");

    button(panel, "I Closed This Link")!.click();

    await vi.waitFor(() => expect(panel.shadowRoot!.textContent).toContain("Reload the order."));
    expect(mocks.api.confirmPaymentLinkClosed).toHaveBeenCalledWith("inv-1", "plink_9");
  });
});
