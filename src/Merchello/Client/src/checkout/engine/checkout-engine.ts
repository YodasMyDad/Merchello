import {
  type ApiResultBase,
  type ExpressProcessPayload,
  CheckoutApiClient,
  checkoutApi,
  resolveCheckoutBaseUrl,
  resolveCheckoutRedirectUrl,
} from "../api/checkout-api.js";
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
  ExpressCustomerData,
  ExpressHostApi,
  ExpressProcessResult,
  IMerchelloPaymentAdapter,
  PaymentAddressContext,
  PaymentCustomerContext,
  VaultSettings,
} from "../types/payment-adapter.types.js";
import { emitCheckoutEvent, ensureCheckoutPublicApi } from "./analytics-bridge.js";
import { IntegrationType, PaymentHost, installGlobalPaymentHost } from "./payment-host.js";
import {
  getCurrencyDecimalPlaces,
  toStripeMinorUnits,
  validateDeliveryDateSelection,
} from "../utils/formatting.js";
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
  private _savedDeliveryInstructions: string | null = null;
  private _lookupDebounceTimers: Record<"shipping" | "billing", number | null> = {
    shipping: null,
    billing: null,
  };
  private _termsCache = new Map<string, string>();
  private _trackedImpressions = new Set<string>();
  private _initializedDefaultBumpProducts = new Set<string>();
  private _lastCapturedEmail = "";
  private _lastCapturedAddressHash = "";
  private _basketWriteQueue: Promise<void> = Promise.resolve();
  private _isBillingTaxAddressDirty = false;
  private readonly _touchedAddressFields = new Set<string>();
  private _scopedGeneralError: { message: string; scope: "shipping" | "payment" } | null = null;
  private _lastUpsellCountryCode = "";
  private _lastUpsellCurrency = "";
  private _expressError: string | null = null;
  private _isExpressProcessing = false;
  private _isExpressRequestInFlight = false;
  private _isDisposed = false;
  private _savedPaymentAttempt: { fingerprint: string; key: string } | null = null;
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

    this._paymentHost.setCallbacks({
      getVaultSettings: (): VaultSettings => ({
        savePaymentMethod: this._state.savePaymentMethod,
        setAsDefaultMethod: this._state.setAsDefaultMethod,
      }),
      getCustomerContext: (): PaymentCustomerContext => this.getPaymentCustomerContext(),
      flushPendingCheckoutData: (): Promise<boolean> => this.flushOrderNotes(),
      beginExternalSubmit: (): boolean => this.beginExternalSubmit(),
      endExternalSubmit: (): void => this.endExternalSubmit(),
    });
    installGlobalPaymentHost(this._paymentHost);

    const publicApi = ensureCheckoutPublicApi();
    publicApi.engine = this;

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

  public get isWidgetOwnedSubmit(): boolean {
    if (this.isZeroTotalOrder) return false;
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

  public beginExternalSubmit(): boolean {
    if (this._isSubmittingOrRedirecting() || this._isExpressBusy()) {
      return false;
    }
    this._patch({ phase: "submitting", paymentError: null });
    return true;
  }

  public endExternalSubmit(): void {
    if (this._state.phase === "submitting") {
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
    if (this.isZeroTotalOrder || this.showInterstitial) {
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
    if (
      s.phase === "submitting" ||
      s.phase === "redirecting" ||
      s.isShippingLoading ||
      s.isPaymentLoading ||
      this._isExpressBusy()
    ) {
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

    await this._applyDefaultCheckedOrderBumps();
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
    if (activeMethod && !this._state.paymentSession && this.canInitializePaymentForm(activeMethod)) {
      void this.initializeSelectedPaymentForm();
    }
  }

  /**
   * Every call that writes the basket goes through this queue, one at a time. Background saves (email and
   * address capture on blur, shipping re-quotes, payment session set-up) used to overlap whenever several
   * fields changed at once (fast tabbing, password managers), and the server then rejected the slower
   * write with a basket concurrency conflict. A failed write never blocks the ones behind it.
   */
  private _enqueueBasketWrite<T>(write: () => Promise<T>): Promise<T> {
    const run = this._basketWriteQueue.then(write);
    this._basketWriteQueue = run.then(
      () => undefined,
      () => undefined,
    );
    return run;
  }

  private async _captureEmailQuietly(email: string): Promise<void> {
    try {
      const res = await this._enqueueBasketWrite(() => this._api.captureEmail(email));
      if (res.success) {
        const isFirstCapture = !this._lastCapturedEmail;
        this._lastCapturedEmail = email;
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
      const res = await this._api.signIn(email, password);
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
      if (this._state.requiresShipping && this._state.shippingAddress.countryCode) {
        await this.recalculateShipping();
      }
      await this.refreshStateFromServer();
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
      this._patch({
        email: "",
        acceptsMarketing: false,
        shippingAddress: blankShipping,
        billingAddress: blankBilling,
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
    this._orderNotesDirty = true;
    this._patch({ customerNote: value, orderNotesError: "" });
    this._scheduleOrderNotesSave();
  }

  public setDeliveryInstructions(value: string): void {
    this._orderNotesDirty = true;
    this._patch({ deliveryInstructions: value, orderNotesError: "" });
    this._scheduleOrderNotesSave();
  }

  public setIsGift(isGift: boolean): void {
    this._orderNotesDirty = true;
    this._patch({
      isGift,
      giftMessage: isGift ? this._state.giftMessage : "",
      orderNotesError: "",
    });
    void this.flushOrderNotes();
  }

  public setGiftMessage(value: string): void {
    this._orderNotesDirty = true;
    this._patch({ giftMessage: value, orderNotesError: "" });
    this._scheduleOrderNotesSave();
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

  public async flushOrderNotes(): Promise<boolean> {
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
      const result = await this._enqueueBasketWrite(() => this._api.saveOrderNotes(snapshot));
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

  public async captureCurrentAddresses(): Promise<void> {
    const payload = this._buildSaveAddressesPayload(null);
    const primary = !this._state.requiresShipping || this.isLocalPickup ? payload.billingAddress : payload.shippingAddress;
    if (!primary.countryCode || (!primary.addressOne && !primary.postalCode && !primary.name)) {
      return;
    }

    if (JSON.stringify(payload) === this._lastCapturedAddressHash) {
      return;
    }

    try {
      // The payload is built when the write actually runs, so a burst of blurs collapses into one save
      // of the latest address instead of one request per field.
      await this._enqueueBasketWrite(async () => {
        const latest = this._buildSaveAddressesPayload(null);
        const hash = JSON.stringify(latest);
        if (hash === this._lastCapturedAddressHash) {
          return;
        }
        const res = await this._api.captureAddress(latest);
        if (res.success) {
          this._lastCapturedAddressHash = hash;
        }
      });
    } catch {
      // Non-critical background persistence
    }

    if (this._isBillingTaxAddressDirty && !this._state.requiresShipping && !this._isSubmittingOrRedirecting()) {
      this._isBillingTaxAddressDirty = false;
      await this.refreshStateFromServer();
    }

    const activeMethod = this.selectedPaymentMethod;
    if (
      activeMethod &&
      !this._state.paymentSession &&
      !this._state.isPaymentFormInitializing &&
      this.canInitializePaymentForm(activeMethod)
    ) {
      void this.initializeSelectedPaymentForm();
    }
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
        (wasZeroTotal && !this.isZeroTotalOrder) ||
        currentBasket.displayTotal !== previousTotal ||
        nextCurrency !== previousCurrency
      ) {
        this._invalidatePaymentSessionAndScheduleReinit(wasZeroTotal && !this.isZeroTotalOrder);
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

  public async recalculateShipping(): Promise<void> {
    if (!this._state.requiresShipping) {
      return;
    }
    if (this.isLocalPickup) {
      await this.setFulfillmentMode("pickup", this._state.selectedPickupWarehouseId);
      return;
    }
    const addr = this._state.shippingAddress;
    if (!addr.countryCode) {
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
      generalError: "",
    });

    try {
      const response = await this._enqueueBasketWrite(() => {
        // Superseded while waiting its turn: a newer re-quote is queued behind this one.
        if (controller.signal.aborted) {
          throw new DOMException("Shipping re-quote superseded", "AbortError");
        }
        return this._api.initialize(
          {
            countryCode: addr.countryCode,
            regionCode: addr.regionCode || null,
            stateCode: addr.regionCode || null,
            postalCode: addr.postalCode || null,
            autoSelectShipping: true,
            email: isValidEmail(this._state.email) ? this._state.email.trim() : null,
            previousShippingSelections:
              Object.keys(this._state.shippingSelections).length > 0
                ? this._state.shippingSelections
                : undefined,
          },
          controller.signal,
        );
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

      const groups = response.shippingGroups ?? [];
      const selections = extractShippingSelections(groups, this._state.shippingSelections);
      const deliveryDates = extractDeliveryDates(groups, this._state.deliveryDates, selections);
      const previousTotal = this._state.basket.displayTotal;
      const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;

      const wasZeroTotal = this.isZeroTotalOrder;
      this._patch({
        phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
        isShippingLoading: false,
        showSlowShippingMessage: false,
        shippingError: null,
        hasCalculatedShipping: true,
        shippingGroups: groups,
        shippingSelections: selections,
        deliveryDates,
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
        ...(response.warnings && response.warnings.length > 0
          ? { discountWarnings: response.warnings }
          : {}),
      });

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

  public async refreshAppliedGiftCards(): Promise<void> {
    if (this._state.appliedGiftCards.length === 0 && !this._state.availableStoreCredit) {
      return;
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
    } catch {
      // Non-fatal: server recalculates gift card coverage authoritatively on checkout submission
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
    if (!this._state.requiresShipping || this.isLocalPickup) {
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

      let selectedSavedId = this._state.selectedSavedMethodId;
      let selectedKey = this._state.selectedPaymentMethodKey;

      if (selectedSavedId && !savedMethods.some((m) => m.id === selectedSavedId && !m.isExpired)) {
        selectedSavedId = null;
      }
      if (!selectedSavedId && (!selectedKey || !standardMethods.some((m) => getPaymentMethodKey(m) === selectedKey))) {
        const defaultSaved = this._state.isLoggedIn
          ? savedMethods.find((m) => m.isDefault && !m.isExpired) ?? savedMethods.find((m) => !m.isExpired) ?? null
          : null;
        if (defaultSaved) {
          selectedSavedId = defaultSaved.id;
          selectedKey = "";
        } else if (standardMethods.length > 0) {
          selectedKey = getPaymentMethodKey(standardMethods[0]);
        }
      }

      this._patch({
        isPaymentLoading: false,
        paymentMethods: standardMethods,
        savedPaymentMethods: savedMethods,
        canSavePaymentMethods: options.canSavePaymentMethods,
        selectedSavedMethodId: selectedSavedId,
        selectedPaymentMethodKey: selectedKey,
      });
    } catch {
      this._patch({
        isPaymentLoading: false,
        paymentError: this.t("checkout.loadPaymentMethodsError", "Unable to load payment methods. Please refresh the page."),
      });
    }
  }

  public async selectSavedPaymentMethod(savedMethodId: string): Promise<void> {
    const saved = this._state.savedPaymentMethods.find((m) => m.id === savedMethodId);
    if (!saved || saved.isExpired) {
      return;
    }
    await this._paymentHost.teardownCurrentAdapter(true);
    this._clearScopedGeneralError("payment");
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
    const key = getPaymentMethodKey(method);
    if (key === this._state.selectedPaymentMethodKey && !this._state.selectedSavedMethodId) {
      return;
    }

    await this._paymentHost.teardownCurrentAdapter(true);
    this._clearScopedGeneralError("payment");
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
    if (typeof this._api.selectPaymentMethod !== "function") {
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

  public async initializeSelectedPaymentForm(): Promise<PaymentSessionResultDto | null> {
    if (this._isSubmittingOrRedirecting() || this._isExpressBusy()) {
      return null;
    }

    const method = this.selectedPaymentMethod;
    if (!method || !this.canInitializePaymentForm(method)) {
      return null;
    }

    const requestId = ++this._paymentInitRequestId;
    this._patch({
      phase: this._isSubmittingOrRedirecting() ? this._state.phase : "initializingPayment",
      isPaymentFormInitializing: true,
      paymentError: null,
    });

    try {
      // Ensure email is captured when valid so backend can initialize provider customer/session cleanly
      const trimmedEmail = this._state.email.trim();
      if (isValidEmail(trimmedEmail) && trimmedEmail !== this._lastCapturedEmail) {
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
      }
      if (this._orderNotesDirty) {
        await this.flushOrderNotes();
      }

      if (requestId !== this._paymentInitRequestId || this._isDisposed || this._isSubmittingOrRedirecting()) {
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
        }),
      );

      if (requestId !== this._paymentInitRequestId || this._isDisposed || this._isSubmittingOrRedirecting()) {
        return null;
      }

      if (!session.success) {
        if (session.integrationType === IntegrationType.Redirect) {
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
        this._patch({
          phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
          isPaymentFormInitializing: false,
          paymentError: session.errorMessage || this.t("checkout.initializePaymentError", "Unable to initialize payment form."),
        });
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
      }
      return session;
    } catch (error) {
      if (requestId !== this._paymentInitRequestId || this._isSubmittingOrRedirecting()) {
        return null;
      }
      const message =
        error instanceof Error
          ? error.message
          : this.t("checkout.initializePaymentError", "Unable to initialize payment form.");
      this._patch({
        phase: this._isSubmittingOrRedirecting() ? this._state.phase : "idle",
        isPaymentFormInitializing: false,
        paymentError: message,
      });
      return null;
    }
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
    if (this.hasStockErrors) {
      generalError = this.t(
        "checkout.outOfStockSubmitError",
        "One or more items in your order are out of stock or unavailable. Please remove them to continue.",
      );
      generalErrorScope = "shipping";
    } else if (!this.allItemsShippable) {
      generalError = this.t(
        "checkout.unshippableSubmitError",
        "One or more items cannot be shipped to your selected address.",
      );
      generalErrorScope = "shipping";
    } else if (!this.allShippingSelected) {
      generalError = this.t(
        "checkout.selectShippingEveryShipment",
        "Please select a shipping method for every shipment.",
      );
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
      await this.initializeSelectedPaymentForm();
    } catch {
      this._patch({
        isPaymentFormInitializing: false,
        paymentError: this.t("checkout.saveAddressesError", "Unable to save addresses."),
      });
    }
  }

  public async submitOrder(): Promise<void> {
    // No card fields exist yet on an account-required order: this press creates the account and loads them.
    if (this.isPaymentFormWaitingForAccount) {
      await this.createAccountAndContinue();
      return;
    }

    if (this._isSubmittingOrRedirecting() || this._isExpressBusy()) {
      return;
    }

    if (this._paymentReinitTimer !== null) {
      window.clearTimeout(this._paymentReinitTimer);
      this._paymentReinitTimer = null;
    }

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

    // Cancel any in-flight shipping/payment-init requests & timers so background completions
    // cannot tear down the active payment adapter or reset phase from "submitting" to "idle".
    this._cancelBackgroundWorkForSubmission();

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
      const addressResult = await this._enqueueBasketWrite(() =>
        this._api.saveAddresses(this._buildSaveAddressesPayload(passwordToCreate)),
      );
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

      // 2. Persist shipping selections & delivery dates (for physical orders)
      if (this._state.requiresShipping && this._state.shippingGroups.length > 0) {
        const shippingResult = await this._api.saveShipping({
          selections: this._state.shippingSelections,
          quotedCosts: this._buildQuotedCosts(),
          deliveryDates: this._state.deliveryDates,
        });
        if (shippingResult.warnings && shippingResult.warnings.length > 0) {
          this._patch({ discountWarnings: shippingResult.warnings });
        }
        if (!shippingResult.success) {
          throw new Error(
            extractDetailedError(shippingResult, this.t("checkout.saveShippingError", "Unable to save shipping selections.")),
          );
        }
      }

      // 2.25. Persist any pending order notes, delivery instructions, or gift message before payment
      if (this._orderNotesDirty) {
        const notesSaved = await this.flushOrderNotes();
        if (!notesSaved) {
          throw new Error(
            this._state.orderNotesError ||
              this.t("checkout.saveOrderNotesError", "Unable to save order notes."),
          );
        }
      }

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
          throw new Error(freeResult.errorMessage || this.t("checkout.completeFreeOrderError", "Unable to complete free order."));
        }

        const resolvedInvoiceId = freeResult.invoiceId || this._state.invoiceId || "";
        this._patch({ phase: "redirecting" });
        safeRedirect(resolveCheckoutRedirectUrl(freeResult.redirectUrl, getConfirmationUrl(resolvedInvoiceId)));
        return;
      }

      // 3. Saved Payment Method flow (stable idempotency key across network timeouts; rotates on explicit decline or basket/method change)
      inPaymentStage = true;
      const savedMethod = this.selectedSavedMethod;
      if (savedMethod) {
        const attemptFingerprint = this._buildSavedPaymentAttemptFingerprint(savedMethod.id);
        const idempotencyKey = this._getOrCreateSavedPaymentAttemptKey(attemptFingerprint);
        let savedResult = await this._api.processSavedPayment({
          invoiceId: this._state.invoiceId ?? undefined,
          savedPaymentMethodId: savedMethod.id,
          idempotencyKey,
          acceptedTerms: this._state.acceptedTerms,
          acceptedRecurringBilling: this._state.acceptedRecurringBilling,
        });

        if (savedResult.invoiceId) {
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
            savedResult = await this._api.processSavedPayment({
              invoiceId: savedResult.invoiceId || this._state.invoiceId || undefined,
              savedPaymentMethodId: savedMethod.id,
              idempotencyKey: createIdempotencyKey("saved-3ds"),
              confirmedPaymentIntentId: confirmedIntentId,
              acceptedTerms: this._state.acceptedTerms,
              acceptedRecurringBilling: this._state.acceptedRecurringBilling,
            });
            if (savedResult.invoiceId) {
              this._patch({ invoiceId: savedResult.invoiceId });
            }
          }
        }

        if (!savedResult.success) {
          // Only a well-formed server rejection (e.g., card declined) is definitive: clear the attempt key so a
          // subsequent edit/retry gets a fresh key. An ambiguous failure (5xx, 408, 429, non-JSON or unparseable
          // body) may have charged the card before the response was lost, so the retry must reuse the same key.
          if (!savedResult.isAmbiguousFailure) {
            this._clearSavedPaymentAttemptKey();
          }
          throw new Error(savedResult.errorMessage || savedResult.error || this.t("checkout.paymentFailedMessage", "Payment failed."));
        }

        this._clearSavedPaymentAttemptKey();
        const resolvedInvoiceId = savedResult.invoiceId || this._state.invoiceId || "";
        this._patch({ phase: "redirecting" });
        safeRedirect(resolveCheckoutRedirectUrl(savedResult.redirectUrl, getConfirmationUrl(resolvedInvoiceId)));
        return;
      }

      // 4. Standard Payment Method flow
      const method = this.selectedPaymentMethod;
      if (!method) {
        throw new Error(this.t("checkout.selectPaymentMethod", "Please select a payment method."));
      }

      const activeSession = this._state.paymentSession;
      const matchesSession =
        activeSession &&
        activeSession.providerAlias === method.providerAlias &&
        (activeSession.methodAlias || "") === (method.methodAlias || "");

      let session = matchesSession ? activeSession : null;
      const needsRedirectRefresh =
        session !== null &&
        session.integrationType === IntegrationType.Redirect &&
        (!session.success || !session.redirectUrl);
      const needsFlowInit = !session || !this._paymentHost.currentAdapter;

      if (!session || needsRedirectRefresh) {
        session = await this._api.initiatePayment({
          providerAlias: method.providerAlias,
          methodAlias: method.methodAlias || null,
          returnUrl: getReturnUrl(),
          cancelUrl: getCancelUrl(),
          savePaymentMethod: this._state.savePaymentMethod,
          acceptedTerms: this._state.acceptedTerms,
          acceptedRecurringBilling: this._state.acceptedRecurringBilling,
        });
        if (!session.success) {
          throw new Error(session.errorMessage || this.t("checkout.initiatePaymentError", "Unable to initiate payment."));
        }
        this._patch({ paymentSession: session, invoiceId: session.invoiceId ?? null });
      }

      if (session.integrationType === IntegrationType.Redirect) {
        if (!session.redirectUrl) {
          throw new Error(this.t("checkout.noRedirectUrlError", "No payment redirect URL returned by provider."));
        }
        this._patch({ phase: "redirecting" });
        safeRedirect(session.redirectUrl, { allowExternal: true });
        return;
      }

      if (needsFlowInit) {
        const containerId = PAYMENT_CONTAINER_IDS[session.integrationType] ?? "hosted-fields-container";
        await this._paymentHost.handlePaymentFlow(session, { containerId });
      }

      const invoiceId = session.invoiceId ?? this._state.invoiceId ?? "";
      const paymentResult = await this._paymentHost.submitPayment(invoiceId, {
        returnUrl: `${getReturnUrl()}?invoiceId=${encodeURIComponent(invoiceId)}&provider=${encodeURIComponent(method.providerAlias)}`,
        idempotencyKey: createIdempotencyKey("pay"),
        acceptedTerms: this._state.acceptedTerms,
        acceptedRecurringBilling: this._state.acceptedRecurringBilling,
      });

      if (!paymentResult.success) {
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
      const message =
        error instanceof Error
          ? error.message
          : this.t("checkout.processOrderError", "An error occurred processing your order.");
      this._patch({
        phase: "idle",
        generalError: inPaymentStage ? "" : message,
        paymentError: inPaymentStage ? message : null,
      });
      emitCheckoutEvent("checkout:error", {
        stage: inPaymentStage ? "payment" : "checkout",
        message,
      });
      this.announce(message);
    }
  }

  // =========================================================
  // Express Checkout Host & State Refresh
  // =========================================================

  public createExpressHost(): ExpressHostApi {
    const engine = this;
    return {
      get isProcessing(): boolean {
        return engine._isExpressBusy() || engine._isSubmittingOrRedirecting();
      },
      set isProcessing(value: boolean) {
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
        engine._api.quoteExpressCheckout(request),
      processExpressCheckout: (
        providerAlias: string,
        methodAlias: string,
        paymentToken: string,
        customerData: ExpressCustomerData,
        providerData?: Record<string, unknown>,
        options?: { deferRedirect?: boolean },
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
    };
  }

  public async recoverFromBfcache(): Promise<void> {
    if (this._isDisposed) {
      return;
    }

    this._cancelBackgroundWorkForSubmission();
    await this._paymentHost.teardownCurrentAdapter(true);
    await this._teardownExpressAdapters();
    this._expressRequestId++;
    this._isExpressProcessing = false;
    this._isExpressRequestInFlight = false;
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

  public async refreshStateFromServer(): Promise<void> {
    const previousTotal = this._state.basket.displayTotal;
    const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;
    const previousRequiresShipping = this._state.requiresShipping;
    const previousIsDigitalOnly = this._state.isDigitalOnly;
    const previousHasDigitalProducts = this._state.hasDigitalProducts;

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

      let selectedSavedMethodId = this._state.selectedSavedMethodId;
      let selectedPaymentMethodKey = this._state.selectedPaymentMethodKey;

      if (nextIsLoggedIn && !selectedSavedMethodId) {
        const defaultSaved =
          savedMethods.find((m) => m.isDefault && !m.isExpired) ??
          savedMethods.find((m) => !m.isExpired) ??
          null;
        if (defaultSaved) {
          selectedSavedMethodId = defaultSaved.id;
          selectedPaymentMethodKey = "";
        }
      } else if (!nextIsLoggedIn) {
        selectedSavedMethodId = null;
        if (!selectedPaymentMethodKey && standardMethods.length > 0) {
          selectedPaymentMethodKey = getPaymentMethodKey(standardMethods[0]);
        }
      }

      const hasDtoGiftCards = Array.isArray(dto.appliedGiftCards);
      const nextFulfillmentMode: "ship" | "pickup" =
        requiresShipping && dto.fulfillmentMode === "pickup" ? "pickup" : "ship";
      const nextPickupLocations = requiresShipping
        ? (dto.pickupLocations ?? this._state.pickupLocations)
        : [];
      const nextHasPickupLocations =
        requiresShipping && (dto.hasPickupLocations ?? nextPickupLocations.length > 0);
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
        billingSameAsShipping:
          !requiresShipping || nextFulfillmentMode === "pickup" ? false : this._state.billingSameAsShipping,
        email: nextMemberEmail || this._state.email || dto.email || "",
        isLoggedIn: nextIsLoggedIn,
        memberEmail: nextMemberEmail,
        guestCheckoutPolicy: nextGuestCheckoutPolicy,
        isSignInPanelOpen: nextIsGuestOnly ? false : this._state.isSignInPanelOpen,
        hasDigitalProducts: dto.hasDigitalProducts,
        requiresShipping,
        isDigitalOnly: dto.isDigitalOnly,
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
        selectedSavedMethodId,
        selectedPaymentMethodKey,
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
      this._syncExpressConfigAmounts();

      const nextCurrency = dto.basket.displayCurrencyCode || dto.basket.currency;
      if (
        dto.basket.displayTotal !== previousTotal ||
        nextCurrency !== previousCurrency ||
        requiresShipping !== previousRequiresShipping ||
        dto.isDigitalOnly !== previousIsDigitalOnly ||
        dto.hasDigitalProducts !== previousHasDigitalProducts
      ) {
        this._invalidatePaymentSessionAndScheduleReinit();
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
    } else if (previousError && this._state.generalError === previousError) {
      this._patch({ generalError: "" });
    } else {
      this._notify();
    }
  }

  private _cancelBackgroundWorkForSubmission(): void {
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

  private async _processExpressCheckout(
    providerAlias: string,
    methodAlias: string,
    paymentToken: string,
    customerData: ExpressCustomerData,
    providerData?: Record<string, unknown>,
    options?: { deferRedirect?: boolean },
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
      if (this._orderNotesDirty) {
        await this.flushOrderNotes();
      }
      const expressPayload: ExpressProcessPayload = {
        providerAlias,
        methodAlias,
        paymentToken,
        customerData,
        providerData,
        acceptedTerms: this._state.acceptedTerms,
        acceptedRecurringBilling: this._state.acceptedRecurringBilling,
      };
      if (this._hasTouchedAcceptsMarketing || this._state.acceptsMarketing) {
        expressPayload.acceptsMarketing = this._state.acceptsMarketing;
      }

      const result = await this._api.processExpressCheckout(expressPayload);

      if (requestId !== this._expressRequestId) {
        return { success: false, stale: true };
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
          invoiceId: result.invoiceId,
          hasPostPurchaseOffers: result.hasPostPurchaseOffers,
        };
      }

      const errorMessage =
        result.errorMessage ||
        result.message ||
        this.t("checkout.expressPaymentFailed", "Express payment failed. Please try again.");
      this._expressError = errorMessage;
      this._patch({ generalError: errorMessage });
      return { success: false, errorMessage };
    } catch (error) {
      if (requestId !== this._expressRequestId) {
        return { success: false, stale: true };
      }
      const errorMessage =
        error instanceof Error
          ? error.message
          : this.t("checkout.expressPaymentError", "An error occurred processing your express payment.");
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

  private async _persistShippingSelections(
    selections: Record<string, string>,
    deliveryDates: Record<string, string>,
  ): Promise<void> {
    const previousTotal = this._state.basket.displayTotal;
    const previousCurrency = this._state.basket.displayCurrencyCode || this._state.basket.currency;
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

      this._patch({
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
      }
    } catch {
      this._patch({
        shippingError: this.t("checkout.saveShippingSelectionError", "Unable to save shipping selection. Please try again."),
      });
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
    if (!s.requiresShipping) {
      const billing = { ...s.billingAddress, email };
      return {
        email,
        billingAddress: billing,
        shippingAddress: billing,
        shippingSameAsBilling: true,
        acceptsMarketing: s.acceptsMarketing,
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
        acceptsMarketing: s.acceptsMarketing,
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
      acceptsMarketing: s.acceptsMarketing,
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

  private _schedulePostalShippingRecalc(): void {
    if (this._isSubmittingOrRedirecting() || this._isExpressBusy()) {
      return;
    }
    if (this._postalDebounceTimer !== null) {
      window.clearTimeout(this._postalDebounceTimer);
    }
    this._postalDebounceTimer = window.setTimeout(() => {
      this._postalDebounceTimer = null;
      if (this._isDisposed || this._isSubmittingOrRedirecting() || this._isExpressBusy()) {
        return;
      }
      void this.recalculateShipping();
    }, 350);
  }

  private _invalidatePaymentSessionAndScheduleReinit(forceReinit = false): void {
    if (this._state.phase === "submitting" || this._state.phase === "redirecting") {
      return;
    }

    const activeMethod = this.selectedPaymentMethod;
    // Deferred DirectForm (e.g. Purchase Order) defers invoice creation to ProcessDirectPayment;
    // preserve the rendered form and user-typed values when shipping/discount totals change.
    // Invoice-backed DirectForm methods (requiresInvoiceBeforeSession: true) MUST invalidate and
    // re-initialize so invoice-bound instructions/amounts stay accurate.
    if (this._isDeferredDirectForm(activeMethod)) {
      return;
    }

    const hadSession = Boolean(this._state.paymentSession || this._state.invoiceId);

    this._patch({
      paymentSession: null,
      invoiceId: null,
    });

    if (hadSession && activeMethod?.integrationType === IntegrationType.DirectForm) {
      void this._paymentHost.teardownCurrentAdapter();
    }

    if ((!hadSession && !forceReinit) || !activeMethod || !this.canInitializePaymentForm(activeMethod)) {
      return;
    }

    if (this._paymentReinitTimer !== null) {
      window.clearTimeout(this._paymentReinitTimer);
    }

    this._paymentReinitTimer = window.setTimeout(() => {
      this._paymentReinitTimer = null;
      if (!this._isDisposed && this._state.phase !== "submitting" && this._state.phase !== "redirecting") {
        void this.initializeSelectedPaymentForm();
      }
    }, 300);
  }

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
          includePaymentOptions: false,
          includeUpsells: true,
        },
        controller.signal,
      );
      if (controller.signal.aborted || this._isDisposed) {
        return;
      }
      this._lastUpsellCountryCode = country;
      this._lastUpsellCurrency = currency;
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
    const amount = this._state.appliedGiftCards.length > 0
      ? this._state.remainingBalanceDue
      : basket.displayTotal;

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

  private static readonly SAVED_ATTEMPT_STORAGE_KEY = "merchello_saved_payment_attempt";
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

  private _buildSavedPaymentAttemptFingerprint(savedPaymentMethodId: string): string {
    const b = this._state.basket;
    const itemSig = (b?.lineItems ?? [])
      .map((li) => `${li.id}:${li.quantity}:${li.unitPrice}`)
      .sort()
      .join(",");
    return `${savedPaymentMethodId}|${this._state.invoiceId ?? ""}|${b?.total ?? 0}|${b?.currency ?? ""}|${itemSig}`;
  }

  private _getOrCreateSavedPaymentAttemptKey(fingerprint: string): string {
    if (this._savedPaymentAttempt && this._savedPaymentAttempt.fingerprint === fingerprint) {
      return this._savedPaymentAttempt.key;
    }

    try {
      if (typeof sessionStorage !== "undefined") {
        const raw = sessionStorage.getItem(CheckoutEngine.SAVED_ATTEMPT_STORAGE_KEY);
        if (raw) {
          const parsed = JSON.parse(raw) as { fingerprint?: string; key?: string };
          if (parsed?.fingerprint === fingerprint && typeof parsed.key === "string" && parsed.key.length > 0) {
            this._savedPaymentAttempt = { fingerprint, key: parsed.key };
            return parsed.key;
          }
        }
      }
    } catch {
      // Ignore storage access errors in restricted/private contexts
    }

    const key = createIdempotencyKey("saved");
    this._savedPaymentAttempt = { fingerprint, key };
    try {
      if (typeof sessionStorage !== "undefined") {
        sessionStorage.setItem(
          CheckoutEngine.SAVED_ATTEMPT_STORAGE_KEY,
          JSON.stringify(this._savedPaymentAttempt),
        );
      }
    } catch {
      // Ignore storage write errors
    }
    return key;
  }

  private _clearSavedPaymentAttemptKey(): void {
    this._savedPaymentAttempt = null;
    try {
      if (typeof sessionStorage !== "undefined") {
        sessionStorage.removeItem(CheckoutEngine.SAVED_ATTEMPT_STORAGE_KEY);
      }
    } catch {
      // Ignore storage removal errors
    }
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
    this._state = { ...this._state, ...partial };
    this._notify();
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
  }
}
