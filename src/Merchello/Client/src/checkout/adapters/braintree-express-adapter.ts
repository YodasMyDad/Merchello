import type {
  ExpressCheckoutConfigDto,
  ExpressCheckoutMethodDto,
  ExpressQuoteShippingOptionDto,
} from "../types/checkout.types.js";
import type {
  ExpressCustomerData,
  ExpressHostApi,
  IMerchelloExpressAdapter,
} from "../types/payment-adapter.types.js";
import {
  type ApplePayContactLike,
  type ApplePayPaymentLike,
  extractApplePayCustomerData,
  formatFixedSdkAmount,
  getCurrencyDecimalPlaces,
  getCustomerContext,
  getPayPalDecimalPlaces,
  getShownTotal,
  loadScript,
  requestExpressQuote,
  resolveAdapterCheckoutPath,
  safeAdapterRedirect,
  waitForGlobal,
} from "./_shared.js";

interface BraintreeTeardownable {
  teardown?(): Promise<void>;
  close?(): Promise<void>;
}

interface BraintreeApplePayInstance extends BraintreeTeardownable {
  createPaymentRequest(options: Record<string, unknown>): Record<string, unknown>;
  performValidation(options: Record<string, unknown>): Promise<unknown>;
  tokenize(options: { token: unknown }): Promise<{ nonce: string }>;
}

interface BraintreeGooglePayInstance extends BraintreeTeardownable {
  createPaymentDataRequest(options?: Record<string, unknown>): Record<string, unknown>;
  parseResponse(paymentData: unknown): Promise<{ nonce: string }>;
}

interface BraintreePayPalCheckoutInstance extends BraintreeTeardownable {
  loadPayPalSDK(options: Record<string, unknown>): Promise<void>;
  createPayment(options: Record<string, unknown>): Promise<string>;
  updatePayment?(options: Record<string, unknown>): Promise<void>;
  tokenizePayment(data: unknown): Promise<{ nonce: string; type?: string; details?: Record<string, unknown> }>;
}

interface BraintreeVenmoInstance extends BraintreeTeardownable {
  isBrowserSupported(): boolean;
  hasTokenizationResult?(): boolean;
  tokenize(): Promise<{ nonce: string; details?: Record<string, unknown> }>;
}

interface VenmoPayerAddressLike {
  fullName?: string;
  addressLine1?: string;
  addressLine2?: string;
  adminArea2?: string;
  adminArea1?: string;
  postalCode?: string;
  countryCode?: string;
}

interface VenmoPayerInfoLike {
  email?: string;
  firstName?: string;
  lastName?: string;
  phoneNumber?: string;
  billingAddress?: VenmoPayerAddressLike;
  shippingAddress?: VenmoPayerAddressLike;
}

interface BraintreeDataCollectorInstance extends BraintreeTeardownable {
  deviceData?: string;
}

interface ApplePaySessionLike {
  onvalidatemerchant: ((event: { validationURL: string }) => void) | null;
  onshippingcontactselected: ((event: { shippingContact: ApplePayContactLike }) => void) | null;
  onshippingmethodselected: ((event: { shippingMethod: { identifier: string } }) => void) | null;
  onpaymentauthorized: ((event: { payment: ApplePayPaymentLike }) => void) | null;
  oncancel: (() => void) | null;
  completeMerchantValidation(session: unknown): void;
  completeShippingContactSelection(update: Record<string, unknown>): void;
  completeShippingMethodSelection(update: Record<string, unknown>): void;
  completePayment(status: number): void;
  abort(): void;
  begin(): void;
}

interface ApplePaySessionCtor {
  STATUS_SUCCESS: number;
  STATUS_FAILURE: number;
  supportsVersion?(version: number): boolean;
  canMakePayments(): boolean;
  new (version: number, request: Record<string, unknown>): ApplePaySessionLike;
}

interface GooglePaymentsClient {
  isReadyToPay(request: Record<string, unknown>): Promise<{ result: boolean }>;
  createButton(options: Record<string, unknown>): HTMLElement;
  loadPaymentData(request: Record<string, unknown>): Promise<Record<string, unknown>>;
}

declare global {
  interface Window {
    ApplePaySession?: ApplePaySessionCtor;
    braintree?: Record<string, Record<string, (...args: unknown[]) => Promise<unknown>>>;
    google?: {
      payments?: {
        api?: {
          PaymentsClient: new (config: Record<string, unknown>) => GooglePaymentsClient;
        };
      };
    };
  }
}

const clientInstances: Record<string, BraintreeTeardownable> = {};
const paypalCheckoutInstances: Record<string, BraintreePayPalCheckoutInstance> = {};
const paypalButtonInstances: Record<string, BraintreeTeardownable> = {};
const applePayInstances: Record<string, BraintreeApplePayInstance> = {};
const googlePayInstances: Record<string, BraintreeGooglePayInstance> = {};
const venmoInstances: Record<string, BraintreeVenmoInstance> = {};
const dataCollectorInstances: Record<string, BraintreeDataCollectorInstance> = {};

function mapApplePayShippingMethods(
  options: ExpressQuoteShippingOptionDto[],
  decimals: number,
): Record<string, unknown>[] {
  return [...options]
    .sort((a, b) => Number(Boolean(b.isSelected)) - Number(Boolean(a.isSelected)))
    .map((opt) => ({
      label: opt.name,
      detail: opt.description || "",
      amount: formatFixedSdkAmount(opt.amount, decimals),
      identifier: opt.selectionKey,
    }));
}

function extractPayPalCustomerData(payload: { details?: Record<string, unknown> }): ExpressCustomerData {
  const details = payload.details ?? {};
  const ship = details.shippingAddress as Record<string, string> | undefined;
  const bill = details.billingAddress as Record<string, string> | undefined;

  return {
    email: String(details.email ?? ""),
    fullName: `${details.firstName ?? ""} ${details.lastName ?? ""}`.trim(),
    phone: String(details.phone ?? ""),
    shippingAddress: ship
      ? {
          line1: ship.line1 ?? "",
          line2: ship.line2 ?? "",
          city: ship.city ?? "",
          region: ship.state ?? "",
          postalCode: ship.postalCode ?? "",
          countryCode: (ship.countryCode ?? "").toUpperCase(),
        }
      : null,
    billingAddress: bill
      ? {
          line1: bill.line1 ?? "",
          line2: bill.line2 ?? "",
          city: bill.city ?? "",
          region: bill.state ?? "",
          postalCode: bill.postalCode ?? "",
          countryCode: (bill.countryCode ?? "").toUpperCase(),
        }
      : null,
  };
}

function extractGooglePayCustomerData(paymentData: Record<string, unknown>): ExpressCustomerData {
  const pmData = (paymentData.paymentMethodData ?? {}) as { info?: { billingAddress?: Record<string, string> } };
  const billing = pmData.info?.billingAddress ?? {};
  const shipping = (paymentData.shippingAddress ?? {}) as Record<string, string>;

  return {
    email: String(paymentData.email ?? ""),
    fullName: shipping.name || billing.name || "",
    phone: shipping.phoneNumber || billing.phoneNumber || "",
    shippingAddress: shipping.address1
      ? {
          line1: shipping.address1 ?? "",
          line2: [shipping.address2, shipping.address3].filter(Boolean).join(" "),
          city: shipping.locality ?? "",
          region: shipping.administrativeArea ?? "",
          postalCode: shipping.postalCode ?? "",
          countryCode: (shipping.countryCode ?? "").toUpperCase(),
        }
      : null,
    billingAddress: billing.address1
      ? {
          line1: billing.address1 ?? "",
          line2: [billing.address2, billing.address3].filter(Boolean).join(" "),
          city: billing.locality ?? "",
          region: billing.administrativeArea ?? "",
          postalCode: billing.postalCode ?? "",
          countryCode: (billing.countryCode ?? "").toUpperCase(),
        }
      : null,
  };
}

function mapVenmoPayerAddress(
  addr: VenmoPayerAddressLike | undefined,
): {
  line1: string;
  line2: string;
  city: string;
  region: string;
  postalCode: string;
  countryCode: string;
} | null {
  if (!addr?.addressLine1) {
    return null;
  }
  return {
    line1: addr.addressLine1,
    line2: addr.addressLine2 ?? "",
    city: addr.adminArea2 ?? "",
    region: addr.adminArea1 ?? "",
    postalCode: addr.postalCode ?? "",
    countryCode: (addr.countryCode ?? "").toUpperCase(),
  };
}

function extractVenmoCustomerData(
  payload: { details?: Record<string, unknown> },
  checkout?: ExpressHostApi,
): ExpressCustomerData {
  const details = payload.details ?? {};
  const payerInfo = (details.payerInfo ?? {}) as VenmoPayerInfoLike;
  const fallback = checkout?.getFormAddressFallback?.();
  const ship = fallback?.shippingAddress;
  const bill = fallback?.billingAddress;

  const payerShipping = mapVenmoPayerAddress(payerInfo.shippingAddress);
  const payerBilling = mapVenmoPayerAddress(payerInfo.billingAddress);

  const payerName = `${payerInfo.firstName ?? details.firstName ?? ""} ${payerInfo.lastName ?? details.lastName ?? ""}`.trim();

  return {
    email: String(payerInfo.email ?? details.email ?? fallback?.email ?? ""),
    fullName:
      payerName ||
      payerInfo.shippingAddress?.fullName ||
      payerInfo.billingAddress?.fullName ||
      ship?.name ||
      bill?.name ||
      String(details.username ?? ""),
    phone: String(payerInfo.phoneNumber ?? details.phoneNumber ?? ship?.phone ?? bill?.phone ?? ""),
    shippingAddress:
      payerShipping ??
      (ship?.addressOne
        ? {
            line1: ship.addressOne,
            line2: ship.addressTwo,
            city: ship.townCity,
            region: ship.regionCode || ship.countyState,
            postalCode: ship.postalCode,
            countryCode: ship.countryCode.toUpperCase(),
          }
        : null),
    billingAddress:
      payerBilling ??
      (bill?.addressOne
        ? {
            line1: bill.addressOne,
            line2: bill.addressTwo,
            city: bill.townCity,
            region: bill.regionCode || bill.countyState,
            postalCode: bill.postalCode,
            countryCode: bill.countryCode.toUpperCase(),
          }
        : null),
  };
}

const braintreeExpressAdapter: IMerchelloExpressAdapter = {
  async render(
    container: HTMLElement,
    methodOrConfig: ExpressCheckoutMethodDto | ExpressCheckoutConfigDto,
    configOrContext: ExpressCheckoutConfigDto | Record<string, unknown>,
    checkout?: ExpressHostApi,
  ): Promise<void> {
    const method = methodOrConfig as ExpressCheckoutMethodDto;
    const config = configOrContext as ExpressCheckoutConfigDto;
    const sdkConfig = (method.sdkConfig ?? {}) as Record<string, unknown>;
    const methodAlias = method.methodAlias.toLowerCase();

    try {
      const clientToken = String(sdkConfig.clientToken ?? "");
      if (!clientToken) {
        container.style.display = "none";
        return;
      }

      if (typeof sdkConfig.clientSdkUrl === "string") {
        await loadScript(sdkConfig.clientSdkUrl);
        await waitForGlobal("braintree.client");
      }

      if (!clientInstances[methodAlias]) {
        const btClient = window.braintree?.client;
        if (!btClient) throw new Error("Braintree client SDK unavailable.");
        clientInstances[methodAlias] = (await btClient.create({
          authorization: clientToken,
        })) as BraintreeTeardownable;
      }

      if (typeof sdkConfig.dataCollectorSdkUrl === "string" && !dataCollectorInstances[methodAlias]) {
        try {
          await loadScript(sdkConfig.dataCollectorSdkUrl);
          await waitForGlobal("braintree.dataCollector");
          const dc = window.braintree?.dataCollector;
          if (dc) {
            dataCollectorInstances[methodAlias] = (await dc.create({
              client: clientInstances[methodAlias],
              paypal: methodAlias === "paypal",
            })) as BraintreeDataCollectorInstance;
          }
        } catch {
          // Fraud data collector is optional
        }
      }

      if (methodAlias === "paypal" || methodAlias === "braintree-paypal") {
        await renderPayPal(container, method, config, checkout, sdkConfig);
      } else if (methodAlias === "applepay" || methodAlias === "braintree-applepay") {
        await renderApplePay(container, method, config, checkout, sdkConfig);
      } else if (methodAlias === "googlepay" || methodAlias === "braintree-googlepay") {
        await renderGooglePay(container, method, config, checkout, sdkConfig);
      } else if (methodAlias === "venmo" || methodAlias === "braintree-venmo") {
        await renderVenmo(container, method, config, checkout, sdkConfig);
      } else {
        container.style.display = "none";
      }
    } catch {
      container.style.display = "none";
    }
  },

  async teardown(methodAlias?: string): Promise<void> {
    if (!methodAlias) {
      await this.teardownAll?.();
      return;
    }
    const alias = methodAlias.toLowerCase();

    const closeable = [paypalButtonInstances[alias]];
    for (const item of closeable) {
      try {
        await item?.close?.();
      } catch {
        // ignore
      }
    }
    delete paypalButtonInstances[alias];

    const teardownMaps: Record<string, BraintreeTeardownable>[] = [
      paypalCheckoutInstances,
      applePayInstances,
      googlePayInstances,
      venmoInstances,
      dataCollectorInstances,
      clientInstances,
    ];
    for (const map of teardownMaps) {
      if (map[alias]) {
        try {
          await map[alias].teardown?.();
        } catch {
          // ignore
        }
        delete map[alias];
      }
    }
  },

  async teardownAll(): Promise<void> {
    const aliases = new Set<string>([
      ...Object.keys(clientInstances),
      ...Object.keys(paypalButtonInstances),
      ...Object.keys(paypalCheckoutInstances),
      ...Object.keys(applePayInstances),
      ...Object.keys(googlePayInstances),
      ...Object.keys(venmoInstances),
      ...Object.keys(dataCollectorInstances),
    ]);
    for (const alias of aliases) {
      await this.teardown?.(alias);
    }
  },
};

async function renderPayPal(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout: ExpressHostApi | undefined,
  sdkConfig: Record<string, unknown>,
): Promise<void> {
  const alias = method.methodAlias.toLowerCase();
  await loadScript(method.sdkUrl);
  await waitForGlobal("braintree.paypalCheckout");

  const ppApi = window.braintree?.paypalCheckout;
  if (!ppApi) {
    container.style.display = "none";
    return;
  }

  const ppInstance = (await ppApi.create({ client: clientInstances[alias] })) as BraintreePayPalCheckoutInstance;
  paypalCheckoutInstances[alias] = ppInstance;

  const intent =
    typeof sdkConfig.intent === "string" && sdkConfig.intent.trim().toLowerCase() === "authorize"
      ? "authorize"
      : "capture";
  await ppInstance.loadPayPalSDK({ currency: config.currency, intent });
  if (!window.paypal) {
    container.style.display = "none";
    return;
  }

  const buttonContainer = document.createElement("div");
  buttonContainer.id = `braintree-paypal-button-${Date.now()}`;
  container.appendChild(buttonContainer);

  const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
  const ppDecimals = getPayPalDecimalPlaces(config.currency, config.decimalPlaces);
  let selectedPayPalShippingKey: string | undefined;
  let approved = getShownTotal(config);
  const buttons = window.paypal.Buttons({
    fundingSource: window.paypal.FUNDING?.PAYPAL,
    style: {
      layout: "vertical",
      color: "gold",
      shape: "rect",
      label: "paypal",
      height: expressStyle.buttonHeight,
    },
    createOrder: () => {
      approved = getShownTotal(config);
      const createPaymentOptions: Record<string, unknown> = {
        flow: "checkout",
        amount: formatFixedSdkAmount(config.amount, ppDecimals),
        currency: config.currency,
        intent,
        enableShippingAddress: config.isDigitalOnly !== true,
        shippingAddressEditable: config.isDigitalOnly !== true,
      };
      if (
        config.isDigitalOnly !== true &&
        Number.isFinite(config.shipping) &&
        config.shipping >= 0 &&
        config.shipping <= config.amount
      ) {
        createPaymentOptions.shippingOptions = [
          {
            id: "default",
            label: "Standard Shipping",
            type: "SHIPPING",
            selected: true,
            amount: {
              value: formatFixedSdkAmount(config.shipping, ppDecimals),
              currency: config.currency,
            },
          },
        ];
      }
      return ppInstance.createPayment(createPaymentOptions);
    },
    onShippingChange: async (
      data: {
        paymentId?: string;
        orderID?: string;
        shipping_address?: { country_code?: string; state?: string; postal_code?: string; city?: string };
        selected_shipping_option?: { id?: string };
      },
      actions: { reject(): Promise<void> },
    ) => {
      const addr = data.shipping_address;
      if (!addr?.country_code) {
        return;
      }

      const quote = await requestExpressQuote(
        {
          countryCode: addr.country_code,
          regionCode: addr.state ?? null,
          postalCode: addr.postal_code ?? null,
          townCity: addr.city ?? null,
          selectedSelectionKey: data.selected_shipping_option?.id ?? selectedPayPalShippingKey ?? null,
          providerAlias: "braintree",
        },
        checkout,
      );

      if (!quote.success || !quote.isShippable) {
        await actions.reject();
        return;
      }

      selectedPayPalShippingKey = quote.selectedSelectionKey ?? selectedPayPalShippingKey;
      if (typeof ppInstance.updatePayment === "function") {
        const quoteCurrency = quote.currencyCode || config.currency;
        const quoteDecimals = getPayPalDecimalPlaces(quoteCurrency, quote.decimalPlaces);
        const updatePayload: Record<string, unknown> = {
          paymentId: data.paymentId || data.orderID,
          amount: formatFixedSdkAmount(quote.total, quoteDecimals),
          currency: quoteCurrency,
        };
        const isMultiWarehouse = new Set(quote.shippingOptions.map((o) => o.groupId)).size > 1;
        if (!isMultiWarehouse && quote.shippingOptions.length > 0) {
          let hasSelected = false;
          const mappedOptions = quote.shippingOptions.map((opt) => {
            const matchesSelected = selectedPayPalShippingKey
              ? opt.selectionKey === selectedPayPalShippingKey
              : Boolean(opt.isSelected);
            const selected = matchesSelected && !hasSelected;
            if (selected) {
              hasSelected = true;
            }
            return {
              id: opt.selectionKey,
              label: opt.name,
              type: "SHIPPING",
              selected,
              amount: {
                value: formatFixedSdkAmount(opt.amount, quoteDecimals),
                currency: quoteCurrency,
              },
            };
          });
          if (!hasSelected && mappedOptions.length > 0) {
            mappedOptions[0].selected = true;
          }
          updatePayload.shippingOptions = mappedOptions;
        }
        await ppInstance.updatePayment(updatePayload);
        approved = { approvedTotal: quote.total, approvedCurrency: quoteCurrency };
      } else if (Math.abs(quote.total - config.amount) > 0.005) {
        // Reject unupdatable amount drift so PayPal popup never displays a stale total
        await actions.reject();
      }
    },
    onApprove: async (data: unknown) => {
      if (!checkout || checkout.isProcessing) return;
      checkout.isProcessing = true;
      checkout.error = null;
      try {
        const payload = await ppInstance.tokenizePayment(data);
        const customerData = extractPayPalCustomerData(payload);
        const result = await checkout.processExpressCheckout("braintree", method.methodAlias, payload.nonce, customerData, {
          deviceData: dataCollectorInstances[alias]?.deviceData ?? "",
          type: payload.type ?? "",
          selectedShippingKey: selectedPayPalShippingKey ?? "",
        }, approved);
        if (!result?.success) {
          checkout.error = result?.errorMessage || "PayPal checkout failed. Please try again.";
          checkout.isProcessing = false;
        }
      } catch (error) {
        checkout.error = error instanceof Error ? error.message : "PayPal checkout failed.";
        checkout.isProcessing = false;
      }
    },
    onCancel: () => {
      if (checkout) checkout.isProcessing = false;
    },
    onError: () => {
      if (checkout) {
        checkout.error = "PayPal encountered an error. Please try again.";
        checkout.isProcessing = false;
      }
    },
  });

  await buttons.render(buttonContainer);
  paypalButtonInstances[alias] = buttons;
}

async function renderApplePay(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout: ExpressHostApi | undefined,
  sdkConfig: Record<string, unknown>,
): Promise<void> {
  const alias = method.methodAlias.toLowerCase();
  const ApplePayCtor = window.ApplePaySession;
  if (
    !ApplePayCtor ||
    (typeof ApplePayCtor.supportsVersion === "function" && !ApplePayCtor.supportsVersion(3)) ||
    !ApplePayCtor.canMakePayments()
  ) {
    container.style.display = "none";
    return;
  }

  await loadScript(method.sdkUrl);
  await waitForGlobal("braintree.applePay");

  const apApi = window.braintree?.applePay;
  if (!apApi) {
    container.style.display = "none";
    return;
  }

  const applePayInstance = (await apApi.create({ client: clientInstances[alias] })) as BraintreeApplePayInstance;
  applePayInstances[alias] = applePayInstance;

  const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
  const button = document.createElement("apple-pay-button");
  button.setAttribute("buttonstyle", "black");
  button.setAttribute("type", "plain");
  button.setAttribute("locale", "en");
  button.style.cssText = `--apple-pay-button-width: 100%; --apple-pay-button-height: ${expressStyle.buttonHeight}px; display: block;`;
  container.appendChild(button);

  const storeLabel = String(
    sdkConfig.storeName || getCustomerContext()?.storeName || sdkConfig.displayName || "Store",
  );

  button.addEventListener("click", (evt) => {
    evt.preventDefault();
    if (checkout?.isProcessing) return;

    const decimals = getCurrencyDecimalPlaces(
      config.currency,
      Number.isFinite(config.decimalPlaces) ? config.decimalPlaces : 2,
    );
    let selectedShippingKey: string | undefined;
    let lastContact: ApplePayContactLike | undefined;
    let approved = getShownTotal(config);

    const paymentRequest = applePayInstance.createPaymentRequest({
      countryCode: String(sdkConfig.countryCode || config.countryCode || config.country || "US"),
      currencyCode: String(config.currency || sdkConfig.currency || ""),
      total: {
        label: storeLabel,
        amount: formatFixedSdkAmount(config.amount, decimals),
      },
      requiredBillingContactFields: ["postalAddress", "name"],
      requiredShippingContactFields:
        config.isDigitalOnly === true ? ["email", "name"] : ["postalAddress", "name", "email", "phone"],
    });

    const session = new ApplePayCtor(3, paymentRequest);

    session.onvalidatemerchant = async (event) => {
      try {
        const merchantSession = await applePayInstance.performValidation({
          validationURL: event.validationURL,
          displayName: storeLabel,
        });
        session.completeMerchantValidation(merchantSession);
      } catch {
        session.abort();
      }
    };

    session.onshippingcontactselected = async (event) => {
      lastContact = event.shippingContact;
      const quote = await requestExpressQuote(
        {
          countryCode: (event.shippingContact.countryCode ?? config.countryCode ?? config.country ?? "US").toUpperCase(),
          regionCode: event.shippingContact.administrativeArea ?? null,
          postalCode: event.shippingContact.postalCode ?? null,
          townCity: event.shippingContact.locality ?? null,
          providerAlias: "braintree",
        },
        checkout,
      );

      if (!quote.success || !quote.isShippable) {
        approved = getShownTotal(config);
        session.completeShippingContactSelection({
          status: ApplePayCtor.STATUS_FAILURE,
          newTotal: {
            label: storeLabel,
            amount: formatFixedSdkAmount(config.amount, decimals),
          },
        });
        return;
      }

      selectedShippingKey = quote.selectedSelectionKey ?? undefined;
      approved = getShownTotal(config, quote.total);
      session.completeShippingContactSelection({
        status: ApplePayCtor.STATUS_SUCCESS,
        newShippingMethods: mapApplePayShippingMethods(quote.shippingOptions, quote.decimalPlaces),
        newTotal: {
          label: storeLabel,
          amount: formatFixedSdkAmount(quote.total, quote.decimalPlaces),
        },
      });
    };

    session.onshippingmethodselected = async (event) => {
      selectedShippingKey = event.shippingMethod.identifier;
      const quote = await requestExpressQuote(
        {
          countryCode: (lastContact?.countryCode ?? config.countryCode ?? config.country ?? "US").toUpperCase(),
          regionCode: lastContact?.administrativeArea ?? null,
          postalCode: lastContact?.postalCode ?? null,
          townCity: lastContact?.locality ?? null,
          selectedSelectionKey: selectedShippingKey,
          providerAlias: "braintree",
        },
        checkout,
      );

      const isQuoteValid = quote.success && quote.isShippable;
      approved = isQuoteValid ? getShownTotal(config, quote.total) : getShownTotal(config);
      session.completeShippingMethodSelection({
        status: isQuoteValid ? ApplePayCtor.STATUS_SUCCESS : ApplePayCtor.STATUS_FAILURE,
        newTotal: {
          label: storeLabel,
          amount: formatFixedSdkAmount(
            isQuoteValid ? quote.total : config.amount,
            isQuoteValid ? quote.decimalPlaces : decimals,
          ),
        },
      });
    };

    session.onpaymentauthorized = async (event) => {
      if (!checkout) {
        session.completePayment(ApplePayCtor.STATUS_FAILURE);
        return;
      }
      checkout.isProcessing = true;
      checkout.error = null;
      try {
        const payload = await applePayInstance.tokenize({ token: event.payment.token });
        const customerData = extractApplePayCustomerData(event.payment);

        // Defer navigation until ApplePaySession.completePayment finishes
        const result = await checkout.processExpressCheckout(
          "braintree",
          method.methodAlias,
          payload.nonce,
          customerData,
          {
            deviceData: dataCollectorInstances[alias]?.deviceData ?? "",
            type: "ApplePayCard",
            selectedShippingKey: selectedShippingKey ?? "",
          },
          { deferRedirect: true, ...approved },
        );

        if (result?.success) {
          session.completePayment(ApplePayCtor.STATUS_SUCCESS);
          safeAdapterRedirect(
            result.redirectUrl || resolveAdapterCheckoutPath(`confirmation/${result.invoiceId}`),
          );
        } else {
          session.completePayment(ApplePayCtor.STATUS_FAILURE);
          checkout.error = result?.errorMessage || "Apple Pay failed. Please try again.";
          checkout.isProcessing = false;
        }
      } catch (error) {
        session.completePayment(ApplePayCtor.STATUS_FAILURE);
        checkout.error = error instanceof Error ? error.message : "Apple Pay failed.";
        checkout.isProcessing = false;
      }
    };

    session.oncancel = () => {
      if (checkout) checkout.isProcessing = false;
    };

    session.begin();
  });
}

async function renderGooglePay(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout: ExpressHostApi | undefined,
  sdkConfig: Record<string, unknown>,
): Promise<void> {
  const alias = method.methodAlias.toLowerCase();
  if (typeof sdkConfig.googlePayScriptUrl === "string") {
    await loadScript(sdkConfig.googlePayScriptUrl);
    await waitForGlobal("google.payments.api.PaymentsClient");
  }
  await loadScript(method.sdkUrl);
  await waitForGlobal("braintree.googlePayment");

  const PaymentsClient = window.google?.payments?.api?.PaymentsClient;
  const gpApi = window.braintree?.googlePayment;
  if (!PaymentsClient || !gpApi) {
    container.style.display = "none";
    return;
  }

  const isTestMode = Boolean(sdkConfig.isTestMode);
  const environment = isTestMode ? "TEST" : "PRODUCTION";
  const configuredGoogleMerchantId =
    environment === "PRODUCTION" && typeof sdkConfig.googleMerchantId === "string"
      ? sdkConfig.googleMerchantId.trim()
      : "";
  const isDigitalOnly = config.isDigitalOnly === true;
  let selectedShippingKey: string | undefined;
  let approved = getShownTotal(config);

  const paymentsClientOptions: Record<string, unknown> = {
    environment,
  };
  if (!isDigitalOnly) {
    paymentsClientOptions.paymentDataCallbacks = {
      onPaymentDataChanged: async (intermediate: {
        shippingAddress?: { countryCode?: string; administrativeArea?: string; postalCode?: string; locality?: string };
        shippingOptionData?: { id?: string };
      }) => {
        const addr = intermediate.shippingAddress;
        const optId = intermediate.shippingOptionData?.id;
        const quote = await requestExpressQuote(
          {
            countryCode: (addr?.countryCode ?? config.countryCode ?? config.country ?? "US").toUpperCase(),
            regionCode: addr?.administrativeArea ?? null,
            postalCode: addr?.postalCode ?? null,
            townCity: addr?.locality ?? null,
            selectedSelectionKey: optId && optId !== "shipping_option_unselected" ? optId : null,
            providerAlias: "braintree",
          },
          checkout,
        );

        if (!quote.success || !quote.isShippable) {
          return {
            error: {
              reason: "SHIPPING_ADDRESS_UNSERVICEABLE",
              message: quote.errorMessage || "Cannot ship to this address.",
              intent: "SHIPPING_ADDRESS",
            },
          };
        }

        selectedShippingKey = quote.selectedSelectionKey ?? undefined;
        approved = { approvedTotal: quote.total, approvedCurrency: quote.currencyCode };
        return {
          newTransactionInfo: {
            currencyCode: quote.currencyCode,
            totalPriceStatus: "FINAL",
            totalPrice: formatFixedSdkAmount(quote.total, quote.decimalPlaces),
            totalPriceLabel: "Total",
          },
          ...(quote.shippingOptions.length > 0
            ? {
                newShippingOptionParameters: {
                  defaultSelectedOptionId: quote.selectedSelectionKey || quote.shippingOptions[0].selectionKey,
                  shippingOptions: quote.shippingOptions.map((o) => ({
                    id: o.selectionKey,
                    label: `${o.formattedAmount}: ${o.name}`,
                    description: o.description || "",
                  })),
                },
              }
            : {}),
        };
      },
    };
  }

  const paymentsClient = new PaymentsClient(paymentsClientOptions);

  const googlePayInstance = (await gpApi.create({
    client: clientInstances[alias],
    googlePayVersion: 2,
    ...(configuredGoogleMerchantId ? { googleMerchantId: configuredGoogleMerchantId } : {}),
  })) as BraintreeGooglePayInstance;
  googlePayInstances[alias] = googlePayInstance;

  const baseReq = googlePayInstance.createPaymentDataRequest();
  const ready = await paymentsClient.isReadyToPay({
    apiVersion: 2,
    apiVersionMinor: 0,
    allowedPaymentMethods: baseReq.allowedPaymentMethods,
  });
  if (!ready.result) {
    container.style.display = "none";
    return;
  }

  const storeLabel = String(
    sdkConfig.storeName || getCustomerContext()?.storeName || sdkConfig.displayName || "Store",
  );
  const decimals = getCurrencyDecimalPlaces(
    config.currency,
    Number.isFinite(config.decimalPlaces) ? config.decimalPlaces : 2,
  );

  const button = paymentsClient.createButton({
    onClick: async () => {
      if (!checkout || checkout.isProcessing) return;
      approved = getShownTotal(config);
      try {
        const paymentDataRequest = googlePayInstance.createPaymentDataRequest({
          transactionInfo: {
            totalPriceStatus: "FINAL",
            totalPrice: formatFixedSdkAmount(config.amount, decimals),
            currencyCode: config.currency,
          },
          merchantInfo: {
            merchantName: storeLabel,
            ...(configuredGoogleMerchantId ? { merchantId: configuredGoogleMerchantId } : {}),
          },
          ...(isDigitalOnly ? {} : { callbackIntents: ["SHIPPING_ADDRESS", "SHIPPING_OPTION"] }),
        });

        const allowedMethods = (paymentDataRequest.allowedPaymentMethods ?? []) as {
          parameters?: Record<string, unknown>;
        }[];
        for (const pm of allowedMethods) {
          pm.parameters = {
            ...pm.parameters,
            billingAddressRequired: true,
            billingAddressParameters: { format: "FULL", phoneNumberRequired: true },
          };
        }

        paymentDataRequest.emailRequired = true;
        if (config.isDigitalOnly !== true) {
          paymentDataRequest.shippingAddressRequired = true;
          paymentDataRequest.shippingOptionRequired = true;
          if (Array.isArray(config.allowedShippingCountries) && config.allowedShippingCountries.length > 0) {
            paymentDataRequest.shippingAddressParameters = {
              ...((paymentDataRequest.shippingAddressParameters as Record<string, unknown> | undefined) ?? {}),
              allowedCountryCodes: config.allowedShippingCountries,
            };
          }
        }

        const paymentData = await paymentsClient.loadPaymentData(paymentDataRequest);
        checkout.isProcessing = true;
        checkout.error = null;

        const payload = await googlePayInstance.parseResponse(paymentData);
        const customerData = extractGooglePayCustomerData(paymentData);

        const result = await checkout.processExpressCheckout("braintree", method.methodAlias, payload.nonce, customerData, {
          deviceData: dataCollectorInstances[alias]?.deviceData ?? "",
          type: "AndroidPayCard",
          selectedShippingKey: selectedShippingKey ?? "",
        }, approved);
        if (!result?.success) {
          checkout.error = result?.errorMessage || "Google Pay failed. Please try again.";
          checkout.isProcessing = false;
        }
      } catch (error) {
        const status = (error as { statusCode?: string })?.statusCode;
        if (status === "CANCELED") {
          checkout.isProcessing = false;
          return;
        }
        checkout.error = error instanceof Error ? error.message : "Google Pay failed.";
        checkout.isProcessing = false;
      }
    },
    buttonColor: "default",
    buttonType: "plain",
    buttonSizeMode: "fill",
  });

  const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
  button.style.width = "100%";
  button.style.height = `${expressStyle.buttonHeight}px`;
  container.appendChild(button);
}

async function renderVenmo(
  container: HTMLElement,
  method: ExpressCheckoutMethodDto,
  config: ExpressCheckoutConfigDto,
  checkout: ExpressHostApi | undefined,
  sdkConfig: Record<string, unknown>,
): Promise<void> {
  const alias = method.methodAlias.toLowerCase();
  await loadScript(method.sdkUrl);
  await waitForGlobal("braintree.venmo");

  const venmoApi = window.braintree?.venmo;
  if (!venmoApi) {
    container.style.display = "none";
    return;
  }

  const venmoInstance = (await venmoApi.create({
    client: clientInstances[alias],
    allowDesktop: sdkConfig.allowDesktop !== false,
    allowDesktopWebLogin: sdkConfig.allowDesktopWebLogin !== false,
    mobileWebFallBack: sdkConfig.mobileWebFallBack !== false,
    paymentMethodUsage: sdkConfig.paymentMethodUsage || "single_use",
    collectCustomerBillingAddress: true,
    collectCustomerShippingAddress: true,
  })) as BraintreeVenmoInstance;
  venmoInstances[alias] = venmoInstance;

  if (!venmoInstance.isBrowserSupported()) {
    container.style.display = "none";
    return;
  }

  const handleVenmoTokenize = async (): Promise<void> => {
    if (!checkout || checkout.isProcessing) return;
    try {
      checkout.isProcessing = true;
      checkout.error = null;
      const payload = await venmoInstance.tokenize();
      const customerData = extractVenmoCustomerData(payload, checkout);
      const result = await checkout.processExpressCheckout("braintree", method.methodAlias, payload.nonce, customerData, {
        deviceData: dataCollectorInstances[alias]?.deviceData ?? "",
        type: "VenmoAccount",
        details: payload.details ? JSON.stringify(payload.details) : "",
      }, getShownTotal(config)); // Venmo shows no total, so it is the one on the page
      if (!result?.success) {
        checkout.error = result?.errorMessage || "Venmo payment failed. Please try again.";
        checkout.isProcessing = false;
      }
    } catch (error) {
      if ((error as { code?: string })?.code === "VENMO_CANCELED") {
        checkout.isProcessing = false;
        return;
      }
      checkout.error = error instanceof Error ? error.message : "Venmo payment failed.";
      checkout.isProcessing = false;
    }
  };

  const expressStyle = window.MerchelloExpressConfig || { buttonHeight: 44, borderRadius: 6 };
  const button = document.createElement("button");
  button.type = "button";
  button.className = "w-full font-semibold text-white rounded-md transition-colors";
  button.style.height = `${expressStyle.buttonHeight}px`;
  button.style.backgroundColor = "#3D95CE";
  button.textContent = "Venmo";

  button.addEventListener("click", handleVenmoTokenize);
  container.appendChild(button);

  // Resume mobile web fallback redirect return if Venmo already returned a tokenization result in the URL hash
  if (typeof venmoInstance.hasTokenizationResult === "function" && venmoInstance.hasTokenizationResult()) {
    await handleVenmoTokenize();
  }
}

window.MerchelloExpressAdapters = window.MerchelloExpressAdapters || {};
window.MerchelloExpressAdapters["braintree"] = braintreeExpressAdapter;
window.MerchelloExpressAdapters["braintree:paypal"] = braintreeExpressAdapter;
window.MerchelloExpressAdapters["braintree:applepay"] = braintreeExpressAdapter;
window.MerchelloExpressAdapters["braintree:googlepay"] = braintreeExpressAdapter;
window.MerchelloExpressAdapters["braintree:venmo"] = braintreeExpressAdapter;

export default braintreeExpressAdapter;
