import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import braintreeLocalPaymentAdapter from "./adapters/braintree-local-payment-adapter.js";
import braintreePaymentAdapter from "./adapters/braintree-payment-adapter.js";
import opayoPaymentAdapter from "./adapters/opayo-payment-adapter.js";
import worldpayPaymentAdapter from "./adapters/worldpay-payment-adapter.js";
import { IntegrationType } from "./engine/payment-host.js";
import type { PaymentSessionResultDto, ProcessPaymentResultDto } from "./types/checkout.types.js";
import type { IMerchelloPaymentAdapter } from "./types/payment-adapter.types.js";

type Answer = "lost" | { status: number; body: string };

const json = (body: unknown, status = 200): Answer => ({ status, body: JSON.stringify(body) });
const LOST_ANSWERS: Array<[string, Answer]> = [
  ["the connection drops", "lost"],
  ["the server fails", json({ title: "An error occurred.", status: 500 }, 500)],
  ["a proxy times out", { status: 504, body: "<html>Gateway Timeout</html>" }],
  ["the answer is unreadable", { status: 200, body: "<html></html>" }],
];

describe("Answers to a card charge", () => {
  let answers: Answer[] = [];
  let bodies: Array<Record<string, unknown>> = [];

  function addScript(src: string): void {
    const script = document.createElement("script");
    script.src = src;
    document.head.appendChild(script);
  }

  async function render(adapter: IMerchelloPaymentAdapter, session: Partial<PaymentSessionResultDto>): Promise<void> {
    const container = document.createElement("div");
    document.body.appendChild(container);
    await adapter.render(container, {
      success: true,
      integrationType: IntegrationType.HostedFields,
      methodAlias: "cards",
      ...session,
    } as PaymentSessionResultDto);
  }

  const cardForms: Record<string, () => Promise<IMerchelloPaymentAdapter>> = {
    WorldPay: async () => {
      const sdk = "https://try.access.worldpay.com/access-checkout/v2/checkout.js";
      addScript(sdk);
      vi.stubGlobal("Worldpay", {
        checkout: {
          init: (_options: unknown, ready: (error: null, checkout: unknown) => void) =>
            ready(null, {
              generateSessionState: (done: (error: null, state: string) => void) => done(null, "session"),
              clear: vi.fn(),
            }),
        },
      });
      await render(worldpayPaymentAdapter, {
        providerAlias: "worldpay",
        javaScriptSdkUrl: sdk,
        sdkConfiguration: { merchantId: "merchant" },
      });
      return worldpayPaymentAdapter;
    },
    Opayo: async () => {
      vi.stubGlobal("opayoCheckout", (options: { onTokenise: (result: unknown) => void }) => ({
        form: vi.fn(),
        tokenise: () => options.onTokenise({ success: true, cardIdentifier: "card" }),
        destroy: vi.fn(),
      }));
      await render(opayoPaymentAdapter, {
        providerAlias: "opayo",
        sdkConfiguration: { merchantSessionKey: "msk", isTestMode: true },
      });
      return opayoPaymentAdapter;
    },
    Braintree: async () => {
      const sdk = "https://js.braintreegateway.com/web/3.136.0/js/client.min.js";
      addScript(sdk);
      vi.stubGlobal("braintree", {
        client: { create: vi.fn().mockResolvedValue({ teardown: vi.fn() }) },
        hostedFields: {
          create: vi.fn().mockResolvedValue({
            on: vi.fn(),
            getState: () => ({ fields: { number: { isValid: true } } }),
            tokenize: vi.fn().mockResolvedValue({ nonce: "nonce" }),
            teardown: vi.fn(),
          }),
        },
      });
      await render(braintreePaymentAdapter, {
        providerAlias: "braintree",
        clientToken: "token",
        javaScriptSdkUrl: sdk,
        sdkConfiguration: { threeDSecureEnabled: false },
      });
      return braintreePaymentAdapter;
    },
  };

  beforeEach(() => {
    document.body.innerHTML = "";
    document.head.innerHTML = "";
    bodies = [];
    vi.spyOn(HTMLFormElement.prototype, "submit").mockImplementation(() => undefined);
    vi.stubGlobal(
      "fetch",
      vi.fn(async (_url: string, init?: RequestInit) => {
        bodies.push(JSON.parse(String(init?.body)) as Record<string, unknown>);
        const answer = answers.shift() ?? "lost";
        if (answer === "lost") {
          throw new DOMException("The operation was aborted.", "AbortError");
        }
        return new Response(answer.body, { status: answer.status });
      }),
    );
  });

  afterEach(async () => {
    for (const adapter of [worldpayPaymentAdapter, opayoPaymentAdapter, braintreePaymentAdapter, braintreeLocalPaymentAdapter]) {
      await adapter.teardown?.();
    }
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
  });

  for (const [name, openForm] of Object.entries(cardForms)) {
    for (const [reason, answer] of LOST_ANSWERS) {
      it(`${name}: is unconfirmed, not declined, when ${reason}`, async () => {
        const adapter = await openForm();
        answers = [answer];
        const outcomes: ProcessPaymentResultDto[] = [];

        const result = await adapter.submit("inv", { idempotencyKey: "key", onChargeAnswered: (r) => outcomes.push(r) });

        expect(result).toMatchObject({ success: false, status: "unconfirmed", isAmbiguousFailure: true });
        expect(result.errorMessage).toContain("may have been charged");
        expect(outcomes).toHaveLength(1);
      });
    }

    it(`${name}: passes a decline on as a decline`, async () => {
      const adapter = await openForm();
      answers = [json({ success: false, errorMessage: "Your card was declined." })];

      const result = await adapter.submit("inv", { idempotencyKey: "key" });

      expect(result).toMatchObject({ success: false, errorMessage: "Your card was declined." });
      expect(result.status).toBeUndefined();
    });
  }

  /** Answers the open card check like the bank's page does. */
  async function completeCardCheck(iframeId: string, origin: string, data: unknown): Promise<void> {
    await vi.waitFor(() => expect(document.getElementById(iframeId)).not.toBeNull());
    const source = document.querySelector<HTMLIFrameElement>(`#${iframeId}`)?.contentWindow ?? null;
    window.dispatchEvent(new MessageEvent("message", { origin, source, data }));
  }

  it("WorldPay: is unconfirmed when the answer after the card check is lost", async () => {
    const adapter = await cardForms.WorldPay();
    const challengeUrl = "https://challenge.worldpay.test/3ds";
    answers = [
      json({
        success: false,
        status: "requiresAction",
        actionRequired: { type: "3ds_challenge", challengeUrl, challengeData: { jwt: "jwt", continuation: "c.l.m" } },
      }),
      "lost",
    ];

    const payment = adapter.submit("inv", { idempotencyKey: "key" });
    await completeCardCheck("worldpay-3ds-iframe", "https://challenge.worldpay.test", { type: "3ds-challenge-complete" });

    expect(await payment).toMatchObject({ success: false, status: "unconfirmed" });
    expect(bodies.map((b) => b.idempotencyKey)).toEqual(["key", "key-3ds"]);
  });

  it("Opayo: is unconfirmed when the answer after the card check is lost", async () => {
    const adapter = await cardForms.Opayo();
    answers = [
      json({
        success: false,
        status: "requiresAction",
        transactionId: "tx",
        actionRequired: { type: "3ds_challenge", challengeData: { acsUrl: "https://acs.bank.test/3ds", creq: "creq" } },
      }),
      "lost",
    ];

    const payment = adapter.submit("inv", { idempotencyKey: "key" });
    await completeCardCheck("opayo-3ds-iframe", "https://acs.bank.test", { cRes: "cres" });

    expect(await payment).toMatchObject({ success: false, status: "unconfirmed" });
    expect(bodies.map((b) => b.idempotencyKey)).toEqual(["key", "key-3ds"]);
    expect(bodies[1]?.metadata).toMatchObject({ cRes: "cres", transactionId: "tx" });
  });
});
