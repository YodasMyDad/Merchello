import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { customElement, property, state } from "lit/decorators.js";

export interface PortalProfile {
  id: string;
  customerId?: string;
  email: string;
  firstName?: string | null;
  lastName?: string | null;
  acceptsMarketing: boolean;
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
  itemCount: number;
}

export interface PortalOrderDetail extends PortalOrderItem {
  subTotal: number;
  discount: number;
  tax: number;
  shipping: number;
  lineItems: Array<{
    id: string;
    name: string;
    sku?: string | null;
    quantity: number;
    unitPrice: number;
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
  displayLabel: string;
  expiryFormatted?: string | null;
  isDefault: boolean;
  isExpired: boolean;
}

export interface PortalSubscription {
  id: string;
  planName: string;
  paymentProviderAlias: string;
  status: number | string;
  statusLabel?: string;
  billingInterval: number | string;
  billingIntervalCount: number;
  amount: number;
  currencyCode: string;
  quantity: number;
  cancelAtPeriodEnd: boolean;
  isPaused: boolean;
  nextBillingDate?: string | null;
  currentPeriodEnd?: string | null;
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
  if (!url) return null;
  const trimmed = url.trim();
  if (!trimmed) return null;
  try {
    const parsed = new URL(trimmed);
    if (parsed.protocol === "http:" || parsed.protocol === "https:") {
      return parsed.href;
    }
  } catch {
    // Invalid URL
  }
  return null;
}

type PortalTab = "orders" | "subscriptions" | "addresses" | "profile" | "gift-cards" | "downloads" | "payment-methods";

@customElement("merchello-account-portal")
export class MerchelloAccountPortalElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/account";

  @property({ type: String, attribute: "login-url" })
  public loginUrl = "/login";

  @property({ type: String, attribute: "checkout-url" })
  public checkoutUrl = "";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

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
  @state() private _profile: PortalProfile | null = null;
  @state() private _orders: PortalOrderItem[] = [];
  @state() private _selectedOrder: PortalOrderDetail | null = null;
  @state() private _addresses: PortalAddress[] = [];
  @state() private _giftCards: PortalGiftCard[] = [];
  @state() private _downloads: PortalDownload[] = [];
  @state() private _paymentMethods: PortalSavedMethod[] = [];
  @state() private _subscriptions: PortalSubscription[] = [];
  @state() private _strings: Record<string, string> = {};

  private _loadedLocalizationCulture: string | null = null;
  private _localizationPromise: Promise<void> | null = null;

  // Profile edit fields
  @state() private _firstName = "";
  @state() private _lastName = "";
  @state() private _acceptsMarketing = false;

  // Address form fields (create or edit)
  @state() private _showAddAddress = false;
  @state() private _editingAddressId: string | null = null;
  @state() private _addrLabel = "";
  @state() private _addrName = "";
  @state() private _addrLine1 = "";
  @state() private _addrCity = "";
  @state() private _addrPostal = "";
  @state() private _addrCountryName = "United States";
  @state() private _addrCountry = "US";
  @state() private _addrDefault = true;

  override connectedCallback(): void {
    super.connectedCallback();
    void this.refresh();
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("culture")) {
      void this._ensureLocalizationLoaded();
    }
  }

  private _resolveCulture(): string {
    const explicit = this.culture?.trim();
    if (explicit) return explicit;
    if (typeof document !== "undefined") {
      const docLang = document.documentElement?.lang?.trim();
      if (docLang) return docLang;
    }
    return "";
  }

  private _storefrontApiUrl(path: string): string {
    const base = this.apiBase.replace(/\/+$/, "");
    if (/\/account$/i.test(base)) {
      return `${base.replace(/\/account$/i, "/storefront")}${path}`;
    }
    return `/api/merchello/storefront${path}`;
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    const raw = this._strings[key];
    let result = typeof raw === "string" && raw.trim().length > 0 ? raw : fallback;
    for (let i = 0; i < args.length; i++) {
      result = result.split(`{${i}}`).join(String(args[i]));
    }
    return result;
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
        const data = (await res.json().catch(() => null)) as { strings?: unknown } | null;
        if (
          data &&
          typeof data === "object" &&
          data.strings &&
          typeof data.strings === "object" &&
          !Array.isArray(data.strings)
        ) {
          this._strings = data.strings as Record<string, string>;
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

  private _resolveStoreKey(): string | null {
    const explicit = this.storeKey?.trim();
    if (explicit) return explicit;
    const fromWindow = (window as { merchelloStore?: { storeKey?: string | null } }).merchelloStore?.storeKey?.trim();
    if (fromWindow) return fromWindow;
    const fromMeta = document.querySelector<HTMLMetaElement>('meta[name="merchello-store"]')?.content?.trim();
    if (fromMeta) return fromMeta;
    const fromQuery = new URLSearchParams(window.location.search).get("storeId")?.trim();
    return fromQuery || null;
  }

  private _resolveCheckoutUrl(): string {
    const explicit = this.checkoutUrl?.trim();
    if (explicit) return explicit;
    const fromWindow = (window as { merchelloStore?: { checkoutUrl?: string | null } }).merchelloStore?.checkoutUrl?.trim();
    return fromWindow || "/checkout";
  }

  private _buildRequestInit(init: RequestInit = {}): RequestInit {
    const storeKey = this._resolveStoreKey();
    const requestInit: RequestInit = {
      credentials: this.credentials,
      ...init,
    };
    if (storeKey) {
      const headers: Record<string, string> = {
        ...((init.headers as Record<string, string> | undefined) ?? {}),
        "X-Merchello-Store": storeKey,
      };
      requestInit.headers = headers;
    }
    return requestInit;
  }

  private _url(path: string): string {
    return `${this.apiBase.replace(/\/+$/, "")}${path}`;
  }

  public async refresh(): Promise<void> {
    this._loading = true;
    this._errorMessage = "";
    try {
      const [, profileRes] = await Promise.all([
        this._ensureLocalizationLoaded(),
        fetch(this._url("/profile"), this._buildRequestInit()),
      ]);
      if (profileRes.status === 401) {
        this._unauthenticated = true;
        this._loading = false;
        return;
      }
      if (!profileRes.ok) {
        this._errorMessage = this._t("account.loadError", "Unable to load account details.");
        this._loading = false;
        return;
      }

      const profile = (await profileRes.json()) as PortalProfile;
      this._unauthenticated = false;
      this._profile = profile;
      this._firstName = profile.firstName ?? "";
      this._lastName = profile.lastName ?? "";
      this._acceptsMarketing = profile.acceptsMarketing;

      await Promise.all([
        this._loadOrders(),
        this._loadSubscriptions(),
        this._loadAddresses(),
        this._loadGiftCards(),
        this._loadDownloads(),
        this._loadPaymentMethods(),
      ]);
    } catch {
      this._errorMessage = this._t("account.loadNetworkError", "Network error loading your account.");
    } finally {
      this._loading = false;
    }
  }

  private async _loadOrders(): Promise<void> {
    const res = await fetch(this._url("/orders?page=1&pageSize=25"), this._buildRequestInit());
    if (res.ok) {
      const data = (await res.json()) as { orders?: PortalOrderItem[]; items?: PortalOrderItem[] };
      this._orders = data.orders ?? data.items ?? [];
    }
  }

  private async _loadOrderDetail(invoiceId: string): Promise<void> {
    this._errorMessage = "";
    try {
      const res = await fetch(this._url(`/orders/${encodeURIComponent(invoiceId)}`), this._buildRequestInit());
      if (!res.ok) {
        this._errorMessage = this._t("account.loadOrderDetailError", "Unable to load order details.");
        return;
      }
      this._selectedOrder = (await res.json()) as PortalOrderDetail;
    } catch {
      this._errorMessage = this._t("account.loadOrderDetailNetworkError", "Network error loading order details.");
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
      window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
    } catch {
      this._statusMessage = "";
      this._errorMessage = this._t("account.reorderNetworkError", "Network error reordering items.");
    } finally {
      this._busyAction = null;
    }
  }

  private async _loadAddresses(): Promise<void> {
    const res = await fetch(this._url("/addresses"), this._buildRequestInit());
    if (res.ok) {
      this._addresses = (await res.json()) as PortalAddress[];
    }
  }

  private async _loadGiftCards(): Promise<void> {
    const res = await fetch(this._url("/gift-cards"), this._buildRequestInit());
    if (res.ok) {
      this._giftCards = (await res.json()) as PortalGiftCard[];
    }
  }

  private async _loadDownloads(): Promise<void> {
    const res = await fetch(this._url("/downloads"), this._buildRequestInit());
    if (res.ok) {
      this._downloads = (await res.json()) as PortalDownload[];
    }
  }

  private async _loadPaymentMethods(): Promise<void> {
    const res = await fetch(this._url("/payment-methods"), this._buildRequestInit());
    if (res.ok) {
      this._paymentMethods = (await res.json()) as PortalSavedMethod[];
    }
  }

  private async _loadSubscriptions(): Promise<void> {
    const res = await fetch(this._url("/subscriptions"), this._buildRequestInit());
    if (res.ok) {
      this._subscriptions = (await res.json()) as PortalSubscription[];
    }
  }

  private async _subscriptionAction(id: string, action: "pause" | "resume" | "cancel"): Promise<void> {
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
          body: action === "cancel" ? JSON.stringify({ cancelAtPeriodEnd: true }) : "{}",
        }),
      );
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
            : this._t("account.subscriptionCancelScheduled", "Subscription scheduled to cancel at end of billing period.");
      await this._loadSubscriptions();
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

  private async _saveProfile(e: Event): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    this._busyAction = "save-profile";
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
            acceptsMarketing: this._acceptsMarketing,
          }),
        }),
      );
      if (!res.ok) {
        const errData = (await res.json().catch(() => ({}))) as { error?: string; message?: string };
        this._errorMessage = errData.error ?? errData.message ?? this._t("account.profileUpdateError", "Unable to update profile.");
        return;
      }
      this._profile = (await res.json()) as PortalProfile;
      this._statusMessage = this._t("account.profileUpdated", "Profile updated.");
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
    this._addrLine1 = addr.addressOne ?? "";
    this._addrCity = addr.townCity ?? "";
    this._addrPostal = addr.postalCode ?? "";
    this._addrCountry = addr.countryCode ?? "US";
    this._addrCountryName = addr.country ?? addr.countryCode ?? "US";
    this._addrDefault = addr.isDefault;
    this._showAddAddress = true;
  }

  private _resetAddressForm(): void {
    this._editingAddressId = null;
    this._addrLabel = "";
    this._addrName = "";
    this._addrLine1 = "";
    this._addrCity = "";
    this._addrPostal = "";
    this._addrCountry = "US";
    this._addrCountryName = "United States";
    this._addrDefault = true;
  }

  private async _saveAddress(e: Event): Promise<void> {
    e.preventDefault();
    if (this._busyAction) return;
    const isEdit = Boolean(this._editingAddressId);
    this._busyAction = isEdit ? `save-address:${this._editingAddressId}` : "save-address";
    this._statusMessage = "";
    this._errorMessage = "";
    const countryCode = this._addrCountry.trim().toUpperCase() || "US";
    const country = this._addrCountryName.trim() || countryCode;
    const basePayload = {
      label: this._addrLabel.trim() || "Home",
      isDefault: this._addrDefault,
      name: this._addrName.trim(),
      addressOne: this._addrLine1.trim(),
      townCity: this._addrCity.trim(),
      postalCode: this._addrPostal.trim(),
      country,
      countryCode,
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

  override render() {
    if (this._loading) {
      return html`<div class="portal"><p class="muted">${this._t("account.loading", "Loading your account...")}</p></div>`;
    }

    if (this._unauthenticated) {
      return html`
        <div class="portal auth-card">
          <h2>${this._t("account.signInTitle", "Sign in to view your account")}</h2>
          <p class="muted">
            ${this._t(
              "account.signInDescription",
              "Track orders, manage saved addresses, view gift card balances, and access downloads.",
            )}
          </p>
          <a class="btn primary" href=${this.loginUrl}>${this._t("account.signInButton", "Sign In")}</a>
        </div>
      `;
    }

    return html`
      <div class="portal">
        <header class="portal-header">
          <div>
            <h2>${this._t("account.title", "My Account")}</h2>
            ${this._profile ? html`<p class="muted">${this._profile.email}</p>` : nothing}
          </div>
          <nav class="tabs" aria-label=${this._t("account.sectionsAriaLabel", "Account sections")}>
            ${(
              [
                ["orders", this._t("account.orders", "Orders")],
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
                  class="tab ${this._activeTab === id ? "active" : ""}"
                  @click=${() => {
                    this._activeTab = id;
                    this._confirmCancelSubscriptionId = null;
                  }}
                >
                  ${label}
                </button>
              `,
            )}
          </nav>
        </header>

        ${this._errorMessage ? html`<div role="alert" class="banner error">${this._errorMessage}</div>` : nothing}
        ${this._statusMessage ? html`<div role="status" class="banner ok">${this._statusMessage}</div>` : nothing}

        <section class="panel">
          ${this._activeTab === "orders" ? this._renderOrders() : nothing}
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
    if (this._selectedOrder) {
      const o = this._selectedOrder;
      return html`
        <div>
          <button type="button" class="btn" @click=${() => (this._selectedOrder = null)}>
            ${this._t("account.backToOrders", "← Back to Orders")}
          </button>
          <h3>${this._t("account.orderHeading", "Order {0}", o.invoiceNumber)}</h3>
          <p class="muted">${this._formatDate(o.dateCreated)} • ${o.paymentStatus} • ${o.fulfillmentStatus}</p>
          <ul class="list">
            ${o.lineItems.map(
              (li) => html`<li><span>${li.quantity} × ${li.name}</span><strong>${li.formattedTotal ?? li.formattedLineTotal ?? ""}</strong></li>`,
            )}
          </ul>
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
              class="btn primary"
              ?disabled=${isBusy}
              @click=${() => void this._handleReorder(o.id ?? o.invoiceId ?? "")}
            >
              ${this._t("account.reorderItems", "Reorder Items")}
            </button>
            <a class="btn" href=${this._resolveCheckoutUrl()}>${this._t("account.goToCheckout", "Go to Checkout")}</a>
          </div>
        </div>
      `;
    }

    if (this._orders.length === 0) {
      return html`<p class="muted">${this._t("account.noOrders", "You haven't placed any orders yet.")}</p>`;
    }

    return html`
      <div class="cards">
        ${this._orders.map(
          (o) => {
            const orderId = o.id ?? o.invoiceId ?? "";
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
    `;
  }

  private _renderAddresses() {
    const isBusy = Boolean(this._busyAction);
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
              }
            }}
          >
            ${this._showAddAddress ? this._t("account.cancel", "Cancel") : this._t("account.addAddress", "+ Add Address")}
          </button>
        </div>

        ${this._showAddAddress
          ? html`
              <form class="form" @submit=${(e: Event) => void this._saveAddress(e)}>
                <input placeholder=${this._t("account.addressLabelPlaceholder", "Label (Home, Office)")} .value=${this._addrLabel} @input=${(e: Event) => (this._addrLabel = (e.target as HTMLInputElement).value)} />
                <input required placeholder=${this._t("account.fullNamePlaceholder", "Full Name")} .value=${this._addrName} @input=${(e: Event) => (this._addrName = (e.target as HTMLInputElement).value)} />
                <input required placeholder=${this._t("account.addressLine1Placeholder", "Address Line 1")} .value=${this._addrLine1} @input=${(e: Event) => (this._addrLine1 = (e.target as HTMLInputElement).value)} />
                <input required placeholder=${this._t("account.cityPlaceholder", "City")} .value=${this._addrCity} @input=${(e: Event) => (this._addrCity = (e.target as HTMLInputElement).value)} />
                <input required placeholder=${this._t("account.postalCodePlaceholder", "Postal Code")} .value=${this._addrPostal} @input=${(e: Event) => (this._addrPostal = (e.target as HTMLInputElement).value)} />
                <input required placeholder=${this._t("account.countryNamePlaceholder", "Country Name (e.g. United States)")} .value=${this._addrCountryName} @input=${(e: Event) => (this._addrCountryName = (e.target as HTMLInputElement).value)} />
                <input required placeholder=${this._t("account.countryCodePlaceholder", "Country Code (US, GB)")} .value=${this._addrCountry} @input=${(e: Event) => (this._addrCountry = (e.target as HTMLInputElement).value)} />
                <label>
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
                ${this._addresses.map(
                  (a) => html`
                    <article class="card">
                      <div class="card-row">
                        <strong>${a.label || a.name || this._t("account.savedAddressFallback", "Saved Address")}</strong>
                        ${a.isDefault ? html`<span class="badge">${this._t("account.defaultBadge", "Default")}</span>` : nothing}
                      </div>
                      <p class="muted">${[a.addressOne, a.townCity, a.postalCode, a.country || a.countryCode].filter(Boolean).join(", ")}</p>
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
                  `,
                )}
              </div>
            `}
      </div>
    `;
  }

  private _renderProfile() {
    const isBusy = Boolean(this._busyAction);
    return html`
      <form class="form" @submit=${(e: Event) => void this._saveProfile(e)}>
        <label>${this._t("account.firstName", "First Name")} <input .value=${this._firstName} @input=${(e: Event) => (this._firstName = (e.target as HTMLInputElement).value)} /></label>
        <label>${this._t("account.lastName", "Last Name")} <input .value=${this._lastName} @input=${(e: Event) => (this._lastName = (e.target as HTMLInputElement).value)} /></label>
        <label>
          <input type="checkbox" .checked=${this._acceptsMarketing} @change=${(e: Event) => (this._acceptsMarketing = (e.target as HTMLInputElement).checked)} />
          ${this._t("account.receivePromotionalEmails", "Receive promotional emails")}
        </label>
        <button type="submit" class="btn primary" ?disabled=${isBusy}>${this._t("account.saveProfile", "Save Profile")}</button>
      </form>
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
        ${this._downloads.map(
          (d) => html`
            <li>
              <span>${d.fileName}</span>
              ${d.isExpired || d.isDownloadLimitReached
                ? html`<span class="muted">${this._t("account.unavailable", "Unavailable")}</span>`
                : html`<a class="btn" href=${d.downloadUrl}>${this._t("account.download", "Download")}</a>`}
            </li>
          `,
        )}
      </ul>
    `;
  }

  private _renderPaymentMethods() {
    if (this._paymentMethods.length === 0) {
      return html`<p class="muted">${this._t("account.noPaymentMethods", "No saved payment methods on file.")}</p>`;
    }
    return html`
      <ul class="list">
        ${this._paymentMethods.map(
          (m) => html`
            <li>
              <span>${m.displayLabel} ${m.expiryFormatted ? `(${this._t("account.expShort", "exp {0}", m.expiryFormatted)})` : ""}</span>
              ${m.isDefault ? html`<span class="badge">${this._t("account.defaultBadge", "Default")}</span>` : nothing}
            </li>
          `,
        )}
      </ul>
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
            const isConfirmingCancel = this._confirmCancelSubscriptionId === sub.id;
            return html`
              <article class="card">
                <div class="card-row">
                  <strong>${sub.planName}</strong>
                  <strong>${formatMoney(sub.amount, sub.currencyCode, locale)}</strong>
                </div>
                <p class="muted">
                  ${this._t("account.statusLabel", "Status: {0}", displayStatus)} • ${this._t("account.qtyShort", "Qty {0}", sub.quantity)}
                  ${sub.nextBillingDate ? ` • ${this._t("account.nextBilling", "Next billing {0}", this._formatDate(sub.nextBillingDate))}` : ""}
                  ${sub.cancelAtPeriodEnd ? ` • ${this._t("account.cancelsAtPeriodEnd", "Cancels at period end")}` : ""}
                </p>
                <div class="actions">
                  ${statusName === "Active"
                    ? html`<button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "pause")}>${this._t("account.pause", "Pause")}</button>`
                    : nothing}
                  ${statusName === "Paused"
                    ? html`<button type="button" class="btn primary" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "resume")}>${this._t("account.resume", "Resume")}</button>`
                    : nothing}
                  ${statusName !== "Cancelled" && statusName !== "Ended"
                    ? html`
                        <button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._openBillingPortal(sub.id)}>
                          ${this._t("account.manageBilling", "Manage Billing")}
                        </button>
                        ${isConfirmingCancel
                          ? html`
                              <span class="confirm-prompt" role="alert">
                                ${this._t("account.cancelAtPeriodEndPrompt", "Cancel at end of billing period?")}
                              </span>
                              <button
                                type="button"
                                class="btn danger"
                                ?disabled=${isBusy}
                                @click=${() => void this._subscriptionAction(sub.id, "cancel")}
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
                            `}
                      `
                    : nothing}
                </div>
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
      color: var(--merchello-text, #111827);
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
    h2, h3, h4 { margin: 0 0 8px; }
    .muted { color: #6b7280; font-size: 0.9rem; margin: 4px 0; }
    .tabs { display: flex; flex-wrap: wrap; gap: 8px; margin-top: 12px; }
    .tab {
      border: 1px solid var(--merchello-border, #e5e7eb);
      background: transparent;
      padding: 8px 14px;
      border-radius: 8px;
      cursor: pointer;
      font-weight: 500;
    }
    .tab.active {
      background: var(--merchello-accent, #111827);
      color: #ffffff;
      border-color: var(--merchello-accent, #111827);
    }
    .cards { display: grid; gap: 12px; }
    .card {
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: 10px;
      padding: 16px;
    }
    .card-row { display: flex; justify-content: space-between; align-items: center; gap: 8px; }
    .list { list-style: none; padding: 0; margin: 12px 0; display: grid; gap: 10px; }
    .list li { display: flex; justify-content: space-between; align-items: center; padding: 10px 12px; border: 1px solid var(--merchello-border, #e5e7eb); border-radius: 8px; }
    .actions { display: flex; gap: 8px; flex-wrap: wrap; margin-top: 10px; }
    .btn {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      padding: 8px 14px;
      border-radius: 8px;
      border: 1px solid var(--merchello-border, #d1d5db);
      background: #ffffff;
      color: inherit;
      text-decoration: none;
      cursor: pointer;
      font-size: 0.9rem;
    }
    .btn.primary {
      background: var(--merchello-accent, #111827);
      color: #ffffff;
      border-color: var(--merchello-accent, #111827);
    }
    .btn.danger { color: #b91c1c; border-color: #fecaca; }
    .btn:disabled { opacity: 0.6; cursor: not-allowed; }
    .confirm-prompt { align-self: center; font-size: 0.9rem; font-weight: 500; color: #991b1b; }
    .badge { background: #ecfdf5; color: #065f46; padding: 2px 8px; border-radius: 999px; font-size: 0.75rem; font-weight: 600; }
    .banner { padding: 10px 14px; border-radius: 8px; margin-bottom: 16px; font-size: 0.9rem; }
    .banner.error { background: #fef2f2; color: #991b1b; }
    .banner.ok { background: #ecfdf5; color: #065f46; }
    .form { display: grid; gap: 10px; max-width: 440px; margin-bottom: 16px; }
    .form input[type="text"], .form input:not([type="checkbox"]) {
      padding: 8px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 8px;
      width: 100%;
      box-sizing: border-box;
    }
    .auth-card { text-align: center; max-width: 420px; margin: 0 auto; }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-account-portal": MerchelloAccountPortalElement;
  }
}
