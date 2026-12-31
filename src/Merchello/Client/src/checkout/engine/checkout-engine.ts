import {
  type ApiResultBase,
  type ExpressProcessPayload,
  type InitializeCheckoutPayload,
  type InitializeCheckoutResponse,
  CheckoutApiClient,
  checkoutApi,
  resolveCheckoutBaseUrl,
  resolveCheckoutRedirectUrl,
} from "../api/checkout-api.js";
import { ConnectionLostError } from "../api/connection-lost-error.js";
import { checkPaymentSession, getPaymentHold, releasePaymentHold, startCheckoutPayment } from "../api/payment-session-check.js";
import type {
  CheckoutPaymentOptionsDto,
  AddressDto,
  CheckoutBasketDto,
  CheckoutEngineState,
  CheckoutInitialPayload,
  CheckoutLineItemDto,
  CheckoutShippingOptionDto,
  CheckoutStateDto,
  ExpressCheckoutConfigDto,
  ExpressQuoteRequestDto,
  ExpressQuoteResponseDto,
  PaymentMethodDto,
  PaymentSessionResultDto,
  ShippingGroupDto,
  StorefrontSavedMethodDto,
  UpsellProductDto,
  UpsellSuggestionDto,
} from "../types/checkout.types.js";
import type {
  ChargeResult,
  ExpressCustomerData,
  ExpressHostApi,
  ExpressProcessOptions,
  ExpressProcessResult,
  ExpressRefusal,
  IMerchelloPaymentAdapter,
  PaymentAddressContext,
  PaymentCustomerContext,
  VaultSettings,
  WidgetOrderRefusal,
} from "../types/payment-adapter.types.js";
import { emitCheckoutEvent, ensureCheckoutPublicApi } from "./analytics-bridge.js";
import {
  type OrderTotalCorrection,
  type OrderTotalRefusal,
  correctAmountLeft,
  correctOrderTotal,
  getOrderTotalCorrection,
  getOrderTotalShown,
} from "./order-total.js";
import { IntegrationType, PaymentHost, installGlobalPaymentHost } from "./payment-host.js";
import { PaymentRefusedError } from "./payment-refused-error.js";
import { UnconfirmedPaymentError } from "./unconfirmed-payment-error.js";
import { WalletTotals } from "./wallet-totals.js";
import { getChargeOutcome, runCharge } from "../utils/charge-result.js";
import {
  formatCurrency,
  getCurrencyDecimalPlaces,
  toStripeMinorUnits,
  validateDeliveryDateSelection,
} from "../utils/formatting.js";
import { PaymentAttempts } from "../utils/payment-attempts.js";
import { createIdempotencyKey, escapeHtml, safeRedirect, sanitizeRichHtml } from "../utils/security.js";
import {
  hasCompleteAddress,
  isValidEmail,
  mergeAddressDto,
  validateAddressFields,
  validateSingleAddressField,
} from "../utils/validation.js";

const PAYMENT_CONTAINER_IDS: Record<number, string> = {
  [IntegrationType.HostedFields]: "hosted-fields-container",
  [IntegrationType.Widget]: "widget-container",
  [IntegrationType.DirectForm]: "direct-form-container",
};

/** Longer than a normal 3D Secure or wallet approval. Only then does the page offer to stop waiting. */
const STUCK_PAYMENT_DELAY_MS = 60_000;

/** The server also refuses a payment with this key, when the total is not the one this page showed. */
const TOTAL_CHANGED_KEY = "checkout.totalChangedPayAgain";

function getReturnUrl(): string {
  return `${window.location.origin}${resolveCheckoutBaseUrl()}/return`;
}

function getCancelUrl(): string {
  return `${window.location.origin}${resolveCheckoutBaseUrl()}/cancel`;
}

function getConfirmationUrl(invoiceId: string): string {
  return `${resolveCheckoutBaseUrl()}/confirmation/${invoiceId}`;
}

function splitFullName(fullName: string): { firstName: string; lastName: string } {
  const parts = fullName.trim().split(/\s+/).filter(Boolean);
  if (parts.length === 0) {
    return { firstName: "", lastName: "" };
  }
  return {
    firstName: parts[0],
    lastName: parts.slice(1).join(" "),
  };
}

function toPaymentAddressContext(address: AddressDto): PaymentAddressContext {
  const { firstName, lastName } = splitFullName(address.name);
  return {
    firstName,
    lastName,
    name: address.name,
    line1: address.addressOne,
    line2: address.addressTwo,
    city: address.townCity,
    region: address.regionCode || address.countyState,
    postalCode: address.postalCode,
    countryCode: address.countryCode,
    phone: address.phone,
    address1: address.addressOne,
    address2: address.addressTwo,
    addressOne: address.addressOne,
    addressTwo: address.addressTwo,
    townCity: address.townCity,
    zip: address.postalCode,
    country: address.countryCode,
  };
}

function getPaymentMethodKey(method: PaymentMethodDto): string {
  return `${method.providerAlias}:${method.methodAlias || ""}`;
}

function isAbortError(error: unknown): boolean {
  return error instanceof DOMException && error.name === "AbortError";
}

/** What the Pay button shows. */
interface AmountDue {
  amount: number;
  currency: string;
  formatted: string;
}

function extractDetailedError(response: ApiResultBase, fallback: string): string {
  if (response.errors && typeof response.errors === "object") {
    const details = Object.values(response.errors)
      .filter((v): v is string => typeof v === "string" && v.trim().length > 0)
      .map((v) => v.trim());
    if (details.length > 0) {
      return details.join(" ");
    }
  }
  return response.errorMessage || response.message || fallback;
}

function createInitialLookupState(): CheckoutEngineState["shippingLookup"] {
  return {
    query: "",
    suggestions: [],
    isLoading: false,
    error: "",
    isOpen: false,
    activeIndex: -1,
    sessionId: createIdempotencyKey("addr"),
  };
}

function extractShippingSelections(groups: ShippingGroupDto[], existing: Record<string, string>): Record<string, string> {
  const selections: Record<string, string> = {};
  for (const group of groups) {
    if (
      group.selectedShippingOptionId &&
      group.shippingOptions.some((o) => o.selectionKey === group.selectedShippingOptionId)
    ) {
      selections[group.groupId] = group.selectedShippingOptionId;
    } else if (existing[group.groupId] && group.shippingOptions.some((o) => o.selectionKey === existing[group.groupId])) {
      selections[group.groupId] = existing[group.groupId];
    } else if (group.shippingOptions.length > 0) {
      selections[group.groupId] = group.shippingOptions[0].selectionKey;
    }
  }
  return selections;
}

function extractDeliveryDates(
  groups: ShippingGroupDto[],
  existing: Record<string, string>,
  selections?: Record<string, string>,
): Record<string, string> {
  const dates: Record<string, string> = {};
  for (const group of groups) {
    const selectedKey = selections?.[group.groupId] ?? group.selectedShippingOptionId;
    const selectedOption = selectedKey
      ? group.shippingOptions.find((o) => o.selectionKey === selectedKey)
      : undefined;
    if (selectedOption && !selectedOption.allowsDeliveryDateSelection) {
      continue;
    }
    const raw = group.selectedDeliveryDate || existing[group.groupId];
    if (raw) {
      dates[group.groupId] = raw.includes("T") ? raw.slice(0, 10) : raw;
    }
  }
  return dates;
}

function resolveSavedMethodAlias(saved: StorefrontSavedMethodDto): string | null {
  const raw = typeof saved.methodType === "number" ? saved.methodType : String(saved.methodType ?? "").trim().toLowerCase();
  if (raw === 0 || raw === "0" || raw === "card" || raw === "cards") {
    return "cards";
  }
  if (raw === 1 || raw === "1" || raw === "paypal") {
    return "paypal";
  }
  if (raw === 2 || raw === "2" || raw === "bankaccount" || raw === "bank_account") {
    return "bank_account";
  }
  return null;
}

/** `stage` and `message` are the names of earlier versions. */
function emitErrorEvent(errorType: string, step: "payment" | "checkout", message: string): void {
  emitCheckoutEvent("checkout:error", { error_type: errorType, error_message: message, step, stage: step, message });
}

/** An adapter that gets an answer reports it on the page, where the shopper may be busy with the next payment. */
function leaveGivenUpWalletWaiting(): Promise<never> {
  return new Promise(() => undefined);
}

export class CheckoutEngine extends EventTarget {
  private _state: CheckoutEngineState;
  private readonly _api: CheckoutApiClient;
  private readonly _paymentHost: PaymentHost;

  private _shippingAbort: AbortController | null = null;
  private _shippingRegionsAbort: AbortController | null = null;
  private _billingRegionsAbort: AbortController | null = null;
  private _lookupAbort: Record<"shipping" | "billing", AbortController | null> = {
    shipping: null,
    billing: null,
  };
  private _passwordAbort: AbortController | null = null;
  private _hasTouchedAcceptsMarketing = false;
  private _termsAbort: AbortController | null = null;
  private _upsellsAbort: AbortController | null = null;

  private _shippingRequestId = 0;
  private _paymentInitRequestId = 0;
  private _expressRequestId = 0;
  private _slowShippingTimer: number | null = null;
  private _postalDebounceTimer: number | null = null;
  private _paymentReinitTimer: number | null = null;
  private _passwordDebounceTimer: number | null = null;
  private _announceTimer: number | null = null;
  private _emailCaptureTimer: number | null = null;
  private _orderNotesDebounceTimer: number | null = null;
  private _orderNotesDirty = false;
  /** Counts the changes of the notes made here, so an older answer of the server does not replace them. */
  private _orderNotesEdits = 0;
  private _savedDeliveryInstructions: string | null = null;
  private _lookupDebounceTimers: Record<"shipping" | "billing", number | null> = {
    shipping: null,
    billing: null,
  };
  private _termsCache = new Map<string, string>();
  private _trackedImpressions = new Set<string>();
  private _initializedDefaultBumpProducts = new Set<string>();
  private _lastCapturedEmail = "";
  /** While signing in, the notes in the customer's own basket count, and not the ones on the page. */
  private _isReadingBasketOfMember = false;
  /** The page opened with details that were typed before. Somebody else can have left them on a shared computer. */
  private _hasEarlierDetails = false;
  /** The shopper filled in or changed who or where they are. A country, region or postcode alone is only for the price. */
  private _hasTypedAddress = false;
  private _lastCapturedAddressHash = "";
  private _addressSaveError = "";
  private _basketWriteQueue: Promise<void> = Promise.resolve();
  private _pendingBasketWrites = 0;
  /** Basket writes asked for during a payment. They run when it ends: the server cancels the invoice for most of them. */
  private _heldBasketWrites: Array<() => void> = [];
  private _hasHeldDetails = false;
  private _isShippingQuoteHeld = false;
  private _isFormReloadHeld = false;
  private _isSavingShipping = false;
  /** Counts the delivery changes made here, and the last one the server accepted. */
  private _deliveryEdits = 0;
  private _savedDeliveryEdits = 0;
  private _isExpressPress = false;
  private _isWalletRecovering = false;
  /** True from the moment a card form is dropped until its empty replacement has been explained. */
  private _isCardFormReplaced = false;
  /** The payment form still has to be loaded, but could not be: the next change of the order tries again. */
  private _isFormReloadDue = false;
  private _paymentFormNotice = "";
  /** Why the last payment did not go through. It stays on screen when the payment form reloads. */
  private _paymentFailure: { message: string; explainsReload: boolean } | null = null;
  /** The total shown when the server last said that the open payment session is out of date. */
  private _outdatedSessionTotal: string | null = null;
  private _canPayAnotherWay = false;
  private _hasGivenUpPayment = false;
  private readonly _paymentAttempts = new PaymentAttempts();
  private _isReleasingHold = false;
  private _hasBuyerStarted = false;
  private _isStartingBuyerPayment = false;
  private _holdRequestId = 0;
  private _wasPaying = false;
  /** Changes when a payment starts or is given up, so a late answer cannot disturb the next one. */
  private _paymentAttempt = 0;
  private _isExternalSubmit = false;
  private _stuckPaymentTimer: number | null = null;
  private _canStopWaiting = false;
  /** The contact, address and delivery details the current payment session or invoice was created for. */
  private _paymentDetailsKey: string | null = null;
  private _isBillingTaxAddressDirty = false;
  private readonly _touchedAddressFields = new Set<string>();
  private _scopedGeneralError: { message: string; scope: "shipping" | "payment" } | null = null;
  private _lastUpsellCountryCode = "";
  private _lastUpsellCurrency = "";
  private _expressError: string | null = null;
  private readonly _walletTotals = new WalletTotals();
  private _orderTotalCorrection: OrderTotalCorrection | null = null;
  private _isExpressProcessing = false;
  private _isExpressRequestInFlight = false;
  private _isDisposed = false;
  private readonly _defaultCountry: string;
  private readonly _defaultRegion: string;

  constructor(
    initial: CheckoutInitialPayload,
    api: CheckoutApiClient = checkoutApi,
    paymentHost?: PaymentHost,
  ) {
    super();
    this._api = api;
    this._paymentHost = paymentHost ?? new PaymentHost();
    this._paymentHost.translate = (key, fallback, ...args) => this.t(key, fallback, ...args);
    if (initial.storeKey) {
      this._paymentHost.storeKey = initial.storeKey;
    }
    if (initial.checkoutBaseUrl) {
      this._paymentHost.checkoutBaseUrl = initial.checkoutBaseUrl;
    }
    if (initial.storeHomeUrl) {
      this._paymentHost.storeHomeUrl = initial.storeHomeUrl;
    }

    const dto = initial.state;
    const defaultCountry = (dto.defaultCountryCode || initial.shippingCountries[0]?.code || "US").toUpperCase();
    const defaultRegion = dto.defaultRegionCode ?? "";
    this._defaultCountry = defaultCountry;
    this._defaultRegion = defaultRegion;
    const requiresShipping = dto.isDigitalOnly ? false : dto.requiresShipping !== false;

    // In pickup mode the session's shipping address is the pickup location, not the shopper's own. Never seed
    // the delivery form from it, or switching back to Ship would show (and submit) the store's address.
    const isInitialPickup = requiresShipping && dto.fulfillmentMode === "pickup";

    // Delivery-first hydration: shippingAddress is primary; fallback to billingAddress when mirrored.
    const rawShipping = isInitialPickup
      ? null
      : dto.shippingAddress?.addressOne || dto.shippingAddress?.countryCode
        ? dto.shippingAddress
        : dto.shippingSameAsBilling
          ? dto.billingAddress
          : dto.shippingAddress;
    const rawBilling = dto.billingAddress?.addressOne || dto.billingAddress?.countryCode
      ? dto.billingAddress
      : dto.shippingSameAsBilling && !isInitialPickup
        ? dto.shippingAddress
        : dto.billingAddress;

    const shippingAddress = mergeAddressDto(rawShipping, defaultCountry, defaultRegion);
    const billingAddress = mergeAddressDto(rawBilling, defaultCountry, defaultRegion);
    const shippingSelections = extractShippingSelections(dto.shippingGroups, dto.selectedShippingOptions);
    const deliveryDates = extractDeliveryDates(dto.shippingGroups, dto.selectedDeliveryDates, shippingSelections);

    const standardMethods = (dto.paymentMethods ?? []).filter((m) => !m.isExpressCheckout && m.showInCheckout !== false);
    const normalizedGuestPolicy: "AllowGuest" | "RequireAccount" | "GuestOnly" =
      dto.guestCheckoutPolicy === "RequireAccount" || dto.guestCheckoutPolicy === "GuestOnly"
        ? dto.guestCheckoutPolicy
        : "AllowGuest";
    const initialHasSubscriptions = dto.basket.lineItems.some((li) => Boolean(li.isSubscription));
    const initialRequiresAccount =
      dto.hasDigitalProducts || initialHasSubscriptions || normalizedGuestPolicy === "RequireAccount";
    const initialIsGuestOnly = normalizedGuestPolicy === "GuestOnly" && !initialRequiresAccount;
    const effectiveIsLoggedIn = initialIsGuestOnly ? false : dto.isLoggedIn;
    const effectiveMemberEmail = initialIsGuestOnly ? null : (dto.memberEmail ?? null);
    const savedMethods = initialIsGuestOnly ? [] : (dto.savedPaymentMethods ?? []);
    const defaultSaved = effectiveIsLoggedIn
      ? savedMethods.find((m) => m.isDefault && !m.isExpired) ?? savedMethods.find((m) => !m.isExpired) ?? null
      : null;

    const initialPaymentKey = !defaultSaved && standardMethods.length > 0 ? getPaymentMethodKey(standardMethods[0]) : "";
    const initialExpressCountry = (
      dto.expressConfig?.countryCode ||
      dto.expressConfig?.country ||
      shippingAddress.countryCode ||
      defaultCountry
    ).toUpperCase();
    const initialExpressConfig: ExpressCheckoutConfigDto | null = dto.expressConfig
      ? {
          ...dto.expressConfig,
          countryCode: initialExpressCountry,
          country: initialExpressCountry,
          isDigitalOnly: dto.expressConfig.isDigitalOnly ?? dto.isDigitalOnly,
          requiresShipping: dto.expressConfig.requiresShipping ?? requiresShipping,
        }
      : null;

    const initialFulfillmentMode: "ship" | "pickup" = isInitialPickup ? "pickup" : "ship";
    const initialPickupLocations = requiresShipping ? (dto.pickupLocations ?? []) : [];
    const initialHasPickupLocations =
      requiresShipping && (dto.hasPickupLocations ?? initialPickupLocations.length > 0);
    const initialSelectedPickupWarehouseId =
      initialFulfillmentMode === "pickup" ? (dto.selectedPickupWarehouseId ?? null) : null;

    this._state = {
      phase: "idle",
      stateVersion: dto.stateVersion || "",
      basket: dto.basket,
      shippingCountries: initial.shippingCountries,
      billingCountries: initial.billingCountries,
      shippingRegions: [],
      billingRegions: [],
      isLoadingShippingRegions: false,
      isLoadingBillingRegions: false,
      shippingGroups: dto.shippingGroups ?? [],
      shippingSelections,
      deliveryDates,
      fulfillmentMode: initialFulfillmentMode,
      hasPickupLocations: initialHasPickupLocations,
      selectedPickupWarehouseId: initialSelectedPickupWarehouseId,
      pickupLocations: initialPickupLocations,
      isUpdatingFulfillmentMode: false,
      isShippingLoading: false,
      showSlowShippingMessage: false,
      shippingError: null,
      hasCalculatedShipping: (dto.shippingGroups ?? []).length > 0 || !requiresShipping,
      email: effectiveMemberEmail || dto.email || "",
      acceptsMarketing: dto.acceptsMarketing ?? false,
      requireMarketingDoubleOptIn: Boolean(dto.requireMarketingDoubleOptIn),
      shippingAddress,
      billingAddress,
      billingSameAsShipping:
        !requiresShipping || initialFulfillmentMode === "pickup" ? false : dto.shippingSameAsBilling !== false,
      isLoggedIn: effectiveIsLoggedIn,
      memberEmail: effectiveMemberEmail,
      hasDigitalProducts: dto.hasDigitalProducts,
      requiresShipping,
      isDigitalOnly: dto.isDigitalOnly,
      isAgentCheckout: dto.isAgentCheckout === true,
      hasActiveCodeDiscounts: dto.hasActiveCodeDiscounts,
      isBillingPhoneRequired: dto.billingPhoneRequired,
      guestCheckoutPolicy: normalizedGuestPolicy,
      companyFieldMode:
        dto.companyFieldMode === "Hidden" || dto.companyFieldMode === "Required"
          ? dto.companyFieldMode
          : "Optional",
      showAddressTwoField: dto.showAddressTwoField ?? true,
      showMarketingOptIn: dto.showMarketingOptIn ?? true,
      defaultMarketingOptIn: Boolean(dto.defaultMarketingOptIn),
      showGiftCardInput: dto.showGiftCardInput ?? true,
      showOrderNotes: Boolean(dto.showOrderNotes),
      showDeliveryInstructions: Boolean(dto.showDeliveryInstructions),
      showGiftOptions: Boolean(dto.showGiftOptions),
      customerNote: dto.customerNote ?? "",
      deliveryInstructions: dto.deliveryInstructions ?? "",
      isGift: Boolean(dto.isGift),
      giftMessage: dto.giftMessage ?? "",
      isSavingOrderNotes: false,
      orderNotesError: "",
      isSimpleMode: dto.isSimpleMode,
      currencyDecimalPlaces: dto.currencyDecimalPlaces ?? 2,
      orderTerms: initial.orderTerms,
      acceptedTerms: false,
      acceptedRecurringBilling: false,
      storeName: initial.storeName || "Store",
      culture: initial.culture || "en",
      strings: initial.strings ?? {},

      isSignInPanelOpen: false,
      signInPassword: "",
      isSigningIn: false,
      signInError: "",
      showForgotPasswordHint: false,
      createAccount: initialRequiresAccount && !effectiveIsLoggedIn,
      newAccountPassword: "",
      isValidatingPassword: false,
      isPasswordValid: false,
      passwordErrors: [],
      isForgotPasswordModalOpen: false,
      isForgotPasswordLoading: false,
      isForgotPasswordSuccess: false,
      forgotPasswordError: "",

      addressLookupConfig: dto.addressLookup ?? { isEnabled: false },
      shippingLookup: createInitialLookupState(),
      billingLookup: createInitialLookupState(),

      discountCodeInput: "",
      isApplyingDiscount: false,
      removingDiscountId: null,
      discountError: "",
      discountSuccess: "",
      discountWarnings: [],
      pendingDiscountCode: dto.pendingDiscountCode ?? dto.basket.pendingDiscountCode ?? null,
      dismissedPendingDiscountCode: null,

      giftCardCodeInput: "",
      giftCardPinInput: "",
      showGiftCardPinInput: false,
      isApplyingGiftCard: false,
      removingGiftCardId: null,
      giftCardError: "",
      giftCardSuccess: "",
      appliedGiftCards: dto.appliedGiftCards ?? [],
      giftCardTotal: dto.giftCardTotal ?? 0,
      formattedGiftCardTotal: dto.formattedGiftCardTotal ?? "",
      remainingBalanceDue: dto.remainingBalanceDue ?? dto.basket.displayTotal,
      formattedRemainingBalanceDue: dto.formattedRemainingBalanceDue ?? dto.basket.formattedDisplayTotal,
      isFullyCoveredByGiftCards: Boolean(dto.isFullyCoveredByGiftCards),
      availableStoreCredit: dto.availableStoreCredit ?? null,
      isApplyingStoreCredit: false,
      storeCreditError: "",
      storeCreditSuccess: "",

      savedAddresses: [],

      paymentMethods: standardMethods,
      savedPaymentMethods: savedMethods,
      canSavePaymentMethods: initialIsGuestOnly ? false : dto.canSavePaymentMethods,
      isPaymentLoading: false,
      isPaymentFormInitializing: false,
      paymentError: null,
      selectedPaymentMethodKey: initialPaymentKey,
      selectedSavedMethodId: defaultSaved?.id ?? null,
      savePaymentMethod: false,
      setAsDefaultMethod: false,
      paymentSession: null,
      invoiceId: null,
      isCreditLimitExceeded: false,
      expressConfig: initialExpressConfig,

      upsells: dto.upsells ?? { inline: [], interstitial: [], orderBump: [] },
      isInterstitialDismissed:
        !(dto.upsells?.interstitial ?? []).some((u) => u.products.length > 0 || Boolean(u.message?.trim())) ||
        CheckoutEngine._wasInterstitialDismissedFor(dto.basket.id),
      isInlineUpsellsCollapsed: false,
      selectedUpsellVariants: {},
      addingUpsellProductId: null,
      removingLineItemId: null,
      addedUpsellRootIds: [],

      isTermsModalOpen: false,
      termsModalTitle: "",
      termsModalHtml: "",
      isTermsLoading: false,
      isMobileSummaryExpanded: false,
      errors: {},
      generalError: "",
      recoveryNotice: dto.recoveryNotice ?? "",
      recoveryWarnings: dto.recoveryWarnings ?? [],
      announcement: "",
    };

    const initialEmail = (effectiveMemberEmail || dto.email || "").trim();
    if (isValidEmail(initialEmail)) {
      this._lastCapturedEmail = initialEmail;
    }
    this._hasEarlierDetails = [
      initialEmail,
      dto.customerNote,
      dto.deliveryInstructions,
      dto.giftMessage,
      ...[dto.shippingAddress, dto.billingAddress].flatMap((address) => [address?.name, address?.company, address?.addressOne, address?.townCity]),
    ].some((value) => Boolean(value?.trim()));

    this._paymentHost.setCallbacks({
      getVaultSettings: (): VaultSettings => ({
        savePaymentMethod: this._state.savePaymentMethod,
        setAsDefaultMethod: this._state.setAsDefaultMethod,
      }),
      getCustomerContext: (): PaymentCustomerContext => this.getPaymentCustomerContext(),
      flushPendingCheckoutData: (): Promise<boolean> => this._prepareWalletPayment(),
      describeWidgetRefusal: (refusal): Promise<string | null> => this._describeWidgetRefusal(refusal),
      beginExternalSubmit: (): boolean => this.beginExternalSubmit(),
      endExternalSubmit: (): void => this.endExternalSubmit(),
    });
    installGlobalPaymentHost(this._paymentHost);

    const publicApi = ensureCheckoutPublicApi();
    publicApi.engine = this;

    this._rememberWalletTotal(dto);
    this._lastUpsellCountryCode = shippingAddress.countryCode.toUpperCase();
    this._lastUpsellCurrency = (dto.basket.displayCurrencyCode || dto.basket.currency || "").toUpperCase();
  }

  public get state(): Readonly<CheckoutEngineState> {
    return this._state;
  }

  /**
   * Resolves a localized checkout UI string injected by ICheckoutLocalizationService,
   * falling back cleanly to the English default string and substituting {0}, {1}, ... placeholders.
   */
  public t(key: string, fallback: string, ...args: Array<string | number>): string {
    const raw = this._state.strings?.[key];
    let result = typeof raw === "string" && raw.trim().length > 0 ? raw : fallback;
    for (let i = 0; i < args.length; i++) {
      result = result.split(`{${i}}`).join(String(args[i]));
    }
    return result;
  }

  public formatPayButtonLabel(totalLabel: string): string {
    const template = this.t("checkout.payNow", "Pay {amount}");
    if (template.includes("{amount}")) {
      return template.replace("{amount}", totalLabel);
    }
    return `${template} ${totalLabel}`;
  }

  public get paymentHost(): PaymentHost {
    return this._paymentHost;
  }

  public get selectedPaymentMethod(): PaymentMethodDto | null {
    if (this._state.selectedSavedMethodId) {
      return null;
    }
    return (
      this._state.paymentMethods.find(
        (method) => getPaymentMethodKey(method) === this._state.selectedPaymentMethodKey,
      ) ?? null
    );
  }

  public get selectedSavedMethod(): StorefrontSavedMethodDto | null {
    if (!this._state.selectedSavedMethodId) {
      return null;
    }
    return this._state.savedPaymentMethods.find((m) => m.id === this._state.selectedSavedMethodId) ?? null;
  }

  public get selectedProviderAlias(): string | null {
    return (this.selectedSavedMethod ?? this.selectedPaymentMethod)?.providerAlias ?? null;
  }

  public get hasStockErrors(): boolean {
    return this._state.basket.errors.some((e) => e.isStockError);
  }

  public get allItemsShippable(): boolean {
    if (this.hasStockErrors) {
      return false;
    }
    if (!this._state.requiresShipping) {
      return true;
    }
    return !this._state.basket.errors.some((e) => e.isShippingError);
  }

  /** Why this order cannot be placed as it is, or empty. The one text for the payment box and for Pay. */
  public get availabilityProblem(): string {
    if (this.allItemsShippable) {
      return "";
    }
    if (this.isLocalPickup) {
      return this.t(
        "checkout.pickupNotPossibleSubmitError",
        "Your order cannot be picked up at this location. Choose another pickup location or delivery.",
      );
    }
    return this.hasStockErrors
      ? this.t(
          "checkout.outOfStockSubmitError",
          "One or more items in your order are out of stock or unavailable. Please remove them to continue.",
        )
      : this.t("checkout.unshippableSubmitError", "One or more items cannot be shipped to your selected address.");
  }

  public get allShippingSelected(): boolean {
    if (!this._state.requiresShipping) {
      return true;
    }
    if (this._state.shippingGroups.length === 0) {
      return false;
    }
    return this._state.shippingGroups.every(
      (g) => g.shippingOptions.length > 0 && Boolean(this._state.shippingSelections[g.groupId]),
    );
  }

  public get showInterstitial(): boolean {
    if (this._state.isInterstitialDismissed) return false;
    return this._state.upsells.interstitial.some(
      (u) => u.products.length > 0 || Boolean(u.message?.trim()),
    );
  }

  public get isZeroTotalOrder(): boolean {
    if (this.hasSubscriptionItems) {
      return false;
    }
    return !this._state.basket.isEmpty && (this._state.basket.total <= 0 || this._state.isFullyCoveredByGiftCards);
  }

  /**
   * True while the checkout of an agent is only shown. Whoever has its link may just look, and the agent can still pay it,
   * so nothing is saved and no payment session is opened by itself. The first press on Pay ends that.
   */
  public get isWaitingForBuyer(): boolean {
    return this._state.isAgentCheckout && !this._hasBuyerStarted;
  }

  public get isWidgetOwnedSubmit(): boolean {
    if (this.isZeroTotalOrder || this.isWaitingForBuyer) return false;
    const method = this.selectedPaymentMethod;
    if (!method || method.integrationType !== IntegrationType.Widget) {
      return false;
    }
    // If a Widget method dynamically resolved to Redirect (e.g. PayPal $0 trial vault setup),
    // render the standard submit button so submitOrder() validates mandatory consent first.
    const activeSession = this._state.paymentSession;
    if (
      activeSession &&
      activeSession.providerAlias === method.providerAlias &&
      (activeSession.methodAlias || "") === (method.methodAlias || "") &&
      activeSession.integrationType === IntegrationType.Redirect
    ) {
      return false;
    }
    return true;
  }

  /** Tells the shopper to enter the card again after the form was reloaded behind their back, or "". */
  public get paymentFormNotice(): string {
    return this._paymentFormNotice;
  }

  /** True when an earlier payment was never confirmed, and the shopper may choose to pay again. */
  public get canPayAnotherWay(): boolean {
    return this._canPayAnotherWay || this.isPaymentGivenUp;
  }

  /**
   * True from "Go back to my order" until the shopper chooses to pay another way. The first payment may still go
   * through, so nothing can start a second one before that choice.
   */
  public get isPaymentGivenUp(): boolean {
    return this._hasGivenUpPayment && !this.isZeroTotalOrder;
  }

  public get payAnotherWayWarning(): string {
    return this.t(
      "checkout.payAnotherWayWarning",
      "Only pay again if you're sure your earlier payment didn't go through. If both payments complete, you'll be charged twice until one of them is refunded.",
    );
  }

  /** The shopper accepted that their earlier payment might still go through too. */
  public async payAnotherWay(): Promise<void> {
    if (this._isPaying() || this._isReleasingHold || !this.canPayAnotherWay) {
      return;
    }
    this._canPayAnotherWay = false;
    this._holdRequestId++;
    this._isReleasingHold = true; // Not isPaymentLoading, which takes the payment form off the page
    this._notify();
    await this.refreshStateFromServer();
    if (this._state.basket.isEmpty) {
      // The earlier payment came through while the shopper was deciding
      this._isReleasingHold = false;
      if (!this._goToFinishedPayment()) {
        this._notify();
      }
      return;
    }
    let message: string | null;
    try {
      const hold = await releasePaymentHold();
      if (!hold.message) {
        this._paymentAttempts.onPayAnotherWay(hold.openPaymentKeys);
      }
      this._canPayAnotherWay = hold.canPayAnotherWay;
      this._hasGivenUpPayment = false; // From here the server knows best whether the first payment is still running
      message = hold.message ? this._translateReason(hold.message, hold.messageKey) : null;
    } catch {
      this._canPayAnotherWay = true;
      message = this._getCheckFailedMessage();
    }
    this._isReleasingHold = false;
    this._setExpressError(null);
    this._patch({ generalError: "", paymentError: message });
    if (message) {
      this.announce(message);
      return;
    }
    if (!this._state.paymentSession) {
      await this.initializeSelectedPaymentForm();
    }
  }

  /** After the server refused a payment: finds out whether an earlier payment is why, and what the shopper can do. */
  private async _loadPaymentHold(): Promise<void> {
    const requestId = ++this._holdRequestId;
    const hold = await getPaymentHold().catch(() => null);
    if (this._isDisposed || !hold || requestId !== this._holdRequestId) {
      return;
    }
    if (hold.openPaymentKeys && !this._isPaying()) {
      this._paymentAttempts.keepOnly(hold.openPaymentKeys);
    }
    if (hold.message) {
      this._replaceError(hold.message, this._translateReason(hold.message, hold.messageKey));
    }
    if (hold.canPayAnotherWay !== this._canPayAnotherWay) {
      this._canPayAnotherWay = hold.canPayAnotherWay;
      this._notify();
    }
  }

  /** The shopper's language for a reason from the server, or the server's own text when it has no known key. */
  private _translateReason(message: string, key: string | null | undefined): string {
    return key ? this.t(key, message) : message;
  }

  /** Swaps a server message that is on screen for its translation. Payment SDKs only pass on the server's text. */
  private _replaceError(message: string, translated: string): void {
    if (message === translated) {
      return;
    }
    if (this._expressError === message) {
      this._expressError = translated;
    }
    if (this._paymentFailure?.message === message) {
      this._paymentFailure = { ...this._paymentFailure, message: translated };
    }
    if (this._state.generalError === message || this._state.paymentError === message) {
      this._patch({
        generalError: this._state.generalError === message ? translated : this._state.generalError,
        paymentError: this._state.paymentError === message ? translated : this._state.paymentError,
      });
    }
  }

  /** True while a payment runs. The page then takes no edits, because they could not be part of that order. */
  public get isPaying(): boolean {
    return this._isPaying();
  }

  /** True when a payment has run for so long that its window may be gone without telling us. */
  public get canStopWaiting(): boolean {
    return this._canStopWaiting;
  }

  /**
   * The way out when a wallet or bank page never reports back. Like reloading the page, but nothing typed is lost.
   * A payment that still succeeds takes the shopper to the confirmation page.
   */
  public async stopWaitingForPayment(): Promise<void> {
    if (this._canStopWaiting) {
      this._hasGivenUpPayment = true;
      await this.recoverFromBfcache();
      if (this.isPaymentGivenUp) {
        this.announce(this.payAnotherWayWarning);
      }
    }
  }

  /** Shows why a wallet may not charge. The adapter reads the same reason, for a wallet that has its own window. */
  private _refuseWallet(message: string): false {
    this._paymentHost.error = message;
    this._patch({ paymentError: message });
    this.announce(message);
    return false;
  }

  /** The warning with the choice is on screen already. */
  private _refuseSecondPayment(): false {
    this._paymentHost.error = this.payAnotherWayWarning;
    this.announce(this.payAnotherWayWarning);
    return false;
  }

  public beginExternalSubmit(): boolean {
    if (this._isPaying()) {
      return this._refuseWallet(this.t("checkout.paymentInProgress", "Another payment is already in progress."));
    }
    if (this.isPaymentGivenUp) {
      return this._refuseSecondPayment();
    }
    // A wallet charges as soon as this returns true, so there is no time to save or check anything here. The wallet
    // has passed _checkMayCharge by now; this refuses when something changed after that.
    if (this.isWidgetOwnedSubmit && this._isWidgetPaymentUnsettled()) {
      this._refuseWallet(
        this.t(
          "checkout.savingLatestChanges",
          "We're saving your latest changes. You haven't been charged. Please try again in a moment.",
        ),
      );
      void this._recoverRefusedWallet();
      return false;
    }
    this._paymentHost.error = null;
    this._paymentAttempt++;
    this._isExternalSubmit = true;
    this._patch({ phase: "submitting", paymentError: null });
    this.announce(this.t("checkout.processingPayment", "Processing payment..."));
    return true;
  }

  public endExternalSubmit(): void {
    // A wallet the shopper gave up on can still end while the Pay button is busy with the next payment
    if (this._isExternalSubmit && this._state.phase === "submitting") {
      this._patch({ phase: "idle" });
    }
  }

  public get isBusy(): boolean {
    const s = this._state;
    return (
      s.phase === "submitting" ||
      s.phase === "redirecting" ||
      s.isShippingLoading ||
      s.isPaymentLoading ||
      this._isReleasingHold ||
      this._isStartingBuyerPayment ||
      s.isApplyingDiscount ||
      s.isApplyingGiftCard ||
      Boolean(s.removingDiscountId || s.removingGiftCardId || s.removingLineItemId) ||
      this._isSavingShipping ||
      this._isExpressBusy()
    );
  }

  public get isCompanyRequired(): boolean {
    return this._state.companyFieldMode === "Required";
  }

  public get visiblePendingDiscountCode(): string | null {
    const code = (this._state.basket?.pendingDiscountCode ?? this._state.pendingDiscountCode ?? "").trim();
    if (!code) {
      return null;
    }
    const alreadyApplied = (this._state.basket?.appliedDiscounts ?? []).some(
      (d) => d.code && d.code.trim().toLowerCase() === code.toLowerCase(),
    );
    if (alreadyApplied) {
      return null;
    }
    if (
      this._state.dismissedPendingDiscountCode &&
      this._state.dismissedPendingDiscountCode.toLowerCase() === code.toLowerCase()
    ) {
      return null;
    }
    return code;
  }

  public dismissPendingDiscountNotice(): void {
    const code = this.visiblePendingDiscountCode;
    if (!code) return;
    this._patch({ dismissedPendingDiscountCode: code });
  }

  public get isAccountRequired(): boolean {
    return (
      this._state.hasDigitalProducts ||
      this.hasSubscriptionItems ||
      this._state.guestCheckoutPolicy === "RequireAccount"
    );
  }

  public get isGuestOnlyMode(): boolean {
    return this._state.guestCheckoutPolicy === "GuestOnly" && !this.isAccountRequired;
  }

  public get isLocalPickup(): boolean {
    return this._state.requiresShipping && this._state.fulfillmentMode === "pickup";
  }

  public get hasRequiredAddressForPayment(): boolean {
    const s = this._state;
    const requireCompany = this.isCompanyRequired;
    if (!s.requiresShipping || this.isLocalPickup) {
      return hasCompleteAddress(s.billingAddress, s.isBillingPhoneRequired, requireCompany);
    }
    const needShippingPhone = s.billingSameAsShipping && s.isBillingPhoneRequired;
    if (!hasCompleteAddress(s.shippingAddress, needShippingPhone, requireCompany)) {
      return false;
    }
    if (!s.billingSameAsShipping && !hasCompleteAddress(s.billingAddress, s.isBillingPhoneRequired, requireCompany)) {
      return false;
    }
    return true;
  }

  private _isDeferredDirectForm(method: PaymentMethodDto | null | undefined): boolean {
    return (
      method?.integrationType === IntegrationType.DirectForm &&
      !method.requiresInvoiceBeforeSession
    );
  }

  public canInitializePaymentForm(method: PaymentMethodDto | null = this.selectedPaymentMethod): boolean {
    return this.hasDetailsForPaymentForm(method) && (!this.isWaitingForBuyer || this._isDeferredDirectForm(method));
  }

  /** Whether the shopper has filled in everything the payment form needs. */
  public hasDetailsForPaymentForm(method: PaymentMethodDto | null = this.selectedPaymentMethod): boolean {
    if (this.isZeroTotalOrder || this.showInterstitial || this.isPaymentGivenUp) {
      return false;
    }
    if (!method || method.integrationType === IntegrationType.Redirect) {
      return false;
    }
    if (this._isDeferredDirectForm(method)) {
      return true;
    }
    // The server only opens a payment session for a signed-in customer on these orders. Asking earlier just
    // fails, so the form waits for the account (see createAccountAndContinue).
    if (this.needsAccountBeforePayment) {
      return false;
    }
    return (
      isValidEmail(this._state.email) &&
      this.hasRequiredAddressForPayment &&
      this.allItemsShippable &&
      this.allShippingSelected
    );
  }

  /** Digital goods, subscriptions, or RequireAccount store policy: true while an account is required and nobody is signed in. */
  public get needsAccountBeforePayment(): boolean {
    return !this._state.isLoggedIn && this.isAccountRequired;
  }

  /** True when the selected method shows its form in the page and that form cannot load without an account. */
  public get isPaymentFormWaitingForAccount(): boolean {
    const method = this.selectedPaymentMethod;
    return Boolean(
      method &&
        this.needsAccountBeforePayment &&
        !this._state.paymentSession &&
        !this.isZeroTotalOrder &&
        method.integrationType !== IntegrationType.Redirect &&
        !this._isDeferredDirectForm(method),
    );
  }

  public get hasSubscriptionItems(): boolean {
    return this._state.basket.lineItems.some((li) => Boolean(li.isSubscription));
  }

  public get hasZeroUpfrontTrial(): boolean {
    return this._state.basket.lineItems.some((li) => Boolean(li.isZeroUpfrontTrial));
  }

  public get isZeroTotalTrialOrder(): boolean {
    return (
      !this._state.basket.isEmpty &&
      this._state.basket.total <= 0 &&
      this.hasZeroUpfrontTrial
    );
  }

  public get subscriptionLineItems() {
    return this._state.basket.lineItems.filter((li) => Boolean(li.isSubscription));
  }

  public get canSubmit(): boolean {
    const s = this._state;
    if (this.isBusy) {
      return false;
    }
    if (!isValidEmail(s.email)) {
      return false;
    }
    if (this.isAccountRequired && !s.isLoggedIn) {
      if (!s.newAccountPassword || !s.isPasswordValid) {
        return false;
      }
    }
    if (s.requiresShipping && !this.isLocalPickup) {
      if (!this.allItemsShippable || !this.allShippingSelected) {
        return false;
      }
      const needShippingPhone = s.billingSameAsShipping && s.isBillingPhoneRequired;
      const requireCompany = this.isCompanyRequired;
      if (!hasCompleteAddress(s.shippingAddress, needShippingPhone, requireCompany)) {
        return false;
      }
      if (!s.billingSameAsShipping && !hasCompleteAddress(s.billingAddress, s.isBillingPhoneRequired, requireCompany)) {
        return false;
      }
    } else {
      if (this.isLocalPickup && (!this.allItemsShippable || !this.allShippingSelected)) {
        return false;
      }
      if (!hasCompleteAddress(s.billingAddress, s.isBillingPhoneRequired, this.isCompanyRequired)) {
        return false;
      }
    }

    if (!this.isZeroTotalOrder && !this.selectedPaymentMethod && !this.selectedSavedMethod) {
      return false;
    }

    if (s.orderTerms.showCheckbox && s.orderTerms.checkboxRequired && !s.acceptedTerms) {
      return false;
    }

    if (this.hasSubscriptionItems && !s.acceptedRecurringBilling) {
      return false;
    }

    return true;
  }

  public subscribe(listener: (state: Readonly<CheckoutEngineState>) => void): () => void {
    const handler = (): void => listener(this._state);
    this.addEventListener("state-changed", handler);
    return () => this.removeEventListener("state-changed", handler);
  }

  public async bootstrap(): Promise<void> {
    if (this._goToFinishedPayment()) {
      return;
    }
    this._emitBeginAnalytics();

    const regionLoads: Promise<void>[] = [];
    if (this._state.requiresShipping && this._state.shippingAddress.countryCode) {
      regionLoads.push(this.loadRegions("shipping", this._state.shippingAddress.countryCode));
    }
    if ((!this._state.requiresShipping || !this._state.billingSameAsShipping) && this._state.billingAddress.countryCode) {
      regionLoads.push(this.loadRegions("billing", this._state.billingAddress.countryCode));
    }

    await Promise.allSettled(regionLoads);

    if (this._state.paymentMethods.length === 0 && this._state.savedPaymentMethods.length === 0) {
      await this.refreshPaymentOptions();
    }

    if (this.selectedPaymentMethod) {
      const activeMethod = this.selectedPaymentMethod;
      const needsInitialFeeSync =
        (this._state.basket.paymentFee ?? 0) === 0 &&
        (Boolean(activeMethod.formattedFeeLabel) || (activeMethod.feeAmount ?? 0) > 0);
      if (needsInitialFeeSync) {
        await this._syncSelectedPaymentMethodFee(activeMethod.providerAlias, activeMethod.methodAlias);
      }
      void this.onPaymentMethodActivated(activeMethod);
    }

    if (this._state.isLoggedIn) {
      void this.loadSavedAddresses();
    }

    if (!this._state.isAgentCheckout) {
      await this._applyDefaultCheckedOrderBumps();
    }
  }

  public dispose(): void {
    this._isDisposed = true;
    this._shippingAbort?.abort();
    this._shippingRegionsAbort?.abort();
    this._billingRegionsAbort?.abort();
    this._lookupAbort.shipping?.abort();
    this._lookupAbort.billing?.abort();
    this._passwordAbort?.abort();
    this._termsAbort?.abort();
    this._upsellsAbort?.abort();
    if (this._slowShippingTimer !== null) window.clearTimeout(this._slowShippingTimer);
    if (this._postalDebounceTimer !== null) window.clearTimeout(this._postalDebounceTimer);
    if (this._paymentReinitTimer !== null) window.clearTimeout(this._paymentReinitTimer);
    if (this._stuckPaymentTimer !== null) window.clearTimeout(this._stuckPaymentTimer);
    if (this._passwordDebounceTimer !== null) window.clearTimeout(this._passwordDebounceTimer);
    if (this._announceTimer !== null) {
      window.clearTimeout(this._announceTimer);
      this._announceTimer = null;
    }
    if (this._emailCaptureTimer !== null) {
      window.clearTimeout(this._emailCaptureTimer);
      this._emailCaptureTimer = null;
    }
    if (this._orderNotesDebounceTimer !== null) {
      window.clearTimeout(this._orderNotesDebounceTimer);
      this._orderNotesDebounceTimer = null;
    }
    if (this._lookupDebounceTimers.shipping !== null) window.clearTimeout(this._lookupDebounceTimers.shipping);
    if (this._lookupDebounceTimers.billing !== null) window.clearTimeout(this._lookupDebounceTimers.billing);
    if (typeof document !== "undefined") {
      document.body.style.overflow = "";
    }
    void this._paymentHost.teardownCurrentAdapter(true);
  }

  // =========================================================
  // Contact, Auth & Account Actions
  // =========================================================

  public setEmail(email: string): void {
    if (this._state.isLoggedIn && !this.isGuestOnlyMode) {
      return;
    }
    this._clearError("email");
    this._patch({ email });

    if (this._emailCaptureTimer !== null) {
      window.clearTimeout(this._emailCaptureTimer);
      this._emailCaptureTimer = null;
    }

    const trimmed = email.trim();
    if (isValidEmail(trimmed) && trimmed !== this._lastCapturedEmail) {
      this._emailCaptureTimer = window.setTimeout(() => {
        this._emailCaptureTimer = null;
        if (!this._isDisposed && this._state.email.trim() === trimmed && trimmed !== this._lastCapturedEmail) {
          void this._captureEmailQuietly(trimmed);
        }
      }, 600);
    }
  }

  public async onEmailBlur(): Promise<void> {
    if (this._emailCaptureTimer !== null) {
      window.clearTimeout(this._emailCaptureTimer);
      this._emailCaptureTimer = null;
    }

    const email = this._state.email.trim();
    if (!isValidEmail(email)) {
      if (email.length > 0) {
        this._setError("email", this.t("checkout.invalidEmail", "Please enter a valid email address."));
      }
      return;
    }
    this._clearError("email");

    if (email !== this._lastCapturedEmail) {
      await this._captureEmailQuietly(email);
    }

    const activeMethod = this.selectedPaymentMethod;
    if (
      activeMethod &&
      !this._state.paymentSession &&
      this._paymentReinitTimer === null &&
      this.canInitializePaymentForm(activeMethod)
    ) {
      void this.initializeSelectedPaymentForm();
    }
  }

  /**
   * Every call that writes the basket goes through this queue, one at a time. Background saves (email and
   * address capture on blur, shipping re-quotes, payment session set-up) used to overlap whenever several
   * fields changed at once (fast tabbing, password managers), and the server then rejected the slower
   * write with a basket concurrency conflict. A failed write never blocks the ones behind it.
   * While a payment runs, writes wait until it has ended, because most of them make the server cancel the invoice
   * that is being paid.
   * Not async on purpose: the extra steps of an async function would start the next write before the caller has put
   * this answer on the page, so a payment would be asked for with the old total.
   */
  private _enqueueBasketWrite<T>(write: () => Promise<T>): Promise<T> {
    if (!this._isPaying()) {
      return this._enqueuePaymentWrite(write);
    }
    return new Promise<T>((resolve, reject) => {
      const start = (): void => {
        if (this._isPaying()) {
          this._heldBasketWrites.push(start);
          return;
        }
        void this._enqueuePaymentWrite(() => write().then(resolve, reject)); // Answered before the next write starts, as above
      };
      this._heldBasketWrites.push(start);
    });
  }

  /** For the writes that belong to the payment itself. Everything else uses _enqueueBasketWrite. */
  private _enqueuePaymentWrite<T>(write: () => Promise<T>): Promise<T> {
    const run = this._basketWriteQueue.then(write);
    const settle = (): void => {
      this._pendingBasketWrites--;
    };
    this._pendingBasketWrites++;
    this._basketWriteQueue = run.then(settle, settle);
    return run;
  }

  private _isPaying(): boolean {
    return this._isSubmittingOrRedirecting() || this._isExpressBusy();
  }

  /**
   * Puts the page back to a state the shopper can pay from. _notify() calls it whenever a payment ends without leaving
   * the page: refused, declined, failed, cancelled, closed or given up. The other callers were refused before they started.
   * Whatever a payment stops or holds back must be started again here.
   */
  private _makePayableAgain(): void {
    if (this._isDisposed || this._isPaying()) {
      return;
    }
    this._isExternalSubmit = false;
    this._paymentHost.isProcessing = false;
    this._paymentHost.externalSubmitId = undefined;
    for (const release of this._heldBasketWrites.splice(0)) {
      release();
    }
    if (this._isShippingQuoteHeld) {
      this._isShippingQuoteHeld = false;
      this._schedulePostalShippingRecalc(true);
    }
    if (this._isFormReloadHeld) {
      this._isFormReloadHeld = false;
      if (!this._state.paymentSession && this.canInitializePaymentForm()) {
        this._schedulePaymentFormReload();
      }
    }
    if (this._hasHeldDetails) {
      this._hasHeldDetails = false;
      const email = this._state.email.trim();
      if (isValidEmail(email) && email !== this._lastCapturedEmail) {
        void this._captureEmailQuietly(email);
      }
      void this.captureCurrentAddresses();
    } else if (!this._hasUnsavedAddress()) {
      this._renewPaymentSessionIfDetailsChanged(); // The payment saved new details before it failed
    }
    void this._loadPaymentHold();
  }

  /** Runs on every change, so no payment can start or end without the page following it. */
  private _followPayment(): void {
    const isPaying = this._isPaying();
    if (isPaying === this._wasPaying) {
      return;
    }
    this._wasPaying = isPaying;
    this._canStopWaiting = false;
    if (this._stuckPaymentTimer !== null) {
      window.clearTimeout(this._stuckPaymentTimer);
      this._stuckPaymentTimer = null;
    }
    if (!isPaying) {
      this._makePayableAgain();
      return;
    }
    this._stuckPaymentTimer = window.setTimeout(() => {
      this._stuckPaymentTimer = null;
      this._canStopWaiting = true;
      this._notify();
    }, STUCK_PAYMENT_DELAY_MS);
  }

  private async _captureEmailQuietly(email: string): Promise<void> {
    if (this._isPaying()) {
      this._hasHeldDetails = true;
      return;
    }
    try {
      const res = await this._enqueueBasketWrite(() => this._api.captureEmail(email));
      if (res.success) {
        const isFirstCapture = !this._lastCapturedEmail;
        this._lastCapturedEmail = email;
        this._renewPaymentSessionIfDetailsChanged();
        if (isFirstCapture) {
          emitCheckoutEvent("checkout:add_contact_info", {
            currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
            value: this._state.basket.displayTotal,
          });
        }
      }
    } catch (error) {
      console.debug("[CheckoutEngine] Email capture skipped:", error);
    }
  }

  public setAcceptsMarketing(acceptsMarketing: boolean): void {
    this._hasTouchedAcceptsMarketing = true;
    this._patch({ acceptsMarketing });
    const trimmedEmail = this._state.email.trim();
    if (isValidEmail(trimmedEmail)) {
      void this._enqueueBasketWrite(() => this._api.captureAddress(this._buildSaveAddressesPayload(null))).catch(() => {
        // Non-critical background persistence
      });
    }
  }

  public dismissRecoveryNotice(): void {
    this._patch({ recoveryNotice: "", recoveryWarnings: [] });
  }

  public toggleSignInPanel(open?: boolean): void {
    if (this.isGuestOnlyMode) {
      this._patch({
        isSignInPanelOpen: false,
        signInError: "",
        showForgotPasswordHint: false,
      });
      return;
    }
    const isOpen = open ?? !this._state.isSignInPanelOpen;
    this._patch({
      isSignInPanelOpen: isOpen,
      signInError: "",
      showForgotPasswordHint: false,
    });
  }

  public setSignInPassword(signInPassword: string): void {
    this._patch({ signInPassword, signInError: "" });
  }

  public async signIn(): Promise<void> {
    if (this.isGuestOnlyMode) {
      return;
    }
    const email = this._state.email.trim();
    const password = this._state.signInPassword;
    if (!isValidEmail(email) || !password) {
      this._patch({
        signInError: this.t("checkout.enterEmailAndPassword", "Please enter both your email address and password."),
      });
      return;
    }

    this._patch({ isSigningIn: true, signInError: "", showForgotPasswordHint: false });
    try {
      const res = await this._api.signIn({
        email,
        password,
        areDetailsTypedHere: !this._hasEarlierDetails || this._hasTypedAddress,
      });
      if (!res.success) {
        this._patch({
          isSigningIn: false,
          signInError: res.errorMessage || this.t("checkout.invalidEmailOrPassword", "Invalid email or password."),
          showForgotPasswordHint: res.showForgotPassword !== false,
        });
        return;
      }

      this._patch({
        isSigningIn: false,
        isSignInPanelOpen: false,
        signInPassword: "",
        createAccount: false,
        newAccountPassword: "",
        passwordErrors: [],
        isPasswordValid: false,
        // A "please sign in" rejection (e.g. purchase orders) is resolved by signing in.
        paymentError: null,
      });

      // Signing in can merge the member's saved basket into this one, which drops the server-side
      // shipping selection. Re-quote first (re-applying the customer's current choice) so the
      // selected method and the totals shown can never disagree.
      // Their own basket is not merged into the checkout of an agent, and somebody else is the buyer from here on.
      this._hasBuyerStarted = false;
      this._isReadingBasketOfMember = true;
      if (!this.isWaitingForBuyer) {
        if (res.areDetailsRemoved) {
          this._clearDetails();
        }
        await this._showAddressesOfMember();
        if (this._state.requiresShipping && this._state.shippingAddress.countryCode) {
          await this.recalculateShipping();
        }
      }
      await this.refreshStateFromServer(true);
      this._isReadingBasketOfMember = false;
      if (!this.isWaitingForBuyer) {
        void this.captureCurrentAddresses(); // Also opens the payment form, which waits for a complete address
      }
      void this.loadSavedAddresses();
      if (this.selectedPaymentMethod?.methodAlias?.toLowerCase() === "purchaseorder") {
        await this._checkPurchaseOrderCreditStatus();
      }
      this.announce(this.t("checkout.signedInAnnouncement", "Signed in successfully."));
    } catch {
      this._patch({
        isSigningIn: false,
        signInError: this.t("checkout.signInError", "Unable to sign in right now. Please try again."),
      });
    } finally {
      this._isReadingBasketOfMember = false;
    }
  }

  /** Somebody else left these on a shared computer. The country and region stay: the prices on the page are for them. */
  private _clearDetails(): void {
    const { shippingAddress, billingAddress } = this._state;
    this._savedDeliveryInstructions = null;
    this._clearAddressErrors("shipping");
    this._clearAddressErrors("billing");
    this._patch({
      shippingAddress: mergeAddressDto(null, shippingAddress.countryCode, shippingAddress.regionCode),
      billingAddress: mergeAddressDto(null, billingAddress.countryCode, billingAddress.regionCode),
      ...(this._state.requiresShipping && !this.isLocalPickup ? { billingSameAsShipping: true } : {}),
    });
  }

  /**
   * Signing in can bring back the basket the member left. Shows the addresses in it, before a quote puts the country of
   * this page in them. A delivery address that the shopper typed here is newer, so that one goes in the basket instead.
   */
  private async _showAddressesOfMember(): Promise<void> {
    this._lastCapturedAddressHash = ""; // It was saved in the guest's basket
    try {
      if (this._state.requiresShipping && this._state.shippingAddress.addressOne.trim()) {
        await this._enqueueBasketWrite(async () => {
          const hash = this._buildAddressHash();
          const res = await this._api.captureAddress(this._buildSaveAddressesPayload(null));
          if (res.success) {
            this._lastCapturedAddressHash = hash;
          }
        });
        return;
      }

      const dto = await this._api.getState({ includePaymentOptions: false, includeUpsells: false });
      // With pickup the delivery address is the one of the pickup location
      const isDelivered = !dto.isDigitalOnly && dto.requiresShipping !== false && dto.fulfillmentMode !== "pickup";
      const shippingAddress = isDelivered ? dto.shippingAddress : null;
      const billingAddress = this._state.billingAddress.addressOne.trim() ? null : dto.billingAddress;
      if (this._isDisposed || !(isDelivered ? shippingAddress : billingAddress)?.addressOne?.trim()) {
        return;
      }

      this._clearAddressErrors("shipping");
      this._clearAddressErrors("billing");
      this._patch({
        ...(shippingAddress
          ? {
              shippingAddress: mergeAddressDto(shippingAddress, this._defaultCountry),
              billingSameAsShipping: dto.shippingSameAsBilling !== false,
            }
          : {}),
        ...(billingAddress ? { billingAddress: mergeAddressDto(billingAddress, this._defaultCountry) } : {}),
      });
      if (shippingAddress) {
        void this.loadRegions("shipping", this._state.shippingAddress.countryCode);
      }
      if (billingAddress) {
        void this.loadRegions("billing", this._state.billingAddress.countryCode);
      }
    } catch {
      // The shopper can still type the address, and Pay saves it
    }
  }

  public async signOut(): Promise<void> {
    if (this.isGuestOnlyMode) {
      return;
    }
    try {
      await this._api.signOut();
      await this._paymentHost.teardownCurrentAdapter(true);
      this._lastCapturedEmail = "";
      this._lastCapturedAddressHash = "";
      const blankShipping = mergeAddressDto(null, this._defaultCountry, this._defaultRegion);
      const blankBilling = mergeAddressDto(null, this._defaultCountry, this._defaultRegion);
      this._hasTouchedAcceptsMarketing = false;
      this._touchedAddressFields.clear();
      this._hasEarlierDetails = false;
      this._hasTypedAddress = false;
      this._orderNotesDirty = false;
      this._savedDeliveryInstructions = null;
      this._hasBuyerStarted = false;
      this._patch({
        email: "",
        acceptsMarketing: false,
        // The addresses of an agent's checkout are not the member's
        ...(this._state.isAgentCheckout ? {} : { shippingAddress: blankShipping, billingAddress: blankBilling }),
        isLoggedIn: false,
        memberEmail: null,
        savedAddresses: [],
        savedPaymentMethods: [],
        selectedSavedMethodId: null,
        savePaymentMethod: false,
        setAsDefaultMethod: false,
        paymentSession: null,
        invoiceId: null,
        paymentError: null,
        isCreditLimitExceeded: false,
        availableStoreCredit: null,
        isApplyingStoreCredit: false,
        storeCreditError: "",
        storeCreditSuccess: "",
        createAccount: this.isAccountRequired,
      });
      await this.refreshStateFromServer();
      this.announce(this.t("checkout.signedOutAnnouncement", "Signed out."));
    } catch (error) {
      console.error("[CheckoutEngine] Sign out failed:", error);
    }
  }

  public setCreateAccount(enabled: boolean): void {
    if (this.isAccountRequired && !this._state.isLoggedIn) {
      this._patch({ createAccount: true });
      return;
    }
    if (this.isGuestOnlyMode) {
      this._patch({
        createAccount: false,
        newAccountPassword: "",
        passwordErrors: [],
        isPasswordValid: false,
      });
      return;
    }
    this._patch({
      createAccount: enabled,
      ...(enabled ? {} : { newAccountPassword: "", passwordErrors: [], isPasswordValid: false }),
    });
  }

  public setNewAccountPassword(password: string): void {
    this._clearError("password");
    this._patch({ newAccountPassword: password });

    if (this._passwordDebounceTimer !== null) {
      window.clearTimeout(this._passwordDebounceTimer);
      this._passwordDebounceTimer = null;
    }

    if (!password) {
      this._passwordAbort?.abort();
      this._patch({ isValidatingPassword: false, isPasswordValid: false, passwordErrors: [] });
      return;
    }

    this._passwordDebounceTimer = window.setTimeout(() => {
      this._passwordDebounceTimer = null;
      void this.validateAccountPassword(password);
    }, 350);
  }

  public async validateAccountPassword(password: string): Promise<boolean> {
    this._passwordAbort?.abort();
    const controller = new AbortController();
    this._passwordAbort = controller;

    this._patch({ isValidatingPassword: true });
    try {
      const result = await this._api.validatePassword(password, controller.signal);
      if (controller.signal.aborted || password !== this._state.newAccountPassword) {
        return false;
      }
      if (result.success === false || typeof result.isValid !== "boolean") {
        this._patch({
          isValidatingPassword: false,
          isPasswordValid: false,
          passwordErrors: [
            result.errorMessage ||
              result.message ||
              this.t("checkout.passwordValidationError", "Unable to validate password requirements."),
          ],
        });
        return false;
      }
      this._patch({
        isValidatingPassword: false,
        isPasswordValid: result.isValid,
        passwordErrors: result.errors ?? [],
      });
      return result.isValid;
    } catch (error) {
      if (isAbortError(error) || password !== this._state.newAccountPassword) {
        return false;
      }
      this._patch({
        isValidatingPassword: false,
        isPasswordValid: false,
        passwordErrors: [this.t("checkout.passwordValidationError", "Unable to validate password requirements.")],
      });
      return false;
    }
  }

  public openForgotPasswordModal(): void {
    if (this.isGuestOnlyMode) {
      return;
    }
    this._patch({
      isForgotPasswordModalOpen: true,
      isForgotPasswordLoading: false,
      isForgotPasswordSuccess: false,
      forgotPasswordError: "",
    });
  }

  public closeForgotPasswordModal(): void {
    this._patch({ isForgotPasswordModalOpen: false });
  }

  public async sendForgotPasswordEmail(): Promise<void> {
    if (this.isGuestOnlyMode) {
      return;
    }
    const email = this._state.email.trim();
    if (!isValidEmail(email)) {
      this._patch({
        forgotPasswordError: this.t("checkout.enterValidEmailFirst", "Please enter a valid email address first."),
      });
      return;
    }

    this._patch({ isForgotPasswordLoading: true, forgotPasswordError: "", isForgotPasswordSuccess: false });
    try {
      const result = await this._api.forgotPassword(email);
      this._patch({
        isForgotPasswordLoading: false,
        isForgotPasswordSuccess: result.success !== false,
        forgotPasswordError:
          result.success === false
            ? result.message || this.t("checkout.unableSendResetEmail", "Unable to send reset email.")
            : "",
      });
    } catch {
      this._patch({
        isForgotPasswordLoading: false,
        forgotPasswordError: this.t("checkout.unableSendResetEmailRetry", "Unable to send reset email. Please try again."),
      });
    }
  }

  // =========================================================
  // Delivery-First Address & Address Lookup Actions
  // =========================================================

  public updateAddressField(
    addressType: "shipping" | "billing",
    field: keyof AddressDto,
    value: string,
  ): void {
    const current = addressType === "shipping" ? this._state.shippingAddress : this._state.billingAddress;
    const updated: AddressDto = { ...current, [field]: value };
    this._touchedAddressFields.add(`${addressType}.${field}`);
    this._hasTypedAddress ||= !["countryCode", "regionCode", "postalCode"].includes(field);

    if (field === "countryCode") {
      const list = addressType === "shipping" ? this._state.shippingCountries : this._state.billingCountries;
      const country = list.find((c) => c.code.toUpperCase() === value.toUpperCase());
      updated.country = country?.name ?? "";
      updated.regionCode = "";
      updated.countyState = "";
    }

    if (field === "regionCode") {
      const regions = addressType === "shipping" ? this._state.shippingRegions : this._state.billingRegions;
      const region = regions.find((r) => r.regionCode.toUpperCase() === value.toUpperCase());
      updated.countyState = region?.name ?? value;
    }

    this._clearError(`${addressType}.${field}`);
    if (field === "countryCode") {
      this._clearError(`${addressType}.regionCode`);
      this._clearError(`${addressType}.postalCode`);
      const lookupKey = addressType === "shipping" ? "shippingLookup" : "billingLookup";
      this._lookupAbort[addressType]?.abort();
      const existingTimer = this._lookupDebounceTimers[addressType];
      if (existingTimer !== null) {
        window.clearTimeout(existingTimer);
        this._lookupDebounceTimers[addressType] = null;
      }
      this._patch({
        ...(addressType === "shipping" ? { shippingAddress: updated } : { billingAddress: updated }),
        [lookupKey]: createInitialLookupState(),
      });
    } else if (addressType === "shipping") {
      this._patch({ shippingAddress: updated });
    } else {
      this._patch({ billingAddress: updated });
    }

    if (field === "countryCode" && value) {
      void this.loadRegions(addressType, value);
      if (addressType === "shipping" && this._state.requiresShipping) {
        void this.recalculateShipping();
      }
    } else if (field === "regionCode" && addressType === "shipping" && this._state.requiresShipping) {
      void this.recalculateShipping();
    } else if (field === "postalCode" && addressType === "shipping" && this._state.requiresShipping) {
      this._schedulePostalShippingRecalc();
    }

    // With nothing to deliver, tax and the total are worked out from the billing address. Remember that it
    // moved so the next save re-reads the totals (and the payment form is rebuilt if the amount changed).
    if (
      addressType === "billing" &&
      !this._state.requiresShipping &&
      (field === "countryCode" || field === "regionCode" || field === "postalCode")
    ) {
      this._isBillingTaxAddressDirty = true;
      if (field !== "postalCode") {
        void this.captureCurrentAddresses();
      }
    }
  }

  /**
   * On-blur validation for a single address field. Only fields the shopper has actually edited are checked,
   * so tabbing through an untouched form never produces errors; everything is validated on submit.
   */
  public setCustomerNote(value: string): void {
    this._markOrderNotesChanged();
    this._patch({ customerNote: value, orderNotesError: "" });
    this._scheduleOrderNotesSave();
  }

  public setDeliveryInstructions(value: string): void {
    this._markOrderNotesChanged();
    this._patch({ deliveryInstructions: value, orderNotesError: "" });
    this._scheduleOrderNotesSave();
  }

  public setIsGift(isGift: boolean): void {
    this._markOrderNotesChanged();
    this._patch({
      isGift,
      giftMessage: isGift ? this._state.giftMessage : "",
      orderNotesError: "",
    });
    void this.flushOrderNotes();
  }

  public setGiftMessage(value: string): void {
    this._markOrderNotesChanged();
    this._patch({ giftMessage: value, orderNotesError: "" });
    this._scheduleOrderNotesSave();
  }

  private _markOrderNotesChanged(): void {
    this._orderNotesDirty = true;
    this._orderNotesEdits++;
  }

  private _scheduleOrderNotesSave(): void {
    if (this._orderNotesDebounceTimer !== null) {
      window.clearTimeout(this._orderNotesDebounceTimer);
    }
    this._orderNotesDebounceTimer = window.setTimeout(() => {
      this._orderNotesDebounceTimer = null;
      void this.flushOrderNotes();
    }, 500);
  }

  public flushOrderNotes(): Promise<boolean> {
    return this._saveOrderNotes((write) => this._enqueueBasketWrite(write));
  }

  private async _saveOrderNotes(enqueue: <T>(write: () => Promise<T>) => Promise<T>): Promise<boolean> {
    if (this._orderNotesDebounceTimer !== null) {
      window.clearTimeout(this._orderNotesDebounceTimer);
      this._orderNotesDebounceTimer = null;
    }
    if (!this._orderNotesDirty) {
      return true;
    }

    const s = this._state;
    const snapshot = {
      customerNote: s.customerNote.trim() || null,
      deliveryInstructions: s.deliveryInstructions.trim() || null,
      isGift: s.isGift,
      giftMessage: s.isGift ? s.giftMessage.trim() || null : null,
    };

    this._patch({ isSavingOrderNotes: true, orderNotesError: "" });
    try {
      const result = await enqueue(() => this._api.saveOrderNotes(snapshot));
      if (!result.success) {
        this._patch({
          isSavingOrderNotes: false,
          orderNotesError: extractDetailedError(
            result,
            this.t("checkout.saveOrderNotesError", "Unable to save order notes."),
          ),
        });
        return false;
      }
      // Only clear dirty flag if user didn't edit again while save was in flight
      const latest = this._state;
      if (
        (latest.customerNote.trim() || null) === snapshot.customerNote &&
        (latest.deliveryInstructions.trim() || null) === snapshot.deliveryInstructions &&
        latest.isGift === snapshot.isGift &&
        (latest.isGift ? latest.giftMessage.trim() || null : null) === snapshot.giftMessage
      ) {
        this._orderNotesDirty = false;
      }
      this._patch({ isSavingOrderNotes: false });
      return true;
    } catch {
      this._patch({
        isSavingOrderNotes: false,
        orderNotesError: this.t("checkout.saveOrderNotesError", "Unable to save order notes."),
      });
      return false;
    }
  }

  public validateAddressFieldOnBlur(addressType: "shipping" | "billing", field: keyof AddressDto): void {
    if (!this._touchedAddressFields.has(`${addressType}.${field}`)) {
      return;
    }
    const s = this._state;
    const address = addressType === "shipping" ? s.shippingAddress : s.billingAddress;
    const requirePhone =
      addressType === "shipping" ? s.billingSameAsShipping && s.isBillingPhoneRequired : s.isBillingPhoneRequired;
    const requireRegion = (addressType === "shipping" ? s.shippingRegions : s.billingRegions).length > 0;
    const message = validateSingleAddressField(addressType, field, address, {
      requirePhone,
      requireRegion,
      requireCompany: this.isCompanyRequired,
      t: (k, fb, ...a) => this.t(k, fb, ...a),
    });
    // Blur only ever raises an error. Clearing happens on edit (updateAddressField), so a server-side
    // error for a field the shopper has not changed yet is never dismissed just by tabbing away.
    if (message) {
      this._setError(`${addressType}.${field === "countyState" ? "regionCode" : field}`, message);
    }
  }

  /**
   * Section a submit-blocking general error belongs to ("shipping" or "payment"), or "" when the error is
   * page-level. Lets the UI show the message inside the section the shopper has to act on.
   */
  public get generalErrorScope(): "shipping" | "payment" | "" {
    const scoped = this._scopedGeneralError;
    return scoped && this._state.generalError && scoped.message === this._state.generalError ? scoped.scope : "";
  }

  private _clearScopedGeneralError(scope: "shipping" | "payment"): void {
    if (this.generalErrorScope === scope) {
      this._scopedGeneralError = null;
      this._patch({ generalError: "" });
    }
  }

  public setBillingSameAsShipping(same: boolean): void {
    if (!this._state.requiresShipping) {
      return;
    }
    if (same) {
      this._clearAddressErrors("billing");
    }
    this._patch({ billingSameAsShipping: same });
    if (!same && this._state.billingAddress.countryCode && this._state.billingRegions.length === 0) {
      void this.loadRegions("billing", this._state.billingAddress.countryCode);
    }
    void this.captureCurrentAddresses();
  }

  public async loadRegions(addressType: "shipping" | "billing", countryCode: string): Promise<void> {
    if (!countryCode) {
      this._patch(addressType === "shipping" ? { shippingRegions: [] } : { billingRegions: [] });
      return;
    }

    if (addressType === "shipping") {
      this._shippingRegionsAbort?.abort();
      this._shippingRegionsAbort = new AbortController();
      this._patch({ isLoadingShippingRegions: true });
    } else {
      this._billingRegionsAbort?.abort();
      this._billingRegionsAbort = new AbortController();
      this._patch({ isLoadingBillingRegions: true });
    }

    const signal =
      addressType === "shipping" ? this._shippingRegionsAbort?.signal : this._billingRegionsAbort?.signal;

    try {
      const regions = await this._api.getRegions(addressType, countryCode, signal);
      if (signal?.aborted) {
        return;
      }

      if (addressType === "shipping") {
        const currentRegion = this._state.shippingAddress.regionCode;
        const matched = regions.find(
          (r) => r.regionCode.toUpperCase() === currentRegion.toUpperCase(),
        );
        const shippingAddress = matched
          ? { ...this._state.shippingAddress, countyState: matched.name }
          : regions.length > 0 && currentRegion
            ? { ...this._state.shippingAddress, regionCode: "", countyState: "" }
            : this._state.shippingAddress;
        if (regions.length === 0) {
          this._clearError("shipping.regionCode");
        }
        this._patch({
          shippingRegions: regions,
          shippingAddress,
          isLoadingShippingRegions: false,
        });
      } else {
        const currentRegion = this._state.billingAddress.regionCode;
        const matched = regions.find(
          (r) => r.regionCode.toUpperCase() === currentRegion.toUpperCase(),
        );
        const billingAddress = matched
          ? { ...this._state.billingAddress, countyState: matched.name }
          : regions.length > 0 && currentRegion
            ? { ...this._state.billingAddress, regionCode: "", countyState: "" }
            : this._state.billingAddress;
        if (regions.length === 0) {
          this._clearError("billing.regionCode");
        }
        this._patch({
          billingRegions: regions,
          billingAddress,
          isLoadingBillingRegions: false,
        });
      }
    } catch (error) {
      if (isAbortError(error)) return;
      this._patch(
        addressType === "shipping"
          ? { shippingRegions: [], isLoadingShippingRegions: false }
          : { billingRegions: [], isLoadingBillingRegions: false },
      );
    }
  }

  public onAddressLookupInput(addressType: "shipping" | "billing", query: string): void {
    const key = addressType === "shipping" ? "shippingLookup" : "billingLookup";
    const current = this._state[key];
    this._patch({
      [key]: { ...current, query, error: "", activeIndex: -1 },
    });

    const existingTimer = this._lookupDebounceTimers[addressType];
    if (existingTimer !== null) {
      window.clearTimeout(existingTimer);
      this._lookupDebounceTimers[addressType] = null;
    }

    const minLength = this._state.addressLookupConfig.minQueryLength ?? 3;
    if (query.trim().length < minLength) {
      this._lookupAbort[addressType]?.abort();
      this._patch({
        [key]: { ...this._state[key], suggestions: [], isLoading: false, isOpen: false },
      });
      return;
    }

    this._lookupDebounceTimers[addressType] = window.setTimeout(() => {
      this._lookupDebounceTimers[addressType] = null;
      void this._fetchAddressSuggestions(addressType, query.trim());
    }, 250);
  }

  public setAddressLookupOpen(addressType: "shipping" | "billing", isOpen: boolean): void {
    const key = addressType === "shipping" ? "shippingLookup" : "billingLookup";
    this._patch({ [key]: { ...this._state[key], isOpen } });
  }

  public moveAddressLookupSelection(addressType: "shipping" | "billing", delta: number): void {
    const key = addressType === "shipping" ? "shippingLookup" : "billingLookup";
    const lookup = this._state[key];
    const len = lookup.suggestions.length;
    if (!lookup.isOpen || len === 0) {
      return;
    }
    const nextIndex =
      lookup.activeIndex < 0
        ? delta >= 0
          ? 0
          : len - 1
        : (lookup.activeIndex + delta + len) % len;
    this._patch({ [key]: { ...lookup, activeIndex: nextIndex } });
  }

  public async selectAddressSuggestion(
    addressType: "shipping" | "billing",
    suggestionId: string,
  ): Promise<void> {
    const key = addressType === "shipping" ? "shippingLookup" : "billingLookup";
    const lookup = this._state[key];
    const targetAddr = addressType === "shipping" ? this._state.shippingAddress : this._state.billingAddress;

    this._patch({ [key]: { ...lookup, isLoading: true, isOpen: false, error: "" } });

    try {
      const response = await this._api.resolveAddressLookup({
        id: suggestionId,
        countryCode: targetAddr.countryCode || undefined,
        sessionId: lookup.sessionId,
      });

      if (!response.success || !response.address) {
        this._patch({
          [key]: {
            ...this._state[key],
            isLoading: false,
            error: response.errorMessage || this.t("checkout.addressLookupResolveError", "Unable to resolve address."),
          },
        });
        return;
      }

      const resolved = response.address;
      const nextCountry = (resolved.countryCode || targetAddr.countryCode || "").toUpperCase();
      const countryChanged = nextCountry !== targetAddr.countryCode.toUpperCase();
      const updated: AddressDto = {
        ...targetAddr,
        company: resolved.company ?? targetAddr.company,
        addressOne: resolved.addressOne ?? targetAddr.addressOne,
        addressTwo: resolved.addressTwo ?? "",
        townCity: resolved.townCity ?? targetAddr.townCity,
        countyState: resolved.countyState ?? "",
        regionCode: resolved.regionCode ?? "",
        postalCode: resolved.postalCode ?? targetAddr.postalCode,
        country: resolved.country ?? targetAddr.country,
        countryCode: nextCountry,
      };

      this._hasTypedAddress = true;
      this._clearAddressErrors(addressType);
      this._patch({
        ...(addressType === "shipping" ? { shippingAddress: updated } : { billingAddress: updated }),
        [key]: {
          ...createInitialLookupState(),
          query: "",
        },
      });

      if (countryChanged && nextCountry) {
        await this.loadRegions(addressType, nextCountry);
      }

      if (addressType === "shipping" && this._state.requiresShipping) {
        await this.recalculateShipping();
      }
      void this.captureCurrentAddresses();
    } catch {
      this._patch({
        [key]: {
          ...this._state[key],
          isLoading: false,
          error: this.t(
            "checkout.addressLookupFailedManual",
            "Address lookup failed. Please enter your address manually.",
          ),
        },
      });
    }
  }

  /** Saves the addresses in the background. Resolves false when the server doesn't have the latest ones. */
  public async captureCurrentAddresses(): Promise<boolean> {
    if (this._isPaying()) {
      this._hasHeldDetails = true;
      return false;
    }
    const payload = this._buildSaveAddressesPayload(null);
    const primary = !this._state.requiresShipping || this.isLocalPickup ? payload.billingAddress : payload.shippingAddress;
    if (!primary.countryCode || (!primary.addressOne && !primary.postalCode && !primary.name)) {
      return true;
    }

    if (!this._hasUnsavedAddress()) {
      return true;
    }

    this._addressSaveError = "";
    try {
      // The payload is built when the write actually runs, so a burst of blurs collapses into one save
      // of the latest address instead of one request per field.
      await this._enqueueBasketWrite(async () => {
        if (!this._hasUnsavedAddress()) {
          return;
        }
        const hash = this._buildAddressHash();
        const res = await this._api.captureAddress(this._buildSaveAddressesPayload(null));
        if (res.success) {
          this._lastCapturedAddressHash = hash;
        } else {
          this._addressSaveError = extractDetailedError(res, "");
        }
      });
    } catch {
      // Non-critical background persistence: a payment tries again, and stops if it still fails
    }
    this._renewPaymentSessionIfDetailsChanged();

    if (this._isBillingTaxAddressDirty && !this._state.requiresShipping && !this._isSubmittingOrRedirecting()) {
      this._isBillingTaxAddressDirty = false;
      await this.refreshStateFromServer();
    }

    const activeMethod = this.selectedPaymentMethod;
    if (
      activeMethod &&
      !this._state.paymentSession &&
      !this._state.isPaymentFormInitializing &&
      this._paymentReinitTimer === null &&
      this.canInitializePaymentForm(activeMethod)
    ) {
      void this.initializeSelectedPaymentForm();
    }
    return !this._hasUnsavedAddress();
  }

  /**
   * Marketing consent is left out: it is saved on its own, and it never changes what a payment is for. The basket is in it:
   * a customer who goes on in another browser can give this page another basket, which does not have the address yet.
   */
  private _buildAddressHash(): string {
    return JSON.stringify({
      basketId: this._state.basket.id,
      ...this._buildSaveAddressesPayload(null),
      acceptsMarketing: undefined,
      hasExplicitMarketingPreference: undefined,
    });
  }

  private _hasUnsavedAddress(): boolean {
    return this._buildAddressHash() !== this._lastCapturedAddressHash;
  }

  // =========================================================
  // Shipping & Multi-Warehouse Actions
  // =========================================================

  public async setFulfillmentMode(
    mode: "ship" | "pickup",
    pickupWarehouseId?: string | null,
  ): Promise<void> {
    if (!this._state.requiresShipping || this._isSubmittingOrRedirecting()) {
      return;
    }

    const normalizedMode: "ship" | "pickup" = mode === "pickup" ? "pickup" : "ship";
    const previousTotal = this._state.basket.displayTotal;
    const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;
    const wasZeroTotal = this.isZeroTotalOrder;

    // Clear stale shipping field errors when entering pickup mode
    const cleanedErrors = { ...this._state.errors };
    if (normalizedMode === "pickup") {
      for (const key of Object.keys(cleanedErrors)) {
        if (key.startsWith("shipping.")) {
          delete cleanedErrors[key];
        }
      }
    }

    this._patch({
      phase: "updatingShipping",
      isUpdatingFulfillmentMode: true,
      isShippingLoading: true,
      shippingError: null,
      generalError: "",
      errors: cleanedErrors,
    });

    try {
      const response = await this._enqueueBasketWrite(() =>
        this._api.setFulfillmentMode({
          fulfillmentMode: normalizedMode,
          pickupWarehouseId: normalizedMode === "pickup" ? (pickupWarehouseId ?? null) : null,
        }),
      );

      if (this._isSubmittingOrRedirecting()) {
        return;
      }

      const nextPickupLocations = response.pickupLocations ?? this._state.pickupLocations;
      const nextHasPickup = response.hasPickupLocations ?? nextPickupLocations.length > 0;
      const nextMode: "ship" | "pickup" =
        response.fulfillmentMode === "pickup"
          ? "pickup"
          : response.fulfillmentMode === "ship"
            ? "ship"
            : normalizedMode;
      const nextWarehouseId =
        nextMode === "pickup"
          ? (response.selectedPickupWarehouseId ?? pickupWarehouseId ?? null)
          : null;

      if (!response.success) {
        const partialGroups = response.shippingGroups ?? [];
        const partialSelections = extractShippingSelections(partialGroups, {});
        const hasItemErrors = Boolean(
          response.basket?.errors?.some((e) => e.isShippingError || e.isStockError),
        );
        this._patch({
          phase: "idle",
          isUpdatingFulfillmentMode: false,
          isShippingLoading: false,
          hasCalculatedShipping: true,
          fulfillmentMode: nextMode,
          hasPickupLocations: nextHasPickup,
          selectedPickupWarehouseId: nextWarehouseId,
          pickupLocations: nextPickupLocations,
          billingSameAsShipping: nextMode === "pickup" ? false : this._state.billingSameAsShipping,
          shippingGroups: partialGroups,
          shippingSelections: partialSelections,
          shippingError: hasItemErrors
            ? null
            : extractDetailedError(
                response,
                this.t("checkout.calculateShippingError", "Unable to update delivery method."),
              ),
          ...(response.basket ? { basket: response.basket } : {}),
        });
        return;
      }

      const groups = response.shippingGroups ?? [];
      const selections = extractShippingSelections(groups, {});
      const deliveryDates = extractDeliveryDates(groups, {}, selections);
      const prevShippingCountry = this._state.shippingAddress.countryCode.toUpperCase();
      // The delivery form is the freshest copy of what the shopper typed: company, city or phone are not saved
      // on their own, so the server's stashed address can be older. Only adopt the restored address when the
      // form holds nothing, which is the reload-in-pickup case.
      const currentShipping = this._state.shippingAddress;
      const hasTypedDeliveryAddress = [
        currentShipping.name,
        currentShipping.company,
        currentShipping.addressOne,
        currentShipping.addressTwo,
        currentShipping.townCity,
        currentShipping.postalCode,
        currentShipping.phone,
      ].some((value) => Boolean(value?.trim()));
      const hasRestoredShippingAddress =
        nextMode === "ship" &&
        !hasTypedDeliveryAddress &&
        Boolean(
          response.shippingAddress &&
            (response.shippingAddress.addressOne ||
              response.shippingAddress.townCity ||
              response.shippingAddress.postalCode ||
              response.shippingAddress.countryCode),
        );
      const restoredShippingAddress = hasRestoredShippingAddress
        ? mergeAddressDto(
            response.shippingAddress,
            this._state.shippingAddress.countryCode,
            this._state.shippingAddress.regionCode,
          )
        : null;
      const nextBillingSameAsShipping =
        nextMode === "pickup"
          ? false
          : typeof response.shippingSameAsBilling === "boolean"
            ? response.shippingSameAsBilling
            : this._state.billingSameAsShipping;

      let deliveryInstructionsPatch: { deliveryInstructions: string } | Record<string, never> = {};
      if (nextMode === "pickup") {
        if (this._state.deliveryInstructions) {
          this._savedDeliveryInstructions = this._state.deliveryInstructions;
        }
        deliveryInstructionsPatch = { deliveryInstructions: "" };
      } else if (nextMode === "ship" && !this._state.deliveryInstructions && this._savedDeliveryInstructions) {
        deliveryInstructionsPatch = { deliveryInstructions: this._savedDeliveryInstructions };
        this._savedDeliveryInstructions = null;
        // The server forgot them when the shopper chose pickup
        this._markOrderNotesChanged();
        this._scheduleOrderNotesSave();
      }

      this._patch({
        phase: "idle",
        isUpdatingFulfillmentMode: false,
        isShippingLoading: false,
        hasCalculatedShipping: true,
        shippingError: null,
        fulfillmentMode: nextMode,
        hasPickupLocations: nextHasPickup,
        selectedPickupWarehouseId: nextWarehouseId,
        pickupLocations: nextPickupLocations,
        billingSameAsShipping: nextBillingSameAsShipping,
        ...(restoredShippingAddress ? { shippingAddress: restoredShippingAddress } : {}),
        ...deliveryInstructionsPatch,
        shippingGroups: groups,
        shippingSelections: selections,
        deliveryDates,
        ...(response.basket ? { basket: response.basket } : {}),
        ...(response.pendingDiscountCode !== undefined
          ? { pendingDiscountCode: response.pendingDiscountCode }
          : response.basket?.pendingDiscountCode !== undefined
            ? { pendingDiscountCode: response.basket.pendingDiscountCode }
            : {}),
        ...(typeof response.currencyDecimalPlaces === "number"
          ? { currencyDecimalPlaces: response.currencyDecimalPlaces }
          : {}),
        ...(response.warnings && response.warnings.length > 0
          ? { discountWarnings: response.warnings }
          : {}),
      });

      if (nextMode === "pickup" && this._state.billingAddress.countryCode) {
        void this.loadRegions("billing", this._state.billingAddress.countryCode);
      }

      if (
        restoredShippingAddress?.countryCode &&
        restoredShippingAddress.countryCode.toUpperCase() !== prevShippingCountry
      ) {
        await this.loadRegions("shipping", restoredShippingAddress.countryCode);
      }

      if (nextMode === "ship" && this._state.shippingAddress.countryCode) {
        // Re-quote delivery for the restored or currently displayed shipping address;
        // that pass also refreshes gift cards, express amounts and upsells.
        await this.recalculateShipping();
      } else {
        await this.refreshAppliedGiftCards();
        this._syncExpressConfigAmounts();
        await this._refreshUpsellsIfNeeded();
      }

      if (this._isSubmittingOrRedirecting()) {
        return;
      }

      // Compare against the basket now in state: in ship mode it may be the re-quoted one.
      const currentBasket = this._state.basket;
      const nextCurrency = currentBasket.displayCurrencyCode || currentBasket.currency;
      if (
        this._isFormReloadDue ||
        (wasZeroTotal && !this.isZeroTotalOrder) ||
        currentBasket.displayTotal !== previousTotal ||
        nextCurrency !== previousCurrency
      ) {
        this._invalidatePaymentSessionAndScheduleReinit(wasZeroTotal && !this.isZeroTotalOrder);
      } else {
        this._renewPaymentSessionIfDetailsChanged();
      }

      this.announce(
        nextMode === "pickup"
          ? this.t("checkout.pickupModeSelected", "Local pickup selected. Order totals updated.")
          : this.t("checkout.shipModeSelected", "Shipping delivery selected. Order totals updated."),
      );
    } catch {
      if (this._isSubmittingOrRedirecting()) {
        return;
      }
      this._patch({
        phase: "idle",
        isUpdatingFulfillmentMode: false,
        isShippingLoading: false,
        shippingError: this.t("checkout.loadShippingError", "Unable to update delivery method. Please try again."),
      });
    }
  }

  public async selectPickupLocation(warehouseId: string): Promise<void> {
    if (!warehouseId) {
      return;
    }
    await this.setFulfillmentMode("pickup", warehouseId);
  }

  /** @param keepsMessage True for a quote the shopper didn't ask for just now, so it leaves their error on screen. */
  public async recalculateShipping(keepsMessage = false): Promise<void> {
    if (!this._state.requiresShipping) {
      return;
    }
    if (this._isPaying()) {
      this._isShippingQuoteHeld = true;
      return;
    }
    if (this.isLocalPickup) {
      await this.setFulfillmentMode("pickup", this._state.selectedPickupWarehouseId);
      return;
    }
    if (!this._state.shippingAddress.countryCode) {
      return;
    }

    this._shippingAbort?.abort();
    const controller = new AbortController();
    this._shippingAbort = controller;
    const requestId = ++this._shippingRequestId;

    if (this._slowShippingTimer !== null) {
      window.clearTimeout(this._slowShippingTimer);
    }
    this._slowShippingTimer = window.setTimeout(() => {
      if (requestId === this._shippingRequestId && this._state.isShippingLoading) {
        this._patch({ showSlowShippingMessage: true });
      }
    }, 8000);

    this._patch({
      phase: this._isSubmittingOrRedirecting() ? this._state.phase : "updatingShipping",
      isShippingLoading: true,
      showSlowShippingMessage: false,
      shippingError: null,
      generalError: keepsMessage ? this._state.generalError : "",
    });

    try {
      const response = await this._enqueueBasketWrite(() => {
        // Superseded while waiting its turn: a newer re-quote is queued behind this one.
        if (controller.signal.aborted) {
          throw new DOMException("Shipping re-quote superseded", "AbortError");
        }
        return this._api.initialize(this._buildShippingQuotePayload(), controller.signal);
      });

      if (controller.signal.aborted || requestId !== this._shippingRequestId || this._isSubmittingOrRedirecting()) {
        return;
      }

      if (!response.success) {
        const partialGroups = response.shippingGroups ?? [];
        const partialSelections = extractShippingSelections(partialGroups, this._state.shippingSelections);
        const hasItemShippingErrors = Boolean(
          response.basket?.errors?.some((e) => e.isShippingError || e.isStockError),
        );
        this._patch({
          phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
          isShippingLoading: false,
          showSlowShippingMessage: false,
          hasCalculatedShipping: true,
          shippingGroups: partialGroups,
          shippingSelections: partialSelections,
          shippingError: hasItemShippingErrors
            ? null
            : extractDetailedError(
                response,
                this.t("checkout.calculateShippingError", "Unable to calculate shipping options."),
              ),
          ...(response.basket ? { basket: response.basket } : {}),
          ...(typeof response.currencyDecimalPlaces === "number"
            ? { currencyDecimalPlaces: response.currencyDecimalPlaces }
            : {}),
        });
        void this._refreshUpsellsIfNeeded();
        return;
      }

      const previousTotal = this._state.basket.displayTotal;
      const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;

      const wasZeroTotal = this.isZeroTotalOrder;
      this._applyShippingQuote(response);

      await this.refreshAppliedGiftCards();
      this._syncExpressConfigAmounts();
      await this._refreshUpsellsIfNeeded();
      if (requestId !== this._shippingRequestId || this._isSubmittingOrRedirecting()) {
        return;
      }
      const nextCurrency = response.basket
        ? response.basket.displayCurrencyCode || response.basket.currency
        : previousCurrency;
      if (
        this._isFormReloadDue ||
        (wasZeroTotal && !this.isZeroTotalOrder) ||
        (response.basket &&
          (response.basket.displayTotal !== previousTotal || nextCurrency !== previousCurrency))
      ) {
        this._invalidatePaymentSessionAndScheduleReinit(wasZeroTotal && !this.isZeroTotalOrder);
      }
    } catch (error) {
      if (isAbortError(error) || requestId !== this._shippingRequestId || this._isSubmittingOrRedirecting()) {
        return;
      }
      this._patch({
        phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
        isShippingLoading: false,
        showSlowShippingMessage: false,
        shippingError: this.t("checkout.loadShippingError", "Unable to load shipping options. Please try again."),
      });
    } finally {
      if (requestId === this._shippingRequestId && this._slowShippingTimer !== null) {
        window.clearTimeout(this._slowShippingTimer);
        this._slowShippingTimer = null;
      }
    }
  }

  /** Call this when the request is sent, not when it is queued: a quote also saves the address it was asked for. */
  private _buildShippingQuotePayload(): InitializeCheckoutPayload {
    const addr = this._state.shippingAddress;
    return {
      countryCode: addr.countryCode,
      regionCode: addr.regionCode || null,
      stateCode: addr.regionCode || null,
      postalCode: addr.postalCode || null,
      autoSelectShipping: true,
      email: isValidEmail(this._state.email) ? this._state.email.trim() : null,
      previousShippingSelections:
        Object.keys(this._state.shippingSelections).length > 0 ? this._state.shippingSelections : undefined,
    };
  }

  private _applyShippingQuote(response: InitializeCheckoutResponse): void {
    const groups = response.shippingGroups ?? [];
    const selections = extractShippingSelections(groups, this._state.shippingSelections);
    this._patch({
      phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
      isShippingLoading: false,
      showSlowShippingMessage: false,
      shippingError: null,
      hasCalculatedShipping: true,
      shippingGroups: groups,
      shippingSelections: selections,
      deliveryDates: extractDeliveryDates(groups, this._state.deliveryDates, selections),
      ...(Array.isArray(response.pickupLocations)
        ? {
            pickupLocations: response.pickupLocations,
            hasPickupLocations: response.hasPickupLocations ?? response.pickupLocations.length > 0,
          }
        : {}),
      ...(response.basket ? { basket: response.basket } : {}),
      ...(typeof response.currencyDecimalPlaces === "number"
        ? { currencyDecimalPlaces: response.currencyDecimalPlaces }
        : {}),
      ...(response.warnings && response.warnings.length > 0 ? { discountWarnings: response.warnings } : {}),
    });
  }

  public async selectShippingOption(groupId: string, option: CheckoutShippingOptionDto): Promise<void> {
    const nextSelections = {
      ...this._state.shippingSelections,
      [groupId]: option.selectionKey,
    };

    const nextDates = { ...this._state.deliveryDates };
    if (!option.allowsDeliveryDateSelection) {
      delete nextDates[groupId];
    }

    this._clearError(`deliveryDate.${groupId}`);
    this._deliveryEdits++;
    this._patch({
      shippingSelections: nextSelections,
      deliveryDates: nextDates,
      shippingError: null,
    });
    // Drop the section-level submit error only once nothing in the shipping section still blocks the order
    // (every shipment has a method, no stock or unshippable items).
    if (!this.hasStockErrors && this.allItemsShippable && this.allShippingSelected) {
      this._clearScopedGeneralError("shipping");
    }

    await this._persistShippingSelections(nextSelections, nextDates);

    const shippingEventPayload = {
      shipping_tier: option.name,
      shipping_cost: option.cost,
      currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
      value: this._state.basket.displayTotal,
      items: this._buildAnalyticsItems(),
    };
    emitCheckoutEvent("checkout:shipping_selected", shippingEventPayload);
    emitCheckoutEvent("checkout:add_shipping_info", shippingEventPayload);
  }

  public async selectDeliveryDate(groupId: string, isoDate: string): Promise<void> {
    const group = this._state.shippingGroups.find((g) => g.groupId === groupId);
    const selectedKey = this._state.shippingSelections[groupId];
    const option = group?.shippingOptions.find((o) => o.selectionKey === selectedKey);

    if (option && isoDate) {
      const dateError = validateDeliveryDateSelection(
        isoDate,
        option,
        new Date(),
        (k, fb, ...a) => this.t(k, fb, ...a),
        this._state.culture,
      );
      if (dateError) {
        this._setError(`deliveryDate.${groupId}`, dateError);
        return;
      }
    }

    this._clearError(`deliveryDate.${groupId}`);
    const nextDates = { ...this._state.deliveryDates };
    if (isoDate) {
      nextDates[groupId] = isoDate;
    } else {
      delete nextDates[groupId];
    }

    this._deliveryEdits++;
    this._patch({ deliveryDates: nextDates });
    await this._persistShippingSelections(this._state.shippingSelections, nextDates);
  }

  // =========================================================
  // Discounts
  // =========================================================

  public setDiscountCodeInput(code: string): void {
    this._patch({ discountCodeInput: code, discountError: "" });
  }

  public dismissDiscountWarnings(): void {
    this._patch({ discountWarnings: [] });
  }

  public setGiftCardCodeInput(value: string): void {
    this._patch({ giftCardCodeInput: value, giftCardError: "", giftCardSuccess: "" });
  }

  public setGiftCardPinInput(value: string): void {
    this._patch({ giftCardPinInput: value, giftCardError: "", discountError: "" });
  }

  public toggleGiftCardPinInput(): void {
    const next = !this._state.showGiftCardPinInput;
    this._patch({
      showGiftCardPinInput: next,
      ...(next ? {} : { giftCardPinInput: "" }),
    });
  }

  public async applyPromoCode(): Promise<void> {
    const code = this._state.discountCodeInput.trim();
    if (!code || this._state.isApplyingDiscount || this._state.isApplyingGiftCard) {
      return;
    }

    // When gift cards are hidden, keep using the dedicated discount endpoint cleanly.
    if (!this._state.showGiftCardInput) {
      await this.applyDiscountCode();
      return;
    }

    this._patch({
      isApplyingDiscount: true,
      discountError: "",
      discountSuccess: "",
      discountWarnings: [],
      giftCardError: "",
      giftCardSuccess: "",
    });

    try {
      const pin = this._state.showGiftCardPinInput ? this._state.giftCardPinInput.trim() || null : null;
      const response = await this._enqueueBasketWrite(() => this._api.applyPromoCode(code, pin));
      const warnings = (response.warnings ?? []).filter((w) => typeof w === "string" && w.trim().length > 0);

      if (!response.success) {
        this._patch({
          isApplyingDiscount: false,
          discountError:
            response.message ||
            warnings[0] ||
            this.t("checkout.promoCodeInvalid", "Invalid or inapplicable discount or gift card code."),
          discountWarnings: warnings.length > 1 ? warnings.slice(1) : [],
          ...(response.basket ? { basket: response.basket } : {}),
        });
        return;
      }

      if (response.appliedType === "gift_card" && response.giftCardResult) {
        const gc = response.giftCardResult;
        const appliedMsg = this.t("checkout.giftCardApplied", "Gift card applied.");
        this._patch({
          isApplyingDiscount: false,
          discountCodeInput: "",
          giftCardPinInput: "",
          showGiftCardPinInput: false,
          discountSuccess: appliedMsg,
          appliedGiftCards: gc.appliedGiftCards ?? [],
          giftCardTotal: gc.giftCardTotal ?? 0,
          formattedGiftCardTotal: gc.formattedGiftCardTotal ?? "",
          remainingBalanceDue: gc.remainingBalanceDue ?? this._state.basket.displayTotal,
          formattedRemainingBalanceDue:
            gc.formattedRemainingBalanceDue ?? this._state.basket.formattedDisplayTotal,
          isFullyCoveredByGiftCards: Boolean(gc.isFullyCoveredByGiftCards),
          ...(gc.availableStoreCredit != null ? { availableStoreCredit: gc.availableStoreCredit } : {}),
        });
        this._syncExpressConfigAmounts();
        this._invalidatePaymentSessionAndScheduleReinit();
        this.announce(appliedMsg);
        return;
      }

      const normalizedCode = code.toUpperCase();
      const appliedDiscounts = response.basket?.appliedDiscounts ?? this._state.basket.appliedDiscounts;
      const codeRemainedApplied =
        !response.basket ||
        appliedDiscounts.some((d) => (d.code || "").trim().toUpperCase() === normalizedCode);

      if (!codeRemainedApplied) {
        const warningMessage =
          warnings[0] ||
          response.message ||
          this.t(
            "checkout.discountCodeNotCombined",
            'Discount code "{0}" could not be applied with your current discounts.',
            normalizedCode,
          );
        this._patch({
          isApplyingDiscount: false,
          discountError: warningMessage,
          discountSuccess: "",
          discountWarnings: warnings.length > 1 ? warnings.slice(1) : [],
          ...(response.basket ? { basket: response.basket } : {}),
        });
        await this.refreshAppliedGiftCards();
        this._syncExpressConfigAmounts();
        this._invalidatePaymentSessionAndScheduleReinit();
        return;
      }

      const appliedSuccess = this.t("checkout.discountCodeApplied", 'Discount code "{0}" applied.', normalizedCode);
      this._patch({
        isApplyingDiscount: false,
        discountCodeInput: "",
        giftCardPinInput: "",
        showGiftCardPinInput: false,
        discountSuccess: appliedSuccess,
        discountWarnings: warnings,
        ...(response.basket ? { basket: response.basket } : {}),
      });

      await this.refreshAppliedGiftCards();
      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit();

      const discountValue = response.discountDelta ?? this._state.basket.displayDiscount;
      emitCheckoutEvent("checkout:coupon_applied", {
        coupon: normalizedCode,
        discount: discountValue,
        discount_value: discountValue,
        currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
      });
      this.announce(appliedSuccess);
    } catch {
      this._patch({
        isApplyingDiscount: false,
        discountError: this.t("checkout.discountApplyRetryError", "Unable to apply discount code right now."),
      });
    }
  }

  public async applyGiftCard(): Promise<void> {
    const code = this._state.giftCardCodeInput.trim();
    if (!code || this._state.isApplyingGiftCard) {
      return;
    }

    this._patch({ isApplyingGiftCard: true, giftCardError: "", giftCardSuccess: "" });
    try {
      const response = await this._enqueueBasketWrite(() =>
        this._api.applyGiftCard(code, this._state.giftCardPinInput.trim() || null),
      );
      if (!response.success) {
        this._patch({
          isApplyingGiftCard: false,
          giftCardError: response.errorMessage || this.t("checkout.giftCardInvalid", "Invalid or inapplicable gift card."),
        });
        return;
      }

      const appliedMsg = this.t("checkout.giftCardApplied", "Gift card applied.");
      this._patch({
        isApplyingGiftCard: false,
        giftCardCodeInput: "",
        giftCardPinInput: "",
        giftCardSuccess: appliedMsg,
        appliedGiftCards: response.appliedGiftCards ?? [],
        giftCardTotal: response.giftCardTotal ?? 0,
        formattedGiftCardTotal: response.formattedGiftCardTotal ?? "",
        remainingBalanceDue: response.remainingBalanceDue ?? this._state.basket.displayTotal,
        formattedRemainingBalanceDue: response.formattedRemainingBalanceDue ?? this._state.basket.formattedDisplayTotal,
        isFullyCoveredByGiftCards: Boolean(response.isFullyCoveredByGiftCards),
        ...(response.availableStoreCredit !== undefined
          ? { availableStoreCredit: response.availableStoreCredit }
          : {}),
      });

      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit();
      this.announce(appliedMsg);
    } catch {
      this._patch({
        isApplyingGiftCard: false,
        giftCardError: this.t("checkout.giftCardApplyError", "Unable to apply gift card right now."),
      });
    }
  }

  public async removeGiftCard(giftCardId: string): Promise<void> {
    if (!giftCardId || this._state.removingGiftCardId) {
      return;
    }

    this._patch({
      removingGiftCardId: giftCardId,
      giftCardError: "",
      giftCardSuccess: "",
      discountSuccess: "",
      storeCreditSuccess: "",
    });
    try {
      const response = await this._enqueueBasketWrite(() => this._api.removeGiftCard(giftCardId));
      if (!response.success) {
        this._patch({
          removingGiftCardId: null,
          giftCardError: response.errorMessage || this.t("checkout.giftCardRemoveError", "Unable to remove gift card."),
        });
        return;
      }

      const wasZeroTotal = this.isZeroTotalOrder;
      this._patch({
        removingGiftCardId: null,
        appliedGiftCards: response.appliedGiftCards ?? [],
        giftCardTotal: response.giftCardTotal ?? 0,
        formattedGiftCardTotal: response.formattedGiftCardTotal ?? "",
        remainingBalanceDue: response.remainingBalanceDue ?? this._state.basket.displayTotal,
        formattedRemainingBalanceDue: response.formattedRemainingBalanceDue ?? this._state.basket.formattedDisplayTotal,
        isFullyCoveredByGiftCards: Boolean(response.isFullyCoveredByGiftCards),
        ...(response.availableStoreCredit !== undefined
          ? { availableStoreCredit: response.availableStoreCredit }
          : {}),
      });

      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit(wasZeroTotal && !this.isZeroTotalOrder);
      this.announce(this.t("checkout.giftCardRemoved", "Gift card removed."));
    } catch {
      this._patch({
        removingGiftCardId: null,
        giftCardError: this.t("checkout.giftCardRemoveRetryError", "Unable to remove gift card right now."),
      });
    }
  }

  public async applyStoreCredit(amount?: number | null): Promise<void> {
    if (this._state.isApplyingStoreCredit) {
      return;
    }

    this._patch({ isApplyingStoreCredit: true, storeCreditError: "", storeCreditSuccess: "" });
    try {
      const response = await this._enqueueBasketWrite(() => this._api.applyStoreCredit(amount));
      if (!response.success) {
        this._patch({
          isApplyingStoreCredit: false,
          storeCreditError:
            response.errorMessage || this.t("checkout.storeCreditApplyError", "Unable to apply store credit right now."),
        });
        return;
      }

      const appliedMsg = this.t("checkout.storeCreditApplied", "Store credit applied.");
      this._patch({
        isApplyingStoreCredit: false,
        storeCreditSuccess: appliedMsg,
        appliedGiftCards: response.appliedGiftCards ?? [],
        giftCardTotal: response.giftCardTotal ?? 0,
        formattedGiftCardTotal: response.formattedGiftCardTotal ?? "",
        remainingBalanceDue: response.remainingBalanceDue ?? this._state.basket.displayTotal,
        formattedRemainingBalanceDue:
          response.formattedRemainingBalanceDue ?? this._state.basket.formattedDisplayTotal,
        isFullyCoveredByGiftCards: Boolean(response.isFullyCoveredByGiftCards),
        ...(response.availableStoreCredit !== undefined
          ? { availableStoreCredit: response.availableStoreCredit }
          : {}),
      });

      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit();
      this.announce(appliedMsg);
    } catch {
      this._patch({
        isApplyingStoreCredit: false,
        storeCreditError: this.t("checkout.storeCreditApplyError", "Unable to apply store credit right now."),
      });
    }
  }

  public async removeStoreCredit(): Promise<void> {
    if (this._state.isApplyingStoreCredit) {
      return;
    }

    this._patch({ isApplyingStoreCredit: true, storeCreditError: "", storeCreditSuccess: "" });
    try {
      const response = await this._enqueueBasketWrite(() => this._api.removeStoreCredit());
      if (!response.success) {
        this._patch({
          isApplyingStoreCredit: false,
          storeCreditError:
            response.errorMessage || this.t("checkout.storeCreditRemoveError", "Unable to remove store credit right now."),
        });
        return;
      }

      const wasZeroTotal = this.isZeroTotalOrder;
      const removedMsg = this.t("checkout.storeCreditRemoved", "Store credit removed.");
      this._patch({
        isApplyingStoreCredit: false,
        storeCreditSuccess: "",
        appliedGiftCards: response.appliedGiftCards ?? [],
        giftCardTotal: response.giftCardTotal ?? 0,
        formattedGiftCardTotal: response.formattedGiftCardTotal ?? "",
        remainingBalanceDue: response.remainingBalanceDue ?? this._state.basket.displayTotal,
        formattedRemainingBalanceDue:
          response.formattedRemainingBalanceDue ?? this._state.basket.formattedDisplayTotal,
        isFullyCoveredByGiftCards: Boolean(response.isFullyCoveredByGiftCards),
        ...(response.availableStoreCredit !== undefined
          ? { availableStoreCredit: response.availableStoreCredit }
          : {}),
      });

      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit(wasZeroTotal && !this.isZeroTotalOrder);
      this.announce(removedMsg);
    } catch {
      this._patch({
        isApplyingStoreCredit: false,
        storeCreditError: this.t("checkout.storeCreditRemoveError", "Unable to remove store credit right now."),
      });
    }
  }

  /** Resolves false when the balances could not be read, so what is left to pay may be out of date. */
  public async refreshAppliedGiftCards(): Promise<boolean> {
    if (this._state.appliedGiftCards.length === 0 && !this._state.availableStoreCredit) {
      return true;
    }
    try {
      const wasZeroTotal = this.isZeroTotalOrder;
      const response = await this._api.getAppliedGiftCards();
      if (!this._isDisposed && response.success) {
        this._patch({
          appliedGiftCards: response.appliedGiftCards ?? [],
          giftCardTotal: response.giftCardTotal ?? 0,
          formattedGiftCardTotal: response.formattedGiftCardTotal ?? "",
          remainingBalanceDue: response.remainingBalanceDue ?? this._state.basket.displayTotal,
          formattedRemainingBalanceDue:
            response.formattedRemainingBalanceDue ?? this._state.basket.formattedDisplayTotal,
          isFullyCoveredByGiftCards: Boolean(response.isFullyCoveredByGiftCards),
          ...(response.availableStoreCredit !== undefined
            ? { availableStoreCredit: response.availableStoreCredit }
            : {}),
        });
        this._syncExpressConfigAmounts();
        if (wasZeroTotal && !this.isZeroTotalOrder) {
          this._invalidatePaymentSessionAndScheduleReinit(true);
        }
      }
      return response.success;
    } catch {
      return false; // A payment stops here; anything else carries on, because the server works out the cover again
    }
  }

  public async loadSavedAddresses(): Promise<void> {
    if (!this._state.isLoggedIn) {
      return;
    }
    try {
      const addresses = await this._api.getSavedAddresses();
      if (!this._isDisposed) {
        this._patch({ savedAddresses: addresses });
        await this._prefillDefaultShippingAddress();
      }
    } catch {
      // Non-critical convenience enhancement
    }
  }

  /** A signed-in customer who has not typed a delivery address yet starts from their default saved one. */
  private async _prefillDefaultShippingAddress(): Promise<void> {
    if (!this._state.requiresShipping || this.isLocalPickup || this.isWaitingForBuyer) {
      return;
    }

    const current = this._state.shippingAddress;
    const hasStartedAddress =
      Boolean(current.addressOne.trim() || current.townCity.trim() || current.postalCode.trim()) ||
      [...this._touchedAddressFields].some((key) => key.startsWith("shipping."));
    if (hasStartedAddress) {
      return;
    }

    const defaultAddress = this._state.savedAddresses.find((saved) => {
      const countryCode = (saved.countryCode ?? "").toUpperCase();
      const isBillingOnly = ["1", "billing"].includes(String(saved.addressType).toLowerCase());
      return (
        saved.isDefault &&
        !isBillingOnly &&
        Boolean(saved.addressOne?.trim()) &&
        this._state.shippingCountries.some((country) => country.code.toUpperCase() === countryCode)
      );
    });
    if (defaultAddress) {
      await this.applySavedAddress("shipping", defaultAddress.id);
    }
  }

  public async applySavedAddress(addressType: "shipping" | "billing", savedAddressId: string): Promise<void> {
    const saved = this._state.savedAddresses.find((a) => a.id === savedAddressId);
    if (!saved) return;

    const current = addressType === "shipping" ? this._state.shippingAddress : this._state.billingAddress;
    const nextCountry = (saved.countryCode || current.countryCode || "US").trim().toUpperCase();
    if (
      addressType === "shipping" &&
      this._state.requiresShipping &&
      !this.isLocalPickup &&
      this._state.shippingCountries.length > 0 &&
      !this._state.shippingCountries.some((c) => c.code.toUpperCase() === nextCountry)
    ) {
      this._patch({
        generalError: this.t(
          "checkout.shippingCountryUnavailable",
          "We are unable to ship to the country on that saved address.",
        ),
      });
      return;
    }
    const countryChanged = nextCountry !== current.countryCode.toUpperCase();
    const updated: AddressDto = {
      ...current,
      name: saved.name ?? current.name,
      company: saved.company ?? "",
      addressOne: saved.addressOne ?? "",
      addressTwo: saved.addressTwo ?? "",
      townCity: saved.townCity ?? "",
      countyState: saved.countyState ?? "",
      regionCode: saved.regionCode ?? "",
      postalCode: saved.postalCode ?? "",
      country: saved.country ?? "",
      countryCode: nextCountry,
      phone: saved.phone ?? current.phone,
    };

    this._clearAddressErrors(addressType);
    this._patch(addressType === "shipping" ? { shippingAddress: updated } : { billingAddress: updated });
    if (countryChanged && nextCountry) {
      await this.loadRegions(addressType, nextCountry);
    }
    if (addressType === "shipping" && this._state.requiresShipping && !this.isLocalPickup) {
      await this.recalculateShipping();
    }
    void this.captureCurrentAddresses();
  }

  public async applyDiscountCode(): Promise<void> {
    const code = this._state.discountCodeInput.trim();
    if (!code || this._state.isApplyingDiscount) {
      return;
    }

    this._patch({
      isApplyingDiscount: true,
      discountError: "",
      discountSuccess: "",
      discountWarnings: [],
    });
    try {
      const response = await this._enqueueBasketWrite(() => this._api.applyDiscount(code));
      const warnings = (response.warnings ?? []).filter((w) => typeof w === "string" && w.trim().length > 0);

      if (!response.success) {
        this._patch({
          isApplyingDiscount: false,
          discountError:
            response.message || warnings[0] || this.t("checkout.discountInvalid", "Invalid or inapplicable discount code."),
          discountWarnings: warnings.length > 1 ? warnings.slice(1) : [],
          ...(response.basket ? { basket: response.basket } : {}),
        });
        return;
      }

      const normalizedCode = code.toUpperCase();
      const appliedDiscounts = response.basket?.appliedDiscounts ?? this._state.basket.appliedDiscounts;
      const codeRemainedApplied =
        !response.basket ||
        appliedDiscounts.some((d) => (d.code || "").trim().toUpperCase() === normalizedCode);

      if (!codeRemainedApplied) {
        const warningMessage =
          warnings[0] ||
          response.message ||
          this.t(
            "checkout.discountCodeNotCombined",
            'Discount code "{0}" could not be applied with your current discounts.',
            normalizedCode,
          );
        this._patch({
          isApplyingDiscount: false,
          discountError: warningMessage,
          discountSuccess: "",
          discountWarnings: warnings.length > 1 ? warnings.slice(1) : [],
          ...(response.basket ? { basket: response.basket } : {}),
        });
        await this.refreshAppliedGiftCards();
        this._syncExpressConfigAmounts();
        this._invalidatePaymentSessionAndScheduleReinit();
        return;
      }

      const appliedSuccess = this.t("checkout.discountCodeApplied", 'Discount code "{0}" applied.', normalizedCode);
      this._patch({
        isApplyingDiscount: false,
        discountCodeInput: "",
        discountSuccess: appliedSuccess,
        discountWarnings: warnings,
        ...(response.basket ? { basket: response.basket } : {}),
      });

      await this.refreshAppliedGiftCards();
      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit();

      const discountValue = response.discountDelta ?? this._state.basket.displayDiscount;
      emitCheckoutEvent("checkout:coupon_applied", {
        coupon: normalizedCode,
        discount: discountValue,
        discount_value: discountValue,
        currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
      });
      this.announce(appliedSuccess);
    } catch {
      this._patch({
        isApplyingDiscount: false,
        discountError: this.t("checkout.discountApplyRetryError", "Unable to apply discount code right now."),
      });
    }
  }

  public async removeDiscount(discountId: string): Promise<void> {
    const target = this._state.basket.appliedDiscounts.find((d) => d.id === discountId);
    if (!target || target.isAutomatic || this._state.removingDiscountId) {
      return;
    }

    this._patch({ removingDiscountId: discountId, discountError: "", discountSuccess: "" });
    try {
      const response = await this._enqueueBasketWrite(() => this._api.removeDiscount(discountId));
      const warnings = (response.warnings ?? []).filter((w) => typeof w === "string" && w.trim().length > 0);
      if (!response.success) {
        this._patch({
          removingDiscountId: null,
          discountError: response.message || this.t("checkout.discountRemoveError", "Unable to remove discount."),
          ...(warnings.length > 0 ? { discountWarnings: warnings } : {}),
        });
        return;
      }

      const wasZeroTotal = this.isZeroTotalOrder;
      this._patch({
        removingDiscountId: null,
        discountWarnings: warnings,
        ...(response.basket ? { basket: response.basket } : {}),
      });

      await this.refreshAppliedGiftCards();
      this._syncExpressConfigAmounts();
      this._invalidatePaymentSessionAndScheduleReinit(wasZeroTotal && !this.isZeroTotalOrder);

      emitCheckoutEvent("checkout:coupon_removed", {
        coupon: target.code || target.name,
        discount_id: target.id,
        currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
      });
      this.announce(this.t("checkout.discountRemoved", "Discount removed."));
    } catch {
      this._patch({
        removingDiscountId: null,
        discountError: this.t("checkout.discountRemoveRetryError", "Unable to remove discount right now."),
      });
    }
  }

  // =========================================================
  // Payment Methods, Saved Methods & Vaulting
  // =========================================================

  public async refreshPaymentOptions(): Promise<void> {
    this._patch({ isPaymentLoading: true, paymentError: null });
    try {
      const options = await this._api.getPaymentOptions();
      const maybeError = options as CheckoutPaymentOptionsDto & Partial<ApiResultBase>;
      if (maybeError?.success === false || !Array.isArray(options?.providers)) {
        this._patch({
          isPaymentLoading: false,
          paymentError:
            maybeError?.errorMessage ||
            maybeError?.message ||
            this.t("checkout.loadPaymentMethodsError", "Unable to load payment methods. Please refresh the page."),
        });
        return;
      }

      const standardMethods = options.providers.filter((m) => !m.isExpressCheckout && m.showInCheckout !== false);
      const savedMethods = Array.isArray(options.savedPaymentMethods) ? options.savedPaymentMethods : [];

      const { isReplaced, ...choice } = this._keepPaymentChoice(standardMethods, this._state.isLoggedIn ? savedMethods : []);
      this._patch({
        isPaymentLoading: false,
        paymentMethods: standardMethods,
        savedPaymentMethods: savedMethods,
        canSavePaymentMethods: options.canSavePaymentMethods,
        ...choice,
      });
      if (isReplaced) {
        this._explainReplacedChoice();
      }
    } catch {
      this._patch({
        isPaymentLoading: false,
        paymentError: this.t("checkout.loadPaymentMethodsError", "Unable to load payment methods. Please refresh the page."),
      });
    }
  }

  /**
   * What the shopper chose stays chosen for as long as the shop offers it, because one press on Pay charges it. Only
   * then comes a saved card, or else the first method.
   */
  private _keepPaymentChoice(
    methods: PaymentMethodDto[],
    savedMethods: StorefrontSavedMethodDto[],
    prefersSavedMethod = false,
  ): Pick<CheckoutEngineState, "selectedSavedMethodId" | "selectedPaymentMethodKey"> & { isReplaced: boolean } {
    const { selectedSavedMethodId, selectedPaymentMethodKey } = this._state;
    const usableSavedMethods = savedMethods.filter((m) => !m.isExpired);
    if (selectedSavedMethodId && usableSavedMethods.some((m) => m.id === selectedSavedMethodId)) {
      return { selectedSavedMethodId, selectedPaymentMethodKey: "", isReplaced: false };
    }

    const isOffered = methods.some((m) => getPaymentMethodKey(m) === selectedPaymentMethodKey);
    const savedMethod = usableSavedMethods.find((m) => m.isDefault) ?? usableSavedMethods[0];
    if ((isOffered && !(prefersSavedMethod && savedMethod)) || (!savedMethod && methods.length === 0)) {
      return { selectedSavedMethodId: null, selectedPaymentMethodKey, isReplaced: false };
    }

    return {
      selectedSavedMethodId: savedMethod?.id ?? null,
      selectedPaymentMethodKey: savedMethod ? "" : getPaymentMethodKey(methods[0]),
      isReplaced: !isOffered && Boolean(selectedSavedMethodId || selectedPaymentMethodKey),
    };
  }

  private _explainReplacedChoice(): void {
    const message = this.t(
      "checkout.paymentMethodReplaced",
      "The payment method you chose is no longer available. Please check how you want to pay.",
    );
    this._paymentFailure = { message, explainsReload: true }; // Stays while the form of the other method loads
    this._patch({ paymentError: message });
    this.announce(message);
  }

  public async selectSavedPaymentMethod(savedMethodId: string): Promise<void> {
    if (this._isPaying()) {
      return; // Another choice would take the form off the page that is charging the shopper now
    }
    const saved = this._state.savedPaymentMethods.find((m) => m.id === savedMethodId);
    if (!saved || saved.isExpired) {
      return;
    }
    await this._paymentHost.teardownCurrentAdapter(true);
    this._clearScopedGeneralError("payment");
    this._forgetReplacedCardForm();
    this._patch({
      selectedSavedMethodId: saved.id,
      selectedPaymentMethodKey: "",
      paymentSession: null,
      invoiceId: null,
      paymentError: null,
      isCreditLimitExceeded: false,
    });

    await this._syncSelectedPaymentMethodFee(saved.providerAlias, resolveSavedMethodAlias(saved));
    emitCheckoutEvent("checkout:add_payment_info", {
      payment_type: saved.displayLabel || saved.providerAlias,
      currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
      value: this._state.basket.displayTotal,
      items: this._buildAnalyticsItems(),
    });
  }

  public async selectPaymentMethod(method: PaymentMethodDto): Promise<void> {
    if (this._isPaying()) {
      return;
    }
    const key = getPaymentMethodKey(method);
    if (key === this._state.selectedPaymentMethodKey && !this._state.selectedSavedMethodId) {
      return;
    }

    await this._paymentHost.teardownCurrentAdapter(true);
    this._clearScopedGeneralError("payment");
    this._forgetReplacedCardForm();
    this._patch({
      selectedSavedMethodId: null,
      selectedPaymentMethodKey: key,
      paymentSession: null,
      invoiceId: null,
      paymentError: null,
      isCreditLimitExceeded: false,
      ...(!method.supportsVaulting ? { savePaymentMethod: false, setAsDefaultMethod: false } : {}),
    });

    await this._syncSelectedPaymentMethodFee(method.providerAlias, method.methodAlias);
    emitCheckoutEvent("checkout:add_payment_info", {
      payment_type: method.displayName || method.methodAlias || method.providerAlias,
      currency: this._state.basket.displayCurrencyCode || this._state.basket.currency,
      value: this._state.basket.displayTotal,
      items: this._buildAnalyticsItems(),
    });

    await this.onPaymentMethodActivated(method);
  }

  private async _syncSelectedPaymentMethodFee(
    providerAlias: string | null | undefined,
    methodAlias: string | null | undefined,
  ): Promise<void> {
    if (typeof this._api.selectPaymentMethod !== "function" || this.isWaitingForBuyer) {
      return;
    }
    try {
      const updatedBasket = await this._enqueueBasketWrite(() =>
        this._api.selectPaymentMethod({
          providerAlias: providerAlias ?? null,
          methodAlias: methodAlias ?? null,
        }),
      );
      if (updatedBasket && typeof updatedBasket.total === "number") {
        const warnings = (updatedBasket.warnings ?? []).filter(
          (w): w is string => typeof w === "string" && w.trim().length > 0,
        );
        this._patch({
          basket: updatedBasket,
          ...(warnings.length > 0 ? { discountWarnings: warnings } : {}),
        });
        await this.refreshAppliedGiftCards();
        this._syncExpressConfigAmounts();
      }
    } catch {
      // Non-fatal: server will still calculate authoritatively when creating invoice.
    }
  }

  private async _checkPurchaseOrderCreditStatus(): Promise<void> {
    if (!this._state.isLoggedIn || !isValidEmail(this._state.email)) {
      this._patch({ isCreditLimitExceeded: false });
      return;
    }
    try {
      const credit = await this._api.checkCreditStatus(this._state.email.trim());
      this._patch({ isCreditLimitExceeded: credit.creditLimitExceeded === true });
    } catch {
      this._patch({ isCreditLimitExceeded: false });
    }
  }

  public async onPaymentMethodActivated(method: PaymentMethodDto): Promise<void> {
    // Check credit limit when Purchase Order is selected (exact alias match)
    if (method.methodAlias?.toLowerCase() === "purchaseorder") {
      await this._checkPurchaseOrderCreditStatus();
    }

    if (
      method.integrationType === IntegrationType.HostedFields ||
      method.integrationType === IntegrationType.Widget ||
      method.integrationType === IntegrationType.DirectForm
    ) {
      await this.initializeSelectedPaymentForm();
    }
  }

  public setSavePaymentMethod(save: boolean): void {
    this._patch({
      savePaymentMethod: save,
      ...(save ? {} : { setAsDefaultMethod: false }),
    });

    const active = this.selectedPaymentMethod;
    const session = this._state.paymentSession;
    if (!active || active.integrationType !== IntegrationType.HostedFields || !session) {
      return;
    }

    // Providers only take this choice server-side (Stripe rejects setup_future_usage at confirm time). Where the
    // adapter can re-read its session, the server updates the existing one and the form keeps the typed card.
    const adapter = this._paymentHost.currentAdapter;
    if (
      adapter &&
      session.sessionId &&
      session.providerAlias &&
      typeof adapter.refreshSession === "function" &&
      typeof this._api.updatePaymentSessionVault === "function"
    ) {
      void this._applyVaultChoiceInPlace(session, adapter);
      return;
    }

    this._reloadPaymentFormForVaultChoice();
  }

  /** Fallback for providers that cannot change an existing session: a fresh session, so the form reloads. */
  private _reloadPaymentFormForVaultChoice(): void {
    this._invalidatePaymentSessionAndScheduleReinit();
    this.announce(
      this.t("checkout.paymentFormReloading", "Updating the payment form. Enter your card details once it has reloaded."),
    );
  }

  private async _applyVaultChoiceInPlace(
    session: PaymentSessionResultDto,
    adapter: IMerchelloPaymentAdapter,
  ): Promise<void> {
    const isStillCurrent = (): boolean =>
      this._state.paymentSession === session && this._paymentHost.currentAdapter === adapter && !this._isDisposed;

    try {
      // Queued with the other checkout writes, so a Pay press right after ticking the box waits until the
      // session and the form both carry the choice. The value is read when the request runs, so after a quick
      // tick / untick the last request always carries the final choice.
      await this._enqueueBasketWrite(async () => {
        // A newer session (created meanwhile) was already built with the current choice.
        if (!isStillCurrent()) {
          return;
        }
        const result = await this._api.updatePaymentSessionVault({
          providerAlias: session.providerAlias ?? "",
          methodAlias: session.methodAlias ?? null,
          sessionId: session.sessionId ?? "",
          savePaymentMethod: this._state.savePaymentMethod,
        });
        if (!isStillCurrent()) {
          return;
        }
        if (!result.success) {
          throw new Error(result.errorMessage || "Payment session could not be updated.");
        }
        await this._refreshPaymentFormWithinTimeout(adapter);
      });
    } catch {
      // Could not be changed in place (provider refused, network, form could not refresh): fall back to a
      // fresh session, which always carries the choice but reloads the form. Never under a submission.
      if (isStillCurrent() && !this._isSubmittingOrRedirecting()) {
        this._reloadPaymentFormForVaultChoice();
      }
    }
  }

  /** The provider SDK call holds the write queue (and so a Pay press), which makes an unbounded wait unsafe. */
  private async _refreshPaymentFormWithinTimeout(adapter: IMerchelloPaymentAdapter, timeoutMs = 10000): Promise<void> {
    let timer = 0;
    try {
      await Promise.race([
        Promise.resolve(adapter.refreshSession?.()),
        new Promise<never>((_, reject) => {
          timer = window.setTimeout(() => reject(new Error("Payment form refresh timed out.")), timeoutMs);
        }),
      ]);
    } finally {
      window.clearTimeout(timer);
    }
  }

  public setSetAsDefaultMethod(isDefault: boolean): void {
    this._patch({
      setAsDefaultMethod: isDefault,
      ...(isDefault ? { savePaymentMethod: true } : {}),
    });
  }

  /** @param reason Shown while the form loads and after it. By default that is why the last payment failed, if still shown. */
  public async initializeSelectedPaymentForm(
    reason: string | null = this._isPaymentFailureShown() ? this._state.paymentError : null,
  ): Promise<PaymentSessionResultDto | null> {
    if (this._isPaying()) {
      this._isFormReloadHeld = true;
      return null;
    }

    const method = this.selectedPaymentMethod;
    if (!method || !this.canInitializePaymentForm(method)) {
      return null;
    }

    // This is the reload that was waiting
    if (this._paymentReinitTimer !== null) {
      window.clearTimeout(this._paymentReinitTimer);
      this._paymentReinitTimer = null;
    }
    this._isFormReloadDue = false;
    const requestId = ++this._paymentInitRequestId;
    let paymentDetailsKey = this._buildPaymentDetailsKey();
    this._patch({
      phase: this._isSubmittingOrRedirecting() ? this._state.phase : "initializingPayment",
      isPaymentFormInitializing: true,
      paymentError: reason,
    });

    try {
      // Ensure email is captured when valid so backend can initialize provider customer/session cleanly
      const trimmedEmail = this._state.email.trim();
      if (isValidEmail(trimmedEmail) && trimmedEmail !== this._lastCapturedEmail && !this.isWaitingForBuyer) {
        const captureRes = await this._enqueueBasketWrite(() => this._api.captureEmail(trimmedEmail));
        if (captureRes.success) {
          this._lastCapturedEmail = trimmedEmail;
        }
      }

      if (requestId !== this._paymentInitRequestId || this._isDisposed || this._isSubmittingOrRedirecting()) {
        return null;
      }

      // For HostedFields / Widget / invoice-backed DirectForm, persist complete addresses and pending notes so session validation passes cleanly
      if (!this._isDeferredDirectForm(method)) {
        await this.captureCurrentAddresses();
        // Saving a new postcode clears the saved delivery choice until it is quoted again. A session opened in
        // between would be for the wrong order, so get the waiting quote first.
        if (this._postalDebounceTimer !== null && requestId === this._paymentInitRequestId) {
          window.clearTimeout(this._postalDebounceTimer);
          this._postalDebounceTimer = null;
          await this.recalculateShipping(true);
          paymentDetailsKey = this._buildPaymentDetailsKey();
        }
      }
      if (this._orderNotesDirty) {
        await this.flushOrderNotes();
      }

      if (requestId !== this._paymentInitRequestId || this._isDisposed || this._isSubmittingOrRedirecting()) {
        return null;
      }
      if (!this.canInitializePaymentForm(method)) {
        this._isFormReloadDue = true; // A new quote can say that an item cannot be delivered
        this._patch({ phase: "idle", isPaymentFormInitializing: false });
        return null;
      }

      const session = await this._enqueueBasketWrite(() =>
        this._api.initiatePayment({
          providerAlias: method.providerAlias,
          methodAlias: method.methodAlias || null,
          returnUrl: getReturnUrl(),
          cancelUrl: getCancelUrl(),
          savePaymentMethod: this._state.savePaymentMethod,
          acceptedTerms: this._state.acceptedTerms,
          acceptedRecurringBilling: this._state.acceptedRecurringBilling,
          quoteTotalShown: this._state.basket.quoteTotal,
          ...getOrderTotalShown(this._state.basket),
        }),
      );

      if (requestId !== this._paymentInitRequestId || this._isDisposed || this._isSubmittingOrRedirecting()) {
        return null;
      }

      if (!session.success) {
        // Any other refusal has the default integration type, which is Redirect too, but names no provider
        if (session.integrationType === IntegrationType.Redirect && session.providerAlias) {
          // Provider dynamically switched a Widget/HostedFields method to Redirect and deferred redirect
          // until the shopper grants mandatory consent and clicks the standard submit button.
          await this._paymentHost.teardownCurrentAdapter(false);
          if (requestId === this._paymentInitRequestId && !this._isSubmittingOrRedirecting()) {
            this._patch({
              paymentSession: {
                ...session,
                providerAlias: session.providerAlias || method.providerAlias,
                methodAlias: session.methodAlias || method.methodAlias || "",
                redirectUrl: null,
              },
              invoiceId: session.invoiceId ?? this._state.invoiceId,
              phase: "idle",
              isPaymentFormInitializing: false,
              paymentError: null,
            });
          }
          return null;
        }
        if (session.errorMessageKey === TOTAL_CHANGED_KEY) {
          // The server now knows that this page shows the new total, so the next try gets a session
          await this._showOrderTotal(session, () => this.refreshStateFromServer());
          return requestId === this._paymentInitRequestId && !this._isDisposed && !this._isSubmittingOrRedirecting()
            ? this.initializeSelectedPaymentForm(this._getTotalChangedMessage())
            : null;
        }
        this._isFormReloadDue = true;
        this._patch({
          phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
          isPaymentFormInitializing: false,
          paymentError: this._getSessionError(session) || this.t("checkout.initializePaymentError", "Unable to initialize payment form."),
        });
        void this._loadPaymentHold();
        return null;
      }

      if (session.integrationType === IntegrationType.Redirect) {
        // Never trigger an unsolicited off-site redirect during background form initialization.
        // Store the session as Redirect (without navigating) so the standard submit button renders
        // and submitOrder() enforces mandatory terms/recurring consent before redirecting.
        await this._paymentHost.teardownCurrentAdapter(false);
        if (requestId === this._paymentInitRequestId && !this._isSubmittingOrRedirecting()) {
          this._patch({
            paymentSession: {
              ...session,
              providerAlias: session.providerAlias || method.providerAlias,
              methodAlias: session.methodAlias || method.methodAlias || "",
              redirectUrl: null,
            },
            invoiceId: session.invoiceId ?? null,
            phase: "idle",
            isPaymentFormInitializing: false,
          });
        }
        return session;
      }

      this._paymentDetailsKey = paymentDetailsKey;
      this._patch({
        paymentSession: session,
        invoiceId: session.invoiceId ?? null,
      });

      // Wait one microtask / animation frame so container elements exist in Light DOM
      await new Promise<void>((resolve) => requestAnimationFrame(() => resolve()));
      if (requestId !== this._paymentInitRequestId || this._isDisposed || this._isSubmittingOrRedirecting()) {
        return null;
      }

      const containerId = PAYMENT_CONTAINER_IDS[session.integrationType] ?? "hosted-fields-container";
      await this._paymentHost.handlePaymentFlow(session, {
        containerId,
        onReady: () => {
          if (requestId === this._paymentInitRequestId && !this._isSubmittingOrRedirecting()) {
            this._patch({ phase: "idle", isPaymentFormInitializing: false });
          }
        },
        onError: (err) => {
          if (requestId === this._paymentInitRequestId && !this._isSubmittingOrRedirecting()) {
            this._patch({
              phase: "idle",
              isPaymentFormInitializing: false,
              paymentError: err.message || this.t("checkout.paymentFormSetupFailed", "Payment form setup failed."),
            });
          }
        },
      });

      if (requestId === this._paymentInitRequestId && !this._isSubmittingOrRedirecting()) {
        this._patch({ phase: "idle", isPaymentFormInitializing: false });
        this._explainReplacedCardForm();
      }
      return session;
    } catch (error) {
      if (requestId !== this._paymentInitRequestId || this._isSubmittingOrRedirecting()) {
        return null;
      }
      const message = this._describeError(
        error,
        this.t("checkout.initializePaymentError", "Unable to initialize payment form."),
      );
      this._isFormReloadDue = true;
      this._patch({
        phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
        isPaymentFormInitializing: false,
        paymentError: message,
      });
      return null;
    }
  }

  private _getSessionError(session: PaymentSessionResultDto): string {
    return session.errorMessage ? this._translateReason(session.errorMessage, session.errorMessageKey) : "";
  }

  private async _describeWidgetRefusal(refusal: WidgetOrderRefusal): Promise<string | null> {
    if (refusal.errorMessageKey === TOTAL_CHANGED_KEY) {
      await this._showOrderTotal(refusal, () => this.refreshStateFromServer());
      return this._getTotalChangedMessage(refusal.formattedTotal);
    }
    return refusal.errorMessage ? this._translateReason(refusal.errorMessage, refusal.errorMessageKey) : null;
  }

  private _isPaymentFailureShown(): boolean {
    return this._paymentFailure !== null && this._paymentFailure.message === this._state.paymentError;
  }

  // =========================================================
  // Order Terms & UI Toggles
  // =========================================================

  public setAcceptedTerms(accepted: boolean): void {
    this._clearError("acceptedTerms");
    this._patch({ acceptedTerms: accepted });
  }

  public setAcceptedRecurringBilling(accepted: boolean): void {
    this._clearError("acceptedRecurringBilling");
    this._patch({ acceptedRecurringBilling: accepted });
  }

  public toggleMobileSummary(): void {
    this._patch({ isMobileSummaryExpanded: !this._state.isMobileSummaryExpanded });
  }

  public async openTermsModal(key: string): Promise<void> {
    const cleanKey = key.replace(/[^a-zA-Z]/g, "").toLowerCase() || "terms";
    const title =
      cleanKey === "privacy" || cleanKey === "privacypolicy"
        ? this.t("checkout.privacyPolicy", "Privacy Policy")
        : cleanKey === "terms" || cleanKey === "termsandconditions"
          ? this.t("checkout.termsAndConditions", "Terms & Conditions")
          : cleanKey === "refund" || cleanKey === "refundpolicy" || cleanKey === "returnpolicy" || cleanKey === "returns"
            ? this.t("checkout.refundPolicy", "Refund Policy")
            : cleanKey === "shipping" || cleanKey === "shippingpolicy"
              ? this.t("checkout.shippingPolicy", "Shipping Policy")
              : cleanKey.charAt(0).toUpperCase() + cleanKey.slice(1);

    this._patch({
      isTermsModalOpen: true,
      termsModalTitle: title,
      isTermsLoading: !this._termsCache.has(cleanKey),
      termsModalHtml: this._termsCache.get(cleanKey) ?? "",
    });
    document.body.style.overflow = "hidden";

    if (this._termsCache.has(cleanKey)) {
      return;
    }

    this._termsAbort?.abort();
    const controller = new AbortController();
    this._termsAbort = controller;

    try {
      const response = await this._api.getTermsContent(cleanKey, controller.signal);
      if (controller.signal.aborted) return;

      const html = response.success && response.html
        ? sanitizeRichHtml(response.html)
        : `<p class="text-gray-500">${escapeHtml(response.message || this.t("checkout.noPolicyContent", "No content available."))}</p>`;

      if (response.success && response.html) {
        this._termsCache.set(cleanKey, html);
      }

      this._patch({ isTermsLoading: false, termsModalHtml: html });
    } catch (error) {
      if (isAbortError(error)) return;
      this._patch({
        isTermsLoading: false,
        termsModalHtml: `<p class="text-red-600">${escapeHtml(this.t("checkout.loadPolicyError", "Unable to load policy content. Please try again."))}</p>`,
      });
    }
  }

  public closeTermsModal(): void {
    this._patch({ isTermsModalOpen: false });
    document.body.style.overflow = "";
  }

  // =========================================================
  // Upsells (Interstitial, Inline, OrderBump)
  // =========================================================

  public dismissInterstitial(): void {
    this._patch({ isInterstitialDismissed: true, paymentError: null });
    CheckoutEngine._rememberInterstitialDismissed(this._state.basket.id);
    this.announce(this.t("checkout.continuingToCheckout", "Continuing to checkout."));

    const activeMethod = this.selectedPaymentMethod;
    if (activeMethod && !this._state.paymentSession && this.canInitializePaymentForm(activeMethod)) {
      void this.onPaymentMethodActivated(activeMethod);
    }
  }

  public toggleInlineUpsells(): void {
    this._patch({ isInlineUpsellsCollapsed: !this._state.isInlineUpsellsCollapsed });
  }

  public selectUpsellVariant(productRootId: string, variantProductId: string): void {
    this._patch({
      selectedUpsellVariants: {
        ...this._state.selectedUpsellVariants,
        [productRootId]: variantProductId,
      },
    });
  }

  public markUpsellSurfaceVisible(surface: "interstitial" | "inline" | "orderBump"): void {
    const suggestions: UpsellSuggestionDto[] = this._state.upsells[surface] ?? [];
    if (suggestions.length === 0) {
      return;
    }

    const events: { upsellRuleId: string; productId: string; eventType: "Impression"; displayLocation: number }[] = [];
    for (const suggestion of suggestions) {
      for (const product of suggestion.products) {
        const key = `${surface}:${suggestion.upsellRuleId}:${product.productId}`;
        if (!this._trackedImpressions.has(key)) {
          this._trackedImpressions.add(key);
          events.push({
            upsellRuleId: suggestion.upsellRuleId,
            productId: product.productId,
            eventType: "Impression",
            displayLocation: 1,
          });
        }
      }
    }

    if (events.length > 0) {
      void this._api.trackUpsellEvents(events).catch(() => undefined);
    }
  }

  public findMatchingBasketLineItem(product: UpsellProductDto): CheckoutLineItemDto | null {
    const candidateProductIds = new Set<string>();
    if (product.productId) {
      candidateProductIds.add(product.productId.toLowerCase());
    }
    const selectedVariantId = this._state.selectedUpsellVariants[product.productRootId];
    if (selectedVariantId) {
      candidateProductIds.add(selectedVariantId.toLowerCase());
    }
    for (const v of product.variants ?? []) {
      if (v.productId) {
        candidateProductIds.add(v.productId.toLowerCase());
      }
    }

    const candidateSkus = new Set<string>();
    if (product.sku) {
      candidateSkus.add(product.sku.toLowerCase());
    }
    for (const v of product.variants ?? []) {
      if (v.sku) {
        candidateSkus.add(v.sku.toLowerCase());
      }
    }

    for (const item of this._state.basket.lineItems) {
      if (item.lineItemType !== 0 && item.lineItemType !== "Product") {
        continue;
      }
      if (item.productId && candidateProductIds.has(item.productId.toLowerCase())) {
        return item;
      }
      if (!item.productId && item.sku && candidateSkus.has(item.sku.toLowerCase())) {
        return item;
      }
    }
    return null;
  }

  public async toggleOrderBump(
    product: UpsellProductDto,
    upsellRuleId: string,
    checked: boolean,
  ): Promise<void> {
    if (checked) {
      await this.addUpsellProduct(product, upsellRuleId);
      return;
    }

    const existingLine = this.findMatchingBasketLineItem(product);
    if (!existingLine) {
      this._patch({
        addedUpsellRootIds: this._state.addedUpsellRootIds.filter((id) => id !== product.productRootId),
      });
      return;
    }

    await this.removeBasketLineItem(existingLine.id, product.productRootId);
  }

  public async removeBasketLineItem(lineItemId: string, upsellProductRootId?: string): Promise<void> {
    if (!lineItemId || this._state.removingLineItemId || this._state.addingUpsellProductId) {
      return;
    }

    this._patch({ removingLineItemId: lineItemId, generalError: "" });
    try {
      const result = await this._enqueueBasketWrite(() => this._api.removeLineItemFromBasket(lineItemId));
      if (!result.success) {
        this._patch({
          removingLineItemId: null,
          generalError: result.message || this.t("checkout.removeItemOrderError", "Unable to remove item from your order."),
        });
        return;
      }

      if (upsellProductRootId) {
        this._patch({
          addedUpsellRootIds: this._state.addedUpsellRootIds.filter((id) => id !== upsellProductRootId),
        });
      }

      const removeWarnings = (result.warnings ?? []).filter(
        (w): w is string => typeof w === "string" && w.trim().length > 0,
      );

      if (this._state.requiresShipping && this._state.shippingAddress.countryCode) {
        await this.recalculateShipping();
      }
      await this.refreshStateFromServer();

      if (removeWarnings.length > 0) {
        const merged = Array.from(new Set([...this._state.discountWarnings, ...removeWarnings]));
        this._patch({ discountWarnings: merged });
      }

      if (this._state.basket.isEmpty || this._state.basket.lineItems.length === 0) {
        this._patch({ removingLineItemId: null });
        return;
      }

      this._invalidatePaymentSessionAndScheduleReinit();

      this._patch({ removingLineItemId: null });
      this.announce(this.t("checkout.itemRemovedAnnouncement", "Item removed from your order."));
    } catch {
      this._patch({
        removingLineItemId: null,
        generalError: this.t("checkout.removeItemOrderError", "Unable to remove item from your order."),
      });
    }
  }

  public async addUpsellProduct(product: UpsellProductDto, upsellRuleId: string): Promise<void> {
    if (this._state.addingUpsellProductId || this._state.removingLineItemId) {
      return;
    }

    const productIdToAdd = product.hasVariants
      ? this._state.selectedUpsellVariants[product.productRootId]
      : product.productId;

    if (!productIdToAdd) {
      this.announce(this.t("checkout.selectOptionBeforeAdding", "Please select an option before adding."));
      return;
    }

    this._patch({ addingUpsellProductId: product.productId, generalError: "" });
    try {
      void this._api
        .trackUpsellEvents([
          {
            upsellRuleId,
            productId: productIdToAdd,
            eventType: "Click",
            displayLocation: 1,
          },
        ])
        .catch(() => undefined);

      const addResult = await this._enqueueBasketWrite(() => this._api.addProductToBasket(productIdToAdd, 1));
      if (!addResult.success) {
        this._patch({
          addingUpsellProductId: null,
          generalError: addResult.message || this.t("checkout.addItemOrderError", "Unable to add item to your order."),
        });
        return;
      }

      const addedRoots = this._state.addedUpsellRootIds.includes(product.productRootId)
        ? this._state.addedUpsellRootIds
        : [...this._state.addedUpsellRootIds, product.productRootId];

      this._patch({ addedUpsellRootIds: addedRoots });

      const addWarnings = (addResult.warnings ?? []).filter(
        (w): w is string => typeof w === "string" && w.trim().length > 0,
      );

      if (this._state.requiresShipping && this._state.shippingAddress.countryCode) {
        await this.recalculateShipping();
      }
      await this.refreshStateFromServer();
      if (addWarnings.length > 0) {
        const merged = Array.from(new Set([...this._state.discountWarnings, ...addWarnings]));
        this._patch({ discountWarnings: merged });
      }
      this._invalidatePaymentSessionAndScheduleReinit();

      this._patch({ addingUpsellProductId: null });
      this.announce(this.t("checkout.itemAddedAnnouncement", "{0} added to your order.", product.name));
    } catch {
      this._patch({
        addingUpsellProductId: null,
        generalError: this.t("checkout.addItemOrderError", "Unable to add item to your order."),
      });
    }
  }

  // =========================================================
  // Order Validation & Submission
  // =========================================================

  /** Contact, account password and address checks: everything that must be right before payment can start. */
  private _collectContactAndAddressErrors(): Record<string, string> {
    const errors: Record<string, string> = {};
    const s = this._state;
    const translate = (k: string, fb: string, ...a: Array<string | number>): string => this.t(k, fb, ...a);

    if (!isValidEmail(s.email)) {
      errors.email = this.t("checkout.invalidEmail", "Please enter a valid email address.");
    }

    if (this.isAccountRequired && !s.isLoggedIn) {
      if (!s.newAccountPassword) {
        errors.password = this.hasSubscriptionItems
          ? this.t(
              "checkout.passwordRequiredSubscription",
              "An account password is required to manage recurring subscriptions.",
            )
          : s.hasDigitalProducts
            ? this.t("checkout.passwordRequiredDigital", "An account password is required for digital products.")
            : this.t("checkout.passwordRequiredAccount", "An account password is required to place an order.");
      } else if (!s.isPasswordValid) {
        errors.password =
          s.passwordErrors[0] ||
          this.t("checkout.passwordRequirementsError", "Please enter a password that meets all requirements.");
      }
    } else if (s.createAccount && !s.isLoggedIn && s.newAccountPassword && !s.isPasswordValid) {
      errors.password =
        s.passwordErrors[0] ||
        this.t("checkout.passwordRequirementsError", "Please enter a password that meets all requirements.");
    }

    const requireCompany = this.isCompanyRequired;
    if (s.requiresShipping && !this.isLocalPickup) {
      Object.assign(
        errors,
        validateAddressFields("shipping", s.shippingAddress, {
          requirePhone: s.billingSameAsShipping && s.isBillingPhoneRequired,
          requireRegion: s.shippingRegions.length > 0,
          requireCompany,
          t: translate,
        }),
      );

      if (!s.billingSameAsShipping) {
        Object.assign(
          errors,
          validateAddressFields("billing", s.billingAddress, {
            requirePhone: s.isBillingPhoneRequired,
            requireRegion: s.billingRegions.length > 0,
            requireCompany,
            t: translate,
          }),
        );
      }
    } else {
      Object.assign(
        errors,
        validateAddressFields("billing", s.billingAddress, {
          requirePhone: s.isBillingPhoneRequired,
          requireRegion: s.billingRegions.length > 0,
          requireCompany,
          t: translate,
        }),
      );
    }

    return errors;
  }

  public validateForSubmit(): boolean {
    const s = this._state;
    const translate = (k: string, fb: string, ...a: Array<string | number>): string => this.t(k, fb, ...a);
    const errors = this._collectContactAndAddressErrors();

    if (s.requiresShipping) {
      for (const group of s.shippingGroups) {
        const selectedKey = s.shippingSelections[group.groupId];
        const option = group.shippingOptions.find((o) => o.selectionKey === selectedKey);
        const chosenDate = s.deliveryDates[group.groupId];
        if (option?.allowsDeliveryDateSelection && chosenDate) {
          const dateError = validateDeliveryDateSelection(
            chosenDate,
            option,
            new Date(),
            translate,
            this._state.culture,
          );
          if (dateError) {
            errors[`deliveryDate.${group.groupId}`] = dateError;
          }
        }
      }
    }

    if (s.orderTerms.showCheckbox && s.orderTerms.checkboxRequired && !s.acceptedTerms) {
      errors.acceptedTerms = this.t(
        "checkout.termsRequiredError",
        "You must agree to the terms and conditions to place your order.",
      );
    }

    if (this.hasSubscriptionItems && !s.acceptedRecurringBilling) {
      errors.acceptedRecurringBilling = this.t(
        "checkout.recurringBillingRequired",
        "You must authorise recurring subscription billing to place this order.",
      );
    }

    let generalError = "";
    let generalErrorScope: "shipping" | "payment" | "" = "";
    if (this.availabilityProblem) {
      generalError = this.availabilityProblem;
      generalErrorScope = "shipping";
    } else if (!this.allShippingSelected) {
      generalError = this.isLocalPickup
        ? this.t("checkout.selectPickupLocation", "Select pickup location")
        : this.t("checkout.selectShippingEveryShipment", "Please select a shipping method for every shipment.");
      generalErrorScope = "shipping";
    } else if (!this.isZeroTotalOrder && !this.selectedPaymentMethod && !this.selectedSavedMethod) {
      // With nothing to choose from, "please select" would be a dead end: say what is actually wrong.
      const hasAnyMethod = this._state.paymentMethods.length > 0 || this._state.savedPaymentMethods.length > 0;
      generalError = hasAnyMethod
        ? this.t("checkout.selectPaymentMethod", "Please select a payment method.")
        : this.hasSubscriptionItems
          ? this.t(
              "checkout.noSubscriptionPaymentMethodsAvailable",
              "No subscription-capable payment methods are currently available for your cart. Please contact support.",
            )
          : this.t(
              "checkout.noPaymentMethodsAvailable",
              "No payment methods are currently available. Please contact support.",
            );
      generalErrorScope = "payment";
    }

    this._scopedGeneralError = generalError && generalErrorScope ? { message: generalError, scope: generalErrorScope } : null;
    this._patch({ errors, generalError });
    return Object.keys(errors).length === 0 && !generalError;
  }

  /**
   * Account-required orders (digital goods, subscriptions) paid with a form that loads in the page: create the
   * account first, then load the form. Without this the shopper's first "Pay" could only ever fail, because
   * there are no card fields to fill in until the account exists.
   */
  public async createAccountAndContinue(): Promise<void> {
    if (!this.isPaymentFormWaitingForAccount || this._isSubmittingOrRedirecting() || this._state.isPaymentFormInitializing) {
      return;
    }

    const agreed = this._getAmountDue();
    const errors = this._collectContactAndAddressErrors();
    if (Object.keys(errors).length > 0) {
      const errorCount = Object.keys(errors).length;
      this._patch({ errors, paymentError: null });
      this.announce(
        errorCount === 1
          ? this.t("checkout.fixFormErrorSingle", "Please fix 1 form error before continuing.")
          : this.t("checkout.fixFormErrorsPlural", "Please fix {0} form errors before continuing.", errorCount),
      );
      return;
    }

    this._patch({ isPaymentFormInitializing: true, paymentError: null, generalError: "" });
    try {
      const result = await this._enqueueBasketWrite(() =>
        this._api.saveAddresses(this._buildSaveAddressesPayload(this._state.newAccountPassword || null)),
      );
      if (!result.success) {
        this._patch({
          isPaymentFormInitializing: false,
          paymentError: extractDetailedError(result, this.t("checkout.saveAddressesError", "Unable to save addresses.")),
        });
        return;
      }

      await this.refreshStateFromServer();
      this._patch({ isPaymentFormInitializing: false });
      if (!this._state.isLoggedIn) {
        this._patch({
          paymentError: this.t(
            "checkout.accountCreationFailed",
            "We couldn't create an account with these details. If you already have an account, sign in above.",
          ),
        });
        return;
      }

      this._patch({ newAccountPassword: "", createAccount: false });
      this.announce(
        this.t("checkout.accountCreatedEnterPayment", "Account created. Enter your payment details to complete your order."),
      );
      if (this.isWaitingForBuyer) {
        await this._startBuyerPayment(agreed);
      } else {
        await this.initializeSelectedPaymentForm();
      }
    } catch {
      this._patch({
        isPaymentFormInitializing: false,
        paymentError: this.t("checkout.saveAddressesError", "Unable to save addresses."),
      });
    }
  }

  /**
   * The buyer of an agent's checkout presses Pay for the first time: from here the agent cannot pay, and the prices and
   * tax are theirs when they are signed in.
   * @returns Whether the payment can go on at once. Not when the total has changed, or a payment form must be filled in.
   */
  private async _startBuyerPayment(agreed: AmountDue): Promise<boolean> {
    if (this._isStartingBuyerPayment) {
      return false;
    }
    this._isStartingBuyerPayment = true;
    this._patch({ paymentError: null, generalError: "" });
    try {
      const started = await this._enqueueBasketWrite(() => startCheckoutPayment());
      if (!started.success) {
        const message = this._translateReason(started.errorMessage ?? this._getCheckFailedMessage(), started.errorMessageKey);
        this._patch({ paymentError: message });
        this.announce(message);
        return false;
      }

      this._hasBuyerStarted = true;
      if (this._state.requiresShipping && !this.isLocalPickup) {
        const quote = await this._enqueueBasketWrite(() => this._api.initialize(this._buildShippingQuotePayload()));
        if (quote.success) {
          this._applyShippingQuote(quote);
        }
      }
      const method = this.selectedPaymentMethod ?? this.selectedSavedMethod;
      if (method) {
        await this._syncSelectedPaymentMethodFee(
          method.providerAlias,
          "integrationType" in method ? method.methodAlias : resolveSavedMethodAlias(method),
        );
      }
      await this.refreshStateFromServer();
    } catch {
      this._hasBuyerStarted = false;
      const message = this._getCheckFailedMessage();
      this._patch({ paymentError: message });
      this.announce(message);
      return false;
    } finally {
      this._isStartingBuyerPayment = false;
      this._notify();
    }

    const due = this._getAmountDue();
    const message =
      due.amount !== agreed.amount || due.currency !== agreed.currency ? this._getTotalChangedMessage() : null;
    if (message) {
      this._patch({ paymentError: message });
      this.announce(message);
    }
    const method = this.selectedPaymentMethod;
    if (method && !this._isDeferredDirectForm(method) && this.canInitializePaymentForm(method)) {
      await this.initializeSelectedPaymentForm(message);
      return false;
    }
    return !message;
  }

  public async submitOrder(): Promise<void> {
    // No card fields exist yet on an account-required order: this press creates the account and loads them.
    if (this.isPaymentFormWaitingForAccount) {
      await this.createAccountAndContinue();
      return;
    }

    if (this._isPaying() || this._state.isUpdatingFulfillmentMode) {
      return;
    }
    if (this.isPaymentGivenUp) {
      this._refuseSecondPayment();
      return;
    }

    // What the Pay button showed. Nothing else may be charged without asking the shopper again.
    const agreed = this._getAmountDue();

    // Validate the active DirectForm payment fields (e.g. Purchase Order number) in the same pass as the
    // rest of the form so the shopper sees every problem at once instead of a second round of errors.
    const paymentFieldErrorCount = this._validateActiveDirectFormFields();
    if (!this.validateForSubmit() || paymentFieldErrorCount > 0) {
      if (paymentFieldErrorCount > 0 && this._state.paymentError) {
        // The inline field errors replace any message left over from a previous payment attempt.
        this._patch({ paymentError: null });
      }
      const errorCount = Object.keys(this._state.errors).length + paymentFieldErrorCount;
      this.announce(
        errorCount > 0
          ? errorCount === 1
            ? this.t("checkout.fixFormErrorSingle", "Please fix 1 form error before continuing.")
            : this.t("checkout.fixFormErrorsPlural", "Please fix {0} form errors before continuing.", errorCount)
          : this._state.generalError || this.t("checkout.completeRequiredFields", "Please complete all required fields."),
      );
      return;
    }

    if (this.isWaitingForBuyer && !(await this._startBuyerPayment(agreed))) {
      return;
    }

    const needsShippingQuote =
      this._state.requiresShipping &&
      !this.isLocalPickup &&
      (this._postalDebounceTimer !== null || this._state.isShippingLoading);

    // Cancel any in-flight shipping/payment-init requests & timers so background completions
    // cannot tear down the active payment adapter or reset phase from "submitting" to "idle".
    this._cancelBackgroundWorkForSubmission();

    const attempt = ++this._paymentAttempt;
    this._paymentFormNotice = "";
    // Set submitting BEFORE any async call to prevent phantom invoice re-init
    this._patch({
      phase: "submitting",
      isShippingLoading: false,
      isPaymentFormInitializing: false,
      showSlowShippingMessage: false,
      generalError: "",
      paymentError: null,
    });
    this.announce(this.t("checkout.processingYourOrder", "Processing your order..."));

    let inPaymentStage = false;
    try {
      const passwordToCreate =
        !this._state.isLoggedIn &&
        !this.isGuestOnlyMode &&
        (this._state.createAccount || this.isAccountRequired) &&
        this._state.newAccountPassword &&
        this._state.isPasswordValid
          ? this._state.newAccountPassword
          : null;

      // 1. Persist addresses (and create account if requested). Queued so any background save still in
      // flight finishes first; the remaining submit steps then run strictly one after another.
      let addressHash = "";
      const addressResult = await this._enqueuePaymentWrite(() => {
        addressHash = this._buildAddressHash();
        return this._api.saveAddresses(this._buildSaveAddressesPayload(passwordToCreate));
      });
      if (addressResult.warnings && addressResult.warnings.length > 0) {
        this._patch({ discountWarnings: addressResult.warnings });
      }
      if (!addressResult.success) {
        if (addressResult.errors) {
          const mappedErrors: Record<string, string> = {};
          const mirrorBillingToShipping = this._state.requiresShipping && this._state.billingSameAsShipping;
          for (const [errKey, errVal] of Object.entries(addressResult.errors)) {
            if (mirrorBillingToShipping && errKey.startsWith("billing.")) {
              mappedErrors[`shipping.${errKey.slice("billing.".length)}`] = errVal;
            } else {
              mappedErrors[errKey] = errVal;
            }
          }
          this._patch({ errors: { ...this._state.errors, ...mappedErrors } });
        }
        throw new Error(extractDetailedError(addressResult, this.t("checkout.saveAddressesError", "Unable to save addresses.")));
      }
      this._lastCapturedAddressHash = addressHash;
      if (addressResult.basket) {
        this._patch({ basket: addressResult.basket });
      }

      // 1.5. The new address was still waiting for its delivery quote when Pay was pressed: get it now
      if (needsShippingQuote) {
        const quote = await this._enqueuePaymentWrite(() => {
          this._isShippingQuoteHeld = false;
          return this._api.initialize(this._buildShippingQuotePayload());
        }).catch((error: unknown) => {
          this._isShippingQuoteHeld = true;
          throw error;
        });
        if (!quote.success) {
          this._isShippingQuoteHeld = true;
          throw new Error(
            extractDetailedError(quote, this.t("checkout.calculateShippingError", "Unable to calculate shipping options.")),
          );
        }
        this._applyShippingQuote(quote);
        if (!this.allShippingSelected) {
          throw new Error(
            this.t("checkout.selectShippingEveryShipment", "Please select a shipping method for every shipment."),
          );
        }
      }

      // 2. Persist shipping selections & delivery dates (for physical orders)
      if (this._state.requiresShipping && this._state.shippingGroups.length > 0) {
        let deliveryEdit = 0;
        const shippingResult = await this._enqueuePaymentWrite(() => {
          deliveryEdit = this._deliveryEdits;
          return this._api.saveShipping({
            selections: this._state.shippingSelections,
            quotedCosts: this._buildQuotedCosts(),
            deliveryDates: this._state.deliveryDates,
          });
        });
        if (shippingResult.warnings && shippingResult.warnings.length > 0) {
          this._patch({ discountWarnings: shippingResult.warnings });
        }
        if (!shippingResult.success) {
          throw new Error(
            extractDetailedError(shippingResult, this.t("checkout.saveShippingError", "Unable to save shipping selections.")),
          );
        }
        this._savedDeliveryEdits = deliveryEdit;
        // Both, so the delivery card and the summary show the same charge when the tax or the rate changed
        this._patch({
          ...(shippingResult.basket ? { basket: shippingResult.basket } : {}),
          ...(shippingResult.shippingGroups?.length ? { shippingGroups: shippingResult.shippingGroups } : {}),
        });
      }

      // 2.25. Persist any pending order notes, delivery instructions, or gift message before payment
      if (this._orderNotesDirty) {
        const notesSaved = await this._saveOrderNotes((write) => this._enqueuePaymentWrite(write));
        if (!notesSaved) {
          throw new Error(
            this._state.orderNotesError ||
              this.t("checkout.saveOrderNotesError", "Unable to save order notes."),
          );
        }
      }

      // 2.4. The gate every payment goes through. Free orders, saved cards and redirect pages have no open session to
      // check: the server prices those from the order as it is now.
      const method = this.selectedPaymentMethod;
      const activeSession = this._state.paymentSession;
      let session =
        method &&
        activeSession &&
        !this.isZeroTotalOrder &&
        activeSession.providerAlias === method.providerAlias &&
        (activeSession.methodAlias || "") === (method.methodAlias || "") &&
        activeSession.integrationType !== IntegrationType.Redirect
          ? activeSession
          : null;
      await this._checkMayCharge(agreed, session);
      this._stopIfGivenUp(attempt);

      // 2.5. Zero-value order completion (server verifies total === 0 authoritatively)
      if (this.isZeroTotalOrder) {
        inPaymentStage = true;
        const freeResult = await this._api.completeFreeOrder({
          idempotencyKey: createIdempotencyKey("free"),
          acceptedTerms: this._state.acceptedTerms,
          acceptedRecurringBilling: this._state.acceptedRecurringBilling,
        });
        if (freeResult.invoiceId) {
          this._patch({ invoiceId: freeResult.invoiceId });
        }

        if (!freeResult.success) {
          await this._refuseIfTotalChanged(freeResult);
          throw new Error(freeResult.errorMessage || this.t("checkout.completeFreeOrderError", "Unable to complete free order."));
        }

        const resolvedInvoiceId = freeResult.invoiceId || this._state.invoiceId || "";
        this._patch({ phase: "redirecting" });
        safeRedirect(resolveCheckoutRedirectUrl(freeResult.redirectUrl, getConfirmationUrl(resolvedInvoiceId)));
        return;
      }

      // 3. Saved Payment Method flow
      inPaymentStage = true;
      const savedMethod = this.selectedSavedMethod;
      if (savedMethod) {
        const fingerprint = this._buildPaymentFingerprint(savedMethod.id);
        const idempotencyKey = this._paymentAttempts.getKey(fingerprint);
        const tracking = this._paymentAttempts.track(fingerprint, idempotencyKey);
        // An invoice made for details the shopper has since corrected can no longer be paid: let the server use the right one
        const isInvoiceOutOfDate = this._isPaymentDetailsKeyOutOfDate();
        const savedDetailsKey = this._buildPaymentDetailsKey();
        let savedResult = await runCharge(
          () =>
            this._api.processSavedPayment({
              invoiceId: isInvoiceOutOfDate ? undefined : (this._state.invoiceId ?? undefined),
              savedPaymentMethodId: savedMethod.id,
              idempotencyKey,
              acceptedTerms: this._state.acceptedTerms,
              acceptedRecurringBilling: this._state.acceptedRecurringBilling,
              quoteTotalShown: this._state.basket.quoteTotal,
              ...getOrderTotalShown(this._state.basket),
            }),
          tracking,
        );

        if (savedResult.invoiceId) {
          this._paymentDetailsKey = savedDetailsKey;
          this._patch({ invoiceId: savedResult.invoiceId });
        }

        // Handle off-session 3DS / Strong Customer Authentication challenge (H20)
        if (
          savedResult.status?.toLowerCase() === "requiresaction" &&
          savedResult.actionRequired
        ) {
          if (savedResult.actionRequired.redirectUrl) {
            this._patch({ phase: "redirecting" });
            safeRedirect(savedResult.actionRequired.redirectUrl, { allowExternal: true });
            return;
          }

          if (savedResult.actionRequired.clientSecret) {
            const confirmedIntentId = await this._completeSavedCard3dsChallenge(
              savedResult.actionRequired.clientSecret,
              savedResult.actionRequired.publishableKey ??
                (savedResult.actionRequired.challengeData?.publishableKey as string | undefined),
            );
            const confirmedInvoiceId = savedResult.invoiceId || this._state.invoiceId || undefined;
            savedResult = await runCharge(
              () =>
                this._api.processSavedPayment({
                  invoiceId: confirmedInvoiceId,
                  savedPaymentMethodId: savedMethod.id,
                  idempotencyKey: `${idempotencyKey}-3ds`,
                  confirmedPaymentIntentId: confirmedIntentId,
                  acceptedTerms: this._state.acceptedTerms,
                  acceptedRecurringBilling: this._state.acceptedRecurringBilling,
                }),
              tracking,
            );
            if (savedResult.invoiceId) {
              this._patch({ invoiceId: savedResult.invoiceId });
            }
          }
        }

        if (!savedResult.success) {
          this._throwIfUnconfirmed(savedResult);
          await this._refuseIfTotalChanged(savedResult);
          throw new Error(savedResult.errorMessage || savedResult.error || this.t("checkout.paymentFailedMessage", "Payment failed."));
        }

        const resolvedInvoiceId = savedResult.invoiceId || this._state.invoiceId || "";
        this._patch({ phase: "redirecting" });
        safeRedirect(resolveCheckoutRedirectUrl(savedResult.redirectUrl, getConfirmationUrl(resolvedInvoiceId)));
        return;
      }

      // 4. Standard Payment Method flow
      if (!method) {
        throw new Error(this.t("checkout.selectPaymentMethod", "Please select a payment method."));
      }

      const needsFlowInit = !session || !this._paymentHost.currentAdapter;
      if (!session) {
        const paymentDetailsKey = this._buildPaymentDetailsKey();
        this._isFormReloadHeld = false;
        session = await this._api.initiatePayment({
          providerAlias: method.providerAlias,
          methodAlias: method.methodAlias || null,
          returnUrl: getReturnUrl(),
          cancelUrl: getCancelUrl(),
          savePaymentMethod: this._state.savePaymentMethod,
          acceptedTerms: this._state.acceptedTerms,
          acceptedRecurringBilling: this._state.acceptedRecurringBilling,
          quoteTotalShown: this._state.basket.quoteTotal,
          ...getOrderTotalShown(this._state.basket),
        });
        this._stopIfGivenUp(attempt);
        if (!session.success) {
          await this._refuseIfTotalChanged(session);
          throw new Error(
            this._getSessionError(session) || this.t("checkout.initiatePaymentError", "Unable to initiate payment."),
          );
        }
        this._paymentDetailsKey = paymentDetailsKey;
        this._patch({ paymentSession: session, invoiceId: session.invoiceId ?? null });
      }

      if (session.integrationType === IntegrationType.Redirect) {
        if (!session.redirectUrl) {
          throw new Error(this.t("checkout.noRedirectUrlError", "No payment redirect URL returned by provider."));
        }
        this._refuseUnsavedChanges();
        this._patch({ phase: "redirecting" });
        safeRedirect(session.redirectUrl, { allowExternal: true });
        return;
      }

      if (needsFlowInit) {
        const containerId = PAYMENT_CONTAINER_IDS[session.integrationType] ?? "hosted-fields-container";
        await this._paymentHost.handlePaymentFlow(session, { containerId });
        this._stopIfGivenUp(attempt);
        if (this._isCardFormReplaced && session.integrationType === IntegrationType.HostedFields) {
          // The shopper filled in the previous form. This one is still empty, so say why instead of "card incomplete".
          this._isCardFormReplaced = false;
          throw new PaymentRefusedError(() => this._getFormReloadedMessage());
        }
        this._refuseUnsavedChanges();
      }

      const invoiceId = session.invoiceId ?? this._state.invoiceId ?? "";
      const fingerprint = this._buildPaymentFingerprint(`${method.providerAlias}:${method.methodAlias || ""}`);
      const idempotencyKey = this._paymentAttempts.getKey(fingerprint);
      const returnUrl = `${getReturnUrl()}?invoiceId=${encodeURIComponent(invoiceId)}&provider=${encodeURIComponent(method.providerAlias)}`;
      const tracking = this._paymentAttempts.track(fingerprint, idempotencyKey, invoiceId ? returnUrl : undefined);
      const paymentResult = await this._paymentHost.submitPayment(invoiceId, {
        returnUrl,
        idempotencyKey,
        ...tracking,
        acceptedTerms: this._state.acceptedTerms,
        acceptedRecurringBilling: this._state.acceptedRecurringBilling,
      });
      if (getChargeOutcome(paymentResult) === "unconfirmed") {
        tracking.onChargeSent(); // An adapter from another package may only return the result
      }

      if (!paymentResult.success) {
        this._stopIfGivenUp(attempt);
        this._throwIfUnconfirmed(paymentResult);
        await this._refuseIfTotalChanged(paymentResult);
        const msg =
          paymentResult.errorMessage ||
          paymentResult.error ||
          this.t("checkout.paymentFailedCheckDetails", "Payment failed. Please check your details and try again.");
        if (paymentResult.isFieldValidationError) {
          this._patch({ phase: "idle", generalError: "", paymentError: null });
          this.announce(msg);
          return;
        }
        throw new Error(msg);
      }

      this._patch({ phase: "redirecting" });
      safeRedirect(
        resolveCheckoutRedirectUrl(paymentResult.redirectUrl, getConfirmationUrl(paymentResult.invoiceId || invoiceId)),
        { allowExternal: true },
      );
    } catch (error) {
      if (attempt !== this._paymentAttempt) {
        return; // The shopper gave this payment up, and may be busy with the next one
      }
      if (error instanceof PaymentRefusedError) {
        await this._showPaymentRefusal(error);
        emitErrorEvent("payment_refused", "payment", error.message);
        return;
      }
      if (error instanceof UnconfirmedPaymentError) {
        await this._showUnconfirmedPayment(error.message);
        emitErrorEvent("payment_unconfirmed", "payment", error.message);
        return;
      }
      const message = this._describeError(
        error,
        this.t("checkout.processOrderError", "An error occurred processing your order."),
      );
      this._paymentFailure = inPaymentStage ? { message, explainsReload: false } : null;
      this._patch({
        phase: "idle",
        generalError: inPaymentStage ? "" : message,
        paymentError: inPaymentStage ? message : null,
      });
      emitErrorEvent(
        inPaymentStage ? "payment_failed" : "checkout_failed",
        inPaymentStage ? "payment" : "checkout",
        message,
      );
      this.announce(message);
    }
  }

  private _throwIfUnconfirmed(result: ChargeResult): void {
    if (getChargeOutcome(result) === "unconfirmed") {
      throw new UnconfirmedPaymentError(this._getUnconfirmedMessage());
    }
  }

  private _getUnconfirmedMessage(): string {
    return this.t(
      "checkout.paymentUnconfirmed",
      "Your earlier payment is still being processed and hasn't been confirmed yet. We'll email you as soon as it is. If you're sure it didn't go through, you can pay another way.",
    );
  }

  /** What the page says about an error of a step before the charge. A charge without an answer is never an exception (`runCharge`). */
  private _describeError(error: unknown, fallback: string): string {
    if (error instanceof ConnectionLostError) {
      return this.t(
        "checkout.postPurchaseConnectionLost",
        "We couldn't reach the shop. Please check your connection and try again. You won't be charged twice.",
      );
    }
    return error instanceof Error ? error.message : fallback;
  }

  /**
   * The payment may have gone through, so this is not a decline. As after "Go back to my order", nothing can be paid
   * until the shopper chooses to pay another way.
   */
  private async _showUnconfirmedPayment(message: string): Promise<void> {
    this._hasGivenUpPayment = true;
    await this.recoverFromBfcache();
    if (this._goToFinishedPayment()) {
      return;
    }
    if (this.isPaymentGivenUp) {
      this._patch({ paymentError: message });
      this.announce(message);
    }
  }

  /**
   * An empty basket after a payment without an answer means that the server finished the order. The return page finds it
   * and shows the confirmation.
   */
  private _goToFinishedPayment(): boolean {
    const url = this._state.basket.isEmpty ? this._paymentAttempts.takeReturnUrl() : null;
    if (!url) {
      return false;
    }
    this._patch({ phase: "redirecting" });
    safeRedirect(url);
    return true;
  }

  private _stopIfGivenUp(attempt: number): void {
    if (attempt !== this._paymentAttempt) {
      throw new DOMException("The shopper stopped waiting for this payment", "AbortError");
    }
  }

  // =========================================================
  // The Payment Gate
  // =========================================================

  /** The amount on the Pay button. */
  private _getAmountDue(): AmountDue {
    const s = this._state;
    const hasGiftCards = s.appliedGiftCards.length > 0;
    const amount = hasGiftCards ? s.remainingBalanceDue : s.basket.displayTotal;
    return {
      amount,
      currency: s.basket.displayCurrencyCode || s.basket.currency,
      formatted:
        (hasGiftCards ? s.formattedRemainingBalanceDue : s.basket.formattedDisplayTotal) ||
        formatCurrency(
          amount,
          s.basket.displayCurrencySymbol || s.basket.currencySymbol,
          s.currencyDecimalPlaces,
          s.culture,
        ),
    };
  }

  private _getFormReloadedMessage(): string {
    return this.t(
      "checkout.orderDetailsChangedPayAgain",
      "Your order details changed, so we've reloaded the payment form. You haven't been charged. Your total is {0}. Please enter your payment details, then press Pay again.",
      this._getAmountDue().formatted,
    );
  }

  /** The details that tie a payment to one invoice. The server cancels an unpaid invoice when one of them changes. */
  private _buildPaymentDetailsKey(): string {
    const s = this._state;
    const { email, billingAddress, shippingAddress } = this._buildSaveAddressesPayload(null);
    const place = (address: Partial<AddressDto>): Array<string | null | undefined> => [
      address.countryCode,
      address.regionCode,
      address.postalCode,
    ];
    return JSON.stringify([
      email,
      place(billingAddress),
      place(shippingAddress),
      s.fulfillmentMode,
      s.selectedPickupWarehouseId,
      Object.entries(s.shippingSelections).sort(),
      Object.entries(s.deliveryDates).sort(),
    ]).toUpperCase();
  }

  private _isPaymentDetailsKeyOutOfDate(): boolean {
    return this._paymentDetailsKey !== null && this._paymentDetailsKey !== this._buildPaymentDetailsKey();
  }

  /** Reloads the payment form as soon as a correction is saved, so the shopper isn't asked to start over when they pay. */
  private _renewPaymentSessionIfDetailsChanged(): void {
    if (this._state.paymentSession && this._isPaymentDetailsKeyOutOfDate()) {
      this._invalidatePaymentSessionAndScheduleReinit();
    }
  }

  /**
   * The one gate in front of every charge: the Pay button, saved cards, free orders, redirect pages and wallets.
   * Resolves when everything on the page is saved, the total is the one the shopper agreed to, and the server
   * confirms the open session. Otherwise throws a PaymentRefusedError with the reason to show.
   */
  private async _checkMayCharge(agreed: AmountDue, session: PaymentSessionResultDto | null): Promise<void> {
    await this._basketWriteQueue;
    this._refuseUnsavedChanges();
    if (this._state.appliedGiftCards.length > 0 && !(await this.refreshAppliedGiftCards())) {
      throw new PaymentRefusedError(() => this._getCheckFailedMessage());
    }

    const due = this._getAmountDue();
    if (due.currency !== agreed.currency || Math.abs(due.amount - agreed.amount) >= 0.0005) {
      throw new PaymentRefusedError(
        () =>
          this._losesTypedCard(session) || session?.integrationType === IntegrationType.Widget
            ? this._getOrderChangedMessage(session)
            : this._getTotalChangedMessage(),
        true,
      );
    }

    if (session?.invoiceId) {
      const result = await checkPaymentSession(session, getOrderTotalShown(this._state.basket)).catch(() => {
        throw new PaymentRefusedError(() => this._getCheckFailedMessage());
      });
      const { errorMessage, errorMessageKey } = result;
      if (errorMessage) {
        throw new PaymentRefusedError(() => this._translateReason(errorMessage, errorMessageKey));
      }
      if (!result.isCurrent) {
        await this._reloadOrderChangedElsewhere();
        const { amount, currency } = this._getAmountDue();
        const total = `${amount} ${currency}`;
        const isRepeated = this._outdatedSessionTotal === total;
        this._outdatedSessionTotal = total;
        // Reloading the form did not help, so doing it again would only make the shopper type the card once more
        throw isRepeated
          ? new PaymentRefusedError(() => this._getCheckKeepsFailingMessage())
          : new PaymentRefusedError(() => this._getOrderChangedMessage(session), true);
      }
      this._outdatedSessionTotal = null;
    }
    this._refuseUnsavedChanges();
  }

  /**
   * The order changed outside this page, usually in another tab. Shows the new totals, so the next press agrees to
   * them, and saves and quotes this page's address again, because that is the one the shopper is looking at.
   */
  private async _reloadOrderChangedElsewhere(): Promise<void> {
    await this.refreshStateFromServer();
    this._lastCapturedAddressHash = "";
    this._hasHeldDetails = true;
    this._isShippingQuoteHeld = this._state.requiresShipping && !this.isLocalPickup;
  }

  /**
   * The server does not charge an order when its total is not the one this page showed, for example because the shop
   * raised its delivery price, or the same quote is open in another browser. Shows the new total, so the next press
   * agrees to it.
   */
  private async _refuseIfTotalChanged(result: OrderTotalRefusal & { errorMessageKey?: string | null }): Promise<void> {
    if (result.errorMessageKey === TOTAL_CHANGED_KEY) {
      await this._showOrderTotal(result, () => this._reloadOrderChangedElsewhere());
      throw new PaymentRefusedError(() => this._getTotalChangedMessage(), true);
    }
  }

  private async _showOrderTotal(refusal: OrderTotalRefusal, reload: () => Promise<void>): Promise<void> {
    this._orderTotalCorrection = null;
    await reload();
    this._orderTotalCorrection = getOrderTotalCorrection(this._state.basket, refusal);
    if (this._orderTotalCorrection) {
      this._patch({ basket: this._state.basket, remainingBalanceDue: this._state.remainingBalanceDue });
    }
  }

  /** Runs in the same step as the charge, so nothing can change in between. */
  private _refuseUnsavedChanges(): void {
    if (this._hasUnsavedChanges()) {
      const isOutOfDate = this._isPaymentDetailsKeyOutOfDate();
      const session = isOutOfDate ? this._state.paymentSession : null;
      throw new PaymentRefusedError(() => this._getOrderChangedMessage(session), isOutOfDate);
    }
  }

  private _hasUnsavedChanges(): boolean {
    return (
      this._hasUnsavedAddress() ||
      this._hasUnsavedDelivery() ||
      this._orderNotesDirty ||
      this._postalDebounceTimer !== null ||
      this._isShippingQuoteHeld
    );
  }

  private _hasUnsavedDelivery(): boolean {
    return this._state.requiresShipping && this._deliveryEdits !== this._savedDeliveryEdits;
  }

  /** Saves everything that is still pending for a wallet, which has no save step of its own like the Pay button. */
  private async _saveUnsavedChanges(isExpress: boolean): Promise<void> {
    if (!(await this.flushOrderNotes())) {
      throw new PaymentRefusedError(() => this._getSaveFailedMessage(this._state.orderNotesError));
    }
    // An express wallet brings its own contact details and address
    if (!isExpress) {
      if (this._emailCaptureTimer !== null) {
        window.clearTimeout(this._emailCaptureTimer);
        this._emailCaptureTimer = null;
        await this._captureEmailQuietly(this._state.email.trim());
      }
      if (!(await this.captureCurrentAddresses())) {
        throw new PaymentRefusedError(() => this._getSaveFailedMessage(this._addressSaveError));
      }
      if (this._postalDebounceTimer !== null) {
        window.clearTimeout(this._postalDebounceTimer);
        this._postalDebounceTimer = null;
        await this.recalculateShipping();
        if (this._state.shippingError) {
          throw new PaymentRefusedError(() => this._getSaveFailedMessage(this._state.shippingError));
        }
      }
    }
    await this._basketWriteQueue;
    if (this._hasUnsavedDelivery()) {
      await this._persistShippingSelections(this._state.shippingSelections, this._state.deliveryDates);
      if (this._hasUnsavedDelivery()) {
        throw new PaymentRefusedError(() => this._getSaveFailedMessage(this._state.shippingError));
      }
    }
  }

  /** The wallet version of the Pay button, called when a wallet opens and before it asks for an order. */
  private async _prepareWalletPayment(): Promise<boolean> {
    if (this._isPaying()) {
      return true; // Called by an adapter inside a payment that has already passed the gate
    }
    if (this.isPaymentGivenUp) {
      this._refuseSecondPayment();
      throw new PaymentRefusedError(() => this.payAnotherWayWarning);
    }
    // An express button (PayPal, Shop Pay) opens its own order from the saved basket, so the session of the selected
    // payment method says nothing about it.
    const hasWidget = Boolean(this._state.paymentSession || this._paymentHost.currentAdapter);
    const isExpress = this._isExpressPress || !this.isWidgetOwnedSubmit || !hasWidget;
    const agreed = this._getAmountDue();
    const session = this._state.paymentSession;
    if (!this._isWalletRecovering) {
      this._paymentHost.error = null;
    }
    try {
      await this._saveUnsavedChanges(isExpress);
      if (isExpress) {
        return true;
      }
      if (!session || session !== this._state.paymentSession) {
        throw new PaymentRefusedError(() => this._getOrderChangedMessage(null), true);
      }
      await this._checkMayCharge(agreed, session);
      if (!this.canInitializePaymentForm()) {
        throw new PaymentRefusedError(() =>
          this.t("checkout.completeRequiredFields", "Please complete all required fields."),
        );
      }
      if (this._state.paymentError && !this._isWalletRecovering) {
        this._patch({ paymentError: null });
      }
      return true;
    } catch (error) {
      const refusal = error instanceof PaymentRefusedError ? error : new PaymentRefusedError(() => this._getCheckFailedMessage());
      this._paymentHost.error = refusal.message;
      if (!this._isPaying()) {
        this._makePayableAgain();
        void this._showPaymentRefusal(refusal);
      }
      throw refusal;
    }
  }

  /**
   * After beginExternalSubmit() refused: saves what is pending, then reloads the widget.
   */
  private async _recoverRefusedWallet(): Promise<void> {
    if (this._isWalletRecovering) {
      return;
    }
    this._isWalletRecovering = true;
    try {
      await this._prepareWalletPayment();
      await this._showPaymentRefusal(new PaymentRefusedError(() => this._getOrderChangedMessage(null), true));
    } catch {
      // The refusal is already on screen
    } finally {
      this._isWalletRecovering = false;
    }
  }

  /** Shows why nothing was charged and, where the open session is out of date, replaces it. */
  private async _showPaymentRefusal(refusal: PaymentRefusedError): Promise<void> {
    const { message, needsNewSession } = refusal;
    if (needsNewSession && !this._isDeferredDirectForm(this.selectedPaymentMethod)) {
      this._isCardFormReplaced = this._losesTypedCard(this._state.paymentSession);
      this._isFormReloadHeld = false; // This reloads the form itself, below
      this._patch({ paymentError: message });
      await this._paymentHost.teardownCurrentAdapter();
      this._patch({ paymentSession: null, invoiceId: null });
    }
    this._paymentFailure = { message, explainsReload: needsNewSession };
    this._patch({
      phase: this._state.phase === "submitting" ? "idle" : this._state.phase,
      generalError: "",
      paymentError: message,
    });
    this.announce(message);
    if (!needsNewSession) {
      return;
    }

    this._syncExpressConfigAmounts();
    if (!this._state.paymentSession) {
      await this.initializeSelectedPaymentForm(message);
    }
    const latest = refusal.getMessage();
    if (latest !== message && this._state.paymentError === message) {
      this._paymentFailure = { message: latest, explainsReload: true };
      this._patch({ paymentError: latest });
      this.announce(latest);
    }
  }

  /** Card forms are the ones the shopper has typed into, and a new session always loads an empty one. */
  private _losesTypedCard(session: PaymentSessionResultDto | null): boolean {
    return this._isCardFormReplaced || session?.integrationType === IntegrationType.HostedFields;
  }

  private _explainReplacedCardForm(): void {
    const wasReplaced = this._isCardFormReplaced;
    this._isCardFormReplaced = false;
    const isExplained = this._state.paymentError && !(this._isPaymentFailureShown() && !this._paymentFailure?.explainsReload);
    if (wasReplaced && !isExplained) {
      this._paymentFormNotice = this.t(
        "checkout.paymentFormReloaded",
        "We've updated the payment form. Please enter your card details again.",
      );
      this.announce(this._paymentFormNotice);
    }
  }

  private _forgetReplacedCardForm(): void {
    this._isCardFormReplaced = false;
    this._paymentFormNotice = "";
  }

  private _getTotalChangedMessage(total?: string | null): string {
    return this.t(
      TOTAL_CHANGED_KEY,
      "Your order total is now {0}. You haven't been charged. Please check it, then press Pay again.",
      total || this._getAmountDue().formatted,
    );
  }

  private _getOrderChangedMessage(session: PaymentSessionResultDto | null): string {
    if (this.isZeroTotalOrder) {
      return this._getTotalChangedMessage(); // There is no payment form any more
    }
    return this._losesTypedCard(session)
      ? this._getFormReloadedMessage()
      : this.t(
          "checkout.widgetOrderChangedPayAgain",
          "Your order details changed. You haven't been charged. Your total is {0}. Please check it, then try again.",
          this._getAmountDue().formatted,
        );
  }

  private _getCheckFailedMessage(): string {
    return this.t(
      "checkout.paymentCheckFailed",
      "We couldn't check your order, so you haven't been charged. Please try again.",
    );
  }

  private _getCheckKeepsFailingMessage(): string {
    return this.t(
      "checkout.paymentCheckKeepsFailing",
      "We still can't confirm your order, so you haven't been charged. Please reload the page and try again. If that doesn't help, choose another way to pay or contact us.",
    );
  }

  private _getSaveFailedMessage(reason: string | null): string {
    const message = this.t(
      "checkout.saveChangesFailed",
      "We couldn't save your latest changes, so you haven't been charged. Please try again.",
    );
    return reason ? `${message} (${reason})` : message;
  }

  private _isWidgetPaymentUnsettled(): boolean {
    return (
      !this._state.paymentSession ||
      this._pendingBasketWrites > 0 ||
      this._hasUnsavedChanges() ||
      this._isPaymentDetailsKeyOutOfDate()
    );
  }

  // =========================================================
  // Express Checkout Host & State Refresh
  // =========================================================

  public createExpressHost(): ExpressHostApi {
    const engine = this;
    return {
      get isProcessing(): boolean {
        engine._markExpressPress();
        return engine._isPaying() || engine.isPaymentGivenUp;
      },
      set isProcessing(value: boolean) {
        if (value && !engine._isPaying()) {
          engine.announce(engine.t("checkout.processingPayment", "Processing payment..."));
        }
        engine._isExpressProcessing = value;
        engine._notify();
      },
      get error(): string | null {
        return engine._expressError;
      },
      set error(value: string | null) {
        engine._setExpressError(value);
      },
      get basketId(): string {
        return engine._state.basket.id;
      },
      get config() {
        return engine._state.expressConfig;
      },
      quoteExpressCheckout: (request: ExpressQuoteRequestDto): Promise<ExpressQuoteResponseDto> =>
        engine._quoteExpressCheckout(request),
      processExpressCheckout: (
        providerAlias: string,
        methodAlias: string,
        paymentToken: string,
        customerData: ExpressCustomerData,
        providerData?: Record<string, unknown>,
        options?: ExpressProcessOptions,
      ): Promise<ExpressProcessResult> =>
        engine._processExpressCheckout(providerAlias, methodAlias, paymentToken, customerData, providerData, options),
      getFormAddressFallback: () => ({
        email: engine._state.email,
        shippingAddress: !engine._state.requiresShipping ? null : engine._state.shippingAddress,
        billingAddress:
          engine._state.requiresShipping && engine._state.billingSameAsShipping
            ? engine._state.shippingAddress
            : engine._state.billingAddress,
      }),
      setError: (message: string | null) => {
        engine._setExpressError(message);
      },
      get acceptsMarketing(): boolean | undefined {
        return engine._getMarketingChoice();
      },
      saveBeforeOrder: () => engine._saveBeforeExpressOrder(),
      showNewTotal: (refusal: ExpressRefusal) => engine._showNewWalletTotal(refusal),
    };
  }

  /**
   * Express buttons and the widget of the selected method both call flushPendingCheckoutData(). An express button
   * always reads its own host first, in the same step, and that is how _prepareWalletPayment tells them apart.
   */
  private _markExpressPress(): void {
    this._isExpressPress = true;
    queueMicrotask(() => {
      this._isExpressPress = false;
    });
  }

  public async recoverFromBfcache(): Promise<void> {
    if (this._isDisposed) {
      return;
    }

    this._paymentAttempt++;
    this._cancelBackgroundWorkForSubmission();
    this._isFormReloadHeld = false; // The form is opened again below, with fresh payment options
    await this._paymentHost.teardownCurrentAdapter(true);
    await this._teardownExpressAdapters();
    this._expressRequestId++;
    this._isExpressProcessing = false;
    this._isExpressRequestInFlight = false;
    this._forgetReplacedCardForm();
    const previousExpressConfig = this._state.expressConfig;
    this._patch({
      phase: "idle",
      isShippingLoading: false,
      isPaymentLoading: false,
      isPaymentFormInitializing: false,
      showSlowShippingMessage: false,
      paymentSession: null,
      invoiceId: null,
      paymentError: null,
      expressConfig: null,
    });

    await this.refreshStateFromServer();
    if (!this._isDisposed && !this._state.expressConfig && previousExpressConfig) {
      this._patch({ expressConfig: previousExpressConfig });
      this._syncExpressConfigAmounts();
    }

    if (!this._isDisposed && !this._state.selectedSavedMethodId) {
      const activeMethod = this.selectedPaymentMethod;
      if (
        activeMethod &&
        activeMethod.integrationType !== IntegrationType.Redirect &&
        !this._state.paymentSession &&
        this.canInitializePaymentForm(activeMethod)
      ) {
        void this.onPaymentMethodActivated(activeMethod);
      }
    }
  }

  private async _teardownExpressAdapters(): Promise<void> {
    if (typeof window === "undefined") {
      return;
    }

    const adapters = window.MerchelloExpressAdapters ?? {};
    const seen = new Set<unknown>();
    for (const adapter of Object.values(adapters)) {
      if (!adapter || seen.has(adapter)) {
        continue;
      }
      seen.add(adapter);
      try {
        if (typeof adapter.teardownAll === "function") {
          await adapter.teardownAll();
        } else if (typeof adapter.teardown === "function") {
          await adapter.teardown();
        }
      } catch {
        // Ignore express adapter teardown errors during bfcache recovery
      }
    }
  }

  /** @param isNewSignIn The shopper has just signed in, so their saved card is chosen for them. */
  public async refreshStateFromServer(isNewSignIn = false): Promise<void> {
    const previousTotal = this._state.basket.displayTotal;
    const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;
    const previousRequiresShipping = this._state.requiresShipping;
    const hadBillingBox = previousRequiresShipping && !this.isLocalPickup;
    const previousIsDigitalOnly = this._state.isDigitalOnly;
    const previousHasDigitalProducts = this._state.hasDigitalProducts;
    const wasAvailable = this.allItemsShippable;
    const orderNotesEdits = this._orderNotesDirty ? -1 : this._orderNotesEdits;

    try {
      const dto: CheckoutStateDto = await this._api.getState({
        countryCode: this._state.shippingAddress.countryCode || undefined,
        regionCode: this._state.shippingAddress.regionCode || undefined,
        postalCode: this._state.shippingAddress.postalCode || undefined,
        includePaymentOptions: true,
        includeUpsells: true,
      });

      if (!dto || !dto.basket) {
        return;
      }

      const requiresShipping = dto.isDigitalOnly ? false : dto.requiresShipping !== false;
      const nextGuestCheckoutPolicy: "AllowGuest" | "RequireAccount" | "GuestOnly" =
        dto.guestCheckoutPolicy === "RequireAccount" || dto.guestCheckoutPolicy === "GuestOnly"
          ? dto.guestCheckoutPolicy
          : dto.guestCheckoutPolicy === "AllowGuest"
            ? "AllowGuest"
            : this._state.guestCheckoutPolicy;
      const nextRequiresAccount =
        dto.hasDigitalProducts ||
        dto.basket.lineItems.some((li) => Boolean(li.isSubscription)) ||
        nextGuestCheckoutPolicy === "RequireAccount";
      const nextIsGuestOnly = nextGuestCheckoutPolicy === "GuestOnly" && !nextRequiresAccount;
      const nextIsLoggedIn = nextIsGuestOnly ? false : dto.isLoggedIn;
      const nextMemberEmail = nextIsGuestOnly ? null : (dto.memberEmail ?? null);
      const standardMethods = (dto.paymentMethods ?? []).filter((m) => !m.isExpressCheckout && m.showInCheckout !== false);
      const savedMethods = nextIsGuestOnly ? [] : (dto.savedPaymentMethods ?? []);
      const shippingGroups = dto.shippingGroups ?? [];
      const shippingSelections = extractShippingSelections(shippingGroups, dto.selectedShippingOptions);
      const deliveryDates = extractDeliveryDates(shippingGroups, dto.selectedDeliveryDates, shippingSelections);

      const { isReplaced, ...choice } = this._keepPaymentChoice(
        standardMethods,
        nextIsLoggedIn ? savedMethods : [],
        isNewSignIn,
      );

      const hasDtoGiftCards = Array.isArray(dto.appliedGiftCards);
      const nextFulfillmentMode: "ship" | "pickup" =
        requiresShipping && dto.fulfillmentMode === "pickup" ? "pickup" : "ship";
      const nextPickupLocations = requiresShipping
        ? (dto.pickupLocations ?? this._state.pickupLocations)
        : [];
      const nextHasPickupLocations =
        requiresShipping && (dto.hasPickupLocations ?? nextPickupLocations.length > 0);
      this._savedDeliveryEdits = this._deliveryEdits; // The page now shows the server's delivery choice
      this._patch({
        stateVersion: dto.stateVersion,
        basket: dto.basket,
        shippingGroups,
        shippingSelections,
        deliveryDates,
        fulfillmentMode: nextFulfillmentMode,
        hasPickupLocations: nextHasPickupLocations,
        selectedPickupWarehouseId:
          nextFulfillmentMode === "pickup" ? (dto.selectedPickupWarehouseId ?? null) : null,
        pickupLocations: nextPickupLocations,
        // Without a delivery address there is no box to tick, so false says nothing about what the shopper wants
        billingSameAsShipping:
          !requiresShipping || nextFulfillmentMode === "pickup"
            ? false
            : hadBillingBox
              ? this._state.billingSameAsShipping
              : dto.shippingSameAsBilling !== false,
        email: nextMemberEmail || this._state.email || dto.email || "",
        acceptsMarketing: this._hasTouchedAcceptsMarketing
          ? this._state.acceptsMarketing
          : (dto.acceptsMarketing ?? this._state.acceptsMarketing),
        ...(orderNotesEdits === this._orderNotesEdits && dto.customerNote !== undefined
          ? {
              customerNote: dto.customerNote ?? "",
              deliveryInstructions: nextFulfillmentMode === "pickup" ? "" : (dto.deliveryInstructions ?? ""),
              isGift: Boolean(dto.isGift),
              giftMessage: dto.giftMessage ?? "",
            }
          : {}),
        isLoggedIn: nextIsLoggedIn,
        memberEmail: nextMemberEmail,
        guestCheckoutPolicy: nextGuestCheckoutPolicy,
        isSignInPanelOpen: nextIsGuestOnly ? false : this._state.isSignInPanelOpen,
        hasDigitalProducts: dto.hasDigitalProducts,
        requiresShipping,
        isDigitalOnly: dto.isDigitalOnly,
        isAgentCheckout: dto.isAgentCheckout === true,
        hasActiveCodeDiscounts: dto.hasActiveCodeDiscounts,
        showGiftCardInput: dto.showGiftCardInput ?? this._state.showGiftCardInput,
        isBillingPhoneRequired: dto.billingPhoneRequired,
        requireMarketingDoubleOptIn:
          dto.requireMarketingDoubleOptIn ?? this._state.requireMarketingDoubleOptIn,
        isSimpleMode: dto.isSimpleMode,
        currencyDecimalPlaces: dto.currencyDecimalPlaces,
        paymentMethods: standardMethods,
        savedPaymentMethods: savedMethods,
        canSavePaymentMethods: nextIsGuestOnly ? false : dto.canSavePaymentMethods,
        ...choice,
        expressConfig: dto.expressConfig ?? this._state.expressConfig,
        upsells: dto.upsells ?? this._state.upsells,
        ...(hasDtoGiftCards
          ? {
              appliedGiftCards: dto.appliedGiftCards ?? [],
              giftCardTotal: dto.giftCardTotal ?? 0,
              formattedGiftCardTotal: dto.formattedGiftCardTotal ?? "",
              remainingBalanceDue: dto.remainingBalanceDue ?? dto.basket.displayTotal,
              formattedRemainingBalanceDue: dto.formattedRemainingBalanceDue ?? dto.basket.formattedDisplayTotal,
              isFullyCoveredByGiftCards: Boolean(dto.isFullyCoveredByGiftCards),
            }
          : {}),
        ...(dto.availableStoreCredit !== undefined
          ? { availableStoreCredit: dto.availableStoreCredit }
          : !nextIsLoggedIn
            ? { availableStoreCredit: null }
            : {}),
        createAccount: nextIsGuestOnly
          ? false
          : nextRequiresAccount && !nextIsLoggedIn
            ? true
            : this._state.createAccount,
      });

      if (!hasDtoGiftCards) {
        await this.refreshAppliedGiftCards();
      }
      this._rememberWalletTotal(dto);
      this._syncExpressConfigAmounts();

      const nextCurrency = dto.basket.displayCurrencyCode || dto.basket.currency;
      if (isReplaced) {
        this._explainReplacedChoice();
        const saved = savedMethods.find((m) => m.id === choice.selectedSavedMethodId);
        const method = this.selectedPaymentMethod;
        // Not awaited: this can run inside a queued write, and Pay waits for the queue
        void this._syncSelectedPaymentMethodFee(
          saved?.providerAlias ?? method?.providerAlias,
          saved ? resolveSavedMethodAlias(saved) : method?.methodAlias,
        );
      }
      if (
        isReplaced ||
        (!wasAvailable && this.allItemsShippable) ||
        this._state.basket.displayTotal !== previousTotal ||
        nextCurrency !== previousCurrency ||
        requiresShipping !== previousRequiresShipping ||
        dto.isDigitalOnly !== previousIsDigitalOnly ||
        dto.hasDigitalProducts !== previousHasDigitalProducts
      ) {
        this._invalidatePaymentSessionAndScheduleReinit(isReplaced, isReplaced);
      }

      // If a non-shipping basket just became shippable (e.g., via upsell), populate shipping regions & options
      if (!previousRequiresShipping && requiresShipping && this._state.shippingAddress.countryCode) {
        void this.loadRegions("shipping", this._state.shippingAddress.countryCode);
        if (shippingGroups.length === 0) {
          void this.recalculateShipping();
        }
      }
    } catch (error) {
      console.error("[CheckoutEngine] Failed to refresh state:", error);
    }
  }

  public getPaymentCustomerContext(): PaymentCustomerContext {
    const s = this._state;
    const effectiveBilling = !s.requiresShipping || !s.billingSameAsShipping ? s.billingAddress : s.shippingAddress;
    return {
      email: s.email.trim(),
      billingAddress: toPaymentAddressContext(effectiveBilling),
      shippingAddress: !s.requiresShipping ? null : toPaymentAddressContext(s.shippingAddress),
      currency: s.basket.displayCurrencyCode || s.basket.currency || "USD",
      amount: s.appliedGiftCards.length > 0 ? s.remainingBalanceDue : (s.basket.displayTotal ?? s.basket.total ?? 0),
      invoiceId: s.invoiceId,
      isDigitalOnly: !s.requiresShipping,
      storeName: s.storeName,
      billingPhoneRequired: s.isBillingPhoneRequired,
      acceptedTerms: s.acceptedTerms,
      acceptedRecurringBilling: s.acceptedRecurringBilling,
      quoteTotal: s.basket.quoteTotal,
      ...getOrderTotalShown(s.basket),
    };
  }

  public announce(message: string): void {
    if (this._isDisposed) {
      return;
    }
    this._patch({ announcement: "" });
    if (this._announceTimer !== null) {
      window.clearTimeout(this._announceTimer);
    }
    this._announceTimer = window.setTimeout(() => {
      this._announceTimer = null;
      if (!this._isDisposed) {
        this._patch({ announcement: message });
      }
    }, 30);
  }

  // =========================================================
  // Internal Helpers
  // =========================================================

  private _isSubmittingOrRedirecting(): boolean {
    return this._state.phase === "submitting" || this._state.phase === "redirecting";
  }

  private _isExpressBusy(): boolean {
    return this._isExpressProcessing || this._isExpressRequestInFlight;
  }

  private _setExpressError(value: string | null): void {
    const previousError = this._expressError;
    this._expressError = value;
    if (value) {
      this._patch({ generalError: value });
      this._makePayableAgain();
    } else if (previousError && this._state.generalError === previousError) {
      this._patch({ generalError: "" });
    } else {
      this._notify();
    }
  }

  /** A payment owns the page from here. What it stops is held, and _makePayableAgain() starts it again. */
  private _cancelBackgroundWorkForSubmission(): void {
    const isQuoteWaiting = this._postalDebounceTimer !== null || this._state.isShippingLoading;
    if (isQuoteWaiting && this._state.requiresShipping && !this.isLocalPickup) {
      this._isShippingQuoteHeld = true;
    }
    if (this._paymentReinitTimer !== null || this._state.isPaymentFormInitializing) {
      this._isFormReloadHeld = true;
    }
    this._paymentInitRequestId++;
    this._shippingRequestId++;
    this._shippingAbort?.abort();
    this._shippingAbort = null;
    if (this._slowShippingTimer !== null) {
      window.clearTimeout(this._slowShippingTimer);
      this._slowShippingTimer = null;
    }
    if (this._postalDebounceTimer !== null) {
      window.clearTimeout(this._postalDebounceTimer);
      this._postalDebounceTimer = null;
    }
    if (this._paymentReinitTimer !== null) {
      window.clearTimeout(this._paymentReinitTimer);
      this._paymentReinitTimer = null;
    }
  }

  /** Never change the basket under the charge. The wallet may have taken the money already, so nothing is refused here. */
  private _saveBeforeExpressOrder(): Promise<void> {
    return this._orderNotesDirty
      ? this._saveOrderNotes((write) => this._enqueuePaymentWrite(write)).then(() => this._basketWriteQueue)
      : this._basketWriteQueue;
  }

  private _getMarketingChoice(): boolean | undefined {
    return this._hasTouchedAcceptsMarketing || this._state.acceptsMarketing ? this._state.acceptsMarketing : undefined;
  }

  /** When the server did not charge a wallet because the order costs more than it showed, returns the message for that. */
  private async _showNewWalletTotal(refusal: ExpressRefusal): Promise<string | null> {
    if (refusal.errorMessageKey !== TOTAL_CHANGED_KEY) {
      return null;
    }
    const message = this._getTotalChangedMessage(refusal.formattedTotal);
    await this._reloadOrderChangedElsewhere();
    this._walletTotals.refuse(refusal, this._getPageTotal());
    this._syncExpressConfigAmounts();
    return message;
  }

  private async _quoteExpressCheckout(request: ExpressQuoteRequestDto): Promise<ExpressQuoteResponseDto> {
    return this._walletTotals.correct(request, await this._api.quoteExpressCheckout(request), this._getPageTotal());
  }

  /** What the page asks the shopper to pay. */
  private _getPageTotal(): number {
    return this._state.appliedGiftCards.length > 0 ? this._state.remainingBalanceDue : this._state.basket.displayTotal;
  }

  private async _processExpressCheckout(
    providerAlias: string,
    methodAlias: string,
    paymentToken: string,
    customerData: ExpressCustomerData,
    providerData?: Record<string, unknown>,
    options?: ExpressProcessOptions,
  ): Promise<ExpressProcessResult> {
    if (this._isSubmittingOrRedirecting() || this._isExpressRequestInFlight) {
      return { success: false, stale: true };
    }

    this._cancelBackgroundWorkForSubmission();
    const requestId = ++this._expressRequestId;
    this._isExpressRequestInFlight = true;
    this._isExpressProcessing = true;
    this._expressError = null;
    this._patch({
      isShippingLoading: false,
      isPaymentFormInitializing: false,
      showSlowShippingMessage: false,
      generalError: "",
    });

    try {
      await this._saveBeforeExpressOrder();
      const expressPayload: ExpressProcessPayload = {
        providerAlias,
        methodAlias,
        paymentToken,
        customerData,
        providerData,
        approvedTotal: options?.approvedTotal,
        approvedCurrency: options?.approvedCurrency,
        acceptedTerms: this._state.acceptedTerms,
        acceptedRecurringBilling: this._state.acceptedRecurringBilling,
      };
      const acceptsMarketing = this._getMarketingChoice();
      if (acceptsMarketing !== undefined) {
        expressPayload.acceptsMarketing = acceptsMarketing;
      }

      const result = await runCharge(
        () => this._api.processExpressCheckout(expressPayload),
        // The key is not sent: the token of the wallet does that work. It is there to remember the return page.
        this._paymentAttempts.track(
          `express:${providerAlias}:${methodAlias}`,
          createIdempotencyKey("express"),
          `${getReturnUrl()}?provider=${encodeURIComponent(providerAlias)}`,
        ),
      );

      if (!result.success && requestId !== this._expressRequestId) {
        return leaveGivenUpWalletWaiting();
      }

      if (getChargeOutcome(result) === "unconfirmed") {
        return await this._showUnconfirmedWalletPayment();
      }

      if (result.success) {
        const redirectUrl = resolveCheckoutRedirectUrl(
          result.redirectUrl,
          getConfirmationUrl(result.invoiceId || ""),
        );
        this._patch({ phase: "redirecting" });
        if (!options?.deferRedirect) {
          safeRedirect(redirectUrl, { allowExternal: true });
        }
        return {
          success: true,
          redirectUrl,
          invoiceId: result.invoiceId ?? undefined,
          hasPostPurchaseOffers: result.hasPostPurchaseOffers,
        };
      }

      const errorMessage =
        (await this._showNewWalletTotal(result)) ||
        result.errorMessage ||
        result.message ||
        this.t("checkout.expressPaymentFailed", "Express payment failed. Please try again.");
      this._expressError = errorMessage;
      this._patch({ generalError: errorMessage });
      return { success: false, errorMessage };
    } catch (error) {
      if (requestId !== this._expressRequestId) {
        return leaveGivenUpWalletWaiting();
      }
      const errorMessage = this._describeError(
        error,
        this.t("checkout.expressPaymentError", "An error occurred processing your express payment."),
      );
      this._expressError = errorMessage;
      this._patch({ generalError: errorMessage });
      return { success: false, errorMessage };
    } finally {
      if (requestId === this._expressRequestId) {
        this._isExpressRequestInFlight = false;
        this._isExpressProcessing = false;
        this._notify();
      }
    }
  }

  /** The wallet closes with the same message that the page shows, unless the shopper goes to the return page. */
  private async _showUnconfirmedWalletPayment(): Promise<ExpressProcessResult> {
    const errorMessage = this._getUnconfirmedMessage();
    await this._showUnconfirmedPayment(errorMessage);
    if (this._isSubmittingOrRedirecting()) {
      return leaveGivenUpWalletWaiting();
    }
    this._expressError = errorMessage;
    this._patch({ generalError: errorMessage });
    return { success: false, errorMessage };
  }

  private async _persistShippingSelections(
    selections: Record<string, string>,
    deliveryDates: Record<string, string>,
  ): Promise<void> {
    const previousTotal = this._state.basket.displayTotal;
    const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;
    const deliveryEdit = this._deliveryEdits;
    this._isSavingShipping = true;
    this._notify();
    try {
      const quotedCosts = this._buildQuotedCosts();
      const response = await this._enqueueBasketWrite(() =>
        this._api.saveShipping({ selections, quotedCosts, deliveryDates }),
      );

      if (!response.success) {
        this._patch({
          shippingError: extractDetailedError(
            response,
            this.t("checkout.updateShippingSelectionError", "Unable to update shipping selection."),
          ),
        });
        return;
      }

      this._savedDeliveryEdits = deliveryEdit;
      this._patch({
        shippingError: null,
        ...(response.basket ? { basket: response.basket } : {}),
        ...(response.shippingGroups ? { shippingGroups: response.shippingGroups } : {}),
        ...(response.warnings && response.warnings.length > 0
          ? { discountWarnings: response.warnings }
          : {}),
      });

      this._syncExpressConfigAmounts();
      await this.refreshAppliedGiftCards();
      const nextCurrency = response.basket
        ? response.basket.displayCurrencyCode || response.basket.currency
        : previousCurrency;
      if (
        response.basket &&
        (response.basket.displayTotal !== previousTotal || nextCurrency !== previousCurrency)
      ) {
        this._invalidatePaymentSessionAndScheduleReinit();
      } else {
        this._renewPaymentSessionIfDetailsChanged();
      }
    } catch {
      this._patch({
        shippingError: this.t("checkout.saveShippingSelectionError", "Unable to save shipping selection. Please try again."),
      });
    } finally {
      this._isSavingShipping = false;
      this._notify();
    }
  }

  private async _fetchAddressSuggestions(addressType: "shipping" | "billing", query: string): Promise<void> {
    const key = addressType === "shipping" ? "shippingLookup" : "billingLookup";
    const addr = addressType === "shipping" ? this._state.shippingAddress : this._state.billingAddress;

    this._lookupAbort[addressType]?.abort();
    const controller = new AbortController();
    this._lookupAbort[addressType] = controller;

    this._patch({ [key]: { ...this._state[key], isLoading: true, error: "" } });

    try {
      const response = await this._api.getAddressLookupSuggestions(
        {
          query,
          countryCode: addr.countryCode || undefined,
          limit: this._state.addressLookupConfig.maxSuggestions ?? 6,
          sessionId: this._state[key].sessionId,
        },
        controller.signal,
      );

      if (controller.signal.aborted) return;

      this._patch({
        [key]: {
          ...this._state[key],
          isLoading: false,
          suggestions: response.suggestions ?? [],
          isOpen: (response.suggestions ?? []).length > 0,
          activeIndex: -1,
          error:
            response.success === false
              ? response.errorMessage || this.t("checkout.addressLookupUnavailable", "Address lookup unavailable.")
              : "",
        },
      });
    } catch (error) {
      if (isAbortError(error)) return;
      this._patch({
        [key]: {
          ...this._state[key],
          isLoading: false,
          suggestions: [],
          isOpen: false,
          error: this.t("checkout.addressLookupFailed", "Address lookup failed."),
        },
      });
    }
  }

  private _buildSaveAddressesPayload(password: string | null) {
    const s = this._state;
    const email = s.email.trim();
    // A box that nobody ticked or touched does not end a subscription
    const marketing = {
      acceptsMarketing: s.acceptsMarketing,
      hasExplicitMarketingPreference: this._getMarketingChoice() !== undefined,
    };
    if (!s.requiresShipping) {
      const billing = { ...s.billingAddress, email };
      return {
        email,
        billingAddress: billing,
        shippingAddress: billing,
        shippingSameAsBilling: true,
        ...marketing,
        password,
      };
    }

    if (this.isLocalPickup) {
      const billing = { ...s.billingAddress, email };
      return {
        email,
        billingAddress: billing,
        shippingAddress: { ...s.shippingAddress, email },
        shippingSameAsBilling: false,
        ...marketing,
        password,
        isLocalPickup: true,
      };
    }

    const shipping = { ...s.shippingAddress, email };
    const billing = s.billingSameAsShipping ? shipping : { ...s.billingAddress, email };
    return {
      email,
      billingAddress: billing,
      shippingAddress: shipping,
      shippingSameAsBilling: s.billingSameAsShipping,
      ...marketing,
      password,
    };
  }

  private _buildQuotedCosts(): Record<string, number> {
    const quoted: Record<string, number> = {};
    for (const group of this._state.shippingGroups) {
      const selectedKey = this._state.shippingSelections[group.groupId];
      if (!selectedKey) continue;
      const option = group.shippingOptions.find((o) => o.selectionKey === selectedKey);
      if (option && Number.isFinite(option.cost)) {
        quoted[group.groupId] = option.cost;
      }
    }
    return quoted;
  }

  private _schedulePostalShippingRecalc(keepsMessage = false): void {
    if (this._isPaying()) {
      this._isShippingQuoteHeld = true;
      return;
    }
    if (this._postalDebounceTimer !== null) {
      window.clearTimeout(this._postalDebounceTimer);
    }
    this._postalDebounceTimer = window.setTimeout(() => {
      this._postalDebounceTimer = null;
      if (this._isDisposed) {
        return;
      }
      if (this._isPaying()) {
        this._isShippingQuoteHeld = true;
        return;
      }
      void this.recalculateShipping(keepsMessage);
    }, 350);
  }

  /**
   * @param forceReinit Loads the form even when none was open.
   * @param isOtherMethod The chosen method was replaced, so an open form is not the one of the method that is chosen now.
   */
  private _invalidatePaymentSessionAndScheduleReinit(forceReinit = false, isOtherMethod = false): void {
    if (this._state.phase === "submitting" || this._state.phase === "redirecting") {
      return;
    }

    const activeMethod = this.selectedPaymentMethod;
    // Deferred DirectForm (e.g. Purchase Order) defers invoice creation to ProcessDirectPayment;
    // preserve the rendered form and user-typed values when shipping/discount totals change.
    // Invoice-backed DirectForm methods (requiresInvoiceBeforeSession: true) MUST invalidate and
    // re-initialize so invoice-bound instructions/amounts stay accurate.
    if (this._isDeferredDirectForm(activeMethod) && !isOtherMethod) {
      return;
    }

    const hadSession = Boolean(this._state.paymentSession || this._state.invoiceId);
    if (this._losesTypedCard(this._state.paymentSession)) {
      this._isCardFormReplaced = true;
    }

    this._patch({
      paymentSession: null,
      invoiceId: null,
    });

    if (isOtherMethod || (hadSession && activeMethod?.integrationType === IntegrationType.DirectForm)) {
      void this._paymentHost.teardownCurrentAdapter();
    }

    // The form may not be able to load now, for example while an item cannot be delivered. Then the next change loads it:
    // without this the old form stays on the page, and the first press on Pay is refused.
    this._isFormReloadDue ||= hadSession || forceReinit;
    if (!this._isFormReloadDue || !activeMethod || !this.canInitializePaymentForm(activeMethod)) {
      return;
    }

    this._schedulePaymentFormReload();
  }

  private _schedulePaymentFormReload(): void {
    if (this._paymentReinitTimer !== null) {
      window.clearTimeout(this._paymentReinitTimer);
    }
    this._paymentReinitTimer = window.setTimeout(() => {
      this._paymentReinitTimer = null;
      if (!this._isDisposed) {
        void this.initializeSelectedPaymentForm();
      }
    }, 300);
  }

  /** Reads what else depends on the country and the currency: the offers, and the fee next to each payment method. */
  private async _refreshUpsellsIfNeeded(): Promise<void> {
    const country = this._state.shippingAddress.countryCode.toUpperCase();
    const currency = (this._state.basket.displayCurrencyCode || this._state.basket.currency || "").toUpperCase();
    if (country === this._lastUpsellCountryCode && currency === this._lastUpsellCurrency) {
      return;
    }

    this._upsellsAbort?.abort();
    const controller = new AbortController();
    this._upsellsAbort = controller;

    try {
      const dto = await this._api.getState(
        {
          countryCode: country || undefined,
          regionCode: this._state.shippingAddress.regionCode || undefined,
          postalCode: this._state.shippingAddress.postalCode || undefined,
          includePaymentOptions: true,
          includeUpsells: true,
        },
        controller.signal,
      );
      if (controller.signal.aborted || this._isDisposed) {
        return;
      }
      this._lastUpsellCountryCode = country;
      this._lastUpsellCurrency = currency;
      const fees = new Map((dto.paymentMethods ?? []).map((method) => [getPaymentMethodKey(method), method.formattedFeeLabel]));
      this._patch({
        paymentMethods: this._state.paymentMethods.map((method) => {
          const key = getPaymentMethodKey(method);
          return fees.has(key) ? { ...method, formattedFeeLabel: fees.get(key) } : method;
        }),
      });
      if (dto.upsells) {
        this._patch({
          upsells: {
            ...dto.upsells,
            // Never interrupt mid-checkout by opening a pre-checkout interstitial on country switch
            interstitial: this._state.upsells.interstitial,
          },
        });
      }
    } catch (error) {
      if (isAbortError(error)) return;
      // Non-critical refresh
    }
  }

  private _rememberWalletTotal(dto: Pick<CheckoutStateDto, "expressConfig" | "basket">): void {
    if (dto.expressConfig && dto.basket?.displayTotal === this._state.basket.displayTotal) {
      this._walletTotals.remember(dto.expressConfig, this._getPageTotal());
    }
  }

  /** Most answers only hold the basket. Asks what the server charges when that is not always the total of the page. */
  private async _loadWalletTotal(basket: CheckoutBasketDto, currency: string): Promise<void> {
    const pageTotal = this._getPageTotal();
    if (
      ((basket.exchangeRate ?? 1) === 1 && !basket.displayPaymentFee) ||
      !this._state.expressConfig?.methods?.length ||
      !this._walletTotals.mustAsk(pageTotal, currency)
    ) {
      return;
    }
    try {
      const config = await this._api.getExpressConfig();
      if (!this._isDisposed && this._getPageTotal() === pageTotal) {
        this._walletTotals.remember(config, pageTotal);
        this._syncExpressConfigAmounts();
      }
    } catch {
      // The server refuses a wallet that shows too little, and then says the right total
    }
  }

  private _syncExpressConfigAmounts(): void {
    const express = this._state.expressConfig;
    const basket: CheckoutBasketDto = this._state.basket;
    if (!express) {
      return;
    }

    const nextCurrency = (basket.displayCurrencyCode || basket.currency || express.currency || "").toUpperCase();
    const decimals = getCurrencyDecimalPlaces(
      nextCurrency,
      this._state.currencyDecimalPlaces ?? express.decimalPlaces ?? 2,
    );
    const amount = this._walletTotals.get(this._getPageTotal(), nextCurrency);
    void this._loadWalletTotal(basket, nextCurrency);

    const updatedMethods = (express.methods ?? []).map((method) => {
      if (!method.sdkConfig) {
        return method;
      }
      const nextSdkConfig: Record<string, unknown> = { ...method.sdkConfig };
      if (nextSdkConfig.amount !== undefined) {
        nextSdkConfig.amount =
          method.providerAlias === "stripe"
            ? toStripeMinorUnits(amount, nextCurrency, decimals)
            : amount;
      }
      if (nextSdkConfig.currency !== undefined && nextCurrency) {
        nextSdkConfig.currency =
          method.providerAlias === "stripe" ? nextCurrency.toLowerCase() : nextCurrency;
      }
      return {
        ...method,
        sdkConfig: nextSdkConfig,
      };
    });

    const resolvedCountry = (
      this._state.shippingAddress.countryCode ||
      express.countryCode ||
      express.country ||
      this._defaultCountry
    ).toUpperCase();

    this._patch({
      expressConfig: {
        ...express,
        currency: nextCurrency || express.currency,
        countryCode: resolvedCountry,
        country: resolvedCountry,
        amount,
        subTotal: basket.displaySubTotal,
        shipping: basket.displayShipping,
        tax: basket.displayTax,
        decimalPlaces: decimals,
        isDigitalOnly: this._state.isDigitalOnly,
        requiresShipping: this._state.requiresShipping,
        methods: updatedMethods,
      },
    });

    document.dispatchEvent(
      new CustomEvent("merchello:basket-updated", {
        detail: {
          total: amount,
          basketTotal: basket.displayTotal,
          remainingBalanceDue: amount,
          subTotal: basket.displaySubTotal,
          shipping: basket.displayShipping,
          tax: basket.displayTax,
          discount: basket.displayDiscount,
          currency: basket.displayCurrencyCode || basket.currency,
        },
      }),
    );
  }

  private async _completeSavedCard3dsChallenge(
    clientSecret: string,
    publishableKey?: string | null,
  ): Promise<string> {
    if (!publishableKey) {
      throw new Error("Additional card authentication is required, but payment authentication is unavailable.");
    }
    interface StripeInstance {
      confirmCardPayment?: (secret: string) => Promise<{
        error?: { message?: string };
        paymentIntent?: { id?: string; status?: string };
      }>;
      handleNextAction?: (opts: { clientSecret: string }) => Promise<{
        error?: { message?: string };
        paymentIntent?: { id?: string; status?: string };
      }>;
    }
    const win = window as unknown as { Stripe?: (key: string) => StripeInstance };
    if (typeof win.Stripe !== "function") {
      await this._paymentHost.loadScript("https://js.stripe.com/endive/stripe.js");
    }
    if (typeof win.Stripe !== "function") {
      throw new Error("Unable to load payment authentication library.");
    }
    const stripe = win.Stripe(publishableKey);
    const challengeResult =
      typeof stripe.confirmCardPayment === "function"
        ? await stripe.confirmCardPayment(clientSecret)
        : typeof stripe.handleNextAction === "function"
          ? await stripe.handleNextAction({ clientSecret })
          : null;
    if (!challengeResult) {
      throw new Error("Payment authentication is not supported by this browser.");
    }
    if (challengeResult.error) {
      throw new Error(challengeResult.error.message || "Card authentication failed.");
    }
    const confirmedId = challengeResult.paymentIntent?.id;
    if (!confirmedId) {
      throw new Error("Card authentication did not return a confirmed payment.");
    }
    return confirmedId;
  }

  private _buildAnalyticsItems(): Array<{ item_id: string; item_name: string; price: number; quantity: number }> {
    return this._state.basket.lineItems.map((li) => ({
      item_id: li.sku || li.id,
      item_name: li.productRootName || li.name,
      price: li.displayUnitPrice,
      quantity: li.quantity,
    }));
  }

  private _clearAddressErrors(addressType: "shipping" | "billing"): void {
    const prefix = `${addressType}.`;
    const next: Record<string, string> = {};
    let changed = false;
    for (const [k, v] of Object.entries(this._state.errors)) {
      if (k.startsWith(prefix)) {
        changed = true;
      } else {
        next[k] = v;
      }
    }
    if (changed) {
      this._patch({ errors: next });
    }
  }

  private async _applyDefaultCheckedOrderBumps(): Promise<void> {
    const bumps = this._state.upsells.orderBump ?? [];
    for (const bump of bumps) {
      if (!bump.defaultChecked) continue;
      for (const product of bump.products) {
        if (!product.availableForPurchase || product.hasVariants) continue;
        const key = `${bump.upsellRuleId}:${product.productId}`;
        if (this._initializedDefaultBumpProducts.has(key)) continue;
        this._initializedDefaultBumpProducts.add(key);

        if (this.findMatchingBasketLineItem(product)) {
          continue;
        }

        await this.addUpsellProduct(product, bump.upsellRuleId);
      }
    }
  }

  private _emitBeginAnalytics(): void {
    const b = this._state.basket;
    const appliedCodes = (b.appliedDiscounts ?? [])
      .map((d) => d.code?.trim())
      .filter((c): c is string => Boolean(c));
    emitCheckoutEvent("checkout:begin", {
      currency: b.displayCurrencyCode || b.currency,
      value: b.displayTotal,
      subtotal: b.displaySubTotal,
      tax: b.displayTax,
      shipping: b.displayShipping,
      discount: b.displayDiscount,
      coupon: appliedCodes.length > 0 ? appliedCodes.join(",") : null,
      items: b.lineItems.map((li) => ({
        item_id: li.sku || li.id,
        item_name: li.productRootName || li.name,
        price: li.displayUnitPrice,
        quantity: li.quantity,
      })),
    });
  }

  private static readonly INTERSTITIAL_DISMISSED_STORAGE_KEY = "merchello_interstitial_dismissed";

  /** Offers the customer already skipped stay skipped for this basket when the page reloads or they come back. */
  private static _wasInterstitialDismissedFor(basketId: string | null | undefined): boolean {
    if (!basketId) {
      return false;
    }
    try {
      return (
        typeof sessionStorage !== "undefined" &&
        sessionStorage.getItem(CheckoutEngine.INTERSTITIAL_DISMISSED_STORAGE_KEY) === basketId
      );
    } catch {
      // Ignore storage access errors in restricted/private contexts
      return false;
    }
  }

  private static _rememberInterstitialDismissed(basketId: string | null | undefined): void {
    if (!basketId) {
      return;
    }
    try {
      if (typeof sessionStorage !== "undefined") {
        sessionStorage.setItem(CheckoutEngine.INTERSTITIAL_DISMISSED_STORAGE_KEY, basketId);
      }
    } catch {
      // Ignore storage write errors
    }
  }

  /** What a payment pays for. The invoice is not part of it: the server may only create that during the first try. */
  private _buildPaymentFingerprint(methodKey: string): string {
    const b = this._state.basket;
    const items = (b?.lineItems ?? [])
      .map((li) => `${li.id}:${li.quantity}:${li.unitPrice}`)
      .sort()
      .join(",");
    const giftCards = this._state.appliedGiftCards
      .map((g) => `${g.giftCardId}:${g.appliedAmount}`)
      .sort()
      .join(",");
    return `${methodKey}|${b?.total ?? 0}|${b?.currency ?? ""}|${items}|${giftCards}`;
  }

  /**
   * Runs client validation on the rendered DirectForm payment fields and shows inline errors.
   * Returns the number of invalid fields (0 when no DirectForm is active).
   */
  private _validateActiveDirectFormFields(): number {
    const method = this.selectedPaymentMethod;
    const fields = this._state.paymentSession?.formFields;
    if (
      this.isZeroTotalOrder ||
      !method ||
      method.integrationType !== IntegrationType.DirectForm ||
      !fields ||
      fields.length === 0
    ) {
      return 0;
    }
    const validation = this._paymentHost.validateFormData(fields);
    if (validation.isValid) {
      this._paymentHost.clearErrors();
      return 0;
    }
    this._paymentHost.displayErrors(validation.errors);
    return Object.keys(validation.errors).length;
  }

  private _setError(field: string, message: string): void {
    this._patch({ errors: { ...this._state.errors, [field]: message } });
  }

  private _clearError(field: string): void {
    if (!(field in this._state.errors)) {
      return;
    }
    const next = { ...this._state.errors };
    delete next[field];
    this._patch({ errors: next });
  }

  private _patch(partial: Partial<CheckoutEngineState>): void {
    const isOtherBasket = partial.basket !== undefined && partial.basket.id !== this._state.basket.id;
    const wasAvailable = this.allItemsShippable;
    this._state = { ...this._state, ...partial };
    if (!wasAvailable && this.allItemsShippable) {
      this._isFormReloadDue = true; // It could not load until now, not even when the page opened
    }
    if (isOtherBasket && partial.customerNote === undefined && !this._isReadingBasketOfMember && this._hasOrderNotes()) {
      this._markOrderNotesChanged(); // The page shows them, so they belong to this order too
    }
    if (partial.basket) {
      this._state.basket = correctOrderTotal(partial.basket, this._orderTotalCorrection);
    }
    if (partial.remainingBalanceDue !== undefined) {
      const left = correctAmountLeft(partial.remainingBalanceDue, this._state.basket, this._orderTotalCorrection);
      if (left !== partial.remainingBalanceDue) {
        this._state.remainingBalanceDue = left;
        this._state.formattedRemainingBalanceDue = ""; // The amount is formatted where it is shown
      }
    }
    this._notify();
  }

  private _hasOrderNotes(): boolean {
    const { customerNote, deliveryInstructions, isGift, giftMessage } = this._state;
    return isGift || [customerNote, deliveryInstructions, giftMessage].some((value) => Boolean(value?.trim()));
  }

  private _notify(): void {
    if (this._isDisposed || typeof CustomEvent === "undefined") {
      return;
    }
    try {
      this.dispatchEvent(new CustomEvent("state-changed", { detail: this._state }));
    } catch {
      // Ignore dispatch errors if host DOM/jsdom realm was torn down before a deferred timer fired
    }
    this._followPayment();
    if (!this._isPaying() && (this._heldBasketWrites.length > 0 || this._hasHeldDetails || this._isShippingQuoteHeld)) {
      this._makePayableAgain();
    }
  }
}
