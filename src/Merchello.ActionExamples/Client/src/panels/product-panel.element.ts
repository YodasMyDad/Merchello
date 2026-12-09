import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_AUTH_CONTEXT } from "@umbraco-cms/backoffice/auth";
import { buildMerchelloApiHeaders } from "../utils/store-headers.js";

interface ProductRootData {
  currencyCode?: string;
  variants?: ProductVariant[];
}

interface StoreSettingsData {
  currencyCode?: string;
}

interface ProductVariant {
  id: string;
  name: string;
  sku: string;
  price: number;
  costOfGoods: number | null;
  onSale: boolean;
  previousPrice: number | null;
  gtin: string | null;
  availableForPurchase: boolean;
  stockStatusLabel: string;
}

@customElement("merchello-product-panel")
export class MerchelloProductPanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String }) productRootId = "";
  @property({ type: String }) productId = "";
  @property({ type: String }) actionKey = "";
  @property({ attribute: false }) closeModal: (() => void) | null = null;

  @state() private _variant: ProductVariant | null = null;
  @state() private _currencyCode = "";
  @state() private _loading = true;
  @state() private _error: string | null = null;

  #tokenFn?: () => Promise<string | undefined>;
  #baseUrl = "";
  #authReady = false;
  #lastFetchedKey = "";
  #requestId = 0;

  constructor() {
    super();
    this.consumeContext(UMB_AUTH_CONTEXT, (authContext) => {
      if (!authContext) return;
      const config = authContext.getOpenApiConfiguration();
      this.#tokenFn = config.token;
      this.#baseUrl = config.base ?? "";
      this.#authReady = true;
      void this._fetchData();
    });
  }

  override updated(changedProperties: Map<PropertyKey, unknown>): void {
    super.updated(changedProperties);
    if ((changedProperties.has("productRootId") || changedProperties.has("productId")) && this.#authReady) {
      void this._fetchData();
    }
  }

  private async _fetchData(): Promise<void> {
    if (!this.#authReady || !this.productRootId || !this.productId) return;
    const fetchKey = `${this.productRootId}:${this.productId}`;
    if (fetchKey === this.#lastFetchedKey) return;
    this.#lastFetchedKey = fetchKey;

    const requestId = ++this.#requestId;
    this._loading = true;
    this._error = null;

    try {
      let token: string | undefined;
      if (this.#tokenFn) {
        token = await this.#tokenFn();
        if (!this.isConnected || requestId !== this.#requestId) return;
      }
      const headers = buildMerchelloApiHeaders(token);

      const [productRes, settingsRes] = await Promise.all([
        fetch(`${this.#baseUrl}/umbraco/api/v1/products/${encodeURIComponent(this.productRootId)}`, {
          credentials: "same-origin",
          headers,
        }),
        fetch(`${this.#baseUrl}/umbraco/api/v1/settings`, {
          credentials: "same-origin",
          headers,
        }).catch(() => null),
      ]);

      if (!this.isConnected || requestId !== this.#requestId) return;
      if (!productRes.ok) throw new Error(`Failed to load data (${productRes.status})`);

      const data: ProductRootData = await productRes.json();
      let storeCurrencyCode = "";
      if (settingsRes?.ok) {
        const settingsData: StoreSettingsData = await settingsRes.json().catch(() => ({}));
        storeCurrencyCode = settingsData.currencyCode ?? "";
      }

      if (!this.isConnected || requestId !== this.#requestId) return;
      this._currencyCode = data.currencyCode || storeCurrencyCode;
      this._variant = data.variants?.find((v) => v.id === this.productId) ?? null;
      if (!this._variant) throw new Error("Product variant not found");
    } catch (err) {
      if (!this.isConnected || requestId !== this.#requestId) return;
      this.#lastFetchedKey = "";
      this._error = err instanceof Error ? err.message : String(err);
    } finally {
      if (this.isConnected && requestId === this.#requestId) {
        this._loading = false;
      }
    }
  }

  private _fmt(amount: number | null | undefined): string {
    if (amount == null) return "N/A";
    if (this._currencyCode) {
      try {
        return new Intl.NumberFormat(undefined, {
          style: "currency",
          currency: this._currencyCode,
          minimumFractionDigits: 2,
          maximumFractionDigits: 2,
        }).format(amount);
      } catch {
        // Fall through to plain number formatting
      }
    }
    return new Intl.NumberFormat(undefined, {
      minimumFractionDigits: 2,
      maximumFractionDigits: 2,
    }).format(amount);
  }

  override render() {
    if (this._loading) return html`<uui-loader></uui-loader>`;

    if (this._error || !this._variant) {
      return html`
        <uui-box headline="Error">
          <p class="error">${this._error ?? "Product variant not found."}</p>
          <uui-button look="secondary" label="Close" @click=${() => this.closeModal?.()}>Close</uui-button>
        </uui-box>
      `;
    }

    const v = this._variant;

    return html`
      <uui-box headline="Product Variant Details">
        <div class="field"><span class="label">Name</span><span>${v.name}</span></div>
        <div class="field"><span class="label">SKU</span><span>${v.sku}</span></div>
        <div class="field"><span class="label">Price</span><span>${this._fmt(v.price)}</span></div>
        <div class="field"><span class="label">Cost of Goods</span><span>${this._fmt(v.costOfGoods)}</span></div>
        <div class="field"><span class="label">On Sale</span><span>${v.onSale ? "Yes" : "No"}</span></div>
        ${v.onSale && v.previousPrice != null
          ? html`<div class="field"><span class="label">Previous Price</span><span>${this._fmt(v.previousPrice)}</span></div>`
          : nothing}
        <div class="field"><span class="label">Available for Purchase</span><span>${v.availableForPurchase ? "Yes" : "No"}</span></div>
        <div class="field"><span class="label">Stock Status</span><span>${v.stockStatusLabel ?? "N/A"}</span></div>
        ${v.gtin
          ? html`<div class="field"><span class="label">GTIN</span><span>${v.gtin}</span></div>`
          : nothing}

        <div class="reference">
          <p>Product Root ID: ${this.productRootId}</p>
          <p>Product ID: ${this.productId}</p>
          <p>Action Key: ${this.actionKey}</p>
        </div>

        <uui-button look="primary" label="Close" @click=${() => this.closeModal?.()}>Close</uui-button>
      </uui-box>
    `;
  }

  static override styles = css`
    :host { display: block; }
    .field { display: flex; justify-content: space-between; padding: var(--uui-size-space-2) 0; border-bottom: 1px solid var(--uui-color-border); }
    .label { font-weight: 600; font-size: var(--uui-type-small-size); color: var(--uui-color-text-alt); }
    .error { color: var(--uui-color-danger); }
    .reference { margin-top: var(--uui-size-space-5); padding-top: var(--uui-size-space-3); border-top: 1px solid var(--uui-color-border); font-size: var(--uui-type-small-size); color: var(--uui-color-text-alt); }
    .reference p { margin: 0 0 var(--uui-size-space-1); }
    uui-button { margin-top: var(--uui-size-space-4); }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-panel": MerchelloProductPanelElement;
  }
}
