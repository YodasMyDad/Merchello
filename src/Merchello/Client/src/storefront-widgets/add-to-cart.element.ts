import { LitElement, html, css, nothing, type PropertyValues } from "lit";
import { property, state } from "lit/decorators.js";
import {
  MERCHELLO_EVENTS,
  booleanAttrConverter,
  buildRequestInit,
  createWidgetInstanceId,
  defineCustomElement,
  dispatchMerchelloEvent,
  fetchWidgetLocalization,
  formatWidgetString,
  resolveStoreKey,
  resolveWidgetDirection,
  shouldFetchWidgetLocalization,
} from "./widget-utils.js";

export class MerchelloAddToCartElement extends LitElement {
  @property({ type: String, attribute: "product-id" })
  public productId = "";

  @property({ type: String, attribute: "selling-plan-id" })
  public sellingPlanId = "";

  @property({ type: Number })
  public quantity = 1;

  @property({ type: Boolean, attribute: "show-quantity", converter: booleanAttrConverter })
  public showQuantity = false;

  @property({ type: String })
  public label = "Add to Cart";

  @property({ type: String, attribute: "added-label" })
  public addedLabel = "Added!";

  @property({ type: String, attribute: "sold-out-label" })
  public soldOutLabel = "Out of Stock";

  @property({ type: Boolean, converter: booleanAttrConverter })
  public disabled = false;

  @property({ type: Boolean, attribute: "open-cart", converter: booleanAttrConverter })
  public openCart = true;

  @property({ type: String, attribute: "api-base" })
  public apiBase = "/api/merchello/storefront";

  @property({ type: String, attribute: "store-key" })
  public storeKey = "";

  @property({ type: String })
  public credentials: RequestCredentials = "same-origin";

  @property({ type: String })
  public culture = "";

  @state() private _busy = false;
  @state() private _added = false;
  @state() private _errorMessage = "";
  @state() private _qty = 1;
  @state() private _strings: Record<string, string> = {};
  @state() private _dir: "ltr" | "rtl" = "ltr";

  private readonly _originId = createWidgetInstanceId("add-to-cart");
  private _addedTimer: ReturnType<typeof setTimeout> | null = null;

  override connectedCallback(): void {
    super.connectedCallback();
    void this._loadLocalization();
  }

  protected override updated(changed: PropertyValues): void {
    super.updated(changed);
    if (changed.has("culture")) {
      void this._loadLocalization();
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

  override willUpdate(changed: Map<string, unknown>): void {
    if (changed.has("quantity")) {
      const normalized = Number.isFinite(this.quantity) && this.quantity > 0 ? Math.floor(this.quantity) : 1;
      this._qty = normalized;
    }
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this._addedTimer) {
      clearTimeout(this._addedTimer);
      this._addedTimer = null;
    }
  }

  private _setQty(next: number): void {
    const safe = Math.min(999, Math.max(1, Math.floor(next || 1)));
    this._qty = safe;
  }

  public async add(): Promise<boolean> {
    if (this._busy || this.disabled || !this.productId?.trim()) {
      return false;
    }

    this._busy = true;
    this._errorMessage = "";
    try {
      const res = await fetch(
        `${this.apiBase.replace(/\/+$/, "")}/basket/add`,
        buildRequestInit(resolveStoreKey(this.storeKey), this.credentials, {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({
            productId: this.productId.trim(),
            quantity: this._qty,
            ...(this.sellingPlanId?.trim() ? { sellingPlanId: this.sellingPlanId.trim() } : {}),
          }),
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
        this._errorMessage = data.errorMessage || data.message || this._t("widget.unableToAddToCart", "Unable to add item to cart.");
        return false;
      }

      this._added = true;
      if (this._addedTimer) clearTimeout(this._addedTimer);
      this._addedTimer = setTimeout(() => {
        this._added = false;
      }, 1800);

      dispatchMerchelloEvent(MERCHELLO_EVENTS.CART_UPDATED, {
        source: "add-to-cart",
        originId: this._originId,
        action: "add",
        productId: this.productId.trim(),
        quantity: this._qty,
        itemCount: data.itemCount,
        total: data.displayTotal ?? data.total,
        formattedDisplayTotal: data.formattedDisplayTotal ?? data.formattedTotal,
        openCart: this.openCart,
      });

      if (this.openCart) {
        dispatchMerchelloEvent(MERCHELLO_EVENTS.OPEN_CART, {
          source: "add-to-cart",
          originId: this._originId,
        });
      }

      this.dispatchEvent(
        new CustomEvent("merchello:added", {
          bubbles: true,
          composed: true,
          detail: { productId: this.productId.trim(), quantity: this._qty, itemCount: data.itemCount },
        }),
      );

      return true;
    } catch {
      this._errorMessage = this._t("widget.networkErrorAddToCart", "Network error adding item to cart.");
      return false;
    } finally {
      this._busy = false;
    }
  }

  override render() {
    const isSoldOut = this.disabled || !this.productId?.trim();
    const defaultLabel = this.hasAttribute("label") ? this.label : this._t("widget.addToCart", this.label);
    const defaultAdded = this.hasAttribute("added-label") ? this.addedLabel : this._t("widget.added", this.addedLabel);
    const defaultSoldOut = this.hasAttribute("sold-out-label") ? this.soldOutLabel : this._t("widget.outOfStock", this.soldOutLabel);
    const buttonText = this._busy
      ? this._t("widget.adding", "Adding...")
      : this._added
        ? defaultAdded
        : isSoldOut
          ? defaultSoldOut
          : defaultLabel;

    return html`
      <div class="container" part="container" dir=${this._dir}>
        ${this.showQuantity
          ? html`
              <div class="qty-group" part="quantity">
                <button
                  type="button"
                  class="qty-btn"
                  ?disabled=${this._busy || isSoldOut || this._qty <= 1}
                  aria-label=${this._t("widget.decreaseQuantity", "Decrease quantity")}
                  @click=${() => this._setQty(this._qty - 1)}
                >
                  −
                </button>
                <input
                  type="number"
                  class="qty-input"
                  min="1"
                  max="999"
                  aria-label=${this._t("widget.quantity", "Quantity")}
                  .value=${String(this._qty)}
                  ?disabled=${this._busy || isSoldOut}
                  @change=${(e: Event) => this._setQty(Number((e.target as HTMLInputElement).value))}
                />
                <button
                  type="button"
                  class="qty-btn"
                  ?disabled=${this._busy || isSoldOut}
                  aria-label=${this._t("widget.increaseQuantity", "Increase quantity")}
                  @click=${() => this._setQty(this._qty + 1)}
                >
                  +
                </button>
              </div>
            `
          : nothing}

        <button
          type="button"
          class="add-btn ${this._added ? "is-added" : ""}"
          part="button"
          ?disabled=${this._busy || isSoldOut}
          @click=${() => void this.add()}
        >
          ${buttonText}
        </button>
      </div>
      ${this._errorMessage
        ? html`<p class="error" part="error" role="alert">${this._errorMessage}</p>`
        : nothing}
    `;
  }

  static override readonly styles = css`
    :host {
      display: inline-block;
      font-family: var(--merchello-font, system-ui, -apple-system, sans-serif);
    }
    .container {
      display: inline-flex;
      align-items: stretch;
      gap: 8px;
      width: 100%;
    }
    .qty-group {
      display: inline-flex;
      align-items: center;
      border: 1px solid var(--merchello-border, #d1d5db);
      border-radius: var(--merchello-radius, 8px);
      background: var(--merchello-bg, #ffffff);
      overflow: hidden;
    }
    .qty-btn {
      border: 0;
      background: transparent;
      color: var(--merchello-ink, #111827);
      padding: 8px 11px;
      font: inherit;
      font-weight: 600;
      cursor: pointer;
    }
    .qty-btn:disabled { opacity: 0.45; cursor: not-allowed; }
    .qty-input {
      width: 44px;
      border: 0;
      text-align: center;
      font: inherit;
      font-weight: 600;
      color: var(--merchello-ink, #111827);
      background: transparent;
    }
    .qty-input::-webkit-inner-spin-button,
    .qty-input::-webkit-outer-spin-button {
      -webkit-appearance: none;
      margin: 0;
    }
    .add-btn {
      flex: 1;
      padding: 10px 18px;
      border: 1px solid transparent;
      border-radius: var(--merchello-radius, 8px);
      background: var(--merchello-accent, #111827);
      color: var(--merchello-accent-contrast, #ffffff);
      font: inherit;
      font-size: 0.92rem;
      font-weight: 600;
      cursor: pointer;
      white-space: nowrap;
      transition: background-color 150ms ease, opacity 150ms ease;
    }
    .add-btn:hover:not(:disabled) {
      opacity: 0.9;
    }
    .add-btn.is-added {
      background: var(--merchello-success, #0f6d43);
    }
    .add-btn:disabled {
      opacity: 0.5;
      cursor: not-allowed;
    }
    .qty-btn:focus-visible,
    .qty-input:focus-visible,
    .add-btn:focus-visible {
      outline: 2px solid var(--merchello-accent, #111827);
      outline-offset: 2px;
    }
    .error {
      margin: 6px 0 0;
      font-size: 0.82rem;
      color: var(--merchello-danger, #b91c1c);
    }
  `;
}

defineCustomElement("merchello-add-to-cart", MerchelloAddToCartElement);

declare global {
  interface HTMLElementTagNameMap {
    "merchello-add-to-cart": MerchelloAddToCartElement;
  }
}
