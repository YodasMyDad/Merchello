export interface AddressDto {
  name: string;
  company: string;
  addressOne: string;
  addressTwo: string;
  townCity: string;
  countyState: string;
  regionCode: string;
  postalCode: string;
  country: string;
  countryCode: string;
  email?: string;
  phone: string;
}

export interface CountryDto {
  code: string;
  name: string;
}

export interface RegionDto {
  countryCode?: string;
  regionCode: string;
  name: string;
}

export interface SelectedOptionDto {
  optionName: string;
  valueName: string;
}

export interface CheckoutLineItemDto {
  id: string;
  productId?: string | null;
  sku: string;
  name: string;
  productRootName: string;
  selectedOptions: SelectedOptionDto[];
  quantity: number;
  unitPrice: number;
  lineTotal: number;
  formattedUnitPrice: string;
  formattedLineTotal: string;
  displayUnitPrice: number;
  displayLineTotal: number;
  formattedDisplayUnitPrice: string;
  formattedDisplayLineTotal: string;
  displayUnitPriceWithAddons: number;
  displayLineTotalWithAddons: number;
  formattedDisplayUnitPriceWithAddons: string;
  formattedDisplayLineTotalWithAddons: string;
  taxRate: number;
  isTaxable: boolean;
  lineItemType: number | string;
  dependantLineItemSku?: string | null;
  parentLineItemId?: string | null;
  imageUrl?: string | null;
  isAutoAdded?: boolean;
  autoAddedForProductName?: string | null;
  autoAddedByUpsellRuleId?: string | null;
  customProperties?: Record<string, string> | null;
  isSubscription?: boolean;
  subscriptionBillingInterval?: string | null;
  subscriptionBillingIntervalCount?: number | null;
  subscriptionTrialDays?: number | null;
  sellingPlanId?: string | null;
  sellingPlanName?: string | null;
  isZeroUpfrontTrial?: boolean;
  displayRecurringUnitPrice?: number | null;
  formattedDisplayRecurringUnitPrice?: string | null;
  displayRecurringLineTotal?: number | null;
  formattedDisplayRecurringLineTotal?: string | null;
  /** "Free", "Charged" or "InPlanPrice"; null for a digital product. */
  renewalShipping?: string | null;
  renewalTotal?: number | null;
  /** Payment providers that charge their own price for this plan, without delivery on top. */
  renewalPlanPriceProviders?: string[] | null;
  formattedRenewalTotal?: string | null;
  formattedRenewalShipping?: string | null;
  isBackorder?: boolean;
  isPreOrder?: boolean;
  expectedReleaseDateUtc?: string | null;
}

export interface AppliedDiscountDto {
  id: string;
  name: string;
  code?: string | null;
  amount: number;
  formattedAmount: string;
  isAutomatic: boolean;
}

export interface AppliedGiftCardDto {
  giftCardId: string;
  maskedCode: string;
  currencyCode: string;
  cardType?: "Standard" | "StoreCredit" | string;
  isStoreCredit?: boolean;
  appliedAmount: number;
  formattedAppliedAmount: string;
  availableBalance: number;
  formattedAvailableBalance: string;
}

export interface AvailableStoreCreditDto {
  totalBalance: number;
  formattedTotalBalance: string;
  currencyCode: string;
  cardCount: number;
  appliedAmount: number;
  formattedAppliedAmount: string;
  remainingAvailableBalance: number;
  formattedRemainingAvailableBalance: string;
  isApplied: boolean;
  canApply: boolean;
  unavailableReason?: string | null;
}

export interface GiftCardCheckoutResultDto {
  success: boolean;
  errorMessage?: string | null;
  appliedGiftCards: AppliedGiftCardDto[];
  giftCardTotal: number;
  formattedGiftCardTotal: string;
  remainingBalanceDue: number;
  formattedRemainingBalanceDue: string;
  isFullyCoveredByGiftCards: boolean;
  availableStoreCredit?: AvailableStoreCreditDto | null;
}

export interface SavedCustomerAddressDto {
  id: string;
  label?: string | null;
  addressType: string;
  isDefault: boolean;
  name?: string | null;
  company?: string | null;
  addressOne?: string | null;
  addressTwo?: string | null;
  townCity?: string | null;
  countyState?: string | null;
  regionCode?: string | null;
  postalCode?: string | null;
  country?: string | null;
  countryCode?: string | null;
  phone?: string | null;
}

export interface BasketErrorDto {
  message: string;
  relatedLineItemId?: string | null;
  isShippingError: boolean;
  isStockError: boolean;
}

export interface CheckoutBasketDto {
  id: string;
  lineItems: CheckoutLineItemDto[];
  subTotal: number;
  discount: number;
  adjustedSubTotal: number;
  tax: number;
  shipping: number;
  isShippingPending?: boolean;
  paymentFee?: number | null;
  adjustmentsAfterTax?: number | null;
  total: number;
  isTaxEstimated: boolean;
  taxEstimationReason?: string | null;
  formattedChangedQuoteTax?: string | null;
  /** What the buyer of a quote pays, or null for another basket. Goes back to the server with the payment. */
  quoteTotal?: number | null;
  formattedSubTotal: string;
  formattedDiscount: string;
  formattedAdjustedSubTotal: string;
  formattedTax: string;
  formattedShipping: string;
  formattedPaymentFee?: string | null;
  formattedAdjustmentsAfterTax?: string | null;
  formattedTotal: string;
  currency: string;
  currencySymbol: string;
  displaySubTotal: number;
  displayDiscount: number;
  displayTax: number;
  displayShipping: number;
  displayPaymentFee?: number | null;
  displayAdjustmentsAfterTax?: number | null;
  displayTotal: number;
  formattedDisplaySubTotal: string;
  formattedDisplayDiscount: string;
  formattedDisplayTax: string;
  formattedDisplayShipping: string;
  formattedDisplayPaymentFee?: string | null;
  formattedDisplayAdjustmentsAfterTax?: string | null;
  formattedDisplayTotal: string;
  displayCurrencyCode: string;
  displayCurrencySymbol: string;
  exchangeRate: number;
  displayPricesIncTax: boolean;
  taxInclusiveDisplaySubTotal: number;
  formattedTaxInclusiveDisplaySubTotal: string;
  taxInclusiveDisplayDiscount: number;
  formattedTaxInclusiveDisplayDiscount: string;
  taxIncludedMessage?: string | null;
  billingAddress?: Partial<AddressDto> | null;
  shippingAddress?: Partial<AddressDto> | null;
  appliedDiscounts: AppliedDiscountDto[];
  pendingDiscountCode?: string | null;
  errors: BasketErrorDto[];
  warnings?: string[];
  isEmpty: boolean;
}

export interface ShippingGroupLineItemDto {
  id: string;
  sku: string;
  name: string;
  productRootName: string;
  selectedOptions: SelectedOptionDto[];
  quantity: number;
  amount: number;
  formattedAmount: string;
}

export interface WarehousePickupHoursEntryDto {
  dayOfWeek: number;
  isOpen: boolean;
  openTime?: string | null;
  closeTime?: string | null;
}

export interface CheckoutShippingOptionDto {
  id: string;
  name: string;
  daysFrom: number;
  daysTo: number;
  isNextDay: boolean;
  cost: number;
  formattedCost: string;
  deliveryDescription: string;
  selectionKey: string;
  serviceCode?: string | null;
  estimatedDeliveryDate?: string | null;
  isFallbackRate: boolean;
  fallbackReason?: string | null;
  allowsDeliveryDateSelection: boolean;
  minDeliveryDays?: number | null;
  maxDeliveryDays?: number | null;
  minDeliveryDate?: string | null;
  maxDeliveryDate?: string | null;
  nextDayCutOffTime?: string | null;
  allowedDaysOfWeek?: string | null;
  isDeliveryDateGuaranteed: boolean;
  isLocalPickup?: boolean;
  pickupWarehouseId?: string | null;
  pickupAddressSummary?: string | null;
  pickupInstructions?: string | null;
  expectedReadyTimeLabel?: string | null;
  pickupOperatingHours?: WarehousePickupHoursEntryDto[] | null;
  isAvailable?: boolean;
  unavailableReason?: string | null;
  hasBackorderedItems?: boolean;
}

export interface ShippingGroupDto {
  groupId: string;
  groupName: string;
  warehouseId?: string | null;
  lineItems: ShippingGroupLineItemDto[];
  shippingOptions: CheckoutShippingOptionDto[];
  selectedShippingOptionId?: string | null;
  selectedDeliveryDate?: string | null;
  rateError?: string | null;
  hasFallbackRates: boolean;
}

export interface PaymentMethodCheckoutStyleDto {
  backgroundColor?: string | null;
  borderColor?: string | null;
  textColor?: string | null;
  selectedBackgroundColor?: string | null;
  selectedBorderColor?: string | null;
  selectedTextColor?: string | null;
}

export interface PaymentMethodDto {
  providerAlias: string;
  methodAlias: string;
  displayName: string;
  icon?: string | null;
  iconHtml?: string | null;
  checkoutIconHtml?: string | null;
  iconMediaKey?: string | null;
  iconMediaUrl?: string | null;
  checkoutStyle?: PaymentMethodCheckoutStyleDto | null;
  description?: string | null;
  integrationType: number;
  requiresInvoiceBeforeSession?: boolean;
  supportsVaulting: boolean;
  supportsSubscriptions?: boolean;
  isExpressCheckout: boolean;
  sortOrder: number;
  showInCheckout: boolean;
  methodType?: string | null;
  feeType?: number | string | null;
  feeAmount?: number | null;
  formattedFeeLabel?: string | null;
}

export interface StorefrontSavedMethodDto {
  id: string;
  providerAlias: string;
  methodType: number | string;
  cardBrand?: string | null;
  last4?: string | null;
  expiryFormatted?: string | null;
  isExpired: boolean;
  displayLabel: string;
  isDefault: boolean;
  iconHtml?: string | null;
}

export interface CheckoutPaymentOptionsDto {
  providers: PaymentMethodDto[];
  savedPaymentMethods: StorefrontSavedMethodDto[];
  canSavePaymentMethods: boolean;
}

export interface PaymentFormFieldOptionDto {
  value: string;
  label: string;
}

export interface PaymentFormFieldDto {
  key: string;
  label: string;
  fieldType: string;
  placeholder?: string | null;
  description?: string | null;
  defaultValue?: string | null;
  isRequired?: boolean;
  validationPattern?: string | null;
  validationMessage?: string | null;
  options?: PaymentFormFieldOptionDto[];
}

export interface PaymentSessionResultDto {
  success: boolean;
  errorMessage?: string | null;
  /** Translation key for errorMessage. */
  errorMessageKey?: string | null;
  /** What the order costs, when it was refused because the page showed another total. */
  orderTotal?: number | null;
  orderCurrency?: string | null;
  formattedTotal?: string | null;
  /** True when the server has the payment-session/check endpoint for this session. */
  supportsSessionCheck?: boolean;
  invoiceId?: string | null;
  sessionId?: string | null;
  providerAlias?: string | null;
  methodAlias?: string | null;
  integrationType: number;
  redirectUrl?: string | null;
  clientToken?: string | null;
  clientSecret?: string | null;
  javaScriptSdkUrl?: string | null;
  adapterUrl?: string | null;
  sdkConfiguration?: Record<string, unknown> | null;
  formFields?: PaymentFormFieldDto[] | null;
}

export interface UpdatePaymentSessionVaultResultDto {
  success: boolean;
  errorMessage?: string | null;
  savePaymentMethod?: boolean;
}

export interface ProcessPaymentResultDto {
  success: boolean;
  status?: string | null;
  /** True when nothing was charged for this idempotency key and nothing will be, so paying again needs a new key. */
  isPaymentAttemptOver?: boolean;
  paymentId?: string | null;
  invoiceId?: string | null;
  transactionId?: string | null;
  redirectUrl?: string | null;
  hasPostPurchaseOffers?: boolean;
  errorMessage?: string | null;
  /** Translation key for errorMessage. */
  errorMessageKey?: string | null;
  /** What the order costs, when it was refused because the page showed another total. */
  orderTotal?: number | null;
  orderCurrency?: string | null;
  formattedTotal?: string | null;
  error?: string | null;
  isFieldValidationError?: boolean;
  actionRequired?: {
    type?: string;
    redirectUrl?: string | null;
    challengeUrl?: string | null;
    challengeData?: Record<string, unknown>;
    clientSecret?: string | null;
    publishableKey?: string | null;
    paymentIntentId?: string | null;
  } | null;
}

export type ExpressCheckoutLayout = "Auto" | "SingleColumn" | "TwoColumns";

export interface ExpressCheckoutMethodDto {
  providerAlias: string;
  methodAlias: string;
  displayName: string;
  methodType: string;
  sdkUrl?: string | null;
  adapterUrl?: string | null;
  sdkConfig?: Record<string, unknown> | null;
}

export interface ExpressCheckoutConfigDto {
  methods: ExpressCheckoutMethodDto[];
  amount: number;
  subTotal: number;
  shipping: number;
  tax: number;
  currency: string;
  countryCode?: string | null;
  country?: string;
  decimalPlaces: number;
  basketId?: string;
  isDigitalOnly?: boolean;
  requiresShipping?: boolean;
  allowedShippingCountries?: string[] | null;
  layout?: ExpressCheckoutLayout | string | null;
}

export interface ExpressQuoteRequestDto {
  countryCode: string;
  regionCode?: string | null;
  postalCode?: string | null;
  townCity?: string | null;
  selectedSelectionKey?: string | null;
  selectedShippingOptions?: Record<string, string> | null;
  providerAlias?: string | null;
}

export interface ExpressQuoteShippingOptionDto {
  groupId: string;
  groupName: string;
  selectionKey: string;
  name: string;
  description: string;
  amount: number;
  amountMinorUnits: number;
  formattedAmount: string;
  isSelected: boolean;
}

export interface ExpressQuoteResponseDto {
  success: boolean;
  isShippable: boolean;
  errorMessage?: string | null;
  errorCode?: string | null;
  currencyCode: string;
  decimalPlaces: number;
  subTotal: number;
  discount: number;
  tax: number;
  shipping: number;
  total: number;
  totalMinorUnits: number;
  selectedSelectionKey?: string | null;
  selectedShippingOptions: Record<string, string>;
  shippingOptions: ExpressQuoteShippingOptionDto[];
}

export interface AddressLookupClientConfigDto {
  isEnabled: boolean;
  providerAlias?: string | null;
  providerName?: string | null;
  providerDescription?: string | null;
  supportedCountries?: string[];
  minQueryLength?: number;
  maxSuggestions?: number;
}

export interface AddressLookupSuggestionDto {
  id: string;
  label: string;
  description?: string | null;
}

export interface AddressLookupAddressDto {
  company?: string | null;
  addressOne?: string | null;
  addressTwo?: string | null;
  townCity?: string | null;
  countyState?: string | null;
  regionCode?: string | null;
  postalCode?: string | null;
  country?: string | null;
  countryCode?: string | null;
}

export interface UpsellVariantDto {
  productId: string;
  name: string;
  sku?: string | null;
  price: number;
  formattedPrice: string;
  availableForPurchase: boolean;
}

export interface UpsellProductDto {
  productId: string;
  productRootId: string;
  name: string;
  description?: string | null;
  sku?: string | null;
  price: number;
  formattedPrice: string;
  priceIncludesTax: boolean;
  taxRate: number;
  taxAmount: number;
  formattedTaxAmount: string;
  onSale: boolean;
  previousPrice?: number | null;
  formattedPreviousPrice?: string | null;
  url?: string | null;
  imageUrl?: string | null;
  productTypeName?: string | null;
  availableForPurchase: boolean;
  hasVariants: boolean;
  variants?: UpsellVariantDto[] | null;
}

export interface UpsellElementStyleDto {
  textColor?: string | null;
  backgroundColor?: string | null;
  borderColor?: string | null;
  borderStyle?: string | null;
  borderWidth?: number | null;
  borderRadius?: number | null;
}

export interface UpsellSurfaceStyleDto {
  container?: UpsellElementStyleDto | null;
  heading?: UpsellElementStyleDto | null;
  message?: UpsellElementStyleDto | null;
  productCard?: UpsellElementStyleDto | null;
  productName?: UpsellElementStyleDto | null;
  productDescription?: UpsellElementStyleDto | null;
  productPrice?: UpsellElementStyleDto | null;
  badge?: UpsellElementStyleDto | null;
  button?: UpsellElementStyleDto | null;
  secondaryButton?: UpsellElementStyleDto | null;
  variantSelector?: UpsellElementStyleDto | null;
  statusText?: UpsellElementStyleDto | null;
}

export interface UpsellDisplayStylesDto {
  checkoutInline?: UpsellSurfaceStyleDto | null;
  checkoutInterstitial?: UpsellSurfaceStyleDto | null;
  orderBump?: UpsellSurfaceStyleDto | null;
  postPurchase?: UpsellSurfaceStyleDto | null;
  confirmation?: UpsellSurfaceStyleDto | null;
}

export interface UpsellSuggestionDto {
  upsellRuleId: string;
  heading: string;
  message?: string | null;
  checkoutMode: number | string;
  defaultChecked: boolean;
  displayStyles?: UpsellDisplayStylesDto | null;
  products: UpsellProductDto[];
}

export interface CheckoutUpsellsDto {
  inline: UpsellSuggestionDto[];
  interstitial: UpsellSuggestionDto[];
  orderBump: UpsellSuggestionDto[];
}

export interface OrderTermsConfig {
  showCheckbox: boolean;
  checkboxText: string;
  checkboxRequired: boolean;
}

export interface CheckoutStateDto {
  stateVersion: string;
  basket: CheckoutBasketDto;
  shippingGroups: ShippingGroupDto[];
  selectedShippingOptions: Record<string, string>;
  selectedDeliveryDates: Record<string, string>;
  billingAddress?: Partial<AddressDto> | null;
  shippingAddress?: Partial<AddressDto> | null;
  shippingSameAsBilling: boolean;
  email: string;
  acceptsMarketing: boolean;
  requireMarketingDoubleOptIn?: boolean;
  currentStep: string;
  hasDigitalProducts: boolean;
  requiresShipping: boolean;
  isDigitalOnly: boolean;
  /** An agent made this checkout. The page changes nothing about it until the buyer presses Pay. */
  isAgentCheckout?: boolean;
  isLoggedIn: boolean;
  memberEmail?: string | null;
  hasActiveCodeDiscounts: boolean;
  billingPhoneRequired: boolean;
  isSimpleMode: boolean;
  defaultCountryCode: string;
  defaultRegionCode?: string | null;
  currencyDecimalPlaces: number;
  paymentMethods: PaymentMethodDto[];
  savedPaymentMethods: StorefrontSavedMethodDto[];
  canSavePaymentMethods: boolean;
  expressConfig?: ExpressCheckoutConfigDto | null;
  addressLookup?: AddressLookupClientConfigDto | null;
  upsells: CheckoutUpsellsDto;
  recoveryNotice?: string | null;
  recoveryWarnings?: string[];
  appliedGiftCards?: AppliedGiftCardDto[];
  giftCardTotal?: number;
  formattedGiftCardTotal?: string;
  remainingBalanceDue?: number;
  formattedRemainingBalanceDue?: string;
  isFullyCoveredByGiftCards?: boolean;
  availableStoreCredit?: AvailableStoreCreditDto | null;
  customerNote?: string | null;
  deliveryInstructions?: string | null;
  isGift?: boolean;
  giftMessage?: string | null;
  guestCheckoutPolicy?: "AllowGuest" | "RequireAccount" | "GuestOnly" | string;
  companyFieldMode?: "Hidden" | "Optional" | "Required" | string;
  showAddressTwoField?: boolean;
  showMarketingOptIn?: boolean;
  defaultMarketingOptIn?: boolean;
  showGiftCardInput?: boolean;
  showOrderNotes?: boolean;
  showDeliveryInstructions?: boolean;
  showGiftOptions?: boolean;
  refundPolicyUrl?: string | null;
  shippingPolicyUrl?: string | null;
  hasRefundPolicyContent?: boolean;
  hasShippingPolicyContent?: boolean;
  fulfillmentMode?: "ship" | "pickup" | string;
  hasPickupLocations?: boolean;
  selectedPickupWarehouseId?: string | null;
  pickupLocations?: CheckoutShippingOptionDto[];
  pendingDiscountCode?: string | null;
}

export interface CheckoutInitialPayload {
  state: CheckoutStateDto;
  shippingCountries: CountryDto[];
  billingCountries: CountryDto[];
  orderTerms: OrderTermsConfig;
  storeName: string;
  storeEmail?: string | null;
  storePhone?: string | null;
  storeKey?: string | null;
  checkoutBaseUrl?: string | null;
  storeHomeUrl?: string | null;
  culture?: string | null;
  strings?: Record<string, string> | null;
}

export interface CheckoutAddressLookupState {
  query: string;
  suggestions: AddressLookupSuggestionDto[];
  isLoading: boolean;
  error: string;
  isOpen: boolean;
  activeIndex: number;
  sessionId: string;
}

export type CheckoutPhase =
  | "idle"
  | "loading"
  | "updatingShipping"
  | "initializingPayment"
  | "submitting"
  | "redirecting";

export interface CheckoutEngineState {
  phase: CheckoutPhase;
  stateVersion: string;
  basket: CheckoutBasketDto;
  shippingCountries: CountryDto[];
  billingCountries: CountryDto[];
  shippingRegions: RegionDto[];
  billingRegions: RegionDto[];
  isLoadingShippingRegions: boolean;
  isLoadingBillingRegions: boolean;
  shippingGroups: ShippingGroupDto[];
  shippingSelections: Record<string, string>;
  deliveryDates: Record<string, string>;
  fulfillmentMode: "ship" | "pickup";
  hasPickupLocations: boolean;
  selectedPickupWarehouseId: string | null;
  pickupLocations: CheckoutShippingOptionDto[];
  isUpdatingFulfillmentMode: boolean;
  isShippingLoading: boolean;
  showSlowShippingMessage: boolean;
  shippingError: string | null;
  hasCalculatedShipping: boolean;
  email: string;
  acceptsMarketing: boolean;
  requireMarketingDoubleOptIn: boolean;
  shippingAddress: AddressDto;
  billingAddress: AddressDto;
  billingSameAsShipping: boolean;
  isLoggedIn: boolean;
  memberEmail: string | null;
  hasDigitalProducts: boolean;
  requiresShipping: boolean;
  isDigitalOnly: boolean;
  isAgentCheckout: boolean;
  hasActiveCodeDiscounts: boolean;
  isBillingPhoneRequired: boolean;
  guestCheckoutPolicy: "AllowGuest" | "RequireAccount" | "GuestOnly";
  companyFieldMode: "Hidden" | "Optional" | "Required";
  showAddressTwoField: boolean;
  showMarketingOptIn: boolean;
  defaultMarketingOptIn: boolean;
  showGiftCardInput: boolean;
  showOrderNotes: boolean;
  showDeliveryInstructions: boolean;
  showGiftOptions: boolean;
  customerNote: string;
  deliveryInstructions: string;
  isGift: boolean;
  giftMessage: string;
  isSavingOrderNotes: boolean;
  orderNotesError: string;
  isSimpleMode: boolean;
  currencyDecimalPlaces: number;
  orderTerms: OrderTermsConfig;
  acceptedTerms: boolean;
  acceptedRecurringBilling: boolean;
  storeName: string;
  culture: string;
  strings: Record<string, string>;

  // Account & Auth UI state
  isSignInPanelOpen: boolean;
  signInPassword: string;
  isSigningIn: boolean;
  signInError: string;
  showForgotPasswordHint: boolean;
  createAccount: boolean;
  newAccountPassword: string;
  isValidatingPassword: boolean;
  isPasswordValid: boolean;
  passwordErrors: string[];
  isForgotPasswordModalOpen: boolean;
  isForgotPasswordLoading: boolean;
  isForgotPasswordSuccess: boolean;
  forgotPasswordError: string;

  // Address lookup
  addressLookupConfig: AddressLookupClientConfigDto;
  shippingLookup: CheckoutAddressLookupState;
  billingLookup: CheckoutAddressLookupState;

  // Discounts
  discountCodeInput: string;
  isApplyingDiscount: boolean;
  removingDiscountId: string | null;
  discountError: string;
  discountSuccess: string;
  discountWarnings: string[];
  pendingDiscountCode: string | null;
  dismissedPendingDiscountCode: string | null;

  // Gift Cards (Split-Tender)
  giftCardCodeInput: string;
  giftCardPinInput: string;
  showGiftCardPinInput: boolean;
  isApplyingGiftCard: boolean;
  removingGiftCardId: string | null;
  giftCardError: string;
  giftCardSuccess: string;
  appliedGiftCards: AppliedGiftCardDto[];
  giftCardTotal: number;
  formattedGiftCardTotal: string;
  remainingBalanceDue: number;
  formattedRemainingBalanceDue: string;
  isFullyCoveredByGiftCards: boolean;
  availableStoreCredit: AvailableStoreCreditDto | null;
  isApplyingStoreCredit: boolean;
  storeCreditError: string;
  storeCreditSuccess: string;

  // Saved Customer Addresses
  savedAddresses: SavedCustomerAddressDto[];

  // Payment
  paymentMethods: PaymentMethodDto[];
  savedPaymentMethods: StorefrontSavedMethodDto[];
  canSavePaymentMethods: boolean;
  isPaymentLoading: boolean;
  isPaymentFormInitializing: boolean;
  paymentError: string | null;
  selectedPaymentMethodKey: string;
  selectedSavedMethodId: string | null;
  savePaymentMethod: boolean;
  setAsDefaultMethod: boolean;
  paymentSession: PaymentSessionResultDto | null;
  invoiceId: string | null;
  isCreditLimitExceeded: boolean;
  expressConfig: ExpressCheckoutConfigDto | null;

  // Upsells
  upsells: CheckoutUpsellsDto;
  isInterstitialDismissed: boolean;
  isInlineUpsellsCollapsed: boolean;
  selectedUpsellVariants: Record<string, string>;
  addingUpsellProductId: string | null;
  removingLineItemId: string | null;
  addedUpsellRootIds: string[];

  // Modals & errors & accessibility
  isTermsModalOpen: boolean;
  termsModalTitle: string;
  termsModalHtml: string;
  isTermsLoading: boolean;
  isMobileSummaryExpanded: boolean;
  errors: Record<string, string>;
  generalError: string;
  recoveryNotice: string;
  recoveryWarnings: string[];
  announcement: string;
}
