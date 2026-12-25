import type { ApiFailureInfo } from "../api/checkout-api.js";
import type {
  AddressDto,
  ExpressCheckoutConfigDto,
  ExpressCheckoutLayout,
  ExpressCheckoutMethodDto,
  ExpressQuoteRequestDto,
  ExpressQuoteResponseDto,
  PaymentFormFieldDto,
  PaymentMethodDto,
  PaymentSessionResultDto,
  ProcessPaymentResultDto,
} from "./checkout.types.js";

export interface VaultSettings {
  savePaymentMethod: boolean;
  setAsDefaultMethod: boolean;
}

export interface PaymentAddressContext {
  firstName: string;
  lastName: string;
  name: string;
  line1: string;
  line2: string;
  city: string;
  region: string;
  postalCode: string;
  countryCode: string;
  phone: string;
  // Aliases supported by legacy/external adapters
  address1?: string;
  address2?: string;
  addressOne?: string;
  addressTwo?: string;
  townCity?: string;
  zip?: string;
  country?: string;
}

/**
 * The server's answer to a charge, plus what the client knows about the request. `httpStatus` is 0 when no answer
 * came back.
 */
export interface ChargeResult extends ProcessPaymentResultDto, ApiFailureInfo {}

/**
 * Tells the checkout what happened to a charge, so it knows whether the same idempotency key must be used again.
 * An adapter that sends its charge with `postCharge()` does this already.
 */
export interface ChargeTracking {
  onChargeSent?: () => void;
  onChargeAnswered?: (result: ChargeResult) => void;
}

export interface PaymentSubmitOptions extends ChargeTracking {
  invoiceId?: string;
  email?: string;
  customerEmail?: string;
  customerName?: string;
  returnUrl?: string;
  billingAddress?: PaymentAddressContext | null;
  shippingAddress?: PaymentAddressContext | null;
  shippingMethod?: string;
  productCode?: string;
  savePaymentMethod?: boolean;
  setAsDefaultMethod?: boolean;
  idempotencyKey?: string;
  acceptedTerms?: boolean;
  acceptedRecurringBilling?: boolean;
}

export interface PaymentCustomerContext {
  email: string;
  billingAddress: PaymentAddressContext | null;
  shippingAddress: PaymentAddressContext | null;
  currency: string;
  amount: number;
  invoiceId: string | null;
  isDigitalOnly: boolean;
  storeName: string;
  billingPhoneRequired: boolean;
  acceptedTerms?: boolean;
  acceptedRecurringBilling?: boolean;
  quoteTotal?: number | null;
  /** The order total on the page, before gift cards. Send it with a payment, so that no other total is charged. */
  orderTotalShown?: number;
  orderCurrencyShown?: string;
}

export interface PaymentAdapterConfig {
  name?: string;
  supportsStandard?: boolean;
  supportsExpress?: boolean;
}

export interface PaymentTokenizeResult {
  success: boolean;
  nonce?: string;
  paymentIntentId?: string;
  status?: string;
  type?: string;
  details?: unknown;
  bin?: string;
  deviceData?: string;
  isButtonFlow?: boolean;
  error?: string;
  errorMessage?: string;
  errorCode?: string;
}

export interface IMerchelloPaymentAdapter {
  config?: PaymentAdapterConfig;
  render(
    container: HTMLElement,
    session: PaymentSessionResultDto,
    hostOrContext?: PaymentHostApi | Record<string, unknown>,
  ): Promise<void> | void;
  submit(invoiceId: string, options?: PaymentSubmitOptions): Promise<ChargeResult>;
  tokenize?(): Promise<PaymentTokenizeResult>;
  tokenizeWithVerification?(options?: PaymentSubmitOptions): Promise<PaymentTokenizeResult>;
  /**
   * Re-reads the payment session from the provider after the server changed it (e.g. "save payment method"),
   * keeping whatever the shopper has typed. Adapters without it get a freshly created session instead.
   * Must reject when the mounted form could not pick the change up.
   */
  refreshSession?(): Promise<void>;
  teardown?(methodAlias?: string): Promise<void> | void;
}

export interface ExpressCustomerAddress {
  line1: string;
  line2: string;
  city: string;
  region: string;
  postalCode: string;
  countryCode: string;
}

export interface ExpressCustomerData {
  email: string;
  fullName: string;
  phone: string;
  shippingAddress: ExpressCustomerAddress | null;
  billingAddress: ExpressCustomerAddress | null;
}

export interface ExpressProcessResult {
  success: boolean;
  stale?: boolean;
  redirectUrl?: string;
  invoiceId?: string;
  hasPostPurchaseOffers?: boolean;
  errorMessage?: string;
}

export interface ExpressProcessOptions {
  deferRedirect?: boolean;
  /** The total the wallet showed when the shopper approved it. The server does not charge more than the shopper approved. */
  approvedTotal?: number;
  approvedCurrency?: string;
}

export interface ExpressRefusal {
  errorMessage?: string | null;
  errorMessageKey?: string | null;
  /** The new total, when the order costs more than the wallet showed. */
  formattedTotal?: string | null;
  total?: number | null;
  currency?: string | null;
}

export interface ExpressHostApi {
  isProcessing: boolean;
  error: string | null;
  basketId?: string;
  config: ExpressCheckoutConfigDto | null;
  processExpressCheckout(
    providerAlias: string,
    methodAlias: string,
    paymentToken: string,
    customerData: ExpressCustomerData,
    providerData?: Record<string, unknown>,
    options?: ExpressProcessOptions,
  ): Promise<ExpressProcessResult>;
  quoteExpressCheckout(request: ExpressQuoteRequestDto): Promise<ExpressQuoteResponseDto>;
  getFormAddressFallback?(): { email: string; shippingAddress: AddressDto | null; billingAddress: AddressDto | null };
  setError?(message: string | null): void;
  /** The shopper's own choice about marketing, when there is one. */
  readonly acceptsMarketing?: boolean;
  /** For a wallet that pays in the browser: saves what the page still holds before the order is made. */
  saveBeforeOrder?(): Promise<void>;
  /** When the order costs more than the wallet showed, shows it as it is now and returns the message for the shopper. */
  showNewTotal?(refusal: ExpressRefusal): Promise<string | null>;
}

export interface ExpressAdapterLayoutUpdate {
  layout: ExpressCheckoutLayout;
  hasOtherActiveProviders: boolean;
}

export interface IMerchelloExpressAdapter {
  config?: PaymentAdapterConfig;
  render(
    container: HTMLElement,
    methodOrConfig: ExpressCheckoutMethodDto | ExpressCheckoutConfigDto,
    configOrContext: ExpressCheckoutConfigDto | Record<string, unknown>,
    checkout?: ExpressHostApi,
  ): Promise<void> | void;
  updateLayout?(options: ExpressAdapterLayoutUpdate): void;
  teardown?(methodAlias?: string): Promise<void> | void;
  teardownAll?(): Promise<void> | void;
}

export interface PaymentFlowOptions {
  containerId?: string;
  onReady?: (session: PaymentSessionResultDto) => void;
  onError?: (error: Error) => void;
}

export interface PaymentHostApi {
  /**
   * Optional API origin (e.g. "https://api.example.com") for cross-origin SPA hosts reusing Merchello payment adapters.
   * When omitted, relative "/api/merchello/..." paths are requested against the current origin.
   */
  apiBaseUrl?: string;
  /**
   * Active multi-store key propagated as the X-Merchello-Store header on checkout API requests.
   */
  storeKey?: string | null;
  /**
   * Store-scoped checkout base path (e.g. "/checkout" or "/uk/checkout").
   */
  checkoutBaseUrl?: string | null;
  /**
   * Store-scoped storefront home path (e.g. "/" or "/uk").
   */
  storeHomeUrl?: string | null;
  IntegrationType: {
    Redirect: number;
    HostedFields: number;
    Widget: number;
    DirectForm: number;
  };
  currentSession: PaymentSessionResultDto | null;
  currentAdapter: IMerchelloPaymentAdapter | null;
  invoiceId?: string | null;
  customerEmail?: string;
  billingAddress?: PaymentAddressContext | null;
  isProcessing?: boolean;
  error?: string | null;
  escapeHtml(str: string | null | undefined): string;
  isValidRedirectUrl(url: string, options?: { allowExternal?: boolean }): boolean;
  safeRedirect(url: string, options?: { fallback?: string; allowExternal?: boolean }): void;
  getVaultSettings(): VaultSettings;
  getCustomerContext(): PaymentCustomerContext;
  flushPendingCheckoutData?(): Promise<boolean>;
  /** Why the server made no order for a widget, in the shopper's language. A changed total is then also on the page. */
  describeWidgetRefusal?(refusal: WidgetOrderRefusal): Promise<string | null>;
  /**
   * Acquires the checkout submission lock when a widget-owned payment flow (PayPal, Shop Pay, Braintree local)
   * initiates capture/confirmation outside CheckoutEngine.submitOrder(). Returns false if another submission is active.
   */
  beginExternalSubmit?(): boolean;
  /**
   * Identifies the payment that beginExternalSubmit() started. Undefined when none is running.
   */
  externalSubmitId?: number;
  /**
   * Releases the submission lock acquired via beginExternalSubmit() when the flow ends without redirecting.
   * @param id The externalSubmitId read right after beginExternalSubmit(). The call then does nothing when the shopper
   * gave that payment up, because another one may be running by now. Without it, the running payment ends.
   */
  endExternalSubmit?(id?: number): void;
  fetchWithTimeout(url: string, options?: RequestInit, timeoutMs?: number): Promise<Response>;
  loadScript(src: string): Promise<void>;
  handlePaymentFlow(session: PaymentSessionResultDto, options?: PaymentFlowOptions): Promise<void>;
  submitPayment(invoiceId: string, options?: PaymentSubmitOptions): Promise<ChargeResult>;
  teardownCurrentAdapter(invalidateSequence?: boolean): Promise<void>;
  createFormFields(fields: PaymentFormFieldDto[]): DocumentFragment;
  collectFormData(fields: PaymentFormFieldDto[]): Record<string, string>;
  validateFormData(fields: PaymentFormFieldDto[]): { isValid: boolean; errors: Record<string, string> };
  displayErrors(errors: Record<string, string>): void;
  clearErrors(): void;
  getMethodIcon(method: PaymentMethodDto): string;
  getMethodStyle(method: PaymentMethodDto, isSelected?: boolean): string;
}

export interface WidgetOrderRefusal {
  errorMessage?: string | null;
  errorMessageKey?: string | null;
  /** The new total, when the order was refused because of it. */
  formattedTotal?: string | null;
  orderTotal?: number | null;
  orderCurrency?: string | null;
}

export interface MerchelloCheckoutPublicApi {
  on(eventName: string, handler: (payload: Record<string, unknown>, name?: string) => void): () => void;
  onAny(handler: (eventName: string, payload: Record<string, unknown>) => void): () => void;
  off(eventName: string, handler?: (payload: Record<string, unknown>) => void): void;
  emit(eventName: string, payload?: Record<string, unknown>): void;
  hasEmitted(eventName: string): boolean;
  mapToGA4Item?(item: Record<string, unknown>, index?: number): Record<string, unknown>;
  mapToMetaContents?(items: Record<string, unknown>[]): Record<string, unknown>[];
  getContentIds?(items: Record<string, unknown>[]): string[];
  getTotalQuantity?(items: Record<string, unknown>[]): number;
  engine?: unknown;
  registerAdapter?: (key: string, adapter: IMerchelloPaymentAdapter) => void;
  registerExpressAdapter?: (key: string, adapter: IMerchelloExpressAdapter) => void;
}

declare global {
  interface Window {
    MerchelloCheckout?: MerchelloCheckoutPublicApi;
    MerchelloSinglePageAnalytics?: Record<string, (...args: unknown[]) => void>;
    MerchelloPayment?: PaymentHostApi;
    MerchelloPaymentAdapters?: Record<string, IMerchelloPaymentAdapter>;
    MerchelloExpressAdapters?: Record<string, IMerchelloExpressAdapter>;
    MerchelloExpressConfig?: {
      buttonHeight: number;
      borderRadius: number;
      layout?: ExpressCheckoutLayout | string;
    };
    merchelloCheckoutData?: Record<string, unknown>;
    merchelloStore?: {
      storeId?: string | null;
      storeKey?: string | null;
      pathPrefix?: string | null;
      homeUrl?: string | null;
      basketUrl?: string | null;
      checkoutUrl?: string | null;
    };
    __merchelloScriptPromises?: Map<string, Promise<void>>;
  }
}
