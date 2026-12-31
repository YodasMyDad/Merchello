import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient, type InitializeCheckoutResponse } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { AddressDto, CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";
import { findMatchingSavedAddressId } from "./utils/saved-addresses.js";

function createPayload(overrides: Partial<CheckoutStateDto> = {}): CheckoutInitialPayload {
  const baseState: CheckoutStateDto = {
    stateVersion: "v1",
    basket: {
      id: "basket-1",
      lineItems: [
        {
          id: "li-1",
          sku: "TEE-BLK-M",
          name: "Black / M",
          productRootName: "Classic Tee",
          selectedOptions: [
            { optionName: "Color", valueName: "Black" },
            { optionName: "Size", valueName: "M" },
          ],
          quantity: 2,
          unitPrice: 20,
          lineTotal: 40,
          formattedUnitPrice: "$20.00",
          formattedLineTotal: "$40.00",
          displayUnitPrice: 20,
          displayLineTotal: 40,
          formattedDisplayUnitPrice: "$20.00",
          formattedDisplayLineTotal: "$40.00",
          displayUnitPriceWithAddons: 20,
          displayLineTotalWithAddons: 40,
          formattedDisplayUnitPriceWithAddons: "$20.00",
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
      shipping: 5,
      total: 45,
      isTaxEstimated: false,
      formattedSubTotal: "$40.00",
      formattedDiscount: "$0.00",
      formattedAdjustedSubTotal: "$40.00",
      formattedTax: "$0.00",
      formattedShipping: "$5.00",
      formattedTotal: "$45.00",
      currency: "USD",
      currencySymbol: "$",
      displaySubTotal: 40,
      displayDiscount: 0,
      displayTax: 0,
      displayShipping: 5,
      displayTotal: 45,
      formattedDisplaySubTotal: "$40.00",
      formattedDisplayDiscount: "$0.00",
      formattedDisplayTax: "$0.00",
      formattedDisplayShipping: "$5.00",
      formattedDisplayTotal: "$45.00",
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
    shippingGroups: [
      {
        groupId: "group-1",
        groupName: "Main Warehouse",
        lineItems: [
          {
            id: "li-1",
            sku: "TEE-BLK-M",
            name: "Classic Tee",
            productRootName: "Classic Tee",
            selectedOptions: [],
            quantity: 2,
            amount: 40,
            formattedAmount: "$40.00",
          },
        ],
        shippingOptions: [
          {
            id: "opt-1",
            name: "Standard Shipping",
            daysFrom: 3,
            daysTo: 5,
            isNextDay: false,
            cost: 5,
            formattedCost: "$5.00",
            deliveryDescription: "3-5 business days",
            selectionKey: "so:opt-1",
            isFallbackRate: false,
            allowsDeliveryDateSelection: true,
            minDeliveryDays: 2,
            maxDeliveryDays: 14,
            allowedDaysOfWeek: null,
            isDeliveryDateGuaranteed: true,
          },
          {
            id: "opt-2",
            name: "Express Shipping",
            daysFrom: 1,
            daysTo: 1,
            isNextDay: true,
            cost: 15,
            formattedCost: "$15.00",
            deliveryDescription: "Next business day",
            selectionKey: "so:opt-2",
            isFallbackRate: false,
            allowsDeliveryDateSelection: false,
            isDeliveryDateGuaranteed: false,
          },
        ],
        selectedShippingOptionId: "so:opt-1",
        hasFallbackRates: false,
      },
    ],
    selectedShippingOptions: { "group-1": "so:opt-1" },
    selectedDeliveryDates: {},
    shippingSameAsBilling: true,
    email: "shopper@example.com",
    acceptsMarketing: false,
    currentStep: "Information",
    hasDigitalProducts: false,
    requiresShipping: true,
    isDigitalOnly: false,
    isLoggedIn: false,
    hasActiveCodeDiscounts: true,
    billingPhoneRequired: false,
    isSimpleMode: false,
    defaultCountryCode: "US",
    defaultRegionCode: "CA",
    currencyDecimalPlaces: 2,
    paymentMethods: [
      {
        providerAlias: "stripe",
        methodAlias: "cards",
        displayName: "Credit Card",
        integrationType: IntegrationType.HostedFields,
        supportsVaulting: true,
        isExpressCheckout: false,
        sortOrder: 1,
        showInCheckout: true,
      },
      {
        providerAlias: "manual",
        methodAlias: "purchaseorder",
        displayName: "Purchase Order",
        integrationType: IntegrationType.DirectForm,
        supportsVaulting: false,
        isExpressCheckout: false,
        sortOrder: 2,
        showInCheckout: true,
      },
    ],
    savedPaymentMethods: [],
    canSavePaymentMethods: true,
    upsells: { inline: [], interstitial: [], orderBump: [] },
    ...overrides,
  };

  return {
    state: baseState,
    shippingCountries: [
      { code: "US", name: "United States" },
      { code: "GB", name: "United Kingdom" },
    ],
    billingCountries: [
      { code: "US", name: "United States" },
      { code: "GB", name: "United Kingdom" },
    ],
    orderTerms: {
      showCheckbox: true,
      checkboxText: "I agree to the {terms:Terms & Conditions} and {privacy:Privacy Policy}",
      checkboxRequired: true,
    },
    storeName: "Merchello Store",
  };
}

describe("CheckoutEngine", () => {
  let api: CheckoutApiClient;
  let engines: CheckoutEngine[];

  const createEngine = (
    payload: CheckoutInitialPayload = createPayload(),
    client: CheckoutApiClient = api,
    host: PaymentHost = new PaymentHost(),
  ): CheckoutEngine => {
    const engine = new CheckoutEngine(payload, client, host);
    engines.push(engine);
    return engine;
  };

  beforeEach(() => {
    api = new CheckoutApiClient();
    engines = [];
  });

  afterEach(() => {
    for (const engine of engines) {
      engine.dispose();
    }
    engines = [];
    vi.restoreAllMocks();
  });

  it("mirrors Delivery-first shipping address to billingAddress when billingSameAsShipping is true", async () => {
    const saveAddressesSpy = vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      invoiceId: "inv-1",
      providerAlias: "stripe",
      methodAlias: "cards",
      integrationType: IntegrationType.Redirect,
      redirectUrl: "/checkout/confirmation/inv-1",
    });

    const host = new PaymentHost();
    const engine = createEngine(createPayload(), api, host);

    engine.updateAddressField("shipping", "name", "Jane Doe");
    engine.updateAddressField("shipping", "addressOne", "123 Main St");
    engine.updateAddressField("shipping", "townCity", "Los Angeles");
    engine.updateAddressField("shipping", "postalCode", "90001");
    engine.setAcceptedTerms(true);

    // Prevent window navigation error in jsdom
    const assignSpy = vi.spyOn(window, "location", "get").mockReturnValue({
      ...window.location,
      origin: "https://shop.example.com",
      assign: vi.fn(),
    } as unknown as Location);

    await engine.submitOrder();

    expect(saveAddressesSpy).toHaveBeenCalledOnce();
    const sent = saveAddressesSpy.mock.calls[0][0];
    expect(sent.shippingSameAsBilling).toBe(true);
    expect(sent.shippingAddress.addressOne).toBe("123 Main St");
    expect(sent.billingAddress.addressOne).toBe("123 Main St");
    assignSpy.mockRestore();
  });

  it("never overlaps shipping re-quotes, skips superseded ones, and ignores a stale response", async () => {
    const flush = async (): Promise<void> => {
      for (let i = 0; i < 8; i++) {
        await Promise.resolve();
      }
    };
    let resolveFirst!: (val: InitializeCheckoutResponse) => void;
    let resolveSecond!: (val: InitializeCheckoutResponse) => void;

    const initSpy = vi.spyOn(api, "initialize").mockImplementation((payload) => {
      if (payload.countryCode === "GB") {
        return new Promise<InitializeCheckoutResponse>((res) => {
          resolveFirst = res;
        });
      }
      return new Promise<InitializeCheckoutResponse>((res) => {
        resolveSecond = res;
      });
    });
    vi.spyOn(api, "getRegions").mockResolvedValue([]);

    const engine = createEngine(createPayload(), api, new PaymentHost());
    engine.updateAddressField("shipping", "countryCode", "GB");
    await flush();
    expect(initSpy).toHaveBeenCalledTimes(1);

    // FR is superseded before it is ever sent; US has to wait for the in-flight GB request, because two
    // writes to the same basket must never overlap.
    engine.updateAddressField("shipping", "countryCode", "FR");
    engine.updateAddressField("shipping", "countryCode", "US");
    await flush();
    expect(initSpy).toHaveBeenCalledTimes(1);

    // Stale GB response arrives with $99 shipping: MUST be ignored
    resolveFirst({
      success: true,
      basket: { ...engine.state.basket, displayShipping: 99, displayTotal: 139 },
      shippingGroups: engine.state.shippingGroups,
    });
    await flush();
    expect(engine.state.basket.displayShipping).not.toBe(99);
    expect(initSpy.mock.calls.map(([payload]) => payload.countryCode)).toEqual(["GB", "US"]);

    resolveSecond({
      success: true,
      basket: { ...engine.state.basket, displayShipping: 12, displayTotal: 52 },
      shippingGroups: engine.state.shippingGroups,
    });
    await flush();
    expect(engine.state.basket.displayShipping).toBe(12);
    expect(initSpy).toHaveBeenCalledTimes(2);
  });

  it("re-reads the totals when a digital-only order's billing (tax) address moves", async () => {
    const captureAddressSpy = vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true });
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    const engine = createEngine(
      createPayload({ requiresShipping: false, isDigitalOnly: true, hasDigitalProducts: true, shippingGroups: [] }),
      api,
      new PaymentHost(),
    );
    const refreshSpy = vi.spyOn(engine, "refreshStateFromServer").mockResolvedValue();

    // A name edit is not a tax input: saved, but no re-read
    engine.updateAddressField("billing", "name", "Dana Digital");
    engine.updateAddressField("billing", "addressOne", "1 Download Way");
    await engine.captureCurrentAddresses();
    expect(captureAddressSpy).toHaveBeenCalledTimes(1);
    expect(refreshSpy).not.toHaveBeenCalled();

    // Country is: the change is saved straight away and the totals are re-read once
    engine.updateAddressField("billing", "countryCode", "GB");
    await engine.captureCurrentAddresses();
    for (let i = 0; i < 8; i++) {
      await Promise.resolve();
    }
    expect(captureAddressSpy).toHaveBeenCalledTimes(2);
    expect(refreshSpy).toHaveBeenCalledTimes(1);
  });

  it("creates the account first, then loads the card form, on an account-required order", async () => {
    const digital = createPayload({
      requiresShipping: false,
      isDigitalOnly: true,
      hasDigitalProducts: true,
      shippingGroups: [],
      isLoggedIn: false,
      memberEmail: null,
      savedPaymentMethods: [],
      email: "",
    });
    const initiateSpy = vi.spyOn(api, "initiatePayment");
    const saveAddressesSpy = vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true });
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    const engine = createEngine(digital, api, new PaymentHost());
    const card = engine.state.paymentMethods.find((m) => m.integrationType === IntegrationType.HostedFields);
    expect(card).toBeDefined();
    await engine.selectPaymentMethod(card!);

    // Nobody is signed in: the form must not even try to load (the server would refuse it)
    expect(engine.needsAccountBeforePayment).toBe(true);
    expect(engine.isPaymentFormWaitingForAccount).toBe(true);
    expect(engine.canInitializePaymentForm(card!)).toBe(false);
    expect(initiateSpy).not.toHaveBeenCalled();

    // Pressing Pay with nothing filled in reports the fields, and never reaches the server
    await engine.submitOrder();
    expect(Object.keys(engine.state.errors)).toEqual(expect.arrayContaining(["email", "password"]));
    expect(engine.state.errors.acceptedTerms).toBeUndefined();
    expect(saveAddressesSpy).not.toHaveBeenCalled();

    const internals = engine as unknown as { _patch(patch: Record<string, unknown>): void };
    internals._patch({
      email: "new.customer@example.com",
      newAccountPassword: "Str0ng-Passw0rd!x",
      isPasswordValid: true,
      billingAddress: {
        ...engine.state.billingAddress,
        name: "Dana Digital",
        addressOne: "1 Download Way",
        townCity: "London",
        postalCode: "SW1A 1AA",
        countryCode: "GB",
        country: "United Kingdom",
        phone: "07123456789",
      },
    });
    const initSpy = vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    vi.spyOn(engine, "refreshStateFromServer").mockImplementation(async () => {
      internals._patch({ isLoggedIn: true, memberEmail: "new.customer@example.com" });
    });

    await engine.submitOrder();

    expect(saveAddressesSpy).toHaveBeenCalledTimes(1);
    expect(saveAddressesSpy.mock.calls[0][0]).toEqual(expect.objectContaining({ password: "Str0ng-Passw0rd!x" }));
    expect(engine.state.isLoggedIn).toBe(true);
    expect(engine.state.paymentError).toBeNull();
    expect(engine.state.phase).not.toBe("submitting");
    expect(initSpy).toHaveBeenCalledTimes(1);
    expect(engine.isPaymentFormWaitingForAccount).toBe(false);
  });

  it("rebuilds the hosted-field session when 'save payment method' changes, because providers only take it at creation", async () => {
    const engine = createEngine(createPayload({ savedPaymentMethods: [] }), api, new PaymentHost());
    const card = engine.state.paymentMethods.find((m) => m.integrationType === IntegrationType.HostedFields);
    expect(card).toBeDefined();
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    await engine.selectPaymentMethod(card!);

    const internals = engine as unknown as {
      _patch(patch: Record<string, unknown>): void;
      _invalidatePaymentSessionAndScheduleReinit(forceReinit?: boolean): void;
    };
    const reinitSpy = vi.spyOn(internals, "_invalidatePaymentSessionAndScheduleReinit").mockImplementation(() => undefined);

    // No session yet (form not loaded): the choice is simply remembered for when it is created
    internals._patch({ paymentSession: null });
    engine.setSavePaymentMethod(true);
    expect(engine.state.savePaymentMethod).toBe(true);
    expect(reinitSpy).not.toHaveBeenCalled();

    internals._patch({
      paymentSession: {
        success: true,
        providerAlias: card!.providerAlias,
        methodAlias: card!.methodAlias,
        integrationType: IntegrationType.HostedFields,
      },
    });
    engine.setSavePaymentMethod(false);
    expect(engine.state.setAsDefaultMethod).toBe(false);
    expect(reinitSpy).toHaveBeenCalledTimes(1);
  });

  it("changes 'save payment method' on the live session when the adapter can refresh it, and only reloads the form as a fallback", async () => {
    const flush = async (): Promise<void> => {
      for (let i = 0; i < 12; i++) {
        await Promise.resolve();
      }
    };
    const host = new PaymentHost();
    const engine = createEngine(createPayload({ savedPaymentMethods: [] }), api, host);
    const card = engine.state.paymentMethods.find((m) => m.integrationType === IntegrationType.HostedFields);
    expect(card).toBeDefined();
    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    await engine.selectPaymentMethod(card!);

    const internals = engine as unknown as {
      _patch(patch: Record<string, unknown>): void;
      _invalidatePaymentSessionAndScheduleReinit(forceReinit?: boolean): void;
    };
    const reinitSpy = vi.spyOn(internals, "_invalidatePaymentSessionAndScheduleReinit").mockImplementation(() => undefined);
    const announceSpy = vi.spyOn(engine, "announce");
    const refreshSession = vi.fn().mockResolvedValue(undefined);
    host.currentAdapter = { render: vi.fn(), submit: vi.fn(), refreshSession };
    const session = {
      success: true,
      sessionId: "pi_live_1",
      providerAlias: card!.providerAlias,
      methodAlias: card!.methodAlias,
      integrationType: IntegrationType.HostedFields,
    };
    internals._patch({ paymentSession: session });

    const updateSpy = vi.spyOn(api, "updatePaymentSessionVault").mockResolvedValue({ success: true, savePaymentMethod: true });

    // Ticked after the card was typed: the session is updated where it is and the form is only refreshed.
    engine.setSavePaymentMethod(true);
    await flush();
    expect(updateSpy).toHaveBeenCalledTimes(1);
    expect(updateSpy).toHaveBeenLastCalledWith({
      providerAlias: card!.providerAlias,
      methodAlias: card!.methodAlias,
      sessionId: "pi_live_1",
      savePaymentMethod: true,
    });
    expect(refreshSession).toHaveBeenCalledTimes(1);
    expect(reinitSpy).not.toHaveBeenCalled();
    expect(announceSpy).not.toHaveBeenCalled();
    expect(engine.state.paymentSession).toBe(session);

    // A quick tick / untick: each request carries the choice as it stands when it runs.
    engine.setSavePaymentMethod(false);
    engine.setSavePaymentMethod(true);
    await flush();
    expect(updateSpy).toHaveBeenCalledTimes(3);
    expect(updateSpy.mock.calls[1][0].savePaymentMethod).toBe(true);
    expect(updateSpy.mock.calls[2][0].savePaymentMethod).toBe(true);
    expect(reinitSpy).not.toHaveBeenCalled();

    // The provider refuses (e.g. the session can no longer be changed): a fresh session, as before.
    updateSpy.mockResolvedValueOnce({ success: false, errorMessage: "Payment session can no longer be changed." });
    engine.setSavePaymentMethod(false);
    await flush();
    expect(reinitSpy).toHaveBeenCalledTimes(1);
    expect(announceSpy).toHaveBeenCalledTimes(1);

    // The form itself could not pick the change up: same fallback.
    refreshSession.mockRejectedValueOnce(new Error("fetchUpdates failed"));
    engine.setSavePaymentMethod(true);
    await flush();
    expect(reinitSpy).toHaveBeenCalledTimes(2);

    // A provider SDK that never answers must not hold the write queue (and a Pay press) forever.
    vi.useFakeTimers();
    try {
      refreshSession.mockReturnValueOnce(new Promise<void>(() => undefined));
      engine.setSavePaymentMethod(false);
      await flush();
      expect(reinitSpy).toHaveBeenCalledTimes(2);
      await vi.advanceTimersByTimeAsync(10000);
      await flush();
      expect(reinitSpy).toHaveBeenCalledTimes(3);
    } finally {
      vi.useRealTimers();
    }

    // A session replaced while the request waited in the queue is left alone: it was built with the choice.
    updateSpy.mockClear();
    engine.setSavePaymentMethod(false);
    internals._patch({ paymentSession: { ...session, sessionId: "pi_live_2" } });
    await flush();
    expect(updateSpy).not.toHaveBeenCalled();
    expect(reinitSpy).toHaveBeenCalledTimes(3);

    // Adapters that cannot refresh keep the reload path and never call the endpoint.
    host.currentAdapter = { render: vi.fn(), submit: vi.fn() };
    engine.setSavePaymentMethod(true);
    await flush();
    expect(updateSpy).not.toHaveBeenCalled();
    expect(reinitSpy).toHaveBeenCalledTimes(4);
  });

  it("sends basket writes one at a time and collapses a burst of address blurs into one save", async () => {
    const flush = async (): Promise<void> => {
      for (let i = 0; i < 8; i++) {
        await Promise.resolve();
      }
    };
    let releaseEmail!: () => void;
    const order: string[] = [];
    vi.spyOn(api, "captureEmail").mockImplementation(
      () =>
        new Promise((resolve) => {
          order.push("email:start");
          releaseEmail = () => {
            order.push("email:end");
            resolve({ success: true });
          };
        }),
    );
    const captureAddressSpy = vi.spyOn(api, "captureAddress").mockImplementation(async () => {
      order.push("address");
      return { success: true };
    });
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: false,
      integrationType: IntegrationType.DirectForm,
      errorMessage: "n/a",
    });

    const engine = createEngine(createPayload({ email: "" }), api, new PaymentHost());
    engine.setEmail("queue@example.com");
    const emailBlur = engine.onEmailBlur();
    await flush();
    expect(order).toEqual(["email:start"]);

    // Three field blurs while the email save is still in flight
    engine.updateAddressField("shipping", "name", "Quinn Queue");
    void engine.captureCurrentAddresses();
    engine.updateAddressField("shipping", "addressOne", "1 Queue Street");
    void engine.captureCurrentAddresses();
    engine.updateAddressField("shipping", "townCity", "Leeds");
    void engine.captureCurrentAddresses();
    await flush();
    expect(captureAddressSpy).not.toHaveBeenCalled();

    releaseEmail();
    await emailBlur;
    await flush();
    expect(order).toEqual(["email:start", "email:end", "address"]);
    expect(captureAddressSpy).toHaveBeenCalledTimes(1);
    expect(captureAddressSpy).toHaveBeenCalledWith(
      expect.objectContaining({
        shippingAddress: expect.objectContaining({ name: "Quinn Queue", addressOne: "1 Queue Street", townCity: "Leeds" }),
      }),
    );
  });

  it("persists delivery date selections and rejects dates before minDeliveryDays", async () => {
    const saveShippingSpy = vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });
    const engine = createEngine(createPayload(), api, new PaymentHost());

    // Yesterday should fail validation
    await engine.selectDeliveryDate("group-1", "2020-01-01");
    expect(engine.state.errors["deliveryDate.group-1"]).toBeTruthy();
    expect(saveShippingSpy).not.toHaveBeenCalled();

    // Valid future date (+5 days)
    const future = new Date();
    future.setDate(future.getDate() + 5);
    const iso = `${future.getFullYear()}-${String(future.getMonth() + 1).padStart(2, "0")}-${String(future.getDate()).padStart(2, "0")}`;

    await engine.selectDeliveryDate("group-1", iso);
    expect(engine.state.errors["deliveryDate.group-1"]).toBeUndefined();
    expect(engine.state.deliveryDates["group-1"]).toBe(iso);
    expect(saveShippingSpy).toHaveBeenCalledWith(
      expect.objectContaining({
        deliveryDates: { "group-1": iso },
      }),
    );
  });

  it("enforces account password for guest digital-only baskets and skips shipping validation", () => {
    const payload = createPayload({
      hasDigitalProducts: true,
      requiresShipping: false,
      isDigitalOnly: true,
      isLoggedIn: false,
      shippingGroups: [],
      selectedShippingOptions: {},
    });
    const engine = createEngine(payload, api, new PaymentHost());

    engine.updateAddressField("billing", "name", "Alex Digital");
    engine.updateAddressField("billing", "addressOne", "10 Cloud Way");
    engine.updateAddressField("billing", "townCity", "Austin");
    engine.updateAddressField("billing", "postalCode", "78701");
    engine.setAcceptedTerms(true);

    // Missing password -> blocked
    expect(engine.allShippingSelected).toBe(true);
    expect(engine.canSubmit).toBe(false);
    expect(engine.validateForSubmit()).toBe(false);
    expect(engine.state.errors.password).toBeTruthy();
  });

  it("prevents removing automatic discounts while allowing manual discount removal", async () => {
    const removeSpy = vi.spyOn(api, "removeDiscount").mockResolvedValue({ success: true });
    const payload = createPayload();
    payload.state.basket.appliedDiscounts = [
      { id: "disc-auto", name: "Summer Auto 10%", code: null, amount: 4, formattedAmount: "$4.00", isAutomatic: true },
      { id: "disc-code", name: "SAVE10", code: "SAVE10", amount: 4, formattedAmount: "$4.00", isAutomatic: false },
    ];

    const engine = createEngine(payload, api, new PaymentHost());
    await engine.removeDiscount("disc-auto");
    expect(removeSpy).not.toHaveBeenCalled();

    await engine.removeDiscount("disc-code");
    expect(removeSpy).toHaveBeenCalledWith("disc-code");
  });

  it("checks credit status for purchaseorder methodAlias and uses fresh idempotency keys on saved payment retry", async () => {
    const creditSpy = vi.spyOn(api, "checkCreditStatus").mockResolvedValue({
      hasCreditLimit: true,
      creditLimitExceeded: true,
    });
    const payload = createPayload({
      isLoggedIn: true,
      memberEmail: "b2b@example.com",
      email: "b2b@example.com",
      savedPaymentMethods: [
        {
          id: "saved-1",
          providerAlias: "stripe",
          methodType: 0,
          cardBrand: "Visa",
          last4: "4242",
          expiryFormatted: "12/29",
          isExpired: false,
          displayLabel: "Visa ending in 4242",
          isDefault: true,
        },
      ],
    });

    const engine = createEngine(payload, api, new PaymentHost());

    // Select purchaseorder -> credit check runs
    const poMethod = engine.state.paymentMethods.find((m) => m.methodAlias === "purchaseorder")!;
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      invoiceId: "inv-po",
      providerAlias: "manual",
      methodAlias: "purchaseorder",
      integrationType: IntegrationType.DirectForm,
      formFields: [],
    });
    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    await engine.selectPaymentMethod(poMethod);
    expect(creditSpy).toHaveBeenCalledWith("b2b@example.com");
    expect(engine.state.isCreditLimitExceeded).toBe(true);

    // Switch back to saved payment method and retry after decline -> fresh idempotency key each attempt
    await engine.selectSavedPaymentMethod("saved-1");
    engine.updateAddressField("shipping", "name", "B2B Buyer");
    engine.updateAddressField("shipping", "addressOne", "500 Corp Blvd");
    engine.updateAddressField("shipping", "townCity", "New York");
    engine.updateAddressField("shipping", "postalCode", "10001");
    engine.setAcceptedTerms(true);

    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });
    // Pay is pressed straight after typing the postcode, so delivery is quoted as part of the submission
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: createPayload().state.basket,
      shippingGroups: createPayload().state.shippingGroups,
    });
    const initiatePaySpy = vi.spyOn(api, "initiatePayment").mockClear();

    const seenKeys: string[] = [];
    const seenInvoiceIds: Array<string | null | undefined> = [];
    vi.spyOn(api, "processSavedPayment").mockImplementation(async (req) => {
      seenKeys.push(req.idempotencyKey);
      seenInvoiceIds.push(req.invoiceId);
      return { success: false, invoiceId: "inv-saved-1", errorMessage: "Card declined" };
    });

    await engine.submitOrder();
    await engine.submitOrder();

    // Saved payment submits directly without calling initiatePayment(methodAlias: null)
    expect(initiatePaySpy).not.toHaveBeenCalled();
    expect(seenKeys.length).toBe(2);
    expect(seenKeys[0]).not.toBe(seenKeys[1]);
    // First attempt lets server create invoice; retry reuses returned invoiceId
    expect(seenInvoiceIds[0]).toBeUndefined();
    expect(seenInvoiceIds[1]).toBe("inv-saved-1");
  });

  it("sanitizes malicious HTML when opening the terms modal", async () => {
    vi.spyOn(api, "getTermsContent").mockResolvedValue({
      success: true,
      html: '<h2>Terms</h2><script>window.__xss=1</script><p onclick="alert(1)">Safe text</p>',
    });
    const engine = createEngine(createPayload(), api, new PaymentHost());
    await engine.openTermsModal("terms");

    expect(engine.state.isTermsModalOpen).toBe(true);
    expect(engine.state.termsModalHtml).toContain("<h2>Terms</h2>");
    expect(engine.state.termsModalHtml).toContain("Safe text");
    expect(engine.state.termsModalHtml).not.toContain("<script");
    expect(engine.state.termsModalHtml).not.toContain("onclick");
  });

  it("initializes DirectForm immediately without email or address and preserves it across shipping changes", async () => {
    const payload = createPayload({
      email: "",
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
    });
    const initPaySpy = vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      providerAlias: "manual",
      methodAlias: "purchaseorder",
      integrationType: IntegrationType.DirectForm,
      formFields: [
        {
          key: "poNumber",
          label: "Purchase Order Number",
          fieldType: "text",
          isRequired: true,
        },
      ],
    });
    const captureEmailSpy = vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveShipping").mockResolvedValue({
      success: true,
      basket: { ...payload.state.basket, displayShipping: 15, displayTotal: 55 },
    });

    const container = document.createElement("div");
    container.id = "direct-form-container";
    document.body.appendChild(container);

    const engine = createEngine(payload, api, new PaymentHost());
    expect(engine.canInitializePaymentForm()).toBe(true);
    await engine.initializeSelectedPaymentForm();

    expect(initPaySpy).toHaveBeenCalledOnce();
    expect(captureEmailSpy).not.toHaveBeenCalled();
    expect(engine.state.paymentSession?.methodAlias).toBe("purchaseorder");
    expect(document.getElementById("poNumber")).not.toBeNull();

    // Switching shipping option must NOT wipe the DirectForm paymentSession
    const expressOpt = engine.state.shippingGroups[0].shippingOptions[1];
    await engine.selectShippingOption("group-1", expressOpt);
    expect(engine.state.paymentSession?.methodAlias).toBe("purchaseorder");

    container.remove();
  });

  it("gates invoice-backed DirectForm on contact/address details and tears down + re-initializes on shipping change", async () => {
    vi.useFakeTimers();
    try {
      const payload = createPayload({
        email: "",
        paymentMethods: [
          {
            providerAlias: "quoted-direct",
            methodAlias: "quoted-direct",
            displayName: "Quoted Direct Form",
            integrationType: IntegrationType.DirectForm,
            requiresInvoiceBeforeSession: true,
            supportsVaulting: false,
            isExpressCheckout: false,
            sortOrder: 1,
            showInCheckout: true,
          },
        ],
      });

      const captureEmailSpy = vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
      const captureAddressSpy = vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true });
      const initPaySpy = vi
        .spyOn(api, "initiatePayment")
        .mockResolvedValueOnce({
          success: true,
          invoiceId: "inv-quote-1",
          providerAlias: "quoted-direct",
          methodAlias: "quoted-direct",
          integrationType: IntegrationType.DirectForm,
          formFields: [
            {
              key: "txHash",
              label: "Transaction Hash",
              description: "Send 10.00 for inv-quote-1",
              fieldType: "text",
              isRequired: true,
            },
          ],
        })
        .mockResolvedValueOnce({
          success: true,
          invoiceId: "inv-quote-2",
          providerAlias: "quoted-direct",
          methodAlias: "quoted-direct",
          integrationType: IntegrationType.DirectForm,
          formFields: [
            {
              key: "txHash",
              label: "Transaction Hash",
              description: "Send 15.00 for inv-quote-2",
              fieldType: "text",
              isRequired: true,
            },
          ],
        });
      vi.spyOn(api, "saveShipping").mockResolvedValue({
        success: true,
        basket: { ...payload.state.basket, displayShipping: 15, displayTotal: 55 },
      });

      const container = document.createElement("div");
      container.id = "direct-form-container";
      document.body.appendChild(container);

      const engine = createEngine(payload, api, new PaymentHost());
      // Must wait for email + address before initializing
      expect(engine.canInitializePaymentForm()).toBe(false);

      engine.setEmail("buyer@example.com");
      engine.updateAddressField("shipping", "name", "Jane Doe");
      engine.updateAddressField("shipping", "addressOne", "123 Main St");
      engine.updateAddressField("shipping", "townCity", "Los Angeles");
      engine.updateAddressField("shipping", "postalCode", "90001");
      expect(engine.canInitializePaymentForm()).toBe(true);

      const initPromise = engine.initializeSelectedPaymentForm();
      await vi.advanceTimersByTimeAsync(50);
      await initPromise;

      expect(captureEmailSpy).toHaveBeenCalledWith("buyer@example.com");
      expect(captureAddressSpy).toHaveBeenCalled();
      expect(initPaySpy).toHaveBeenCalledTimes(1);
      expect(engine.state.invoiceId).toBe("inv-quote-1");
      expect(container.textContent).toContain("Send 10.00 for inv-quote-1");

      // Changing shipping MUST immediately invalidate + tear down stale quote DOM, then re-initialize
      const expressOpt = engine.state.shippingGroups[0].shippingOptions[1];
      await engine.selectShippingOption("group-1", expressOpt);
      expect(engine.state.paymentSession).toBeNull();
      expect(engine.state.invoiceId).toBeNull();
      expect(container.textContent).not.toContain("Send 10.00 for inv-quote-1");

      await vi.advanceTimersByTimeAsync(350);
      expect(initPaySpy).toHaveBeenCalledTimes(2);
      expect(engine.state.invoiceId).toBe("inv-quote-2");
      expect(container.textContent).toContain("Send 15.00 for inv-quote-2");

      container.remove();
    } finally {
      vi.useRealTimers();
    }
  });

  it("does not prematurely call initiatePayment for HostedFields on email blur when delivery address is blank", async () => {
    const payload = createPayload({ email: "" });
    const captureEmailSpy = vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    const initPaySpy = vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      invoiceId: "inv-hf",
      providerAlias: "stripe",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
    });

    const engine = createEngine(payload, api, new PaymentHost());
    engine.setEmail("buyer@example.com");
    await engine.onEmailBlur();

    expect(captureEmailSpy).toHaveBeenCalledWith("buyer@example.com");
    expect(initPaySpy).not.toHaveBeenCalled();
    expect(engine.canInitializePaymentForm()).toBe(false);

    // Completing delivery address enables HostedFields initialization
    engine.updateAddressField("shipping", "name", "Jane Doe");
    engine.updateAddressField("shipping", "addressOne", "123 Main St");
    engine.updateAddressField("shipping", "townCity", "Los Angeles");
    engine.updateAddressField("shipping", "postalCode", "90001");
    expect(engine.canInitializePaymentForm()).toBe(true);
  });

  it("surfaces specific 422 response.errors details on shipping errors and refreshes upsells on country switch", async () => {
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "saveShipping").mockResolvedValue({
      success: false,
      message: "Unable to validate shipping options.",
      errors: {
        error0: "UK Exclusive Vintage Tee: Not available for shipping to United States",
      },
    });
    const getStateSpy = vi.spyOn(api, "getState").mockResolvedValue({
      ...createPayload().state,
      upsells: {
        inline: [
          {
            upsellRuleId: "rule-1",
            heading: "Complete Your Order",
            message: null,
            checkoutMode: 0,
            defaultChecked: false,
            products: [],
          },
        ],
        interstitial: [],
        orderBump: [],
      },
    });
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: { ...createPayload().state.basket, displayCurrencyCode: "GBP", displayCurrencySymbol: "£" },
      shippingGroups: createPayload().state.shippingGroups,
    });

    const engine = createEngine(createPayload(), api, new PaymentHost());
    await engine.selectShippingOption("group-1", engine.state.shippingGroups[0].shippingOptions[1]);
    expect(engine.state.shippingError).toBe(
      "UK Exclusive Vintage Tee: Not available for shipping to United States",
    );

    engine.updateAddressField("shipping", "countryCode", "GB");
    await vi.waitFor(() => {
      expect(getStateSpy).toHaveBeenCalledWith(
        expect.objectContaining({
          countryCode: "GB",
          includePaymentOptions: true,
          includeUpsells: true,
        }),
        expect.anything(),
      );
    });
    expect(engine.state.upsells.inline).toHaveLength(1);
  });

  it("places payment-stage failures only in paymentError and suppresses duplicate errors on DirectForm field validation", async () => {
    // Pay is pressed straight after typing the postcode, so delivery is quoted as part of the submission
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: createPayload().state.basket,
      shippingGroups: createPayload().state.shippingGroups,
    });
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "saveShipping").mockResolvedValue({ success: true });
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      providerAlias: "manual",
      methodAlias: "purchaseorder",
      integrationType: IntegrationType.DirectForm,
      formFields: [
        {
          key: "poNumberTest",
          label: "Purchase Order Number",
          fieldType: "text",
          isRequired: true,
        },
      ],
    });

    const container = document.createElement("div");
    container.id = "direct-form-container";
    document.body.appendChild(container);

    const payload = createPayload({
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
    });
    const engine = createEngine(payload, api, new PaymentHost());
    engine.updateAddressField("shipping", "name", "Jane Doe");
    engine.updateAddressField("shipping", "addressOne", "123 Main St");
    engine.updateAddressField("shipping", "townCity", "Los Angeles");
    engine.updateAddressField("shipping", "postalCode", "90001");
    engine.setAcceptedTerms(true);

    // Submit with blank PO Number -> inline field error only (no generalError or paymentError duplication)
    await engine.submitOrder();
    expect(engine.state.generalError).toBe("");
    expect(engine.state.paymentError).toBeNull();
    expect(document.getElementById("poNumberTest")?.getAttribute("aria-invalid")).toBe("true");

    // Fill PO Number and simulate server payment rejection -> paymentError ONLY (generalError stays empty)
    (document.getElementById("poNumberTest") as HTMLInputElement).value = "PO-999";
    vi.spyOn(engine.paymentHost, "submitPayment").mockResolvedValue({
      success: false,
      errorMessage: "PO credit check failed",
    });

    await engine.submitOrder();
    expect(engine.state.generalError).toBe("");
    expect(engine.state.paymentError).toBe("PO credit check failed");

    container.remove();
  });

  it("clears stale region/postal/general errors and never pops interstitial upsells on country change", async () => {
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: { ...createPayload().state.basket, errors: [] },
      shippingGroups: createPayload().state.shippingGroups,
    });
    vi.spyOn(api, "getState").mockResolvedValue({
      ...createPayload().state,
      upsells: {
        inline: [],
        interstitial: [
          {
            upsellRuleId: "rule-interstitial",
            heading: "Upgrade Your Style",
            message: null,
            checkoutMode: 1,
            defaultChecked: false,
            products: [],
          },
        ],
        orderBump: [],
      },
    });

    const payload = createPayload({ defaultRegionCode: "" });
    payload.state.basket.errors = [{ message: "Unshippable to US", isShippingError: true, isStockError: false }];
    const engine = createEngine(payload, api, new PaymentHost());
    // Seed US shippingRegions so regionCode validation error triggers on blank submit
    (engine as unknown as { _state: { shippingRegions: { regionCode: string; name: string }[] } })._state.shippingRegions = [
      { regionCode: "CA", name: "California" },
    ];
    engine.validateForSubmit();
    expect(engine.state.errors["shipping.regionCode"]).toBeTruthy();
    expect(engine.state.errors["shipping.postalCode"]).toBeTruthy();
    expect(engine.state.generalError).toBeTruthy();

    // Switch to GB (no regions) -> clears stale regionCode, postalCode, generalError and never opens interstitial
    engine.updateAddressField("shipping", "countryCode", "GB");
    await vi.waitFor(() => {
      expect(engine.state.isShippingLoading).toBe(false);
    });

    expect(engine.state.errors["shipping.regionCode"]).toBeUndefined();
    expect(engine.state.errors["shipping.postalCode"]).toBeUndefined();
    expect(engine.state.generalError).toBe("");
    expect(engine.showInterstitial).toBe(false);
  });

  it("defers DirectForm mounting while pre-checkout interstitial is visible and initializes cleanly after dismissal", async () => {
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    const initPaySpy = vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      providerAlias: "manual",
      methodAlias: "purchaseorder",
      integrationType: IntegrationType.DirectForm,
      formFields: [
        {
          key: "purchaseOrderNumber",
          label: "Purchase Order Number",
          fieldType: "text",
          isRequired: true,
        },
      ],
    });

    const payload = createPayload({
      email: "",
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
      upsells: {
        inline: [],
        orderBump: [],
        interstitial: [
          {
            upsellRuleId: "rule-interstitial",
            heading: "Upgrade Your Style",
            message: "Add a jacket",
            checkoutMode: 1,
            defaultChecked: false,
            products: [],
          },
        ],
      },
    });

    const engine = createEngine(payload, api, new PaymentHost());
    expect(engine.showInterstitial).toBe(true);
    expect(engine.canInitializePaymentForm()).toBe(false);

    // Bootstrapping while interstitial is displayed must NOT call initiatePayment or fail with missing container
    await engine.bootstrap();
    expect(initPaySpy).not.toHaveBeenCalled();
    expect(engine.state.paymentError).toBeNull();

    // Simulate checkout form mounting #direct-form-container when interstitial is dismissed
    const container = document.createElement("div");
    container.id = "direct-form-container";
    document.body.appendChild(container);

    engine.dismissInterstitial();
    await vi.waitFor(() => {
      expect(initPaySpy).toHaveBeenCalledOnce();
      expect(document.getElementById("purchaseOrderNumber")).not.toBeNull();
    });
    expect(engine.state.paymentError).toBeNull();

    container.remove();
  });

  it("shows discount rejection warnings instead of false green success when a code is stripped", async () => {
    const payload = createPayload();
    const engine = createEngine(payload, api, new PaymentHost());
    vi.spyOn(api, "applyDiscount").mockResolvedValue({
      success: true,
      basket: {
        ...payload.state.basket,
        appliedDiscounts: [],
      },
      warnings: ['Discount code "VIP20" cannot be combined with your existing discount.'],
    });

    engine.setDiscountCodeInput("VIP20");
    await engine.applyDiscountCode();

    expect(engine.state.discountSuccess).toBe("");
    expect(engine.state.discountError).toContain("cannot be combined");
  });

  it("toggles OrderBump on and off and invalidates active payment session on upsell mutations", async () => {
    const bumpProduct = {
      productId: "prod-bump-1",
      productRootId: "root-bump-1",
      name: "Shipping Protection",
      sku: "PROT-1",
      price: 4.99,
      formattedPrice: "$4.99",
      priceIncludesTax: false,
      taxRate: 0,
      taxAmount: 0,
      formattedTaxAmount: "$0.00",
      onSale: false,
      availableForPurchase: true,
      hasVariants: false,
    };
    const payload = createPayload({
      isDigitalOnly: true,
      requiresShipping: false,
      hasDigitalProducts: true,
      isLoggedIn: true,
      upsells: {
        inline: [],
        interstitial: [],
        orderBump: [
          {
            upsellRuleId: "rule-bump",
            heading: "Protect your order",
            checkoutMode: "OrderBump",
            defaultChecked: false,
            products: [bumpProduct],
          },
        ],
      },
    });

    const addSpy = vi.spyOn(api, "addProductToBasket").mockResolvedValue({ success: true });
    const removeSpy = vi.spyOn(api, "removeLineItemFromBasket").mockResolvedValue({ success: true });
    vi.spyOn(api, "trackUpsellEvents").mockResolvedValue();
    const stateSpy = vi.spyOn(api, "getState").mockResolvedValue({
      ...payload.state,
      basket: {
        ...payload.state.basket,
        lineItems: [
          ...payload.state.basket.lineItems,
          {
            ...payload.state.basket.lineItems[0],
            id: "li-bump-1",
            productId: "prod-bump-1",
            sku: "PROT-1",
            name: "Shipping Protection",
            productRootName: "Shipping Protection",
          },
        ],
        displayTotal: 49.99,
      },
    });

    const engine = createEngine(payload, api, new PaymentHost());
    await engine.toggleOrderBump(bumpProduct, "rule-bump", true);
    expect(addSpy).toHaveBeenCalledWith("prod-bump-1", 1);
    expect(engine.findMatchingBasketLineItem(bumpProduct)?.id).toBe("li-bump-1");

    stateSpy.mockResolvedValue({
      ...payload.state,
      basket: payload.state.basket,
    });
    await engine.toggleOrderBump(bumpProduct, "rule-bump", false);
    expect(removeSpy).toHaveBeenCalledWith("li-bump-1");
    expect(engine.findMatchingBasketLineItem(bumpProduct)).toBeNull();
  });

  it("emits coupon in checkout:begin, discount_value on coupon_applied, and checkout:coupon_removed", async () => {
    const events: Array<{ name: string; payload: Record<string, unknown> }> = [];
    const payload = createPayload();
    payload.state.basket.appliedDiscounts = [
      {
        id: "disc-1",
        name: "Save 10",
        code: "SAVE10",
        amount: 4,
        formattedAmount: "$4.00",
        isAutomatic: false,
      },
    ];

    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "removeDiscount").mockResolvedValue({
      success: true,
      basket: { ...payload.state.basket, appliedDiscounts: [] },
    });

    const engine = createEngine(payload, api, new PaymentHost());
    const unsub = window.MerchelloCheckout?.onAny((name, data) => {
      events.push({ name, payload: data });
    });

    await engine.bootstrap();
    await engine.removeDiscount("disc-1");
    unsub?.();

    const beginEvent = events.find((e) => e.name === "checkout:begin");
    expect(beginEvent?.payload.coupon).toBe("SAVE10");

    const removedEvent = events.find((e) => e.name === "checkout:coupon_removed");
    expect(removedEvent?.payload.coupon).toBe("SAVE10");
  });

  it("FE-01: resolving initializeSelectedPaymentForm mid-submit preserves phase submitting and does not tear down active adapter", async () => {
    const payload = createPayload({
      shippingAddress: {
        name: "Jane Doe",
        company: "",
        addressOne: "123 Main St",
        addressTwo: "",
        townCity: "Los Angeles",
        countyState: "California",
        regionCode: "CA",
        postalCode: "90001",
        country: "United States",
        countryCode: "US",
        email: "shopper@example.com",
        phone: "",
      },
      billingAddress: {
        name: "Jane Doe",
        company: "",
        addressOne: "123 Main St",
        addressTwo: "",
        townCity: "Los Angeles",
        countyState: "California",
        regionCode: "CA",
        postalCode: "90001",
        country: "United States",
        countryCode: "US",
        email: "shopper@example.com",
        phone: "",
      },
    });
    const host = new PaymentHost();
    const engine = createEngine(payload, api, host);
    engine.setAcceptedTerms(true);

    let resolveInitPayment!: (value: unknown) => void;
    const initPaymentPromise = new Promise((resolve) => {
      resolveInitPayment = resolve;
    });

    vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
    vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true });
    vi.spyOn(api, "initiatePayment").mockReturnValue(initPaymentPromise as ReturnType<CheckoutApiClient["initiatePayment"]>);

    let resolveSaveAddresses!: (value: unknown) => void;
    const saveAddressesPromise = new Promise((resolve) => {
      resolveSaveAddresses = resolve;
    });
    const saveAddressesSpy = vi
      .spyOn(api, "saveAddresses")
      .mockReturnValue(saveAddressesPromise as ReturnType<CheckoutApiClient["saveAddresses"]>);

    const handleFlowSpy = vi.spyOn(host, "handlePaymentFlow");
    const teardownSpy = vi.spyOn(host, "teardownCurrentAdapter");

    // 1. Start payment form initialization (pending)
    const pendingInit = engine.initializeSelectedPaymentForm();

    // 2. Submit order while init is still in-flight
    const submitPromise = engine.submitOrder();
    expect(engine.state.phase).toBe("submitting");

    // 3. Resolve payment init mid-submit
    resolveInitPayment({
      success: true,
      invoiceId: "inv-stale",
      providerAlias: "stripe",
      methodAlias: "cards",
      integrationType: IntegrationType.HostedFields,
    });
    await pendingInit;

    // 4. Phase must stay "submitting", active adapter must not be torn down / re-initialized, and duplicate submit is ignored
    expect(engine.state.phase).toBe("submitting");
    expect(handleFlowSpy).not.toHaveBeenCalled();
    expect(teardownSpy).not.toHaveBeenCalled();

    await engine.submitOrder();
    expect(saveAddressesSpy).toHaveBeenCalledTimes(1);

    // Cleanly settle submitOrder
    resolveSaveAddresses({ success: false, errorMessage: "stop" });
    await submitPromise;
  });

  it("FE-01: resolving or rejecting recalculateShipping mid-submit preserves phase submitting", async () => {
    const payload = createPayload({
      shippingAddress: {
        name: "Jane Doe",
        company: "",
        addressOne: "123 Main St",
        addressTwo: "",
        townCity: "Los Angeles",
        countyState: "California",
        regionCode: "CA",
        postalCode: "90001",
        country: "United States",
        countryCode: "US",
        email: "shopper@example.com",
        phone: "",
      },
      billingAddress: {
        name: "Jane Doe",
        company: "",
        addressOne: "123 Main St",
        addressTwo: "",
        townCity: "Los Angeles",
        countyState: "California",
        regionCode: "CA",
        postalCode: "90001",
        country: "United States",
        countryCode: "US",
        email: "shopper@example.com",
        phone: "",
      },
    });
    const engine = createEngine(payload, api, new PaymentHost());
    engine.setAcceptedTerms(true);

    let resolveShipping!: (value: InitializeCheckoutResponse) => void;
    const shippingPromise = new Promise<InitializeCheckoutResponse>((resolve) => {
      resolveShipping = resolve;
    });
    vi.spyOn(api, "initialize").mockReturnValue(shippingPromise);

    let resolveSaveAddresses!: (value: unknown) => void;
    const saveAddressesPromise = new Promise((resolve) => {
      resolveSaveAddresses = resolve;
    });
    vi.spyOn(api, "saveAddresses").mockReturnValue(saveAddressesPromise as ReturnType<CheckoutApiClient["saveAddresses"]>);

    // Start shipping recalculation, then submit order before shipping resolves
    const pendingShipping = engine.recalculateShipping();
    const submitPromise = engine.submitOrder();
    expect(engine.state.phase).toBe("submitting");

    // Resolve shipping mid-submit
    resolveShipping({
      success: true,
      shippingGroups: payload.state.shippingGroups,
      basket: payload.state.basket,
    });
    await pendingShipping;

    expect(engine.state.phase).toBe("submitting");

    resolveSaveAddresses({ success: false, errorMessage: "stop" });
    await submitPromise;
  });

  it("HTML-escapes fallback response.message in openTermsModal (FE-04)", async () => {
    const api = new CheckoutApiClient();
    const payload = createPayload();
    const engine = createEngine(payload, api, new PaymentHost());

    vi.spyOn(api, "getTermsContent").mockResolvedValue({
      success: false,
      message: "<img src=x onerror=alert(1)>",
    });

    await engine.openTermsModal("terms");

    expect(engine.state.isTermsModalOpen).toBe(true);
    expect(engine.state.isTermsLoading).toBe(false);
    expect(engine.state.termsModalHtml).toContain("&lt;img src=x onerror=alert(1)&gt;");
    expect(engine.state.termsModalHtml).not.toContain("<img");
  });

  it("debounces email capture while typing and persists marketing consent toggle", async () => {
    vi.useFakeTimers();
    try {
      const api = new CheckoutApiClient();
      const payload = createPayload({ email: "", acceptsMarketing: false });
      const engine = createEngine(payload, api, new PaymentHost());
      const captureEmailSpy = vi.spyOn(api, "captureEmail").mockResolvedValue({ success: true });
      const captureAddressSpy = vi.spyOn(api, "captureAddress").mockResolvedValue({ success: true });

      engine.setEmail("alex@example.com");
      expect(captureEmailSpy).not.toHaveBeenCalled();

      await vi.advanceTimersByTimeAsync(650);
      expect(captureEmailSpy).toHaveBeenCalledTimes(1);
      expect(captureEmailSpy).toHaveBeenCalledWith("alex@example.com");

      engine.setAcceptsMarketing(true);
      await vi.advanceTimersByTimeAsync(0);
      expect(captureAddressSpy).toHaveBeenCalledTimes(1);
      expect(captureAddressSpy).toHaveBeenCalledWith(expect.objectContaining({
        email: "alex@example.com",
        acceptsMarketing: true,
      }));
    } finally {
      vi.useRealTimers();
    }
  });

  it("exposes recovery notice and warnings from initial payload and allows dismissing notice", () => {
    const api = new CheckoutApiClient();
    const payload = createPayload({
      recoveryNotice: "Welcome back! Your saved cart has been restored.",
      recoveryWarnings: ["Some items had updated pricing."],
    });
    const engine = createEngine(payload, api, new PaymentHost());

    expect(engine.state.recoveryNotice).toBe("Welcome back! Your saved cart has been restored.");
    expect(engine.state.recoveryWarnings).toEqual(["Some items had updated pricing."]);

    engine.dismissRecoveryNotice();
    expect(engine.state.recoveryNotice).toBe("");
    expect(engine.state.recoveryWarnings).toEqual([]);
  });

  it("forwards acceptsMarketing on express checkout only when opted in or explicitly toggled", async () => {
    const api = new CheckoutApiClient();
    const processSpy = vi.spyOn(api, "processExpressCheckout").mockResolvedValue({
      success: true,
      invoiceId: "inv-express-1",
      redirectUrl: "/checkout/confirmation/inv-express-1",
    });

    // Case 1: Untouched false default -> omits acceptsMarketing so backend preserves prior preference
    const engineUntouched = createEngine(createPayload({ acceptsMarketing: false }), api, new PaymentHost());
    await (engineUntouched as unknown as {
      _processExpressCheckout: (
        providerAlias: string,
        methodAlias: string,
        paymentToken: string,
        customerData: Record<string, unknown>,
        providerData?: Record<string, unknown>,
        options?: { deferRedirect?: boolean },
      ) => Promise<unknown>;
    })._processExpressCheckout("stripe", "applepay", "tok_1", { email: "buyer@example.com" }, undefined, { deferRedirect: true });

    expect(processSpy).toHaveBeenCalledTimes(1);
    expect("acceptsMarketing" in processSpy.mock.calls[0][0]).toBe(false);

    // Case 2: Explicitly toggled true -> sends acceptsMarketing: true
    processSpy.mockClear();
    const engineOptIn = createEngine(createPayload({ acceptsMarketing: false }), api, new PaymentHost());
    engineOptIn.setAcceptsMarketing(true);
    await (engineOptIn as unknown as {
      _processExpressCheckout: (
        providerAlias: string,
        methodAlias: string,
        paymentToken: string,
        customerData: Record<string, unknown>,
        providerData?: Record<string, unknown>,
        options?: { deferRedirect?: boolean },
      ) => Promise<unknown>;
    })._processExpressCheckout("stripe", "applepay", "tok_2", { email: "buyer@example.com" }, undefined, { deferRedirect: true });

    expect(processSpy).toHaveBeenCalledTimes(1);
    expect(processSpy.mock.calls[0][0].acceptsMarketing).toBe(true);

    // Case 3: Explicitly unchecked after being opted in -> sends acceptsMarketing: false
    processSpy.mockClear();
    const engineOptOut = createEngine(createPayload({ acceptsMarketing: true }), api, new PaymentHost());
    engineOptOut.setAcceptsMarketing(false);
    await (engineOptOut as unknown as {
      _processExpressCheckout: (
        providerAlias: string,
        methodAlias: string,
        paymentToken: string,
        customerData: Record<string, unknown>,
        providerData?: Record<string, unknown>,
        options?: { deferRedirect?: boolean },
      ) => Promise<unknown>;
    })._processExpressCheckout("stripe", "applepay", "tok_3", { email: "buyer@example.com" }, undefined, { deferRedirect: true });

    expect(processSpy).toHaveBeenCalledTimes(1);
    expect(processSpy.mock.calls[0][0].acceptsMarketing).toBe(false);
  });

  it("validates an address field on blur only after the shopper has edited it", () => {
    const engine = createEngine(createPayload());

    // Tabbing through an untouched field must not raise an error
    engine.validateAddressFieldOnBlur("shipping", "townCity");
    expect(engine.state.errors["shipping.townCity"]).toBeUndefined();

    // Edited then left empty -> inline error on blur
    engine.updateAddressField("shipping", "townCity", "");
    engine.validateAddressFieldOnBlur("shipping", "townCity");
    expect(engine.state.errors["shipping.townCity"]).toBeTruthy();

    // Fixing the value and leaving the field clears it
    engine.updateAddressField("shipping", "townCity", "London");
    engine.validateAddressFieldOnBlur("shipping", "townCity");
    expect(engine.state.errors["shipping.townCity"]).toBeUndefined();
  });

  it("scopes a missing payment method error to the payment section and clears it on selection", async () => {
    const payload = createPayload();
    const method = payload.state.paymentMethods[0];
    const engine = createEngine(createPayload({ paymentMethods: [], savedPaymentMethods: [] }));

    // Nothing to choose from: the error says so instead of asking the shopper to "select" a method.
    expect(engine.validateForSubmit()).toBe(false);
    expect(engine.state.generalError).toBe("No payment methods are currently available. Please contact support.");
    expect(engine.generalErrorScope).toBe("payment");

    vi.spyOn(engine, "initializeSelectedPaymentForm").mockResolvedValue(null);
    await engine.selectPaymentMethod(method);
    expect(engine.generalErrorScope).toBe("");
  });

  it("reports DirectForm field errors in the same submit pass as contact and address errors", async () => {
    const payload = createPayload({
      email: "",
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
    });
    vi.spyOn(api, "initiatePayment").mockResolvedValue({
      success: true,
      providerAlias: "manual",
      methodAlias: "purchaseorder",
      integrationType: IntegrationType.DirectForm,
      formFields: [{ key: "poNumber", label: "Purchase Order Number", fieldType: "text", isRequired: true }],
    });
    const saveAddressesSpy = vi.spyOn(api, "saveAddresses");

    const container = document.createElement("div");
    container.id = "direct-form-container";
    document.body.appendChild(container);

    try {
      const engine = createEngine(payload, api, new PaymentHost());
      await engine.initializeSelectedPaymentForm();
      const poInput = document.getElementById("poNumber") as HTMLInputElement;
      expect(poInput).not.toBeNull();
      // Floating-label markup shared with contact / address fields
      expect(poInput.classList.contains("checkout-field-input")).toBe(true);
      expect(poInput.closest(".checkout-field")?.querySelector("label")?.textContent).toBe("Purchase Order Number");

      const announceSpy = vi.spyOn(engine, "announce");
      await engine.submitOrder();

      expect(saveAddressesSpy).not.toHaveBeenCalled();
      expect(engine.state.errors.email).toBeTruthy();
      expect(poInput.getAttribute("aria-invalid")).toBe("true");
      const errorEl = document.getElementById("poNumber-error");
      expect(errorEl?.textContent).toBe("Purchase Order Number is required.");
      expect(errorEl?.getAttribute("role")).toBeNull();
      expect(poInput.getAttribute("aria-describedby")).toBe("poNumber-error");

      const totalErrors = Object.keys(engine.state.errors).length + 1;
      // One announcement covering every problem (form fields + payment field), not one alert per field
      expect(announceSpy).toHaveBeenCalledTimes(1);
      expect(announceSpy.mock.calls[0][0]).toContain(String(totalErrors));

      // Typing clears the inline error immediately
      poInput.value = "PO-1";
      poInput.dispatchEvent(new Event("input"));
      expect(document.getElementById("poNumber-error")).toBeNull();
      expect(poInput.hasAttribute("aria-invalid")).toBe(false);
    } finally {
      container.remove();
    }
  });

  it("renders DirectForm fields with the shared label convention and keeps hint + error wired for assistive tech", () => {
    const host = new PaymentHost();
    const container = document.createElement("div");
    container.id = "direct-form-container";
    container.appendChild(
      host.createFormFields([
        { key: "poNumber", label: "PO Number", fieldType: "text", isRequired: true, description: "Shown on your invoice" },
        { key: "costCentre", label: "Cost centre", fieldType: "text", isRequired: false },
      ]),
    );
    document.body.appendChild(container);

    try {
      const po = document.getElementById("poNumber") as HTMLInputElement;
      expect(container.querySelector('label[for="poNumber"]')?.textContent).toBe("PO Number");
      expect(container.querySelector('label[for="costCentre"]')?.textContent).toBe("Cost centre (optional)");
      expect(po.getAttribute("aria-required")).toBe("true");
      expect(po.getAttribute("aria-describedby")).toBe("poNumber-hint");

      const validation = host.validateFormData([
        { key: "poNumber", label: "PO Number", fieldType: "text", isRequired: true },
        { key: "costCentre", label: "Cost centre", fieldType: "text", isRequired: false },
      ]);
      expect(validation.errors).toEqual({ poNumber: "PO Number is required." });

      host.displayErrors(validation.errors);
      expect(po.getAttribute("aria-describedby")).toBe("poNumber-error poNumber-hint");
      // Error sits directly under the field box, above the hint
      expect(po.closest(".checkout-field")?.nextElementSibling?.id).toBe("poNumber-error");

      host.clearErrors();
      expect(document.getElementById("poNumber-error")).toBeNull();
      expect(po.getAttribute("aria-describedby")).toBe("poNumber-hint");
    } finally {
      container.remove();
    }
  });

  it("re-quotes shipping before refreshing state on sign-in and clears a stale payment error", async () => {
    const calls: string[] = [];
    vi.spyOn(api, "signIn").mockResolvedValue({ success: true });
    vi.spyOn(api, "getSavedAddresses").mockResolvedValue([]);
    vi.spyOn(api, "getAppliedGiftCards").mockRejectedValue(new Error("not needed"));
    const initSpy = vi.spyOn(api, "initialize").mockImplementation(() => {
      calls.push("initialize");
      return Promise.resolve({
        success: true,
        basket: createPayload().state.basket,
        shippingGroups: createPayload().state.shippingGroups,
      });
    });
    vi.spyOn(api, "getState").mockImplementation((params) => {
      // Before the quote only the member's addresses are read
      calls.push(params?.includePaymentOptions ? "getState" : "getAddresses");
      return Promise.resolve({ ...createPayload().state, isLoggedIn: true, memberEmail: "jane@example.com" });
    });

    const engine = createEngine(createPayload());
    (engine as unknown as { _state: { paymentError: string | null } })._state.paymentError =
      "Please sign in to your account to submit a purchase order for this email address.";
    engine.setEmail("jane@example.com");
    engine.setSignInPassword("correct-horse");

    await engine.signIn();

    // Shipping is re-quoted with the customer's current choice before state is re-read, so a basket merged
    // on sign-in can never leave the selected method and the displayed totals out of step.
    expect(calls.indexOf("initialize")).toBeGreaterThanOrEqual(0);
    expect(calls.indexOf("initialize")).toBeLessThan(calls.indexOf("getState"));
    expect(initSpy.mock.calls[0][0].previousShippingSelections).toEqual({ "group-1": "so:opt-1" });
    expect(engine.state.isLoggedIn).toBe(true);
    expect(engine.state.paymentError).toBeNull();
  });

  it("prefills the default saved delivery address for a signed-in customer only while the form is untouched", async () => {
    const savedAddresses = [
      {
        id: "addr-office",
        label: "Office",
        addressType: "2",
        isDefault: false,
        name: "Jane Doe",
        addressOne: "Unit 4",
        townCity: "Leeds",
        postalCode: "LS11 5PS",
        countryCode: "GB",
      },
      {
        id: "addr-home",
        label: "Home",
        addressType: "3",
        isDefault: true,
        name: "Jane Doe",
        addressOne: "12 Harbour Street",
        townCity: "Bristol",
        postalCode: "BS1 4DJ",
        countryCode: "GB",
        phone: "07700900123",
      },
    ];
    vi.spyOn(api, "getSavedAddresses").mockResolvedValue(savedAddresses);
    vi.spyOn(api, "getRegions").mockResolvedValue([]);
    vi.spyOn(api, "saveAddresses").mockResolvedValue({ success: true });
    vi.spyOn(api, "getAppliedGiftCards").mockRejectedValue(new Error("not needed"));
    const initSpy = vi.spyOn(api, "initialize").mockResolvedValue({
      success: true,
      basket: createPayload().state.basket,
      shippingGroups: createPayload().state.shippingGroups,
    });

    const blankAddress = { ...createPayload().state.shippingAddress, addressOne: "", townCity: "", postalCode: "" };
    const engine = createEngine(createPayload({ isLoggedIn: true, shippingAddress: blankAddress }));
    await engine.loadSavedAddresses();

    expect(engine.state.shippingAddress.addressOne).toBe("12 Harbour Street");
    expect(engine.state.shippingAddress.countryCode).toBe("GB");
    expect(initSpy).toHaveBeenCalled();

    // Once the customer has typed an address, a later load must never overwrite it.
    engine.updateAddressField("shipping", "addressOne", "99 Typed Road");
    await engine.loadSavedAddresses();
    expect(engine.state.shippingAddress.addressOne).toBe("99 Typed Road");
  });

  it("keeps skipped interstitial offers skipped for the same basket after a reload", () => {
    sessionStorage.clear();
    const upsells = {
      inline: [],
      interstitial: [
        { upsellRuleId: "rule-1", heading: "Upgrade", message: "Add a jacket", checkoutMode: 1, defaultChecked: false, products: [] },
      ],
      orderBump: [],
    };

    const first = createEngine(createPayload({ upsells }));
    vi.spyOn(first, "onPaymentMethodActivated").mockResolvedValue(undefined);
    expect(first.state.isInterstitialDismissed).toBe(false);
    first.dismissInterstitial();

    // Same basket, fresh page load: the offers stay out of the way.
    expect(createEngine(createPayload({ upsells })).state.isInterstitialDismissed).toBe(true);

    // A different basket (the next order) is offered again.
    const nextOrder = createPayload({ upsells });
    nextOrder.state.basket.id = "basket-2";
    expect(createEngine(nextOrder).state.isInterstitialDismissed).toBe(false);
    sessionStorage.clear();
  });

  it("matches the address in the form to a saved address so the picker shows what is in use", () => {
    const saved = [
      { id: "a1", addressType: "3", isDefault: true, addressOne: "12 Harbour Street", townCity: "Bristol", postalCode: "BS1 4DJ", countryCode: "GB" },
      { id: "a2", addressType: "2", isDefault: false, addressOne: "Unit 4", addressTwo: "Canal Wharf", townCity: "Leeds", postalCode: "LS11 5PS", countryCode: "GB" },
    ];
    const form: AddressDto = {
      name: "Jane Doe",
      company: "",
      addressOne: " 12 harbour street ",
      addressTwo: "",
      townCity: "Bristol",
      countyState: "",
      regionCode: "",
      postalCode: "BS1 4DJ",
      country: "United Kingdom",
      countryCode: "GB",
      phone: "",
    };

    expect(findMatchingSavedAddressId(saved, form)).toBe("a1");
    expect(findMatchingSavedAddressId(saved, { ...form, addressOne: "14 Harbour Street" })).toBe("");
    expect(findMatchingSavedAddressId(saved, { ...form, addressOne: "" })).toBe("");
  });
});
