import { LitElement, html, css, nothing } from "lit";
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

function formatMoney(amount: number, currencyCode: string): string {
  try {
    return new Intl.NumberFormat(undefined, {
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
      const profileRes = await fetch(this._url("/profile"), this._buildRequestInit());
      if (profileRes.status === 401) {
        this._unauthenticated = true;
        this._loading = false;
        return;
      }
      if (!profileRes.ok) {
        this._errorMessage = "Unable to load account details.";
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
      this._errorMessage = "Network error loading your account.";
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
        this._errorMessage = "Unable to load order details.";
        return;
      }
      this._selectedOrder = (await res.json()) as PortalOrderDetail;
    } catch {
      this._errorMessage = "Network error loading order details.";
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
        this._errorMessage = data.message ?? data.error ?? "Unable to reorder items.";
        return;
      }
      this._statusMessage = data.message ?? `Added ${data.addedItemCount ?? 0} item(s) to your cart.`;
      window.dispatchEvent(new CustomEvent("merchello:cart-updated"));
    } catch {
      this._statusMessage = "";
      this._errorMessage = "Network error reordering items.";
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
        this._errorMessage = errData.error ?? errData.message ?? `Unable to ${action} subscription.`;
        return;
      }
      if (action === "cancel") {
        this._confirmCancelSubscriptionId = null;
      }
      this._statusMessage =
        action === "pause"
          ? "Subscription paused."
          : action === "resume"
            ? "Subscription resumed."
            : "Subscription scheduled to cancel at end of billing period.";
      await this._loadSubscriptions();
    } catch {
      this._statusMessage = "";
      this._errorMessage = `Network error trying to ${action} subscription.`;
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
        this._errorMessage = "Billing portal is not available for this payment provider.";
        return;
      }
      const data = (await res.json().catch(() => ({}))) as { url?: string; portalUrl?: string };
      const safePortalUrl = getSafeTrackingUrl(data.url ?? data.portalUrl);
      if (!safePortalUrl) {
        this._errorMessage = "Billing portal link is unavailable.";
        return;
      }
      window.location.assign(safePortalUrl);
    } catch {
      this._errorMessage = "Network error opening billing portal.";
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
        this._errorMessage = errData.error ?? errData.message ?? "Unable to update profile.";
        return;
      }
      this._profile = (await res.json()) as PortalProfile;
      this._statusMessage = "Profile updated.";
    } catch {
      this._errorMessage = "Network error updating profile.";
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
          errData.error ?? errData.message ?? (isEdit ? "Unable to update address." : "Unable to save address.");
        return;
      }
      this._showAddAddress = false;
      this._resetAddressForm();
      this._statusMessage = isEdit ? "Address updated." : "Address saved.";
      await this._loadAddresses();
    } catch {
      this._statusMessage = "";
      this._errorMessage = isEdit ? "Network error updating address." : "Network error saving address.";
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
        this._errorMessage = "Unable to delete address.";
        return;
      }
      this._statusMessage = "Address deleted.";
      await this._loadAddresses();
    } catch {
      this._statusMessage = "";
      this._errorMessage = "Network error deleting address.";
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
        this._errorMessage = "Unable to set default address.";
        return;
      }
      this._statusMessage = "Default address updated.";
      await this._loadAddresses();
    } catch {
      this._statusMessage = "";
      this._errorMessage = "Network error updating default address.";
    } finally {
      this._busyAction = null;
    }
  }

  override render() {
    if (this._loading) {
      return html`<div class="portal"><p class="muted">Loading your account...</p></div>`;
    }

    if (this._unauthenticated) {
      return html`
        <div class="portal auth-card">
          <h2>Sign in to view your account</h2>
          <p class="muted">Track orders, manage saved addresses, view gift card balances, and access downloads.</p>
          <a class="btn primary" href=${this.loginUrl}>Sign In</a>
        </div>
      `;
    }

    return html`
      <div class="portal">
        <header class="portal-header">
          <div>
            <h2>My Account</h2>
            ${this._profile ? html`<p class="muted">${this._profile.email}</p>` : nothing}
          </div>
          <nav class="tabs" aria-label="Account sections">
            ${(
              [
                ["orders", "Orders"],
                ["subscriptions", "Subscriptions"],
                ["addresses", "Addresses"],
                ["profile", "Profile"],
                ["gift-cards", "Gift Cards"],
                ["downloads", "Downloads"],
                ["payment-methods", "Saved Cards"],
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
          <button type="button" class="btn" @click=${() => (this._selectedOrder = null)}>← Back to Orders</button>
          <h3>Order ${o.invoiceNumber}</h3>
          <p class="muted">${new Date(o.dateCreated).toLocaleDateString()} • ${o.paymentStatus} • ${o.fulfillmentStatus}</p>
          <ul class="list">
            ${o.lineItems.map(
              (li) => html`<li><span>${li.quantity} × ${li.name}</span><strong>${li.formattedTotal ?? li.formattedLineTotal ?? ""}</strong></li>`,
            )}
          </ul>
          ${o.shipments.length > 0
            ? html`
                <h4>Shipments</h4>
                <ul class="list">
                  ${o.shipments.map(
                    (s) => {
                      const shipped = s.dateShipped ?? s.shippedDate;
                      const safeTrackingUrl = getSafeTrackingUrl(s.trackingUrl);
                      return html`
                        <li>
                          <span>${s.carrier || "Carrier"} — ${s.status}${shipped ? ` (${new Date(shipped).toLocaleDateString()})` : ""}</span>
                          ${safeTrackingUrl
                            ? html`<a href=${safeTrackingUrl} target="_blank" rel="noopener noreferrer">${s.trackingNumber || "Track"}</a>`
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
              Reorder Items
            </button>
            <a class="btn" href=${this._resolveCheckoutUrl()}>Go to Checkout</a>
          </div>
        </div>
      `;
    }

    if (this._orders.length === 0) {
      return html`<p class="muted">You haven't placed any orders yet.</p>`;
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
                <p class="muted">${new Date(o.dateCreated).toLocaleDateString()} • ${o.itemCount} item(s) • ${o.paymentStatus}</p>
                <div class="actions">
                  <button type="button" class="btn" @click=${() => void this._loadOrderDetail(orderId)}>View Details</button>
                  <button
                    type="button"
                    class="btn primary"
                    ?disabled=${isBusy}
                    @click=${() => void this._handleReorder(orderId)}
                  >
                    Reorder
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
            ${this._showAddAddress ? "Cancel" : "+ Add Address"}
          </button>
        </div>

        ${this._showAddAddress
          ? html`
              <form class="form" @submit=${(e: Event) => void this._saveAddress(e)}>
                <input placeholder="Label (Home, Office)" .value=${this._addrLabel} @input=${(e: Event) => (this._addrLabel = (e.target as HTMLInputElement).value)} />
                <input required placeholder="Full Name" .value=${this._addrName} @input=${(e: Event) => (this._addrName = (e.target as HTMLInputElement).value)} />
                <input required placeholder="Address Line 1" .value=${this._addrLine1} @input=${(e: Event) => (this._addrLine1 = (e.target as HTMLInputElement).value)} />
                <input required placeholder="City" .value=${this._addrCity} @input=${(e: Event) => (this._addrCity = (e.target as HTMLInputElement).value)} />
                <input required placeholder="Postal Code" .value=${this._addrPostal} @input=${(e: Event) => (this._addrPostal = (e.target as HTMLInputElement).value)} />
                <input required placeholder="Country Name (e.g. United States)" .value=${this._addrCountryName} @input=${(e: Event) => (this._addrCountryName = (e.target as HTMLInputElement).value)} />
                <input required placeholder="Country Code (US, GB)" .value=${this._addrCountry} @input=${(e: Event) => (this._addrCountry = (e.target as HTMLInputElement).value)} />
                <label><input type="checkbox" .checked=${this._addrDefault} @change=${(e: Event) => (this._addrDefault = (e.target as HTMLInputElement).checked)} /> Set as default</label>
                <button type="submit" class="btn primary" ?disabled=${isBusy}>${this._editingAddressId ? "Update Address" : "Save Address"}</button>
              </form>
            `
          : nothing}

        ${this._addresses.length === 0
          ? html`<p class="muted">No saved addresses yet.</p>`
          : html`
              <div class="cards">
                ${this._addresses.map(
                  (a) => html`
                    <article class="card">
                      <div class="card-row">
                        <strong>${a.label || a.name || "Saved Address"}</strong>
                        ${a.isDefault ? html`<span class="badge">Default</span>` : nothing}
                      </div>
                      <p class="muted">${[a.addressOne, a.townCity, a.postalCode, a.country || a.countryCode].filter(Boolean).join(", ")}</p>
                      <div class="actions">
                        <button type="button" class="btn" ?disabled=${isBusy} @click=${() => this._startEditAddress(a)}>Edit</button>
                        ${!a.isDefault
                          ? html`<button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._setDefaultAddress(a.id)}>Make Default</button>`
                          : nothing}
                        <button type="button" class="btn danger" ?disabled=${isBusy} @click=${() => void this._deleteAddress(a.id)}>Delete</button>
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
        <label>First Name <input .value=${this._firstName} @input=${(e: Event) => (this._firstName = (e.target as HTMLInputElement).value)} /></label>
        <label>Last Name <input .value=${this._lastName} @input=${(e: Event) => (this._lastName = (e.target as HTMLInputElement).value)} /></label>
        <label><input type="checkbox" .checked=${this._acceptsMarketing} @change=${(e: Event) => (this._acceptsMarketing = (e.target as HTMLInputElement).checked)} /> Receive promotional emails</label>
        <button type="submit" class="btn primary" ?disabled=${isBusy}>Save Profile</button>
      </form>
    `;
  }

  private _renderGiftCards() {
    if (this._giftCards.length === 0) {
      return html`<p class="muted">You do not have any gift cards associated with your account.</p>`;
    }
    return html`
      <div class="cards">
        ${this._giftCards.map(
          (gc) => html`
            <article class="card">
              <div class="card-row">
                <code>${gc.maskedCode}</code>
                <strong>${gc.formattedBalance ?? gc.formattedCurrentBalance ?? formatMoney(gc.currentBalance, gc.currencyCode)}</strong>
              </div>
              <p class="muted">Status: ${gc.status} ${gc.expirationDate ? `• Expires ${new Date(gc.expirationDate).toLocaleDateString()}` : ""}</p>
            </article>
          `,
        )}
      </div>
    `;
  }

  private _renderDownloads() {
    if (this._downloads.length === 0) {
      return html`<p class="muted">No digital downloads available.</p>`;
    }
    return html`
      <ul class="list">
        ${this._downloads.map(
          (d) => html`
            <li>
              <span>${d.fileName}</span>
              ${d.isExpired || d.isDownloadLimitReached
                ? html`<span class="muted">Unavailable</span>`
                : html`<a class="btn" href=${d.downloadUrl}>Download</a>`}
            </li>
          `,
        )}
      </ul>
    `;
  }

  private _renderPaymentMethods() {
    if (this._paymentMethods.length === 0) {
      return html`<p class="muted">No saved payment methods on file.</p>`;
    }
    return html`
      <ul class="list">
        ${this._paymentMethods.map(
          (m) => html`
            <li>
              <span>${m.displayLabel} ${m.expiryFormatted ? `(exp ${m.expiryFormatted})` : ""}</span>
              ${m.isDefault ? html`<span class="badge">Default</span>` : nothing}
            </li>
          `,
        )}
      </ul>
    `;
  }

  private _renderSubscriptions() {
    if (this._subscriptions.length === 0) {
      return html`<p class="muted">You do not have any active subscriptions.</p>`;
    }
    const isBusy = Boolean(this._busyAction);
    return html`
      <div class="cards">
        ${this._subscriptions.map(
          (sub) => {
            const statusName = normalizeSubscriptionStatus(sub.status);
            const isConfirmingCancel = this._confirmCancelSubscriptionId === sub.id;
            return html`
              <article class="card">
                <div class="card-row">
                  <strong>${sub.planName}</strong>
                  <strong>${formatMoney(sub.amount, sub.currencyCode)}</strong>
                </div>
                <p class="muted">
                  Status: ${sub.statusLabel || statusName} • Qty ${sub.quantity}
                  ${sub.nextBillingDate ? ` • Next billing ${new Date(sub.nextBillingDate).toLocaleDateString()}` : ""}
                  ${sub.cancelAtPeriodEnd ? " • Cancels at period end" : ""}
                </p>
                <div class="actions">
                  ${statusName === "Active"
                    ? html`<button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "pause")}>Pause</button>`
                    : nothing}
                  ${statusName === "Paused"
                    ? html`<button type="button" class="btn primary" ?disabled=${isBusy} @click=${() => void this._subscriptionAction(sub.id, "resume")}>Resume</button>`
                    : nothing}
                  ${statusName !== "Cancelled" && statusName !== "Ended"
                    ? html`
                        <button type="button" class="btn" ?disabled=${isBusy} @click=${() => void this._openBillingPortal(sub.id)}>Manage Billing</button>
                        ${isConfirmingCancel
                          ? html`
                              <span class="confirm-prompt" role="alert">Cancel at end of billing period?</span>
                              <button
                                type="button"
                                class="btn danger"
                                ?disabled=${isBusy}
                                @click=${() => void this._subscriptionAction(sub.id, "cancel")}
                              >
                                Confirm cancel
                              </button>
                              <button
                                type="button"
                                class="btn"
                                ?disabled=${isBusy}
                                @click=${() => (this._confirmCancelSubscriptionId = null)}
                              >
                                Keep subscription
                              </button>
                            `
                          : html`
                              <button
                                type="button"
                                class="btn danger"
                                ?disabled=${isBusy}
                                @click=${() => (this._confirmCancelSubscriptionId = sub.id)}
                              >
                                Cancel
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
