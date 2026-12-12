import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  previewRefund: vi.fn(),
  processRefund: vi.fn(),
  getManualPaymentFormFields: vi.fn(),
  recordManualPayment: vi.fn(),
}));

vi.mock("@umbraco-cms/backoffice/external/lit", () => {
  class TestLitElement extends HTMLElement {
    connectedCallback(): void {}
    disconnectedCallback(): void {}
    requestUpdate(): void {}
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
  };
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
  }
  return { UmbModalBaseElement: TestModalBaseElement };
});

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@api/store-settings.js", () => ({
  getStoreSettings: vi.fn().mockResolvedValue({ refundQuickAmountPercentages: [50] }),
}));

import { MerchelloRefundModalElement } from "@orders/modals/refund-modal.element.js";
import { MerchelloManualPaymentModalElement } from "@orders/modals/manual-payment-modal.element.js";

describe("S13-04 refund and manual payment modal idempotency key rotation & preview debounce", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.previewRefund.mockResolvedValue({
      data: {
        refundableAmount: 100,
        requestedAmount: 100,
        isRefundLimitExceeded: false,
      },
    });
    apiMocks.getManualPaymentFormFields.mockResolvedValue({
      data: [{ key: "paymentMethod", options: [{ value: "cash", label: "Cash" }] }],
    });
  });

  afterEach(() => {
    vi.useRealTimers();
  });

  it("reuses idempotencyKey on identical retry after error and rotates it when amount changes", async () => {
    const modal = new MerchelloRefundModalElement();
    modal.data = {
      payment: {
        id: "pay-1",
        invoiceId: "inv-1",
        paymentType: 0,
        isPaymentSuccessful: true,
        dateCreated: "2026-01-01T00:00:00Z",
        amount: 100,
        refundableAmount: 100,
        currencyCode: "USD",
        currencySymbol: "$",
        paymentProviderAlias: "stripe",
        canRefundViaProvider: true,
        supportsPartialRefunds: true,
      },
    };
    modal.connectedCallback();
    await vi.waitFor(() => expect(apiMocks.previewRefund).toHaveBeenCalledTimes(1));

    (modal as any)._reason = "Customer requested";
    apiMocks.processRefund.mockResolvedValue({ error: { message: "Temporary gateway error" } });

    // Attempt 1 fails
    await (modal as any)._handleSave();
    expect(apiMocks.processRefund).toHaveBeenCalledTimes(1);
    const firstKey = apiMocks.processRefund.mock.calls[0][1].idempotencyKey;
    expect(firstKey).toMatch(/^refund-/);

    // Attempt 2: identical retry -> MUST keep exact same idempotencyKey
    await (modal as any)._handleSave();
    expect(apiMocks.processRefund).toHaveBeenCalledTimes(2);
    expect(apiMocks.processRefund.mock.calls[1][1].idempotencyKey).toBe(firstKey);

    // Attempt 3: merchant edits amount after failure -> MUST rotate idempotencyKey
    (modal as any)._amount = 50;
    apiMocks.processRefund.mockResolvedValue({ error: null });
    await (modal as any)._handleSave();
    expect(apiMocks.processRefund).toHaveBeenCalledTimes(3);
    const rotatedKey = apiMocks.processRefund.mock.calls[2][1].idempotencyKey;
    expect(rotatedKey).toMatch(/^refund-/);
    expect(rotatedKey).not.toBe(firstKey);
  });

  it("clears stale cap preview and blocks submit while amount preview debounce is in flight", async () => {
    vi.useFakeTimers();

    apiMocks.previewRefund
      .mockResolvedValueOnce({
        data: {
          refundableAmount: 200,
          requestedAmount: 200,
          isRefundLimitExceeded: true,
          refundLimitExceededReason: "Cap is $100",
        },
      })
      .mockResolvedValueOnce({
        data: {
          refundableAmount: 200,
          requestedAmount: 50,
          isRefundLimitExceeded: false,
        },
      });
    apiMocks.processRefund.mockResolvedValue({ error: null });

    const modal = new MerchelloRefundModalElement();
    modal.data = {
      payment: {
        id: "pay-cap",
        invoiceId: "inv-cap",
        paymentType: 0,
        isPaymentSuccessful: true,
        dateCreated: "2026-01-01T00:00:00Z",
        amount: 200,
        refundableAmount: 200,
        currencyCode: "USD",
        currencySymbol: "$",
        paymentProviderAlias: "stripe",
        canRefundViaProvider: true,
        supportsPartialRefunds: true,
      },
    };
    modal.connectedCallback();
    await vi.runAllTimersAsync();
    expect((modal as any)._preview?.isRefundLimitExceeded).toBe(true);

    (modal as any)._reason = "Partial refund";

    // Lower amount to $50 via input event
    (modal as any)._handleAmountInput({ target: { value: "50" } } as unknown as Event);

    // Stale preview is cleared immediately and preview-pending blocks submission during debounce
    expect((modal as any)._preview).toBeNull();
    expect((modal as any)._isPreviewPending).toBe(true);
    await (modal as any)._handleSave();
    expect(apiMocks.processRefund).not.toHaveBeenCalled();

    // Advance past 250ms debounce and allow fresh preview to resolve
    await vi.advanceTimersByTimeAsync(250);
    expect((modal as any)._isPreviewPending).toBe(false);
    expect((modal as any)._preview?.isRefundLimitExceeded).toBe(false);

    // Submitting now succeeds cleanly without stale cap error
    await (modal as any)._handleSave();
    expect(apiMocks.processRefund).toHaveBeenCalledTimes(1);
    expect(apiMocks.processRefund.mock.calls[0][1].amount).toBe(50);

    modal.disconnectedCallback();
  });

  it("rotates manual-payment-modal idempotencyKey on parameter edit after error while preserving identical retry", async () => {
    const modal = new MerchelloManualPaymentModalElement();
    modal.data = {
      invoiceId: "inv-1",
      balanceDue: 100,
      currencyCode: "USD",
      currencySymbol: "$",
    };
    modal.connectedCallback();
    await vi.waitFor(() => expect((modal as any)._isLoadingOptions).toBe(false));

    apiMocks.recordManualPayment.mockResolvedValue({ error: { message: "Failed" } });

    await (modal as any)._handleSave();
    const firstKey = apiMocks.recordManualPayment.mock.calls[0][1].idempotencyKey;
    expect(firstKey).toMatch(/^manual-pay-/);

    // Identical retry -> same key
    await (modal as any)._handleSave();
    expect(apiMocks.recordManualPayment.mock.calls[1][1].idempotencyKey).toBe(firstKey);

    // Edit amount -> new key
    (modal as any)._amount = 75;
    apiMocks.recordManualPayment.mockResolvedValue({ error: null });
    await (modal as any)._handleSave();
    const secondKey = apiMocks.recordManualPayment.mock.calls[2][1].idempotencyKey;
    expect(secondKey).not.toBe(firstKey);
  });
});
