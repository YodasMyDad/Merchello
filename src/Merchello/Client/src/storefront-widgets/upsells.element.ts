import { LitElement, html, css, nothing } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  buildSanitizedUpsellStyle,
  createWidgetInstanceId,
  defineCustomElement,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatWidgetString,
  getMonogram,
  resolveProductUrl,
  resolveSafeImageUrl,
  resolveStoreKey,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
  type UpsellSurfaceStyle,
} from "./widget-utils.js";

export interface UpsellProductCard {
  productId: string;
  productRootId?: string;
  name: string;
  formattedPrice: string;
  onSale?: boolean;
  formattedPreviousPrice?: string | null;
  url?: string | null;
  imageUrl?: string | null;
  availableForPurchase?: boolean;
  hasVariants?: boolean;
}

export interface UpsellSuggestionGroup {
  upsellRuleId: string;
  heading: string;
  message?: string | null;
  displayStyles?: {
    basket?: UpsellSurfaceStyle | null;
    productPage?: UpsellSurfaceStyle | null;
    checkout?: UpsellSurfaceStyle | null;
  } | null;
  products: UpsellProductCard[];
}

const LOCATION_ENUM = {
  checkout: 1,
  basket: 2,
  product: 4,
} as const;

export class MerchelloUpsellsElement extends LitElement {
  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "product-id" })
  public productId = "";

  @property({ type: String })
  public location: "basket" | "product" | "checkout" = "basket";

  @property({ type: Boolean, attribute: "show-add-to-cart", converter: booleanAttrConverter })
  public showAddToCart = true;

  @property({ type: Boolean, attribute: "open-cart-on-add", converter: booleanAttrConverter })
  public openCartOnAdd = true;

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String, attribute: "store-prefix" })
  public storePrefix = "";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _suggestions: UpsellSuggestionGroup[] = [];
  @state() private _addingId: string | null = null;
  @state() private _addedId: string | null = null;
  @state() private _addError = "";
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private readonly _originId = createWidgetInstanceId("upsells");
  private readonly _trackedImpressions = new Set<string>();
  private _initialized = false;
  private _refreshScheduled = false;
  private _scheduledRefreshToken = 0;
  private _refreshRequestId = 0;
  private _refreshAbortController: AbortController | null = null;
  private _addedTimer: ReturnType<typeof setTimeout> | null = null;

  private _scheduleRefresh(): void {
    if (this._refreshScheduled) return;
    this._refreshScheduled = true;
    const token = ++this._scheduledRefreshToken;
    queueMicrotask(() => {
      if (token !== this._scheduledRefreshToken) return;
      this._refreshScheduled = false;
      if (this.isConnected) {
        void this.refresh();
      }
    });
  }

  private readonly _onRefreshNeeded = (): void => {
    this._scheduleRefresh();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    window.addEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onRefreshNeeded);
    window.addEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onRefreshNeeded);
    window.addEventListener(MERCHELLO_EVENTS.CART_UPDATED, this._onRefreshNeeded);
    void this._loadLocalization();
    void this.refresh();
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
    window.removeEventListener(MERCHELLO_EVENTS.COUNTRY_CHANGED, this._onRefreshNeeded);
    window.removeEventListener(MERCHELLO_EVENTS.CURRENCY_CHANGED, this._onRefreshNeeded);
    window.removeEventListener(MERCHELLO_EVENTS.CART_UPDATED, this._onRefreshNeeded);
    this._refreshScheduled = false;
    this._scheduledRefreshToken += 1;
    this._refreshAbortController?.abort();
    this._refreshAbortController = null;
    if (this._addedTimer) {
      clearTimeout(this._addedTimer);
      this._addedTimer = null;
    }
  }

  override updated(changed: Map<string, unknown>): void {
    if (!this._initialized) {
      this._initialized = true;
      return;
    }
    if (changed.has("culture")) {
      void this._loadLocalization();
    }
    if ((changed.has("productId") || changed.has("location") || changed.has("storeKey")) && this.isConnected) {
      void this.refresh();
    }
  }

  private _getNumericLocation(): number {
    if (this.productId?.trim()) return LOCATION_ENUM.product;
    return LOCATION_ENUM[this.location] ?? LOCATION_ENUM.basket;
  }

  private _getSurfaceStyle(suggestion: UpsellSuggestionGroup): UpsellSurfaceStyle | null | undefined {
    if (this.productId?.trim() || this.location === "product") {
      return suggestion.displayStyles?.productPage;
    }
    if (this.location === "checkout") {
      return suggestion.displayStyles?.checkout;
    }
    return suggestion.displayStyles?.basket;
  }

  public async refresh(): Promise<void> {
    this._refreshScheduled = false;
    this._scheduledRefreshToken += 1;
    const requestId = ++this._refreshRequestId;
    this._refreshAbortController?.abort();
    const controller = new AbortController();
    this._refreshAbortController = controller;

    const base = this.apiBase.replace(/\/+$/, "");
    const storeKey = resolveStoreKey(this.storeKey);
    const trimmedProductId = this.productId?.trim();
    const url = trimmedProductId
      ? `${base}/upsells/product/${encodeURIComponent(trimmedProductId)}`
      : `${base}/upsells?location=${this._getNumericLocation()}`;

    try {
      const res = await fetch(
        url,
        buildRequestInit(storeKey, this.credentials, { signal: controller.signal }),
      );
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      if (!res.ok) {
        this._suggestions = [];
        return;
      }
      const data = (await res.json()) as UpsellSuggestionGroup[];
      if (requestId !== this._refreshRequestId || controller.signal.aborted) {
        return;
      }
      this._suggestions = Array.isArray(data) ? data.filter((s) => s.products && s.products.length > 0) : [];
      this._recordImpressions();
    } catch (err) {
      if (err instanceof DOMException && err.name === "AbortError") {
        return;
      }
      if (requestId === this._refreshRequestId) {
        this._suggestions = [];
      }
    }
  }

  private _recordImpressions(): void {
    const locationNum = this._getNumericLocation();
    const events: Array<{ upsellRuleId: string; eventType: number; displayLocation: number; productId: string }> = [];

    for (const suggestion of this._suggestions) {
      for (const product of suggestion.products) {
        const key = `${suggestion.upsellRuleId}:${product.productId}`;
        if (!this._trackedImpressions.has(key)) {
          this._trackedImpressions.add(key);
          events.push({
            upsellRuleId: suggestion.upsellRuleId,
            eventType: 0, // Impression
            displayLocation: locationNum,
            productId: product.productId,
          });
        }
      }
    }

    if (events.length === 0) return;

    void fetch(
      `${this.apiBase.replace(/\/+$/, "")}/upsells/events`,
      buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ events }),
      }),
    ).catch(() => {
      // Non-critical analytics
    });
  }

  private _trackClick(upsellRuleId: string, productId: string): void {
    void fetch(
      `${this.apiBase.replace(/\/+$/, "")}/upsells/events`,
      buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({
          events: [
            {
              upsellRuleId,
              eventType: 1, // Click
              displayLocation: this._getNumericLocation(),
              productId,
            },
          ],
        }),
      }),
    ).catch(() => {
      // Non-critical analytics
    });
  }

  private async _addProduct(upsellRuleId: string, product: UpsellProductCard): Promise<void> {
    if (this._addingId) return;
    this._addingId = product.productId;
    this._addError = "";
    this._trackClick(upsellRuleId, product.productId);
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/basket/add`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ productId: product.productId, quantity: 1 }),
        }),
      );
      const data = (await res.json().catch(() => ({}))) as {
        success?: boolean;
        message?: string;
        errorMessage?: string;
        itemCount?: number;
        total?: number;
        displayTotal?: number;
        formattedDisplayTotal?: string;
        formattedTotal?: string;
      };
      if (!res.ok || data.success === false) {
        this._addError =
          data.errorMessage ||
          data.message ||
          this._t("widget.unableToAddToCart", "Unable to add item to cart.");
        return;
      }

      this._addedId = product.productId;
      if (this._addedTimer) clearTimeout(this._addedTimer);
      this._addedTimer = setTimeout(() => {
        this._addedTimer = null;
        if (this._addedId === product.productId) {
          this._addedId = null;
        }
      }, 1600);
      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "upsells",
        originId: this._originId,
        action: "add",
        productId: product.productId,
        itemCount: data.itemCount,
        total: data.displayTotal ?? data.total,
        formattedDisplayTotal: data.formattedDisplayTotal ?? data.formattedTotal,
        openCart: this.openCartOnAdd,
      });
      if (this.openCartOnAdd) {
        dispatchMerchelloEvent(MERCHELLO_EVENTS.OPEN_CART, {
          source: "upsells",
          originId: this._originId,
        });
      }
    } catch {
      this._addError = this._t("widget.networkErrorAddToCart", "Network error adding item to cart.");
    } finally {
      this._addingId = null;
    }
  }

  override render() {
    if (this._suggestions.length === 0) {
      return nothing;
    }

    return html`
      <div class="wrapper" dir=${this._dir}>
        ${this._addError ? html`<p class="error" role="alert">${this._addError}</p>` : nothing}
        ${this._suggestions.map((suggestion) => {
          const surface = this._getSurfaceStyle(suggestion);
          return html`
            <section
              class="panel"
              part="section"
              style=${buildSanitizedUpsellStyle(surface, "container")}
            >
              <header class="header">
                <h2 class="heading" part="heading" style=${buildSanitizedUpsellStyle(surface, "heading")}>
                  ${suggestion.heading}
                </h2>
                ${suggestion.message
                  ? html`
                      <p class="message" part="message" style=${buildSanitizedUpsellStyle(surface, "message")}>
                        ${suggestion.message}
                      </p>
                    `
                  : nothing}
              </header>

              <div class="grid" part="grid">
                ${suggestion.products.map((product) => {
                  const safeUrl = resolveProductUrl(product.url, this.storePrefix);
                  const safeImg = resolveSafeImageUrl(product.imageUrl);
                  const canQuickAdd =
                    this.showAddToCart && product.availableForPurchase !== false && !product.hasVariants;
                  const isAdding = this._addingId === product.productId;
                  const isAdded = this._addedId === product.productId;

                  return html`
                    <article
                      class="card"
                      part="card"
                      style=${buildSanitizedUpsellStyle(surface, "productCard")}
                    >
                      <div class="media">
                        ${safeImg
                          ? html`<img src=${safeImg} alt=${product.name} loading="lazy" />`
                          : html`<div class="placeholder" aria-hidden="true">${getMonogram(product.name)}</div>`}
                      </div>
                      <div class="body">
                        <h3 class="name" style=${buildSanitizedUpsellStyle(surface, "productName")}>
                          ${safeUrl
                            ? html`
                                <a
                                  href=${safeUrl}
                                  @click=${() => this._trackClick(suggestion.upsellRuleId, product.productId)}
                                >
                                  ${product.name}
                                </a>
                              `
                            : product.name}
                        </h3>
                        <div class="pricing">
                          <span class="price" style=${buildSanitizedUpsellStyle(surface, "productPrice")}>
                            ${product.formattedPrice}
                          </span>
                          ${product.onSale && product.formattedPreviousPrice
                            ? html`<span class="compare">${product.formattedPreviousPrice}</span>`
                            : nothing}
                        </div>

                        ${canQuickAdd
                          ? html`
                              <button
                                type="button"
                                class="btn ${isAdded ? "is-added" : ""}"
                                part="button"
                                ?disabled=${isAdding}
                                @click=${() => void this._addProduct(suggestion.upsellRuleId, product)}
                              >
                                ${isAdding
                                  ? this._t("widget.adding", "Adding...")
                                  : isAdded
                                    ? this._t("widget.added", "Added!")
                                    : this._t("widget.addToCart", "Add to Cart")}
                              </button>
                            `
                          : safeUrl
                            ? html`
                                <a
                                  class="btn btn-outline"
                                  part="button"
                                  href=${safeUrl}
                                  @click=${() => this._trackClick(suggestion.upsellRuleId, product.productId)}
                                >
                                  ${product.hasVariants
                                    ? this._t("widget.selectOptions", "Select Options")
                                    : this._t("widget.view", "View")}
                                </a>
                              `
                            : nothing}
                      </div>
                    </article>
                  `;
                })}
              </div>
            </section>
          `;
        })}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
      color: var(--merchello-ink, #111827);
    }
    .wrapper { display: grid; gap: 20px; }
    .panel {
      background: var(--merchello-bg, #ffffff);
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 12px);
      padding: 20px;
    }
    .header { margin-bottom: 14px; }
    .heading { margin: 0 0 4px; font-size: 1.1rem; }
    .message { margin: 0; font-size: 0.9rem; color: var(--merchello-muted, #6b7280); }
    .grid {
      display: grid;
      grid-template-columns: repeat(auto-fill, minmax(175px, 1fr));
      gap: 14px;
    }
    .card {
      display: flex;
      flex-direction: column;
      border: 1px solid var(--merchello-border, #e5e7eb);
      border-radius: var(--merchello-radius, 10px);
      background: var(--merchello-bg, #ffffff);
      overflow: hidden;
    }
    .media {
      aspect-ratio: 1 / 1;
      background: var(--merchello-surface-subtle, #f3f4f6);
      overflow: hidden;
    }
    .media img { width: 100%; height: 100%; object-fit: cover; display: block; }
    .placeholder {
      width: 100%;
      height: 100%;
      display: flex;
      align-items: center;
      justify-content: center;
      font-weight: 700;
      color: var(--merchello-muted, #6b7280);
    }
    .body { padding: 12px; display: flex; flex-direction: column; gap: 6px; flex: 1; }
    .name { margin: 0; font-size: 0.9rem; line-height: 1.35; }
    .name a { color: inherit; text-decoration: none; }
    .name a:hover { text-decoration: underline; }
    .name a:focus-visible,
    .btn:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
    }
    .pricing { display: flex; align-items: baseline; gap: 6px; margin-bottom: auto; }
    .price { font-weight: 700; font-size: 0.9rem; }
    .compare { font-size: 0.8rem; color: var(--merchello-muted, #6b7280); text-decoration: line-through; }
    .btn {
      margin-top: 8px;
      display: block;
      width: 100%;
      box-sizing: border-box;
      text-align: center;
      padding: 8px 10px;
      border-radius: var(--merchello-radius, 8px);
      border: 1px solid var(--merchello-accent, #111827);
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      font: inherit;
      font-size: 0.82rem;
      font-weight: 600;
      text-decoration: none;
      cursor: pointer;
    }
    .btn.is-added { background: var(--merchello-success, #0f6d43); border-color: var(--merchello-success, #0f6d43); }
    .btn-outline { background: transparent; color: var(--merchello-ink, #111827); }
    .btn:disabled { opacity: 0.55; cursor: not-allowed; }
    .error { margin: 0; font-size: 0.85rem; color: var(--merchello-danger, #b91c1c); }
  `;
}

defineCustomElement("merchello-upsells", MerchelloUpsellsElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upsells": MerchelloUpsellsElement;
  }
}
