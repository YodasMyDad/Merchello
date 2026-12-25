import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import braintreeExpressAdapter from "./adapters/braintree-express-adapter.js";
import opayoPaymentAdapter from "./adapters/opayo-payment-adapter.js";
import shopPayPaymentAdapter from "./adapters/shoppay-payment-adapter.js";
import stripeExpressAdapter from "./adapters/stripe-express-adapter.js";
import worldpayExpressAdapter from "./adapters/worldpay-express-adapter.js";
import { CheckoutApiClient } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import { toStripeMinorUnits } from "./utils/formatting.js";
import type {
  CheckoutInitialPayload,
  CheckoutStateDto,
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
  ExpressQuoteResponseDto,
  PaymentSessionResultDto,
} from "./types/checkout.types.js";
import type { ExpressHostApi } from "./types/payment-adapter.types.js";

describe("Payment Provider Deep Audit Frontend Regressions", () => {
  beforeEach(() => {
    document.body.innerHTML = "";
    document.head.innerHTML = "";
  });

  afterEach(async () => {
    opayoPaymentAdapter.teardown?.();
    shopPayPaymentAdapter.teardown?.();
    await braintreeExpressAdapter.teardownAll?.();
    await stripeExpressAdapter.teardownAll?.();
    delete window.OpayoConfig;
    delete window.MerchelloPayment;
    vi.useRealTimers();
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
      expect(window.OpayoConfig?.restHost).toBe("https://sandbox.opayo.eu.elavon.com/");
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
      const submittedFormData = capturedBodies[0].formData as Record<string, string> | undefined;
      expect(submittedFormData?.notificationURL).toMatch(/\/api\/merchello\/checkout\/opayo\/3ds-return$/);

      opayoPaymentAdapter.teardown?.();
      expect(destroyMock).toHaveBeenCalledOnce();
    });

    it("mutates window.OpayoConfig in place, fails closed without raw PAN inputs when SDK missing, and bounds tokenize timeout", async () => {
      // 1. Mutate OpayoConfig in place without clobbering existing object identity
      const existingConfig = { restHost: "", customFlag: true } as unknown as NonNullable<Window["OpayoConfig"]>;
      window.OpayoConfig = existingConfig;

      const neverCompletingTokenise = vi.fn();
      vi.stubGlobal(
        "opayoCheckout",
        vi.fn(() => ({
          form: vi.fn(),
          tokenise: neverCompletingTokenise,
          destroy: vi.fn(),
        })),
      );

      const container = document.createElement("div");
      document.body.appendChild(container);
      const session: PaymentSessionResultDto = {
        success: true,
        providerAlias: "opayo",
        methodAlias: "opayo",
        invoiceId: "inv-opayo-timeout",
        sessionId: "msk-timeout",
        integrationType: IntegrationType.HostedFields,
        sdkConfiguration: {
          merchantSessionKey: "msk-timeout",
          restHost: "https://sandbox.opayo.eu.elavon.com/",
          isTestMode: true,
        },
      };

      await opayoPaymentAdapter.render(container, session);
      expect(window.OpayoConfig).toBe(existingConfig);
      expect((window.OpayoConfig as Record<string, unknown>).customFlag).toBe(true);

      // 2. Bounded timeout resolves tokenize() with failure instead of hanging forever
      vi.useFakeTimers();
      const tokenizePromise = opayoPaymentAdapter.tokenize!();
      await vi.advanceTimersByTimeAsync(20_100);
      const timeoutResult = await tokenizePromise;
      expect(timeoutResult.success).toBe(false);
      expect(timeoutResult.errorMessage).toContain("timed out");
      vi.useRealTimers();
      opayoPaymentAdapter.teardown?.();

      // 3. Fails closed with alert and zero raw card inputs when SDK is unavailable (PCI SAQ A)
      vi.stubGlobal("opayoCheckout", undefined);
      const failContainer = document.createElement("div");
      document.body.appendChild(failContainer);
      await expect(
        opayoPaymentAdapter.render(failContainer, {
          ...session,
          javaScriptSdkUrl: undefined,
        }),
      ).rejects.toThrow(/Opayo/);
      expect(failContainer.querySelectorAll("input")).toHaveLength(0);
      expect(failContainer.textContent).toContain("Opayo");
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
      expect(onPaymentSuccess).not.toHaveBeenCalled();
      for (const handler of listeners.get("paymentcomplete") ?? []) {
        handler({});
      }
      expect(onPaymentSuccess).toHaveBeenCalledWith(
        expect.objectContaining({
          success: true,
          isPending: true,
          redirectUrl: "/checkout/return?invoiceId=inv-sp-1&provider=shoppay",
        }),
      );
      expect(capturedBodies[0].formData).toEqual({ locale: "en-US" });
    });
  });

  describe("CheckoutEngine bfcache recovery & Express config contract", () => {
    it("re-initializes standard non-redirect payment method after recoverFromBfcache and normalizes expressConfig fields", async () => {
      const stateDto: CheckoutStateDto = {
        stateVersion: "v1",
        basket: {
          id: "basket-bfcache",
          lineItems: [
            {
              id: "li-1",
              sku: "SKU-1",
              name: "Widget",
              productRootName: "Widget",
              selectedOptions: [],
              quantity: 1,
              unitPrice: 40,
              lineTotal: 40,
              formattedUnitPrice: "$40.00",
              formattedLineTotal: "$40.00",
              displayUnitPrice: 40,
              displayLineTotal: 40,
              formattedDisplayUnitPrice: "$40.00",
              formattedDisplayLineTotal: "$40.00",
              displayUnitPriceWithAddons: 40,
              displayLineTotalWithAddons: 40,
              formattedDisplayUnitPriceWithAddons: "$40.00",
              formattedDisplayLineTotalWithAddons: "$40.00",
              taxRate: 0,
              isTaxable: true,
              lineItemType: 0,
            },
          ],
          subTotal: 40,
          discount: 0,
          adjustedSubTotal: 40,
          tax: 0,
          shipping: 0,
          total: 40,
          isTaxEstimated: false,
          formattedSubTotal: "$40.00",
          formattedDiscount: "$0.00",
          formattedAdjustedSubTotal: "$40.00",
          formattedTax: "$0.00",
          formattedShipping: "$0.00",
          formattedTotal: "$40.00",
          currency: "USD",
          currencySymbol: "$",
          displaySubTotal: 40,
          displayDiscount: 0,
          displayTax: 0,
          displayShipping: 0,
          displayTotal: 40,
          formattedDisplaySubTotal: "$40.00",
          formattedDisplayDiscount: "$0.00",
          formattedDisplayTax: "$0.00",
          formattedDisplayShipping: "$0.00",
          formattedDisplayTotal: "$40.00",
          displayCurrencyCode: "USD",
          displayCurrencySymbol: "$",
          exchangeRate: 1,
          displayPricesIncTax: false,
          taxInclusiveDisplaySubTotal: 40,
          formattedTaxInclusiveDisplaySubTotal: "$40.00",
          taxInclusiveDisplayDiscount: 0,
          formattedTaxInclusiveDisplayDiscount: "$0.00",
          appliedDiscounts: [],
          errors: [],
          isEmpty: false,
        },
        shippingGroups: [],
        selectedShippingOptions: {},
        selectedDeliveryDates: {},
        billingAddress: {
          name: "Buyer",
          addressOne: "1 Main St",
          townCity: "Austin",
          countyState: "TX",
          regionCode: "TX",
          postalCode: "78701",
          country: "United States",
          countryCode: "US",
        },
        shippingAddress: {
          name: "Buyer",
          addressOne: "1 Main St",
          townCity: "Austin",
          countyState: "TX",
          regionCode: "TX",
          postalCode: "78701",
          country: "United States",
          countryCode: "US",
        },
        shippingSameAsBilling: true,
        email: "buyer@example.com",
        acceptsMarketing: false,
        currentStep: "Information",
        hasDigitalProducts: true,
        requiresShipping: false,
        isDigitalOnly: true,
        isLoggedIn: false,
        hasActiveCodeDiscounts: false,
        billingPhoneRequired: false,
        isSimpleMode: false,
        defaultCountryCode: "US",
        currencyDecimalPlaces: 2,
        paymentMethods: [
          {
            providerAlias: "manual",
            methodAlias: "purchaseorder",
            displayName: "Purchase Order",
            integrationType: IntegrationType.DirectForm,
            supportsVaulting: false,
            isExpressCheckout: false,
            sortOrder: 1,
            showInCheckout: true,
          },
        ],
        savedPaymentMethods: [],
        canSavePaymentMethods: false,
        expressConfig: {
          methods: [],
          amount: 40,
          subTotal: 40,
          shipping: 0,
          tax: 0,
          currency: "USD",
          countryCode: "GB",
          decimalPlaces: 2,
        },
        upsells: { inline: [], interstitial: [], orderBump: [] },
      };

      const initial: CheckoutInitialPayload = {
        state: stateDto,
        shippingCountries: [{ code: "US", name: "United States" }],
        billingCountries: [{ code: "US", name: "United States" }],
        orderTerms: { showCheckbox: false, checkboxText: "", checkboxRequired: false },
        storeName: "Test Store",
      };

      const apiMock = {
        getState: vi.fn().mockResolvedValue(stateDto),
        getAppliedGiftCards: vi.fn().mockResolvedValue({
          appliedGiftCards: [],
          giftCardTotal: 0,
          formattedGiftCardTotal: "$0.00",
          remainingBalanceDue: 40,
          formattedRemainingBalanceDue: "$40.00",
          isFullyCoveredByGiftCards: false,
        }),
      } as unknown as CheckoutApiClient;

      const engine = new CheckoutEngine(initial, apiMock, new PaymentHost());
      expect(engine.state.expressConfig?.countryCode).toBe("GB");
      expect(engine.state.expressConfig?.isDigitalOnly).toBe(true);
      expect(engine.state.expressConfig?.requiresShipping).toBe(false);

      const activateSpy = vi.spyOn(engine, "onPaymentMethodActivated").mockResolvedValue(undefined);
      await engine.recoverFromBfcache();

      expect(activateSpy).toHaveBeenCalledOnce();
      engine.dispose();
    });
  });

  describe("Express Checkout Adapter Regressions (Braintree, Stripe, WorldPay)", () => {
    it("Braintree Google Pay omits paymentDataCallbacks and callbackIntents for digital-only baskets", async () => {
      let capturedClientOptions: Record<string, unknown> | null = null;
      let capturedPaymentDataRequestArgs: Record<string, unknown> | null = null;
      const clickHandlers: Array<() => Promise<void>> = [];

      class MockPaymentsClient {
        constructor(options: Record<string, unknown>) {
          capturedClientOptions = options;
        }
        async isReadyToPay(): Promise<{ result: boolean }> {
          return { result: true };
        }
        createButton(opts: { onClick: () => Promise<void> }): HTMLElement {
          clickHandlers.push(opts.onClick);
          return document.createElement("button");
        }
        async loadPaymentData(): Promise<Record<string, unknown>> {
          throw { statusCode: "CANCELED" };
        }
      }

      vi.stubGlobal("google", { payments: { api: { PaymentsClient: MockPaymentsClient } } });
      vi.stubGlobal("braintree", {
        client: { create: vi.fn().mockResolvedValue({ teardown: vi.fn() }) },
        googlePayment: {
          create: vi.fn().mockResolvedValue({
            createPaymentDataRequest: vi.fn((opts?: Record<string, unknown>) => {
              if (opts) {
                capturedPaymentDataRequestArgs = opts;
              }
              return { allowedPaymentMethods: [{ parameters: {} }] };
            }),
            parseResponse: vi.fn(),
            teardown: vi.fn(),
          }),
        },
      });

      const container = document.createElement("div");
      document.body.appendChild(container);
      const method: ExpressCheckoutMethodDto = {
        providerAlias: "braintree",
        methodAlias: "googlepay",
        displayName: "Google Pay",
        methodType: "GooglePay",
        sdkConfig: { clientToken: "bt-tok", isTestMode: true },
      };
      const config: ExpressCheckoutConfigDto = {
        methods: [method],
        amount: 20,
        subTotal: 20,
        shipping: 0,
        tax: 0,
        currency: "USD",
        countryCode: "US",
        decimalPlaces: 2,
        isDigitalOnly: true,
        requiresShipping: false,
      };
      const host: ExpressHostApi = {
        isProcessing: false,
        error: null,
        config,
        quoteExpressCheckout: vi.fn(),
        processExpressCheckout: vi.fn(),
      };

      await braintreeExpressAdapter.render(container, method, config, host);
      expect(capturedClientOptions).not.toBeNull();
      expect(capturedClientOptions).not.toHaveProperty("paymentDataCallbacks");

      expect(clickHandlers.length).toBeGreaterThan(0);
      await clickHandlers[0]();
      expect(capturedPaymentDataRequestArgs).not.toBeNull();
      expect(capturedPaymentDataRequestArgs).not.toHaveProperty("callbackIntents");
    });

    it("Braintree PayPal reads intent from sdkConfig and omits multi-warehouse shippingOptions", async () => {
      const loadPayPalSdkMock = vi.fn().mockResolvedValue(undefined);
      const createPaymentMock = vi.fn().mockResolvedValue("PAY-BT-1");
      const updatePaymentMock = vi.fn().mockResolvedValue(undefined);
      let capturedButtonsCfg: Record<string, unknown> = {};

      vi.stubGlobal("braintree", {
        client: { create: vi.fn().mockResolvedValue({ teardown: vi.fn() }) },
        paypalCheckout: {
          create: vi.fn().mockResolvedValue({
            loadPayPalSDK: loadPayPalSdkMock,
            createPayment: createPaymentMock,
            updatePayment: updatePaymentMock,
            tokenizePayment: vi.fn(),
            teardown: vi.fn(),
          }),
        },
      });
      vi.stubGlobal("paypal", {
        FUNDING: { PAYPAL: "paypal" },
        Buttons: vi.fn((cfg: Record<string, unknown>) => {
          capturedButtonsCfg = cfg;
          return { render: vi.fn().mockResolvedValue(undefined), close: vi.fn().mockResolvedValue(undefined) };
        }),
      });

      const quoteMock = vi.fn<() => Promise<ExpressQuoteResponseDto>>().mockResolvedValue({
        success: true,
        isShippable: true,
        currencyCode: "USD",
        decimalPlaces: 2,
        subTotal: 50,
        discount: 0,
        tax: 0,
        shipping: 15,
        total: 65,
        totalMinorUnits: 6500,
        selectedSelectionKey: null,
        selectedShippingOptions: { g1: "so:1", g2: "so:2" },
        shippingOptions: [
          { groupId: "g1", groupName: "WH1", selectionKey: "so:1", name: "Std 1", description: "", amount: 7, amountMinorUnits: 700, formattedAmount: "$7.00", isSelected: true },
          { groupId: "g2", groupName: "WH2", selectionKey: "so:2", name: "Std 2", description: "", amount: 8, amountMinorUnits: 800, formattedAmount: "$8.00", isSelected: true },
        ],
      });

      const container = document.createElement("div");
      document.body.appendChild(container);
      const method: ExpressCheckoutMethodDto = {
        providerAlias: "braintree",
        methodAlias: "paypal",
        displayName: "PayPal",
        methodType: "PayPal",
        sdkConfig: { clientToken: "bt-pp-tok", intent: "authorize" },
      };
      const config: ExpressCheckoutConfigDto = {
        methods: [method],
        amount: 50,
        subTotal: 50,
        shipping: 10,
        tax: 0,
        currency: "USD",
        countryCode: "US",
        decimalPlaces: 2,
      };
      const host: ExpressHostApi = {
        isProcessing: false,
        error: null,
        config,
        quoteExpressCheckout: quoteMock,
        processExpressCheckout: vi.fn(),
      };

      await braintreeExpressAdapter.render(container, method, config, host);
      expect(loadPayPalSdkMock).toHaveBeenCalledWith({ currency: "USD", intent: "authorize" });

      const createOrder = capturedButtonsCfg.createOrder as () => Promise<string>;
      await createOrder();
      expect(createPaymentMock).toHaveBeenCalledWith(expect.objectContaining({ intent: "authorize" }));

      const onShippingChange = capturedButtonsCfg.onShippingChange as (
        data: { paymentId: string; shipping_address: { country_code: string } },
        actions: { reject(): Promise<void> },
      ) => Promise<void>;
      await onShippingChange({ paymentId: "PAY-BT-1", shipping_address: { country_code: "US" } }, { reject: vi.fn() });
      expect(updatePaymentMock).toHaveBeenCalledWith(
        expect.not.objectContaining({ shippingOptions: expect.anything() }),
      );
    });

    it("Stripe Express removes dead redirect registrations and resolves return_url from checkoutBaseUrl", async () => {
      expect(window.MerchelloExpressAdapters?.["stripe:amazonpay"]).toBeUndefined();
      expect(window.MerchelloExpressAdapters?.["stripe:paypal"]).toBeUndefined();
      expect(window.MerchelloExpressAdapters?.["stripe:klarna"]).toBeUndefined();

      window.MerchelloPayment = {
        checkoutBaseUrl: "/shop/checkout",
      } as unknown as Window["MerchelloPayment"];

      const handlers: Record<string, (evt: Record<string, unknown>) => Promise<void> | void> = {};
      const confirmPaymentMock = vi.fn().mockResolvedValue({
        paymentIntent: { id: "pi_ret_1", status: "succeeded" },
      });

      vi.stubGlobal(
        "Stripe",
        vi.fn(() => ({
          elements: vi.fn(() => ({
            update: vi.fn(),
            submit: vi.fn().mockResolvedValue({}),
            create: vi.fn(() => ({
              on: (name: string, fn: (evt: Record<string, unknown>) => void) => {
                handlers[name] = fn;
              },
              mount: vi.fn(),
              destroy: vi.fn(),
            })),
          })),
          confirmPayment: confirmPaymentMock,
        })),
      );

      vi.stubGlobal(
        "fetch",
        vi.fn().mockResolvedValue({
          ok: true,
          status: 200,
          json: async () => ({ clientSecret: "pi_sec_1", paymentIntentId: "pi_ret_1", invoiceId: "inv_1" }),
        }),
      );

      const method: ExpressCheckoutMethodDto = {
        providerAlias: "stripe",
        methodAlias: "applepay",
        displayName: "Apple Pay",
        methodType: "ApplePay",
        sdkConfig: { publishableKey: "pk_test_1" },
      };
      const config: ExpressCheckoutConfigDto = {
        methods: [method],
        amount: 25,
        subTotal: 25,
        shipping: 0,
        tax: 0,
        currency: "USD",
        countryCode: "US",
        decimalPlaces: 2,
        isDigitalOnly: true,
        requiresShipping: false,
      };
      const host: ExpressHostApi = {
        isProcessing: false,
        error: null,
        config,
        quoteExpressCheckout: vi.fn(),
        processExpressCheckout: vi.fn().mockResolvedValue({ success: true }),
      };

      const container = document.createElement("div");
      document.body.appendChild(container);
      await stripeExpressAdapter.render(container, method, config, host);
      await handlers["confirm"]?.({
        expressPaymentType: "apple_pay",
        billingDetails: { email: "a@b.com", name: "Jane" },
        paymentFailed: vi.fn(),
      });

      expect(confirmPaymentMock).toHaveBeenCalledWith(
        expect.objectContaining({
          confirmParams: {
            return_url: `${window.location.origin}/shop/checkout/return?invoiceId=inv_1&provider=stripe`,
          },
        }),
      );
    });

    it("WorldPay Apple Pay onshippingmethodselected preserves config.amount instead of 0.00 when quote fails", async () => {
      let lastSession: {
        onshippingmethodselected: ((event: { shippingMethod: { identifier: string } }) => Promise<void>) | null;
        completeShippingMethodSelection: ReturnType<typeof vi.fn>;
      } | null = null;

      class MockApplePaySession {
        static STATUS_SUCCESS = 0;
        static STATUS_FAILURE = 1;
        static canMakePayments(): boolean {
          return true;
        }
        static supportsVersion(): boolean {
          return true;
        }
        onvalidatemerchant = null;
        onshippingcontactselected = null;
        onshippingmethodselected: ((event: { shippingMethod: { identifier: string } }) => Promise<void>) | null = null;
        onpaymentauthorized = null;
        oncancel = null;
        completeShippingMethodSelection = vi.fn();
        begin(): void {
          lastSession = this;
        }
      }

      vi.stubGlobal("ApplePaySession", MockApplePaySession);

      const method: ExpressCheckoutMethodDto = {
        providerAlias: "worldpay",
        methodAlias: "applepay",
        displayName: "Apple Pay",
        methodType: "ApplePay",
        sdkConfig: { appleMerchantId: "merchant.test" },
      };
      const config: ExpressCheckoutConfigDto = {
        methods: [method],
        amount: 42.5,
        subTotal: 42.5,
        shipping: 5,
        tax: 0,
        currency: "GBP",
        countryCode: "GB",
        decimalPlaces: 2,
      };
      const host: ExpressHostApi = {
        isProcessing: false,
        error: null,
        config,
        quoteExpressCheckout: vi.fn().mockResolvedValue({
          success: false,
          isShippable: false,
          currencyCode: "GBP",
          decimalPlaces: 2,
          subTotal: 0,
          discount: 0,
          tax: 0,
          shipping: 0,
          total: 0,
          totalMinorUnits: 0,
          selectedShippingOptions: {},
          shippingOptions: [],
        }),
        processExpressCheckout: vi.fn(),
      };

      const container = document.createElement("div");
      document.body.appendChild(container);
      await worldpayExpressAdapter.render(container, method, config, host);
      const btn = container.querySelector("apple-pay-button");
      btn?.dispatchEvent(new MouseEvent("click"));

      expect(lastSession).not.toBeNull();
      await lastSession!.onshippingmethodselected?.({ shippingMethod: { identifier: "so:invalid" } });
      expect(lastSession!.completeShippingMethodSelection).toHaveBeenCalledWith(
        expect.objectContaining({
          status: MockApplePaySession.STATUS_FAILURE,
          newTotal: expect.objectContaining({ amount: "42.50" }),
        }),
      );
    });
  });
});
