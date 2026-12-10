import { LitElement, html, css, nothing } from "lit";
import { customElement, property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildStorefrontHeaders,
  dispatchMerchelloEvent,
  getMonogram,
  resolveBasketUrl,
  resolveCheckoutUrl,
  resolveSafeImageUrl,
  resolveStoreKey,
} from "./widget-utils.js";

export interface MiniCartSelectedOption {
  optionName?: string;
  valueName?: string;
}

export interface MiniCartItem {
  id: string;
  name: string;
  productRootName?: string | null;
  sku?: string | null;
  quantity: number;
  lineItemType?: string | null;
  selectedOptions?: MiniCartSelectedOption[];
  customProperties?: Record<string, string> | null;
  formattedDisplayLineTotal?: string | null;
  formattedDisplayLineTotalWithAddons?: string | null;
  formattedLineTotal?: string | null;
  imageUrl?: string | null;
}

export interface MiniCartBasket {
  items: MiniCartItem[];
  itemCount: number;
  subTotal?: number;
  displaySubTotal?: number;
  taxInclusiveDisplaySubTotal?: number;
  displayDiscount?: number;
  displayCurrencyCode?: string | null;
  displayCurrencySymbol?: string | null;
  displayPricesIncTax?: boolean;
  formattedDisplaySubTotal?: string | null;
  formattedTaxInclusiveDisplaySubTotal?: string | null;
  formattedDisplayDiscount?: string | null;
  formattedSubTotal?: string | null;
  formattedDisplayTotal?: string | null;
  formattedTotal?: string | null;
  isEmpty: boolean;
}

function isDisplayableCartItem(item: MiniCartItem): boolean {
  if (!item.lineItemType) return true;
  const type = item.lineItemType.toLowerCase();
  return type === "product" || type === "custom" || type === "giftcard";
}

@customElement("merchello-mini-cart")
export class MerchelloMiniCartElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "checkout-url" })
  public checkoutUrl = "";

  @property({ type: String, attribute: "basket-url" })
  public basketUrl = "";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: Boolean, attribute: "show-trigger", converter: booleanAttrConverter })
  public showTrigger = true;

  @property({ type: String, attribute: "trigger-label" })
  public triggerLabel = "Cart";

  @property({ type: Boolean, attribute: "open-on-add", converter: booleanAttrConverter })
  public openOnAdd = false;

  @property({ type: Boolean, attribute: "show-promo-code", converter: booleanAttrConverter })
  public showPromoCode = true;

  @property({ type: Number, attribute: "free-shipping-threshold" })
  public freeShippingThreshold = 0;

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @state() private _open = false;
  @state() private _loading = false;
  @state() private _busyItemId: string | null = null;
  @state() private _basket: MiniCartBasket = { items: [], itemCount: 0, isEmpty: true };
  @state() private _discountCode = "";
  @state() private _message = "";

  private readonly _onExternalCartUpdated = (e: Event): void => {
    const customEvent = e as CustomEvent<{ source?: string; openCart?: boolean }>;
    if (customEvent.detail?.source === "mini-cart") {
      return;
    }
    if (customEvent.detail?.openCart || this.openOnAdd) {
      this._open = true;
    }
    void this.refresh();
  };

  private readonly _onOpenCart = (): void => {
    this.open();
  };

  private readonly _onLocaleChanged = (): void => {
    void this.refresh();
  };

  private readonly _onKeyDown = (e: KeyboardEvent): void => {
    if (e.key === "Escape" && this._open) {
      this.close();
    }
  };

  private _buildHeaders(extra?: Record<string, string>): Record<string, string> | undefined {
    return buildStorefrontHeaders(resolveStoreKey(this.storeKey), extra);
  }

  private _checkoutApiUrl(path: string): string {
    const base = this.apiBase.replace(/\/+$/, "");
    if (/\/storefront$/i.test(base)) {
      return `${base.replace(/\/storefront$/i, "/checkout")}${path}`;
    }
    return `/api/merchello/checkout${path}`;
  }

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_EVENTS.CART_UPDATED, this._onExternalCartUpdated);
    window.addEventListener(MERCHELLO_EVENTS.OPEN_CART, this._onOpenCart);
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.addEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    window.addEventListener("keydown", this._onKeyDown);
    void this.refresh();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener(MERCHELLO_EVENTS.CART_UPDATED, this._onExternalCartUpdated);
    window.removeEventListener(MERCHELLO_EVENTS.OPEN_CART, this._onOpenCart);
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onLocaleChanged);
    window.removeEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onLocaleChanged);
    window.removeEventListener("keydown", this._onKeyDown);
  }

  public open(): void {
    this._open = true;
    void this.refresh();
  }

  public close(): void {
    this._open = false;
  }

  public toggle(): void {
    if (this._open) {
      this.close();
    } else {
      this.open();
    }
  }

  public async refresh(): Promise<void> {
    this._loading = true;
    try {
      const headers = this._buildHeaders();
      const res = await fetch(`${this.apiBase.replace(/\/+$/, "")}/basket`, {
        credentials: this.credentials,
        ...(headers ? { headers } : {}),
      });
      if (res.ok) {
        const data = (await res.json()) as {
          items?: MiniCartItem[];
          lineItems?: MiniCartItem[];
          itemCount?: number;
          subTotal?: number;
          displaySubTotal?: number;
          taxInclusiveDisplaySubTotal?: number;
          displayDiscount?: number;
          displayCurrencyCode?: string;
          displayCurrencySymbol?: string;
          currencySymbol?: string;
          displayPricesIncTax?: boolean;
          formattedDisplaySubTotal?: string;
          formattedTaxInclusiveDisplaySubTotal?: string;
          formattedDisplayDiscount?: string;
          formattedSubTotal?: string;
          formattedDisplayTotal?: string;
          formattedTotal?: string;
          isEmpty?: boolean;
        };
        const rawItems = data.items ?? data.lineItems ?? [];
        const items = rawItems.filter(isDisplayableCartItem);
        const itemCount = data.itemCount ?? items.reduce((sum, i) => sum + (i.quantity || 0), 0);
        this._basket = {
          items,
          itemCount,
          subTotal: data.subTotal,
          displaySubTotal: data.displaySubTotal,
          taxInclusiveDisplaySubTotal: data.taxInclusiveDisplaySubTotal,
          displayDiscount: data.displayDiscount,
          displayCurrencyCode: data.displayCurrencyCode,
          displayCurrencySymbol: data.displayCurrencySymbol ?? data.currencySymbol,
          displayPricesIncTax: data.displayPricesIncTax,
          formattedDisplaySubTotal: data.formattedDisplaySubTotal ?? data.formattedSubTotal,
          formattedTaxInclusiveDisplaySubTotal: data.formattedTaxInclusiveDisplaySubTotal,
          formattedDisplayDiscount: data.formattedDisplayDiscount,
          formattedDisplayTotal: data.formattedDisplayTotal ?? data.formattedTotal,
          isEmpty: data.isEmpty ?? items.length === 0,
        };
      }
    } catch {
      // Silent network failure in mini-cart widget
    } finally {
      this._loading = false;
    }
  }

  private async _updateQty(lineItemId: string, quantity: number): Promise<void> {
    if (quantity <= 0) {
      await this._removeItem(lineItemId);
      return;
    }
    this._message = "";
    this._busyItemId = lineItemId;
    try {
      const res = await fetch(`${this.apiBase.replace(/\/+$/, "")}/basket/update`, {
        method: "POST",
        credentials: this.credentials,
        headers: this._buildHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({ lineItemId, quantity }),
      });
      if (!res.ok) {
        const data = (await res.json().catch(() => ({}))) as { message?: string; errorMessage?: string };
        this._message = data.errorMessage || data.message || "Unable to update quantity.";
        return;
      }
      await this.refresh();
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "mini-cart",
        itemCount: this._basket.itemCount,
        formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
      });
    } catch {
      this._message = "Unable to update quantity right now.";
    } finally {
      this._busyItemId = null;
    }
  }

  private async _removeItem(lineItemId: string): Promise<void> {
    this._message = "";
    this._busyItemId = lineItemId;
    try {
      const headers = this._buildHeaders();
      const res = await fetch(`${this.apiBase.replace(/\/+$/, "")}/basket/${encodeURIComponent(lineItemId)}`, {
        method: "DELETE",
        credentials: this.credentials,
        ...(headers ? { headers } : {}),
      });
      if (!res.ok) {
        const data = (await res.json().catch(() => ({}))) as { message?: string; errorMessage?: string };
        this._message = data.errorMessage || data.message || "Unable to remove item.";
        return;
      }
      await this.refresh();
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "mini-cart",
        itemCount: this._basket.itemCount,
        formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
      });
    } catch {
      this._message = "Unable to remove item right now.";
    } finally {
      this._busyItemId = null;
    }
  }

  private async _applyDiscount(e: Event): Promise<void> {
    e.preventDefault();
    const code = this._discountCode.trim();
    if (!code) return;
    this._message = "";
    try {
      const res = await fetch(this._checkoutApiUrl("/discount/apply"), {
        method: "POST",
        credentials: this.credentials,
        headers: this._buildHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({ code }),
      });
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        message?: string;
        errorMessage?: string;
      };
      this._message = data.success
        ? `Applied ${code.toUpperCase()}`
        : data.errorMessage || data.message || "Invalid code";
      if (data.success) {
        this._discountCode = "";
        await this.refresh();
        dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
          source: "mini-cart",
          itemCount: this._basket.itemCount,
          formattedDisplayTotal: this._basket.formattedDisplayTotal || this._basket.formattedTotal || "",
        });
      }
    } catch {
      this._message = "Unable to apply discount code right now.";
    }
  }

  private _renderFreeShippingProgress() {
    if (!this.freeShippingThreshold || this.freeShippingThreshold <= 0 || this._basket.isEmpty) {
      return nothing;
    }

    const currentAmount = this._basket.displayPricesIncTax && this._basket.taxInclusiveDisplaySubTotal != null
      ? this._basket.taxInclusiveDisplaySubTotal
      : (this._basket.displaySubTotal ?? this._basket.subTotal ?? 0);
    const remaining = Math.max(0, this.freeShippingThreshold - currentAmount);
    const percent = Math.min(100, Math.max(0, Math.round((currentAmount / this.freeShippingThreshold) * 100)));
    const symbol = this._basket.displayCurrencySymbol || "";
    const formattedRemaining = `${symbol}${remaining.toLocaleString(undefined, {
      minimumFractionDigits: 2,
      maximumFractionDigits: 2,
    })}`;

    return html`
      <div class="shipping-progress" part="shipping-progress">
        <div class="shipping-progress-text">
          ${remaining <= 0
            ? html`<strong>Unlocked!</strong> You qualify for free shipping.`
            : html`Add <strong>${formattedRemaining}</strong> more for free shipping.`}
        </div>
        <div
          class="shipping-progress-track"
          role="progressbar"
          aria-valuemin="0"
          aria-valuemax="100"
          aria-valuenow=${percent}
          aria-label="Free shipping progress"
        >
          <div class="shipping-progress-bar" style="width: ${percent}%"></div>
        </div>
      </div>
    `;
  }

  override render() {
    const checkoutHref = resolveCheckoutUrl(this.checkoutUrl);
    const basketHref = resolveBasketUrl(this.basketUrl);
    const displaySubTotal = this._basket.displayPricesIncTax && this._basket.formattedTaxInclusiveDisplaySubTotal
      ? this._basket.formattedTaxInclusiveDisplaySubTotal
      : (this._basket.formattedDisplaySubTotal || this._basket.formattedSubTotal);

    return html`
      ${this.showTrigger
        ? html`
            <button
              type="button"
              class="trigger"
              part="trigger"
              aria-label="Open shopping cart (${this._basket.itemCount} items)"
              aria-expanded=${this._open ? "true" : "false"}
              @click=${() => this.toggle()}
            >
              <svg class="trigger-icon" width="18" height="18" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.9" aria-hidden="true">
                <path stroke-linecap="round" stroke-linejoin="round" d="M6 7h12l1 13H5L6 7Z" />
                <path stroke-linecap="round" stroke-linejoin="round" d="M9 7a3 3 0 0 1 6 0" />
              </svg>
              <span class="trigger-label">${this.triggerLabel}</span>
              <span class="trigger-badge ${this._basket.itemCount === 0 ? "is-zero" : ""}" part="badge">
                (${this._basket.itemCount})
              </span>
            </button>
          `
        : nothing}

      ${this._open
        ? html`
            <div class="backdrop" part="backdrop" @click=${() => this.close()}></div>
            <aside class="drawer" part="drawer" role="dialog" aria-modal="true" aria-label="Shopping cart">
              <header class="drawer-header" part="header">
                <h3>Your Cart (${this._basket.itemCount})</h3>
                <button type="button" class="close-btn" part="close-button" aria-label="Close cart" @click=${() => this.close()}>×</button>
              </header>

              ${this._renderFreeShippingProgress()}

              <div class="drawer-body" part="body">
                ${this._loading && this._basket.items.length === 0
                  ? html`<p class="muted">Loading cart...</p>`
                  : this._basket.isEmpty
                    ? html`<p class="muted empty-state">Your cart is empty.</p>`
                    : html`
                        <ul class="items" part="items">
                          ${this._basket.items.map((item) => {
                            const safeImg = resolveSafeImageUrl(item.imageUrl);
                            const title = item.productRootName || item.name;
                            const lineTotal =
                              item.formattedDisplayLineTotalWithAddons ||
                              item.formattedDisplayLineTotal ||
                              item.formattedLineTotal ||
                              "";
                            const isBusy = this._busyItemId === item.id;
                            return html`
                              <li class="item" part="item">
                                <div class="item-row">
                                  <div class="item-thumb">
                                    ${safeImg
                                      ? html`<img src=${safeImg} alt=${title} loading="lazy" />`
                                      : html`<span class="item-monogram" aria-hidden="true">${getMonogram(title)}</span>`}
                                  </div>
                                  <div class="item-content">
                                    <div class="item-info">
                                      <div>
                                        <strong>${title}</strong>
                                        ${item.selectedOptions && item.selectedOptions.length > 0
                                          ? html`<div class="item-meta">${item.selectedOptions.map((o) => `${o.optionName ?? ""}: ${o.valueName ?? ""}`).join(" • ")}</div>`
                                          : nothing}
                                        ${item.customProperties && Object.keys(item.customProperties).length > 0
                                          ? html`<div class="item-meta">${Object.entries(item.customProperties).map(([k, v]) => `${k}: ${v}`).join(" • ")}</div>`
                                          : nothing}
                                      </div>
                                      <span class="item-price">${lineTotal}</span>
                                    </div>
                                    <div class="qty-row">
                                      <button type="button" ?disabled=${isBusy} aria-label="Decrease quantity" @click=${() => void this._updateQty(item.id, item.quantity - 1)}>−</button>
                                      <span>${item.quantity}</span>
                                      <button type="button" ?disabled=${isBusy} aria-label="Increase quantity" @click=${() => void this._updateQty(item.id, item.quantity + 1)}>+</button>
                                      <button type="button" class="remove" ?disabled=${isBusy} @click=${() => void this._removeItem(item.id)}>Remove</button>
                                    </div>
                                  </div>
                                </div>
                              </li>
                            `;
                          })}
                        </ul>

                        ${this.showPromoCode
                          ? html`
                              <form class="promo-row" part="promo-form" @submit=${(e: Event) => void this._applyDiscount(e)}>
                                <input
                                  placeholder="Discount code"
                                  aria-label="Discount code"
                                  .value=${this._discountCode}
                                  @input=${(e: Event) => (this._discountCode = (e.target as HTMLInputElement).value)}
                                />
                                <button type="submit">Apply</button>
                              </form>
                            `
                          : nothing}
                        ${this._message ? html`<p class="muted" role="status">${this._message}</p>` : nothing}
                      `}
              </div>

              ${!this._basket.isEmpty
                ? html`
                    <footer class="drawer-footer" part="footer">
                      ${displaySubTotal && this._basket.displayDiscount && this._basket.displayDiscount > 0
                        ? html`
                            <div class="summary-row">
                              <span>Subtotal</span>
                              <span>${displaySubTotal}</span>
                            </div>
                            <div class="summary-row discount">
                              <span>Discount</span>
                              <span>-${this._basket.formattedDisplayDiscount || ""}</span>
                            </div>
                          `
                        : nothing}
                      <div class="total-row">
                        <span>Total</span>
                        <strong>${this._basket.formattedDisplayTotal || this._basket.formattedTotal || ""}</strong>
                      </div>
                      <a class="checkout-btn" part="checkout-button" href=${checkoutHref}>Proceed to Checkout</a>
                      ${basketHref
                        ? html`<a class="basket-link" part="basket-link" href=${basketHref}>View Full Basket</a>`
                        : nothing}
                    </footer>
                  `
                : nothing}
            </aside>
          `
        : nothing}
    `;
  }

  static override readonly styles = css`
    :host {
      display: inline-block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }
    .trigger {
      display: inline-flex;
      align-items: center;
      gap: 6px;
      padding: 8px 14px;
      border-radius: var(--merchello-radius-pill, 999px);
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      cursor: pointer;
      font: inherit;
      font-size: 0.9rem;
      font-weight: 600;
      line-height: 1.2;
      transition: background-color 150ms ease, border-color 150ms ease;
    }
    .trigger:hover {
      border-color: var(--merchello-accent, #111827);
    }
    .trigger-icon { flex-shrink: 0; }
    .backdrop {
      position: fixed;
      inset: 0;
      background: rgba(0, 0, 0, 0.42);
      z-index: 9998;
    }
    .drawer {
      position: fixed;
      top: 0;
      right: 0;
      bottom: 0;
      width: min(420px, 94vw);
      background: var(--merchello-bg, #ffffff);
      color: var(--merchello-ink, #111827);
      z-index: 9999;
      display: flex;
      flex-direction: column;
      box-shadow: -8px 0 28px rgba(0, 0, 0, 0.16);
    }
    .drawer-header, .drawer-footer {
      padding: 16px 20px;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }
    .drawer-header { display: flex; justify-content: space-between; align-items: center; }
    .drawer-header h3 { margin: 0; font-size: 1.05rem; }
    .close-btn {
      border: none;
      background: transparent;
      color: inherit;
      font-size: 1.5rem;
      line-height: 1;
      padding: 4px 8px;
      cursor: pointer;
    }
    .shipping-progress {
      padding: 10px 20px;
      background: var(--merchello-surface-subtle, #f9fafb);
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
      font-size: 0.84rem;
    }
    .shipping-progress-text { margin-bottom: 6px; }
    .shipping-progress-track {
      height: 6px;
      border-radius: 999px;
      background: var(--merchello-border, #e5e7eb);
      overflow: hidden;
    }
    .shipping-progress-bar {
      height: 100%;
      background: var(--merchello-success, #0f6d43);
      transition: width 220ms ease;
    }
    .drawer-body { flex: 1; overflow-y: auto; padding: 16px 20px; }
    .drawer-footer { border-bottom: none; border-top: 1px solid var(--merchello-border, #e5e7eb); }
    .items { list-style: none; padding: 0; margin: 0; display: grid; gap: 14px; }
    .item { border-bottom: 1px solid var(--merchello-border-subtle, #f3f4f6); padding-bottom: 14px; }
    .item-row { display: flex; gap: 12px; align-items: flex-start; }
    .item-thumb {
      width: 56px;
      height: 56px;
      border-radius: 8px;
      overflow: hidden;
      background: var(--merchello-surface-subtle, #f3f4f6);
      display: flex;
      align-items: center;
      justify-content: center;
      flex-shrink: 0;
    }
    .item-thumb img { width: 100%; height: 100%; object-fit: cover; display: block; }
    .item-monogram { font-size: 0.85rem; font-weight: 700; color: var(--merchello-muted, #6b7280); }
    .item-content { flex: 1; min-width: 0; }
    .item-info { display: flex; justify-content: space-between; gap: 8px; align-items: flex-start; }
    .item-price { font-weight: 600; white-space: nowrap; }
    .item-meta { color: var(--merchello-muted, #6b7280); font-size: 0.8rem; margin-top: 2px; }
    .qty-row { display: flex; align-items: center; gap: 8px; margin-top: 8px; }
    .qty-row button {
      padding: 4px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      color: inherit;
      border-radius: 6px;
      cursor: pointer;
    }
    .qty-row button:disabled { opacity: 0.55; cursor: not-allowed; }
    .qty-row .remove { margin-left: auto; color: var(--merchello-danger, #b91c1c); border-color: #fecaca; font-size: 0.82rem; }
    .promo-row { display: flex; gap: 8px; margin-top: 16px; }
    .promo-row input {
      flex: 1;
      padding: 8px 10px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 6px;
      font: inherit;
    }
    .promo-row button {
      padding: 8px 14px;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: 6px;
      background: var(--merchello-surface-subtle, #f9fafb);
      color: inherit;
      cursor: pointer;
      font: inherit;
      font-weight: 600;
    }
    .summary-row {
      display: flex;
      justify-content: space-between;
      font-size: 0.9rem;
      color: var(--merchello-muted, #6b7280);
      margin-bottom: 6px;
    }
    .summary-row.discount { color: var(--merchello-success, #0f6d43); }
    .total-row { display: flex; justify-content: space-between; font-size: 1.05rem; margin-bottom: 12px; }
    .checkout-btn {
      display: block;
      text-align: center;
      padding: 12px;
      border-radius: var(--merchello-radius, 8px);
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      text-decoration: none;
      font-weight: 600;
    }
    .basket-link {
      display: block;
      text-align: center;
      margin-top: 8px;
      padding: 8px;
      font-size: 0.88rem;
      color: var(--merchello-ink, #111827);
      text-decoration: underline;
    }
    .muted { color: var(--merchello-muted, #6b7280); font-size: 0.9rem; }
    .empty-state { text-align: center; padding: 28px 0; }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mini-cart": MerchelloMiniCartElement;
  }
}
