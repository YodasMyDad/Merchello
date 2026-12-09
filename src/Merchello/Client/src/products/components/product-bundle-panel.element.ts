import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import type { ProductBundleConfigDto } from "@subscriptions/types/subscription.types.js";
import { formatCurrency } from "@shared/utils/formatting.js";

interface DraftBundleComponent {
  componentProductId: string;
  componentName: string;
  componentSku: string;
  quantity: number;
  isOptional: boolean;
  priceAdjustment: number | null;
}

@customElement("merchello-product-bundle-panel")
export class MerchelloProductBundlePanelElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  productId = "";

  @property({ type: Array })
  variants: Array<{ id: string; name?: string | null; sku?: string | null; default?: boolean }> = [];

  @property({ type: Boolean })
  canWrite = false;

  @state() private _selectedVariantId = "";

  @state() private _config: ProductBundleConfigDto | null = null;
  @state() private _isLoading = false;
  @state() private _isSaving = false;
  @state() private _isBundle = false;
  @state() private _fulfilmentMode: 0 | 1 = 0;
  @state() private _components: DraftBundleComponent[] = [];
  @state() private _searchTerm = "";
  @state() private _searchResults: Array<{ productId: string; name: string; sku: string }> = [];
  @state() private _newComponentId = "";

  #notificationContext?: UmbNotificationContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  private get _activeProductId(): string {
    return this._selectedVariantId || this.productId;
  }

  protected override updated(changedProperties: PropertyValues): void {
    super.updated(changedProperties);
    if (changedProperties.has("productId") || changedProperties.has("variants")) {
      const validIds = new Set(this.variants.map((v) => v.id));
      if (this._selectedVariantId && !validIds.has(this._selectedVariantId)) {
        this._selectedVariantId = "";
      }
      if (!this._selectedVariantId && this.productId) {
        this._selectedVariantId = this.productId;
      }
      if (this._activeProductId) {
        void this._loadBundleConfig();
      }
    }
  }

  private _handleVariantChange(variantId: string): void {
    if (!variantId || variantId === this._selectedVariantId) return;
    this._selectedVariantId = variantId;
    void this._loadBundleConfig();
  }

  private async _loadBundleConfig(): Promise<void> {
    const activeId = this._activeProductId;
    if (!activeId) return;
    this._isLoading = true;
    const { data } = await MerchelloApi.getProductBundleConfig(activeId);
    if (!this.isConnected || this._activeProductId !== activeId) return;
    this._isLoading = false;
    if (!data) return;

    this._config = data;
    this._isBundle = data.isBundle;
    const modeRaw = data.fulfilmentMode;
    this._fulfilmentMode =
      modeRaw === 1 || String(modeRaw).toLowerCase() === "explodecomponents" || String(modeRaw) === "1" ? 1 : 0;
    this._components = (data.components ?? []).map((c) => ({
      componentProductId: c.componentProductId,
      componentName: c.componentName,
      componentSku: c.componentSku,
      quantity: c.quantity,
      isOptional: c.isOptional,
      priceAdjustment: c.priceAdjustment ?? null,
    }));
  }

  private async _searchProducts(): Promise<void> {
    const query = this._searchTerm.trim();
    const { data } = await MerchelloApi.getProducts({ page: 1, pageSize: 20, search: query || undefined });
    if (!this.isConnected || !data) return;
    const activeId = this._activeProductId;
    const items: Array<{ productId: string; name: string; sku: string }> = [];
    for (const root of data.items) {
      if (root.id && root.id !== activeId) {
        items.push({
          productId: root.id,
          name: root.rootName,
          sku: root.sku || "",
        });
      }
    }
    this._searchResults = items;
  }

  private _addComponentById(productId: string, name?: string, sku?: string): void {
    const id = productId.trim();
    if (!id || id === this._activeProductId) return;
    if (this._components.some((c) => c.componentProductId.toLowerCase() === id.toLowerCase())) return;
    this._components = [
      ...this._components,
      {
        componentProductId: id,
        componentName: name || id,
        componentSku: sku || "",
        quantity: 1,
        isOptional: false,
        priceAdjustment: null,
      },
    ];
    this._newComponentId = "";
  }

  private _removeComponent(idx: number): void {
    this._components = this._components.filter((_, i) => i !== idx);
  }

  private _updateComponent(idx: number, patch: Partial<DraftBundleComponent>): void {
    this._components = this._components.map((c, i) => (i === idx ? { ...c, ...patch } : c));
  }

  private async _save(): Promise<void> {
    const activeId = this._activeProductId;
    if (!activeId || !this.canWrite || this._isSaving) return;
    this._isSaving = true;
    const { data, error } = await MerchelloApi.saveProductBundleConfig(activeId, {
      isBundle: this._isBundle,
      fulfilmentMode: this._fulfilmentMode,
      components: this._components.map((c, sortOrder) => ({
        componentProductId: c.componentProductId,
        quantity: Math.max(1, c.quantity || 1),
        isOptional: c.isOptional,
        priceAdjustment: c.priceAdjustment,
        sortOrder,
      })),
    });
    if (!this.isConnected) return;
    this._isSaving = false;

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: { headline: "Failed to save bundle", message: error.message },
      });
      return;
    }

    if (data) {
      this._config = data;
      this._components = (data.components ?? []).map((c) => ({
        componentProductId: c.componentProductId,
        componentName: c.componentName,
        componentSku: c.componentSku,
        quantity: c.quantity,
        isOptional: c.isOptional,
        priceAdjustment: c.priceAdjustment ?? null,
      }));
    }
    this.#notificationContext?.peek("positive", {
      data: { headline: "Bundle saved", message: "Bundle configuration updated." },
    });
  }

  override render() {
    if (!this._activeProductId) return nothing;

    return html`
      <uui-box headline="Product Bundle &amp; Kit Configuration">
        ${this.variants.length > 1
          ? html`
              <div class="row" style="margin-bottom: var(--uui-size-space-3);">
                <label>
                  Variant
                  <select
                    .value=${this._activeProductId}
                    @change=${(e: Event) => this._handleVariantChange((e.target as HTMLSelectElement).value)}
                  >
                    ${this.variants.map(
                      (v) => html`
                        <option value=${v.id}>
                          ${v.name || v.sku || v.id}${v.sku ? ` (${v.sku})` : ""}
                        </option>
                      `,
                    )}
                  </select>
                </label>
              </div>
            `
          : nothing}
        ${this._isLoading
          ? html`<uui-loader></uui-loader>`
          : html`
              <div class="stack">
                <uui-toggle
                  label="This product is a Bundle / Kit"
                  .checked=${this._isBundle}
                  ?disabled=${!this.canWrite}
                  @change=${(e: Event) => {
                    this._isBundle = (e.target as HTMLInputElement).checked;
                  }}
                ></uui-toggle>

                ${this._isBundle
                  ? html`
                      <div class="row">
                        <label>
                          Inventory &amp; Fulfilment Mode
                          <select
                            .value=${String(this._fulfilmentMode)}
                            ?disabled=${!this.canWrite}
                            @change=${(e: Event) => {
                              this._fulfilmentMode = Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
                            }}
                          >
                            <option value="0">Pre-Packed (Bundle tracks its own SKU inventory)</option>
                            <option value="1">Explode Components (Dynamic floor stock &amp; atomic component deduction)</option>
                          </select>
                        </label>
                        ${this._config
                          ? html`
                              <div class="metrics">
                                <span>Component COGS: <strong>${formatCurrency(this._config.computedComponentCogs)}</strong></span>
                                ${this._config.computedAvailableStock != null
                                  ? html`<span>Available Floor Stock: <strong>${this._config.computedAvailableStock}</strong></span>`
                                  : nothing}
                              </div>
                            `
                          : nothing}
                      </div>

                      ${this._components.length > 0
                        ? html`
                            <uui-table>
                              <uui-table-head>
                                <uui-table-head-cell>Component</uui-table-head-cell>
                                <uui-table-head-cell>Qty</uui-table-head-cell>
                                <uui-table-head-cell>Optional</uui-table-head-cell>
                                <uui-table-head-cell>Price Adjustment</uui-table-head-cell>
                                ${this.canWrite ? html`<uui-table-head-cell></uui-table-head-cell>` : nothing}
                              </uui-table-head>
                              ${this._components.map(
                                (comp, idx) => html`
                                  <uui-table-row>
                                    <uui-table-cell>
                                      <strong>${comp.componentName}</strong>
                                      ${comp.componentSku ? html`<div><code>${comp.componentSku}</code></div>` : nothing}
                                    </uui-table-cell>
                                    <uui-table-cell>
                                      <uui-input
                                        type="number"
                                        min="1"
                                        label="Quantity"
                                        .value=${String(comp.quantity)}
                                        ?disabled=${!this.canWrite}
                                        @input=${(e: Event) =>
                                          this._updateComponent(idx, {
                                            quantity: Math.max(1, Number((e.target as HTMLInputElement).value) || 1),
                                          })}
                                      ></uui-input>
                                    </uui-table-cell>
                                    <uui-table-cell>
                                      <uui-checkbox
                                        label="Optional"
                                        .checked=${comp.isOptional}
                                        ?disabled=${!this.canWrite}
                                        @change=${(e: Event) =>
                                          this._updateComponent(idx, {
                                            isOptional: (e.target as HTMLInputElement).checked,
                                          })}
                                      ></uui-checkbox>
                                    </uui-table-cell>
                                    <uui-table-cell>
                                      <uui-input
                                        type="number"
                                        step="0.01"
                                        label="Price adjustment"
                                        placeholder="0.00"
                                        .value=${comp.priceAdjustment != null ? String(comp.priceAdjustment) : ""}
                                        ?disabled=${!this.canWrite}
                                        @input=${(e: Event) => {
                                          const raw = (e.target as HTMLInputElement).value.trim();
                                          this._updateComponent(idx, {
                                            priceAdjustment: raw ? Number(raw) : null,
                                          });
                                        }}
                                      ></uui-input>
                                    </uui-table-cell>
                                    ${this.canWrite
                                      ? html`
                                          <uui-table-cell>
                                            <uui-button
                                              compact
                                              look="secondary"
                                              color="danger"
                                              label="Remove component"
                                              @click=${() => this._removeComponent(idx)}
                                            >
                                              Remove
                                            </uui-button>
                                          </uui-table-cell>
                                        `
                                      : nothing}
                                  </uui-table-row>
                                `,
                              )}
                            </uui-table>
                          `
                        : html`<p class="hint">No component SKUs added to this bundle yet.</p>`}

                      ${this.canWrite
                        ? html`
                            <div class="add-row">
                              <uui-input
                                label="Component Variant Product ID"
                                placeholder="Variant Product GUID..."
                                .value=${this._newComponentId}
                                @input=${(e: Event) => (this._newComponentId = (e.target as HTMLInputElement).value)}
                              ></uui-input>
                              <uui-button
                                look="secondary"
                                label="Add Component by ID"
                                @click=${() => this._addComponentById(this._newComponentId)}
                              >
                                Add Component
                              </uui-button>
                            </div>
                            <div class="add-row">
                              <uui-input
                                label="Search products"
                                placeholder="Search catalog to pick component..."
                                .value=${this._searchTerm}
                                @input=${(e: Event) => (this._searchTerm = (e.target as HTMLInputElement).value)}
                              ></uui-input>
                              <uui-button
                                look="secondary"
                                label="Search"
                                @click=${() => void this._searchProducts()}
                              >
                                Search
                              </uui-button>
                            </div>
                            ${this._searchResults.length > 0
                              ? html`
                                  <div class="results">
                                    ${this._searchResults.map(
                                      (r) => html`
                                        <uui-button
                                          compact
                                          look="outline"
                                          label="Add ${r.name}"
                                          @click=${() => this._addComponentById(r.productId, r.name, r.sku)}
                                        >
                                          + ${r.name}${r.sku ? ` (${r.sku})` : ""}
                                        </uui-button>
                                      `,
                                    )}
                                  </div>
                                `
                              : nothing}
                          `
                        : nothing}
                    `
                  : nothing}

                ${this.canWrite
                  ? html`
                      <div>
                        <uui-button
                          look="primary"
                          color="positive"
                          label="Save Bundle Configuration"
                          ?disabled=${this._isSaving}
                          @click=${() => void this._save()}
                        >
                          ${this._isSaving ? "Saving..." : "Save Bundle Configuration"}
                        </uui-button>
                      </div>
                    `
                  : nothing}
              </div>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = css`
    :host { display: block; }
    .stack { display: flex; flex-direction: column; gap: var(--uui-size-space-4); }
    .row { display: flex; justify-content: space-between; align-items: flex-end; gap: var(--uui-size-space-4); flex-wrap: wrap; }
    .row label { display: flex; flex-direction: column; gap: 4px; font-size: var(--uui-type-small-size); font-weight: 600; }
    select { padding: 6px 10px; border: 1px solid var(--uui-color-border); border-radius: var(--uui-border-radius); background: var(--uui-color-surface); color: var(--uui-color-text); }
    .metrics { display: flex; gap: var(--uui-size-space-4); font-size: var(--uui-type-small-size); }
    .add-row { display: flex; gap: var(--uui-size-space-2); align-items: center; flex-wrap: wrap; }
    .results { display: flex; gap: 6px; flex-wrap: wrap; }
    .hint { color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); margin: 0; }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-bundle-panel": MerchelloProductBundlePanelElement;
  }
}
