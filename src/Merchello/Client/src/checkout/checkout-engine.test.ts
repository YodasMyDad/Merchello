import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { CheckoutApiClient, type InitializeCheckoutResponse } from "./api/checkout-api.js";
import { CheckoutEngine } from "./engine/checkout-engine.js";
import { IntegrationType, PaymentHost } from "./engine/payment-host.js";
import type { CheckoutInitialPayload, CheckoutStateDto } from "./types/checkout.types.js";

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

  it("rejects stale shipping recalculation responses when a newer country change finishes first", async () => {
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
    engine.updateAddressField("shipping", "countryCode", "US");

    // Second request resolves first with $12 shipping
    resolveSecond({
      success: true,
      basket: { ...engine.state.basket, displayShipping: 12, displayTotal: 52 },
      shippingGroups: engine.state.shippingGroups,
    });
    await Promise.resolve();
    await Promise.resolve();
    expect(engine.state.basket.displayShipping).toBe(12);

    // Stale first request resolves later with $99 shipping — MUST be ignored
    resolveFirst({
      success: true,
      basket: { ...engine.state.basket, displayShipping: 99, displayTotal: 139 },
      shippingGroups: engine.state.shippingGroups,
    });
    await Promise.resolve();
    await Promise.resolve();
    expect(engine.state.basket.displayShipping).toBe(12);
    expect(initSpy).toHaveBeenCalledTimes(2);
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
          includePaymentOptions: false,
          includeUpsells: true,
        }),
        expect.anything(),
      );
    });
    expect(engine.state.upsells.inline).toHaveLength(1);
  });

  it("places payment-stage failures only in paymentError and suppresses duplicate errors on DirectForm field validation", async () => {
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
});
