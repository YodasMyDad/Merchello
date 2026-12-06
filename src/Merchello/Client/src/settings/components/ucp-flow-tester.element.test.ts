import { beforeEach, describe, expect, it, vi } from "vitest";

const apiMocks = vi.hoisted(() => ({
  getUcpFlowDiagnostics: vi.fn(),
  ucpTestManifest: vi.fn(),
  ucpTestCreateSession: vi.fn(),
  ucpTestGetSession: vi.fn(),
  ucpTestUpdateSession: vi.fn(),
  ucpTestCompleteSession: vi.fn(),
  ucpTestCancelSession: vi.fn(),
  ucpTestGetOrder: vi.fn(),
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
  UMB_MODAL_MANAGER_CONTEXT: Symbol("UMB_MODAL_MANAGER_CONTEXT"),
}));

vi.mock("@umbraco-cms/backoffice/notification", () => ({
  UMB_NOTIFICATION_CONTEXT: Symbol("UMB_NOTIFICATION_CONTEXT"),
}));

vi.mock("@api/merchello-api.js", () => ({
  MerchelloApi: apiMocks,
}));

vi.mock("@shared/product-picker/product-picker-modal.token.js", () => ({
  MERCHELLO_PRODUCT_PICKER_MODAL: Symbol("MERCHELLO_PRODUCT_PICKER_MODAL"),
}));

vi.mock("@shared/utils/formatting.js", () => ({
  formatCurrency: vi.fn((value: number, code?: string) => `${code ?? "USD"} ${value.toFixed(2)}`),
  getCurrencyDecimalPlaces: vi.fn((code?: string) => (code === "JPY" ? 0 : 2)),
}));

vi.mock("@api/store-settings.js", () => ({
  getCurrencyCode: vi.fn(() => "USD"),
  getCurrencySymbol: vi.fn(() => "$"),
  getStoreSettings: vi.fn(async () => ({ currencyCode: "USD", currencySymbol: "$" })),
}));

import { MerchelloUcpFlowTesterElement } from "@settings/components/ucp-flow-tester.element.js";

describe("ucp flow tester element", () => {
  beforeEach(() => {
    vi.clearAllMocks();
    apiMocks.getUcpFlowDiagnostics.mockResolvedValue({
      data: {
        protocolVersion: "2026-08-25",
        capabilities: [],
        extensions: [],
        requireHttps: true,
        minimumTlsVersion: "1.3",
        strictModeAvailable: true,
        strictFallbackMode: "adapter",
        simulatedAgentId: "agent-1",
        timestampUtc: "2026-02-19T00:00:00Z",
      },
    });
    apiMocks.ucpTestCompleteSession.mockResolvedValue({
      data: {
        step: "complete_session",
        success: true,
        modeRequested: "adapter",
        modeExecuted: "adapter",
        fallbackApplied: false,
        dryRun: false,
        dryRunSkippedExecution: false,
        timestampUtc: "2026-02-19T00:00:00Z",
        durationMs: 1,
      },
    });
  });

  it("defaults to dry-run mode", () => {
    const element = new MerchelloUcpFlowTesterElement();

    expect((element as unknown as { _dryRun: boolean })._dryRun).toBe(true);
  });

  it("marks strict mode blocked when diagnostics report unavailable", () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _modeRequested: "adapter" | "strict";
      _diagnostics: { strictModeAvailable: boolean } | null;
      _isStrictModeBlocked: () => boolean;
    };
    element._modeRequested = "strict";
    element._diagnostics = { strictModeAvailable: false };

    expect(element._isStrictModeBlocked()).toBe(true);
  });

  it("applies step results to transcript, session, status, and order state", () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _applyStepResult: (result: unknown) => void;
      _transcripts: unknown[];
      _sessionId: string | null;
      _sessionStatus: string | null;
      _orderId: string | null;
    };

    element._applyStepResult({
      step: "complete_session",
      success: true,
      modeRequested: "adapter",
      modeExecuted: "adapter",
      fallbackApplied: false,
      dryRun: false,
      dryRunSkippedExecution: false,
      timestampUtc: "2026-02-19T00:00:00Z",
      durationMs: 2,
      sessionId: "session-1",
      status: "completed",
      orderId: "order-1",
    });

    expect(element._transcripts).toHaveLength(1);
    expect(element._sessionId).toBe("session-1");
    expect(element._sessionStatus).toBe("completed");
    expect(element._orderId).toBe("order-1");
  });

  it("blocks real complete step until explicit confirmation", async () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _sessionId: string | null;
      _dryRun: boolean;
      _realOrderConfirmed: boolean;
      _executeCompleteSessionStep: () => Promise<void>;
    };

    element._sessionId = "session-1";
    element._dryRun = false;
    element._realOrderConfirmed = false;

    await element._executeCompleteSessionStep();

    expect(apiMocks.ucpTestCompleteSession).not.toHaveBeenCalled();
  });

  it("builds multi-item line payloads from selected products", () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _templatePreset: string;
      _selectedProducts: Array<{
        key: string;
        productId: string;
        productRootId: string;
        name: string;
        sku: string | null;
        price: number;
        imageUrl: string | null;
        quantity: number;
        selectedAddons: [];
      }>;
      _buildLineItemsPayload: () => Array<unknown>;
    };

    element._templatePreset = "multi-item";
    element._selectedProducts = [
      {
        key: "prod-1",
        productId: "prod-1",
        productRootId: "root-1",
        name: "Product One",
        sku: "SKU-1",
        price: 10,
        imageUrl: null,
        quantity: 1,
        selectedAddons: [],
      },
    ];

    const payload = element._buildLineItemsPayload();
    expect(payload).toHaveLength(2);
  });

  it("clears active step when execution throws unexpectedly", async () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _activeStep: string | null;
      _executeStep: (
        stepName: string,
        runner: () => Promise<{ data?: unknown; error?: Error }>
      ) => Promise<void>;
    };

    await element._executeStep("manifest", async () => {
      throw new Error("boom");
    });

    expect(element._activeStep).toBeNull();
  });

  it("extracts payment handler IDs from v2026-08-25 map-of-arrays ucp.payment_handlers", () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _applyStepResult: (result: unknown) => void;
      _availablePaymentHandlerIds: string[];
      _paymentHandlerId: string;
    };

    element._applyStepResult({
      step: "manifest",
      success: true,
      modeRequested: "adapter",
      modeExecuted: "adapter",
      fallbackApplied: false,
      dryRun: false,
      dryRunSkippedExecution: false,
      timestampUtc: "2026-08-25T00:00:00Z",
      durationMs: 2,
      responseData: {
        ucp: {
          version: "2026-08-25",
          payment_handlers: {
            "com.stripe.payments": [{ id: "stripe:card", version: "2026-08-25" }],
            "dev.ucp.payment.manual": [{ id: "manual:manual", version: "2026-08-25" }],
          },
        },
      },
    });

    expect(element._availablePaymentHandlerIds).toEqual(["stripe:card", "manual:manual"]);
  });

  it("does not overwrite sessionId or sessionStatus when get_order completes", () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _applyStepResult: (result: unknown) => void;
      _sessionId: string | null;
      _sessionStatus: string | null;
      _orderId: string | null;
    };

    element._sessionId = "session-original";
    element._sessionStatus = "completed";

    element._applyStepResult({
      step: "get_order",
      success: true,
      modeRequested: "adapter",
      modeExecuted: "adapter",
      fallbackApplied: false,
      dryRun: false,
      dryRunSkippedExecution: false,
      timestampUtc: "2026-08-25T00:00:00Z",
      durationMs: 1,
      sessionId: "order-id-should-not-replace",
      status: "processing",
      orderId: "order-123",
    });

    expect(element._sessionId).toBe("session-original");
    expect(element._sessionStatus).toBe("completed");
    expect(element._orderId).toBe("order-123");
  });

  it("formats fulfillment option minor unit amounts using currency decimal places", () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _getFulfillmentGroupOptions: (group: {
        id: string;
        name: string;
        selectedOptionId: string | null;
        options: Array<{ id: string; title: string; amount: number | null; currency: string | null }>;
      }) => Array<{ name: string; value: string; selected: boolean }>;
    };

    const options = element._getFulfillmentGroupOptions({
      id: "grp-1",
      name: "Standard",
      selectedOptionId: null,
      options: [{ id: "opt-1", title: "Express", amount: 1250, currency: "USD" }],
    });

    expect(options[1].name).toBe("Express (USD 12.50)");
  });

  it("includes payment credential token when completing session with token configured", async () => {
    const element = new MerchelloUcpFlowTesterElement() as unknown as {
      _sessionId: string | null;
      _dryRun: boolean;
      _realOrderConfirmed: boolean;
      _paymentHandlerId: string;
      _paymentToken: string;
      _executeCompleteSessionStep: () => Promise<void>;
    };

    element._sessionId = "session-1";
    element._dryRun = false;
    element._realOrderConfirmed = true;
    element._paymentHandlerId = "stripe:card";
    element._paymentToken = "tok_test_123";

    await element._executeCompleteSessionStep();

    expect(apiMocks.ucpTestCompleteSession).toHaveBeenCalledWith(
      expect.objectContaining({
        sessionId: "session-1",
        request: {
          paymentHandlerId: "stripe:card",
          paymentInstrument: {
            type: "token",
            token: "tok_test_123",
          },
        },
      }),
    );
  });
});
