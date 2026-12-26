import { afterEach, beforeEach, describe, expect, it, vi, type Mock } from "vitest";
import shopPayPaymentAdapter, {
  type ShopPayButtonInstance,
  type ShopPayCompleteConfirmationPayload,
  type ShopPayCompleteSessionPayload,
  type ShopPayConfigureOptions,
  type ShopPayPaymentRequestSdk,
  type ShopPaySdkEvent,
  type ShopPaySessionInstance,
} from "./adapters/shoppay-payment-adapter.js";
import type { PaymentSessionResultDto, ProcessPaymentResultDto } from "./types/checkout.types.js";

interface MockShopPayHarness {
  sdk: ShopPayPaymentRequestSdk;
  configureMock: Mock<(options: ShopPayConfigureOptions) => void>;
  createButtonMock: Mock<(options?: Record<string, unknown>) => ShopPayButtonInstance>;
  createSessionMock: Mock<(options?: Record<string, unknown>) => ShopPaySessionInstance>;
  buttonRenderMock: Mock<(target: HTMLElement | string) => Promise<void>>;
  buttonDestroyMock: Mock<() => void>;
  addEventListenerMock: Mock<(eventName: string, listener: (event: ShopPaySdkEvent) => void) => void>;
  removeEventListenerMock: Mock<(eventName: string, listener: (event: ShopPaySdkEvent) => void) => void>;
  completeSessionRequestMock: Mock<(payload: ShopPayCompleteSessionPayload) => Promise<void>>;
  completePaymentConfirmationRequestMock: Mock<(payload?: ShopPayCompleteConfirmationPayload) => Promise<void>>;
  sessionDestroyMock: Mock<() => void>;
  dispatch(eventName: string, event?: ShopPaySdkEvent): void;
}

function createMockShopPayHarness(): MockShopPayHarness {
  const listeners = new Map<string, Set<(event: ShopPaySdkEvent) => void>>();

  const buttonRenderMock = vi.fn<(target: HTMLElement | string) => Promise<void>>().mockResolvedValue(undefined);
  const buttonDestroyMock = vi.fn<() => void>();
  const button: ShopPayButtonInstance = {
    render: buttonRenderMock,
    destroy: buttonDestroyMock,
  };

  const addEventListenerMock = vi.fn<(eventName: string, listener: (event: ShopPaySdkEvent) => void) => void>(
    (eventName, listener) => {
      let set = listeners.get(eventName);
      if (!set) {
        set = new Set();
        listeners.set(eventName, set);
      }
      set.add(listener);
    },
  );

  const removeEventListenerMock = vi.fn<(eventName: string, listener: (event: ShopPaySdkEvent) => void) => void>(
    (eventName, listener) => {
      listeners.get(eventName)?.delete(listener);
    },
  );

  const completeSessionRequestMock = vi
    .fn<(payload: ShopPayCompleteSessionPayload) => Promise<void>>()
    .mockResolvedValue(undefined);
  const completePaymentConfirmationRequestMock = vi
    .fn<(payload?: ShopPayCompleteConfirmationPayload) => Promise<void>>()
    .mockResolvedValue(undefined);
  const sessionDestroyMock = vi.fn<() => void>();

  const sessionInstance: ShopPaySessionInstance = {
    addEventListener: addEventListenerMock,
    removeEventListener: removeEventListenerMock,
    completeSessionRequest: completeSessionRequestMock,
    completePaymentConfirmationRequest: completePaymentConfirmationRequestMock,
    destroy: sessionDestroyMock,
  };

  const configureMock = vi.fn<(options: ShopPayConfigureOptions) => void>();
  const createButtonMock = vi.fn<(options?: Record<string, unknown>) => ShopPayButtonInstance>(() => button);
  const createSessionMock = vi.fn<(options?: Record<string, unknown>) => ShopPaySessionInstance>(() => sessionInstance);

  const sdk: ShopPayPaymentRequestSdk = {
    configure: configureMock,
    createButton: createButtonMock,
    createSession: createSessionMock,
  };

  return {
    sdk,
    configureMock,
    createButtonMock,
    createSessionMock,
    buttonRenderMock,
    buttonDestroyMock,
    addEventListenerMock,
    removeEventListenerMock,
    completeSessionRequestMock,
    completePaymentConfirmationRequestMock,
    sessionDestroyMock,
    dispatch(eventName: string, event: ShopPaySdkEvent = {}): void {
      const set = listeners.get(eventName);
      if (!set) return;
      for (const listener of set) {
        listener(event);
      }
    },
  };
}

function createBaseSession(overrides: Partial<PaymentSessionResultDto> = {}): PaymentSessionResultDto {
  return {
    success: true,
    invoiceId: "11111111-1111-1111-1111-111111111111",
    sessionId: "sp_session_tok_123",
    providerAlias: "shoppay",
    methodAlias: "shoppay",
    integrationType: 20,
    javaScriptSdkUrl: "https://cdn.shopify.com/shopifycloud/shop-js/shop-pay-payment-request.js",
    adapterUrl: "/App_Plugins/Merchello/js/checkout/adapters/shoppay-payment-adapter.js",
    sdkConfiguration: {
      shopId: 12345678,
      clientId: "shoppay-client-abc",
      token: "sp_session_tok_123",
      checkoutUrl: "https://shop.app/checkout/sp_session_tok_123",
      sourceIdentifier: "11111111-1111-1111-1111-111111111111",
      orderId: "sp_session_tok_123",
      amount: 49.99,
      currency: "USD",
      debug: true,
    },
    ...overrides,
  };
}

async function flushMicrotasks(): Promise<void> {
  await new Promise((resolve) => setTimeout(resolve, 0));
}

describe("Shop Pay Payment Adapter", () => {
  beforeEach(() => {
    document.body.replaceChildren();
    document.head.replaceChildren();
  });

  afterEach(async () => {
    await shopPayPaymentAdapter.teardown?.();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("registers on window.MerchelloPaymentAdapters for both shoppay and shoppay:shoppay", () => {
    expect(window.MerchelloPaymentAdapters?.["shoppay"]).toBe(shopPayPaymentAdapter);
    expect(window.MerchelloPaymentAdapters?.["shoppay:shoppay"]).toBe(shopPayPaymentAdapter);
    expect(shopPayPaymentAdapter.config?.name).toBe("Shop Pay");
    expect(shopPayPaymentAdapter.config?.supportsStandard).toBe(true);
  });

  it("renders button, configures SDK, and wires session listeners", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const container = document.createElement("div");
    document.body.appendChild(container);

    await shopPayPaymentAdapter.render(container, createBaseSession());

    expect(harness.configureMock).toHaveBeenCalledWith({
      shopId: 12345678,
      clientId: "shoppay-client-abc",
      debug: true,
    });
    expect(harness.createSessionMock).toHaveBeenCalledOnce();
    expect(harness.createButtonMock).toHaveBeenCalledOnce();

    const buttonHost = container.querySelector<HTMLElement>("#shoppay-button-container");
    expect(buttonHost).not.toBeNull();
    expect(harness.buttonRenderMock).toHaveBeenCalledWith(buttonHost);

    const errorHost = container.querySelector<HTMLElement>("#shoppay-errors");
    expect(errorHost).not.toBeNull();
    expect(errorHost?.getAttribute("role")).toBe("alert");
  });

  it("handles sessionrequested using existing session configuration and completes session request", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession());

    harness.dispatch("sessionrequested");
    await flushMicrotasks();

    expect(fetchMock).not.toHaveBeenCalled();
    expect(harness.completeSessionRequestMock).toHaveBeenCalledWith({
      token: "sp_session_tok_123",
      checkoutUrl: "https://shop.app/checkout/sp_session_tok_123",
      sourceIdentifier: "11111111-1111-1111-1111-111111111111",
    });
  });

  it("handles sessionrequested by calling create-order endpoint when token or checkoutUrl is absent", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        orderId: "sp_created_tok_456",
        checkoutUrl: "https://shop.app/checkout/sp_created_tok_456",
        sourceIdentifier: "inv-456",
      }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const session = createBaseSession({
      sessionId: null,
      sdkConfiguration: {
        shopId: 12345678,
        clientId: "shoppay-client-abc",
        amount: 25,
        currency: "USD",
        debug: false,
      },
    });

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, session);

    harness.dispatch("sessionrequested");
    await flushMicrotasks();

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/checkout/shoppay/create-order",
      expect.objectContaining({ method: "POST" }),
    );
    expect(harness.completeSessionRequestMock).toHaveBeenCalledWith({
      token: "sp_created_tok_456",
      checkoutUrl: "https://shop.app/checkout/sp_created_tok_456",
      sourceIdentifier: "inv-456",
    });
  });

  it("reads checkoutUrl and sourceIdentifier from create-order sdkConfiguration", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        orderId: "sp_created_tok_789",
        sdkConfiguration: {
          token: "sp_created_tok_789",
          checkoutUrl: "https://shop.app/checkout/sp_created_tok_789",
          sourceIdentifier: "inv-789",
        },
      }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const session = createBaseSession({
      sessionId: null,
      invoiceId: null,
      sdkConfiguration: {
        shopId: 12345678,
        clientId: "shoppay-client-abc",
        amount: 25,
        currency: "USD",
        debug: false,
      },
    });

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, session);

    harness.dispatch("sessionrequested");
    await flushMicrotasks();

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/checkout/shoppay/create-order",
      expect.objectContaining({ method: "POST" }),
    );
    expect(harness.completeSessionRequestMock).toHaveBeenCalledWith({
      token: "sp_created_tok_789",
      checkoutUrl: "https://shop.app/checkout/sp_created_tok_789",
      sourceIdentifier: "inv-789",
    });
  });

  it("does not call completeSessionRequest when create-order response is missing checkoutUrl", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: true,
        orderId: "sp_missing_url_tok",
        sdkConfiguration: {
          token: "sp_missing_url_tok",
          sourceIdentifier: "inv-missing-url",
        },
      }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const onPaymentError = vi.fn();
    const session = createBaseSession({
      sessionId: null,
      sdkConfiguration: {
        shopId: 12345678,
        clientId: "shoppay-client-abc",
        amount: 25,
        currency: "USD",
        debug: false,
      },
    });

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, session, { onPaymentError });

    harness.dispatch("sessionrequested");
    await flushMicrotasks();

    expect(harness.completeSessionRequestMock).not.toHaveBeenCalled();
    expect(onPaymentError).toHaveBeenCalledWith("Failed to create Shop Pay payment session.");
    const errorEl = container.querySelector<HTMLElement>("#shoppay-errors");
    expect(errorEl?.textContent).toBe("Failed to create Shop Pay payment session.");
    expect(errorEl?.classList.contains("hidden")).toBe(false);
  });

  it("handles paymentconfirmationrequested by calling capture-order and notifying host.onPaymentSuccess", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const captureResponse: ProcessPaymentResultDto = {
      success: true,
      invoiceId: "11111111-1111-1111-1111-111111111111",
      transactionId: "sp_receipt_999",
      redirectUrl: "/checkout/confirmation/11111111-1111-1111-1111-111111111111",
    };

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => captureResponse,
    });
    vi.stubGlobal("fetch", fetchMock);

    const onPaymentSuccess = vi.fn();
    const onPaymentError = vi.fn();

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession(), {
      onPaymentSuccess,
      onPaymentError,
    });

    harness.dispatch("paymentconfirmationrequested", {
      token: "sp_session_tok_123",
      paymentMethodData: { type: "shop_pay", cardLast4: "4242" },
      paymentRequest: { paymentMethod: "one-time-token" },
    });
    await flushMicrotasks();

    expect(fetchMock).toHaveBeenCalledWith(
      "/api/merchello/checkout/shoppay/capture-order",
      expect.objectContaining({
        method: "POST",
        headers: {
          "Content-Type": "application/json",
          "X-Requested-With": "fetch",
        },
      }),
    );

    const callArgs = fetchMock.mock.calls[0] as [string, RequestInit];
    const sentBody = JSON.parse(String(callArgs[1].body)) as Record<string, unknown>;
    expect(sentBody.orderId).toBe("sp_session_tok_123");
    expect(sentBody.invoiceId).toBe("11111111-1111-1111-1111-111111111111");
    expect(sentBody.paymentMethodData).toEqual({ type: "shop_pay", cardLast4: "4242" });
    expect(sentBody.paymentMethodToken).toBe("one-time-token");
    expect(sentBody.formData).toEqual({
      locale: expect.any(String),
      sourceIdentifier: "11111111-1111-1111-1111-111111111111",
    });

    expect(harness.completePaymentConfirmationRequestMock).toHaveBeenCalledOnce();
    expect(harness.completePaymentConfirmationRequestMock).toHaveBeenCalledWith({});
    expect(onPaymentSuccess).not.toHaveBeenCalled();

    harness.dispatch("paymentcomplete");
    expect(onPaymentSuccess).toHaveBeenCalledWith(captureResponse);
    expect(onPaymentError).not.toHaveBeenCalled();
  });

  it.each([
    ["the server can't confirm the payment", { ok: true, status: 200, json: async () => ({ success: false, status: "unconfirmed" }) }],
    ["the server returns an error page", { ok: false, status: 502, json: async () => Promise.reject(new Error("html")) }],
  ])("never tells Shop Pay about an error when %s", async (_reason, response) => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(response));
    const onPaymentSuccess = vi.fn();
    const onPaymentError = vi.fn();
    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession(), { onPaymentSuccess, onPaymentError });

    harness.dispatch("paymentconfirmationrequested", { token: "sp_session_tok_123" });
    await flushMicrotasks();

    expect(harness.completePaymentConfirmationRequestMock).toHaveBeenCalledOnce();
    expect(harness.completePaymentConfirmationRequestMock).toHaveBeenCalledWith({});
    expect(onPaymentError).not.toHaveBeenCalled();

    harness.dispatch("windowclosed", { processingStatus: { status: "unknown" } });
    expect(onPaymentError).toHaveBeenCalledWith(expect.stringContaining("may have been charged"));
    expect(onPaymentSuccess).not.toHaveBeenCalled();
  });

  it("tells the Shop Pay window the reason checkout gives, without repeating it on the page", async () => {
    const harness = createMockShopPayHarness();
    window.ShopPay = { PaymentRequest: harness.sdk } as never;
    const reason = "Wir speichern gerade Ihre letzten Änderungen.";
    window.MerchelloPayment = { error: reason, beginExternalSubmit: () => false, getVaultSettings: () => ({}), getCustomerContext: () => ({}) } as never;
    const container = document.body.appendChild(document.createElement("div"));
    await shopPayPaymentAdapter.render(container, createBaseSession());

    harness.dispatch("paymentconfirmationrequested", { token: "tok" });
    await flushMicrotasks();

    expect(harness.completePaymentConfirmationRequestMock).toHaveBeenCalledWith({ errors: [{ type: "generalError", message: reason }] });
    expect(container.querySelector("#shoppay-errors")?.textContent).toBe("");
    delete window.MerchelloPayment;
  });

  it("shows the reason checkout gives for a refused session only once", async () => {
    const harness = createMockShopPayHarness();
    window.ShopPay = { PaymentRequest: harness.sdk } as never;
    window.MerchelloPayment = {
      error: "We couldn't save your latest changes.",
      flushPendingCheckoutData: () => Promise.reject(new Error("We couldn't save your latest changes.")),
      getVaultSettings: () => ({}),
      getCustomerContext: () => ({}),
    } as never;
    const container = document.body.appendChild(document.createElement("div"));
    await shopPayPaymentAdapter.render(container, createBaseSession());

    harness.dispatch("sessionrequested", {});
    await flushMicrotasks();

    expect(harness.completeSessionRequestMock).not.toHaveBeenCalled();
    expect(container.querySelector("#shoppay-errors")?.textContent).toBe("");
    delete window.MerchelloPayment;
  });

  it.each([
    ["the text of the checkout", { describeWidgetRefusal: async (): Promise<string> => "Gesamtbetrag jetzt $112.00" }, "Gesamtbetrag jetzt $112.00"],
    ["the server's text when the checkout has none", {}, "Your order total is now $112.00."],
    ["the server's text when the checkout fails", { describeWidgetRefusal: () => Promise.reject(new Error("offline")) }, "Your order total is now $112.00."],
  ])("shows %s when the server makes no order", async (_name, checkout, expected) => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ success: false, errorMessage: "Your order total is now $112.00.", errorMessageKey: "checkout.totalChangedPayAgain", formattedTotal: "$112.00" }),
    }));
    window.MerchelloPayment = { getVaultSettings: () => ({}), getCustomerContext: () => ({}), ...checkout } as never;
    const container = document.body.appendChild(document.createElement("div"));
    await shopPayPaymentAdapter.render(container, createBaseSession({
      sessionId: null,
      sdkConfiguration: { shopId: 12345678, clientId: "shoppay-client-abc", amount: 25, currency: "USD", debug: false },
    }));

    harness.dispatch("sessionrequested");
    await flushMicrotasks();

    expect(harness.completeSessionRequestMock).not.toHaveBeenCalled();
    expect(container.querySelector("#shoppay-errors")?.textContent).toBe(expected);
    delete window.MerchelloPayment;
  });

  it("continues to the return page when the shopper closes the window after submitting", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ success: true, isPending: true, status: "pending" }),
    }));
    const onPaymentSuccess = vi.fn();
    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession(), { onPaymentSuccess });

    harness.dispatch("paymentconfirmationrequested", { token: "sp_session_tok_123" });
    await flushMicrotasks();
    harness.dispatch("windowclosed");

    expect(onPaymentSuccess).toHaveBeenCalledOnce();
  });

  it("lets the shopper retry with a new key after Shop Pay reports a failed attempt", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({ success: true, isPending: true, status: "pending" }),
    });
    vi.stubGlobal("fetch", fetchMock);
    const onPaymentSuccess = vi.fn();
    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession(), { onPaymentSuccess });

    harness.dispatch("paymentconfirmationrequested", { token: "sp_session_tok_123" });
    await flushMicrotasks();
    harness.dispatch("paymentattemptfailed");
    harness.dispatch("paymentconfirmationrequested", { token: "sp_session_tok_123" });
    await flushMicrotasks();

    const keys = fetchMock.mock.calls.map(
      (call) => (JSON.parse(String((call[1] as RequestInit).body)) as { idempotencyKey: string }).idempotencyKey,
    );
    expect(keys).toHaveLength(2);
    expect(keys[0]).not.toBe(keys[1]);
    expect(onPaymentSuccess).not.toHaveBeenCalled();

    harness.dispatch("windowclosed", { processingStatus: { status: "failed" } });
    expect(onPaymentSuccess).not.toHaveBeenCalled();
    expect(container.querySelector("#shoppay-errors")?.textContent).toContain("wasn't completed");
  });

  it("displays accessible error and invokes host.onPaymentError when capture-order fails", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      status: 200,
      json: async () => ({
        success: false,
        errorMessage: "Card declined by Shop Pay.",
      }),
    });
    vi.stubGlobal("fetch", fetchMock);

    const onPaymentSuccess = vi.fn();
    const onPaymentError = vi.fn();

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession(), {
      onPaymentSuccess,
      onPaymentError,
    });

    harness.dispatch("paymentconfirmationrequested", {
      token: "sp_session_tok_123",
    });
    await flushMicrotasks();

    const errorEl = container.querySelector<HTMLElement>("#shoppay-errors");
    expect(errorEl?.textContent).toBe("Card declined by Shop Pay.");
    expect(errorEl?.classList.contains("hidden")).toBe(false);
    expect(harness.completePaymentConfirmationRequestMock).toHaveBeenCalledWith({
      errors: [{ type: "generalError", message: "Card declined by Shop Pay." }],
    });
    expect(onPaymentError).toHaveBeenCalledWith("Card declined by Shop Pay.");
    expect(onPaymentSuccess).not.toHaveBeenCalled();
  });

  it("renders accessible error and throws when Shop Pay SDK is not loaded", async () => {
    vi.stubGlobal("ShopPay", undefined);
    const onPaymentError = vi.fn();

    const container = document.createElement("div");
    document.body.appendChild(container);

    await expect(
      shopPayPaymentAdapter.render(container, createBaseSession(), { onPaymentError }),
    ).rejects.toThrow(/Shop Pay SDK not loaded/i);

    const alertEl = container.querySelector<HTMLElement>('[role="alert"]');
    expect(alertEl).not.toBeNull();
    expect(alertEl?.textContent).toContain("Shop Pay SDK not loaded");
    expect(onPaymentError).toHaveBeenCalledOnce();
  });

  it("cleans up session listeners and SDK instances when button.render rejects", async () => {
    const harness = createMockShopPayHarness();
    harness.buttonRenderMock.mockRejectedValueOnce(new Error("Button mount failed"));
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });
    const fetchMock = vi.fn();
    vi.stubGlobal("fetch", fetchMock);

    const onPaymentError = vi.fn();
    const container = document.createElement("div");
    document.body.appendChild(container);

    await expect(
      shopPayPaymentAdapter.render(container, createBaseSession(), { onPaymentError }),
    ).rejects.toThrow("Button mount failed");

    expect(harness.removeEventListenerMock).toHaveBeenCalledWith("sessionrequested", expect.any(Function));
    expect(harness.removeEventListenerMock).toHaveBeenCalledWith(
      "paymentconfirmationrequested",
      expect.any(Function),
    );
    expect(harness.removeEventListenerMock).toHaveBeenCalledWith("windowclosed", expect.any(Function));
    expect(harness.sessionDestroyMock).toHaveBeenCalledOnce();
    expect(harness.buttonDestroyMock).toHaveBeenCalledOnce();

    const alertEl = container.querySelector<HTMLElement>('[role="alert"]');
    expect(alertEl).not.toBeNull();
    expect(alertEl?.textContent).toContain("Button mount failed");
    expect(onPaymentError).toHaveBeenCalledWith("Button mount failed");

    // Verify no leaked listeners fire after failed render
    harness.dispatch("sessionrequested");
    await flushMicrotasks();
    expect(harness.completeSessionRequestMock).not.toHaveBeenCalled();
    expect(fetchMock).not.toHaveBeenCalled();
  });

  it("submit and tokenize guide customer to click the Shop Pay button", async () => {
    const submitResult = await shopPayPaymentAdapter.submit("inv-1");
    expect(submitResult.success).toBe(false);
    expect(submitResult.errorMessage).toMatch(/Shop Pay button/i);

    const tokenizeResult = await shopPayPaymentAdapter.tokenize?.();
    expect(tokenizeResult?.success).toBe(false);
    expect(tokenizeResult?.isButtonFlow).toBe(true);
  });

  it("teardown removes all event listeners, destroys SDK instances, and clears DOM nodes", async () => {
    const harness = createMockShopPayHarness();
    vi.stubGlobal("ShopPay", { PaymentRequest: harness.sdk });

    const container = document.createElement("div");
    document.body.appendChild(container);
    await shopPayPaymentAdapter.render(container, createBaseSession());

    expect(container.childElementCount).toBe(1);

    await shopPayPaymentAdapter.teardown?.();

    expect(harness.removeEventListenerMock).toHaveBeenCalledWith("sessionrequested", expect.any(Function));
    expect(harness.removeEventListenerMock).toHaveBeenCalledWith(
      "paymentconfirmationrequested",
      expect.any(Function),
    );
    expect(harness.removeEventListenerMock).toHaveBeenCalledWith("windowclosed", expect.any(Function));
    expect(harness.sessionDestroyMock).toHaveBeenCalledOnce();
    expect(harness.buttonDestroyMock).toHaveBeenCalledOnce();
    expect(container.childElementCount).toBe(0);
  });
});
