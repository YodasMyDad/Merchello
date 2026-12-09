import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import opayoPaymentAdapter from "./adapters/opayo-payment-adapter.js";
import shopPayPaymentAdapter from "./adapters/shoppay-payment-adapter.js";
import { toStripeMinorUnits } from "./utils/formatting.js";
import { IntegrationType } from "./engine/payment-host.js";
import type { PaymentSessionResultDto } from "./types/checkout.types.js";

describe("Payment Provider Deep Audit Frontend Regressions", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    document.head.innerHTML = "";
  });

  afterEach(() => {
    opayoPaymentAdapter.teardown?.();
    shopPayPaymentAdapter.teardown?.();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  describe("Stripe minor units (HUF/TWD/ISK/UGX/JPY/KWD)", () => {
    it("uses 2 decimals for HUF and TWD charges on Stripe (not Intl 0-decimal)", () => {
      expect(toStripeMinorUnits(1000, "HUF", 2)).toBe(100000);
      expect(toStripeMinorUnits(250, "TWD", 2)).toBe(25000);
    });

    it("handles Stripe zero-decimal, special whole-unit x100, and 3-decimal currencies", () => {
      expect(toStripeMinorUnits(1500, "JPY", 0)).toBe(1500);
      expect(toStripeMinorUnits(1500, "ISK", 0)).toBe(150000);
      expect(toStripeMinorUnits(1500, "UGX", 0)).toBe(150000);
      expect(toStripeMinorUnits(12.345, "KWD", 3)).toBe(12350);
    });
  });

  describe("Opayo Pi v1 Payment Adapter", () => {
    it("registers on MerchelloPaymentAdapters and tokenizes via opayoCheckout Drop-In", async () => {
      expect(window.MerchelloPaymentAdapters?.["opayo"]).toBe(opayoPaymentAdapter);
      expect(window.MerchelloPaymentAdapters?.["opayo:opayo"]).toBe(opayoPaymentAdapter);

      let capturedOnTokenise: ((r: { success: boolean; cardIdentifier?: string }) => void) | null = null;
      const formMock = vi.fn();
      const tokeniseMock = vi.fn(() => {
        capturedOnTokenise?.({ success: true, cardIdentifier: "card-id-opayo-123" });
      });
      const destroyMock = vi.fn();

      vi.stubGlobal(
        "opayoCheckout",
        vi.fn((opts: { onTokenise: (r: { success: boolean; cardIdentifier?: string }) => void }) => {
          capturedOnTokenise = opts.onTokenise;
          return { form: formMock, tokenise: tokeniseMock, destroy: destroyMock };
        }),
      );

      const capturedBodies: Array<Record<string, unknown>> = [];
      vi.stubGlobal(
        "fetch",
        vi.fn(async (_url: string, init?: RequestInit) => {
          if (typeof init?.body === "string") {
            capturedBodies.push(JSON.parse(init.body));
          }
          return {
            ok: true,
            status: 200,
            json: async () => ({ success: true, transactionId: "tx-opayo-1", invoiceId: "inv-opayo-1" }),
          };
        }),
      );

      const container = document.createElement("div");
      document.body.appendChild(container);
      const session: PaymentSessionResultDto = {
        success: true,
        providerAlias: "opayo",
        methodAlias: "opayo",
        invoiceId: "inv-opayo-1",
        sessionId: "msk-test-1",
        clientToken: "msk-test-1",
        integrationType: IntegrationType.HostedFields,
        sdkConfiguration: {
          merchantSessionKey: "msk-test-1",
          restHost: "sandbox.opayo.eu.elavon.com",
          restBaseUrl: "https://sandbox.opayo.eu.elavon.com/api/v1",
          isTestMode: true,
          amount: 42.5,
          currency: "GBP",
        },
      };

      await opayoPaymentAdapter.render(container, session);
      expect(window.OpayoConfig?.restHost).toBe("sandbox.opayo.eu.elavon.com");
      expect(formMock).toHaveBeenCalledOnce();

      const submitResult = await opayoPaymentAdapter.submit("inv-opayo-1", {
        idempotencyKey: "idem-opayo-1",
      });
      expect(submitResult.success).toBe(true);
      expect(tokeniseMock).toHaveBeenCalledOnce();
      expect(capturedBodies).toHaveLength(1);
      expect(capturedBodies[0].providerAlias).toBe("opayo");
      expect(capturedBodies[0].paymentMethodToken).toBe("card-id-opayo-123");
      expect(capturedBodies[0].sessionId).toBe("msk-test-1");
      expect(capturedBodies[0].idempotencyKey).toBe("idem-opayo-1");

      opayoPaymentAdapter.teardown?.();
      expect(destroyMock).toHaveBeenCalledOnce();
    });
  });

  describe("Shop Pay Pending (PROCESSING) & Locale", () => {
    it("includes locale in buildPaymentRequestConfig and treats isPending as accepted confirmation", async () => {
      const listeners = new Map<string, Array<(e: unknown) => void>>();
      const completePaymentConfirmationRequestMock = vi.fn();
      const completeSessionRequestMock = vi.fn();
      const capturedPaymentRequestConfigs: Array<Record<string, unknown>> = [];

      const sessionObj = {
        addEventListener: vi.fn((event: string, cb: (e: unknown) => void) => {
          const list = listeners.get(event) ?? [];
          list.push(cb);
          listeners.set(event, list);
        }),
        removeEventListener: vi.fn(),
        completeSessionRequest: completeSessionRequestMock,
        completePaymentConfirmationRequest: completePaymentConfirmationRequestMock,
        close: vi.fn(),
      };

      vi.stubGlobal("ShopPay", {
        PaymentRequest: {
          configure: vi.fn(),
          createSession: vi.fn((opts: { paymentRequest?: Record<string, unknown> }) => {
            if (opts.paymentRequest) {
              capturedPaymentRequestConfigs.push(opts.paymentRequest);
            }
            return sessionObj;
          }),
          createButton: vi.fn(() => ({
            render: vi.fn((target: string | HTMLElement) => {
              const el = typeof target === "string" ? document.querySelector(target) : target;
              if (el) {
                const btn = document.createElement("button");
                btn.textContent = "Shop Pay";
                el.appendChild(btn);
              }
            }),
          })),
        },
      });

      const capturedBodies: Array<Record<string, unknown>> = [];
      vi.stubGlobal(
        "fetch",
        vi.fn(async (_url: string, init?: RequestInit) => {
          if (typeof init?.body === "string") {
            capturedBodies.push(JSON.parse(init.body));
          }
          return {
            ok: true,
            status: 200,
            json: async () => ({
              success: true,
              isPending: true,
              status: "pending",
              invoiceId: "inv-sp-1",
              transactionId: "sp-receipt-1",
              redirectUrl: "/checkout/return?invoiceId=inv-sp-1&provider=shoppay",
            }),
          };
        }),
      );

      const onPaymentSuccess = vi.fn();
      const container = document.createElement("div");
      document.body.appendChild(container);

      await shopPayPaymentAdapter.render(
        container,
        {
          success: true,
          providerAlias: "shoppay",
          methodAlias: "shoppay",
          invoiceId: "inv-sp-1",
          sessionId: "sp-tok-1",
          integrationType: IntegrationType.Widget,
          sdkConfiguration: {
            shopId: "12345",
            clientId: "client-1",
            token: "sp-tok-1",
            checkoutUrl: "https://shop.app/checkout/1",
            amount: "19.99",
            currency: "USD",
            locale: "en-US",
          },
        },
        { onPaymentSuccess, onPaymentError: vi.fn() },
      );

      expect(capturedPaymentRequestConfigs[0]?.locale).toBe("en-US");

      const confirmHandlers = listeners.get("paymentconfirmationrequested") ?? [];
      for (const handler of confirmHandlers) {
        handler({ token: "sp-tok-1" });
      }
      await new Promise((r) => setTimeout(r, 15));

      expect(capturedBodies).toHaveLength(1);
      expect(capturedBodies[0].idempotencyKey).toBeTruthy();
      expect(completePaymentConfirmationRequestMock).toHaveBeenCalledWith({});
      expect(onPaymentSuccess).toHaveBeenCalledWith(
        expect.objectContaining({
          success: true,
          isPending: true,
          redirectUrl: "/checkout/return?invoiceId=inv-sp-1&provider=shoppay",
        }),
      );
    });
  });
});
