import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { customElement, property, state } from "lit/decorators.js";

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
  selectedOptions?: MiniCartSelectedOption[];
  customProperties?: Record<string, string> | null;
  formattedDisplayLineTotal?: string | null;
  formattedLineTotal?: string | null;
  imageUrl?: string | null;
}

export interface MiniCartBasket {
  items: MiniCartItem[];
  itemCount: number;
  formattedDisplaySubTotal?: string | null;
  formattedSubTotal?: string | null;
  formattedDisplayTotal?: string | null;
  formattedTotal?: string | null;
  isEmpty: boolean;
}

@customElement("merchello-mini-cart")
export class MerchelloMiniCartElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "checkout-url" })
  public checkoutUrl = "";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: Boolean, attribute: "show-trigger" })
  public showTrigger = true;

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _open = false;
  @state() private _loading = false;
  @state() private _basket: MiniCartBasket = { items: [], itemCount: 0, isEmpty: true };
  @state() private _discountCode = "";
  @state() private _message = "";
  @state() private _strings: Record<string, string> = {};

  private _loadedLocalizationCulture: string | null = null;
  private _localizationPromise: Promise<void> | null = null;

  private readonly _onExternalCartUpdated = (e: Event): void => {
    const customEvent = e as CustomEvent<{ source?: string }>;
    if (customEvent.detail?.source === "mini-cart") {
      return;
    }
    void this.refresh();
  };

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

  private _buildHeaders(extra?: Record<string, string>): Record<string, string> | undefined {
    const storeKey = this._resolveStoreKey();
    if (!storeKey && !extra) return undefined;
    const headers: Record<string, string> = { ...(extra ?? {}) };
    if (storeKey) {
      headers["X-Merchello-Store"] = storeKey;
    }
    return headers;
  }

  private _checkoutApiUrl(path: string): string {
    const base = this.apiBase.replace(/\/+$/, "");
    if (/\/storefront$/i.test(base)) {
      return `${base.replace(/\/storefront$/i, "/checkout")}${path}`;
    }
    return `/api/merchello/checkout${path}`;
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

  private _t(key: string, fallback: string, ...args: Array<string | number>): string {
    const raw = this._strings[key];
    let result = typeof raw === "string" && raw.trim().length > 0 ? raw : fallback;
    for (let i = 0; i < args.length; i++) {
      result = result.split(`{${i}}`).join(String(args[i]));
    }
    return result;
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
    const base = this.apiBase.replace(/\/+$/, "");
    const query = targetCulture ? `?culture=${encodeURIComponent(targetCulture)}` : "";
    const url = `${base}/localization${query}`;
    const headers = this._buildHeaders();

    const loadTask = (async () => {
      try {
        const res = await fetch(url, {
          credentials: this.credentials,
          ...(headers ? { headers } : {}),
        });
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

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener("merchello:cart-updated", this._onExternalCartUpdated);
    void this.refresh();
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("culture")) {
      void this._ensureLocalizationLoaded();
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    window.removeEventListener("merchello:cart-updated", this._onExternalCartUpdated);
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
      const [, res] = await Promise.all([
        this._ensureLocalizationLoaded(),
        fetch(`${this.apiBase.replace(/\/+$/, "")}/basket`, {
          credentials: this.credentials,
          ...(headers ? { headers } : {}),
        }),
      ]);
      if (res.ok) {
        const data = (await res.json()) as {
          items?: MiniCartItem[];
          lineItems?: MiniCartItem[];
          itemCount?: number;
          formattedDisplaySubTotal?: string;
          formattedSubTotal?: string;
          formattedDisplayTotal?: string;
          formattedTotal?: string;
          isEmpty?: boolean;
        };
        const items = data.items ?? data.lineItems ?? [];
        const itemCount = data.itemCount ?? items.reduce((sum, i) => sum + (i.quantity || 0), 0);
        this._basket = {
          items,
          itemCount,
          formattedDisplaySubTotal: data.formattedDisplaySubTotal ?? data.formattedSubTotal,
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
    try {
      const res = await fetch(`${this.apiBase.replace(/\/+$/, "")}/basket/update`, {
        method: "POST",
        credentials: this.credentials,
        headers: this._buildHeaders({ "Content-Type": "application/json" }),
        body: JSON.stringify({ lineItemId, quantity }),
      });
      if (!res.ok) {
        const data = (await res.json().catch(() => ({}))) as { message?: string; errorMessage?: string };
        this._message = data.errorMessage || data.message || this._t("cart.updateQuantityError", "Unable to update quantity.");
        return;
      }
      await this.refresh();
      window.dispatchEvent(new CustomEvent("merchello:cart-updated", { detail: { source: "mini-cart" } }));
    } catch {
      this._message = this._t("cart.updateQuantityNetworkError", "Unable to update quantity right now.");
    }
  }

  private async _removeItem(lineItemId: string): Promise<void> {
    this._message = "";
    try {
      const headers = this._buildHeaders();
      const res = await fetch(`${this.apiBase.replace(/\/+$/, "")}/basket/${encodeURIComponent(lineItemId)}`, {
        method: "DELETE",
        credentials: this.credentials,
        ...(headers ? { headers } : {}),
      });
      if (!res.ok) {
        const data = (await res.json().catch(() => ({}))) as { message?: string; errorMessage?: string };
        this._message = data.errorMessage || data.message || this._t("cart.removeItemError", "Unable to remove item.");
        return;
      }
      await this.refresh();
      window.dispatchEvent(new CustomEvent("merchello:cart-updated", { detail: { source: "mini-cart" } }));
    } catch {
      this._message = this._t("cart.removeItemNetworkError", "Unable to remove item right now.");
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
        ? this._t("cart.discountApplied", "Applied {0}", code.toUpperCase())
        : data.errorMessage || data.message || this._t("cart.invalidCode", "Invalid code");
      if (data.success) {
        this._discountCode = "";
        await this.refresh();
        window.dispatchEvent(new CustomEvent("merchello:cart-updated", { detail: { source: "mini-cart" } }));
      }
    } catch {
      this._message = this._t("cart.applyDiscountNetworkError", "Unable to apply discount code right now.");
    }
  }

  override render() {
    return html`
      ${this.showTrigger
        ? html`
            <button
              type="button"
              class="trigger"
              aria-label=${this._t("cart.openAriaLabel", "Open shopping cart")}
              @click=${() => this.toggle()}
            >
              ${this._t("cart.trigger", "Cart ({0})", this._basket.itemCount)}
            </button>
          `
        : nothing}

      ${this._open
        ? html`
            <div class="backdrop" @click=${() => this.close()}></div>
            <aside class="drawer" role="dialog" aria-label=${this._t("cart.drawerAriaLabel", "Shopping cart")}>
              <header class="drawer-header">
                <h3>${this._t("cart.title", "Your Cart")} (${this._basket.itemCount})</h3>
                <button type="button" class="close-btn" aria-label=${this._t("cart.closeAriaLabel", "Close cart")} @click=${() => this.close()}>×</button>
              </header>

              <div class="drawer-body">
                ${this._loading && this._basket.items.length === 0
                  ? html`<p class="muted">${this._t("cart.loading", "Loading cart...")}</p>`
                  : this._basket.isEmpty
                    ? html`<p class="muted">${this._t("cart.empty", "Your cart is empty.")}</p>`
                    : html`
                        <ul class="items">
                          ${this._basket.items.map(
                            (item) => html`
                              <li class="item">
                                <div class="item-info">
                                  <div>
                                    <strong>${item.productRootName || item.name}</strong>
                                    ${item.selectedOptions && item.selectedOptions.length > 0
                                      ? html`<div class="item-meta">${item.selectedOptions.map((o) => `${o.optionName ?? ""}: ${o.valueName ?? ""}`).join(" • ")}</div>`
                                      : nothing}
                                    ${item.customProperties && Object.keys(item.customProperties).length > 0
                                      ? html`<div class="item-meta">${Object.entries(item.customProperties).map(([k, v]) => `${k}: ${v}`).join(" • ")}</div>`
                                      : nothing}
                                  </div>
                                  <span>${item.formattedDisplayLineTotal || item.formattedLineTotal || ""}</span>
                                </div>
                                <div class="qty-row">
                                  <button type="button" aria-label=${this._t("cart.decreaseQuantity", "Decrease quantity")} @click=${() => void this._updateQty(item.id, item.quantity - 1)}>−</button>
                                  <span>${item.quantity}</span>
                                  <button type="button" aria-label=${this._t("cart.increaseQuantity", "Increase quantity")} @click=${() => void this._updateQty(item.id, item.quantity + 1)}>+</button>
                                  <button type="button" class="remove" @click=${() => void this._removeItem(item.id)}>${this._t("cart.remove", "Remove")}</button>
                                </div>
                              </li>
                            `,
                          )}
                        </ul>

                        <form class="promo-row" @submit=${(e: Event) => void this._applyDiscount(e)}>
                          <input
                            placeholder=${this._t("cart.discountCodePlaceholder", "Discount code")}
                            .value=${this._discountCode}
                            @input=${(e: Event) => (this._discountCode = (e.target as HTMLInputElement).value)}
                          />
                          <button type="submit">${this._t("cart.apply", "Apply")}</button>
                        </form>
                        ${this._message ? html`<p class="muted">${this._message}</p>` : nothing}
                      `}
              </div>

              ${!this._basket.isEmpty
                ? html`
                    <footer class="drawer-footer">
                      <div class="total-row">
                        <span>${this._t("cart.total", "Total")}</span>
                        <strong>${this._basket.formattedDisplayTotal || this._basket.formattedTotal || ""}</strong>
                      </div>
                      <a class="checkout-btn" href=${this._resolveCheckoutUrl()}>${this._t("cart.checkout", "Proceed to Checkout")}</a>
                    </footer>
                  `
                : nothing}
            </aside>
          `
        : nothing}
    `;
  }

  static override readonly styles = css`
    :host { font-family: var(--merchello-font, system-ui, -apple-system, sans-serif); }
    .trigger {
      padding: 8px 14px;
      border-radius: 999px;
      border: 1px solid var(--merchello-border, #d1d5db);
      background: var(--merchello-bg, #ffffff);
      cursor: pointer;
      font-weight: 600;
    }
    .backdrop {
      position: fixed;
      inset: 0;
      background: rgba(0, 0, 0, 0.4);
      z-index: 9998;
    }
    .drawer {
      position: fixed;
      top: 0;
      right: 0;
      bottom: 0;
      width: min(400px, 94vw);
      background: var(--merchello-bg, #ffffff);
      z-index: 9999;
      display: flex;
      flex-direction: column;
      box-shadow: -8px 0 24px rgba(0, 0, 0, 0.15);
    }
    .drawer-header, .drawer-footer {
      padding: 16px 20px;
      border-bottom: 1px solid var(--merchello-border, #e5e7eb);
    }
    .drawer-header { display: flex; justify-content: space-between; align-items: center; }
    .drawer-header h3 { margin: 0; }
    .close-btn { border: none; background: transparent; font-size: 1.5rem; cursor: pointer; }
    .drawer-body { flex: 1; overflow-y: auto; padding: 16px 20px; }
    .drawer-footer { border-bottom: none; border-top: 1px solid var(--merchello-border, #e5e7eb); }
    .items { list-style: none; padding: 0; margin: 0; display: grid; gap: 12px; }
    .item { border-bottom: 1px solid #f3f4f6; padding-bottom: 12px; }
    .item-info { display: flex; justify-content: space-between; gap: 8px; }
    .item-meta { color: #6b7280; font-size: 0.8rem; margin-top: 2px; }
    .qty-row { display: flex; align-items: center; gap: 8px; margin-top: 8px; }
    .qty-row button { padding: 4px 10px; border: 1px solid #d1d5db; background: #fff; border-radius: 6px; cursor: pointer; }
    .qty-row .remove { margin-left: auto; color: #b91c1c; border-color: #fecaca; }
    .promo-row { display: flex; gap: 8px; margin-top: 16px; }
    .promo-row input { flex: 1; padding: 8px; border: 1px solid #d1d5db; border-radius: 6px; }
    .promo-row button { padding: 8px 12px; border: 1px solid #d1d5db; border-radius: 6px; background: #f9fafb; cursor: pointer; }
    .total-row { display: flex; justify-content: space-between; font-size: 1.05rem; margin-bottom: 12px; }
    .checkout-btn {
      display: block;
      text-align: center;
      padding: 12px;
      border-radius: 8px;
      background: var(--merchello-accent, #111827);
      color: #ffffff;
      text-decoration: none;
      font-weight: 600;
    }
    .muted { color: #6b7280; font-size: 0.9rem; }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-mini-cart": MerchelloMiniCartElement;
  }
}
