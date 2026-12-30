import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import type { PaymentDto } from "@orders/types/order.types.js";
import type { ResolveDisputeModalData } from "@orders/modals/resolve-dispute-modal.token.js";

const mocks = vi.hoisted(() => ({
  api: {
    resolvePaymentDispute: vi.fn(),
  },
  submit: vi.fn(),
  reject: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/modal", async () => {
  const { LitElement } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    UmbModalToken: class {},
    UmbModalBaseElement: class extends LitElement {
      data?: ResolveDisputeModalData;
      value: unknown;
      modalContext = { submit: mocks.submit, reject: mocks.reject };
      consumeContext(): void {}
      localize = {
        term: (key: string) => key,
      };
    },
  };
});

vi.mock("@umbraco-cms/backoffice/lit-element", async () => {
  const { nothing } = await import("@umbraco-cms/backoffice/external/lit");
  return {
    umbFocus: () => nothing,
  };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: mocks.api,
}));

import { MerchelloResolveDisputeModalElement } from "@orders/modals/resolve-dispute-modal.element.js";

function createDisputedPayment(overrides: Partial<PaymentDto> = {}): PaymentDto {
  return {
    id: "pay-1",
    invoiceId: "inv-1",
    amount: 100,
    refundableAmount: 100,
    currencyCode: "USD",
    currencySymbol: "$",
    paymentMethod: "Quickpay",
    paymentProviderAlias: "quickpay",
    paymentType: 0,
    paymentTypeLabel: "Payment",
    paymentSuccess: true,
    isRefund: false,
    isDisputed: true,
    disputeStatus: "open",
    disputeReason: "fraudulent",
    dateCreated: "2026-04-01T10:00:00Z",
    canRefund: false,
    canCapture: false,
    canVoid: false,
    isCaptured: true,
    isVoided: false,
    ...overrides,
  } as PaymentDto;
}

describe("merchello-resolve-dispute-modal", () => {
  beforeEach(() => {
    mocks.api.resolvePaymentDispute.mockReset();
    mocks.submit.mockReset();
    mocks.reject.mockReset();
  });

  afterEach(() => {
    document.body.innerHTML = "";
  });

  it("submits a Won resolution for an open dispute and closes the modal", async () => {
    const updated = createDisputedPayment({ isDisputed: false, disputeStatus: "won" });
    mocks.api.resolvePaymentDispute.mockResolvedValue({ data: updated });

    const modal = new MerchelloResolveDisputeModalElement();
    modal.data = {
      payment: createDisputedPayment(),
      isReversingLostChargeback: false,
    };
    document.body.append(modal);
    await modal.updateComplete;

    const submitBtn = modal.shadowRoot!.querySelector<HTMLElement>('uui-button[look="primary"]');
    expect(submitBtn).not.toBeNull();
    submitBtn!.click();

    await vi.waitFor(() => {
      expect(mocks.api.resolvePaymentDispute).toHaveBeenCalledWith("pay-1", {
        outcome: "won",
        amount: null,
        reason: null,
      });
    });

    await vi.waitFor(() => expect(mocks.submit).toHaveBeenCalledTimes(1));
    expect(modal.value).toEqual({ payment: updated, outcome: "won" });
  });

  it("validates partial chargeback amount when Lost is selected and blocks amounts exceeding refundableAmount", async () => {
    const modal = new MerchelloResolveDisputeModalElement();
    modal.data = {
      payment: createDisputedPayment({ amount: 100, refundableAmount: 100 }),
      isReversingLostChargeback: false,
    };
    document.body.append(modal);
    await modal.updateComplete;

    const lostRadio = modal.shadowRoot!.querySelector<HTMLInputElement>('input[type="radio"][value="lost"]');
    expect(lostRadio).not.toBeNull();
    lostRadio!.checked = true;
    lostRadio!.dispatchEvent(new Event("change"));
    await modal.updateComplete;

    const amountInput = modal.shadowRoot!.querySelector<HTMLInputElement>("#dispute-amount");
    expect(amountInput).not.toBeNull();
    amountInput!.value = "150";
    amountInput!.dispatchEvent(new Event("input"));
    await modal.updateComplete;

    const submitBtn = modal.shadowRoot!.querySelector<HTMLElement>('uui-button[look="primary"]');
    submitBtn!.click();
    await modal.updateComplete;

    expect(mocks.api.resolvePaymentDispute).not.toHaveBeenCalled();
    expect(modal.shadowRoot!.querySelector(".error-message")).not.toBeNull();
  });

  it("locks outcome to Won in reversal mode (Lost -> Won appeal)", async () => {
    const updated = createDisputedPayment({ isDisputed: false, disputeStatus: "won" });
    mocks.api.resolvePaymentDispute.mockResolvedValue({ data: updated });

    const modal = new MerchelloResolveDisputeModalElement();
    modal.data = {
      payment: createDisputedPayment({ isDisputed: false, disputeStatus: "lost" }),
      isReversingLostChargeback: true,
    };
    document.body.append(modal);
    await modal.updateComplete;

    expect(modal.shadowRoot!.querySelectorAll(".outcome-option").length).toBe(0);

    const submitBtn = modal.shadowRoot!.querySelector<HTMLElement>('uui-button[look="primary"]');
    submitBtn!.click();

    await vi.waitFor(() => {
      expect(mocks.api.resolvePaymentDispute).toHaveBeenCalledWith("pay-1", {
        outcome: "won",
        amount: null,
        reason: null,
      });
    });

    await vi.waitFor(() => expect(mocks.submit).toHaveBeenCalledTimes(1));
  });
});
