import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  buildRequestInit,
  defineCustomElement,
  dispatchMerchelloEvent,
  formatWidgetString,
  loadExternalScript,
  resolveCheckoutUrl,
  resolveSafeExternalUrl,
  resolveSafeUrl,
  resolveStoreKey,
  resolveWidgetCulture,
  resolveWidgetDirection,
} from "./widget-utils.js";

export interface PortalProfile {
  id: string;
  customerId?: string;
  email: string;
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
  shipping: number;
  paymentFee?: number;
  formattedSubTotal?: string;
  formattedDiscount?: string;
  formattedShipping?: string;
  formattedPaymentFee?: string;
  formattedTax?: string;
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
  currentBalance: number;
  formattedBalance?: string;
  formattedCurrentBalance?: string;
  currencyCode: string;
  expirationDate?: string | null;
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
  planName: string;
  paymentProviderAlias: string;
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
  cancelAtPeriodEnd: boolean;
  isPaused: boolean;
  isDigitalProduct?: boolean;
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
const STRIPE_JS_URL = "https://js.stripe.com/v3/";
const BRAINTREE_DROPIN_URL = "https://js.braintreegateway.com/web/dropin/1.43.0/js/dropin.min.js";

const VALID_TABS = new Set<PortalTab>([
  "orders",
  "returns",
  "subscriptions",
  "addresses",
  "profile",
  "gift-cards",
  "downloads",
  "payment-methods",
]);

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
  @state() private _statusMessage = "";
  @state() private _errorMessage = "";
  @state() private _busyAction: string | null = null;
  @state() private _confirmCancelSubscriptionId: string | null = null;
  @state() private _confirmDeletePaymentMethodId: string | null = null;
  @state() private _profile: PortalProfile | null = null;
  @state() private _orders: PortalOrderItem[] = [];
  @state() private _ordersPage = 1;
  @state() private _totalOrders = 0;
  @state() private _loadingMoreOrders = false;
  @state() private _selectedOrder: PortalOrderDetail | null = null;
  @state() private _addresses: PortalAddress[] = [];
  @state() private _countries: PortalCountry[] = [];
  @state() private _regions: PortalRegion[] = [];
  @state() private _loadingRegions = false;
  @state() private _giftCards: PortalGiftCard[] = [];
  @state() private _downloads: PortalDownload[] = [];
  @state() private _paymentMethods: PortalSavedMethod[] = [];
  @state() private _vaultProviders: PortalVaultProvider[] = [];
  @state() private _subscriptions: PortalSubscription[] = [];
  @state() private _expandedSubscriptionId: string | null = null;
  @state() private _subscriptionDetails: Record<string, PortalSubscriptionDetail> = {};
  @state() private _loadingSubscriptionDetailId: string | null = null;
  @state() private _returns: PortalReturn[] = [];
  @state() private _returnReasons: PortalReturnReason[] = [];
  @state() private _returnEligibility: PortalReturnEligibility | null = null;
  @state() private _showReturnForm = false;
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

  private _loadedLocalizationCulture: string | null = null;
  private _localizationPromise: Promise<void> | null = null;
  private _countriesLoaded = false;
  private _regionsCache = new Map<string, PortalRegion[]>();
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
  @state() private _passwordErrors: string[] = [];

  // Address form fields (create or edit)
  @state() private _showAddAddress = false;
  @state() private _editingAddressId: string | null = null;
  @state() private _addrLabel = "";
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
  @state() private _vaultSdkMode: "none" | "stripe" | "braintree" | "custom" = "none";
  @state() private _vaultSdkLoading = false;
  @state() private _vaultCustomToken = "";

  private _stripeClient: StripeClientLike | null = null;
  private _stripeCardElement: StripeCardElementLike | null = null;
  private _braintreeDropin: BraintreeDropinLike | null = null;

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

  private _formatDate(iso: string): string {
    const locale = this._resolveCulture() || undefined;
    try {
      return new Date(iso).toLocaleDateString(locale);
    } catch {
      return new Date(iso).toLocaleDateString();
    }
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
    const query = targetCulture ? `?culture=${encodeURIComponent(targetCulture)}` : "";
    const url = this._storefrontApiUrl(`/localization${query}`);

    const loadTask = (async () => {
      try {
        const res = await fetch(url, this._buildRequestInit());
        if (!res.ok) return;
        const data = (await res.json().catch(() => null)) as {
          culture?: unknown;
          direction?: unknown;
          isRtl?: unknown;
          strings?: unknown;
        } | null;
        if (
          data &&
          typeof data === "object" &&
          data.strings &&
          typeof data.strings === "object" &&
          !Array.isArray(data.strings)
        ) {
          this._strings = data.strings as Record<string, string>;
          const explicitDir =
            typeof data.direction === "string"
              ? data.direction
              : data.isRtl === true
                ? "rtl"
                : data.isRtl === false
                  ? "ltr"
                  : undefined;
          const resolvedCulture = typeof data.culture === "string" ? data.culture : targetCulture;
          this._dir = resolveWidgetDirection(resolvedCulture, explicitDir);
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
    this._passwordErrors = [];
  }

  private _clearAuthenticatedState(preserveStatus = false): void {
    this._unauthenticated = true;
    this._profile = null;
    this._orders = [];
    this._ordersPage = 1;
    this._totalOrders = 0;
    this._loadingMoreOrders = false;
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
    this._confirmDeletePaymentMethodId = null;
    this._showAddAddress = false;
    this._resetAddressForm();
    this._closeAddPaymentMethod();
    this._clearPasswordFields();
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
    this._errorMessage = "";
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
      if (!profileRes.ok) {
        this._errorMessage = this._t("account.loadError", "Unable to load account details.");
        return;
      }

      const profile = (await profileRes.json()) as PortalProfile;
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      this._unauthenticated = false;
      this._profile = profile;
      this._firstName = profile.firstName ?? "";
      this._lastName = profile.lastName ?? "";
      this._acceptsMarketing = profile.acceptsMarketing;
      this._initialAcceptsMarketing = profile.acceptsMarketing;

      await Promise.all([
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
    const res = await fetch(
      this._url(`/orders?page=${page}&pageSize=${pageSize}`),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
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
      this._totalOrders =
        typeof data.totalOrders === "number" && data.totalOrders >= this._orders.length
          ? data.totalOrders
          : this._orders.length;
    }
  }

  private async _loadMoreOrders(): Promise<void> {
    if (this._loadingMoreOrders || this._busyAction || this._orders.length >= this._totalOrders) {
      return;
    }
    const requestId = this._refreshRequestId;
    this._loadingMoreOrders = true;
    this._errorMessage = "";
    try {
      await this._loadOrders(undefined, requestId, this._ordersPage + 1, true);
    } catch {
      if (requestId === this._refreshRequestId) {
        this._errorMessage = this._t("account.loadNetworkError", "Network error loading your account.");
      }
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
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      if (requestId === this._orderDetailRequestId) {
        this._errorMessage = this._t("account.loadOrderDetailNetworkError", "Network error loading order details.");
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
        }, 1000);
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
        message?: string;
        error?: string;
      };
      if (!res.ok || !data.success) {
        this._errorMessage = data.message ?? data.error ?? this._t("account.reorderError", "Unable to reorder items.");
        return;
      }
      this._statusMessage =
        data.message ?? this._t("account.reorderedItems", "Added {0} item(s) to your cart.", data.addedItemCount ?? 0);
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
    const res = await fetch(
      this._url("/addresses"),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
      const data = (await res.json()) as PortalAddress[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._addresses = data;
    }
  }

  private async _ensureCountriesLoaded(): Promise<void> {
    if (this._countriesLoaded && this._countries.length > 0) {
      return;
    }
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

  private async _loadGiftCards(signal?: AbortSignal, requestId?: number): Promise<void> {
    const res = await fetch(
      this._url("/gift-cards"),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
      const data = (await res.json()) as PortalGiftCard[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._giftCards = data;
    }
  }

  private async _loadDownloads(signal?: AbortSignal, requestId?: number): Promise<void> {
    const res = await fetch(
      this._url("/downloads"),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
      const data = (await res.json()) as PortalDownload[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._downloads = data;
    }
  }

  private async _loadPaymentMethods(signal?: AbortSignal, requestId?: number): Promise<void> {
    const res = await fetch(
      this._url("/payment-methods"),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
      const data = (await res.json()) as PortalSavedMethod[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._paymentMethods = data;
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

  private _teardownVaultSdk(): void {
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
  }

  private _closeAddPaymentMethod(): void {
    this._teardownVaultSdk();
    this._showAddPaymentMethod = false;
    this._vaultSetupSession = null;
    this._vaultSdkMode = "none";
    this._vaultSdkLoading = false;
    this._vaultCustomToken = "";
  }

  private _openAddPaymentMethod(): void {
    this._teardownVaultSdk();
    this._vaultSetupSession = null;
    this._vaultSdkMode = "none";
    this._vaultSdkLoading = false;
    this._vaultCustomToken = "";
    this._vaultSetAsDefault = this._paymentMethods.length === 0;
    if (!this._selectedVaultProvider && this._vaultProviders.length > 0) {
      this._selectedVaultProvider = this._vaultProviders[0].alias;
    }
    this._showAddPaymentMethod = true;
    this._errorMessage = "";
    this._statusMessage = "";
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
    const providerAlias = url.searchParams.get("merchelloVaultProvider")?.trim() || stored?.providerAlias || "";
    const setupSessionId =
      url.searchParams.get("approval_token_id")?.trim() ||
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

    if (action === "cancel") {
      this._statusMessage = this._t("account.paymentMethodSetupCancelled", "Payment method setup was cancelled.");
      return;
    }

    if (!providerAlias || !setupSessionId) {
      this._errorMessage = this._t("account.paymentMethodConfirmError", "Unable to save payment method.");
      return;
    }

    await this._confirmVaultSetup({
      providerAlias,
      setupSessionId,
      providerCustomerId: stored?.providerCustomerId ?? null,
      setAsDefault,
    });
  }

  private async _startVaultSetup(e?: Event): Promise<void> {
    e?.preventDefault();
    const providerAlias = this._selectedVaultProvider.trim();
    if (!providerAlias || this._busyAction) return;

    this._busyAction = `vault-setup:${providerAlias}`;
    this._statusMessage = "";
    this._errorMessage = "";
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
      const sdkConfig = session.sdkConfig ?? {};
      const publishableKey = typeof sdkConfig.publishableKey === "string" ? sdkConfig.publishableKey.trim() : "";
      const clientToken =
        (typeof sdkConfig.clientToken === "string" ? sdkConfig.clientToken.trim() : "") ||
        (providerAlias.toLowerCase() === "braintree" ? (session.clientSecret ?? "").trim() : "");

      if (providerAlias.toLowerCase() === "stripe" && publishableKey && session.clientSecret) {
        this._vaultSdkMode = "stripe";
        this._vaultSdkLoading = true;
        await this.updateComplete;
        await this._mountStripeVaultForm(publishableKey);
      } else if (providerAlias.toLowerCase() === "braintree" && clientToken) {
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

  private async _mountStripeVaultForm(publishableKey: string): Promise<void> {
    try {
      const win = window as unknown as VaultWindow;
      if (!win.Stripe) {
        await loadExternalScript(STRIPE_JS_URL);
      }
      if (!win.Stripe) {
        throw new Error("Stripe.js failed to initialize.");
      }
      await this.updateComplete;
      const container = this.renderRoot.querySelector<HTMLElement>("#merchello-vault-mount");
      if (!container) {
        throw new Error("Payment form container unavailable.");
      }
      const stripe = win.Stripe(publishableKey);
      const elements = stripe.elements();
      const card = elements.create("card");
      card.mount(container);
      this._stripeClient = stripe;
      this._stripeCardElement = card;
    } catch {
      this._errorMessage = this._t("account.paymentFormLoadError", "Unable to load payment form.");
      this._vaultSdkMode = "custom";
    } finally {
      this._vaultSdkLoading = false;
    }
  }

  private async _mountBraintreeVaultForm(clientToken: string): Promise<void> {
    try {
      const win = window as unknown as VaultWindow;
      if (!win.braintree?.dropin) {
        await loadExternalScript(BRAINTREE_DROPIN_URL);
      }
      if (!win.braintree?.dropin) {
        throw new Error("Braintree Drop-in failed to initialize.");
      }
      await this.updateComplete;
      const container = this.renderRoot.querySelector<HTMLElement>("#merchello-vault-mount");
      if (!container) {
        throw new Error("Payment form container unavailable.");
      }
      this._braintreeDropin = await win.braintree.dropin.create({
        authorization: clientToken,
        container,
      });
    } catch {
      this._errorMessage = this._t("account.paymentFormLoadError", "Unable to load payment form.");
      this._vaultSdkMode = "custom";
    } finally {
      this._vaultSdkLoading = false;
    }
  }

  private async _submitVaultConfirm(e: Event): Promise<void> {
    e.preventDefault();
    const session = this._vaultSetupSession;
    if (!session || this._busyAction) return;

    this._busyAction = `vault-confirm:${session.providerAlias}`;
    this._statusMessage = "";
    this._errorMessage = "";

    try {
      let paymentMethodToken: string | undefined = this._vaultCustomToken.trim() || undefined;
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
    const res = await fetch(
      this._url("/subscriptions"),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
      const data = (await res.json()) as PortalSubscription[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._subscriptions = data;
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

      const safeLogoutUrl = resolveSafeUrl(this.logoutRedirectUrl, true);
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
    this._passwordErrors = [];

    if (!this._currentPassword || !this._newPassword) {
      this._errorMessage = this._t(
        "account.passwordRequiredError",
        "Please enter your current password and a new password.",
      );
      return;
    }

    if (this._newPassword !== this._confirmNewPassword) {
      this._errorMessage = this._t(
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
        this._errorMessage =
          data.errorMessage ??
          data.error ??
          this._t("account.passwordUpdateError", "Unable to update password.");
        return;
      }

      this._clearPasswordFields();
      this._statusMessage = this._t("account.passwordUpdated", "Password updated successfully.");
    } catch {
      this._errorMessage = this._t("account.passwordUpdateNetworkError", "Network error updating password.");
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

  private _startEditAddress(addr: PortalAddress): void {
    this._editingAddressId = addr.id;
    this._addrLabel = addr.label ?? "";
    this._addrName = addr.name ?? "";
    this._addrCompany = addr.company ?? "";
    this._addrLine1 = addr.addressOne ?? "";
    this._addrLine2 = addr.addressTwo ?? "";
    this._addrCity = addr.townCity ?? "";
    this._addrCountyState = addr.countyState ?? "";
    this._addrRegionCode = addr.regionCode ?? "";
    this._addrPostal = addr.postalCode ?? "";
    this._addrCountry = (addr.countryCode ?? "US").trim().toUpperCase() || "US";
    this._addrCountryName = addr.country ?? this._addrCountry;
    this._addrPhone = addr.phone ?? "";
    this._addrDefault = addr.isDefault;
    this._showAddAddress = true;
    void this._ensureCountriesLoaded();
    void this._loadRegionsForCountry(this._addrCountry);
  }

  private _resetAddressForm(): void {
    this._editingAddressId = null;
    this._addrLabel = "";
    this._addrName = "";
    this._addrCompany = "";
    this._addrLine1 = "";
    this._addrLine2 = "";
    this._addrCity = "";
    this._addrCountyState = "";
    this._addrRegionCode = "";
    this._addrPostal = "";
    this._addrCountry = "US";
    this._addrCountryName = "United States";
    this._addrPhone = "";
    this._addrDefault = true;
    this._regions = [];
  }

  private async _saveAddress(e: Event): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    const isEdit = Boolean(this._editingAddressId);
    this._busyAction = isEdit ? `save-address:${this._editingAddressId}` : "save-address";
    this._statusMessage = "";
    this._errorMessage = "";
    const countryCode = this._addrCountry.trim().toUpperCase() || "US";
    const matchedCountry = this._countries.find((c) => c.code === countryCode);
    const country = matchedCountry?.name || this._addrCountryName.trim() || countryCode;
    const regionCode = this._addrRegionCode.trim().toUpperCase();
    const matchedRegion = regionCode ? this._regions.find((r) => r.regionCode === regionCode) : undefined;
    const countyState = matchedRegion?.name || this._addrCountyState.trim();

    const basePayload = {
      label: this._addrLabel.trim() || "Home",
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
    // Omit addressType on edit so the server partial-update preserves the existing Billing/Shipping/Both type.
    const payload = isEdit ? basePayload : { ...basePayload, addressType: 3 };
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

  private async _loadReturns(signal?: AbortSignal, requestId?: number): Promise<void> {
    const res = await fetch(
      this._url("/returns?page=1&pageSize=50"),
      this._buildRequestInit(signal ? { signal } : {}),
    );
    if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
    if (this._handleUnauthorized(res)) return;
    if (res.ok) {
      const data = (await res.json()) as { items?: PortalReturn[] } | PortalReturn[];
      if (signal?.aborted || (requestId !== undefined && requestId !== this._refreshRequestId)) return;
      this._returns = Array.isArray(data) ? data : (data.items ?? []);
    }
  }

  private async _openReturnRequestForm(invoiceId: string): Promise<void> {
    if (!invoiceId || this._busyAction) return;
    this._busyAction = `return-eligibility:${invoiceId}`;
    this._statusMessage = "";
    this._errorMessage = "";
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
  }

  private async _submitReturnRequest(e: Event, invoiceId: string): Promise<void> {
    e.preventDefault();
    if (this._busyAction || !this._returnEligibility) return;

    this._statusMessage = "";
    this._errorMessage = "";

    const selected = this._returnEligibility.lineItems.filter(
      (li) => li.isEligible && this._returnSelections[li.lineItemId]?.selected,
    );
    if (selected.length === 0) {
      this._errorMessage = this._t("account.returnSelectItemError", "Please select at least one item to return.");
      return;
    }

    const lineItems = [];
    for (const item of selected) {
      const sel = this._returnSelections[item.lineItemId];
      const reason = this._returnReasons.find((r) => r.id === sel.reasonId);
      if (!sel.reasonId) {
        this._errorMessage = this._t("account.returnSelectReasonError", "Please choose a return reason for each item.");
        return;
      }
      if (reason?.requiresCustomerComment && !sel.comments.trim()) {
        this._errorMessage = this._t(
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
        this._errorMessage =
          errData.error ?? errData.message ?? this._t("account.returnSubmitError", "Unable to submit return request.");
        return;
      }
      const created = (await res.json()) as PortalReturn;
      this._showReturnForm = false;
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
      this._errorMessage = this._t("account.returnSubmitNetworkError", "Network error submitting return request.");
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

  override render() {
    if (this._loading) {
      return html`<div class="portal" part="portal" dir=${this._dir}><p class="muted">${this._t("account.loading", "Loading your account...")}</p></div>`;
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

    const isBusy = Boolean(this._busyAction);
    const isSigningOut = this._busyAction === "sign-out";

    return html`
      <div class="portal" part="portal" dir=${this._dir}>
        <header class="portal-header" part="header">
          <div class="header-top">
            <div>
              <h2>${this._t("account.title", "My Account")}</h2>
              ${this._profile ? html`<p class="muted">${this._profile.email}</p>` : nothing}
            </div>
            <button
              type="button"
              class="btn"
              part="sign-out-button"
              ?disabled=${isBusy}
              @click=${() => void this._handleSignOut()}
            >
              ${isSigningOut
                ? this._t("account.signingOut", "Signing out...")
                : this._t("account.signOut", "Sign Out")}
            </button>
          </div>
          <nav class="tabs" part="tabs" aria-label=${this._t("account.sectionsAriaLabel", "Account sections")}>
            ${(
              [
                ["orders", this._t("account.orders", "Orders")],
                ["returns", this._t("account.returns", "Returns")],
                ["subscriptions", this._t("account.subscriptions", "Subscriptions")],
                ["addresses", this._t("account.addresses", "Addresses")],
                ["profile", this._t("account.profile", "Profile")],
                ["gift-cards", this._t("account.giftCards", "Gift Cards")],
                ["downloads", this._t("account.downloads", "Downloads")],
                ["payment-methods", this._t("account.savedCards", "Saved Cards")],
              ] as Array<[PortalTab, string]>
            ).map(
              ([id, label]) => html`
                <button
                  type="button"
                  part="tab"
                  class="tab ${this._activeTab === id ? "active" : ""}"
                  aria-current=${this._activeTab === id ? "page" : "false"}
                  @click=${() => {
                    if (this._activeTab === "payment-methods" && id !== "payment-methods") {
                      this._closeAddPaymentMethod();
                    }
                    this._activeTab = id;
                    this._confirmCancelSubscriptionId = null;
                    this._confirmDeletePaymentMethodId = null;
                    this._confirmCancelReturnId = null;
                    this._cancelReturnReason = "";
                  }}
                >
                  ${label}
                </button>
              `,
            )}
          </nav>
        </header>

        ${this._errorMessage ? html`<div role="alert" class="banner error" part="banner">${this._errorMessage}</div>` : nothing}
        ${this._statusMessage ? html`<div role="status" class="banner ok" part="banner">${this._statusMessage}</div>` : nothing}

        <section class="panel" part="panel">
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

      return html`
        <div>
          <button
            type="button"
            class="btn"
            @click=${() => {
              this._orderDetailRequestId += 1;
              this._orderDetailAbortController?.abort();
              this._selectedOrder = null;
            }}
          >
            ${this._t("account.backToOrders", "← Back to Orders")}
          </button>
          <h3 class="detail-heading">${this._t("account.orderHeading", "Order {0}", o.invoiceNumber)}</h3>
          <p class="muted">${this._formatDate(o.dateCreated)} • ${o.paymentStatus} • ${o.fulfillmentStatus}</p>

          <ul class="list">
            ${o.lineItems.map(
              (li) => html`
                <li>
                  <div class="line-item-info">
                    <span>${li.quantity} × ${li.name}</span>
                    ${li.sku ? html`<span class="muted small">${this._t("account.skuLabel", "SKU: {0}", li.sku)}</span>` : nothing}
                  </div>
                  <strong>${li.formattedTotal ?? li.formattedLineTotal ?? formatMoney(li.total ?? li.lineTotal ?? li.unitPrice * li.quantity, o.currencyCode, locale)}</strong>
                </li>
              `,
            )}
          </ul>

          <div class="card order-summary-card">
            <h4>${this._t("account.orderSummary", "Order Summary")}</h4>
            <dl class="totals-list">
              <div class="totals-row">
                <dt>${this._t("account.subtotal", "Subtotal")}</dt>
                <dd>${subTotalFormatted}</dd>
              </div>
              ${o.discount > 0
                ? html`
                    <div class="totals-row discount">
                      <dt>${this._t("account.discount", "Discount")}</dt>
                      <dd>-${discountFormatted}</dd>
                    </div>
                  `
                : nothing}
              <div class="totals-row">
                <dt>${this._t("account.shipping", "Shipping")}</dt>
                <dd>${shippingFormatted}</dd>
              </div>
              ${paymentFeeValue > 0
                ? html`
                    <div class="totals-row">
                      <dt>${this._t("account.paymentFee", "Payment Fee")}</dt>
                      <dd>${paymentFeeFormatted}</dd>
                    </div>
                  `
                : nothing}
              <div class="totals-row">
                <dt>${this._t("account.tax", "Tax")}</dt>
                <dd>${taxFormatted}</dd>
              </div>
              <div class="totals-row totals-grand">
                <dt>${this._t("account.total", "Total")}</dt>
                <dd>${totalFormatted}</dd>
              </div>
            </dl>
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
                          <span>${s.carrier || this._t("account.carrier", "Carrier")} — ${s.status}${shipped ? ` (${this._formatDate(shipped)})` : ""}</span>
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
            ${!this._isOrderCancelled(o)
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
            <a class="btn" href=${this._resolveCheckoutUrl()}>${this._t("account.goToCheckout", "Go to Checkout")}</a>
          </div>

          ${this._showReturnForm && this._returnEligibility ? this._renderOrderReturnForm(orderId) : nothing}
        </div>
      `;
    }

    if (this._orders.length === 0) {
      return html`<p class="muted">${this._t("account.noOrders", "You haven't placed any orders yet.")}</p>`;
    }

    const hasMoreOrders = this._orders.length < this._totalOrders;

    return html`
      <div class="cards">
        ${this._orders.map(
          (o) => {
            const orderId = o.id ?? o.invoiceId ?? "";
            const isDownloadingPdf = this._busyAction === `invoice-pdf:${orderId}`;
            return html`
              <article class="card">
                <div class="card-row">
                  <strong>${o.invoiceNumber}</strong>
                  <strong>${o.formattedTotal}</strong>
                </div>
                <p class="muted">
                  ${this._formatDate(o.dateCreated)} • ${this._t("account.itemCount", "{0} item(s)", o.itemCount)} • ${o.paymentStatus}
                </p>
                <div class="actions">
                  <button type="button" class="btn" @click=${() => void this._loadOrderDetail(orderId)}>
                    ${this._t("account.viewDetails", "View Details")}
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
      ${hasMoreOrders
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
    `;
  }

  private _isOrderCancelled(order: PortalOrderItem): boolean {
    return Boolean(order.isCancelled) || order.fulfillmentStatus.trim().toLowerCase() === "cancelled";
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
    let total = 0;
    for (const item of elig.lineItems) {
      const sel = this._returnSelections[item.lineItemId];
      if (!item.isEligible || !sel?.selected) continue;
      const qty = Math.max(1, Math.min(item.quantityReturnable, Math.floor(sel.quantity || 1)));
      total += item.effectiveRefundableUnitAmount * qty;
    }
    return Math.round(total * 100) / 100;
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
          <h4>${this._t("account.requestReturn", "Request Return")}</h4>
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
        <h4>${this._t("account.requestReturnForOrder", "Request Return for Order {0}", elig.invoiceNumber)}</h4>
        ${elig.returnWindowDays && elig.returnWindowDays > 0
          ? html`
              <p class="muted small">
                ${this._t("account.returnWindowNotice", "Returns are accepted within {0} days of order placement.", elig.returnWindowDays)}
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

        <div class="actions">
          <button type="submit" class="btn primary" ?disabled=${isBusy || this._returnReasons.length === 0}>
            ${this._t("account.submitReturnRequest", "Submit Return Request")}
          </button>
          <button type="button" class="btn" @click=${() => (this._showReturnForm = false)}>
            ${this._t("account.cancel", "Cancel")}
          </button>
        </div>
      </form>
    `;
  }

  private _renderReturns() {
    const isBusy = Boolean(this._busyAction);
    if (this._returns.length === 0) {
      return html`
        <p class="muted">
          ${this._t("account.noReturns", "You have no return requests yet. Open an order to request a return.")}
        </p>
      `;
    }

    return html`
      <div class="cards">
        ${this._returns.map((ret) => {
          const isEditingTracking = this._trackingReturnId === ret.id;
          const isConfirmingCancel = this._confirmCancelReturnId === ret.id;
          const hasTracking = Boolean(ret.carrier || ret.trackingNumber);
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

              ${ret.lineItems.length > 0
                ? html`
                    <ul class="list">
                      ${ret.lineItems.map(
                        (li) => html`
                          <li>
                            <span>
                              ${li.quantityRequested} × ${li.name || li.sku || ""}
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
                                <input
                                  type="text"
                                  class="cancel-reason-input"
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
    `;
  }

  private _renderAddresses() {
    const isBusy = Boolean(this._busyAction);
    const currentCode = this._addrCountry.trim().toUpperCase();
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
        <div class="actions" style="margin-bottom: 12px;">
          <button
            type="button"
            class="btn primary"
            ?disabled=${isBusy}
            @click=${() => {
              if (this._showAddAddress) {
                this._showAddAddress = false;
                this._resetAddressForm();
              } else {
                this._resetAddressForm();
                this._showAddAddress = true;
                void this._ensureCountriesLoaded();
                void this._loadRegionsForCountry(this._addrCountry);
              }
            }}
          >
            ${this._showAddAddress ? this._t("account.cancel", "Cancel") : this._t("account.addAddress", "+ Add Address")}
          </button>
        </div>

        ${this._showAddAddress
          ? html`
              <form class="form" @submit=${(e: Event) => void this._saveAddress(e)}>
                <input
                  name="label"
                  placeholder=${this._t("account.addressLabelPlaceholder", "Label (Home, Office)")}
                  .value=${this._addrLabel}
                  @input=${(e: Event) => (this._addrLabel = (e.target as HTMLInputElement).value)}
                />
                <input
                  name="name"
                  required
                  placeholder=${this._t("account.fullNamePlaceholder", "Full Name")}
                  .value=${this._addrName}
                  @input=${(e: Event) => (this._addrName = (e.target as HTMLInputElement).value)}
                />
                <input
                  name="company"
                  placeholder=${this._t("account.companyPlaceholder", "Company (optional)")}
                  .value=${this._addrCompany}
                  @input=${(e: Event) => (this._addrCompany = (e.target as HTMLInputElement).value)}
                />
                <input
                  name="addressOne"
                  required
                  placeholder=${this._t("account.addressLine1Placeholder", "Address Line 1")}
                  .value=${this._addrLine1}
                  @input=${(e: Event) => (this._addrLine1 = (e.target as HTMLInputElement).value)}
                />
                <input
                  name="addressTwo"
                  placeholder=${this._t("account.addressLine2Placeholder", "Address Line 2 (optional)")}
                  .value=${this._addrLine2}
                  @input=${(e: Event) => (this._addrLine2 = (e.target as HTMLInputElement).value)}
                />
                <input
                  name="townCity"
                  required
                  placeholder=${this._t("account.cityPlaceholder", "City")}
                  .value=${this._addrCity}
                  @input=${(e: Event) => (this._addrCity = (e.target as HTMLInputElement).value)}
                />
                <select
                  name="countryCode"
                  required
                  aria-label=${this._t("account.selectCountry", "Select country")}
                  .value=${currentCode}
                  @change=${(e: Event) => this._handleCountrySelectChange((e.target as HTMLSelectElement).value)}
                >
                  ${countryOptions.length === 0
                    ? html`<option value="">${this._t("account.selectCountry", "Select country")}</option>`
                    : nothing}
                  ${countryOptions.map(
                    (c) => html`<option value=${c.code} ?selected=${c.code === currentCode}>${c.name}</option>`,
                  )}
                </select>
                ${regionOptions.length > 0
                  ? html`
                      <select
                        name="regionCode"
                        aria-label=${this._t("account.selectRegion", "Select region (optional)")}
                        ?disabled=${this._loadingRegions}
                        .value=${currentRegionCode}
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
                        name="countyState"
                        placeholder=${this._t("account.regionPlaceholder", "County / Region (optional)")}
                        .value=${this._addrCountyState}
                        @input=${(e: Event) => {
                          this._addrCountyState = (e.target as HTMLInputElement).value;
                          this._addrRegionCode = "";
                        }}
                      />
                    `}
                <input
                  name="postalCode"
                  required
                  placeholder=${this._t("account.postalCodePlaceholder", "Postal Code")}
                  .value=${this._addrPostal}
                  @input=${(e: Event) => (this._addrPostal = (e.target as HTMLInputElement).value)}
                />
                <input
                  name="phone"
                  type="tel"
                  placeholder=${this._t("account.phonePlaceholder", "Phone (optional)")}
                  .value=${this._addrPhone}
                  @input=${(e: Event) => (this._addrPhone = (e.target as HTMLInputElement).value)}
                />
                <label class="checkbox-label">
                  <input type="checkbox" .checked=${this._addrDefault} @change=${(e: Event) => (this._addrDefault = (e.target as HTMLInputElement).checked)} />
                  ${this._t("account.setAsDefault", "Set as default")}
                </label>
                <button type="submit" class="btn primary" ?disabled=${isBusy}>
                  ${this._editingAddressId
                    ? this._t("account.updateAddress", "Update Address")
                    : this._t("account.saveAddress", "Save Address")}
                </button>
              </form>
            `
          : nothing}

        ${this._addresses.length === 0
          ? html`<p class="muted">${this._t("account.noSavedAddresses", "No saved addresses yet.")}</p>`
          : html`
              <div class="cards">
                ${this._addresses.map((a) => {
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
                        ${a.isDefault ? html`<span class="badge">${this._t("account.defaultBadge", "Default")}</span>` : nothing}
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
                        <button type="button" class="btn danger" ?disabled=${isBusy} @click=${() => void this._deleteAddress(a.id)}>
                          ${this._t("account.delete", "Delete")}
                        </button>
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
    return html`
      <div class="profile-sections">
        <form class="form" @submit=${(e: Event) => void this._saveProfile(e)}>
          <label>${this._t("account.firstName", "First Name")} <input name="firstName" autocomplete="given-name" .value=${this._firstName} @input=${(e: Event) => (this._firstName = (e.target as HTMLInputElement).value)} /></label>
          <label>${this._t("account.lastName", "Last Name")} <input name="lastName" autocomplete="family-name" .value=${this._lastName} @input=${(e: Event) => (this._lastName = (e.target as HTMLInputElement).value)} /></label>
          <label class="checkbox-label">
            <input type="checkbox" .checked=${this._acceptsMarketing} @change=${(e: Event) => (this._acceptsMarketing = (e.target as HTMLInputElement).checked)} />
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
          <button type="submit" class="btn primary" ?disabled=${isBusy}>${this._t("account.saveProfile", "Save Profile")}</button>
        </form>

        <hr class="section-divider" />

        <form class="form password-form" @submit=${(e: Event) => void this._changePassword(e)}>
          <h3>${this._t("account.changePasswordHeading", "Change Password")}</h3>
          <label>
            ${this._t("account.currentPassword", "Current Password")}
            <input
              type="password"
              name="currentPassword"
              autocomplete="current-password"
              required
              .value=${this._currentPassword}
              @input=${(e: Event) => (this._currentPassword = (e.target as HTMLInputElement).value)}
            />
          </label>
          <label>
            ${this._t("account.newPassword", "New Password")}
            <input
              type="password"
              name="newPassword"
              autocomplete="new-password"
              required
              .value=${this._newPassword}
              @input=${(e: Event) => (this._newPassword = (e.target as HTMLInputElement).value)}
            />
          </label>
          <label>
            ${this._t("account.confirmNewPassword", "Confirm New Password")}
            <input
              type="password"
              name="confirmNewPassword"
              autocomplete="new-password"
              required
              .value=${this._confirmNewPassword}
              @input=${(e: Event) => (this._confirmNewPassword = (e.target as HTMLInputElement).value)}
            />
          </label>
          ${this._passwordErrors.length > 0
            ? html`
                <ul class="validation-errors" role="alert">
                  ${this._passwordErrors.map((err) => html`<li>${err}</li>`)}
                </ul>
              `
            : nothing}
          <button type="submit" class="btn primary" ?disabled=${isBusy}>
            ${isUpdatingPassword
              ? this._t("account.updatingPassword", "Updating...")
              : this._t("account.updatePassword", "Update Password")}
          </button>
        </form>
      </div>
    `;
  }

  private _renderGiftCards() {
    const locale = this._resolveCulture() || undefined;
    if (this._giftCards.length === 0) {
      return html`<p class="muted">${this._t("account.noGiftCards", "You do not have any gift cards associated with your account.")}</p>`;
    }
    return html`
      <div class="cards">
        ${this._giftCards.map(
          (gc) => html`
            <article class="card">
              <div class="card-row">
                <code>${gc.maskedCode}</code>
                <strong>${gc.formattedBalance ?? gc.formattedCurrentBalance ?? formatMoney(gc.currentBalance, gc.currencyCode, locale)}</strong>
              </div>
              <p class="muted">
                ${this._t("account.statusLabel", "Status: {0}", gc.status)}
                ${gc.expirationDate ? ` • ${this._t("account.expiresOn", "Expires {0}", this._formatDate(gc.expirationDate))}` : ""}
              </p>
            </article>
          `,
        )}
      </div>
    `;
  }

  private _renderDownloads() {
    if (this._downloads.length === 0) {
      return html`<p class="muted">${this._t("account.noDownloads", "No digital downloads available.")}</p>`;
    }
    return html`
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
    `;
  }

  private _renderPaymentMethods() {
    const isBusy = Boolean(this._busyAction);
    const isConfirmingVault = Boolean(this._busyAction?.startsWith("vault-confirm:"));

    return html`
      <div>
        ${this._vaultProviders.length > 0
          ? html`
              <div class="actions" style="margin-bottom: 12px;">
                <button
                  type="button"
                  class="btn primary"
                  ?disabled=${isBusy}
                  @click=${() => {
                    if (this._showAddPaymentMethod) {
                      this._closeAddPaymentMethod();
                    } else {
                      this._openAddPaymentMethod();
                    }
                  }}
                >
                  ${this._showAddPaymentMethod
                    ? this._t("account.cancel", "Cancel")
                    : this._t("account.addPaymentMethod", "+ Add Payment Method")}
                </button>
              </div>
            `
          : nothing}

        ${this._showAddPaymentMethod
          ? this._vaultSetupSession
            ? html`
                <form class="form card vault-form" @submit=${(e: Event) => void this._submitVaultConfirm(e)}>
                  ${this._vaultSdkMode === "stripe" || this._vaultSdkMode === "braintree"
                    ? html`
                        ${this._vaultSdkLoading
                          ? html`<p class="muted">${this._t("account.loadingPaymentForm", "Loading payment form...")}</p>`
                          : nothing}
                        <div id="merchello-vault-mount" class="vault-mount"></div>
                      `
                    : html`
                        <input
                          name="paymentMethodToken"
                          placeholder=${this._t("account.paymentMethodTokenPlaceholder", "Payment method token (optional)")}
                          .value=${this._vaultCustomToken}
                          @input=${(e: Event) => (this._vaultCustomToken = (e.target as HTMLInputElement).value)}
                        />
                      `}
                  <label class="checkbox-label">
                    <input
                      type="checkbox"
                      .checked=${this._vaultSetAsDefault}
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
                </form>
              `
            : html`
                <form class="form card vault-form" @submit=${(e: Event) => void this._startVaultSetup(e)}>
                  ${this._vaultProviders.length > 1
                    ? html`
                        <label>
                          ${this._t("account.paymentProvider", "Payment Provider")}
                          <select
                            name="providerAlias"
                            .value=${this._selectedVaultProvider}
                            @change=${(e: Event) => (this._selectedVaultProvider = (e.target as HTMLSelectElement).value)}
                          >
                            ${this._vaultProviders.map(
                              (p) => html`<option value=${p.alias} ?selected=${p.alias === this._selectedVaultProvider}>${p.displayName}</option>`,
                            )}
                          </select>
                        </label>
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
                      .checked=${this._vaultSetAsDefault}
                      @change=${(e: Event) => (this._vaultSetAsDefault = (e.target as HTMLInputElement).checked)}
                    />
                    ${this._t("account.setDefaultPaymentMethod", "Set as default payment method")}
                  </label>
                  <div class="actions">
                    <button type="submit" class="btn primary" ?disabled=${isBusy || !this._selectedVaultProvider}>
                      ${this._t("account.continueToSetup", "Continue")}
                    </button>
                  </div>
                </form>
              `
          : nothing}

        ${this._paymentMethods.length === 0
          ? html`<p class="muted">${this._t("account.noPaymentMethods", "No saved payment methods on file.")}</p>`
          : html`
              <div class="cards">
                ${this._paymentMethods.map((m) => {
                  const isConfirmingDelete = this._confirmDeletePaymentMethodId === m.id;
                  return html`
                    <article class="card">
                      <div class="card-row">
                        <span>
                          <strong>${m.displayLabel}</strong>
                          ${m.expiryFormatted ? html` <span class="muted">(${this._t("account.expShort", "exp {0}", m.expiryFormatted)})</span>` : nothing}
                        </span>
                        <span class="badge-group">
                          ${m.isExpired ? html`<span class="badge expired">${this._t("account.expiredBadge", "Expired")}</span>` : nothing}
                          ${m.isDefault ? html`<span class="badge">${this._t("account.defaultBadge", "Default")}</span>` : nothing}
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
                              <span class="confirm-prompt" role="alert">
                                ${this._t("account.removePaymentMethodPrompt", "Remove this saved payment method?")}
                              </span>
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
    if (this._subscriptions.length === 0) {
      return html`<p class="muted">${this._t("account.noSubscriptions", "You do not have any active subscriptions.")}</p>`;
    }
    const isBusy = Boolean(this._busyAction);
    return html`
      <div class="cards">
        ${this._subscriptions.map(
          (sub) => {
            const statusName = normalizeSubscriptionStatus(sub.status);
            const displayStatus = this._formatSubscriptionStatus(statusName, sub.statusLabel);
            const cadence = this._formatSubscriptionCadence(sub.billingInterval, sub.billingIntervalCount);
            const qty = Math.max(1, sub.quantity || 1);
            const recurringTotal = sub.amount * qty;
            const supportsPause = sub.capabilities?.supportsPause ?? true;
            const supportsPortal = sub.capabilities?.supportsCustomerPortal ?? true;
            const supportsCancelAtPeriodEnd = sub.capabilities?.supportsCancelAtPeriodEnd ?? true;
            const canPause = (statusName === "Active" || statusName === "Trialing") && supportsPause;
            const canResume =
              statusName === "Paused" ||
              ((statusName === "Active" || statusName === "Trialing") && sub.cancelAtPeriodEnd);
            const canCancel =
              statusName !== "Cancelled" &&
              statusName !== "Ended" &&
              !(supportsCancelAtPeriodEnd && sub.cancelAtPeriodEnd);
            const safeApprovalUrl = getSafeTrackingUrl(sub.approvalRedirectUrl ?? undefined);
            const isConfirmingCancel = this._confirmCancelSubscriptionId === sub.id;
            const isExpanded = this._expandedSubscriptionId === sub.id;
            const detail = this._subscriptionDetails[sub.id];
            const isLoadingDetail = this._loadingSubscriptionDetailId === sub.id;

            return html`
              <article class="card">
                <div class="card-row">
                  <strong>${sub.planName}</strong>
                  <strong>
                    ${formatMoney(recurringTotal, sub.currencyCode, locale)}
                    <span class="muted small">(${cadence})</span>
                  </strong>
                </div>
                <p class="muted">
                  ${this._t("account.statusLabel", "Status: {0}", displayStatus)} • ${this._t("account.qtyShort", "Qty {0}", qty)}
                  ${qty > 1 ? ` (${formatMoney(sub.amount, sub.currencyCode, locale)} ea)` : ""}
                  ${sub.trialEndsAt ? ` • ${this._t("account.trialEnds", "Trial ends {0}", this._formatDate(sub.trialEndsAt))}` : ""}
                  ${sub.nextBillingDate ? ` • ${this._t("account.nextBilling", "Next billing {0}", this._formatDate(sub.nextBillingDate))}` : ""}
                  ${sub.cancelAtPeriodEnd ? ` • ${this._t("account.cancelsAtPeriodEnd", "Cancels at period end")}` : ""}
                </p>
                ${statusName === "PastDue" || (sub.paymentFailureCount ?? 0) > 0
                  ? html`
                      <p class="small" role="alert" style="color: #b91c1c; margin: 6px 0;">
                        ${this._t(
                          "account.subscriptionPaymentFailedNotice",
                          "Your last recurring payment failed. Please update your payment method to keep your subscription active.",
                        )}
                      </p>
                    `
                  : nothing}
                <div class="actions">
                  ${safeApprovalUrl
                    ? html`
                        <a class="btn primary" href=${safeApprovalUrl} target="_blank" rel="noopener noreferrer">
                          ${this._t("account.completeSubscriptionApproval", "Complete Recurring Approval")}
                        </a>
                      `
                    : nothing}
                  ${canPause
                    ? html`<button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "pause")}>${this._t("account.pause", "Pause")}</button>`
                    : nothing}
                  ${canResume
                    ? html`<button type="button" class="btn primary" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "resume")}>${this._t("account.resume", "Resume")}</button>`
                    : nothing}
                  ${statusName !== "Cancelled" && statusName !== "Ended" && supportsPortal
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
                            @click=${() => (this._confirmCancelSubscriptionId = sub.id)}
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
                                            (${this._formatDate(inv.periodStart)} – ${this._formatDate(inv.periodEnd)})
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
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, var(--merchello-text, #111827));
    }
    .portal {
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      padding: 24px;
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
      gap: 12px;
      flex-wrap: wrap;
    }
    h2, h3, h4 { margin: 0 0 8px; }
    .detail-heading { margin-top: 14px; }
    .muted { color: var(--merchello-muted, #6b7280); font-size: 0.9rem; margin: 4px 0; }
    .small { font-size: 0.8rem; }
    .tabs { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 12px; }
    .tab {
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: transparent;
      color: inherit;
      padding: 8px 14px;
      border-radius: 8px;
      cursor: pointer;
      font-weight: 500;
    }
    .tab.active {
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      border-color: var(--merchello-accent, #111827);
    }
    .cards { display: grid; gap: 12px; }
    .card {
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 10px;
      padding: 16px;
    }
    .card-row { display: flex; justify-content: space-between; align-items: center; gap: 8px; flex-wrap: wrap; }
    .list { list-style: none; padding: 0; margin: 12px 0; display: grid; gap: 10px; }
    .list li { display: flex; justify-content: space-between; align-items: center; gap: 12px; padding: 10px 12px; border: 1px solid var(--merchello-border, #e5e7eb); border-radius: 8px; }
    .line-item-info { display: flex; flex-direction: column; gap: 2px; }
    .order-summary-card { margin: 16px 0; }
    .totals-list { margin: 8px 0 0; display: grid; gap: 6px; }
    .totals-row { display: flex; justify-content: space-between; align-items: baseline; gap: 12px; font-size: 0.92rem; }
    .totals-row dt { color: var(--merchello-muted, #6b7280); margin: 0; }
    .totals-row dd { margin: 0; font-weight: 500; }
    .totals-row.discount dd { color: var(--merchello-success, #065f46); }
    .totals-grand { border-top: 1px solid var(--merchello-border, #e5e7eb); padding-top: 8px; margin-top: 4px; font-size: 1rem; }
    .totals-grand dt, .totals-grand dd { color: inherit; font-weight: 700; }
    .address-grid { display: grid; grid-template-columns: repeat(auto-fit, minmax(220px, 1fr)); gap: 12px; margin: 16px 0; }
    .address-block { font-style: normal; font-size: 0.9rem; line-height: 1.5; color: var(--merchello-muted, #6b7280); }
    .pagination-bar { display: flex; justify-content: space-between; align-items: center; flex-wrap: wrap; gap: 10px; margin-top: 16px; }
    .actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 10px; }
    .btn {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      padding: 8px 14px;
      border-radius: 8px;
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      text-decoration: none;
      cursor: pointer;
      font-size: 0.9rem;
    }
    .btn.primary {
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      border-color: var(--merchello-accent, #111827);
    }
    .btn.danger { color: var(--merchello-danger, #b91c1c); border-color: #fecaca; }
    .btn:disabled { opacity: 0.6; cursor: not-allowed; }
    .confirm-prompt { align-self: center; font-size: 0.9rem; font-weight: 500; color: #991b1b; }
    .badge-group { display: inline-flex; gap: 6px; align-items: center; }
    .badge { background: #ecfdf5; color: #065f46; padding: 2px 8px; border-radius: 999px; font-size: 0.75rem; font-weight: 600; }
    .badge.expired,
    .badge.return-danger { background: #fef2f2; color: #991b1b; }
    .badge.return-info { background: #eff6ff; color: #1d4ed8; }
    .badge.return-warning { background: #fef3c7; color: #92400e; }
    .badge.return-completed { background: #ecfdf5; color: #065f46; }
    .return-estimate-row {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: 10px 12px;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 8px;
      background: var(--merchello-surface-alt, #f9fafb);
      font-size: 0.92rem;
    }
    .marketing-pending-banner {
      display: grid;
      gap: 6px;
      padding: 12px 14px;
      margin: 6px 0 4px;
      border-radius: 8px;
      background: color-mix(in srgb, #b45309 10%, var(--merchello-bg, #ffffff));
      border: 1px solid color-mix(in srgb, #b45309 45%, var(--merchello-border, #e5e7eb));
      border-inline-start: 4px solid #b45309;
      color: var(--merchello-ink, var(--merchello-text, #111827));
    }
    .marketing-pending-title {
      margin: 0;
      font-weight: 600;
      font-size: 0.92rem;
    }
    .cancel-return-box {
      display: grid;
      gap: 8px;
      width: 100%;
      padding: 10px 12px;
      border: 1px solid #fecaca;
      border-radius: 8px;
      background: #fef2f2;
    }
    .cancel-reason-input {
      padding: 8px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      width: 100%;
      box-sizing: border-box;
      font: inherit;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
    }
    .banner { padding: 10px 14px; border-radius: 8px; margin-bottom: 16px; font-size: 0.9rem; }
    .banner.error { background: #fef2f2; color: #991b1b; }
    .banner.ok { background: #ecfdf5; color: #065f46; }
    .form { display: grid; gap: 10px; max-width: 460px; margin-bottom: 16px; }
    .form label { display: grid; gap: 4px; font-size: 0.9rem; font-weight: 500; }
    .form label.checkbox-label { display: flex; align-items: center; gap: 8px; font-weight: 400; }
    .form input[type="text"],
    .form input:not([type="checkbox"]),
    .form select,
    .form textarea {
      padding: 8px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      width: 100%;
      box-sizing: border-box;
      font: inherit;
      background: var(--merchello-bg, #ffffff);
      color: inherit;
    }
    .return-request-card { margin-top: 16px; max-width: 100%; }
    .return-items-select { display: grid; gap: 10px; }
    .return-item-box { border: 1px solid var(--merchello-border, #e5e7eb); border-radius: 8px; padding: 10px; display: grid; gap: 8px; }
    .return-item-box.disabled { opacity: 0.6; }
    .return-item-fields { display: grid; grid-template-columns: repeat(auto-fit, minmax(160px, 1fr)); gap: 8px; }
    .section-divider { border: 0; border-top: 1px solid var(--merchello-border, #e5e7eb); margin: 20px 0; }
    .validation-errors { margin: 0; padding-inline-start: 18px; color: #991b1b; font-size: 0.88rem; }
    .vault-mount {
      padding: 12px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      background: var(--merchello-bg, #ffffff);
      min-height: 44px;
    }
    .auth-card { text-align: center; max-width: 420px; margin: 0 auto; }
  `;
}

defineCustomElement("merchello-account-portal", MerchelloAccountPortalElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-account-portal": MerchelloAccountPortalElement;
  }
}
