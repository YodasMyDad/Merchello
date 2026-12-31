/** The order changes while the payment form still loads: the form for the new order stays on the page and can be paid with. */
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import stripePaymentAdapter from "./adapters/stripe-payment-adapter.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { PaymentSessionResultDto } from "./types/checkout.types.js";
import type { IMerchelloPaymentAdapter } from "./types/payment-adapter.types.js";

const createSession = (sessionId: string, providerAlias: string): PaymentSessionResultDto => ({
  success: true,
  sessionId,
  providerAlias,
  methodAlias: "card",
  integrationType: IntegrationType.HostedFields,
  adapterUrl: "/adapter.js",
  clientSecret: `pi_${sessionId}_secret`,
  sdkConfiguration: { publishableKey: "pk_form_reload" },
});

const getBox = (): HTMLElement => document.getElementById("hosted-fields-container")!;

describe("the order changes while the payment form loads", () => {
  let host: PaymentHost;

  beforeEach(() => {
    vi.useFakeTimers();
    vi.spyOn(HTMLElement.prototype, "getBoundingClientRect").mockReturnValue({ width: 300, height: 100 } as DOMRect);
    document.body.innerHTML = '<div id="hosted-fields-container"></div>';
    host = new PaymentHost();
    vi.spyOn(host, "loadScript").mockResolvedValue(undefined);
  });

  afterEach(() => {
    vi.useRealTimers();
    vi.restoreAllMocks();
    vi.unstubAllGlobals();
    window.MerchelloPaymentAdapters = {};
  });

  /** Keeps its form in a variable of its own, as every adapter does. */
  function registerAdapter(loadTimes: number[]): string[] {
    const log: string[] = [];
    let form: HTMLElement | null = null;
    const adapter: IMerchelloPaymentAdapter = {
      async render(container, session) {
        const id = (session as PaymentSessionResultDto).sessionId!;
        log.push(`render ${id}`);
        await new Promise((resolve) => setTimeout(resolve, loadTimes.shift()));
        form = document.createElement("div");
        form.id = `form-${id}`;
        container.replaceChildren(form);
        log.push(`ready ${id}`);
      },
      async submit() {
        return { success: true, invoiceId: form?.id };
      },
      teardown() {
        log.push(`teardown ${form?.id ?? "nothing"}`);
        form?.remove();
        form = null;
      },
    };
    window.MerchelloPaymentAdapters = { gateway: adapter };
    return log;
  }

  it.each([
    ["the first form is slower", [2000, 100]],
    ["the second form is slower", [500, 2000]],
  ])("keeps the form of the new order: %s", async (_, loadTimes) => {
    const log = registerAdapter(loadTimes);
    const onFirstReady = vi.fn();
    const onSecondReady = vi.fn();

    const first = host.handlePaymentFlow(createSession("1", "gateway"), { onReady: onFirstReady });
    await vi.advanceTimersByTimeAsync(300);
    const second = host.handlePaymentFlow(createSession("2", "gateway"), { onReady: onSecondReady });
    await vi.advanceTimersByTimeAsync(5000);
    await Promise.all([first, second]);

    expect(getBox().firstElementChild?.id).toBe("form-2");
    expect(host.currentAdapter).toBe(window.MerchelloPaymentAdapters!["gateway"]);
    expect(await host.submitPayment("inv")).toMatchObject({ invoiceId: "form-2" });
    expect(onFirstReady).not.toHaveBeenCalled();
    expect(onSecondReady).toHaveBeenCalledOnce();
    expect(log.slice(log.indexOf("render 2"))).toEqual(["render 2", "ready 2"]);
  });

  it("renders only the last form after several changes", async () => {
    const log = registerAdapter([2000, 100, 100]);

    const flows = ["1", "2", "3"].map((id) => host.handlePaymentFlow(createSession(id, "gateway")));
    await vi.advanceTimersByTimeAsync(5000);
    await Promise.all(flows);

    expect(getBox().firstElementChild?.id).toBe("form-3");
    expect(log).not.toContain("render 2");
  });

  it("does not wait for ever for a form that never loads, and that form cannot take the new one away", async () => {
    const log = registerAdapter([60_000, 100]);

    void host.handlePaymentFlow(createSession("1", "gateway"));
    await vi.advanceTimersByTimeAsync(300);
    void host.handlePaymentFlow(createSession("2", "gateway"));
    await vi.advanceTimersByTimeAsync(12_000);

    expect(getBox().firstElementChild?.id).toBe("form-2");
    await vi.advanceTimersByTimeAsync(60_000);
    expect(host.currentAdapter).not.toBeNull();
    expect(log.slice(log.indexOf("ready 2") + 1).filter((entry) => entry.startsWith("teardown"))).toEqual([]);
  });

  it("leaves no form behind when the shopper chooses another method while it loads", async () => {
    registerAdapter([1000]);

    const flow = host.handlePaymentFlow(createSession("1", "gateway"));
    await vi.advanceTimersByTimeAsync(300);
    await host.teardownCurrentAdapter();
    await vi.advanceTimersByTimeAsync(2000);
    await flow;

    expect(document.getElementById("form-1")).toBeNull();
    expect(host.currentAdapter).toBeNull();
  });

  describe("Stripe", () => {
    let forms: Array<{ id: string; isDestroyed: boolean }>;

    beforeEach(() => {
      forms = [];
      vi.stubGlobal("Stripe", () => ({
        elements: ({ clientSecret }: { clientSecret: string }) => ({
          create: () => {
            const form = { id: clientSecret, isDestroyed: false };
            const frame = document.createElement("iframe");
            const handlers: Record<string, () => void> = {};
            forms.push(form);
            return {
              on: (event: string, handler: () => void) => (handlers[event] = handler),
              mount: (target: HTMLElement) => {
                target.appendChild(frame);
                setTimeout(() => !form.isDestroyed && handlers["ready"]?.(), 2500);
              },
              destroy: () => {
                form.isDestroyed = true;
                frame.remove();
              },
            };
          },
        }),
      }));
      window.MerchelloPaymentAdapters = { stripe: stripePaymentAdapter };
    });

    it.each([10, 300, 1000, 2400])("shows the card form of the new order when it changes after %i ms", async (changedAfter) => {
      const onReady = vi.fn();

      const first = host.handlePaymentFlow(createSession("1", "stripe"));
      await vi.advanceTimersByTimeAsync(changedAfter);
      const second = host.handlePaymentFlow(createSession("2", "stripe"), { onReady });
      await vi.advanceTimersByTimeAsync(2700);

      // The new form does not wait for the timeouts of the old one
      expect(onReady).toHaveBeenCalledOnce();
      await vi.advanceTimersByTimeAsync(20_000);
      await Promise.all([first, second]);
      expect(forms.filter((form) => !form.isDestroyed).map((form) => form.id)).toEqual(["pi_2_secret"]);
      expect(getBox().querySelectorAll("iframe")).toHaveLength(1);
      expect(getBox().textContent).toBe("");
      expect(host.currentAdapter).toBe(stripePaymentAdapter);
      await host.teardownCurrentAdapter();
    });
  });
});
