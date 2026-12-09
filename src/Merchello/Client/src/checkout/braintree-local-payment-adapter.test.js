import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const adapterScriptPath = "./adapters/braintree-local-payment-adapter.ts";
const adapterKey = "braintree:ideal";
const sdkUrl = "https://js.braintreegateway.com/web/3.148.0/js/client.min.js";

function addLoadedScript(url) {
  const script = document.createElement("script");
  script.src = url;
  document.head.appendChild(script);
}

async function loadIdealAdapter() {
  window.MerchelloPaymentAdapters = {};
  const mod = await import(adapterScriptPath);
  return window.MerchelloPaymentAdapters[adapterKey] || mod.default;
}

async function flushAsyncWork() {
  await Promise.resolve();
  await new Promise(resolve => setTimeout(resolve, 0));
}

describe("braintree local payment adapter (iDEAL & EU LPMs)", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    document.head.innerHTML = "";
  });

  afterEach(() => {
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  it("renders local payment button flow for iDEAL with paymentTypeCountryCode and idempotencyKey", async () => {
    const startPaymentMock = vi.fn().mockResolvedValue({
      nonce: "fake-ideal-nonce",
      type: "local_payment",
      details: { methodAlias: "ideal" },
    });
    const fetchMock = vi.fn().mockResolvedValue({
      ok: true,
      json: async () => ({ success: true }),
    });

    vi.stubGlobal("braintree", {
      client: {
        create: vi.fn().mockResolvedValue({
          teardown: vi.fn().mockResolvedValue(undefined),
        }),
      },
      localPayment: {
        create: vi.fn().mockResolvedValue({
          startPayment: startPaymentMock,
        }),
      },
    });
    vi.stubGlobal("fetch", fetchMock);
    vi.stubGlobal("MerchelloPayment", {
      getVaultSettings: () => ({
        savePaymentMethod: false,
        setAsDefaultMethod: false,
      }),
    });

    addLoadedScript(sdkUrl);
    const adapter = await loadIdealAdapter();

    // SEPA is intentionally NOT registered on the LPM adapter (Braintree LPM does not support SEPA)
    expect(window.MerchelloPaymentAdapters["braintree:sepa"]).toBeUndefined();

    const container = document.createElement("div");
    document.body.appendChild(container);
    const checkout = {
      invoiceId: "invoice-ideal-1",
      isProcessing: false,
      error: null,
      onPaymentSuccess: vi.fn(),
    };
    const session = {
      providerAlias: "braintree",
      methodAlias: "ideal",
      clientToken: "fake-client-token",
      javaScriptSdkUrl: sdkUrl,
      sdkConfiguration: {
        amount: "54.32",
        currency: "EUR",
        returnUrl: "https://example.com/checkout/complete",
        cancelUrl: "https://example.com/checkout/cancel",
      },
    };

    await adapter.render(container, session, checkout);

    expect(container.querySelector("#braintree-local-payment-btn")).not.toBeNull();

    container.querySelector("#braintree-local-payment-btn").click();
    await flushAsyncWork();
    await flushAsyncWork();

    expect(startPaymentMock).toHaveBeenCalledOnce();
    expect(startPaymentMock.mock.calls[0][0].paymentType).toBe("ideal");
    expect(startPaymentMock.mock.calls[0][0].paymentTypeCountryCode).toBe("NL");
    expect(fetchMock).toHaveBeenCalledOnce();

    const [requestUrl, requestOptions] = fetchMock.mock.calls[0];
    expect(requestUrl).toBe("/api/merchello/checkout/process-payment");
    expect(requestOptions.method).toBe("POST");

    const payload = JSON.parse(requestOptions.body);
    expect(payload.methodAlias).toBe("ideal");
    expect(payload.paymentMethodToken).toBe("fake-ideal-nonce");
    expect(payload.idempotencyKey).toBeTruthy();
  });
});
