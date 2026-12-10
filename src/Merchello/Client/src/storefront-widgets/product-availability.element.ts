import { LitElement, html, css, nothing } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveStoreKey,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

export interface ProductAvailabilityState {
  canShipToLocation: boolean;
  hasStock: boolean;
  availableStock: number;
  message?: string | null;
  showStockLevels: boolean;
}

@customElement("merchello-product-availability")
export class MerchelloProductAvailabilityElement extends LitElement {
  @property({ type: String, attribute: "product-id" })
  public productId = "";

  @property({ type: Number })
  public quantity = 1;

  @property({ type: Boolean, attribute: "show-stock-count", converter: booleanAttrConverter })
  public showStockCount = true;

  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _loading = false;
  @state() private _availability: ProductAvailabilityState | null = null;
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private _initialized = false;

  private readonly _onCountryChanged = (): void => {
    void this.refresh();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onCountryChanged);
    void this._loadLocalization();
    if (this.productId?.trim()) {
      void this.refresh();
    }
  }

  private async _loadLocalization(): Promise<void> {
    this._dir = resolveWidgetDirection(this.culture);
    if (!shouldFetchWidgetLocalization(this.culture)) return;
    const res = await fetchWidgetLocalization(this.apiBase, this.culture, resolveStoreKey(this.storeKey), this.credentials);
    if (res) {
      this._strings = res.strings;
      this._dir = res.direction;
    }
  }

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    return formatWidgetString(this._strings, key, fallback, ...args);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onCountryChanged);
  }

  override updated(changed: Map<string, unknown>): void {
    if (!this._initialized) {
      this._initialized = true;
      return;
    }
    if (changed.has("culture")) {
      void this._loadLocalization();
    }
    if ((changed.has("productId") || changed.has("quantity") || changed.has("storeKey")) && this.isConnected) {
      if (this.productId?.trim()) {
        void this.refresh();
      } else {
        this._availability = null;
      }
    }
  }

  public async refresh(): Promise<void> {
    const id = this.productId?.trim();
    if (!id) return;

    this._loading = true;
    const qty = Math.max(1, Math.floor(this.quantity || 1));
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/products/${encodeURIComponent(id)}/availability?quantity=${qty}`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials),
      );
      if (!res.ok) {
        this._availability = null;
        return;
      }
      this._availability = (await res.json()) as ProductAvailabilityState;
    } catch {
      this._availability = null;
    } finally {
      this._loading = false;
    }
  }

  override render() {
    if (this._loading && !this._availability) {
      return html`<span class="badge loading" part="badge" dir=${this._dir}>${this._t("widget.checkingAvailability", "Checking availability...")}</span>`;
    }

    const avail = this._availability;
    if (!avail) {
      return nothing;
    }

    const isAvailable = avail.canShipToLocation && avail.hasStock;
    const isLow = isAvailable && avail.showStockLevels && avail.availableStock > 0 && avail.availableStock <= 5;
    const statusClass = !isAvailable ? "unavailable" : isLow ? "low" : "available";

    let text: string;
    if (!avail.canShipToLocation) {
      text = avail.message || this._t("widget.doesNotShipToCountry", "Does not ship to your selected country");
    } else if (!avail.hasStock) {
      text = avail.message || this._t("widget.outOfStock", "Out of stock");
    } else if (this.showStockCount && avail.showStockLevels && avail.availableStock > 0) {
      text = isLow
        ? this._t("widget.onlyLeftInStock", "Only {0} left in stock", avail.availableStock)
        : this._t("widget.inStockCount", "{0} in stock", avail.availableStock);
    } else {
      text = avail.message || this._t("widget.inStockReadyToShip", "In stock & ready to ship");
    }

    return html`
      <span class="badge ${statusClass}" part="badge" dir=${this._dir} role="status">
        <span class="dot" part="dot" aria-hidden="true"></span>
        <span part="text">${text}</span>
      </span>
    `;
  }

  static override readonly styles = css`
    :host {
      display: inline-block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
    }
    .badge {
      display: inline-flex;
      align-items: center;
      gap: 7px;
      padding: 5px 11px;
      border-radius: var(--merchello-radius-pill, 999px);
      font-size: 0.82rem;
      font-weight: 600;
      border: 1px solid transparent;
    }
    .dot { width: 8px; height: 8px; border-radius: 50%; flex-shrink: 0; }
    .available { background: #ecfdf5; color: #065f46; border-color: #a7f3d0; }
    .available .dot { background: #0f6d43; }
    .low { background: #fef3c7; color: #8a4b08; border-color: #fcd34d; }
    .low .dot { background: #d97706; }
    .unavailable { background: #fef2f2; color: #991b1b; border-color: #fecaca; }
    .unavailable .dot { background: #b91c1c; }
    .loading { background: #f3f4f6; color: #4b5563; border-color: #e5e7eb; }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-availability": MerchelloProductAvailabilityElement;
  }
}
