import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { property, state } from "lit/decorators.js";
import { live } from "lit/directives/live.js";
import {
  MERCHELLO_EVENTS,
  buildRequestInit,
  createWidgetInstanceId,
  defineCustomElement,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatWidgetString,
  loadExternalScript,
  resolveCheckoutUrl,
  resolveSafeExternalUrl,
  resolveSafeImageUrl,
  resolveSafeSameOriginUrl,
  resolveSafeUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
} from "./widget-utils.js";

export interface PortalProfile {
  id: string;
  customerId?: string;
  email: string;
  isEmailConfirmed?: boolean;
  canConfirmEmail?: boolean;
  firstName?: string | null;
  lastName?: string | null;
  acceptsMarketing: boolean;
  acceptsMarketingUpdatedAtUtc?: string | null;
  marketingConsentSource?: string | null;
  marketingOptInLevel?: number | string;
  dateCreated: string;
  orderCount?: number;
  totalSpent?: number;
  formattedTotalSpent?: string;
}

export interface PortalAddress {
  id: string;
  label?: string | null;
  addressType: number | string;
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

export interface PortalOrderAddress {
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
  email?: string | null;
  phone?: string | null;
}

export interface PortalCountry {
  code: string;
  name: string;
}

export interface PortalRegion {
  countryCode: string;
  regionCode: string;
  name: string;
}

export interface PortalOrderItem {
  id: string;
  invoiceId?: string;
  invoiceNumber: string;
  dateCreated: string;
  currencyCode: string;
  currencySymbol: string;
  total: number;
  formattedTotal: string;
  paymentStatus: string;
  fulfillmentStatus: string;
  isCancelled?: boolean;
  itemCount: number;
}

export interface PortalOrderDetail extends PortalOrderItem {
  subTotal: number;
  discount: number;
  tax: number;
  /** Whether the tax is already part of the prices, so it does not come on top of the subtotal */
  pricesIncludeTax?: boolean;
  shipping: number;
  paymentFee?: number;
  /** Added to the total after tax, such as an amount rounded up for charity. Below zero when it was taken off. */
  adjustmentsAfterTax?: number;
  formattedSubTotal?: string;
  formattedDiscount?: string;
  formattedShipping?: string;
  formattedPaymentFee?: string;
  formattedTax?: string;
  formattedAdjustmentsAfterTax?: string;
  selfServiceReturnsEnabled?: boolean;
  canRequestReturn?: boolean;
  billingAddress?: PortalOrderAddress | null;
  shippingAddress?: PortalOrderAddress | null;
  lineItems: Array<{
    id: string;
    name: string;
    sku?: string | null;
    quantity: number;
    unitPrice: number;
    formattedUnitPrice?: string;
    total?: number;
    lineTotal?: number;
    formattedTotal?: string;
    formattedLineTotal?: string;
    imageUrl?: string | null;
  }>;
  shipments: Array<{
    id: string;
    carrier?: string | null;
    trackingNumber?: string | null;
    trackingUrl?: string | null;
    status: string;
    dateShipped?: string | null;
    shippedDate?: string | null;
    items?: string[];
  }>;
}

export interface PortalGiftCard {
  id: string;
  maskedCode: string;
  status: string;
  cardType?: "Standard" | "StoreCredit" | string;
  cardTypeLabel?: string;
  isStoreCredit?: boolean;
  isReloadable?: boolean;
  currentBalance: number;
  formattedBalance?: string;
  formattedCurrentBalance?: string;
  currencyCode: string;
  expirationDate?: string | null;
  hasPin?: boolean;
  eligibleForOneClickCheckout?: boolean;
}

export interface PortalDownload {
  id: string;
  fileName: string;
  downloadUrl: string;
  expiresUtc?: string | null;
  remainingDownloads?: number | null;
  isExpired: boolean;
  isDownloadLimitReached: boolean;
}

export interface PortalSavedMethod {
  id: string;
  providerAlias?: string | null;
  displayLabel: string;
  expiryFormatted?: string | null;
  isDefault: boolean;
  isExpired: boolean;
}

export interface PortalVaultProvider {
  alias: string;
  displayName: string;
  iconHtml?: string | null;
  requiresProviderCustomerId?: boolean;
}

export interface PortalVaultSetupSession {
  providerAlias: string;
  setupSessionId: string;
  clientSecret?: string | null;
  redirectUrl?: string | null;
  providerCustomerId?: string | null;
  sdkConfig?: Record<string, unknown> | null;
}

export interface PortalSubscriptionCapabilities {
  supportsPause: boolean;
  supportsQuantityChange: boolean;
  supportsCustomerPortal: boolean;
  supportsTrialPeriods: boolean;
  supportsCancelAtPeriodEnd: boolean;
  supportsSkipNextBilling?: boolean;
  supportsPaymentMethodChange?: boolean;
}

export interface PortalSubscriptionInvoice {
  id: string;
  invoiceId: string;
  invoiceNumber?: string | null;
  total?: number | null;
  currencyCode?: string | null;
  periodStart: string;
  periodEnd: string;
  dateCreated: string;
}

export interface PortalSubscription {
  id: string;
  sellingPlanId?: string | null;
  sellingPlanName?: string | null;
  planName: string;
  paymentProviderAlias: string;
  savedPaymentMethodId?: string | null;
  savedPaymentMethodLabel?: string | null;
  status: number | string;
  statusLabel?: string;
  statusCssClass?: string;
  billingInterval: number | string;
  billingIntervalCount: number;
  amount: number;
  currencyCode: string;
  quantity: number;
  hasTrial?: boolean;
  trialEndsAt?: string | null;
  skippedBillingCyclesCount?: number;
  nextDeliverySkippedUntilUtc?: string | null;
  cancelAtPeriodEnd: boolean;
  isPaused: boolean;
  isDigitalProduct?: boolean;
  shippingAddress?: PortalOrderAddress | null;
  estimatedShippingCost?: number | null;
  renewalTotal?: number | null;
  hasFreeRenewalShipping?: boolean;
  pendingRenewalTotal?: number | null;
  shippingServiceName?: string | null;
  paymentFailureCount?: number;
  approvalRedirectUrl?: string | null;
  capabilities?: PortalSubscriptionCapabilities | null;
  nextBillingDate?: string | null;
  currentPeriodEnd?: string | null;
}

export interface PortalSubscriptionDetail extends PortalSubscription {
  lastPaymentFailedAtUtc?: string | null;
  lastPaymentFailureReason?: string | null;
  invoices?: PortalSubscriptionInvoice[];
}

/** The answer to a change that makes each renewal cost more. Nothing was changed yet. */
interface PortalRenewalPriceChange {
  error?: string;
  message?: string;
  newRenewalTotal?: number;
  formattedCurrentRenewalTotal?: string;
  formattedNewRenewalTotal?: string;
}

/** The renewal totals that the customer is asked to agree to. */
interface PortalRenewalPriceQuestion {
  current: string;
  next: string;
  total: number;
}

function readRenewalPriceQuestion(status: number, answer: PortalRenewalPriceChange): PortalRenewalPriceQuestion | null {
  return status === 409 && typeof answer.newRenewalTotal === "number"
    ? {
        current: answer.formattedCurrentRenewalTotal ?? "",
        next: answer.formattedNewRenewalTotal ?? "",
        total: answer.newRenewalTotal,
      }
    : null;
}

export interface PortalReturnLineItem {
  id: string;
  originalLineItemId: string;
  sku?: string | null;
  name?: string | null;
  quantityRequested: number;
  quantityReceived: number;
  unitPrice: number;
  formattedUnitPrice: string;
  refundAmount: number;
  formattedRefundAmount: string;
  returnReasonName?: string | null;
  customerComments?: string | null;
}

export interface PortalReturn {
  id: string;
  invoiceId: string;
  invoiceNumber: string;
  rmaNumber: string;
  status: number;
  statusLabel: string;
  statusCssClass: string;
  returnType: number;
  returnTypeLabel: string;
  customerNotes: string;
  rejectionReason?: string | null;
  cancellationReason?: string | null;
  carrier?: string | null;
  trackingNumber?: string | null;
  refundAmount: number;
  formattedRefundAmount: string;
  restockingFee: number;
  formattedRestockingFee?: string;
  returnAddress?: string | null;
  currencyCode: string;
  currencySymbol: string;
  canSubmitTracking: boolean;
  canCancel: boolean;
  dateRequested: string;
  dateApproved?: string | null;
  dateRejected?: string | null;
  dateInTransit?: string | null;
  dateReceived?: string | null;
  dateCompleted?: string | null;
  dateCancelled?: string | null;
  lineItems: PortalReturnLineItem[];
}

export interface PortalReturnReason {
  id: string;
  name: string;
  description?: string | null;
  requiresCustomerComment: boolean;
}

export interface PortalReturnLineItemEligibility {
  lineItemId: string;
  name: string;
  sku?: string | null;
  quantityOrdered: number;
  quantityAlreadyReturned: number;
  quantityReturnable: number;
  effectiveRefundableUnitAmount: number;
  formattedEffectiveRefundableUnitAmount: string;
  netLineTotal?: number;
  alreadyReturnedRefundAmount?: number;
  isEligible: boolean;
  ineligibleReason?: string | null;
}

export interface PortalReturnEligibility {
  invoiceId: string;
  invoiceNumber: string;
  isEligible: boolean;
  ineligibleReason?: string | null;
  currencyCode: string;
  currencySymbol: string;
  pricesIncludeTax?: boolean;
  returnWindowDays?: number;
  allowedReturnTypes?: number[];
  remainingRefundablePaymentAmount?: number;
  formattedRemainingRefundablePaymentAmount?: string;
  lineItems: PortalReturnLineItemEligibility[];
}

interface PortalReturnSelection {
  selected: boolean;
  quantity: number;
  quantityInput: string;
  reasonId: string;
  comments: string;
}

interface StripeCardElementLike {
  mount(el: HTMLElement): void;
  destroy(): void;
}

interface StripeElementsLike {
  create(type: string, options?: Record<string, unknown>): StripeCardElementLike;
}

interface StripeClientLike {
  elements(options?: Record<string, unknown>): StripeElementsLike;
  confirmCardSetup(
    clientSecret: string,
    data?: Record<string, unknown>,
  ): Promise<{
    error?: { message?: string };
    setupIntent?: { id?: string; status?: string };
  }>;
}

interface BraintreeDropinLike {
  requestPaymentMethod(): Promise<{ nonce: string }>;
  teardown?(): Promise<void>;
}

interface VaultWindow {
  Stripe?: (publishableKey: string) => StripeClientLike;
  braintree?: {
    dropin?: {
      create(options: { authorization: string; container: HTMLElement }): Promise<BraintreeDropinLike>;
    };
  };
}

interface PendingVaultStorage {
  providerAlias: string;
  setupSessionId: string;
  providerCustomerId?: string | null;
  setAsDefault: boolean;
}

const VAULT_STORAGE_KEY = "merchello:account-vault-setup";
const STRIPE_JS_URL = "https://js.stripe.com/endive/stripe.js";
const BRAINTREE_DROPIN_URL = "https://js.braintreegateway.com/web/dropin/1.43.0/js/dropin.min.js";

/**
 * ISO 3166-1 alpha-2 countries where postal codes are optional or not used
 * (aligned with CheckoutValidator.PostalCodeOptionalCountries).
 */
const POSTAL_CODE_OPTIONAL_COUNTRIES = new Set([
  "AE", "AG", "AO", "AW", "BF", "BI", "BJ", "BO", "BQ", "BS", "BW", "BZ",
  "CD", "CF", "CG", "CI", "CM", "CW", "DJ", "DM", "ER", "FJ", "GA", "GD",
  "GH", "GM", "GQ", "GY", "HK", "IE", "JM", "KI", "KM", "KN", "KP", "KW",
  "LC", "LY", "ML", "MO", "MR", "MS", "MU", "MW", "NR", "NU", "PA", "QA",
  "RW", "SB", "SC", "SL", "SO", "SR", "ST", "SX", "SY", "TD", "TG", "TK",
  "TL", "TO", "TT", "TV", "UG", "VU", "YE", "ZW",
]);

const INLINE_VAULT_PROVIDERS = new Set(["stripe", "braintree"]);

const TAB_ORDER: PortalTab[] = [
  "orders",
  "returns",
  "subscriptions",
  "addresses",
  "profile",
  "gift-cards",
  "downloads",
  "payment-methods",
];

const VALID_TABS = new Set<PortalTab>(TAB_ORDER);

function normalizeAddressType(value: number | string | null | undefined): 1 | 2 | 3 {
  if (typeof value === "number") {
    return value === 1 || value === 2 ? value : 3;
  }
  const normalized = String(value ?? "").trim().toLowerCase();
  if (normalized === "1" || normalized === "billing") return 1;
  if (normalized === "2" || normalized === "shipping") return 2;
  return 3;
}

function isPostalCodeOptional(countryCode: string | null | undefined): boolean {
  const normalized = countryCode?.trim().toUpperCase();
  return Boolean(normalized && POSTAL_CODE_OPTIONAL_COUNTRIES.has(normalized));
}

function normalizeSubscriptionStatus(status: number | string): string {
  if (typeof status === "number") {
    switch (status) {
      case 10: return "Trialing";
      case 20: return "Active";
      case 30: return "PastDue";
      case 40: return "Paused";
      case 50: return "Cancelled";
      case 60: return "Ended";
      case 70: return "Unpaid";
      default: return String(status);
    }
  }
  return status;
}

function formatMoney(amount: number, currencyCode: string, locale?: string): string {
  try {
    return new Intl.NumberFormat(locale?.trim() || undefined, {
      style: "currency",
      currency: currencyCode || "USD",
    }).format(amount);
  } catch {
    return `${currencyCode || ""} ${amount}`;
  }
}

export function getSafeTrackingUrl(url: string | null | undefined): string | null {
  return resolveSafeExternalUrl(url);
}

export function resolveSignInUrl(
  loginUrl: string,
  explicitReturnUrl?: string | null,
  currentLocation?: { pathname: string; search: string; hash: string; origin?: string } | null,
): string {
  const safeLoginUrl = resolveSafeUrl(loginUrl, true) ?? "/login";
  const baseOrigin =
    currentLocation?.origin && currentLocation.origin !== "null"
      ? currentLocation.origin
      : typeof window !== "undefined" && window.location?.origin && window.location.origin !== "null"
        ? window.location.origin
        : "https://merchello.local";

  let loginParsed: URL;
  try {
    loginParsed = new URL(safeLoginUrl, baseOrigin);
  } catch {
    return safeLoginUrl;
  }

  if (loginParsed.searchParams.has("returnUrl") || loginParsed.searchParams.has("ReturnUrl")) {
    return safeLoginUrl;
  }

  let candidateReturn: string | null = null;
  if (explicitReturnUrl && explicitReturnUrl.trim()) {
    const safeExplicit = resolveSafeUrl(explicitReturnUrl, true);
    if (safeExplicit && safeExplicit.startsWith("/")) {
      candidateReturn = safeExplicit;
    }
  } else if (currentLocation) {
    const pathname = currentLocation.pathname || "/";
    const search = currentLocation.search || "";
    const hash = currentLocation.hash || "";
    const isRootOnly = pathname === "/" && !search && !hash;
    const isSameAsLoginPath =
      loginParsed.origin === baseOrigin &&
      loginParsed.pathname.replace(/\/+$/, "") === pathname.replace(/\/+$/, "");
    if (!isRootOnly && !isSameAsLoginPath) {
      candidateReturn = resolveSafeUrl(`${pathname}${search}${hash}`, true);
    }
  }

  if (!candidateReturn || !candidateReturn.startsWith("/")) {
    return safeLoginUrl;
  }

  loginParsed.searchParams.set("returnUrl", candidateReturn);
  if (safeLoginUrl.startsWith("/")) {
    return `${loginParsed.pathname}${loginParsed.search}${loginParsed.hash}`;
  }
  return loginParsed.toString();
}

function formatAddressLines(addr: PortalOrderAddress | PortalAddress | null | undefined): string[] {
  if (!addr) return [];
  const lines: string[] = [];
  if (addr.name?.trim()) lines.push(addr.name.trim());
  if (addr.company?.trim()) lines.push(addr.company.trim());
  if (addr.addressOne?.trim()) lines.push(addr.addressOne.trim());
  if (addr.addressTwo?.trim()) lines.push(addr.addressTwo.trim());
  const cityRegionPostal = [addr.townCity, addr.countyState || addr.regionCode, addr.postalCode]
    .map((v) => v?.trim())
    .filter(Boolean)
    .join(", ");
  if (cityRegionPostal) lines.push(cityRegionPostal);
  const country = addr.country?.trim() || addr.countryCode?.trim();
  if (country) lines.push(country);
  if (addr.phone?.trim()) lines.push(addr.phone.trim());
  return lines;
}

function extractDownloadFileName(contentDisposition: string | null, fallback: string): string {
  if (!contentDisposition) return fallback;
  const utf8Match = /filename\*\s*=\s*UTF-8''([^;\r\n]+)/i.exec(contentDisposition);
  if (utf8Match?.[1]) {
    try {
      const decoded = decodeURIComponent(utf8Match[1].trim()).replace(/[/\\]/g, "_");
      if (decoded) return decoded;
    } catch {
      // Fall through to plain filename
    }
  }
  const plainMatch = /filename\s*=\s*"?([^";\r\n]+)"?/i.exec(contentDisposition);
  if (plainMatch?.[1]) {
    const cleaned = plainMatch[1].trim().replace(/[/\\]/g, "_");
    if (cleaned) return cleaned;
  }
  return fallback;
}

type PortalTab = "orders" | "returns" | "subscriptions" | "addresses" | "profile" | "gift-cards" | "downloads" | "payment-methods";

export class MerchelloAccountPortalElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/account";

  @property({ type: String, attribute: "login-url" })
  public loginUrl = "/login";

  @property({ type: String, attribute: "return-url" })
  public returnUrl = "";

  @property({ type: String, attribute: "logout-redirect-url" })
  public logoutRedirectUrl = "";

  @property({ type: String, attribute: "checkout-url" })
  public checkoutUrl = "";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: Number, attribute: "orders-page-size" })
  public ordersPageSize = 20;

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _activeTab: PortalTab = "orders";
  @state() private _loading = true;
  @state() private _unauthenticated = false;
  @state() private _hasNoCustomer = false;
  @state() private _isConfirmEmailSent = false;
  @state() private _profileLoadFailed = false;
  @state() private _statusMessage = "";
  @state() private _errorMessage = "";
  @state() private _tabErrors: Partial<Record<PortalTab, string>> = {};
  @state() private _busyAction: string | null = null;
  @state() private _confirmCancelSubscriptionId: string | null = null;
  @state() private _confirmSkipSubscriptionId: string | null = null;
  @state() private _editingSubQtyId: string | null = null;
  @state() private _editingSubQtyValue = 1;
  @state() private _editingSubAddressId: string | null = null;
  @state() private _editingSubAddress: PortalOrderAddress = {};
  /** The new renewal total to agree to. It only counts for exactly the address it was asked for. */
  @state() private _subAddressPriceChange: (PortalRenewalPriceQuestion & { address: PortalOrderAddress }) | null = null;
  /** The same for a higher quantity. It only counts for exactly the quantity it was asked for. */
  @state() private _subQuantityPriceChange: (PortalRenewalPriceQuestion & { quantity: number }) | null = null;
  @state() private _editingSubPaymentId: string | null = null;
  @state() private _editingSubPaymentMethodId = "";
  @state() private _subInlineError = "";
  @state() private _confirmDeletePaymentMethodId: string | null = null;
  @state() private _confirmDeleteAddressId: string | null = null;
  @state() private _profile: PortalProfile | null = null;
  @state() private _orders: PortalOrderItem[] = [];
  @state() private _ordersPage = 1;
  @state() private _totalOrders = 0;
  @state() private _hasMoreOrders = false;
  @state() private _loadingMoreOrders = false;
  @state() private _loadingOrderDetailId: string | null = null;
  @state() private _lastReorderedOrderId: string | null = null;
  @state() private _selectedOrder: PortalOrderDetail | null = null;
  @state() private _addresses: PortalAddress[] = [];
  @state() private _countries: PortalCountry[] = [];
  @state() private _loadingCountries = false;
  @state() private _regions: PortalRegion[] = [];
  @state() private _loadingRegions = false;
  @state() private _subRegions: PortalRegion[] = [];
  @state() private _loadingSubRegions = false;
  @state() private _giftCards: PortalGiftCard[] = [];
  @state() private _downloads: PortalDownload[] = [];
  @state() private _paymentMethods: PortalSavedMethod[] = [];
  @state() private _vaultProviders: PortalVaultProvider[] = [];
  @state() private _subscriptions: PortalSubscription[] = [];
  @state() private _expandedSubscriptionId: string | null = null;
  @state() private _subscriptionDetails: Record<string, PortalSubscriptionDetail> = {};
  @state() private _loadingSubscriptionDetailId: string | null = null;
  @state() private _returns: PortalReturn[] = [];
  @state() private _returnsPage = 1;
  @state() private _totalReturns = 0;
  @state() private _hasMoreReturns = false;
  @state() private _loadingMoreReturns = false;
  @state() private _returnReasons: PortalReturnReason[] = [];
  @state() private _returnEligibility: PortalReturnEligibility | null = null;
  @state() private _showReturnForm = false;
  @state() private _returnFormError = "";
  @state() private _returnSelections: Record<string, PortalReturnSelection> = {};
  @state() private _returnType = 1;
  @state() private _returnCustomerNotes = "";
  @state() private _trackingReturnId: string | null = null;
  @state() private _trackingCarrier = "";
  @state() private _trackingNumber = "";
  @state() private _confirmCancelReturnId: string | null = null;
  @state() private _cancelReturnReason = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private readonly _instanceId = createWidgetInstanceId("merchello-portal");
  private _loadedLocalizationCulture: string | null = null;
  private _localizationPromise: Promise<void> | null = null;
  private _countriesLoaded = false;
  private _defaultStoreCountry: string | null = null;
  private _defaultStoreCountryFetched = false;
  private _regionsCache = new Map<string, PortalRegion[]>();
  private _subRegionsRequestId = 0;
  private _regionsRequestId = 0;

  // Profile edit fields
  @state() private _firstName = "";
  @state() private _lastName = "";
  @state() private _acceptsMarketing = false;
  @state() private _initialAcceptsMarketing = false;

  // Password change fields
  @state() private _currentPassword = "";
  @state() private _newPassword = "";
  @state() private _confirmNewPassword = "";
  @state() private _showPasswords = false;
  @state() private _passwordError = "";
  @state() private _passwordStatus = "";
  @state() private _passwordErrors: string[] = [];

  // Address form fields (create or edit)
  @state() private _showAddAddress = false;
  @state() private _editingAddressId: string | null = null;
  @state() private _addrLabel = "";
  @state() private _addrType: 1 | 2 | 3 = 3;
  @state() private _initialAddrType: 1 | 2 | 3 = 3;
  @state() private _addrName = "";
  @state() private _addrCompany = "";
  @state() private _addrLine1 = "";
  @state() private _addrLine2 = "";
  @state() private _addrCity = "";
  @state() private _addrCountyState = "";
  @state() private _addrRegionCode = "";
  @state() private _addrPostal = "";
  @state() private _addrCountryName = "United States";
  @state() private _addrCountry = "US";
  @state() private _addrPhone = "";
  @state() private _addrDefault = true;

  // Saved payment method setup fields
  @state() private _showAddPaymentMethod = false;
  @state() private _selectedVaultProvider = "";
  @state() private _vaultSetAsDefault = false;
  @state() private _vaultSetupSession: PortalVaultSetupSession | null = null;
  @state() private _vaultSdkMode: "none" | "stripe" | "braintree" | "error" | "custom" = "none";
  @state() private _vaultSdkLoading = false;
  @state() private _vaultSdkError = "";

  private _stripeClient: StripeClientLike | null = null;
  private _stripeCardElement: StripeCardElementLike | null = null;
  private _braintreeDropin: BraintreeDropinLike | null = null;
  private _vaultMountRequestId = 0;

  private _refreshRequestId = 0;
  private _refreshAbortController: AbortController | null = null;
  private _orderDetailRequestId = 0;
  private _orderDetailAbortController: AbortController | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    this._applyInitialTabFromUrl();
    void this.refresh();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this._refreshAbortController?.abort();
    this._refreshAbortController = null;
    this._orderDetailAbortController?.abort();
    this._orderDetailAbortController = null;
    this._teardownVaultSdk();
    this._clearPasswordFields();
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("culture")) {
      this._dir = resolveWidgetDirection(this.culture);
      void this._ensureLocalizationLoaded();
    }
  }

  private _applyInitialTabFromUrl(): void {
    if (typeof window === "undefined") return;
    try {
      const params = new URLSearchParams(window.location.search);
      const tabParam = params.get("tab")?.trim().toLowerCase() as PortalTab | undefined;
      if (tabParam && VALID_TABS.has(tabParam)) {
        this._activeTab = tabParam;
      }
    } catch {
      // Ignore malformed query string
    }
  }

  private _resolveCulture(): string {
    return resolveWidgetCulture(this.culture);
  }

  private _storefrontApiUrl(path: string): string {
    const base = this.apiBase.replace(/\/+$/, "");
    if (/\/account$/i.test(base)) {
      return `${base.replace(/\/account$/i, "/storefront")}${path}`;
    }
    return `/api/merchello/storefront${path}`;
  }

  private _checkoutApiUrl(path: string): string {
    const base = this.apiBase.replace(/\/+$/, "");
    if (/\/account$/i.test(base)) {
      return `${base.replace(/\/account$/i, "/checkout")}${path}`;
    }
    return `/api/merchello/checkout${path}`;
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  private _formatDate(iso: string, timeZone?: string): string {
    const locale = this._resolveCulture() || undefined;
    try {
      return new Date(iso).toLocaleDateString(locale, { timeZone });
    } catch {
      return new Date(iso).toLocaleDateString(undefined, { timeZone });
    }
  }

  /** A date that means a day and not a moment, such as an expiry date. The shop counts such days in UTC. */
  private _formatDay(iso: string): string {
    return this._formatDate(iso, "UTC");
  }

  private _formatSubscriptionStatus(statusName: string, statusLabel?: string): string {
    const knownKeys: Record<string, string> = {
      Trialing: "account.statusTrialing",
      Active: "account.statusActive",
      PastDue: "account.statusPastDue",
      Paused: "account.statusPaused",
      Cancelled: "account.statusCancelled",
      Ended: "account.statusEnded",
      Unpaid: "account.statusUnpaid",
    };
    const key = knownKeys[statusName];
    if (key && (!statusLabel || statusLabel.toLowerCase() === statusName.toLowerCase())) {
      return this._t(key, statusLabel || statusName);
    }
    return statusLabel || statusName;
  }

  private async _ensureLocalizationLoaded(): Promise<void> {
    const targetCulture = this._resolveCulture();
    this._dir = resolveWidgetDirection(targetCulture);
    if (this._loadedLocalizationCulture === targetCulture) {
      if (this._localizationPromise) {
        await this._localizationPromise;
      }
      return;
    }

    this._loadedLocalizationCulture = targetCulture;

    const loadTask = (async () => {
      try {
        const result = await fetchWidgetLocalization(
          this.apiBase,
          this.culture,
          resolveStoreKey(this.storeKey),
          this.credentials,
        );
        if (result) {
          this._strings = result.strings;
          this._dir = result.direction;
        }
      } catch {
        // Gracefully fall back to built-in English strings when /localization is unavailable
      }
    })();

    this._localizationPromise = loadTask;
    await loadTask;
    if (this._localizationPromise === loadTask) {
      this._localizationPromise = null;
    }
  }

  private _resolveCheckoutUrl(): string {
    return resolveCheckoutUrl(this.checkoutUrl);
  }

  private _buildRequestInit(init: RequestInit = {}): RequestInit {
    return buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, init);
  }

  private _url(path: string): string {
    return `${this.apiBase.replace(/\/+$/, "")}${path}`;
  }

  private _clearPasswordFields(): void {
    this._currentPassword = "";
    this._newPassword = "";
    this._confirmNewPassword = "";
    this._showPasswords = false;
    this._passwordError = "";
    this._passwordStatus = "";
    this._passwordErrors = [];
  }

  private _setTabError(tab: PortalTab, message: string): void {
    this._tabErrors = { ...this._tabErrors, [tab]: message };
  }

  private _clearTabError(tab: PortalTab): void {
    if (!(tab in this._tabErrors)) return;
    const next = { ...this._tabErrors };
    delete next[tab];
    this._tabErrors = next;
  }

  private async _retryTab(tab: PortalTab): Promise<void> {
    if (this._busyAction) return;
    this._clearTabError(tab);
    this._errorMessage = "";
    const requestId = this._refreshRequestId;
    switch (tab) {
      case "orders":
        await this._loadOrders(undefined, requestId, 1, false);
        break;
      case "returns":
        await this._loadReturns(undefined, requestId);
        break;
      case "subscriptions":
        await this._loadSubscriptions(undefined, requestId);
        break;
      case "addresses":
        await this._loadAddresses(undefined, requestId);
        break;
      case "gift-cards":
        await this._loadGiftCards(undefined, requestId);
        break;
      case "downloads":
        await this._loadDownloads(undefined, requestId);
        break;
      case "payment-methods":
        await Promise.allSettled([
          this._loadPaymentMethods(undefined, requestId),
          this._loadVaultProviders(undefined, requestId),
        ]);
        break;
      default:
        await this.refresh();
        break;
    }
  }

  private _clearAuthenticatedState(preserveStatus = false): void {
    this._unauthenticated = true;
    this._hasNoCustomer = false;
    this._isConfirmEmailSent = false;
    this._profileLoadFailed = false;
    this._profile = null;
    this._orders = [];
    this._ordersPage = 1;
    this._totalOrders = 0;
    this._hasMoreOrders = false;
    this._loadingMoreOrders = false;
    this._loadingOrderDetailId = null;
    this._lastReorderedOrderId = null;
    this._selectedOrder = null;
    this._addresses = [];
    this._giftCards = [];
    this._downloads = [];
    this._paymentMethods = [];
    this._vaultProviders = [];
    this._subscriptions = [];
    this._expandedSubscriptionId = null;
    this._subscriptionDetails = {};
    this._loadingSubscriptionDetailId = null;
    this._returns = [];
    this._returnReasons = [];
    this._returnEligibility = null;
    this._showReturnForm = false;
    this._returnSelections = {};
    this._returnCustomerNotes = "";
    this._trackingReturnId = null;
    this._trackingCarrier = "";
    this._trackingNumber = "";
    this._confirmCancelReturnId = null;
    this._cancelReturnReason = "";
    this._confirmCancelSubscriptionId = null;
    this._confirmSkipSubscriptionId = null;
    this._editingSubQtyId = null;
    this._editingSubAddressId = null;
    this._editingSubPaymentId = null;
    this._confirmDeletePaymentMethodId = null;
    this._confirmDeleteAddressId = null;
    this._tabErrors = {};
    this._showAddAddress = false;
    this._resetAddressForm();
    this._closeAddPaymentMethod();
    this._clearPasswordFields();
    try {
      window.sessionStorage?.removeItem(VAULT_STORAGE_KEY);
    } catch {
      // Ignore storage restrictions
    }
    this._errorMessage = "";
    if (!preserveStatus) {
      this._statusMessage = "";
    }
  }

  private _handleUnauthorized(res: Response): boolean {
    if (res.status !== 401) {
      return false;
    }
    this._clearAuthenticatedState(false);
    return true;
  }

  public async refresh(): Promise<void> {
    const requestId = ++this._refreshRequestId;
    this._refreshAbortController?.abort();
    const controller = new AbortController();
    this._refreshAbortController = controller;

    this._loading = true;
    this._profileLoadFailed = false;
    this._hasNoCustomer = false;
    this._errorMessage = "";
    this._tabErrors = {};
    try {
      const [, profileRes] = await Promise.all([
        this._ensureLocalizationLoaded(),
        fetch(this._url("/profile"), this._buildRequestInit({ signal: controller.signal })),
      ]);
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      if (this._handleUnauthorized(profileRes)) {
        return;
      }
      if (profileRes.status === 404) {
        const answer = (await profileRes.json().catch(() => ({}))) as { code?: string };
        if (answer.code === "no_customer") {
          this._unauthenticated = false;
          this._hasNoCustomer = true;
          return;
        }
      }
      if (!profileRes.ok) {
        this._profileLoadFailed = true;
        this._errorMessage = this._t("account.loadError", "Unable to load account details.");
        return;
      }

      const profile = (await profileRes.json()) as PortalProfile;
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      this._unauthenticated = false;
      this._profileLoadFailed = false;
      this._profile = profile;
      this._firstName = profile.firstName ?? "";
      this._lastName = profile.lastName ?? "";
      this._acceptsMarketing = profile.acceptsMarketing;
      this._initialAcceptsMarketing = profile.acceptsMarketing;

      await Promise.allSettled([
        this._loadOrders(controller.signal, requestId, 1, false),
        this._loadReturns(controller.signal, requestId),
        this._loadSubscriptions(controller.signal, requestId),
        this._loadAddresses(controller.signal, requestId),
        this._loadGiftCards(controller.signal, requestId),
        this._loadDownloads(controller.signal, requestId),
        this._loadPaymentMethods(controller.signal, requestId),
        this._loadVaultProviders(controller.signal, requestId),
      ]);

      if (requestId === this._refreshRequestId && !controller.signal.aborted && !this._unauthenticated) {
        await this._handlePendingVaultReturn();
      }
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      if (requestId === this._refreshRequestId) {
        this._profileLoadFailed = !this._profile;
        this._errorMessage = this._t("account.loadNetworkError", "Network error loading your account.");
      }
    } finally {
      if (requestId === this._refreshRequestId) {
        this._loading = false;
      }
    }
  }

  private _getOrdersPageSize(): number {
    const raw = Number(this.ordersPageSize);
    if (!Number.isFinite(raw) || raw < 1) return 20;
    return Math.min(100, Math.floor(raw));
  }

  private async _loadOrders(
    signal?: AbortSignal,
    requestId?: number,
    page = 1,
    append = false,
  ): Promise<void> {
    const pageSize = this._getOrdersPageSize();
    try {
      const res = await fetch(
        this._url(`/orders?page=${page}&pageSize=${pageSize}`),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const msg = this._t("account.loadOrdersError", "Unable to load orders.");
        if (append) {
          this._errorMessage = msg;
        } else {
          this._setTabError("orders", msg);
        }
        return;
      }

      this._clearTabError("orders");
      const data = (await res.json()) as {
        orders?: PortalOrderItem[];
        items?: PortalOrderItem[];
        totalOrders?: number;
        page?: number;
      };
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      const incoming = data.orders ?? data.items ?? [];
      if (append) {
        const seen = new Set(this._orders.map((o) => o.id ?? o.invoiceId ?? ""));
        const deduped = incoming.filter((o) => {
          const key = o.id ?? o.invoiceId ?? "";
          if (!key || seen.has(key)) return false;
          seen.add(key);
          return true;
        });
        this._orders = [...this._orders, ...deduped];
      } else {
        this._orders = incoming;
      }
      this._ordersPage = typeof data.page === "number" && data.page >= 1 ? data.page : page;
      const reportedTotal = typeof data.totalOrders === "number" ? data.totalOrders : this._orders.length;
      this._totalOrders = Math.max(reportedTotal, this._orders.length);
      this._hasMoreOrders =
        incoming.length >= pageSize &&
        this._orders.length < this._totalOrders;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      const msg = this._t("account.loadOrdersError", "Unable to load orders.");
      if (append) {
        this._errorMessage = msg;
      } else {
        this._setTabError("orders", msg);
      }
    }
  }

  private async _loadMoreOrders(): Promise<void> {
    if (this._loadingMoreOrders || this._busyAction || !this._hasMoreOrders) {
      return;
    }
    const requestId = this._refreshRequestId;
    this._loadingMoreOrders = true;
    this._errorMessage = "";
    try {
      await this._loadOrders(undefined, requestId, this._ordersPage + 1, true);
    } finally {
      if (requestId === this._refreshRequestId) {
        this._loadingMoreOrders = false;
      }
    }
  }

  private async _loadOrderDetail(invoiceId: string): Promise<void> {
    const requestId = ++this._orderDetailRequestId;
    this._orderDetailAbortController?.abort();
    const controller = new AbortController();
    this._orderDetailAbortController = controller;

    this._loadingOrderDetailId = invoiceId;
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/orders/${encodeURIComponent(invoiceId)}`),
        this._buildRequestInit({ signal: controller.signal }),
      );
      if (requestId !== this._orderDetailRequestId || controller.signal.aborted) {
        return;
      }
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        this._errorMessage = this._t("account.loadOrderDetailError", "Unable to load order details.");
        return;
      }
      const detail = (await res.json()) as PortalOrderDetail;
      if (requestId !== this._orderDetailRequestId || controller.signal.aborted) {
        return;
      }
      this._selectedOrder = detail;
      this._showReturnForm = false;
      this._returnEligibility = null;
      await this.updateComplete;
      this.renderRoot.querySelector<HTMLElement>(".detail-heading")?.focus();
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      if (requestId === this._orderDetailRequestId) {
        this._errorMessage = this._t("account.loadOrderDetailNetworkError", "Network error loading order details.");
      }
    } finally {
      if (requestId === this._orderDetailRequestId) {
        this._loadingOrderDetailId = null;
      }
    }
  }

  private async _downloadInvoicePdf(invoiceId: string, invoiceNumber?: string): Promise<void> {
    if (!invoiceId || this._busyAction) return;
    this._busyAction = `invoice-pdf:${invoiceId}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/orders/${encodeURIComponent(invoiceId)}/invoice-pdf`),
        this._buildRequestInit(),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ?? errData.message ?? this._t("account.downloadInvoiceError", "Unable to download invoice PDF.");
        return;
      }

      const blob = await res.blob();
      const fallbackName = `Invoice-${(invoiceNumber || invoiceId).replace(/[^a-zA-Z0-9._-]/g, "_")}.pdf`;
      const fileName = extractDownloadFileName(res.headers.get("content-disposition"), fallbackName);

      if (typeof URL !== "undefined" && typeof URL.createObjectURL === "function") {
        const objectUrl = URL.createObjectURL(blob);
        const anchor = document.createElement("a");
        anchor.href = objectUrl;
        anchor.download = fileName;
        anchor.rel = "noopener";
        anchor.setAttribute("data-router-slot", "disabled");
        anchor.style.display = "none";
        document.body.appendChild(anchor);
        anchor.click();
        anchor.remove();
        window.setTimeout(() => {
          URL.revokeObjectURL(objectUrl);
        }, 30_000);
      } else {
        this._errorMessage = this._t("account.downloadInvoiceError", "Unable to download invoice PDF.");
      }
    } catch {
      this._errorMessage = this._t("account.downloadInvoiceNetworkError", "Network error downloading invoice PDF.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _handleReorder(invoiceId: string): Promise<void> {
    if (!invoiceId || this._busyAction) return;
    this._busyAction = `reorder:${invoiceId}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/orders/${encodeURIComponent(invoiceId)}/reorder`),
        this._buildRequestInit({ method: "POST" }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        addedItemCount?: number;
        unavailableItems?: string[];
        message?: string;
        error?: string;
      };
      const addedCount = typeof data.addedItemCount === "number" ? data.addedItemCount : 0;
      const unavailableCount = Array.isArray(data.unavailableItems) ? data.unavailableItems.length : 0;
      if (!res.ok || !data.success) {
        this._errorMessage =
          res.ok && addedCount === 0 && unavailableCount > 0
            ? this._t(
                "account.reorderNoneAvailable",
                "None of the items from this order are currently available to reorder.",
              )
            : (data.error ?? data.message ?? this._t("account.reorderError", "Unable to reorder items."));
        return;
      }
      this._lastReorderedOrderId = invoiceId;
      this._statusMessage =
        unavailableCount > 0
          ? this._t(
              "account.reorderedItemsPartial",
              "Added {0} item(s) to your basket. {1} item(s) are no longer available.",
              addedCount,
              unavailableCount,
            )
          : this._t("account.reorderedItems", "Added {0} item(s) to your basket.", addedCount);
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "account-portal",
        action: "add",
      });
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t("account.reorderNetworkError", "Network error reordering items.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _loadAddresses(signal?: AbortSignal, requestId?: number): Promise<void> {
    try {
      const res = await fetch(
        this._url("/addresses"),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        this._setTabError("addresses", this._t("account.loadSectionError", "Unable to load this section right now."));
        return;
      }
      this._clearTabError("addresses");
      const data = (await res.json()) as PortalAddress[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._addresses = data;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      this._setTabError("addresses", this._t("account.loadSectionError", "Unable to load this section right now."));
    }
  }

  private async _ensureDefaultStoreCountryLoaded(): Promise<void> {
    if (this._defaultStoreCountryFetched) return;
    this._defaultStoreCountryFetched = true;
    try {
      const res = await fetch(this._storefrontApiUrl("/shipping/country"), this._buildRequestInit());
      if (!res.ok) return;
      const raw = (await res.json().catch(() => null)) as { code?: unknown; countryCode?: unknown } | null;
      const code =
        typeof raw?.countryCode === "string"
          ? raw.countryCode.trim().toUpperCase()
          : typeof raw?.code === "string"
            ? raw.code.trim().toUpperCase()
            : "";
      if (code && /^[A-Z]{2,3}$/.test(code)) {
        this._defaultStoreCountry = code;
      }
    } catch {
      // Non-critical fallback
    }
  }

  private _resolveDefaultAddressCountry(): string {
    const defaultAddr = this._addresses.find((a) => a.isDefault && a.countryCode?.trim());
    if (defaultAddr?.countryCode) {
      return defaultAddr.countryCode.trim().toUpperCase();
    }
    const firstAddr = this._addresses.find((a) => a.countryCode?.trim());
    if (firstAddr?.countryCode) {
      return firstAddr.countryCode.trim().toUpperCase();
    }
    if (this._defaultStoreCountry) {
      return this._defaultStoreCountry;
    }
    return "US";
  }

  private async _ensureCountriesLoaded(): Promise<void> {
    if (this._countriesLoaded && this._countries.length > 0) {
      return;
    }
    this._loadingCountries = true;
    try {
      const res = await fetch(this._checkoutApiUrl("/billing/countries"), this._buildRequestInit());
      if (res.ok) {
        const raw = (await res.json().catch(() => null)) as PortalCountry[] | { countries?: PortalCountry[] } | null;
        const parsed = Array.isArray(raw) ? raw : Array.isArray(raw?.countries) ? raw.countries : [];
        if (parsed.length > 0) {
          this._countries = parsed
            .filter((c) => Boolean(c?.code && c?.name))
            .map((c) => ({ code: c.code.trim().toUpperCase(), name: c.name.trim() }));
          this._countriesLoaded = true;
          this._syncSelectedCountryName();
          return;
        }
      }

      const fallbackRes = await fetch(this._storefrontApiUrl("/shipping/countries"), this._buildRequestInit());
      if (fallbackRes.ok) {
        const raw = (await fallbackRes.json().catch(() => null)) as
          | PortalCountry[]
          | { countries?: PortalCountry[] }
          | null;
        const parsed = Array.isArray(raw) ? raw : Array.isArray(raw?.countries) ? raw.countries : [];
        if (parsed.length > 0) {
          this._countries = parsed
            .filter((c) => Boolean(c?.code && c?.name))
            .map((c) => ({ code: c.code.trim().toUpperCase(), name: c.name.trim() }));
          this._countriesLoaded = true;
          this._syncSelectedCountryName();
        }
      }
    } catch {
      // Gracefully fall back to current country option when country catalog is unreachable
    } finally {
      this._loadingCountries = false;
    }
  }

  private _syncSelectedCountryName(): void {
    const code = this._addrCountry.trim().toUpperCase();
    const match = this._countries.find((c) => c.code === code);
    if (match) {
      this._addrCountryName = match.name;
    }
  }

  private async _loadRegionsForCountry(countryCode: string): Promise<void> {
    const normalized = countryCode.trim().toUpperCase();
    const reqId = ++this._regionsRequestId;
    if (!normalized) {
      this._regions = [];
      this._loadingRegions = false;
      return;
    }

    const cached = this._regionsCache.get(normalized);
    if (cached) {
      this._regions = cached;
      this._loadingRegions = false;
      this._reconcileSelectedRegion(cached);
      return;
    }

    // Immediately clear stale regions from the previous country before fetching
    this._regions = [];
    this._loadingRegions = true;
    try {
      let regions: PortalRegion[] = [];
      const res = await fetch(
        this._checkoutApiUrl(`/billing/regions/${encodeURIComponent(normalized)}`),
        this._buildRequestInit(),
      );
      if (reqId !== this._regionsRequestId) return;
      if (res.ok) {
        const raw = (await res.json().catch(() => null)) as PortalRegion[] | { regions?: PortalRegion[] } | null;
        const parsed = Array.isArray(raw) ? raw : Array.isArray(raw?.regions) ? raw.regions : [];
        regions = parsed
          .filter((r) => Boolean(r?.regionCode && r?.name))
          .map((r) => ({
            countryCode: normalized,
            regionCode: r.regionCode.trim().toUpperCase(),
            name: r.name.trim(),
          }));
      }

      this._regionsCache.set(normalized, regions);
      this._regions = regions;
      this._reconcileSelectedRegion(regions);
    } catch {
      if (reqId === this._regionsRequestId) {
        this._regions = [];
      }
    } finally {
      if (reqId === this._regionsRequestId) {
        this._loadingRegions = false;
      }
    }
  }

  private _reconcileSelectedRegion(regions: PortalRegion[]): void {
    if (regions.length === 0) return;
    const code = this._addrRegionCode.trim().toUpperCase();
    if (code) {
      const byCode = regions.find((r) => r.regionCode === code);
      if (byCode) {
        this._addrRegionCode = byCode.regionCode;
        this._addrCountyState = byCode.name;
        return;
      }
    }
    const name = this._addrCountyState.trim().toLowerCase();
    if (name) {
      const byName = regions.find((r) => r.name.toLowerCase() === name || r.regionCode.toLowerCase() === name);
      if (byName) {
        this._addrRegionCode = byName.regionCode;
        this._addrCountyState = byName.name;
      }
    }
  }

  private _handleCountrySelectChange(code: string): void {
    const normalized = code.trim().toUpperCase();
    this._addrCountry = normalized;
    const matched = this._countries.find((c) => c.code === normalized);
    this._addrCountryName = matched?.name ?? normalized;
    this._addrRegionCode = "";
    this._addrCountyState = "";
    void this._loadRegionsForCountry(normalized);
  }

  private _handleRegionSelectChange(regionCode: string): void {
    const normalized = regionCode.trim().toUpperCase();
    this._addrRegionCode = normalized;
    const matched = this._regions.find((r) => r.regionCode === normalized);
    this._addrCountyState = matched?.name ?? "";
  }

  private async _loadSubRegionsForCountry(countryCode: string): Promise<void> {
    const normalized = countryCode.trim().toUpperCase();
    const reqId = ++this._subRegionsRequestId;
    if (!normalized) {
      this._subRegions = [];
      this._loadingSubRegions = false;
      return;
    }

    const cached = this._regionsCache.get(normalized);
    if (cached) {
      this._subRegions = cached;
      this._loadingSubRegions = false;
      this._reconcileSubSelectedRegion(cached);
      return;
    }

    this._subRegions = [];
    this._loadingSubRegions = true;
    try {
      let regions: PortalRegion[] = [];
      const res = await fetch(
        this._checkoutApiUrl(`/billing/regions/${encodeURIComponent(normalized)}`),
        this._buildRequestInit(),
      );
      if (reqId !== this._subRegionsRequestId) return;
      if (res.ok) {
        const raw = (await res.json().catch(() => null)) as PortalRegion[] | { regions?: PortalRegion[] } | null;
        const parsed = Array.isArray(raw) ? raw : Array.isArray(raw?.regions) ? raw.regions : [];
        regions = parsed
          .filter((r) => Boolean(r?.regionCode && r?.name))
          .map((r) => ({
            countryCode: normalized,
            regionCode: r.regionCode.trim().toUpperCase(),
            name: r.name.trim(),
          }));
      }

      this._regionsCache.set(normalized, regions);
      this._subRegions = regions;
      this._reconcileSubSelectedRegion(regions);
    } catch {
      if (reqId === this._subRegionsRequestId) {
        this._subRegions = [];
      }
    } finally {
      if (reqId === this._subRegionsRequestId) {
        this._loadingSubRegions = false;
      }
    }
  }

  private _reconcileSubSelectedRegion(regions: PortalRegion[]): void {
    if (regions.length === 0) return;
    const code = (this._editingSubAddress.regionCode ?? "").trim().toUpperCase();
    if (code) {
      const byCode = regions.find((r) => r.regionCode === code);
      if (byCode) {
        this._editingSubAddress = {
          ...this._editingSubAddress,
          regionCode: byCode.regionCode,
          countyState: byCode.name,
        };
        return;
      }
    }
    const name = (this._editingSubAddress.countyState ?? "").trim().toLowerCase();
    if (name) {
      const byName = regions.find((r) => r.name.toLowerCase() === name || r.regionCode.toLowerCase() === name);
      if (byName) {
        this._editingSubAddress = {
          ...this._editingSubAddress,
          regionCode: byName.regionCode,
          countyState: byName.name,
        };
      }
    }
  }

  private _handleSubCountrySelectChange(code: string): void {
    const normalized = code.trim().toUpperCase();
    const match = this._countries.find((c) => c.code === normalized);
    this._editingSubAddress = {
      ...this._editingSubAddress,
      countryCode: normalized,
      country: match?.name ?? (normalized || ""),
      regionCode: "",
      countyState: "",
    };
    void this._loadSubRegionsForCountry(normalized);
  }

  private _handleSubRegionSelectChange(regionCode: string): void {
    const normalized = regionCode.trim().toUpperCase();
    const matched = this._subRegions.find((r) => r.regionCode === normalized);
    this._editingSubAddress = {
      ...this._editingSubAddress,
      regionCode: normalized,
      countyState: matched?.name ?? "",
    };
  }

  private async _loadGiftCards(signal?: AbortSignal, requestId?: number): Promise<void> {
    try {
      const res = await fetch(
        this._url("/gift-cards"),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        this._setTabError("gift-cards", this._t("account.loadSectionError", "Unable to load this section right now."));
        return;
      }
      this._clearTabError("gift-cards");
      const data = (await res.json()) as PortalGiftCard[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._giftCards = data;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      this._setTabError("gift-cards", this._t("account.loadSectionError", "Unable to load this section right now."));
    }
  }

  private async _loadDownloads(signal?: AbortSignal, requestId?: number): Promise<void> {
    try {
      const res = await fetch(
        this._url("/downloads"),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        this._setTabError("downloads", this._t("account.loadSectionError", "Unable to load this section right now."));
        return;
      }
      this._clearTabError("downloads");
      const data = (await res.json()) as PortalDownload[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._downloads = data;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      this._setTabError("downloads", this._t("account.loadSectionError", "Unable to load this section right now."));
    }
  }

  private async _loadPaymentMethods(signal?: AbortSignal, requestId?: number): Promise<void> {
    try {
      const res = await fetch(
        this._url("/payment-methods"),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        this._setTabError("payment-methods", this._t("account.loadSectionError", "Unable to load this section right now."));
        return;
      }
      this._clearTabError("payment-methods");
      const data = (await res.json()) as PortalSavedMethod[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._paymentMethods = data;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      this._setTabError("payment-methods", this._t("account.loadSectionError", "Unable to load this section right now."));
    }
  }

  private async _loadVaultProviders(signal?: AbortSignal, requestId?: number): Promise<void> {
    try {
      const res = await fetch(
        this._storefrontApiUrl("/payment-methods/providers"),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (res.ok) {
        const raw = (await res.json().catch(() => [])) as PortalVaultProvider[];
        if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
        this._vaultProviders = Array.isArray(raw) ? raw.filter((p) => Boolean(p?.alias)) : [];
        if (
          this._vaultProviders.length > 0 &&
          !this._vaultProviders.some((p) => p.alias === this._selectedVaultProvider)
        ) {
          this._selectedVaultProvider = this._vaultProviders[0].alias;
        }
      }
    } catch {
      // Non-critical: portal still shows existing saved methods if providers endpoint is unreachable
    }
  }

  private _ensureLightDomVaultMount(): HTMLElement {
    let container = this.querySelector<HTMLElement>(':scope > [data-merchello-vault-mount="true"]');
    if (!container) {
      container = document.createElement("div");
      container.setAttribute("slot", "vault-mount");
      container.setAttribute("data-merchello-vault-mount", "true");
      this.appendChild(container);
    } else {
      container.replaceChildren();
    }
    return container;
  }

  private _removeLightDomVaultMount(): void {
    const existing = this.querySelectorAll<HTMLElement>(':scope > [data-merchello-vault-mount="true"]');
    existing.forEach((node) => node.remove());
  }

  private _teardownVaultSdk(): void {
    this._vaultMountRequestId += 1;
    try {
      this._stripeCardElement?.destroy();
    } catch {
      // Ignore SDK teardown errors
    }
    this._stripeCardElement = null;
    this._stripeClient = null;

    if (this._braintreeDropin) {
      const dropin = this._braintreeDropin;
      this._braintreeDropin = null;
      void dropin.teardown?.().catch(() => {});
    }

    this._removeLightDomVaultMount();
  }

  private _closeAddPaymentMethod(): void {
    this._teardownVaultSdk();
    this._showAddPaymentMethod = false;
    this._vaultSetupSession = null;
    this._vaultSdkMode = "none";
    this._vaultSdkLoading = false;
    this._vaultSdkError = "";
  }

  private _openAddPaymentMethod(): void {
    this._teardownVaultSdk();
    this._vaultSetupSession = null;
    this._vaultSdkMode = "none";
    this._vaultSdkLoading = false;
    this._vaultSdkError = "";
    this._vaultSetAsDefault = this._paymentMethods.length === 0;
    if (!this._selectedVaultProvider && this._vaultProviders.length > 0) {
      this._selectedVaultProvider = this._vaultProviders[0].alias;
    }
    this._showAddPaymentMethod = true;
    this._errorMessage = "";
    this._statusMessage = "";

    // When a single inline provider (Stripe or Braintree) is configured, jump straight into the card form
    if (
      this._vaultProviders.length === 1 &&
      INLINE_VAULT_PROVIDERS.has(this._vaultProviders[0].alias.trim().toLowerCase())
    ) {
      this._selectedVaultProvider = this._vaultProviders[0].alias;
      void this._startVaultSetup();
    } else {
      void this.updateComplete.then(() => {
        this.renderRoot.querySelector<HTMLElement>(".vault-form select, .vault-form button")?.focus();
      });
    }
  }

  private _buildVaultReturnUrls(providerAlias: string, setAsDefault: boolean): { returnUrl: string; cancelUrl: string } {
    if (typeof window === "undefined" || !window.location?.href) {
      return {
        returnUrl: `/account?tab=payment-methods&merchelloVaultAction=confirm&merchelloVaultProvider=${encodeURIComponent(providerAlias)}&merchelloVaultDefault=${setAsDefault ? "1" : "0"}`,
        cancelUrl: `/account?tab=payment-methods&merchelloVaultAction=cancel&merchelloVaultProvider=${encodeURIComponent(providerAlias)}`,
      };
    }

    const base = new URL(window.location.href);
    const cleanParams = [
      "merchelloVaultAction",
      "merchelloVaultProvider",
      "merchelloVaultDefault",
      "approval_token_id",
      "token",
      "setupSessionId",
      "setup_intent",
      "setup_intent_client_secret",
      "redirect_status",
    ];
    for (const key of cleanParams) {
      base.searchParams.delete(key);
    }

    const ret = new URL(base.toString());
    ret.searchParams.set("tab", "payment-methods");
    ret.searchParams.set("merchelloVaultAction", "confirm");
    ret.searchParams.set("merchelloVaultProvider", providerAlias);
    ret.searchParams.set("merchelloVaultDefault", setAsDefault ? "1" : "0");

    const cancel = new URL(base.toString());
    cancel.searchParams.set("tab", "payment-methods");
    cancel.searchParams.set("merchelloVaultAction", "cancel");
    cancel.searchParams.set("merchelloVaultProvider", providerAlias);

    return { returnUrl: ret.toString(), cancelUrl: cancel.toString() };
  }

  private _writePendingVaultStorage(data: PendingVaultStorage): void {
    try {
      window.sessionStorage?.setItem(VAULT_STORAGE_KEY, JSON.stringify(data));
    } catch {
      // Ignore storage restrictions (e.g. private browsing / sandboxed iframes)
    }
  }

  private _readAndClearPendingVaultStorage(): PendingVaultStorage | null {
    try {
      const raw = window.sessionStorage?.getItem(VAULT_STORAGE_KEY);
      window.sessionStorage?.removeItem(VAULT_STORAGE_KEY);
      if (!raw) return null;
      const parsed = JSON.parse(raw) as Partial<PendingVaultStorage>;
      if (parsed && typeof parsed.providerAlias === "string" && typeof parsed.setupSessionId === "string") {
        return {
          providerAlias: parsed.providerAlias,
          setupSessionId: parsed.setupSessionId,
          providerCustomerId: typeof parsed.providerCustomerId === "string" ? parsed.providerCustomerId : null,
          setAsDefault: Boolean(parsed.setAsDefault),
        };
      }
    } catch {
      // Ignore storage errors
    }
    return null;
  }

  private async _handlePendingVaultReturn(): Promise<void> {
    if (typeof window === "undefined" || !window.location?.search) return;
    let url: URL;
    try {
      url = new URL(window.location.href);
    } catch {
      return;
    }

    const action = url.searchParams.get("merchelloVaultAction")?.trim().toLowerCase();
    if (action !== "confirm" && action !== "cancel") {
      return;
    }

    const stored = this._readAndClearPendingVaultStorage();
    const redirectStatus = url.searchParams.get("redirect_status")?.trim().toLowerCase() || "";
    const providerAlias = url.searchParams.get("merchelloVaultProvider")?.trim() || stored?.providerAlias || "";
    const setupSessionId =
      url.searchParams.get("approval_token_id")?.trim() ||
      url.searchParams.get("token")?.trim() ||
      url.searchParams.get("setup_intent")?.trim() ||
      url.searchParams.get("setupSessionId")?.trim() ||
      stored?.setupSessionId ||
      "";
    const setAsDefault =
      url.searchParams.get("merchelloVaultDefault") === "1" || Boolean(stored?.setAsDefault);

    // Strip transient vault return parameters from the address bar cleanly
    for (const key of [
      "merchelloVaultAction",
      "merchelloVaultProvider",
      "merchelloVaultDefault",
      "approval_token_id",
      "token",
      "setupSessionId",
      "setup_intent",
      "setup_intent_client_secret",
      "redirect_status",
    ]) {
      url.searchParams.delete(key);
    }
    try {
      window.history?.replaceState(window.history.state, "", `${url.pathname}${url.search}${url.hash}`);
    } catch {
      // Ignore history API errors
    }

    this._activeTab = "payment-methods";

    if (action === "cancel" || redirectStatus === "canceled" || redirectStatus === "cancelled") {
      this._statusMessage = this._t("account.paymentMethodSetupCancelled", "Payment method setup was cancelled.");
      return;
    }

    if (redirectStatus === "failed" || redirectStatus === "requires_payment_method") {
      this._errorMessage = this._t(
        "account.paymentMethodSetupFailed",
        "Payment method verification failed. Please try again.",
      );
      return;
    }

    if (!providerAlias || !setupSessionId) {
      this._errorMessage = this._t("account.paymentMethodConfirmError", "Unable to save payment method.");
      return;
    }

    this._busyAction = "vault-confirm-return";
    try {
      await this._confirmVaultSetup({
        providerAlias,
        setupSessionId,
        providerCustomerId: stored?.providerCustomerId ?? null,
        setAsDefault,
      });
    } finally {
      this._busyAction = null;
    }
  }

  private async _startVaultSetup(e?: Event): Promise<void> {
    e?.preventDefault();
    const providerAlias = this._selectedVaultProvider.trim();
    if (!providerAlias || this._busyAction) return;

    this._busyAction = `vault-setup:${providerAlias}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._vaultSdkError = "";
    this._teardownVaultSdk();

    try {
      const { returnUrl, cancelUrl } = this._buildVaultReturnUrls(providerAlias, this._vaultSetAsDefault);
      const res = await fetch(
        this._storefrontApiUrl("/payment-methods/setup"),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            providerAlias,
            returnUrl,
            cancelUrl,
          }),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        errorMessage?: string;
        error?: string;
        setupSessionId?: string | null;
        clientSecret?: string | null;
        redirectUrl?: string | null;
        providerCustomerId?: string | null;
        sdkConfig?: Record<string, unknown> | null;
      };
      if (!res.ok || !data.success || !data.setupSessionId) {
        this._errorMessage =
          data.errorMessage ??
          data.error ??
          this._t("account.paymentMethodSetupError", "Unable to start payment method setup.");
        return;
      }

      const session: PortalVaultSetupSession = {
        providerAlias,
        setupSessionId: data.setupSessionId,
        clientSecret: data.clientSecret ?? null,
        redirectUrl: data.redirectUrl ?? null,
        providerCustomerId: data.providerCustomerId ?? null,
        sdkConfig: data.sdkConfig ?? null,
      };

      // Redirect-based vault flow (e.g. PayPal approval URL)
      if (session.redirectUrl) {
        const safeRedirect = resolveSafeExternalUrl(session.redirectUrl);
        if (!safeRedirect) {
          this._errorMessage = this._t("account.paymentMethodSetupError", "Unable to start payment method setup.");
          return;
        }
        this._writePendingVaultStorage({
          providerAlias: session.providerAlias,
          setupSessionId: session.setupSessionId,
          providerCustomerId: session.providerCustomerId,
          setAsDefault: this._vaultSetAsDefault,
        });
        window.location.assign(safeRedirect);
        return;
      }

      this._vaultSetupSession = session;
      const normalizedAlias = providerAlias.toLowerCase();
      const sdkConfig = session.sdkConfig ?? {};
      const publishableKey = typeof sdkConfig.publishableKey === "string" ? sdkConfig.publishableKey.trim() : "";
      const stripeJsSdkUrl =
        typeof sdkConfig.jsSdkUrl === "string" && sdkConfig.jsSdkUrl.trim()
          ? sdkConfig.jsSdkUrl.trim()
          : STRIPE_JS_URL;
      const clientToken =
        (typeof sdkConfig.clientToken === "string" ? sdkConfig.clientToken.trim() : "") ||
        (normalizedAlias === "braintree" ? (session.clientSecret ?? "").trim() : "");

      if (normalizedAlias === "stripe") {
        if (!publishableKey || !session.clientSecret) {
          this._vaultSdkMode = "error";
          this._vaultSdkError = this._t("account.paymentFormLoadError", "Unable to load payment form.");
          return;
        }
        this._vaultSdkMode = "stripe";
        this._vaultSdkLoading = true;
        await this.updateComplete;
        await this._mountStripeVaultForm(publishableKey, stripeJsSdkUrl);
      } else if (normalizedAlias === "braintree") {
        if (!clientToken) {
          this._vaultSdkMode = "error";
          this._vaultSdkError = this._t("account.paymentFormLoadError", "Unable to load payment form.");
          return;
        }
        this._vaultSdkMode = "braintree";
        this._vaultSdkLoading = true;
        await this.updateComplete;
        await this._mountBraintreeVaultForm(clientToken);
      } else {
        this._vaultSdkMode = "custom";
        dispatchMerchelloEvent(MERCHELLO_EVENTS.VAULT_SETUP_READY, {
          providerAlias: session.providerAlias,
          setupSessionId: session.setupSessionId,
          clientSecret: session.clientSecret,
          providerCustomerId: session.providerCustomerId,
          sdkConfig: session.sdkConfig,
          setAsDefault: this._vaultSetAsDefault,
          confirm: (paymentMethodToken?: string) => this.confirmCustomVaultSetup(paymentMethodToken),
        });
      }
    } catch {
      this._errorMessage = this._t(
        "account.paymentMethodSetupNetworkError",
        "Network error starting payment method setup.",
      );
    } finally {
      this._busyAction = null;
    }
  }

  private _resolveStripeElementStyle(): Record<string, unknown> {
    if (typeof window === "undefined" || typeof window.getComputedStyle !== "function") {
      return {};
    }
    const computed = window.getComputedStyle(this);
    const ink = computed.getPropertyValue("--merchello-ink").trim() || computed.color || "#111827";
    const muted = computed.getPropertyValue("--merchello-muted").trim() || "#6b7280";
    const danger = computed.getPropertyValue("--merchello-danger").trim() || "#b91c1c";
    const fontFamily =
      computed.getPropertyValue("--merchello-font").trim() ||
      computed.fontFamily ||
      "system-ui, -apple-system, sans-serif";
    return {
      base: {
        color: ink,
        fontFamily,
        fontSize: "15px",
        iconColor: muted,
        "::placeholder": {
          color: muted,
        },
      },
      invalid: {
        color: danger,
        iconColor: danger,
      },
    };
  }

  private async _mountStripeVaultForm(publishableKey: string, jsSdkUrl = STRIPE_JS_URL): Promise<void> {
    const mountId = ++this._vaultMountRequestId;
    this._vaultSdkLoading = true;
    this._vaultSdkError = "";
    try {
      const win = window as unknown as VaultWindow;
      if (!win.Stripe) {
        await loadExternalScript(jsSdkUrl, () => Boolean(win.Stripe));
      }
      if (!this.isConnected || mountId !== this._vaultMountRequestId) return;
      if (!win.Stripe) {
        throw new Error("Stripe.js failed to initialize.");
      }
      await this.updateComplete;
      if (!this.isConnected || mountId !== this._vaultMountRequestId) return;

      // Mount Stripe Card Element in Light DOM projected via <slot name="vault-mount"> so
      // stripe.confirmCardSetup(), browser card autofill, and Radar telemetry work reliably.
      const container = this._ensureLightDomVaultMount();
      const stripe = win.Stripe(publishableKey);
      const elements = stripe.elements();
      const card = elements.create("card", {
        style: this._resolveStripeElementStyle(),
      });
      card.mount(container);
      this._stripeClient = stripe;
      this._stripeCardElement = card;
      this._vaultSdkMode = "stripe";
    } catch {
      if (!this.isConnected || mountId !== this._vaultMountRequestId) return;
      this._removeLightDomVaultMount();
      this._vaultSdkError = this._t("account.paymentFormLoadError", "Unable to load payment form.");
      this._vaultSdkMode = "error";
    } finally {
      if (mountId === this._vaultMountRequestId) {
        this._vaultSdkLoading = false;
      }
    }
  }

  private async _mountBraintreeVaultForm(clientToken: string): Promise<void> {
    const mountId = ++this._vaultMountRequestId;
    this._vaultSdkLoading = true;
    this._vaultSdkError = "";
    try {
      const win = window as unknown as VaultWindow;
      if (!win.braintree?.dropin) {
        await loadExternalScript(BRAINTREE_DROPIN_URL, () => Boolean(win.braintree?.dropin));
      }
      if (!this.isConnected || mountId !== this._vaultMountRequestId) return;
      if (!win.braintree?.dropin) {
        throw new Error("Braintree Drop-in failed to initialize.");
      }
      await this.updateComplete;
      if (!this.isConnected || mountId !== this._vaultMountRequestId) return;

      // Mount Braintree Drop-in in Light DOM projected via <slot name="vault-mount"> so
      // Braintree's document.head stylesheet styles the Drop-in UI cleanly.
      const container = this._ensureLightDomVaultMount();
      const dropin = await win.braintree.dropin.create({
        authorization: clientToken,
        container,
      });
      if (!this.isConnected || mountId !== this._vaultMountRequestId) {
        void dropin.teardown?.().catch(() => {});
        return;
      }
      this._braintreeDropin = dropin;
      this._vaultSdkMode = "braintree";
    } catch {
      if (!this.isConnected || mountId !== this._vaultMountRequestId) return;
      this._removeLightDomVaultMount();
      this._vaultSdkError = this._t("account.paymentFormLoadError", "Unable to load payment form.");
      this._vaultSdkMode = "error";
    } finally {
      if (mountId === this._vaultMountRequestId) {
        this._vaultSdkLoading = false;
      }
    }
  }

  private async _retryVaultSdkMount(): Promise<void> {
    const session = this._vaultSetupSession;
    if (!session || this._vaultSdkLoading || this._busyAction) return;
    const alias = session.providerAlias.toLowerCase();
    const sdkConfig = session.sdkConfig ?? {};
    this._errorMessage = "";
    this._vaultSdkError = "";
    if (alias === "stripe") {
      const publishableKey = typeof sdkConfig.publishableKey === "string" ? sdkConfig.publishableKey.trim() : "";
      const jsSdkUrl =
        typeof sdkConfig.jsSdkUrl === "string" && sdkConfig.jsSdkUrl.trim()
          ? sdkConfig.jsSdkUrl.trim()
          : STRIPE_JS_URL;
      if (publishableKey && session.clientSecret) {
        this._vaultSdkMode = "stripe";
        await this.updateComplete;
        await this._mountStripeVaultForm(publishableKey, jsSdkUrl);
        return;
      }
    } else if (alias === "braintree") {
      const clientToken =
        (typeof sdkConfig.clientToken === "string" ? sdkConfig.clientToken.trim() : "") ||
        (session.clientSecret ?? "").trim();
      if (clientToken) {
        this._vaultSdkMode = "braintree";
        await this.updateComplete;
        await this._mountBraintreeVaultForm(clientToken);
        return;
      }
    }
    await this._startVaultSetup();
  }

  /**
   * Programmatic hook for custom third-party vault providers listening to
   * <c>merchello:vault-setup-ready</c> so shoppers are never exposed to raw token inputs.
   */
  public async confirmCustomVaultSetup(paymentMethodToken?: string): Promise<boolean> {
    const session = this._vaultSetupSession;
    if (!session || this._busyAction) return false;
    this._busyAction = `vault-confirm:${session.providerAlias}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      return await this._confirmVaultSetup({
        providerAlias: session.providerAlias,
        setupSessionId: session.setupSessionId,
        paymentMethodToken: paymentMethodToken?.trim() || undefined,
        providerCustomerId: session.providerCustomerId,
        setAsDefault: this._vaultSetAsDefault,
      });
    } finally {
      this._busyAction = null;
    }
  }

  private async _submitVaultConfirm(e: Event): Promise<void> {
    e.preventDefault();
    const session = this._vaultSetupSession;
    if (!session || this._busyAction || this._vaultSdkMode === "error") return;

    this._busyAction = `vault-confirm:${session.providerAlias}`;
    this._statusMessage = "";
    this._errorMessage = "";

    try {
      let paymentMethodToken: string | undefined;
      let setupSessionId = session.setupSessionId;

      if (this._vaultSdkMode === "stripe" && this._stripeClient && this._stripeCardElement && session.clientSecret) {
        const result = await this._stripeClient.confirmCardSetup(session.clientSecret, {
          payment_method: {
            card: this._stripeCardElement,
            billing_details: {
              email: this._profile?.email || undefined,
              name: [this._profile?.firstName, this._profile?.lastName].filter(Boolean).join(" ") || undefined,
            },
          },
        });
        if (result.error) {
          this._errorMessage =
            result.error.message ?? this._t("account.paymentMethodConfirmError", "Unable to save payment method.");
          return;
        }
        if (result.setupIntent?.id) {
          setupSessionId = result.setupIntent.id;
        }
      } else if (this._vaultSdkMode === "braintree" && this._braintreeDropin) {
        const payload = await this._braintreeDropin.requestPaymentMethod();
        paymentMethodToken = payload.nonce;
      }

      await this._confirmVaultSetup({
        providerAlias: session.providerAlias,
        setupSessionId,
        paymentMethodToken,
        providerCustomerId: session.providerCustomerId,
        setAsDefault: this._vaultSetAsDefault,
      });
    } catch (err) {
      this._errorMessage =
        err instanceof Error && err.message
          ? err.message
          : this._t("account.paymentMethodConfirmError", "Unable to save payment method.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _confirmVaultSetup(params: {
    providerAlias: string;
    setupSessionId: string;
    paymentMethodToken?: string;
    providerCustomerId?: string | null;
    setAsDefault: boolean;
  }): Promise<boolean> {
    try {
      const res = await fetch(
        this._storefrontApiUrl("/payment-methods/confirm"),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            providerAlias: params.providerAlias,
            setupSessionId: params.setupSessionId,
            paymentMethodToken: params.paymentMethodToken,
            providerCustomerId: params.providerCustomerId ?? undefined,
            setAsDefault: params.setAsDefault,
          }),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return false;
      }
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        error?: string;
        message?: string;
      };
      if (!res.ok || !data.success) {
        this._errorMessage =
          data.error ?? data.message ?? this._t("account.paymentMethodConfirmError", "Unable to save payment method.");
        return false;
      }

      this._closeAddPaymentMethod();
      this._statusMessage = this._t("account.paymentMethodSaved", "Payment method saved.");
      await this._loadPaymentMethods();
      return true;
    } catch {
      this._errorMessage = this._t(
        "account.paymentMethodConfirmNetworkError",
        "Network error saving payment method.",
      );
      return false;
    }
  }

  private async _setDefaultPaymentMethod(id: string): Promise<void> {
    if (!id || this._busyAction) return;
    this._busyAction = `default-payment-method:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._confirmDeletePaymentMethodId = null;
    try {
      const res = await fetch(
        this._storefrontApiUrl(`/payment-methods/${encodeURIComponent(id)}/set-default`),
        this._buildRequestInit({ method: "POST" }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ??
          errData.message ??
          this._t("account.defaultPaymentMethodError", "Unable to set default payment method.");
        return;
      }
      this._statusMessage = this._t("account.defaultPaymentMethodUpdated", "Default payment method updated.");
      await this._loadPaymentMethods();
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t(
        "account.defaultPaymentMethodNetworkError",
        "Network error updating default payment method.",
      );
    } finally {
      this._busyAction = null;
    }
  }

  private async _deletePaymentMethod(id: string): Promise<void> {
    if (!id || this._busyAction) return;
    this._busyAction = `delete-payment-method:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._storefrontApiUrl(`/payment-methods/${encodeURIComponent(id)}`),
        this._buildRequestInit({ method: "DELETE" }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ??
          errData.message ??
          this._t("account.paymentMethodDeleteError", "Unable to remove payment method.");
        return;
      }
      this._confirmDeletePaymentMethodId = null;
      this._statusMessage = this._t("account.paymentMethodDeleted", "Payment method removed.");
      await this._loadPaymentMethods();
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t(
        "account.paymentMethodDeleteNetworkError",
        "Network error removing payment method.",
      );
    } finally {
      this._busyAction = null;
    }
  }

  private async _loadSubscriptions(signal?: AbortSignal, requestId?: number): Promise<void> {
    try {
      const res = await fetch(
        this._url("/subscriptions"),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        this._setTabError("subscriptions", this._t("account.loadSectionError", "Unable to load this section right now."));
        return;
      }
      this._clearTabError("subscriptions");
      const data = (await res.json()) as PortalSubscription[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._subscriptions = data;
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      this._setTabError("subscriptions", this._t("account.loadSectionError", "Unable to load this section right now."));
    }
  }

  private _formatSubscriptionCadence(interval: number | string, count: number): string {
    const effectiveCount = Math.max(1, count || 1);
    const raw = String(interval ?? "Monthly").trim().toLowerCase();
    const unit =
      raw === "1" || raw === "daily"
        ? "daily"
        : raw === "7" || raw === "weekly"
          ? "weekly"
          : raw === "365" || raw === "yearly"
            ? "yearly"
            : "monthly";
    if (effectiveCount <= 1) {
      if (unit === "daily") return this._t("checkout.cadenceDaily", "Daily");
      if (unit === "weekly") return this._t("checkout.cadenceWeekly", "Weekly");
      if (unit === "yearly") return this._t("checkout.cadenceYearly", "Yearly");
      return this._t("checkout.cadenceMonthly", "Monthly");
    }
    if (unit === "daily") return this._t("checkout.cadenceEveryDays", "Every {0} days", effectiveCount);
    if (unit === "weekly") return this._t("checkout.cadenceEveryWeeks", "Every {0} weeks", effectiveCount);
    if (unit === "yearly") return this._t("checkout.cadenceEveryYears", "Every {0} years", effectiveCount);
    return this._t("checkout.cadenceEveryMonths", "Every {0} months", effectiveCount);
  }

  private async _toggleSubscriptionDetail(id: string): Promise<void> {
    if (this._expandedSubscriptionId === id) {
      this._expandedSubscriptionId = null;
      return;
    }
    this._expandedSubscriptionId = id;
    if (this._subscriptionDetails[id]) {
      return;
    }
    this._loadingSubscriptionDetailId = id;
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}`),
        this._buildRequestInit({}),
      );
      if (this._handleUnauthorized(res)) return;
      if (res.ok) {
        const detail = (await res.json()) as PortalSubscriptionDetail;
        this._subscriptionDetails = { ...this._subscriptionDetails, [id]: detail };
      }
    } catch {
      // Non-fatal: keep card usable even if invoice history fails to load
    } finally {
      if (this._loadingSubscriptionDetailId === id) {
        this._loadingSubscriptionDetailId = null;
      }
    }
  }

  private async _subscriptionAction(
    id: string,
    action: "pause" | "resume" | "cancel",
    cancelAtPeriodEnd = true,
  ): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = `subscription:${action}:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    if (action !== "cancel") {
      this._confirmCancelSubscriptionId = null;
    this._confirmSkipSubscriptionId = null;
    this._editingSubQtyId = null;
    this._editingSubAddressId = null;
    this._editingSubPaymentId = null;
    }
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}/${action}`),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: action === "cancel" ? JSON.stringify({ cancelAtPeriodEnd }) : "{}",
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ?? errData.message ?? this._t("account.subscriptionActionError", "Unable to update subscription.");
        return;
      }
      if (action === "cancel") {
        this._confirmCancelSubscriptionId = null;
    this._confirmSkipSubscriptionId = null;
    this._editingSubQtyId = null;
    this._editingSubAddressId = null;
    this._editingSubPaymentId = null;
      }
      this._statusMessage =
        action === "pause"
          ? this._t("account.subscriptionPaused", "Subscription paused.")
          : action === "resume"
            ? this._t("account.subscriptionResumed", "Subscription resumed.")
            : cancelAtPeriodEnd
              ? this._t("account.subscriptionCancelScheduled", "Subscription scheduled to cancel at end of billing period.")
              : this._t("account.subscriptionCancelledImmediate", "Subscription cancelled.");
      const nextDetails = { ...this._subscriptionDetails };
      delete nextDetails[id];
      this._subscriptionDetails = nextDetails;
      await this._loadSubscriptions();
      if (this._expandedSubscriptionId === id) {
        this._expandedSubscriptionId = null;
        await this._toggleSubscriptionDetail(id);
      }
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t("account.subscriptionActionNetworkError", "Network error updating subscription.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _openBillingPortal(id: string): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = `billing-portal:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}/portal`),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ returnUrl: window.location.href }),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        this._errorMessage = this._t(
          "account.billingPortalUnavailable",
          "Billing portal is not available for this payment provider.",
        );
        return;
      }
      const data = (await res.json().catch(() => ({}))) as { url?: string; portalUrl?: string };
      const safePortalUrl = getSafeTrackingUrl(data.url ?? data.portalUrl);
      if (!safePortalUrl) {
        this._errorMessage = this._t("account.billingPortalLinkUnavailable", "Billing portal link is unavailable.");
        return;
      }
      window.location.assign(safePortalUrl);
    } catch {
      this._errorMessage = this._t("account.billingPortalNetworkError", "Network error opening billing portal.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _skipSubscriptionNextDelivery(id: string): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = `subscription:skip:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._subInlineError = "";
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}/skip`),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: "{}",
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._subInlineError =
          errData.error ?? errData.message ?? this._t("account.subscriptionSkipError", "Unable to skip next delivery.");
        return;
      }
      this._confirmSkipSubscriptionId = null;
      this._subInlineError = "";
      this._statusMessage = this._t("account.subscriptionSkipped", "Your next delivery has been skipped.");
      await this._refreshSubscriptionAfterMutation(id);
    } catch {
      this._subInlineError = this._t("account.subscriptionActionNetworkError", "Network error updating subscription.");
    } finally {
      this._busyAction = null;
    }
  }

  private _getEditedSubQuantity(): number {
    return Math.max(1, Math.floor(Number(this._editingSubQtyValue) || 1));
  }

  private _getSubQuantityPriceChange(): typeof this._subQuantityPriceChange {
    return this._subQuantityPriceChange?.quantity === this._getEditedSubQuantity() ? this._subQuantityPriceChange : null;
  }

  private async _saveSubscriptionQuantity(sub: PortalSubscription): Promise<void> {
    if (this._busyAction) return;
    const { id } = sub;
    const qty = this._getEditedSubQuantity();
    // Sending the total of today makes the server answer with the total of a higher quantity, and change nothing yet.
    const knownRenewalTotal = qty > (sub.quantity || 1) ? (sub.renewalTotal ?? 0) : undefined;
    const confirmedRenewalTotal = this._getSubQuantityPriceChange()?.total ?? knownRenewalTotal;
    this._busyAction = `subscription:qty:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._subInlineError = "";
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}/quantity`),
        this._buildRequestInit({
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ quantity: qty, confirmedRenewalTotal }),
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as PortalRenewalPriceChange;
        const question = readRenewalPriceQuestion(res.status, errData);
        if (question) {
          this._subQuantityPriceChange = { ...question, quantity: qty };
          return;
        }
        this._subInlineError =
          errData.error ?? errData.message ?? this._t("account.subscriptionQtyError", "Unable to update quantity.");
        return;
      }
      this._editingSubQtyId = null;
      this._subInlineError = "";
      this._subQuantityPriceChange = null;
      const updated = (await res.json().catch(() => null)) as PortalSubscriptionDetail | null;
      this._statusMessage =
        this._describePendingRenewal(updated) ?? this._t("account.subscriptionQtyUpdated", "Subscription quantity updated.");
      await this._refreshSubscriptionAfterMutation(id);
    } catch {
      this._subInlineError = this._t("account.subscriptionActionNetworkError", "Network error updating subscription.");
    } finally {
      this._busyAction = null;
    }
  }

  /** A change that waits for the customer's approval at the payment provider has not changed anything yet. */
  private _describePendingRenewal(sub: PortalSubscription | null): string | null {
    return sub?.pendingRenewalTotal != null
      ? this._t(
          "account.pendingRenewalTotal",
          "Your change to {0} per renewal starts once you approve it with your payment provider. Until then nothing changes.",
          formatMoney(sub.pendingRenewalTotal, sub.currencyCode, this._resolveCulture() || undefined),
        )
      : null;
  }

  private _closeSubscriptionInlinePanels(): void {
    this._editingSubQtyId = null;
    this._editingSubAddressId = null;
    this._editingSubPaymentId = null;
    this._confirmSkipSubscriptionId = null;
    this._confirmCancelSubscriptionId = null;
    this._subInlineError = "";
    this._subAddressPriceChange = null;
    this._subQuantityPriceChange = null;
    this._subRegions = [];
    this._loadingSubRegions = false;
  }

  /** Any edit replaces the address object, so the customer is asked again. */
  private _getSubAddressPriceChange(): typeof this._subAddressPriceChange {
    return this._subAddressPriceChange?.address === this._editingSubAddress ? this._subAddressPriceChange : null;
  }

  private async _saveSubscriptionShippingAddress(id: string): Promise<void> {
    if (this._busyAction) return;
    const addr = this._editingSubAddress;
    const postalOptional = isPostalCodeOptional(addr.countryCode);
    if (
      !addr.addressOne?.trim() ||
      !addr.townCity?.trim() ||
      (!postalOptional && !addr.postalCode?.trim()) ||
      !addr.countryCode?.trim()
    ) {
      this._subInlineError = postalOptional
        ? this._t(
            "account.subscriptionAddressRequiredNoPostal",
            "Street address, city, and country are required.",
          )
        : this._t(
            "account.subscriptionAddressRequired",
            "Street address, city, postcode, and country are required.",
          );
      return;
    }
    const confirmedRenewalTotal = this._getSubAddressPriceChange()?.total;
    this._busyAction = `subscription:addr:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._subInlineError = "";
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}/shipping-address`),
        this._buildRequestInit({
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ shippingAddress: addr, confirmedRenewalTotal }),
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as PortalRenewalPriceChange;
        const question = readRenewalPriceQuestion(res.status, errData);
        if (question) {
          this._subAddressPriceChange = { ...question, address: addr };
          return;
        }
        this._subInlineError =
          errData.error ?? errData.message ?? this._t("account.subscriptionAddressError", "Unable to update shipping address.");
        return;
      }
      this._editingSubAddressId = null;
      this._subInlineError = "";
      this._subAddressPriceChange = null;
      const updated = (await res.json().catch(() => null)) as PortalSubscriptionDetail | null;
      this._statusMessage =
        this._describePendingRenewal(updated) ??
        this._t("account.subscriptionAddressUpdated", "Renewal shipping address updated for future deliveries.");
      await this._refreshSubscriptionAfterMutation(id);
    } catch {
      this._subInlineError = this._t("account.subscriptionActionNetworkError", "Network error updating subscription.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _saveSubscriptionPaymentMethod(id: string): Promise<void> {
    if (this._busyAction || !this._editingSubPaymentMethodId) return;
    this._busyAction = `subscription:pm:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._subInlineError = "";
    try {
      const res = await fetch(
        this._url(`/subscriptions/${encodeURIComponent(id)}/payment-method`),
        this._buildRequestInit({
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ savedPaymentMethodId: this._editingSubPaymentMethodId }),
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._subInlineError =
          errData.error ?? errData.message ?? this._t("account.subscriptionPaymentMethodError", "Unable to update payment method.");
        return;
      }
      this._editingSubPaymentId = null;
      this._subInlineError = "";
      this._statusMessage = this._t("account.subscriptionPaymentMethodUpdated", "Subscription payment method updated.");
      await this._refreshSubscriptionAfterMutation(id);
    } catch {
      this._subInlineError = this._t("account.subscriptionActionNetworkError", "Network error updating subscription.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _refreshSubscriptionAfterMutation(id: string): Promise<void> {
    const nextDetails = { ...this._subscriptionDetails };
    delete nextDetails[id];
    this._subscriptionDetails = nextDetails;
    await this._loadSubscriptions();
    if (this._expandedSubscriptionId === id) {
      this._expandedSubscriptionId = null;
      await this._toggleSubscriptionDetail(id);
    }
  }

  private async _sendConfirmEmail(): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = "confirm-email";
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(this._url("/confirm-email"), this._buildRequestInit({ method: "POST" }));
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        this._errorMessage = this._t("account.confirmEmailError", "We could not send the email right now. Please try again later.");
        return;
      }
      const data = (await res.json().catch(() => ({}))) as { isEmailSent?: boolean };
      this._isConfirmEmailSent = true;
      this._statusMessage =
        data.isEmailSent === false
          ? this._t("account.confirmEmailContactShop", "Please contact us to confirm your email address.")
          : this._t(
              "account.confirmEmailSent",
              "Check your inbox. The link in our email confirms your address and lets you choose a new password.",
            );
    } catch {
      this._errorMessage = this._t("account.confirmEmailError", "We could not send the email right now. Please try again later.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _handleSignOut(): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = "sign-out";
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url("/sign-out"),
        this._buildRequestInit({ method: "POST" }),
      );
      if (res.status !== 401 && !res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ?? errData.message ?? this._t("account.signOutError", "Unable to sign out right now.");
        return;
      }

      this._clearAuthenticatedState(true);
      this._statusMessage = this._t("account.signedOut", "You have been signed out.");
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "account-portal",
        action: "sign-out",
      });
      dispatchMerchelloEvent(MERCHELLO_EVENTS.SIGNED_OUT, {
        source: "account-portal",
      });

      const safeLogoutUrl = resolveSafeSameOriginUrl(this.logoutRedirectUrl);
      if (safeLogoutUrl) {
        window.location.assign(safeLogoutUrl);
      }
    } catch {
      this._errorMessage = this._t("account.signOutNetworkError", "Network error signing out.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _changePassword(e: Event): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    this._statusMessage = "";
    this._errorMessage = "";
    this._passwordError = "";
    this._passwordStatus = "";
    this._passwordErrors = [];

    if (!this._currentPassword || !this._newPassword) {
      this._passwordError = this._t(
        "account.passwordRequiredError",
        "Please enter your current password and a new password.",
      );
      return;
    }

    if (this._newPassword !== this._confirmNewPassword) {
      this._passwordError = this._t(
        "account.passwordsDoNotMatch",
        "New password and confirmation do not match.",
      );
      return;
    }

    this._busyAction = "change-password";
    try {
      const res = await fetch(
        this._url("/change-password"),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            currentPassword: this._currentPassword,
            newPassword: this._newPassword,
            confirmPassword: this._confirmNewPassword,
          }),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        errorMessage?: string;
        error?: string;
        validationErrors?: string[];
      };
      if (!res.ok || !data.success) {
        this._passwordErrors = Array.isArray(data.validationErrors)
          ? data.validationErrors.filter((m): m is string => typeof m === "string" && m.trim().length > 0)
          : [];
        this._passwordError =
          data.errorMessage ??
          data.error ??
          this._t("account.passwordUpdateError", "Unable to update password.");
        return;
      }

      this._clearPasswordFields();
      this._passwordStatus = this._t("account.passwordUpdated", "Password updated successfully.");
    } catch {
      this._passwordError = this._t("account.passwordUpdateNetworkError", "Network error updating password.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _saveProfile(e: Event): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    this._busyAction = "save-profile";
    this._statusMessage = "";
    this._errorMessage = "";
    this._passwordError = "";
    this._passwordStatus = "";
    this._passwordErrors = [];
    try {
      const payload: { firstName: string; lastName: string; acceptsMarketing?: boolean } = {
        firstName: this._firstName.trim(),
        lastName: this._lastName.trim(),
      };
      if (this._acceptsMarketing !== this._initialAcceptsMarketing) {
        payload.acceptsMarketing = this._acceptsMarketing;
      }
      const res = await fetch(
        this._url("/profile"),
        this._buildRequestInit({
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(payload),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage = errData.error ?? errData.message ?? this._t("account.profileUpdateError", "Unable to update profile.");
        return;
      }
      this._profile = (await res.json()) as PortalProfile;
      this._acceptsMarketing = this._profile.acceptsMarketing;
      this._initialAcceptsMarketing = this._profile.acceptsMarketing;
      const isPendingMarketingConfirmation =
        this._profile.marketingOptInLevel === 30 ||
        this._profile.marketingOptInLevel === "PendingConfirmation";
      this._statusMessage = isPendingMarketingConfirmation
        ? this._t(
            "account.marketingConfirmationPending",
            "Profile updated. Please check your email to confirm your marketing subscription.",
          )
        : this._t("account.profileUpdated", "Profile updated.");
    } catch {
      this._errorMessage = this._t("account.profileUpdateNetworkError", "Network error updating profile.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _resendMarketingConfirmation(): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = "resend-marketing-confirmation";
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url("/profile/resend-marketing-confirmation"),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({}),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ??
          errData.message ??
          this._t("account.confirmationEmailResendError", "Unable to resend confirmation email.");
        return;
      }
      this._profile = (await res.json()) as PortalProfile;
      this._acceptsMarketing = this._profile.acceptsMarketing;
      this._initialAcceptsMarketing = this._profile.acceptsMarketing;
      this._statusMessage = this._t(
        "account.confirmationEmailResent",
        "Confirmation email sent. Please check your inbox.",
      );
    } catch {
      this._errorMessage = this._t("account.confirmationEmailResendError", "Unable to resend confirmation email.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _cancelPendingMarketingOptIn(): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = "cancel-pending-marketing";
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url("/profile"),
        this._buildRequestInit({
          method: "PUT",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            firstName: this._firstName.trim(),
            lastName: this._lastName.trim(),
            acceptsMarketing: false,
            cancelPendingMarketingConfirmation: true,
          }),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage = errData.error ?? errData.message ?? this._t("account.profileUpdateError", "Unable to update profile.");
        return;
      }
      this._profile = (await res.json()) as PortalProfile;
      this._acceptsMarketing = this._profile.acceptsMarketing;
      this._initialAcceptsMarketing = this._profile.acceptsMarketing;
      this._statusMessage = this._t(
        "account.pendingOptInCancelled",
        "Pending marketing subscription cancelled.",
      );
    } catch {
      this._errorMessage = this._t("account.profileUpdateNetworkError", "Network error updating profile.");
    } finally {
      this._busyAction = null;
    }
  }

  private _focusAddressForm(): void {
    void this.updateComplete.then(() => {
      const form = this.renderRoot.querySelector<HTMLElement>("form.address-form");
      form?.scrollIntoView?.({ behavior: "smooth", block: "nearest" });
      form?.querySelector<HTMLElement>('input[name="label"], input[name="name"]')?.focus();
    });
  }

  private async _openNewAddressForm(): Promise<void> {
    this._confirmDeleteAddressId = null;
    this._errorMessage = "";
    this._statusMessage = "";
    if (!this._defaultStoreCountryFetched && this._addresses.length === 0) {
      await this._ensureDefaultStoreCountryLoaded();
    }
    this._resetAddressForm();
    this._showAddAddress = true;
    void this._ensureCountriesLoaded();
    void this._loadRegionsForCountry(this._addrCountry);
    this._focusAddressForm();
  }

  private _startEditAddress(addr: PortalAddress): void {
    this._confirmDeleteAddressId = null;
    this._errorMessage = "";
    this._statusMessage = "";
    this._editingAddressId = addr.id;
    this._addrLabel = addr.label ?? "";
    const normalizedType = normalizeAddressType(addr.addressType);
    this._addrType = normalizedType;
    this._initialAddrType = normalizedType;
    this._addrName = addr.name ?? "";
    this._addrCompany = addr.company ?? "";
    this._addrLine1 = addr.addressOne ?? "";
    this._addrLine2 = addr.addressTwo ?? "";
    this._addrCity = addr.townCity ?? "";
    this._addrCountyState = addr.countyState ?? "";
    this._addrRegionCode = addr.regionCode ?? "";
    this._addrPostal = addr.postalCode ?? "";
    this._addrCountry = (addr.countryCode ?? this._resolveDefaultAddressCountry()).trim().toUpperCase() || "US";
    this._addrCountryName = addr.country ?? this._addrCountry;
    this._addrPhone = addr.phone ?? "";
    this._addrDefault = addr.isDefault;
    this._showAddAddress = true;
    void this._ensureCountriesLoaded();
    void this._loadRegionsForCountry(this._addrCountry);
    this._focusAddressForm();
  }

  private _resetAddressForm(): void {
    const defaultCountry = this._resolveDefaultAddressCountry();
    const matchedCountry = this._countries.find((c) => c.code === defaultCountry);
    this._editingAddressId = null;
    this._addrLabel = "";
    this._addrType = 3;
    this._initialAddrType = 3;
    this._addrName = "";
    this._addrCompany = "";
    this._addrLine1 = "";
    this._addrLine2 = "";
    this._addrCity = "";
    this._addrCountyState = "";
    this._addrRegionCode = "";
    this._addrPostal = "";
    this._addrCountry = defaultCountry;
    this._addrCountryName = matchedCountry?.name ?? (defaultCountry === "US" ? "United States" : defaultCountry);
    this._addrPhone = "";
    this._addrDefault = true;
    this._regions = [];
    this._loadingRegions = false;
  }

  private async _saveAddress(e: Event): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    const isEdit = Boolean(this._editingAddressId);
    this._busyAction = isEdit ? `save-address:${this._editingAddressId}` : "save-address";
    this._statusMessage = "";
    this._errorMessage = "";
    const countryCode = this._addrCountry.trim().toUpperCase() || this._resolveDefaultAddressCountry();
    const matchedCountry = this._countries.find((c) => c.code === countryCode);
    const country = matchedCountry?.name || this._addrCountryName.trim() || countryCode;
    const regionCode = this._addrRegionCode.trim().toUpperCase();
    const matchedRegion = regionCode ? this._regions.find((r) => r.regionCode === regionCode) : undefined;
    const countyState = matchedRegion?.name || this._addrCountyState.trim();

    const basePayload: Record<string, unknown> = {
      label: this._addrLabel.trim(),
      isDefault: this._addrDefault,
      name: this._addrName.trim(),
      company: this._addrCompany.trim(),
      addressOne: this._addrLine1.trim(),
      addressTwo: this._addrLine2.trim(),
      townCity: this._addrCity.trim(),
      countyState,
      regionCode,
      postalCode: this._addrPostal.trim(),
      country,
      countryCode,
      phone: this._addrPhone.trim(),
    };
    // Omit untouched addressType on edit so server partial-update preserves existing Billing/Shipping/Both type;
    // include it when the user explicitly changed it on edit or when creating a new address.
    const payload = isEdit
      ? this._addrType !== this._initialAddrType
        ? { ...basePayload, addressType: this._addrType }
        : basePayload
      : { ...basePayload, addressType: this._addrType };
    try {
      const res = await fetch(
        isEdit ? this._url(`/addresses/${encodeURIComponent(this._editingAddressId!)}`) : this._url("/addresses"),
        this._buildRequestInit({
          method: isEdit ? "PUT" : "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify(payload),
        }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ??
          errData.message ??
          (isEdit
            ? this._t("account.addressUpdateError", "Unable to update address.")
            : this._t("account.addressSaveError", "Unable to save address."));
        return;
      }
      this._showAddAddress = false;
      this._resetAddressForm();
      this._statusMessage = isEdit
        ? this._t("account.addressUpdated", "Address updated.")
        : this._t("account.addressSaved", "Address saved.");
      await this._loadAddresses();
    } catch {
      this._statusMessage = "";
      this._errorMessage = isEdit
        ? this._t("account.addressUpdateNetworkError", "Network error updating address.")
        : this._t("account.addressSaveNetworkError", "Network error saving address.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _deleteAddress(id: string): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = `delete-address:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/addresses/${encodeURIComponent(id)}`),
        this._buildRequestInit({ method: "DELETE" }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        this._errorMessage = this._t("account.addressDeleteError", "Unable to delete address.");
        return;
      }
      this._confirmDeleteAddressId = null;
      if (this._editingAddressId === id) {
        this._showAddAddress = false;
        this._resetAddressForm();
      }
      this._statusMessage = this._t("account.addressDeleted", "Address deleted.");
      await this._loadAddresses();
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t("account.addressDeleteNetworkError", "Network error deleting address.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _setDefaultAddress(id: string): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = `default-address:${id}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/addresses/${encodeURIComponent(id)}/set-default`),
        this._buildRequestInit({ method: "POST" }),
      );
      if (this._handleUnauthorized(res)) {
        return;
      }
      if (!res.ok) {
        this._errorMessage = this._t("account.defaultAddressError", "Unable to set default address.");
        return;
      }
      this._statusMessage = this._t("account.defaultAddressUpdated", "Default address updated.");
      await this._loadAddresses();
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t("account.defaultAddressNetworkError", "Network error updating default address.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _loadReturns(
    signal?: AbortSignal,
    requestId?: number,
    page = 1,
    append = false,
  ): Promise<void> {
    const pageSize = 20;
    try {
      const res = await fetch(
        this._url(`/returns?page=${page}&pageSize=${pageSize}`),
        this._buildRequestInit(signal ? { signal } : {}),
      );
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        if (append) {
          this._errorMessage = this._t("account.loadSectionError", "Unable to load this section right now.");
        } else {
          this._setTabError("returns", this._t("account.loadSectionError", "Unable to load this section right now."));
        }
        return;
      }
      this._clearTabError("returns");
      const data = (await res.json()) as
        | { items?: PortalReturn[]; totalCount?: number; totalItems?: number; hasMore?: boolean; hasNextPage?: boolean }
        | PortalReturn[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;

      const items = Array.isArray(data) ? data : (data.items ?? []);
      const nextReturns = append
        ? [...this._returns, ...items.filter((item) => !this._returns.some((existing) => existing.id === item.id))]
        : items;
      this._returns = nextReturns;
      this._returnsPage = page;

      const totalHeader = res.headers?.get?.("X-Total-Count");
      const hasMoreHeader = res.headers?.get?.("X-Has-More");
      const parsedTotalHeader = totalHeader ? Number.parseInt(totalHeader, 10) : Number.NaN;
      const bodyTotal = !Array.isArray(data) ? (data.totalCount ?? data.totalItems) : undefined;

      if (Number.isFinite(parsedTotalHeader)) {
        this._totalReturns = parsedTotalHeader;
      } else if (typeof bodyTotal === "number" && Number.isFinite(bodyTotal)) {
        this._totalReturns = bodyTotal;
      } else {
        this._totalReturns = nextReturns.length;
      }

      if (hasMoreHeader !== null && hasMoreHeader !== undefined) {
        this._hasMoreReturns = hasMoreHeader.toLowerCase() === "true";
      } else if (!Array.isArray(data) && (data.hasMore !== undefined || data.hasNextPage !== undefined)) {
        this._hasMoreReturns = Boolean(data.hasMore ?? data.hasNextPage);
      } else if (this._totalReturns > nextReturns.length) {
        this._hasMoreReturns = true;
      } else {
        this._hasMoreReturns = items.length >= pageSize;
      }
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") return;
      if (requestId !== undefined && requestId !== this._refreshRequestId) return;
      if (append) {
        this._errorMessage = this._t("account.loadSectionError", "Unable to load this section right now.");
      } else {
        this._setTabError("returns", this._t("account.loadSectionError", "Unable to load this section right now."));
      }
    }
  }

  private async _loadMoreReturns(): Promise<void> {
    if (this._loadingMoreReturns || this._busyAction || !this._hasMoreReturns) {
      return;
    }
    const requestId = this._refreshRequestId;
    this._loadingMoreReturns = true;
    this._errorMessage = "";
    try {
      await this._loadReturns(undefined, requestId, this._returnsPage + 1, true);
    } finally {
      if (requestId === this._refreshRequestId) {
        this._loadingMoreReturns = false;
      }
    }
  }

  private async _openReturnRequestForm(invoiceId: string): Promise<void> {
    if (!invoiceId || this._busyAction) return;
    this._busyAction = `return-eligibility:${invoiceId}`;
    this._statusMessage = "";
    this._errorMessage = "";
    this._returnFormError = "";
    try {
      const [eligRes, reasonsRes] = await Promise.all([
        fetch(this._url(`/orders/${encodeURIComponent(invoiceId)}/return-eligibility`), this._buildRequestInit()),
        fetch(this._url("/return-reasons"), this._buildRequestInit()),
      ]);
      if (this._handleUnauthorized(eligRes) || this._handleUnauthorized(reasonsRes)) return;
      if (!eligRes.ok) {
        this._errorMessage = this._t("account.returnEligibilityError", "Unable to check return eligibility for this order.");
        return;
      }
      const eligibility = (await eligRes.json()) as PortalReturnEligibility;
      const reasons = reasonsRes.ok ? ((await reasonsRes.json()) as PortalReturnReason[]) : [];
      this._returnEligibility = eligibility;
      this._returnReasons = reasons;
      const allowedTypes = this._getAllowedReturnTypes(eligibility);
      this._returnType = allowedTypes[0] ?? 1;
      this._returnCustomerNotes = "";
      const defaultReasonId = reasons[0]?.id ?? "";
      const selections: Record<string, PortalReturnSelection> = {};
      for (const item of eligibility.lineItems) {
        const initialQty = Math.max(1, Math.min(1, item.quantityReturnable));
        selections[item.lineItemId] = {
          selected: false,
          quantity: initialQty,
          quantityInput: String(initialQty),
          reasonId: defaultReasonId,
          comments: "",
        };
      }
      this._returnSelections = selections;
      this._showReturnForm = true;
      await this.updateComplete;
      const panel = this.renderRoot.querySelector<HTMLElement>(".return-request-card");
      panel?.scrollIntoView?.({ behavior: "smooth", block: "nearest" });
      const heading = panel?.querySelector<HTMLElement>("h4");
      heading?.focus?.();
    } catch {
      this._errorMessage = this._t("account.returnEligibilityNetworkError", "Network error loading return options.");
    } finally {
      this._busyAction = null;
    }
  }

  private _updateReturnSelection(lineItemId: string, patch: Partial<PortalReturnSelection>): void {
    const existing = this._returnSelections[lineItemId];
    if (!existing) return;
    this._returnSelections = {
      ...this._returnSelections,
      [lineItemId]: { ...existing, ...patch },
    };
    this._returnFormError = "";
  }

  private async _submitReturnRequest(e: Event, invoiceId: string): Promise<void> {
    e.preventDefault();
    if (this._busyAction || !this._returnEligibility) return;

    this._statusMessage = "";
    this._errorMessage = "";
    this._returnFormError = "";

    const selected = this._returnEligibility.lineItems.filter(
      (li) => li.isEligible && this._returnSelections[li.lineItemId]?.selected,
    );
    if (selected.length === 0) {
      this._returnFormError = this._t("account.returnSelectItemError", "Please select at least one item to return.");
      return;
    }

    const lineItems = [];
    for (const item of selected) {
      const sel = this._returnSelections[item.lineItemId];
      const reason = this._returnReasons.find((r) => r.id === sel.reasonId);
      if (!sel.reasonId) {
        this._returnFormError = this._t("account.returnSelectReasonError", "Please choose a return reason for each item.");
        return;
      }
      if (reason?.requiresCustomerComment && !sel.comments.trim()) {
        this._returnFormError = this._t(
          "account.returnCommentRequiredError",
          "Please add a comment explaining the return reason for {0}.",
          item.name,
        );
        return;
      }
      lineItems.push({
        originalLineItemId: item.lineItemId,
        quantityRequested: Math.max(1, Math.min(item.quantityReturnable, Math.floor(sel.quantity))),
        returnReasonId: sel.reasonId,
        customerComments: sel.comments.trim() || null,
      });
    }

    this._busyAction = `return-submit:${invoiceId}`;
    try {
      const res = await fetch(
        this._url(`/orders/${encodeURIComponent(invoiceId)}/returns`),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            returnType: this._returnType,
            customerNotes: this._returnCustomerNotes.trim() || null,
            lineItems,
          }),
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._returnFormError =
          errData.error ?? errData.message ?? this._t("account.returnSubmitError", "Unable to submit return request.");
        return;
      }
      const created = (await res.json()) as PortalReturn;
      this._showReturnForm = false;
      this._returnFormError = "";
      this._returnEligibility = null;
      this._selectedOrder = null;
      this._activeTab = "returns";
      this._statusMessage = this._t(
        "account.returnSubmitted",
        "Return request {0} submitted.",
        created.rmaNumber,
      );
      await this._loadReturns();
    } catch {
      this._returnFormError = this._t("account.returnSubmitNetworkError", "Network error submitting return request.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _submitReturnTracking(e: Event, returnId: string): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    this._statusMessage = "";
    this._errorMessage = "";
    if (!this._trackingNumber.trim()) {
      this._errorMessage = this._t("account.returnTrackingRequiredError", "Please enter a tracking number.");
      return;
    }

    this._busyAction = `return-tracking:${returnId}`;
    try {
      const res = await fetch(
        this._url(`/returns/${encodeURIComponent(returnId)}/tracking`),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            carrier: this._trackingCarrier.trim() || null,
            trackingNumber: this._trackingNumber.trim(),
          }),
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ?? errData.message ?? this._t("account.returnTrackingError", "Unable to save return tracking.");
        return;
      }
      this._trackingReturnId = null;
      this._trackingCarrier = "";
      this._trackingNumber = "";
      this._statusMessage = this._t("account.returnTrackingSaved", "Return tracking details updated.");
      await this._loadReturns();
    } catch {
      this._errorMessage = this._t("account.returnTrackingNetworkError", "Network error updating return tracking.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _cancelReturn(returnId: string): Promise<void> {
    if (this._busyAction) return;
    this._busyAction = `return-cancel:${returnId}`;
    this._statusMessage = "";
    this._errorMessage = "";
    try {
      const res = await fetch(
        this._url(`/returns/${encodeURIComponent(returnId)}/cancel`),
        this._buildRequestInit({
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            reason:
              this._cancelReturnReason.trim() ||
              this._t("account.returnCancelledByCustomer", "Cancelled by customer"),
          }),
        }),
      );
      if (this._handleUnauthorized(res)) return;
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage =
          errData.error ?? errData.message ?? this._t("account.returnCancelError", "Unable to cancel return request.");
        return;
      }
      this._confirmCancelReturnId = null;
      this._cancelReturnReason = "";
      this._statusMessage = this._t("account.returnCancelled", "Return request cancelled.");
      await this._loadReturns();
    } catch {
      this._errorMessage = this._t("account.returnCancelNetworkError", "Network error cancelling return request.");
    } finally {
      this._busyAction = null;
    }
  }

  private _selectTab(id: PortalTab, focusTab = false): void {
    if (this._activeTab === "payment-methods" && id !== "payment-methods") {
      this._closeAddPaymentMethod();
    }
    if (this._activeTab !== id) {
      this._statusMessage = "";
      this._errorMessage = "";
      this._passwordError = "";
      this._passwordStatus = "";
      this._passwordErrors = [];
      this._lastReorderedOrderId = null;
    }
    this._activeTab = id;
    this._confirmCancelSubscriptionId = null;
    this._confirmSkipSubscriptionId = null;
    this._editingSubQtyId = null;
    this._editingSubAddressId = null;
    this._editingSubPaymentId = null;
    this._confirmDeletePaymentMethodId = null;
    this._confirmDeleteAddressId = null;
    this._confirmCancelReturnId = null;
    this._cancelReturnReason = "";
    if (focusTab) {
      void this.updateComplete.then(() => {
        this.renderRoot.querySelector<HTMLButtonElement>(`#${this._instanceId}-tab-${id}`)?.focus();
      });
    }
  }

  private _handleTabKeydown(e: KeyboardEvent, currentIndex: number): void {
    const isRtl = this._dir === "rtl";
    let nextIndex: number | null = null;
    if (e.key === "ArrowRight") {
      nextIndex = isRtl
        ? (currentIndex - 1 + TAB_ORDER.length) % TAB_ORDER.length
        : (currentIndex + 1) % TAB_ORDER.length;
    } else if (e.key === "ArrowLeft") {
      nextIndex = isRtl
        ? (currentIndex + 1) % TAB_ORDER.length
        : (currentIndex - 1 + TAB_ORDER.length) % TAB_ORDER.length;
    } else if (e.key === "Home") {
      nextIndex = 0;
    } else if (e.key === "End") {
      nextIndex = TAB_ORDER.length - 1;
    }

    if (nextIndex !== null) {
      e.preventDefault();
      this._selectTab(TAB_ORDER[nextIndex], true);
    }
  }

  private _formatOrderStatus(status: string | null | undefined): string {
    const raw = (status ?? "").trim();
    if (!raw) return "";
    switch (raw.toLowerCase()) {
      case "paid":
        return this._t("account.statusPaid", "Paid");
      case "unpaid":
        return this._t("account.statusUnpaid", "Unpaid");
      case "awaiting payment":
        return this._t("account.statusAwaitingPayment", "Awaiting Payment");
      case "awaiting stock":
      case "awaitingstock":
        return this._t("account.statusAwaitingStock", "Awaiting Stock");
      case "authorised":
      case "authorized":
        return this._t("account.statusAuthorised", "Authorised");
      case "partially paid":
        return this._t("account.statusPartiallyPaid", "Partially Paid");
      case "partially refunded":
        return this._t("account.statusPartiallyRefunded", "Partially Refunded");
      case "refunded":
        return this._t("account.statusRefunded", "Refunded");
      case "pending":
        return this._t("account.statusPending", "Pending");
      case "processing":
        return this._t("account.statusProcessing", "Processing");
      case "shipped":
        return this._t("account.statusShipped", "Shipped");
      case "partially shipped":
        return this._t("account.statusPartiallyShipped", "Partially Shipped");
      case "fulfilled":
        return this._t("account.statusFulfilled", "Fulfilled");
      case "completed":
        return this._t("account.statusCompleted", "Completed");
      case "unfulfilled":
        return this._t("account.statusUnfulfilled", "Unfulfilled");
      case "cancelled":
      case "canceled":
        return this._t("account.statusCancelled", "Cancelled");
      default:
        return raw;
    }
  }

  private _formatShipmentStatus(status: string | null | undefined): string {
    const raw = (status ?? "").trim();
    if (!raw) return "";
    switch (raw.toLowerCase()) {
      case "preparing":
        return this._t("checkout.statusPreparing", "Preparing");
      case "shipped":
        return this._t("checkout.statusShipped", "Shipped");
      case "delivered":
        return this._t("checkout.statusDelivered", "Delivered");
      case "readyforpickup":
      case "ready for pickup":
        return this._t("checkout.statusReadyForPickup", "Ready for pickup");
      case "pickedup":
      case "picked up":
        return this._t("checkout.statusPickedUp", "Picked up");
      case "cancelled":
      case "canceled":
        return this._t("checkout.statusCancelled", "Cancelled");
      case "pending":
        return this._t("account.statusPending", "Pending");
      default:
        return this._formatOrderStatus(raw);
    }
  }

  private _formatGiftCardStatus(status: string | null | undefined): string {
    const raw = (status ?? "").trim();
    if (!raw) return "";
    switch (raw.toLowerCase()) {
      case "active":
        return this._t("account.statusActive", "Active");
      case "depleted":
        return this._t("account.giftCardStatusDepleted", "Depleted");
      case "expired":
        return this._t("checkout.expired", "Expired");
      case "disabled":
        return this._t("account.giftCardStatusDisabled", "Disabled");
      case "cancelled":
      case "canceled":
        return this._t("account.statusCancelled", "Cancelled");
      case "pending":
        return this._t("account.statusPending", "Pending");
      default:
        return raw;
    }
  }

  private _getOrderStatusBadgeClass(status: string | null | undefined): string {
    switch ((status ?? "").trim().toLowerCase()) {
      case "paid":
      case "fulfilled":
      case "completed":
        return "badge-success";
      case "authorised":
      case "authorized":
      case "processing":
      case "shipped":
      case "partially shipped":
        return "badge-info";
      case "unpaid":
      case "awaiting payment":
      case "awaiting stock":
      case "awaitingstock":
      case "partially paid":
      case "partially refunded":
      case "pending":
        return "badge-warning";
      case "cancelled":
      case "canceled":
        return "badge-danger";
      default:
        return "badge-neutral";
    }
  }

  private _formatAddressType(type: number | string | null | undefined): string {
    const normalized = normalizeAddressType(type);
    if (normalized === 1) return this._t("account.addressTypeBilling", "Billing");
    if (normalized === 2) return this._t("account.addressTypeShipping", "Shipping");
    return this._t("account.addressTypeBoth", "Billing & Shipping");
  }

  private _renderTabError(tab: PortalTab) {
    const msg = this._tabErrors[tab];
    if (!msg) return nothing;
    return html`
      <div class="tab-error-card" role="alert">
        <p>${msg}</p>
        <button type="button" class="btn" @click=${() => void this._retryTab(tab)}>
          ${this._t("account.retry", "Retry")}
        </button>
      </div>
    `;
  }

  /** Shown whether or not there are such orders, so that it tells nothing about the address. */
  private _renderConfirmEmail(): unknown {
    if (this._isConfirmEmailSent) return nothing;
    return html`
      <div class="banner confirm-email" part="banner">
        <span>
          ${this._t(
            "account.confirmEmailHint",
            "Orders placed without signing in appear here after you confirm your email address.",
          )}
        </span>
        <button
          type="button"
          class="btn"
          ?disabled=${Boolean(this._busyAction)}
          @click=${() => void this._sendConfirmEmail()}
        >
          ${this._t("account.confirmEmailButton", "Email me a link")}
        </button>
      </div>
    `;
  }

  private _renderSignOutButton(): unknown {
    return html`
      <button
        type="button"
        class="btn"
        part="sign-out-button"
        ?disabled=${Boolean(this._busyAction)}
        @click=${() => void this._handleSignOut()}
      >
        ${this._busyAction === "sign-out"
          ? this._t("account.signingOut", "Signing out...")
          : this._t("account.signOut", "Sign Out")}
      </button>
    `;
  }

  override render() {
    if (this._loading) {
      return html`
        <div class="portal skeleton-portal" part="portal" dir=${this._dir} aria-busy="true" aria-live="polite">
          <span class="sr-only">${this._t("account.loading", "Loading your account...")}</span>
          <div class="skeleton-header">
            <div class="skeleton-line skeleton-title"></div>
            <div class="skeleton-line skeleton-subtitle"></div>
          </div>
          <div class="skeleton-tabs">
            <div class="skeleton-pill"></div>
            <div class="skeleton-pill"></div>
            <div class="skeleton-pill"></div>
            <div class="skeleton-pill"></div>
          </div>
          <div class="skeleton-cards">
            <div class="skeleton-card"></div>
            <div class="skeleton-card"></div>
          </div>
        </div>
      `;
    }

    if (this._unauthenticated) {
      const signInHref = resolveSignInUrl(
        this.loginUrl,
        this.returnUrl,
        typeof window !== "undefined" ? window.location : null,
      );
      return html`
        <div class="portal auth-card" part="portal" dir=${this._dir}>
          ${this._statusMessage ? html`<div role="status" class="banner ok" part="banner">${this._statusMessage}</div>` : nothing}
          <h2>${this._t("account.signInTitle", "Sign in to view your account")}</h2>
          <p class="muted">
            ${this._t(
              "account.signInDescription",
              "Track orders, manage saved addresses, view gift card balances, and access downloads.",
            )}
          </p>
          <a class="btn primary" part="button" href=${signInHref}>${this._t("account.signInButton", "Sign In")}</a>
        </div>
      `;
    }

    if (this._hasNoCustomer) {
      return html`
        <div class="portal" part="portal" dir=${this._dir}>
          <header class="portal-header" part="header">
            <div class="header-top">
              <div class="header-identity">
                <h2>${this._t("account.title", "My Account")}</h2>
                <p class="muted">${this._t("account.noCustomer", "There are no orders or details on this account yet.")}</p>
              </div>
              <div class="header-right">${this._renderSignOutButton()}</div>
            </div>
          </header>
          ${this._errorMessage ? html`<div role="alert" class="banner error" part="banner">${this._errorMessage}</div>` : nothing}
          ${this._statusMessage ? html`<div role="status" class="banner ok" part="banner">${this._statusMessage}</div>` : nothing}
          ${this._renderConfirmEmail()}
        </div>
      `;
    }

    if (this._profileLoadFailed && !this._profile) {
      return html`
        <div class="portal error-state-card" part="portal" dir=${this._dir}>
          <div role="alert" class="banner error" part="banner">
            ${this._errorMessage || this._t("account.loadError", "Unable to load account details.")}
          </div>
          <button type="button" class="btn primary" @click=${() => void this.refresh()}>
            ${this._t("account.tryAgain", "Try again")}
          </button>
        </div>
      `;
    }

    const fullName = [this._profile?.firstName, this._profile?.lastName].filter(Boolean).join(" ").trim();
    const tabs: Array<[PortalTab, string]> = [
      ["orders", this._t("account.orders", "Orders")],
      ["returns", this._t("account.returns", "Returns")],
      ["subscriptions", this._t("account.subscriptions", "Subscriptions")],
      ["addresses", this._t("account.addresses", "Addresses")],
      ["profile", this._t("account.profile", "Profile")],
      ["gift-cards", this._t("account.giftCards", "Gift Cards")],
      ["downloads", this._t("account.downloads", "Downloads")],
      ["payment-methods", this._t("account.savedCards", "Saved Cards")],
    ];

    return html`
      <div class="portal" part="portal" dir=${this._dir}>
        <header class="portal-header" part="header">
          <div class="header-top">
            <div class="header-identity">
              <h2>${this._t("account.title", "My Account")}</h2>
              ${this._profile
                ? html`
                    <p class="muted identity-line">
                      ${fullName ? html`<strong class="identity-name">${fullName}</strong><span class="dot-sep" aria-hidden="true">·</span>` : nothing}
                      <span>${this._profile.email}</span>
                    </p>
                  `
                : nothing}
            </div>
            <div class="header-right">
              ${this._profile && (typeof this._profile.orderCount === "number" || this._profile.formattedTotalSpent)
                ? html`
                    <div class="portal-stats" aria-label=${this._t("account.profileDetailsHeading", "Profile Details")}>
                      ${typeof this._profile.orderCount === "number"
                        ? html`
                            <div class="stat-pill">
                              <span class="stat-label">${this._t("account.ordersStatLabel", "Orders")}</span>
                              <strong class="stat-value">${this._profile.orderCount}</strong>
                            </div>
                          `
                        : nothing}
                      ${this._profile.formattedTotalSpent
                        ? html`
                            <div class="stat-pill">
                              <span class="stat-label">${this._t("account.totalSpentStatLabel", "Total Spent")}</span>
                              <strong class="stat-value">${this._profile.formattedTotalSpent}</strong>
                            </div>
                          `
                        : nothing}
                    </div>
                  `
                : nothing}
              ${this._renderSignOutButton()}
            </div>
          </div>
          <div
            class="tabs"
            part="tabs"
            role="tablist"
            aria-label=${this._t("account.sectionsAriaLabel", "Account sections")}
          >
            ${tabs.map(
              ([id, label], index) => {
                const isActive = this._activeTab === id;
                return html`
                  <button
                    type="button"
                    id="${this._instanceId}-tab-${id}"
                    role="tab"
                    part="tab"
                    class="tab ${isActive ? "active" : ""}"
                    aria-selected=${isActive ? "true" : "false"}
                    aria-controls="${this._instanceId}-panel-${id}"
                    tabindex=${isActive ? "0" : "-1"}
                    @click=${() => this._selectTab(id)}
                    @keydown=${(e: KeyboardEvent) => this._handleTabKeydown(e, index)}
                  >
                    ${label}
                  </button>
                `;
              },
            )}
          </div>
        </header>

        ${this._errorMessage ? html`<div role="alert" class="banner error" part="banner">${this._errorMessage}</div>` : nothing}
        ${this._statusMessage
          ? html`
              <div role="status" class="banner ok" part="banner">
                <span>${this._statusMessage}</span>
                ${this._lastReorderedOrderId
                  ? html`<a class="btn banner-cta" href=${this._resolveCheckoutUrl()}>${this._t("account.goToCheckout", "Go to Checkout")}</a>`
                  : nothing}
              </div>
            `
          : nothing}
        ${this._profile?.isEmailConfirmed === false && this._profile.canConfirmEmail !== false
          ? this._renderConfirmEmail()
          : nothing}

        <section
          id="${this._instanceId}-panel-${this._activeTab}"
          role="tabpanel"
          aria-labelledby="${this._instanceId}-tab-${this._activeTab}"
          tabindex="0"
          class="panel"
          part="panel"
        >
          ${this._activeTab === "orders" ? this._renderOrders() : nothing}
          ${this._activeTab === "returns" ? this._renderReturns() : nothing}
          ${this._activeTab === "subscriptions" ? this._renderSubscriptions() : nothing}
          ${this._activeTab === "addresses" ? this._renderAddresses() : nothing}
          ${this._activeTab === "profile" ? this._renderProfile() : nothing}
          ${this._activeTab === "gift-cards" ? this._renderGiftCards() : nothing}
          ${this._activeTab === "downloads" ? this._renderDownloads() : nothing}
          ${this._activeTab === "payment-methods" ? this._renderPaymentMethods() : nothing}
        </section>
      </div>
    `;
  }

  private _renderOrders() {
    const isBusy = Boolean(this._busyAction);
    const locale = this._resolveCulture() || undefined;

    if (this._selectedOrder) {
      const o = this._selectedOrder;
      const orderId = o.id ?? o.invoiceId ?? "";
      const isDownloadingPdf = this._busyAction === `invoice-pdf:${orderId}`;
      const subTotalFormatted = o.formattedSubTotal ?? formatMoney(o.subTotal, o.currencyCode, locale);
      const discountFormatted = o.formattedDiscount ?? formatMoney(o.discount, o.currencyCode, locale);
      const shippingFormatted = o.formattedShipping ?? formatMoney(o.shipping, o.currencyCode, locale);
      const paymentFeeValue = o.paymentFee ?? 0;
      const paymentFeeFormatted = o.formattedPaymentFee ?? formatMoney(paymentFeeValue, o.currencyCode, locale);
      const taxFormatted = o.formattedTax ?? formatMoney(o.tax, o.currencyCode, locale);
      const totalFormatted = o.formattedTotal ?? formatMoney(o.total, o.currencyCode, locale);
      const billingLines = formatAddressLines(o.billingAddress);
      const shippingLines = formatAddressLines(o.shippingAddress);
      const backLabel = this._t("account.backToOrders", "Back to Orders").replace(/^←\s*/, "");

      return html`
        <div>
          <button
            type="button"
            class="btn back-btn"
            @click=${() => {
              this._orderDetailRequestId += 1;
              this._orderDetailAbortController?.abort();
              this._selectedOrder = null;
              void this.updateComplete.then(() => {
                this.renderRoot.querySelector<HTMLElement>(".section-heading")?.focus();
              });
            }}
          >
            <svg class="icon-back" width="16" height="16" viewBox="0 0 16 16" fill="none" aria-hidden="true">
              <path d="M10.5 3.5L6 8l4.5 4.5" stroke="currentColor" stroke-width="1.75" stroke-linecap="round" stroke-linejoin="round" />
            </svg>
            <span>${backLabel}</span>
          </button>
          <div class="detail-header-row">
            <h3 class="detail-heading" tabindex="-1">${this._t("account.orderHeading", "Order {0}", o.invoiceNumber)}</h3>
            <span class="badge-group">
              ${o.paymentStatus
                ? html`<span class="badge ${this._getOrderStatusBadgeClass(o.paymentStatus)}">${this._formatOrderStatus(o.paymentStatus)}</span>`
                : nothing}
              ${o.fulfillmentStatus
                ? html`<span class="badge ${this._getOrderStatusBadgeClass(o.fulfillmentStatus)}">${this._formatOrderStatus(o.fulfillmentStatus)}</span>`
                : nothing}
            </span>
          </div>
          <p class="muted">${this._formatDate(o.dateCreated)}</p>

          <ul class="list">
            ${o.lineItems.map(
              (li) => {
                const safeThumb = resolveSafeImageUrl(li.imageUrl);
                const unitPriceFormatted = li.formattedUnitPrice ?? formatMoney(li.unitPrice, o.currencyCode, locale);
                return html`
                  <li>
                    <div class="line-item-main">
                      ${safeThumb
                        ? html`<img class="line-item-thumb" src=${safeThumb} alt="" loading="lazy" />`
                        : nothing}
                      <div class="line-item-info">
                        <span>${li.quantity} × ${li.name}</span>
                        ${li.sku ? html`<span class="muted small">${this._t("account.skuLabel", "SKU: {0}", li.sku)}</span>` : nothing}
                        ${li.quantity > 1
                          ? html`<span class="muted small">${this._t("account.unitPriceEach", "{0} each", unitPriceFormatted)}</span>`
                          : nothing}
                      </div>
                    </div>
                    <strong class="numeric">${li.formattedTotal ?? li.formattedLineTotal ?? formatMoney(li.total ?? li.lineTotal ?? li.unitPrice * li.quantity, o.currencyCode, locale)}</strong>
                  </li>
                `;
              },
            )}
          </ul>

          <div class="card order-summary-card">
            <h4>${this._t("account.orderSummary", "Order Summary")}</h4>
            <dl class="totals-list">
              <div class="totals-row">
                <dt>${this._t("account.subtotal", "Subtotal")}</dt>
                <dd class="numeric">${subTotalFormatted}</dd>
              </div>
              ${o.discount > 0
                ? html`
                    <div class="totals-row discount">
                      <dt>${this._t("account.discount", "Discount")}</dt>
                      <dd class="numeric">-${discountFormatted}</dd>
                    </div>
                  `
                : nothing}
              <div class="totals-row">
                <dt>${this._t("account.shipping", "Shipping")}</dt>
                <dd class="numeric">${shippingFormatted}</dd>
              </div>
              ${paymentFeeValue > 0
                ? html`
                    <div class="totals-row">
                      <dt>${this._t("account.paymentFee", "Payment Fee")}</dt>
                      <dd class="numeric">${paymentFeeFormatted}</dd>
                    </div>
                  `
                : nothing}
              ${o.pricesIncludeTax
                ? nothing
                : html`
                    <div class="totals-row">
                      <dt>${this._t("account.tax", "Tax")}</dt>
                      <dd class="numeric">${taxFormatted}</dd>
                    </div>
                  `}
              ${o.adjustmentsAfterTax
                ? html`
                    <div class="totals-row">
                      <dt>${this._t("account.adjustments", "Adjustments")}</dt>
                      <dd class="numeric">
                        ${o.formattedAdjustmentsAfterTax ?? formatMoney(o.adjustmentsAfterTax, o.currencyCode, locale)}
                      </dd>
                    </div>
                  `
                : nothing}
              <div class="totals-row totals-grand">
                <dt>${this._t("account.total", "Total")}</dt>
                <dd class="numeric">${totalFormatted}</dd>
              </div>
            </dl>
            ${o.pricesIncludeTax && o.tax > 0
              ? html`<p class="muted small">${this._t("checkout.includingTaxAmount", "Including {0} in tax", taxFormatted)}</p>`
              : nothing}
          </div>

          ${billingLines.length > 0 || shippingLines.length > 0
            ? html`
                <div class="address-grid">
                  ${billingLines.length > 0
                    ? html`
                        <div class="card">
                          <h4>${this._t("account.billingAddress", "Billing Address")}</h4>
                          <address class="address-block">
                            ${billingLines.map((line) => html`<div>${line}</div>`)}
                          </address>
                        </div>
                      `
                    : nothing}
                  ${shippingLines.length > 0
                    ? html`
                        <div class="card">
                          <h4>${this._t("account.shippingAddress", "Shipping Address")}</h4>
                          <address class="address-block">
                            ${shippingLines.map((line) => html`<div>${line}</div>`)}
                          </address>
                        </div>
                      `
                    : nothing}
                </div>
              `
            : nothing}

          ${o.shipments.length > 0
            ? html`
                <h4>${this._t("account.shipments", "Shipments")}</h4>
                <ul class="list">
                  ${o.shipments.map(
                    (s) => {
                      const shipped = s.dateShipped ?? s.shippedDate;
                      const safeTrackingUrl = getSafeTrackingUrl(s.trackingUrl);
                      return html`
                        <li>
                          <span>${s.carrier || this._t("account.carrier", "Carrier")} — ${this._formatShipmentStatus(s.status)}${shipped ? ` (${this._formatDate(shipped)})` : ""}</span>
                          ${safeTrackingUrl
                            ? html`<a href=${safeTrackingUrl} target="_blank" rel="noopener noreferrer">${s.trackingNumber || this._t("account.track", "Track")}</a>`
                            : html`<span>${s.trackingNumber || ""}</span>`}
                        </li>
                      `;
                    },
                  )}
                </ul>
              `
            : nothing}

          <div class="actions">
            <button
              type="button"
              class="btn"
              ?disabled=${isBusy}
              @click=${() => void this._downloadInvoicePdf(orderId, o.invoiceNumber)}
            >
              ${isDownloadingPdf
                ? this._t("account.downloadingInvoice", "Downloading...")
                : this._t("account.downloadInvoice", "Download Invoice")}
            </button>
            ${this._canShowRequestReturn(o)
              ? html`
                  <button
                    type="button"
                    class="btn"
                    ?disabled=${isBusy}
                    @click=${() => void this._openReturnRequestForm(orderId)}
                  >
                    ${this._t("account.requestReturn", "Request Return")}
                  </button>
                `
              : nothing}
            <button
              type="button"
              class="btn primary"
              ?disabled=${isBusy}
              @click=${() => void this._handleReorder(orderId)}
            >
              ${this._t("account.reorderItems", "Reorder Items")}
            </button>
            ${this._lastReorderedOrderId === orderId
              ? html`<a class="btn" href=${this._resolveCheckoutUrl()}>${this._t("account.goToCheckout", "Go to Checkout")}</a>`
              : nothing}
          </div>

          ${this._showReturnForm && this._returnEligibility ? this._renderOrderReturnForm(orderId) : nothing}
        </div>
      `;
    }

    if (this._tabErrors.orders && this._orders.length === 0) {
      return html`
        <div>
          <h3 class="section-heading" tabindex="-1">${this._t("account.orders", "Orders")}</h3>
          ${this._renderTabError("orders")}
        </div>
      `;
    }

    if (this._orders.length === 0) {
      return html`
        <div>
          <h3 class="section-heading" tabindex="-1">${this._t("account.orders", "Orders")}</h3>
          <p class="muted">${this._t("account.noOrders", "You haven't placed any orders yet.")}</p>
        </div>
      `;
    }

    return html`
      <div>
        <h3 class="section-heading" tabindex="-1">${this._t("account.orders", "Orders")}</h3>
        <div class="cards">
          ${this._orders.map(
            (o) => {
              const orderId = o.id ?? o.invoiceId ?? "";
              const isDownloadingPdf = this._busyAction === `invoice-pdf:${orderId}`;
              const isLoadingDetail = this._loadingOrderDetailId === orderId;
              return html`
                <article class="card">
                  <div class="card-row">
                    <strong>${o.invoiceNumber}</strong>
                    <strong class="numeric">${o.formattedTotal}</strong>
                  </div>
                  <div class="card-meta-row">
                    <span class="muted">
                      ${this._formatDate(o.dateCreated)} • ${this._t("account.itemCount", "{0} item(s)", o.itemCount)}
                    </span>
                    <span class="badge-group">
                      ${o.paymentStatus
                        ? html`<span class="badge ${this._getOrderStatusBadgeClass(o.paymentStatus)}">${this._formatOrderStatus(o.paymentStatus)}</span>`
                        : nothing}
                      ${o.fulfillmentStatus
                        ? html`<span class="badge ${this._getOrderStatusBadgeClass(o.fulfillmentStatus)}">${this._formatOrderStatus(o.fulfillmentStatus)}</span>`
                        : nothing}
                    </span>
                  </div>
                  <div class="actions">
                    <button
                      type="button"
                      class="btn"
                      ?disabled=${isBusy || isLoadingDetail}
                      @click=${() => void this._loadOrderDetail(orderId)}
                    >
                      ${isLoadingDetail
                        ? this._t("account.loadingMore", "Loading...")
                        : this._t("account.viewDetails", "View Details")}
                    </button>
                    <button
                      type="button"
                      class="btn"
                      ?disabled=${isBusy}
                      @click=${() => void this._downloadInvoicePdf(orderId, o.invoiceNumber)}
                    >
                      ${isDownloadingPdf
                        ? this._t("account.downloadingInvoice", "Downloading...")
                        : this._t("account.downloadInvoice", "Download Invoice")}
                    </button>
                    <button
                      type="button"
                      class="btn primary"
                      ?disabled=${isBusy}
                      @click=${() => void this._handleReorder(orderId)}
                    >
                      ${this._t("account.reorder", "Reorder")}
                    </button>
                  </div>
                </article>
              `;
            },
          )}
        </div>
        ${this._hasMoreOrders
          ? html`
              <div class="pagination-bar">
                <span class="muted">
                  ${this._t("account.showingOrdersOf", "Showing {0} of {1} orders", this._orders.length, this._totalOrders)}
                </span>
                <button
                  type="button"
                  class="btn"
                  ?disabled=${this._loadingMoreOrders || isBusy}
                  @click=${() => void this._loadMoreOrders()}
                >
                  ${this._loadingMoreOrders
                    ? this._t("account.loadingMore", "Loading...")
                    : this._t("account.loadMoreOrders", "Load more orders")}
                </button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _isOrderCancelled(order: PortalOrderItem): boolean {
    return Boolean(order.isCancelled) || order.fulfillmentStatus.trim().toLowerCase() === "cancelled";
  }

  private _canShowRequestReturn(order: PortalOrderDetail): boolean {
    if (order.selfServiceReturnsEnabled === false || order.canRequestReturn === false) {
      return false;
    }
    if (this._isOrderCancelled(order)) {
      return false;
    }
    const normalizedPayment = (order.paymentStatus ?? "").trim().toLowerCase();
    if (
      normalizedPayment === "unpaid" ||
      normalizedPayment === "awaiting payment" ||
      normalizedPayment === "authorized" ||
      normalizedPayment === "refunded" ||
      normalizedPayment === "charged back" ||
      normalizedPayment === "chargedback"
    ) {
      return false;
    }
    return true;
  }

  private _getCurrencyDecimals(currencyCode: string, locale?: string): number {
    try {
      const resolved = new Intl.NumberFormat(locale?.trim() || undefined, {
        style: "currency",
        currency: currencyCode || "USD",
      }).resolvedOptions();
      return typeof resolved.maximumFractionDigits === "number" ? resolved.maximumFractionDigits : 2;
    } catch {
      return 2;
    }
  }

  private _getAllowedReturnTypes(elig: PortalReturnEligibility): number[] {
    if (Array.isArray(elig.allowedReturnTypes) && elig.allowedReturnTypes.length > 0) {
      const normalized = elig.allowedReturnTypes
        .map((t) => Number(t))
        .filter((n) => n === 1 || n === 2 || n === 3);
      if (normalized.length > 0) {
        return normalized;
      }
    }
    return [1, 3, 2];
  }

  private _formatReturnStatus(status: number, fallbackLabel?: string): string {
    switch (status) {
      case 10:
        return this._t("account.returnStatusRequested", "Requested");
      case 20:
        return this._t("account.returnStatusPending", "Pending");
      case 30:
        return this._t("account.returnStatusApproved", "Approved");
      case 40:
        return this._t("account.returnStatusRejected", "Rejected");
      case 50:
        return this._t("account.returnStatusInTransit", "In Transit");
      case 60:
        return this._t("account.returnStatusReceived", "Received");
      case 70:
        return this._t("account.returnStatusProcessing", "Processing");
      case 80:
        return this._t("account.returnStatusCompleted", "Completed");
      case 90:
        return this._t("account.returnStatusCancelled", "Cancelled");
      default:
        return fallbackLabel || "";
    }
  }

  private _formatReturnType(returnType: number, fallbackLabel?: string): string {
    switch (returnType) {
      case 1:
        return this._t("account.returnTypeRefundShort", "Refund");
      case 2:
        return this._t("account.returnTypeExchange", "Exchange");
      case 3:
        return this._t("account.returnTypeStoreCredit", "Store Credit");
      default:
        return fallbackLabel || "";
    }
  }

  private _formatReturnResolutionOption(returnType: number): string {
    switch (returnType) {
      case 1:
        return this._t("account.returnTypeRefund", "Refund to original payment");
      case 3:
        return this._t("account.returnTypeStoreCredit", "Store Credit");
      case 2:
        return this._t("account.returnTypeExchange", "Exchange");
      default:
        return String(returnType);
    }
  }

  private _getReturnBadgeClass(status: number): string {
    switch (status) {
      case 10:
      case 30:
      case 50:
        return "return-info";
      case 20:
      case 60:
      case 70:
        return "return-warning";
      case 80:
        return "return-completed";
      case 40:
      case 90:
        return "expired return-danger";
      default:
        return "";
    }
  }

  private _calculateEstimatedReturnTotal(elig: PortalReturnEligibility): number {
    const locale = this._resolveCulture() || undefined;
    const decimals = this._getCurrencyDecimals(elig.currencyCode, locale);
    const factor = Math.pow(10, decimals);
    let total = 0;
    for (const item of elig.lineItems) {
      const sel = this._returnSelections[item.lineItemId];
      if (!item.isEligible || !sel?.selected) continue;
      const qty = Math.max(1, Math.min(item.quantityReturnable, Math.floor(sel.quantity || 1)));
      if (item.netLineTotal !== undefined && qty >= item.quantityReturnable) {
        const remainingLine = Math.max(0, item.netLineTotal - (item.alreadyReturnedRefundAmount ?? 0));
        total += Math.round((remainingLine + Number.EPSILON) * factor) / factor;
      } else {
        total += Math.round((item.effectiveRefundableUnitAmount * qty + Number.EPSILON) * factor) / factor;
      }
    }
    return Math.round((total + Number.EPSILON) * factor) / factor;
  }

  private _renderReturnStepper(ret: PortalReturn) {
    const isRejected = ret.status === 40;
    const isCancelled = ret.status === 90;
    const steps: Array<{
      key: string;
      label: string;
      date?: string | null;
      state: "done" | "current" | "upcoming" | "terminal";
    }> = [];

    if (isRejected || isCancelled) {
      steps.push({
        key: "requested",
        label: this._t("account.returnStatusRequested", "Requested"),
        date: ret.dateRequested,
        state: "done",
      });
      if (ret.dateApproved) {
        steps.push({
          key: "approved",
          label: this._t("account.returnStatusApproved", "Approved"),
          date: ret.dateApproved,
          state: "done",
        });
      }
      steps.push({
        key: isRejected ? "rejected" : "cancelled",
        label: isRejected
          ? this._t("account.returnStatusRejected", "Rejected")
          : this._t("account.returnStatusCancelled", "Cancelled"),
        date: isRejected ? ret.dateRejected : ret.dateCancelled,
        state: "terminal",
      });
    } else {
      const rank =
        ret.status === 80
          ? 4
          : ret.status === 60 || ret.status === 70
            ? 3
            : ret.status === 50
              ? 2
              : ret.status === 30
                ? 1
                : 0;
      const linearSteps: Array<{ key: string; label: string; date?: string | null }> = [
        { key: "requested", label: this._t("account.returnStatusRequested", "Requested"), date: ret.dateRequested },
        { key: "approved", label: this._t("account.returnStatusApproved", "Approved"), date: ret.dateApproved },
        { key: "inTransit", label: this._t("account.returnStatusInTransit", "In Transit"), date: ret.dateInTransit },
        { key: "received", label: this._t("account.returnStatusReceived", "Received"), date: ret.dateReceived },
        { key: "completed", label: this._t("account.returnStatusCompleted", "Completed"), date: ret.dateCompleted },
      ];
      linearSteps.forEach((step, idx) => {
        const state: "done" | "current" | "upcoming" =
          idx < rank || (idx === 4 && rank === 4) ? "done" : idx === rank ? "current" : "upcoming";
        steps.push({ ...step, state });
      });
    }

    return html`
      <ol
        class="return-stepper"
        aria-label=${this._t("account.returnStepperAriaLabel", "Return progress for {0}", ret.rmaNumber)}
      >
        ${steps.map(
          (step) => html`
            <li class="return-step ${step.state}" aria-current=${step.state === "current" ? "step" : nothing}>
              <span class="return-step-dot" aria-hidden="true"></span>
              <span class="return-step-label">${step.label}</span>
              ${step.date ? html`<span class="return-step-date">${this._formatDate(step.date)}</span>` : nothing}
            </li>
          `,
        )}
      </ol>
    `;
  }

  private _renderOrderReturnForm(invoiceId: string) {
    const elig = this._returnEligibility;
    if (!elig) return nothing;
    const isBusy = Boolean(this._busyAction);
    const locale = this._resolveCulture() || undefined;
    const allowedTypes = this._getAllowedReturnTypes(elig);
    const selectedReturnType = allowedTypes.includes(this._returnType) ? this._returnType : allowedTypes[0];
    const estimatedTotal = this._calculateEstimatedReturnTotal(elig);

    if (!elig.isEligible) {
      return html`
        <div class="card return-request-card">
          <h4 tabindex="-1">${this._t("account.requestReturn", "Request Return")}</h4>
          <p class="muted">
            ${elig.ineligibleReason ||
            this._t("account.returnNotEligible", "No items on this order are currently eligible for return.")}
          </p>
          <div class="actions">
            <button type="button" class="btn" @click=${() => (this._showReturnForm = false)}>
              ${this._t("account.cancel", "Cancel")}
            </button>
          </div>
        </div>
      `;
    }

    return html`
      <form class="card return-request-card form" @submit=${(e: Event) => void this._submitReturnRequest(e, invoiceId)}>
        <h4 tabindex="-1">${this._t("account.requestReturnForOrder", "Request Return for Order {0}", elig.invoiceNumber)}</h4>
        ${elig.returnWindowDays && elig.returnWindowDays > 0
          ? html`
              <p class="muted small">
                ${this._t(
                  "account.returnWindowNotice",
                  "Returns are accepted within {0} days of delivery or shipment.",
                  elig.returnWindowDays,
                )}
              </p>
            `
          : nothing}
        ${this._returnReasons.length === 0
          ? html`
              <div class="banner error" role="alert">
                ${this._t("account.returnNoReasonsAvailable", "Returns cannot be submitted right now because no return reasons are configured.")}
              </div>
            `
          : nothing}
        <div class="return-items-select">
          ${elig.lineItems.map((item) => {
            const sel = this._returnSelections[item.lineItemId];
            const reason = this._returnReasons.find((r) => r.id === sel?.reasonId);
            return html`
              <div class="return-item-box ${!item.isEligible ? "disabled" : ""}">
                <label class="checkbox-label">
                  <input
                    type="checkbox"
                    ?checked=${Boolean(sel?.selected)}
                    ?disabled=${!item.isEligible}
                    @change=${(e: Event) =>
                      this._updateReturnSelection(item.lineItemId, {
                        selected: (e.target as HTMLInputElement).checked,
                      })}
                  />
                  <span>
                    <strong>${item.name}</strong>
                    <span class="muted"> — ${item.formattedEffectiveRefundableUnitAmount}</span>
                  </span>
                </label>
                <div class="muted small">
                  ${item.isEligible
                    ? this._t("account.returnableQty", "{0} of {1} returnable", item.quantityReturnable, item.quantityOrdered)
                    : item.ineligibleReason ||
                      this._t("account.returnableQty", "{0} of {1} returnable", item.quantityReturnable, item.quantityOrdered)}
                </div>
                ${sel?.selected && item.isEligible
                  ? html`
                      <div class="return-item-fields">
                        <label>
                          ${this._t("account.quantity", "Quantity")}
                          <input
                            type="number"
                            min="1"
                            max=${String(item.quantityReturnable)}
                            .value=${sel.quantityInput}
                            @input=${(e: Event) => {
                              const raw = (e.target as HTMLInputElement).value;
                              const parsed = Number.parseInt(raw, 10);
                              this._updateReturnSelection(item.lineItemId, {
                                quantityInput: raw,
                                quantity: Number.isFinite(parsed)
                                  ? Math.max(1, Math.min(item.quantityReturnable, parsed))
                                  : sel.quantity,
                              });
                            }}
                            @blur=${() => {
                              const parsed = Number.parseInt(sel.quantityInput, 10);
                              const clamped = Number.isFinite(parsed)
                                ? Math.max(1, Math.min(item.quantityReturnable, parsed))
                                : 1;
                              this._updateReturnSelection(item.lineItemId, {
                                quantity: clamped,
                                quantityInput: String(clamped),
                              });
                            }}
                          />
                        </label>
                        <label>
                          ${this._t("account.returnReason", "Return Reason")}
                          <select
                            .value=${sel.reasonId}
                            @change=${(e: Event) =>
                              this._updateReturnSelection(item.lineItemId, {
                                reasonId: (e.target as HTMLSelectElement).value,
                              })}
                          >
                            ${this._returnReasons.map(
                              (r) => html`<option value=${r.id} ?selected=${r.id === sel.reasonId}>${r.name}</option>`,
                            )}
                          </select>
                        </label>
                        <label>
                          ${reason?.requiresCustomerComment
                            ? this._t("account.returnItemCommentRequired", "Comment (required)")
                            : this._t("account.returnItemCommentOptional", "Comment (optional)")}
                          <input
                            type="text"
                            ?required=${Boolean(reason?.requiresCustomerComment)}
                            .value=${sel.comments}
                            @input=${(e: Event) =>
                              this._updateReturnSelection(item.lineItemId, {
                                comments: (e.target as HTMLInputElement).value,
                              })}
                          />
                        </label>
                      </div>
                    `
                  : nothing}
              </div>
            `;
          })}
        </div>

        <div class="return-estimate-row">
          <span>${this._t("account.returnEstimatedRefund", "Estimated refund")}</span>
          <strong>${formatMoney(estimatedTotal, elig.currencyCode, locale)}</strong>
        </div>

        <label>
          ${this._t("account.returnResolutionType", "Preferred Resolution")}
          <select
            .value=${String(selectedReturnType)}
            @change=${(e: Event) => (this._returnType = Number((e.target as HTMLSelectElement).value) || allowedTypes[0])}
          >
            ${allowedTypes.map(
              (typeValue) => html`
                <option value=${String(typeValue)} ?selected=${selectedReturnType === typeValue}>
                  ${this._formatReturnResolutionOption(typeValue)}
                </option>
              `,
            )}
          </select>
        </label>

        <label>
          ${this._t("account.returnNotesOptional", "Additional Notes (optional)")}
          <textarea
            rows="3"
            .value=${this._returnCustomerNotes}
            @input=${(e: Event) => (this._returnCustomerNotes = (e.target as HTMLTextAreaElement).value)}
          ></textarea>
        </label>

        ${this._returnFormError
          ? html`<div class="banner error" role="alert">${this._returnFormError}</div>`
          : nothing}

        <div class="actions">
          <button type="submit" class="btn primary" ?disabled=${isBusy || this._returnReasons.length === 0}>
            ${this._t("account.submitReturnRequest", "Submit Return Request")}
          </button>
          <button
            type="button"
            class="btn"
            @click=${() => {
              this._showReturnForm = false;
              this._returnFormError = "";
            }}
          >
            ${this._t("account.cancel", "Cancel")}
          </button>
        </div>
      </form>
    `;
  }

  private _renderReturns() {
    const isBusy = Boolean(this._busyAction);
    if (this._tabErrors.returns && this._returns.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.returns", "Returns")}</h3>
          ${this._renderTabError("returns")}
        </div>
      `;
    }
    if (this._returns.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.returns", "Returns")}</h3>
          <p class="muted">
            ${this._t("account.noReturns", "You have no return requests yet. Open an order to request a return.")}
          </p>
        </div>
      `;
    }

    return html`
      <div>
        <h3 class="section-heading">${this._t("account.returns", "Returns")}</h3>
        <div class="cards">
        ${this._returns.map((ret) => {
          const isEditingTracking = this._trackingReturnId === ret.id;
          const isConfirmingCancel = this._confirmCancelReturnId === ret.id;
          const hasTracking = Boolean(ret.carrier || ret.trackingNumber);
          const locale = this._resolveCulture() || undefined;
          const showShippingInstructions = (ret.status === 30 || ret.status === 50) && Boolean(ret.returnAddress);
          const addressLines = ret.returnAddress
            ? ret.returnAddress
                .replace(/\r\n/g, "\n")
                .replace(/\r/g, "\n")
                .split("\n")
                .map((l) => l.trim())
                .filter(Boolean)
            : [];
          const formattedRestocking =
            ret.formattedRestockingFee ||
            (ret.restockingFee > 0 ? formatMoney(ret.restockingFee, ret.currencyCode, locale) : "");
          const cancelInputId = `${this._instanceId}-cancel-reason-${ret.id}`;
          return html`
            <article class="card">
              <div class="card-row">
                <strong>${ret.rmaNumber}</strong>
                <span class="badge ${this._getReturnBadgeClass(ret.status)}">
                  ${this._formatReturnStatus(ret.status, ret.statusLabel)}
                </span>
              </div>
              <p class="muted">
                ${this._t("account.orderHeading", "Order {0}", ret.invoiceNumber)} • ${this._formatDate(ret.dateRequested)} • ${this._formatReturnType(ret.returnType, ret.returnTypeLabel)} • ${ret.formattedRefundAmount}
              </p>

              ${this._renderReturnStepper(ret)}

              ${ret.restockingFee > 0
                ? html`
                    <p class="muted small return-fee-line">
                      ${this._t("account.returnRestockingFee", "Restocking fee: -{0}", formattedRestocking)}
                    </p>
                  `
                : nothing}

              ${showShippingInstructions
                ? html`
                    <div class="return-address-callout">
                      <p class="return-address-title">
                        ${this._t("account.returnInstructionsHeading", "Return shipping instructions")}
                      </p>
                      <p class="small">
                        ${this._t(
                          "account.returnAddressInstructions",
                          "Include RMA {0} clearly on or inside your parcel and ship to:",
                          ret.rmaNumber,
                        )}
                      </p>
                      <address class="return-address-lines">
                        ${addressLines.map((line, i) => html`${i > 0 ? html`<br />` : nothing}${line}`)}
                      </address>
                    </div>
                  `
                : nothing}

              ${ret.lineItems.length > 0
                ? html`
                    <ul class="list">
                      ${ret.lineItems.map(
                        (li) => html`
                          <li>
                            <span>
                              ${li.quantityRequested} × ${li.name || li.sku || ""}
                              ${li.quantityReceived > 0 && li.quantityReceived !== li.quantityRequested
                                ? html`
                                    <span class="muted small">
                                      (${this._t(
                                        "account.returnReceivedOfRequested",
                                        "Received {0} of {1}",
                                        li.quantityReceived,
                                        li.quantityRequested,
                                      )})
                                    </span>
                                  `
                                : nothing}
                              ${li.returnReasonName ? html`<span class="muted small"> (${li.returnReasonName})</span>` : nothing}
                            </span>
                            <strong>${li.formattedRefundAmount}</strong>
                          </li>
                        `,
                      )}
                    </ul>
                  `
                : nothing}

              ${hasTracking
                ? html`
                    <p class="muted small">
                      ${this._t("account.returnTrackingSummary", "Return shipment: {0}", [ret.carrier, ret.trackingNumber].filter(Boolean).join(" — "))}
                    </p>
                  `
                : nothing}

              ${ret.rejectionReason
                ? html`<p class="muted small">${this._t("account.returnRejectionReason", "Reason: {0}", ret.rejectionReason)}</p>`
                : nothing}

              ${ret.cancellationReason
                ? html`<p class="muted small">${this._t("account.returnCancellationReason", "Cancellation reason: {0}", ret.cancellationReason)}</p>`
                : nothing}

              ${isEditingTracking
                ? html`
                    <form class="form" @submit=${(e: Event) => void this._submitReturnTracking(e, ret.id)}>
                      <label>
                        ${this._t("account.returnCarrierOptional", "Carrier (optional)")}
                        <input
                          type="text"
                          .value=${this._trackingCarrier}
                          @input=${(e: Event) => (this._trackingCarrier = (e.target as HTMLInputElement).value)}
                        />
                      </label>
                      <label>
                        ${this._t("account.returnTrackingNumber", "Tracking Number")}
                        <input
                          type="text"
                          required
                          .value=${this._trackingNumber}
                          @input=${(e: Event) => (this._trackingNumber = (e.target as HTMLInputElement).value)}
                        />
                      </label>
                      <div class="actions">
                        <button type="submit" class="btn primary" ?disabled=${isBusy}>
                          ${this._t("account.saveTracking", "Save Tracking")}
                        </button>
                        <button type="button" class="btn" @click=${() => (this._trackingReturnId = null)}>
                          ${this._t("account.cancel", "Cancel")}
                        </button>
                      </div>
                    </form>
                  `
                : html`
                    <div class="actions">
                      ${ret.canSubmitTracking
                        ? html`
                            <button
                              type="button"
                              class="btn"
                              ?disabled=${isBusy}
                              @click=${() => {
                                this._trackingReturnId = ret.id;
                                this._trackingCarrier = ret.carrier ?? "";
                                this._trackingNumber = ret.trackingNumber ?? "";
                              }}
                            >
                              ${hasTracking
                                ? this._t("account.updateReturnTracking", "Update Return Tracking")
                                : this._t("account.submitReturnTracking", "Add Return Tracking")}
                            </button>
                          `
                        : nothing}
                      ${ret.canCancel
                        ? isConfirmingCancel
                          ? html`
                              <div class="cancel-return-box">
                                <span class="confirm-prompt">${this._t("account.cancelReturnPrompt", "Cancel this return request?")}</span>
                                <label class="small" for=${cancelInputId}>
                                  ${this._t("account.cancelReturnReasonLabel", "Cancellation reason (optional)")}
                                </label>
                                <input
                                  id=${cancelInputId}
                                  type="text"
                                  class="cancel-reason-input"
                                  aria-label=${this._t("account.cancelReturnReasonLabel", "Cancellation reason (optional)")}
                                  placeholder=${this._t("account.cancelReturnReasonPlaceholder", "Optional reason for cancelling...")}
                                  .value=${this._cancelReturnReason}
                                  @input=${(e: Event) => (this._cancelReturnReason = (e.target as HTMLInputElement).value)}
                                />
                                <div class="actions">
                                  <button
                                    type="button"
                                    class="btn danger"
                                    ?disabled=${isBusy}
                                    @click=${() => void this._cancelReturn(ret.id)}
                                  >
                                    ${this._t("account.confirmCancelReturn", "Confirm Cancel")}
                                  </button>
                                  <button
                                    type="button"
                                    class="btn"
                                    @click=${() => {
                                      this._confirmCancelReturnId = null;
                                      this._cancelReturnReason = "";
                                    }}
                                  >
                                    ${this._t("account.keepReturn", "Keep")}
                                  </button>
                                </div>
                              </div>
                            `
                          : html`
                              <button
                                type="button"
                                class="btn danger"
                                ?disabled=${isBusy}
                                @click=${() => {
                                  this._confirmCancelReturnId = ret.id;
                                  this._cancelReturnReason = "";
                                }}
                              >
                                ${this._t("account.cancelReturn", "Cancel Return")}
                              </button>
                            `
                        : nothing}
                    </div>
                  `}
            </article>
          `;
        })}
        </div>
        ${this._hasMoreReturns
          ? html`
              <div class="pagination-bar">
                <span class="muted">
                  ${this._t(
                    "account.showingReturnsOf",
                    "Showing {0} of {1} returns",
                    this._returns.length,
                    Math.max(this._returns.length, this._totalReturns),
                  )}
                </span>
                <button
                  type="button"
                  class="btn"
                  ?disabled=${this._loadingMoreReturns || isBusy}
                  @click=${() => void this._loadMoreReturns()}
                >
                  ${this._loadingMoreReturns
                    ? this._t("account.loadingMore", "Loading...")
                    : this._t("account.loadMoreReturns", "Load more returns")}
                </button>
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderAddresses() {
    const isBusy = Boolean(this._busyAction);
    const idPrefix = `${this._instanceId}-addr`;
    const currentCode = this._addrCountry.trim().toUpperCase();
    const postalOptional = isPostalCodeOptional(currentCode);
    const countryOptions: PortalCountry[] =
      this._countries.length > 0
        ? this._countries.some((c) => c.code === currentCode)
          ? this._countries
          : currentCode
            ? [{ code: currentCode, name: this._addrCountryName || currentCode }, ...this._countries]
            : this._countries
        : currentCode
          ? [{ code: currentCode, name: this._addrCountryName || currentCode }]
          : [];

    const currentRegionCode = this._addrRegionCode.trim().toUpperCase();
    const regionOptions: PortalRegion[] =
      this._regions.length > 0 && currentRegionCode && !this._regions.some((r) => r.regionCode === currentRegionCode)
        ? [{ countryCode: currentCode, regionCode: currentRegionCode, name: this._addrCountyState || currentRegionCode }, ...this._regions]
        : this._regions;

    return html`
      <div>
        <div class="section-header-row">
          <h3 class="section-heading">${this._t("account.addresses", "Addresses")}</h3>
          ${!this._showAddAddress
            ? html`
                <button
                  type="button"
                  class="btn primary"
                  ?disabled=${isBusy}
                  @click=${() => void this._openNewAddressForm()}
                >
                  ${this._t("account.addAddress", "+ Add Address")}
                </button>
              `
            : nothing}
        </div>

        ${this._showAddAddress
          ? html`
              <form class="form card address-form" @submit=${(e: Event) => void this._saveAddress(e)}>
                <h4>
                  ${this._editingAddressId
                    ? this._t("account.editAddressHeading", "Edit Address")
                    : this._t("account.addAddressHeading", "Add Address")}
                </h4>
                <div class="form-grid">
                  <div class="field">
                    <label for="${idPrefix}-label">${this._t("account.addressLabelField", "Address Label (optional)")}</label>
                    <input
                      id="${idPrefix}-label"
                      name="label"
                      maxlength="100"
                      placeholder=${this._t("account.addressLabelPlaceholder", "Label (Home, Office)")}
                      .value=${this._addrLabel}
                      @input=${(e: Event) => (this._addrLabel = (e.target as HTMLInputElement).value)}
                    />
                  </div>
                  <div class="field">
                    <label for="${idPrefix}-type">${this._t("account.addressTypeField", "Address Type")}</label>
                    <select
                      id="${idPrefix}-type"
                      name="addressType"
                      .value=${live(String(this._addrType))}
                      @change=${(e: Event) => (this._addrType = normalizeAddressType((e.target as HTMLSelectElement).value))}
                    >
                      <option value="3" ?selected=${this._addrType === 3}>${this._t("account.addressTypeBoth", "Billing & Shipping")}</option>
                      <option value="2" ?selected=${this._addrType === 2}>${this._t("account.addressTypeShipping", "Shipping")}</option>
                      <option value="1" ?selected=${this._addrType === 1}>${this._t("account.addressTypeBilling", "Billing")}</option>
                    </select>
                  </div>
                </div>
                <div class="form-grid">
                  <div class="field">
                    <label for="${idPrefix}-name">${this._t("account.fullNamePlaceholder", "Full Name")}</label>
                    <input
                      id="${idPrefix}-name"
                      name="name"
                      autocomplete="name"
                      maxlength="200"
                      required
                      .value=${this._addrName}
                      @input=${(e: Event) => (this._addrName = (e.target as HTMLInputElement).value)}
                    />
                  </div>
                  <div class="field">
                    <label for="${idPrefix}-company">${this._t("account.companyPlaceholder", "Company (optional)")}</label>
                    <input
                      id="${idPrefix}-company"
                      name="company"
                      autocomplete="organization"
                      maxlength="200"
                      .value=${this._addrCompany}
                      @input=${(e: Event) => (this._addrCompany = (e.target as HTMLInputElement).value)}
                    />
                  </div>
                </div>
                <div class="field">
                  <label for="${idPrefix}-line1">${this._t("account.addressLine1Placeholder", "Address Line 1")}</label>
                  <input
                    id="${idPrefix}-line1"
                    name="addressOne"
                    autocomplete="address-line1"
                    maxlength="500"
                    required
                    .value=${this._addrLine1}
                    @input=${(e: Event) => (this._addrLine1 = (e.target as HTMLInputElement).value)}
                  />
                </div>
                <div class="field">
                  <label for="${idPrefix}-line2">${this._t("account.addressLine2Placeholder", "Address Line 2 (optional)")}</label>
                  <input
                    id="${idPrefix}-line2"
                    name="addressTwo"
                    autocomplete="address-line2"
                    maxlength="500"
                    .value=${this._addrLine2}
                    @input=${(e: Event) => (this._addrLine2 = (e.target as HTMLInputElement).value)}
                  />
                </div>
                <div class="form-grid">
                  <div class="field">
                    <label for="${idPrefix}-city">${this._t("account.cityPlaceholder", "City")}</label>
                    <input
                      id="${idPrefix}-city"
                      name="townCity"
                      autocomplete="address-level2"
                      maxlength="200"
                      required
                      .value=${this._addrCity}
                      @input=${(e: Event) => (this._addrCity = (e.target as HTMLInputElement).value)}
                    />
                  </div>
                  <div class="field">
                    <label for="${idPrefix}-country">${this._t("account.countryField", "Country")}</label>
                    <select
                      id="${idPrefix}-country"
                      name="countryCode"
                      autocomplete="country"
                      required
                      .value=${live(currentCode)}
                      @change=${(e: Event) => this._handleCountrySelectChange((e.target as HTMLSelectElement).value)}
                    >
                      ${countryOptions.length === 0
                        ? html`<option value="">${this._t("account.selectCountry", "Select country")}</option>`
                        : nothing}
                      ${countryOptions.map(
                        (c) => html`<option value=${c.code} ?selected=${c.code === currentCode}>${c.name}</option>`,
                      )}
                    </select>
                  </div>
                </div>
                <div class="form-grid">
                  <div class="field">
                    <label for="${idPrefix}-region">${this._t("account.regionPlaceholder", "County / Region (optional)")}</label>
                    ${this._loadingRegions
                      ? html`
                          <select id="${idPrefix}-region" name="regionCode" disabled>
                            <option value="">${this._t("account.loadingRegions", "Loading regions...")}</option>
                          </select>
                        `
                      : regionOptions.length > 0
                        ? html`
                            <select
                              id="${idPrefix}-region"
                              name="regionCode"
                              autocomplete="address-level1"
                              .value=${live(currentRegionCode)}
                              @change=${(e: Event) => this._handleRegionSelectChange((e.target as HTMLSelectElement).value)}
                            >
                              <option value="">${this._t("account.selectRegion", "Select region (optional)")}</option>
                              ${regionOptions.map(
                                (r) => html`<option value=${r.regionCode} ?selected=${r.regionCode === currentRegionCode}>${r.name}</option>`,
                              )}
                            </select>
                          `
                        : html`
                            <input
                              id="${idPrefix}-region"
                              name="countyState"
                              autocomplete="address-level1"
                              maxlength="200"
                              .value=${this._addrCountyState}
                              @input=${(e: Event) => {
                                this._addrCountyState = (e.target as HTMLInputElement).value;
                                this._addrRegionCode = "";
                              }}
                            />
                          `}
                  </div>
                  <div class="field">
                    <label for="${idPrefix}-postal">
                      ${postalOptional
                        ? this._t("account.postalCodeOptionalField", "Postcode (optional)")
                        : this._t("account.postalCodePlaceholder", "Postcode")}
                    </label>
                    <input
                      id="${idPrefix}-postal"
                      name="postalCode"
                      autocomplete="postal-code"
                      maxlength="20"
                      ?required=${!postalOptional}
                      .value=${this._addrPostal}
                      @input=${(e: Event) => (this._addrPostal = (e.target as HTMLInputElement).value)}
                    />
                  </div>
                </div>
                <div class="field">
                  <label for="${idPrefix}-phone">${this._t("account.phonePlaceholder", "Phone (optional)")}</label>
                  <input
                    id="${idPrefix}-phone"
                    name="phone"
                    type="tel"
                    autocomplete="tel"
                    maxlength="50"
                    .value=${this._addrPhone}
                    @input=${(e: Event) => (this._addrPhone = (e.target as HTMLInputElement).value)}
                  />
                </div>
                <label class="checkbox-label">
                  <input
                    type="checkbox"
                    .checked=${live(this._addrDefault)}
                    @change=${(e: Event) => (this._addrDefault = (e.target as HTMLInputElement).checked)}
                  />
                  ${this._t("account.setAsDefault", "Set as default")}
                </label>
                <div class="actions">
                  <button type="submit" class="btn primary" ?disabled=${isBusy}>
                    ${this._editingAddressId
                      ? this._t("account.updateAddress", "Update Address")
                      : this._t("account.saveAddress", "Save Address")}
                  </button>
                  <button
                    type="button"
                    class="btn"
                    ?disabled=${isBusy}
                    @click=${() => {
                      this._showAddAddress = false;
                      this._resetAddressForm();
                    }}
                  >
                    ${this._t("account.cancel", "Cancel")}
                  </button>
                </div>
              </form>
            `
          : nothing}

        ${this._tabErrors.addresses && this._addresses.length === 0
          ? this._renderTabError("addresses")
          : this._addresses.length === 0
            ? html`<p class="muted">${this._t("account.noSavedAddresses", "No saved addresses yet.")}</p>`
            : html`
                <div class="cards">
                  ${this._addresses.map((a) => {
                    const isConfirmingDelete = this._confirmDeleteAddressId === a.id;
                    const formatted = [
                      a.company,
                      a.addressOne,
                      a.addressTwo,
                      a.townCity,
                      a.countyState || a.regionCode,
                      a.postalCode,
                      a.country || a.countryCode,
                    ]
                      .map((v) => v?.trim())
                      .filter(Boolean)
                      .join(", ");
                    return html`
                      <article class="card">
                        <div class="card-row">
                          <strong>${a.label || a.name || this._t("account.savedAddressFallback", "Saved Address")}</strong>
                          <span class="badge-group">
                            <span class="badge badge-neutral">${this._formatAddressType(a.addressType)}</span>
                            ${a.isDefault ? html`<span class="badge badge-success">${this._t("account.defaultBadge", "Default")}</span>` : nothing}
                          </span>
                        </div>
                        ${a.name && a.label ? html`<p class="muted">${a.name}</p>` : nothing}
                        <p class="muted">${formatted}</p>
                        ${a.phone ? html`<p class="muted small">${a.phone}</p>` : nothing}
                        <div class="actions">
                          <button type="button" class="btn" ?disabled=${isBusy} @click=${() => this._startEditAddress(a)}>
                            ${this._t("account.edit", "Edit")}
                          </button>
                          ${!a.isDefault
                            ? html`<button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._setDefaultAddress(a.id)}>${this._t("account.makeDefault", "Make Default")}</button>`
                            : nothing}
                          ${isConfirmingDelete
                            ? html`
                                <span class="confirm-prompt" role="alert">
                                  ${this._t("account.deleteAddressPrompt", "Delete this saved address?")}
                                </span>
                                <button
                                  type="button"
                                  class="btn danger"
                                  ?disabled=${isBusy}
                                  @click=${() => void this._deleteAddress(a.id)}
                                >
                                  ${this._t("account.confirmDelete", "Confirm delete")}
                                </button>
                                <button
                                  type="button"
                                  class="btn"
                                  ?disabled=${isBusy}
                                  @click=${() => (this._confirmDeleteAddressId = null)}
                                >
                                  ${this._t("account.cancel", "Cancel")}
                                </button>
                              `
                            : html`
                                <button
                                  type="button"
                                  class="btn danger"
                                  ?disabled=${isBusy}
                                  @click=${() => (this._confirmDeleteAddressId = a.id)}
                                >
                                  ${this._t("account.delete", "Delete")}
                                </button>
                              `}
                        </div>
                      </article>
                    `;
                  })}
                </div>
              `}
      </div>
    `;
  }

  private _renderProfile() {
    const isBusy = Boolean(this._busyAction);
    const isUpdatingPassword = this._busyAction === "change-password";
    const idPrefix = `${this._instanceId}-profile`;
    const pwdInputType = this._showPasswords ? "text" : "password";
    const livePasswordMismatch =
      this._confirmNewPassword.length > 0 && this._newPassword !== this._confirmNewPassword;

    return html`
      <div class="profile-sections">
        <form class="form card profile-form" @submit=${(e: Event) => void this._saveProfile(e)}>
          <h3 class="section-heading">${this._t("account.profileDetailsHeading", "Profile Details")}</h3>
          ${this._profile?.email
            ? html`
                <div class="field">
                  <label for="${idPrefix}-email">${this._t("account.emailField", "Email")}</label>
                  <input
                    id="${idPrefix}-email"
                    type="email"
                    name="email"
                    readonly
                    aria-readonly="true"
                    class="readonly-input"
                    .value=${this._profile.email}
                  />
                </div>
              `
            : nothing}
          <div class="form-grid">
            <div class="field">
              <label for="${idPrefix}-firstName">${this._t("account.firstName", "First Name")}</label>
              <input
                id="${idPrefix}-firstName"
                name="firstName"
                autocomplete="given-name"
                .value=${this._firstName}
                @input=${(e: Event) => (this._firstName = (e.target as HTMLInputElement).value)}
              />
            </div>
            <div class="field">
              <label for="${idPrefix}-lastName">${this._t("account.lastName", "Last Name")}</label>
              <input
                id="${idPrefix}-lastName"
                name="lastName"
                autocomplete="family-name"
                .value=${this._lastName}
                @input=${(e: Event) => (this._lastName = (e.target as HTMLInputElement).value)}
              />
            </div>
          </div>
          <label class="checkbox-label">
            <input
              type="checkbox"
              .checked=${live(this._acceptsMarketing)}
              @change=${(e: Event) => (this._acceptsMarketing = (e.target as HTMLInputElement).checked)}
            />
            ${this._t("account.receivePromotionalEmails", "Receive promotional emails")}
          </label>
          ${this._profile?.marketingOptInLevel === 30 || this._profile?.marketingOptInLevel === "PendingConfirmation"
            ? html`
                <div class="marketing-pending-banner" role="status">
                  <p class="marketing-pending-title">
                    ${this._t("account.marketingPendingTitle", "Marketing subscription pending confirmation")}
                  </p>
                  <p class="muted">
                    ${this._t(
                      "account.marketingConfirmationPendingHint",
                      "Confirmation pending — please check your email to confirm your subscription.",
                    )}
                  </p>
                  <div class="actions">
                    <button
                      type="button"
                      class="btn"
                      ?disabled=${isBusy}
                      @click=${() => void this._resendMarketingConfirmation()}
                    >
                      ${this._busyAction === "resend-marketing-confirmation"
                        ? this._t("account.resendingConfirmationEmail", "Sending...")
                        : this._t("account.resendConfirmationEmail", "Resend confirmation email")}
                    </button>
                    <button
                      type="button"
                      class="btn danger"
                      ?disabled=${isBusy}
                      @click=${() => void this._cancelPendingMarketingOptIn()}
                    >
                      ${this._t("account.cancelPendingOptIn", "Cancel pending opt-in")}
                    </button>
                  </div>
                </div>
              `
            : nothing}
          <div class="actions">
            <button type="submit" class="btn primary" ?disabled=${isBusy}>${this._t("account.saveProfile", "Save Profile")}</button>
          </div>
        </form>

        <form class="form card password-form" @submit=${(e: Event) => void this._changePassword(e)}>
          <div class="card-row">
            <h3 class="section-heading">${this._t("account.changePasswordHeading", "Change Password")}</h3>
            <button
              type="button"
              class="btn btn-subtle"
              aria-pressed=${this._showPasswords ? "true" : "false"}
              @click=${() => (this._showPasswords = !this._showPasswords)}
            >
              ${this._showPasswords
                ? this._t("account.hidePassword", "Hide password")
                : this._t("account.showPassword", "Show password")}
            </button>
          </div>
          ${this._passwordError
            ? html`<div role="alert" class="banner error">${this._passwordError}</div>`
            : nothing}
          ${this._passwordStatus
            ? html`<div role="status" class="banner ok">${this._passwordStatus}</div>`
            : nothing}
          <div class="field">
            <label for="${idPrefix}-currentPassword">${this._t("account.currentPassword", "Current Password")}</label>
            <input
              id="${idPrefix}-currentPassword"
              type=${pwdInputType}
              name="currentPassword"
              autocomplete="current-password"
              required
              .value=${this._currentPassword}
              @input=${(e: Event) => (this._currentPassword = (e.target as HTMLInputElement).value)}
            />
          </div>
          <div class="field">
            <label for="${idPrefix}-newPassword">${this._t("account.newPassword", "New Password")}</label>
            <input
              id="${idPrefix}-newPassword"
              type=${pwdInputType}
              name="newPassword"
              autocomplete="new-password"
              required
              .value=${this._newPassword}
              @input=${(e: Event) => (this._newPassword = (e.target as HTMLInputElement).value)}
            />
          </div>
          <div class="field">
            <label for="${idPrefix}-confirmNewPassword">${this._t("account.confirmNewPassword", "Confirm New Password")}</label>
            <input
              id="${idPrefix}-confirmNewPassword"
              type=${pwdInputType}
              name="confirmNewPassword"
              autocomplete="new-password"
              required
              aria-invalid=${livePasswordMismatch ? "true" : "false"}
              .value=${this._confirmNewPassword}
              @input=${(e: Event) => (this._confirmNewPassword = (e.target as HTMLInputElement).value)}
            />
            ${livePasswordMismatch
              ? html`<span class="field-hint-error" role="status">${this._t("account.passwordsDoNotMatch", "New password and confirmation do not match.")}</span>`
              : nothing}
          </div>
          ${this._passwordErrors.length > 0
            ? html`
                <ul class="validation-errors" role="alert">
                  ${this._passwordErrors.map((err) => html`<li>${err}</li>`)}
                </ul>
              `
            : nothing}
          <div class="actions">
            <button type="submit" class="btn primary" ?disabled=${isBusy}>
              ${isUpdatingPassword
                ? this._t("account.updatingPassword", "Updating...")
                : this._t("account.updatePassword", "Update Password")}
            </button>
          </div>
        </form>
      </div>
    `;
  }

  private _renderGiftCards() {
    const locale = this._resolveCulture() || undefined;
    if (this._tabErrors["gift-cards"] && this._giftCards.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.giftCards", "Gift Cards & Store Credit")}</h3>
          ${this._renderTabError("gift-cards")}
        </div>
      `;
    }
    if (this._giftCards.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.giftCards", "Gift Cards & Store Credit")}</h3>
          <p class="muted">${this._t("account.noGiftCards", "You do not have any gift cards or store credit associated with your account.")}</p>
        </div>
      `;
    }

    const activeStoreCredits = this._giftCards.filter(
      (gc) =>
        (gc.isStoreCredit || gc.cardType === "StoreCredit") &&
        gc.currentBalance > 0 &&
        gc.status.toLowerCase() === "active" &&
        (!gc.expirationDate || Date.parse(gc.expirationDate) > Date.now()),
    );
    const oneClickEligibleCredits = activeStoreCredits.filter(
      (gc) => gc.eligibleForOneClickCheckout !== false && !gc.hasPin,
    );
    const hasPinProtectedCredits = activeStoreCredits.some((gc) => gc.hasPin || gc.eligibleForOneClickCheckout === false);
    const creditTotalsByCurrency = new Map<string, number>();
    for (const sc of activeStoreCredits) {
      const code = (sc.currencyCode || "USD").toUpperCase();
      creditTotalsByCurrency.set(code, (creditTotalsByCurrency.get(code) ?? 0) + sc.currentBalance);
    }

    return html`
      <div>
        <h3 class="section-heading">${this._t("account.giftCards", "Gift Cards & Store Credit")}</h3>
        ${creditTotalsByCurrency.size > 0
          ? html`
              <article class="card store-credit-summary-card" data-testid="account-store-credit-summary">
                <div class="card-row">
                  <div>
                    <strong>${this._t("account.storeCreditBalanceHeading", "Available Store Credit")}</strong>
                    <p class="muted store-credit-hint">
                      ${oneClickEligibleCredits.length > 0
                        ? this._t("account.storeCreditCheckoutHint", "Apply your store credit with 1 click at checkout.")
                        : nothing}${oneClickEligibleCredits.length > 0 && hasPinProtectedCredits ? " " : ""}${hasPinProtectedCredits
                        ? this._t("account.storeCreditPinNote", "PIN-protected cards can be redeemed with their code and PIN at checkout.")
                        : nothing}
                    </p>
                  </div>
                  <div class="store-credit-totals">
                    ${Array.from(creditTotalsByCurrency.entries()).map(
                      ([currency, total]) => html`
                        <div class="numeric store-credit-amount">
                          ${formatMoney(total, currency, locale)}
                        </div>
                      `,
                    )}
                  </div>
                </div>
              </article>
            `
          : nothing}
        <div class="cards">
          ${this._giftCards.map(
            (gc) => {
              const isCredit = Boolean(gc.isStoreCredit || gc.cardType === "StoreCredit");
              const typeBadge = isCredit
                ? this._t("account.storeCreditBadge", "Store Credit")
                : this._t("account.giftCardBadge", "Gift Card");
              return html`
                <article class="card">
                  <div class="card-row">
                    <div class="gift-card-code-row">
                      <span class="badge">${typeBadge}</span>
                      ${gc.hasPin
                        ? html`<span class="badge">${this._t("account.pinProtectedBadge", "PIN Protected")}</span>`
                        : nothing}
                      <code>${gc.maskedCode}</code>
                    </div>
                    <strong class="numeric">${gc.formattedBalance ?? gc.formattedCurrentBalance ?? formatMoney(gc.currentBalance, gc.currencyCode, locale)}</strong>
                  </div>
                  <p class="muted">
                    ${this._t("account.statusLabel", "Status: {0}", this._formatGiftCardStatus(gc.status))}
                    ${gc.expirationDate ? ` • ${this._t("account.expiresOn", "Expires {0}", this._formatDay(gc.expirationDate))}` : ""}
                  </p>
                </article>
              `;
            },
          )}
        </div>
      </div>
    `;
  }

  private _renderDownloads() {
    if (this._tabErrors.downloads && this._downloads.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.downloads", "Downloads")}</h3>
          ${this._renderTabError("downloads")}
        </div>
      `;
    }
    if (this._downloads.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.downloads", "Downloads")}</h3>
          <p class="muted">${this._t("account.noDownloads", "No digital downloads available.")}</p>
        </div>
      `;
    }
    return html`
      <div>
        <h3 class="section-heading">${this._t("account.downloads", "Downloads")}</h3>
        <ul class="list">
          ${this._downloads.map((d) => {
            const safeDownloadUrl = resolveSafeUrl(d.downloadUrl, true);
            return html`
              <li>
                <span>${d.fileName}</span>
                ${d.isExpired || d.isDownloadLimitReached || !safeDownloadUrl
                  ? html`<span class="muted">${this._t("account.unavailable", "Unavailable")}</span>`
                  : html`<a class="btn" href=${safeDownloadUrl}>${this._t("account.download", "Download")}</a>`}
              </li>
            `;
          })}
        </ul>
      </div>
    `;
  }

  private _hasActiveSubscriptionsForProvider(providerAlias?: string | null): boolean {
    const normalized = providerAlias?.trim().toLowerCase() ?? "";
    return this._subscriptions.some((sub) => {
      const status = normalizeSubscriptionStatus(sub.status);
      const isActiveLike =
        status === "Active" || status === "Trialing" || status === "PastDue" || status === "Paused";
      if (!isActiveLike) return false;
      if (!normalized || !sub.paymentProviderAlias) return true;
      return sub.paymentProviderAlias.trim().toLowerCase() === normalized;
    });
  }

  private _renderPaymentMethods() {
    const isBusy = Boolean(this._busyAction);
    const isConfirmingVault = Boolean(this._busyAction?.startsWith("vault-confirm:"));
    const isSettingUpVault = Boolean(this._busyAction?.startsWith("vault-setup:"));

    return html`
      <div>
        <div class="section-header-row">
          <h3 class="section-heading">${this._t("account.savedCards", "Saved Cards")}</h3>
          ${this._vaultProviders.length > 0 && !this._showAddPaymentMethod
            ? html`
                <button
                  type="button"
                  class="btn primary"
                  ?disabled=${isBusy}
                  @click=${() => this._openAddPaymentMethod()}
                >
                  ${this._t("account.addPaymentMethod", "+ Add Payment Method")}
                </button>
              `
            : nothing}
        </div>

        ${this._showAddPaymentMethod
          ? this._vaultSetupSession
            ? html`
                <form class="form card vault-form" @submit=${(e: Event) => void this._submitVaultConfirm(e)}>
                  <h4>${this._t("account.addPaymentMethodHeading", "Add Payment Method")}</h4>
                  ${this._vaultSdkMode === "error"
                    ? html`
                        <div class="tab-error-card" role="alert">
                          <p>${this._vaultSdkError || this._t("account.paymentFormLoadError", "Unable to load payment form.")}</p>
                          <div class="actions">
                            <button
                              type="button"
                              class="btn primary"
                              ?disabled=${isBusy || this._vaultSdkLoading}
                              @click=${() => void this._retryVaultSdkMount()}
                            >
                              ${this._t("account.tryAgain", "Try again")}
                            </button>
                            <button type="button" class="btn" ?disabled=${isBusy} @click=${() => this._closeAddPaymentMethod()}>
                              ${this._t("account.cancel", "Cancel")}
                            </button>
                          </div>
                        </div>
                      `
                    : html`
                        ${this._vaultSdkMode === "stripe" || this._vaultSdkMode === "braintree"
                          ? html`
                              ${this._vaultSdkLoading
                                ? html`<p class="muted" aria-live="polite">${this._t("account.loadingPaymentForm", "Loading payment form...")}</p>`
                                : nothing}
                              <div class="vault-mount">
                                <slot name="vault-mount"></slot>
                              </div>
                            `
                          : html`
                              <div class="vault-mount">
                                <slot name="vault-custom-form">
                                  <p class="muted small">
                                    ${this._t(
                                      "account.customVaultProviderNotice",
                                      "Follow your payment provider's instructions to complete payment method setup.",
                                    )}
                                  </p>
                                </slot>
                              </div>
                            `}
                        <label class="checkbox-label">
                          <input
                            type="checkbox"
                            .checked=${live(this._vaultSetAsDefault)}
                            @change=${(e: Event) => (this._vaultSetAsDefault = (e.target as HTMLInputElement).checked)}
                          />
                          ${this._t("account.setDefaultPaymentMethod", "Set as default payment method")}
                        </label>
                        <div class="actions">
                          <button type="submit" class="btn primary" ?disabled=${isBusy || this._vaultSdkLoading}>
                            ${isConfirmingVault
                              ? this._t("account.savingPaymentMethod", "Saving...")
                              : this._t("account.savePaymentMethod", "Save Payment Method")}
                          </button>
                          <button type="button" class="btn" ?disabled=${isBusy} @click=${() => this._closeAddPaymentMethod()}>
                            ${this._t("account.cancel", "Cancel")}
                          </button>
                        </div>
                      `}
                </form>
              `
            : html`
                <form class="form card vault-form" @submit=${(e: Event) => void this._startVaultSetup(e)}>
                  <h4>${this._t("account.addPaymentMethodHeading", "Add Payment Method")}</h4>
                  ${isSettingUpVault
                    ? html`<p class="muted" aria-live="polite">${this._t("account.loadingPaymentForm", "Loading payment form...")}</p>`
                    : html`
                        ${this._vaultProviders.length > 1
                          ? html`
                              <div class="field">
                                <label for="${this._instanceId}-vault-provider">
                                  ${this._t("account.paymentProvider", "Payment Provider")}
                                </label>
                                <select
                                  id="${this._instanceId}-vault-provider"
                                  name="providerAlias"
                                  .value=${live(this._selectedVaultProvider)}
                                  @change=${(e: Event) => (this._selectedVaultProvider = (e.target as HTMLSelectElement).value)}
                                >
                                  ${this._vaultProviders.map(
                                    (p) => html`<option value=${p.alias} ?selected=${p.alias === this._selectedVaultProvider}>${p.displayName}</option>`,
                                  )}
                                </select>
                              </div>
                            `
                          : html`
                              <p class="muted">
                                ${this._t("account.paymentProvider", "Payment Provider")}:
                                <strong>${this._vaultProviders[0]?.displayName}</strong>
                              </p>
                            `}
                        <label class="checkbox-label">
                          <input
                            type="checkbox"
                            .checked=${live(this._vaultSetAsDefault)}
                            @change=${(e: Event) => (this._vaultSetAsDefault = (e.target as HTMLInputElement).checked)}
                          />
                          ${this._t("account.setDefaultPaymentMethod", "Set as default payment method")}
                        </label>
                      `}
                  <div class="actions">
                    ${!isSettingUpVault
                      ? html`
                          <button type="submit" class="btn primary" ?disabled=${isBusy || !this._selectedVaultProvider}>
                            ${this._t("account.continueToSetup", "Continue")}
                          </button>
                        `
                      : nothing}
                    <button type="button" class="btn" ?disabled=${isBusy} @click=${() => this._closeAddPaymentMethod()}>
                      ${this._t("account.cancel", "Cancel")}
                    </button>
                  </div>
                </form>
              `
          : nothing}

        ${this._tabErrors["payment-methods"] && this._paymentMethods.length === 0
          ? this._renderTabError("payment-methods")
          : this._paymentMethods.length === 0
            ? html`<p class="muted">${this._t("account.noPaymentMethods", "No saved payment methods on file.")}</p>`
            : html`
                <div class="cards">
                  ${this._paymentMethods.map((m) => {
                    const isConfirmingDelete = this._confirmDeletePaymentMethodId === m.id;
                    const showDefaultWarning = m.isDefault && this._paymentMethods.length > 1;
                    const showSubscriptionWarning = this._hasActiveSubscriptionsForProvider(m.providerAlias);
                    return html`
                      <article class="card">
                        <div class="card-row">
                          <span>
                            <strong>${m.displayLabel}</strong>
                            ${m.expiryFormatted ? html` <span class="muted">(${this._t("account.expShort", "exp {0}", m.expiryFormatted)})</span>` : nothing}
                          </span>
                          <span class="badge-group">
                            ${m.isExpired ? html`<span class="badge expired badge-danger">${this._t("account.expiredBadge", "Expired")}</span>` : nothing}
                            ${m.isDefault ? html`<span class="badge badge-success">${this._t("account.defaultBadge", "Default")}</span>` : nothing}
                          </span>
                        </div>
                        <div class="actions">
                          ${!m.isDefault
                            ? html`
                                <button
                                  type="button"
                                  class="btn"
                                  ?disabled=${isBusy}
                                  @click=${() => void this._setDefaultPaymentMethod(m.id)}
                                >
                                  ${this._t("account.makeDefault", "Make Default")}
                                </button>
                              `
                            : nothing}
                          ${isConfirmingDelete
                            ? html`
                                <div class="confirm-delete-box" role="alert">
                                  <span class="confirm-prompt">
                                    ${this._t("account.removePaymentMethodPrompt", "Remove this saved payment method?")}
                                  </span>
                                  ${showDefaultWarning
                                    ? html`<p class="muted small">${this._t("account.removeDefaultPaymentMethodWarning", "This is your default payment method. Another saved method will become your default if available.")}</p>`
                                    : nothing}
                                  ${showSubscriptionWarning
                                    ? html`<p class="alert-text small">${this._t("account.removePaymentMethodSubscriptionWarning", "You have active subscriptions with this provider. Removing this method may affect upcoming renewals.")}</p>`
                                    : nothing}
                                  <div class="actions">
                                    <button
                                      type="button"
                                      class="btn danger"
                                      ?disabled=${isBusy}
                                      @click=${() => void this._deletePaymentMethod(m.id)}
                                    >
                                      ${this._t("account.confirmRemove", "Confirm remove")}
                                    </button>
                                    <button
                                      type="button"
                                      class="btn"
                                      ?disabled=${isBusy}
                                      @click=${() => (this._confirmDeletePaymentMethodId = null)}
                                    >
                                      ${this._t("account.cancel", "Cancel")}
                                    </button>
                                  </div>
                                </div>
                              `
                            : html`
                                <button
                                  type="button"
                                  class="btn danger"
                                  ?disabled=${isBusy}
                                  @click=${() => (this._confirmDeletePaymentMethodId = m.id)}
                                >
                                  ${this._t("account.delete", "Delete")}
                                </button>
                              `}
                        </div>
                      </article>
                    `;
                  })}
                </div>
              `}
      </div>
    `;
  }

  private _renderSubscriptions() {
    const locale = this._resolveCulture() || undefined;
    if (this._tabErrors.subscriptions && this._subscriptions.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.subscriptions", "Subscriptions")}</h3>
          ${this._renderTabError("subscriptions")}
        </div>
      `;
    }
    if (this._subscriptions.length === 0) {
      return html`
        <div>
          <h3 class="section-heading">${this._t("account.subscriptions", "Subscriptions")}</h3>
          <p class="muted">${this._t("account.noSubscriptions", "You do not have any active subscriptions.")}</p>
        </div>
      `;
    }
    const isBusy = Boolean(this._busyAction);
    return html`
      <div>
        <h3 class="section-heading">${this._t("account.subscriptions", "Subscriptions")}</h3>
        <div class="cards">
        ${this._subscriptions.map(
          (sub) => {
            const statusName = normalizeSubscriptionStatus(sub.status);
            const displayStatus = this._formatSubscriptionStatus(statusName, sub.statusLabel);
            const cadence = this._formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount);
            const qty = Math.max(1, sub.quantity || 1);
            const recurringTotal = sub.renewalTotal ?? sub.amount * qty;
            const pendingRenewal = this._describePendingRenewal(sub);
            const supportsPause = sub.capabilities?.supportsPause ?? true;
            const supportsQuantityChange = sub.capabilities?.supportsQuantityChange ?? false;
            const supportsPortal = sub.capabilities?.supportsCustomerPortal ?? true;
            const supportsCancelAtPeriodEnd = sub.capabilities?.supportsCancelAtPeriodEnd ?? true;
            const supportsSkip = sub.capabilities?.supportsSkipNextBilling ?? false;
            const supportsPaymentChange = sub.capabilities?.supportsPaymentMethodChange ?? false;
            const isActionable = statusName !== "Cancelled" && statusName !== "Ended";
            const canPause = (statusName === "Active" || statusName === "Trialing") && supportsPause;
            const canSkip =
              (statusName === "Active" || statusName === "Trialing") &&
              !sub.isPaused &&
              !sub.cancelAtPeriodEnd &&
              supportsSkip;
            const canResume =
              statusName === "Paused" ||
              ((statusName === "Active" || statusName === "Trialing") && sub.cancelAtPeriodEnd);
            const canCancel =
              isActionable &&
              !(supportsCancelAtPeriodEnd && sub.cancelAtPeriodEnd);
            const eligibleSavedMethods = this._paymentMethods.filter(
              (m) =>
                !m.isExpired &&
                m.providerAlias?.toLowerCase() === sub.paymentProviderAlias.toLowerCase(),
            );
            const canSwitchPaymentMethod = isActionable && supportsPaymentChange && eligibleSavedMethods.length > 0;
            const safeApprovalUrl = getSafeTrackingUrl(sub.approvalRedirectUrl ?? undefined);
            const isConfirmingCancel = this._confirmCancelSubscriptionId === sub.id;
            const isConfirmingSkip = this._confirmSkipSubscriptionId === sub.id;
            const isEditingQty = this._editingSubQtyId === sub.id;
            const quantityPriceChange = isEditingQty ? this._getSubQuantityPriceChange() : null;
            const isEditingAddr = this._editingSubAddressId === sub.id;
            const isEditingPm = this._editingSubPaymentId === sub.id;
            const shippingLines = !sub.isDigitalProduct ? formatAddressLines(sub.shippingAddress) : [];
            const isExpanded = this._expandedSubscriptionId === sub.id;
            const detail = this._subscriptionDetails[sub.id];
            const isLoadingDetail = this._loadingSubscriptionDetailId === sub.id;

            return html`
              <article class="card">
                <div class="card-row">
                  <div>
                    <strong>${sub.planName}</strong>
                    ${sub.sellingPlanName
                      ? html`<span class="muted small"> · ${sub.sellingPlanName}</span>`
                      : nothing}
                  </div>
                  <strong>
                    ${formatMoney(recurringTotal, sub.currencyCode, locale)}
                    <span class="muted small">(${cadence})</span>
                  </strong>
                </div>
                <p class="muted">
                  ${this._t("account.statusLabel", "Status: {0}", displayStatus)} • ${this._t("account.qtyShort", "Qty {0}", qty)}
                  ${qty > 1 ? ` (${formatMoney(sub.amount, sub.currencyCode, locale)} ea)` : ""}
                  ${sub.estimatedShippingCost != null
                    ? ` • ${this._t("checkout.renewalIncludesShipping", "Includes {0} shipping", formatMoney(sub.estimatedShippingCost, sub.currencyCode, locale))}`
                    : sub.hasFreeRenewalShipping
                      ? ` • ${this._t("checkout.renewalFreeShipping", "Free shipping on renewals")}`
                      : ""}
                  ${sub.trialEndsAt ? ` • ${this._t("account.trialEnds", "Trial ends {0}", this._formatDay(sub.trialEndsAt))}` : ""}
                  ${sub.nextBillingDate ? ` • ${this._t("account.nextBilling", "Next billing {0}", this._formatDay(sub.nextBillingDate))}` : ""}
                  ${sub.nextDeliverySkippedUntilUtc
                    ? ` • ${this._t("account.deliverySkippedUntil", "Skipped until {0}", this._formatDay(sub.nextDeliverySkippedUntilUtc))}`
                    : ""}
                  ${sub.cancelAtPeriodEnd ? ` • ${this._t("account.cancelsAtPeriodEnd", "Cancels at period end")}` : ""}
                </p>
                ${sub.savedPaymentMethodLabel || shippingLines.length > 0
                  ? html`
                      <div class="muted small" style="display: grid; gap: 4px; margin-bottom: 8px;">
                        ${sub.savedPaymentMethodLabel
                          ? html`<div><strong>${this._t("account.paymentMethodLabel", "Payment method")}:</strong> ${sub.savedPaymentMethodLabel}</div>`
                          : nothing}
                        ${shippingLines.length > 0
                          ? html`
                              <div>
                                <strong>${this._t("account.shippingToLabel", "Ships to")}:</strong> ${shippingLines.join(", ")}
                              </div>
                            `
                          : nothing}
                      </div>
                    `
                  : nothing}
                ${statusName === "PastDue" || (sub.paymentFailureCount ?? 0) > 0
                  ? html`
                      <p class="small alert-text" role="alert">
                        ${this._t(
                          "account.subscriptionPaymentFailedNotice",
                          "Your last recurring payment failed. Please update your payment method to keep your subscription active.",
                        )}
                      </p>
                    `
                  : nothing}
                ${pendingRenewal
                  ? html`<p class="small" role="status" data-testid="pending-renewal">${pendingRenewal}</p>`
                  : nothing}
                <div class="actions">
                  ${safeApprovalUrl
                    ? html`
                        <a class="btn primary" href=${safeApprovalUrl} target="_blank" rel="noopener noreferrer">
                          ${this._t("account.completeSubscriptionApproval", "Complete Recurring Approval")}
                        </a>
                      `
                    : nothing}
                  ${canSkip
                    ? html`
                        <button
                          type="button"
                          class="btn"
                          ?disabled=${isBusy}
                          @click=${() => {
                            const willOpen = !isConfirmingSkip;
                            this._closeSubscriptionInlinePanels();
                            if (willOpen) {
                              this._confirmSkipSubscriptionId = sub.id;
                            }
                          }}
                        >
                          ${this._t("account.skipNextDelivery", "Skip Next Delivery")}
                        </button>
                      `
                    : nothing}
                  ${isActionable && supportsQuantityChange
                    ? html`
                        <button
                          type="button"
                          class="btn"
                          ?disabled=${isBusy}
                          @click=${() => {
                            const willOpen = !isEditingQty;
                            this._closeSubscriptionInlinePanels();
                            if (willOpen) {
                              this._editingSubQtyId = sub.id;
                              this._editingSubQtyValue = qty;
                            }
                          }}
                        >
                          ${this._t("account.updateQuantity", "Update Quantity")}
                        </button>
                      `
                    : nothing}
                  ${isActionable && !sub.isDigitalProduct
                    ? html`
                        <button
                          type="button"
                          class="btn"
                          ?disabled=${isBusy}
                          @click=${() => {
                            const willOpen = !isEditingAddr;
                            this._closeSubscriptionInlinePanels();
                            if (willOpen) {
                              this._editingSubAddressId = sub.id;
                              this._editingSubAddress = { ...(sub.shippingAddress ?? {}) };
                              void this._ensureCountriesLoaded();
                              void this._loadSubRegionsForCountry(this._editingSubAddress.countryCode ?? "");
                            }
                          }}
                        >
                          ${this._t("account.editShippingAddress", "Shipping Address")}
                        </button>
                      `
                    : nothing}
                  ${canSwitchPaymentMethod
                    ? html`
                        <button
                          type="button"
                          class="btn"
                          ?disabled=${isBusy}
                          @click=${() => {
                            const willOpen = !isEditingPm;
                            this._closeSubscriptionInlinePanels();
                            if (willOpen) {
                              this._editingSubPaymentId = sub.id;
                              this._editingSubPaymentMethodId =
                                sub.savedPaymentMethodId || eligibleSavedMethods[0]?.id || "";
                            }
                          }}
                        >
                          ${this._t("account.switchPaymentMethod", "Switch Payment Method")}
                        </button>
                      `
                    : nothing}
                  ${canPause
                    ? html`<button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "pause")}>${this._t("account.pause", "Pause")}</button>`
                    : nothing}
                  ${canResume
                    ? html`<button type="button" class="btn primary" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "resume")}>${this._t("account.resume", "Resume")}</button>`
                    : nothing}
                  ${isActionable && supportsPortal
                    ? html`
                        <button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._openBillingPortal(sub.id)}>
                          ${this._t("account.manageBilling", "Manage Billing")}
                        </button>
                      `
                    : nothing}
                  ${canCancel
                    ? isConfirmingCancel
                      ? html`
                          <span class="confirm-prompt" role="alert">
                            ${supportsCancelAtPeriodEnd
                              ? this._t("account.cancelAtPeriodEndPrompt", "Cancel at end of billing period?")
                              : this._t("account.cancelImmediatePrompt", "Cancel this subscription immediately? Recurring billing will stop right away.")}
                          </span>
                          <button
                            type="button"
                            class="btn danger"
                            ?disabled=${isBusy}
                            @click=${() => void this._subscriptionAction(sub.id, "cancel", supportsCancelAtPeriodEnd)}
                          >
                            ${this._t("account.confirmCancel", "Confirm cancel")}
                          </button>
                          <button
                            type="button"
                            class="btn"
                            ?disabled=${isBusy}
                            @click=${() => (this._confirmCancelSubscriptionId = null)}
                          >
                            ${this._t("account.keepSubscription", "Keep subscription")}
                          </button>
                        `
                      : html`
                          <button
                            type="button"
                            class="btn danger"
                            ?disabled=${isBusy}
                            @click=${() => {
                              this._closeSubscriptionInlinePanels();
                              this._confirmCancelSubscriptionId = sub.id;
                            }}
                          >
                            ${this._t("account.cancel", "Cancel")}
                          </button>
                        `
                    : nothing}
                  <button
                    type="button"
                    class="btn"
                    aria-expanded=${isExpanded ? "true" : "false"}
                    @click=${() => void this._toggleSubscriptionDetail(sub.id)}
                  >
                    ${isExpanded
                      ? this._t("account.hideBillingHistory", "Hide billing history")
                      : this._t("account.billingHistory", "Billing history")}
                  </button>
                </div>
                ${isConfirmingSkip
                  ? html`
                      <form
                        class="form sub-inline-panel"
                        data-testid="sub-confirm-skip"
                        @submit=${(e: Event) => {
                          e.preventDefault();
                          void this._skipSubscriptionNextDelivery(sub.id);
                        }}
                      >
                        ${this._subInlineError
                          ? html`<p class="small alert-text sub-inline-error" role="alert">${this._subInlineError}</p>`
                          : nothing}
                        <p class="confirm-prompt" role="alert" style="margin: 0;">
                          ${this._t("account.skipNextConfirmPrompt", "Skip your next scheduled delivery?")}
                        </p>
                        <div class="actions">
                          <button type="submit" class="btn primary" ?disabled=${isBusy}>
                            ${this._t("account.confirmSkip", "Confirm skip")}
                          </button>
                          <button
                            type="button"
                            class="btn"
                            ?disabled=${isBusy}
                            @click=${() => this._closeSubscriptionInlinePanels()}
                          >
                            ${this._t("account.cancel", "Cancel")}
                          </button>
                        </div>
                      </form>
                    `
                  : nothing}
                ${isEditingQty
                  ? html`
                      <form
                        class="form sub-inline-panel"
                        data-testid="sub-edit-quantity"
                        @submit=${(e: Event) => {
                          e.preventDefault();
                          void this._saveSubscriptionQuantity(sub);
                        }}
                      >
                        ${this._subInlineError
                          ? html`<p class="small alert-text sub-inline-error" role="alert">${this._subInlineError}</p>`
                          : nothing}
                        <div role="status" data-testid="sub-quantity-price-change">
                          ${quantityPriceChange
                            ? html`<p class="small sub-price-change">
                                ${this._t(
                                  "account.renewalQuantityPriceChange",
                                  "With this quantity each renewal goes up from {0} to {1}. Nothing has changed yet.",
                                  quantityPriceChange.current,
                                  quantityPriceChange.next,
                                )}
                              </p>`
                            : nothing}
                        </div>
                        <label class="small sub-field-label" for=${`sub-qty-${sub.id}`}>
                          ${this._t("account.quantityLabel", "Quantity")}
                        </label>
                        <div class="actions">
                          <input
                            id=${`sub-qty-${sub.id}`}
                            type="number"
                            min="1"
                            max="999"
                            required
                            class="input"
                            style="max-width: 110px;"
                            .value=${String(this._editingSubQtyValue)}
                            @input=${(e: Event) =>
                              (this._editingSubQtyValue = Math.max(1, Number((e.target as HTMLInputElement).value) || 1))}
                          />
                          <button type="submit" class="btn primary" ?disabled=${isBusy}>
                            ${quantityPriceChange
                              ? this._t("account.confirmRenewalPrice", "Agree to {0} per renewal and save", quantityPriceChange.next)
                              : this._t("account.save", "Save")}
                          </button>
                          <button
                            type="button"
                            class="btn"
                            @click=${() => this._closeSubscriptionInlinePanels()}
                          >
                            ${this._t("account.cancel", "Cancel")}
                          </button>
                        </div>
                      </form>
                    `
                  : nothing}
                ${isEditingPm
                  ? html`
                      <form
                        class="form sub-inline-panel"
                        data-testid="sub-edit-payment-method"
                        @submit=${(e: Event) => {
                          e.preventDefault();
                          void this._saveSubscriptionPaymentMethod(sub.id);
                        }}
                      >
                        ${this._subInlineError
                          ? html`<p class="small alert-text sub-inline-error" role="alert">${this._subInlineError}</p>`
                          : nothing}
                        <label class="small sub-field-label" for=${`sub-pm-${sub.id}`}>
                          ${this._t("account.selectPaymentMethodLabel", "Select saved payment method")}
                        </label>
                        <div class="actions">
                          <select
                            id=${`sub-pm-${sub.id}`}
                            class="input"
                            required
                            .value=${this._editingSubPaymentMethodId}
                            @change=${(e: Event) =>
                              (this._editingSubPaymentMethodId = (e.target as HTMLSelectElement).value)}
                          >
                            ${eligibleSavedMethods.map(
                              (m) => html`
                                <option value=${m.id} ?selected=${m.id === this._editingSubPaymentMethodId}>
                                  ${m.displayLabel}${m.expiryFormatted ? ` (${m.expiryFormatted})` : ""}
                                </option>
                              `,
                            )}
                          </select>
                          <button
                            type="submit"
                            class="btn primary"
                            ?disabled=${isBusy || !this._editingSubPaymentMethodId}
                          >
                            ${this._t("account.save", "Save")}
                          </button>
                          <button
                            type="button"
                            class="btn"
                            @click=${() => this._closeSubscriptionInlinePanels()}
                          >
                            ${this._t("account.cancel", "Cancel")}
                          </button>
                        </div>
                      </form>
                    `
                  : nothing}
                ${isEditingAddr
                  ? (() => {
                      const subCountryCode = (this._editingSubAddress.countryCode ?? "").trim().toUpperCase();
                      const subCountryOptions: PortalCountry[] =
                        subCountryCode && !this._countries.some((c) => c.code === subCountryCode)
                          ? [{ code: subCountryCode, name: this._editingSubAddress.country?.trim() || subCountryCode }, ...this._countries]
                          : this._countries;
                      const subRegionCode = (this._editingSubAddress.regionCode ?? "").trim().toUpperCase();
                      const subRegionOptions: PortalRegion[] =
                        subRegionCode && this._subRegions.length > 0 && !this._subRegions.some((r) => r.regionCode === subRegionCode)
                          ? [
                              {
                                countryCode: subCountryCode,
                                regionCode: subRegionCode,
                                name: this._editingSubAddress.countyState?.trim() || subRegionCode,
                              },
                              ...this._subRegions,
                            ]
                          : this._subRegions;
                      const subPostalOptional = isPostalCodeOptional(subCountryCode);
                      const priceChange = this._getSubAddressPriceChange();
                      return html`
                        <form
                          class="form sub-inline-panel"
                          data-testid="sub-edit-shipping-address"
                          @submit=${(e: Event) => {
                            e.preventDefault();
                            void this._saveSubscriptionShippingAddress(sub.id);
                          }}
                        >
                          ${this._subInlineError
                            ? html`<p class="small alert-text sub-inline-error" role="alert">${this._subInlineError}</p>`
                            : nothing}
                          ${this._addresses.length > 0
                            ? html`
                                <div class="sub-field-group">
                                  <label class="small sub-field-label" for=${`sub-copy-addr-${sub.id}`}>
                                    ${this._t("account.copyFromSavedAddress", "Copy from saved address")}
                                  </label>
                                  <select
                                    id=${`sub-copy-addr-${sub.id}`}
                                    class="input"
                                    @change=${(e: Event) => {
                                      const chosenId = (e.target as HTMLSelectElement).value;
                                      const found = this._addresses.find((a) => a.id === chosenId);
                                      if (found) {
                                        this._editingSubAddress = {
                                          name: found.name,
                                          company: found.company,
                                          addressOne: found.addressOne,
                                          addressTwo: found.addressTwo,
                                          townCity: found.townCity,
                                          countyState: found.countyState,
                                          regionCode: found.regionCode,
                                          postalCode: found.postalCode,
                                          country: found.country,
                                          countryCode: found.countryCode,
                                          phone: found.phone,
                                        };
                                        void this._loadSubRegionsForCountry(found.countryCode ?? "");
                                      }
                                    }}
                                  >
                                    <option value="">— ${this._t("account.chooseSavedAddress", "Choose an address...")} —</option>
                                    ${this._addresses.map(
                                      (a) => html`
                                        <option value=${a.id}>
                                          ${a.label || a.addressOne || a.name} (${a.townCity ?? ""}, ${a.countryCode ?? ""})
                                        </option>
                                      `,
                                    )}
                                  </select>
                                </div>
                              `
                            : nothing}
                          <div class="sub-address-grid">
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-name-${sub.id}`}>
                                ${this._t("account.fullNameLabel", "Full Name")}
                              </label>
                              <input
                                id=${`sub-addr-name-${sub.id}`}
                                class="input"
                                autocomplete="name"
                                placeholder=${this._t("account.fullNamePlaceholder", "Full Name")}
                                .value=${this._editingSubAddress.name ?? ""}
                                @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, name: (e.target as HTMLInputElement).value })}
                              />
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-line1-${sub.id}`}>
                                ${this._t("account.addressLine1Label", "Street address")} *
                              </label>
                              <input
                                id=${`sub-addr-line1-${sub.id}`}
                                class="input"
                                required
                                autocomplete="address-line1"
                                placeholder=${this._t("account.addressLine1Placeholder", "Street address *")}
                                .value=${this._editingSubAddress.addressOne ?? ""}
                                @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, addressOne: (e.target as HTMLInputElement).value })}
                              />
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-line2-${sub.id}`}>
                                ${this._t("account.addressLine2Label", "Apt / Suite")}
                              </label>
                              <input
                                id=${`sub-addr-line2-${sub.id}`}
                                class="input"
                                autocomplete="address-line2"
                                placeholder=${this._t("account.addressLine2Placeholder", "Apt / Suite")}
                                .value=${this._editingSubAddress.addressTwo ?? ""}
                                @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, addressTwo: (e.target as HTMLInputElement).value })}
                              />
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-city-${sub.id}`}>
                                ${this._t("account.cityLabel", "City")} *
                              </label>
                              <input
                                id=${`sub-addr-city-${sub.id}`}
                                class="input"
                                required
                                autocomplete="address-level2"
                                placeholder=${this._t("account.cityPlaceholder", "City *")}
                                .value=${this._editingSubAddress.townCity ?? ""}
                                @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, townCity: (e.target as HTMLInputElement).value })}
                              />
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-country-${sub.id}`}>
                                ${this._t("account.countryLabel", "Country")} *
                              </label>
                              ${this._loadingCountries && this._countries.length === 0
                                ? html`
                                    <select id=${`sub-addr-country-${sub.id}`} class="input" disabled>
                                      <option value="">${this._t("account.loadingCountries", "Loading countries...")}</option>
                                    </select>
                                  `
                                : subCountryOptions.length > 0
                                  ? html`
                                      <select
                                        id=${`sub-addr-country-${sub.id}`}
                                        class="input"
                                        required
                                        autocomplete="country"
                                        .value=${live(subCountryCode)}
                                        @change=${(e: Event) => this._handleSubCountrySelectChange((e.target as HTMLSelectElement).value)}
                                      >
                                        <option value="">${this._t("account.selectCountry", "Select country")}</option>
                                        ${subCountryOptions.map(
                                          (c) => html`
                                            <option value=${c.code} ?selected=${subCountryCode === c.code}>
                                              ${c.name}
                                            </option>
                                          `,
                                        )}
                                      </select>
                                    `
                                  : html`
                                      <input
                                        id=${`sub-addr-country-${sub.id}`}
                                        class="input"
                                        required
                                        autocomplete="country"
                                        placeholder=${this._t("account.countryCodePlaceholder", "Country Code (GB, US)")}
                                        .value=${this._editingSubAddress.countryCode ?? ""}
                                        @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, countryCode: (e.target as HTMLInputElement).value })}
                                      />
                                    `}
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-region-${sub.id}`}>
                                ${this._t("account.regionCodeLabel", "County / Region")}
                              </label>
                              ${this._loadingSubRegions
                                ? html`
                                    <select id=${`sub-addr-region-${sub.id}`} class="input" disabled>
                                      <option value="">${this._t("account.loadingRegions", "Loading regions...")}</option>
                                    </select>
                                  `
                                : subRegionOptions.length > 0
                                  ? html`
                                      <select
                                        id=${`sub-addr-region-${sub.id}`}
                                        class="input"
                                        autocomplete="address-level1"
                                        .value=${live(subRegionCode)}
                                        @change=${(e: Event) => this._handleSubRegionSelectChange((e.target as HTMLSelectElement).value)}
                                      >
                                        <option value="">${this._t("account.selectRegion", "Select region (optional)")}</option>
                                        ${subRegionOptions.map(
                                          (r) => html`
                                            <option value=${r.regionCode} ?selected=${subRegionCode === r.regionCode}>
                                              ${r.name}
                                            </option>
                                          `,
                                        )}
                                      </select>
                                    `
                                  : html`
                                      <input
                                        id=${`sub-addr-region-${sub.id}`}
                                        class="input"
                                        autocomplete="address-level1"
                                        placeholder=${this._t("account.regionCodePlaceholder", "County / State")}
                                        .value=${this._editingSubAddress.countyState || this._editingSubAddress.regionCode || ""}
                                        @input=${(e: Event) => {
                                          const value = (e.target as HTMLInputElement).value;
                                          this._editingSubAddress = {
                                            ...this._editingSubAddress,
                                            countyState: value,
                                            regionCode: value,
                                          };
                                        }}
                                      />
                                    `}
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-postal-${sub.id}`}>
                                ${subPostalOptional
                                  ? this._t("account.postalCodeOptionalField", "Postcode (optional)")
                                  : `${this._t("account.postalCodeLabel", "Postcode")} *`}
                              </label>
                              <input
                                id=${`sub-addr-postal-${sub.id}`}
                                class="input"
                                ?required=${!subPostalOptional}
                                autocomplete="postal-code"
                                placeholder=${this._t("account.postalCodePlaceholder", "Postcode")}
                                .value=${this._editingSubAddress.postalCode ?? ""}
                                @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, postalCode: (e.target as HTMLInputElement).value })}
                              />
                            </div>
                            <div class="sub-field">
                              <label class="small sub-field-label" for=${`sub-addr-phone-${sub.id}`}>
                                ${this._t("account.phoneLabel", "Phone")}
                              </label>
                              <input
                                id=${`sub-addr-phone-${sub.id}`}
                                class="input"
                                type="tel"
                                autocomplete="tel"
                                placeholder=${this._t("account.phonePlaceholder", "Phone")}
                                .value=${this._editingSubAddress.phone ?? ""}
                                @input=${(e: Event) => (this._editingSubAddress = { ...this._editingSubAddress, phone: (e.target as HTMLInputElement).value })}
                              />
                            </div>
                          </div>
                          <div role="status" data-testid="sub-address-price-change">
                            ${priceChange
                              ? html`<p class="small sub-price-change">
                                  ${this._t(
                                    "account.renewalPriceChange",
                                    "Delivery to this address costs more: each renewal goes up from {0} to {1}. Nothing has changed yet.",
                                    priceChange.current,
                                    priceChange.next,
                                  )}
                                </p>`
                              : nothing}
                          </div>
                          <div class="actions sub-panel-actions">
                            <button
                              type="button"
                              class="btn"
                              @click=${() => this._closeSubscriptionInlinePanels()}
                            >
                              ${this._t("account.cancel", "Cancel")}
                            </button>
                            <button type="submit" class="btn primary" ?disabled=${isBusy}>
                              ${priceChange
                                ? this._t("account.confirmRenewalPrice", "Agree to {0} per renewal and save", priceChange.next)
                                : this._t("account.saveAddress", "Save Address")}
                            </button>
                          </div>
                        </form>
                      `;
                    })()
                  : nothing}
                ${isExpanded
                  ? html`
                      <div style="margin-top: 12px; padding-top: 10px; border-top: 1px solid var(--merchello-border, #e5e7eb);">
                        ${isLoadingDetail
                          ? html`<p class="muted small">${this._t("account.loadingBillingHistory", "Loading billing history...")}</p>`
                          : detail?.invoices && detail.invoices.length > 0
                            ? html`
                                <ul style="list-style: none; padding: 0; margin: 0; display: grid; gap: 6px;">
                                  ${detail.invoices.map(
                                    (inv) => html`
                                      <li class="card-row small">
                                        <span>
                                          <strong>${inv.invoiceNumber || inv.invoiceId}</strong>
                                          <span class="muted">
                                            (${this._formatDay(inv.periodStart)} – ${this._formatDay(inv.periodEnd)})
                                          </span>
                                        </span>
                                        ${inv.total != null
                                          ? html`<strong>${formatMoney(inv.total, inv.currencyCode || sub.currencyCode, locale)}</strong>`
                                          : nothing}
                                      </li>
                                    `,
                                  )}
                                </ul>
                              `
                            : html`<p class="muted small">${this._t("account.noBillingHistory", "No invoices recorded yet.")}</p>`}
                      </div>
                    `
                  : nothing}
              </article>
            `;
          },
        )}
        </div>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif);
      color: var(--merchello-ink, var(--merchello-text, #111827));
      line-height: 1.5;
    }
    *, *::before, *::after {
      box-sizing: border-box;
    }
    .sr-only {
      position: absolute;
      width: 1px;
      height: 1px;
      padding: 0;
      margin: -1px;
      overflow: hidden;
      clip: rect(0, 0, 0, 0);
      white-space: nowrap;
      border: 0;
    }
    .portal {
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      padding: 24px;
    }
    .sub-inline-panel {
      margin-top: 12px;
      margin-bottom: 0;
      max-width: none;
      padding: 12px;
      border-radius: 8px;
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: var(--merchello-surface-subtle, #f8fafc);
    }
    .input {
      padding: 9px 11px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      width: 100%;
      font: inherit;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      transition: border-color 150ms ease, box-shadow 150ms ease;
    }
    .input:hover:not(:disabled) {
      border-color: color-mix(in srgb, var(--merchello-ink, #111827) 35%, var(--merchello-border, #d1d5db));
    }
    .input:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
    }
    .input:disabled {
      opacity: 0.6;
      cursor: not-allowed;
    }
    .sub-inline-error {
      margin: 0 0 8px;
    }
    .sub-field-group {
      margin-bottom: 10px;
      display: grid;
      gap: 4px;
    }
    .sub-address-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(180px, 1fr));
      gap: 10px;
    }
    .sub-field {
      display: grid;
      gap: 4px;
    }
    .sub-field-label {
      font-weight: 500;
      color: var(--merchello-muted, #4b5563);
    }
    .sub-price-change {
      margin: 12px 0 0;
      padding: 10px 12px;
      background: color-mix(in srgb, var(--merchello-warning, #b45309) 10%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, var(--merchello-warning, #b45309) 45%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-warning, #b45309);
      border-radius: var(--merchello-radius, 8px);
    }
    .sub-panel-actions {
      margin-top: 12px;
      justify-content: flex-end;
    }
    .store-credit-summary-card {
      margin-bottom: 1rem;
      border-color: var(--merchello-success, #059669);
      background: color-mix(in srgb, var(--merchello-success, #059669) 7%, transparent);
    }
    .store-credit-hint {
      margin: 0.25rem 0 0;
    }
    .store-credit-totals {
      text-align: end;
    }
    .store-credit-amount {
      font-size: 1.25rem;
      font-weight: 700;
    }
    .gift-card-code-row {
      display: inline-flex;
      flex-wrap: wrap;
      align-items: center;
      gap: 0.5rem;
    }
    .portal-header {
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
      padding-bottom: 16px;
      margin-bottom: 20px;
    }
    .header-top {
      display: flex;
      justify-content: space-between;
      align-items: flex-start;
      gap: 16px;
      flex-wrap: wrap;
    }
    .header-identity {
      min-width: 0;
    }
    .header-right {
      display: flex;
      align-items: center;
      gap: 12px;
      flex-wrap: wrap;
    }
    .identity-line {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: 6px;
    }
    .identity-name {
      color: var(--merchello-ink, var(--merchello-text, #111827));
      font-weight: 600;
    }
    .dot-sep {
      opacity: 0.6;
    }
    .portal-stats {
      display: flex;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
    }
    .stat-pill {
      display: flex;
      flex-direction: column;
      padding: 6px 12px;
      border-radius: 8px;
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 4%, var(--merchello-bg, #ffffff)));
      border: 1px solid var(--merchello-border, #e5e7eb);
      line-height: 1.25;
    }
    .stat-label {
      font-size: 0.72rem;
      text-transform: uppercase;
      letter-spacing: 0.04em;
      color: var(--merchello-muted, #6b7280);
    }
    .stat-value {
      font-size: 0.92rem;
      font-variant-numeric: tabular-nums;
    }
    h2 {
      margin: 0 0 4px;
      font-size: 1.35rem;
      font-weight: 700;
      letter-spacing: -0.01em;
    }
    h3 {
      margin: 0 0 12px;
      font-size: 1.08rem;
      font-weight: 600;
    }
    h4 {
      margin: 0 0 8px;
      font-size: 0.98rem;
      font-weight: 600;
    }
    .section-heading {
      margin: 0 0 14px;
    }
    .section-heading:focus {
      outline: none;
    }
    .section-header-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 12px;
      flex-wrap: wrap;
      margin-bottom: 14px;
    }
    .section-header-row .section-heading {
      margin: 0;
    }
    .detail-header-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 10px;
      flex-wrap: wrap;
      margin-top: 14px;
    }
    .detail-heading {
      margin: 0;
    }
    .detail-heading:focus {
      outline: none;
    }
    .muted {
      color: var(--merchello-muted, #6b7280);
      font-size: 0.9rem;
      margin: 4px 0;
    }
    .small {
      font-size: 0.82rem;
    }
    .numeric {
      font-variant-numeric: tabular-nums;
    }
    .alert-text {
      margin: 6px 0;
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 55%, var(--merchello-ink, #111827));
      font-weight: 500;
    }

    /* Interactive focus rings & transitions */
    .tab:focus-visible,
    .btn:focus-visible,
    a:focus-visible,
    input:focus-visible,
    select:focus-visible,
    textarea:focus-visible,
    .panel:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
    }
    .panel:focus:not(:focus-visible) {
      outline: none;
    }

    /* Tabs */
    .tabs {
      display: flex;
      flex-wrap: wrap;
      gap: 8px;
      margin-top: 16px;
    }
    .tab {
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: transparent;
      color: inherit;
      padding: 8px 14px;
      border-radius: 8px;
      cursor: pointer;
      font: inherit;
      font-size: 0.9rem;
      font-weight: 500;
      transition: background-color 150ms ease, border-color 150ms ease, color 150ms ease, transform 120ms ease;
    }
    .tab:hover {
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 6%, var(--merchello-bg, #ffffff)));
      border-color: color-mix(in srgb, var(--merchello-ink, #111827) 25%, var(--merchello-border, #e5e7eb));
    }
    .tab:active {
      transform: translateY(1px);
    }
    .tab.active {
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      border-color: var(--merchello-accent, #111827);
    }
    .tab.active:hover {
      opacity: 0.92;
    }

    /* Cards & lists */
    .cards {
      display: grid;
      gap: 12px;
    }
    .card {
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 10px;
      padding: 16px;
      background: var(--merchello-bg, #ffffff);
      transition: border-color 150ms ease;
    }
    .card:hover {
      border-color: color-mix(in srgb, var(--merchello-ink, #111827) 20%, var(--merchello-border, #e5e7eb));
    }
    .card-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
    }
    .card-meta-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 8px;
      flex-wrap: wrap;
      margin-top: 6px;
    }
    .list {
      list-style: none;
      padding: 0;
      margin: 12px 0;
      display: grid;
      gap: 10px;
    }
    .list li {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 12px;
      padding: 10px 12px;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 8px;
    }
    .line-item-main {
      display: flex;
      align-items: center;
      gap: 12px;
      min-width: 0;
    }
    .line-item-thumb {
      width: 44px;
      height: 44px;
      object-fit: cover;
      border-radius: 6px;
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: var(--merchello-surface-subtle, #f3f4f6);
      flex-shrink: 0;
    }
    .line-item-info {
      display: flex;
      flex-direction: column;
      gap: 2px;
      min-width: 0;
    }
    .order-summary-card {
      margin: 16px 0;
    }
    .totals-list {
      margin: 8px 0 0;
      display: grid;
      gap: 6px;
    }
    .totals-row {
      display: flex;
      justify-content: space-between;
      align-items: baseline;
      gap: 12px;
      font-size: 0.92rem;
    }
    .totals-row dt {
      color: var(--merchello-muted, #6b7280);
      margin: 0;
    }
    .totals-row dd {
      margin: 0;
      font-weight: 500;
    }
    .totals-row.discount dd {
      color: color-mix(in srgb, var(--merchello-success, #0f6d43) 55%, var(--merchello-ink, #111827));
    }
    .totals-grand {
      border-top: 1px solid var(--merchello-border, #e5e7eb);
      padding-top: 8px;
      margin-top: 4px;
      font-size: 1rem;
    }
    .totals-grand dt,
    .totals-grand dd {
      color: inherit;
      font-weight: 700;
    }
    .address-grid {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(220px, 1fr));
      gap: 12px;
      margin: 16px 0;
    }
    .address-block {
      font-style: normal;
      font-size: 0.9rem;
      line-height: 1.5;
      color: var(--merchello-muted, #6b7280);
    }
    .pagination-bar {
      display: flex;
      justify-content: space-between;
      align-items: center;
      flex-wrap: wrap;
      gap: 10px;
      margin-top: 16px;
    }

    /* Buttons */
    .actions {
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
      align-items: center;
      margin-top: 10px;
    }
    .btn {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      gap: 6px;
      padding: 8px 14px;
      border-radius: 8px;
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      text-decoration: none;
      cursor: pointer;
      font: inherit;
      font-size: 0.9rem;
      font-weight: 500;
      transition: background-color 150ms ease, border-color 150ms ease, opacity 150ms ease, transform 120ms ease;
    }
    .btn:hover:not(:disabled) {
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 6%, var(--merchello-bg, #ffffff)));
      border-color: color-mix(in srgb, var(--merchello-ink, #111827) 25%, var(--merchello-border, #d1d5db));
    }
    .btn:active:not(:disabled) {
      transform: translateY(1px);
    }
    .btn.primary {
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      border-color: var(--merchello-accent, #111827);
    }
    .btn.primary:hover:not(:disabled) {
      background: var(--merchello-accent, #111827);
      opacity: 0.9;
    }
    .btn.danger {
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 60%, var(--merchello-ink, #111827));
      border-color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 40%, var(--merchello-border, #e5e7eb));
    }
    .btn.danger:hover:not(:disabled) {
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 12%, var(--merchello-bg, #ffffff));
      border-color: var(--merchello-danger, #b91c1c);
    }
    .btn.btn-subtle {
      padding: 5px 10px;
      font-size: 0.82rem;
    }
    .btn:disabled {
      opacity: 0.55;
      cursor: not-allowed;
    }
    .back-btn .icon-back {
      flex-shrink: 0;
      transition: transform 150ms ease;
    }
    [dir="rtl"] .icon-back {
      transform: scaleX(-1);
    }

    /* Dark/light theme safe badges (WCAG AA/AAA contrast via color-mix) */
    .badge-group {
      display: inline-flex;
      gap: 6px;
      align-items: center;
      flex-wrap: wrap;
    }
    .badge {
      display: inline-flex;
      align-items: center;
      padding: 2px 9px;
      border-radius: 999px;
      font-size: 0.75rem;
      font-weight: 600;
      line-height: 1.4;
      background: color-mix(in srgb, var(--merchello-success, #0f6d43) 14%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, var(--merchello-success, #0f6d43) 35%, var(--merchello-border, #e5e7eb));
      color: color-mix(in srgb, var(--merchello-success, #0f6d43) 35%, var(--merchello-ink, #111827));
    }
    .badge.badge-success,
    .badge.return-completed {
      background: color-mix(in srgb, var(--merchello-success, #0f6d43) 14%, var(--merchello-bg, #ffffff));
      border-color: color-mix(in srgb, var(--merchello-success, #0f6d43) 35%, var(--merchello-border, #e5e7eb));
      color: color-mix(in srgb, var(--merchello-success, #0f6d43) 35%, var(--merchello-ink, #111827));
    }
    .badge.expired,
    .badge.badge-danger,
    .badge.return-danger {
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 14%, var(--merchello-bg, #ffffff));
      border-color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 35%, var(--merchello-border, #e5e7eb));
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 35%, var(--merchello-ink, #111827));
    }
    .badge.badge-info,
    .badge.return-info {
      background: color-mix(in srgb, var(--merchello-info, #1d4ed8) 14%, var(--merchello-bg, #ffffff));
      border-color: color-mix(in srgb, var(--merchello-info, #1d4ed8) 35%, var(--merchello-border, #e5e7eb));
      color: color-mix(in srgb, var(--merchello-info, #1d4ed8) 35%, var(--merchello-ink, #111827));
    }
    .badge.badge-warning,
    .badge.return-warning {
      background: color-mix(in srgb, var(--merchello-warning, #b45309) 14%, var(--merchello-bg, #ffffff));
      border-color: color-mix(in srgb, var(--merchello-warning, #b45309) 35%, var(--merchello-border, #e5e7eb));
      color: color-mix(in srgb, var(--merchello-warning, #b45309) 35%, var(--merchello-ink, #111827));
    }
    .badge.badge-neutral {
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 6%, var(--merchello-bg, #ffffff)));
      border-color: var(--merchello-border, #e5e7eb);
      color: var(--merchello-ink, #111827);
    }

    /* Banners & confirmation prompts (dark/light safe) */
    .banner {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: 12px;
      flex-wrap: wrap;
      padding: 11px 14px;
      border-radius: 8px;
      margin-bottom: 16px;
      font-size: 0.9rem;
      color: var(--merchello-ink, var(--merchello-text, #111827));
    }
    .banner.error {
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 12%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, var(--merchello-danger, #b91c1c) 35%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-danger, #b91c1c);
    }
    .banner.confirm-email {
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
    }
    .banner.ok {
      background: color-mix(in srgb, var(--merchello-success, #0f6d43) 12%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, var(--merchello-success, #0f6d43) 35%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-success, #0f6d43);
    }
    .banner-cta {
      padding: 5px 12px;
      font-size: 0.84rem;
    }
    .confirm-prompt {
      align-self: center;
      font-size: 0.9rem;
      font-weight: 600;
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 50%, var(--merchello-ink, #111827));
    }
    .confirm-delete-box,
    .cancel-return-box {
      display: grid;
      gap: 8px;
      width: 100%;
      padding: 12px 14px;
      border: 1px solid color-mix(in srgb, var(--merchello-danger, #b91c1c) 35%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-danger, #b91c1c);
      border-radius: 8px;
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 10%, var(--merchello-bg, #ffffff));
    }
    .tab-error-card {
      display: grid;
      gap: 10px;
      justify-items: start;
      padding: 14px 16px;
      border-radius: 8px;
      border: 1px solid color-mix(in srgb, var(--merchello-danger, #b91c1c) 35%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-danger, #b91c1c);
      background: color-mix(in srgb, var(--merchello-danger, #b91c1c) 10%, var(--merchello-bg, #ffffff));
    }
    .tab-error-card p {
      margin: 0;
      font-size: 0.92rem;
    }
    .error-state-card {
      display: grid;
      gap: 12px;
      justify-items: start;
    }
    .error-state-card .banner {
      width: 100%;
      margin-bottom: 0;
    }
    .marketing-pending-banner {
      display: grid;
      gap: 6px;
      padding: 12px 14px;
      margin: 6px 0 4px;
      border-radius: 8px;
      background: color-mix(in srgb, var(--merchello-warning, #b45309) 10%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, var(--merchello-warning, #b45309) 45%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-warning, #b45309);
      color: var(--merchello-ink, var(--merchello-text, #111827));
    }
    .marketing-pending-title {
      margin: 0;
      font-weight: 600;
      font-size: 0.92rem;
    }
    .return-estimate-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: 10px 12px;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 8px;
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 4%, var(--merchello-bg, #ffffff)));
      font-size: 0.92rem;
    }
    .return-stepper {
      list-style: none;
      margin: 10px 0 12px;
      padding: 0;
      display: flex;
      flex-wrap: wrap;
      gap: 8px 14px;
    }
    .return-step {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      font-size: 0.8rem;
      color: var(--merchello-muted, #6b7280);
    }
    .return-step-dot {
      width: 9px;
      height: 9px;
      border-radius: 999px;
      border: 2px solid var(--merchello-border, #d1d5db);
      background: transparent;
      flex-shrink: 0;
    }
    .return-step.done {
      color: var(--merchello-ink, #111827);
    }
    .return-step.done .return-step-dot {
      border-color: var(--merchello-success, #0f6d43);
      background: var(--merchello-success, #0f6d43);
    }
    .return-step.current {
      color: var(--merchello-ink, #111827);
      font-weight: 600;
    }
    .return-step.current .return-step-dot {
      border-color: var(--merchello-info, #1d4ed8);
      background: var(--merchello-info, #1d4ed8);
    }
    .return-step.terminal {
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 55%, var(--merchello-ink, #111827));
      font-weight: 600;
    }
    .return-step.terminal .return-step-dot {
      border-color: var(--merchello-danger, #b91c1c);
      background: var(--merchello-danger, #b91c1c);
    }
    .return-step-date {
      font-size: 0.74rem;
      color: var(--merchello-muted, #6b7280);
    }
    .return-fee-line {
      margin: 4px 0 8px;
      font-variant-numeric: tabular-nums;
    }
    .return-address-callout {
      margin: 8px 0 12px;
      padding: 12px 14px;
      border-radius: 8px;
      background: color-mix(in srgb, var(--merchello-info, #1d4ed8) 10%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, var(--merchello-info, #1d4ed8) 35%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid var(--merchello-info, #1d4ed8);
      color: var(--merchello-ink, var(--merchello-text, #111827));
      display: grid;
      gap: 4px;
    }
    .return-address-title {
      margin: 0;
      font-weight: 600;
      font-size: 0.9rem;
    }
    .return-address-callout p {
      margin: 0;
    }
    .return-address-lines {
      font-style: normal;
      font-size: 0.88rem;
      line-height: 1.45;
      margin-top: 2px;
    }
    .cancel-reason-input {
      padding: 8px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      width: 100%;
      font: inherit;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
    }

    /* Forms */
    .profile-sections {
      display: grid;
      gap: 16px;
    }
    .form {
      display: grid;
      gap: 12px;
      max-width: 640px;
      margin-bottom: 16px;
    }
    .profile-sections .form {
      margin-bottom: 0;
    }
    .form-grid {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
      gap: 12px;
    }
    .field {
      display: grid;
      gap: 4px;
    }
    .form label {
      display: grid;
      gap: 4px;
      font-size: 0.88rem;
      font-weight: 500;
    }
    .form .field label {
      display: block;
    }
    .form label.checkbox-label {
      display: flex;
      align-items: center;
      gap: 8px;
      font-weight: 400;
      cursor: pointer;
    }
    .form input[type="text"],
    .form input:not([type="checkbox"]),
    .form select,
    .form textarea {
      padding: 9px 11px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      width: 100%;
      font: inherit;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      transition: border-color 150ms ease, box-shadow 150ms ease;
    }
    .form input:not([type="checkbox"]):hover:not(:disabled),
    .form select:hover:not(:disabled),
    .form textarea:hover:not(:disabled) {
      border-color: color-mix(in srgb, var(--merchello-ink, #111827) 35%, var(--merchello-border, #d1d5db));
    }
    .form input.readonly-input {
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 4%, var(--merchello-bg, #ffffff)));
      color: var(--merchello-muted, #6b7280);
      cursor: default;
    }
    .field-hint-error {
      font-size: 0.82rem;
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 55%, var(--merchello-ink, #111827));
    }
    .return-request-card {
      margin-top: 16px;
      max-width: 100%;
    }
    .return-items-select {
      display: grid;
      gap: 10px;
    }
    .return-item-box {
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 8px;
      padding: 10px;
      display: grid;
      gap: 8px;
    }
    .return-item-box.disabled {
      opacity: 0.6;
    }
    .return-item-fields {
      display: grid;
      grid-template-columns: repeat(auto-fit, minmax(160px, 1fr));
      gap: 8px;
    }
    .section-divider {
      border: 0;
      border-top: 1px solid var(--merchello-border, #e5e7eb);
      margin: 20px 0;
    }
    .validation-errors {
      margin: 0;
      padding-inline-start: 18px;
      color: color-mix(in srgb, var(--merchello-danger, #b91c1c) 55%, var(--merchello-ink, #111827));
      font-size: 0.88rem;
    }
    .vault-mount {
      padding: 12px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      background: var(--merchello-bg, #ffffff);
      min-height: 44px;
    }
    .auth-card {
      text-align: center;
      max-width: 440px;
      margin: 0 auto;
    }

    /* Loading skeleton */
    .skeleton-portal {
      display: grid;
      gap: 18px;
    }
    .skeleton-header {
      display: grid;
      gap: 8px;
    }
    .skeleton-line,
    .skeleton-pill,
    .skeleton-card {
      background: var(--merchello-surface-subtle, color-mix(in srgb, var(--merchello-ink, #111827) 8%, var(--merchello-bg, #ffffff)));
      border-radius: 8px;
      animation: merchello-pulse 1.5s ease-in-out infinite;
    }
    .skeleton-title {
      height: 24px;
      width: 180px;
    }
    .skeleton-subtitle {
      height: 14px;
      width: 240px;
    }
    .skeleton-tabs {
      display: flex;
      gap: 8px;
      flex-wrap: wrap;
    }
    .skeleton-pill {
      height: 36px;
      width: 92px;
    }
    .skeleton-cards {
      display: grid;
      gap: 12px;
    }
    .skeleton-card {
      height: 92px;
      width: 100%;
    }
    @keyframes merchello-pulse {
      0%, 100% { opacity: 1; }
      50% { opacity: 0.45; }
    }
    @media (prefers-reduced-motion: reduce) {
      .skeleton-line,
      .skeleton-pill,
      .skeleton-card {
        animation: none;
      }
      .tab,
      .btn,
      .card,
      .icon-back {
        transition: none;
      }
    }

    /* Responsive mobile layout */
    @media (max-width: 640px) {
      .portal {
        padding: 16px;
        border-radius: 8px;
      }
      .tabs {
        flex-wrap: nowrap;
        overflow-x: auto;
        -webkit-overflow-scrolling: touch;
        scrollbar-width: thin;
        padding-bottom: 4px;
      }
      .tab {
        white-space: nowrap;
        flex-shrink: 0;
      }
      .form-grid {
        grid-template-columns: 1fr;
      }
      .list li {
        flex-wrap: wrap;
        align-items: flex-start;
      }
      .header-right {
        width: 100%;
        justify-content: space-between;
      }
      .form .actions .btn.primary {
        width: 100%;
      }
    }
  `;
}

defineCustomElement("merchello-account-portal", MerchelloAccountPortalElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-account-portal": MerchelloAccountPortalElement;
  }
}
