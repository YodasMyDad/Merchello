import { LitElement, css, html, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import { MerchelloApi } from "@api/merchello-api.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { ProductBundleConfigDto } from "@subscriptions/types/subscription.types.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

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
  @state() private _loadError: string | null = null;
  @state() private _isLoading = false;
  @state() private _isSaving = false;
  @state() private _isBundle = false;
  @state() private _fulfilmentMode: 0 | 1 = 0;
  @state() private _components: DraftBundleComponent[] = [];

  #notificationContext?: UmbNotificationContext;
  #modalManager?: UmbModalManagerContext;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (ctx) => {
      this.#modalManager = ctx;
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
    // What is on screen belongs to the previous product or load, and must never be saved for this one
    this._config = null;
    this._loadError = null;
    this._isBundle = false;
    this._fulfilmentMode = 0;
    this._components = [];
    this._isLoading = true;
    const { data, error } = await MerchelloApi.getProductBundleConfig(activeId);
    if (!this.isConnected || this._activeProductId !== activeId) return;
    this._isLoading = false;
    if (error || !data) {
      this._loadError =
        error?.message || localizeTerm(this, "merchelloCommon_failedToLoad", "Failed to load data");
      return;
    }

    this._showConfig(data);
  }

  private _showConfig(data: ProductBundleConfigDto): void {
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

  private async _openComponentPicker(): Promise<void> {
    if (!this.#modalManager || !this.canWrite) return;
    const storeSettings = await getStoreSettings();
    const excludedIds = [
      this._activeProductId,
      ...this._components.map((c) => c.componentProductId),
    ].filter(Boolean);

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: storeSettings.currencySymbol || "$",
          currencyCode: storeSettings.currencyCode || "USD",
          selectRoots: false,
          propertyEditorMode: true,
          showAddons: false,
          excludeProductIds: excludedIds,
        },
      },
    });

    try {
      const value = await modal.onSubmit();
      const selections = value?.selections ?? [];
      for (const sel of selections) {
        this._addComponent(sel.productId, sel.name, sel.sku ?? "");
      }
    } catch {
      // User cancelled picker
    }
  }

  private _addComponent(productId: string, name: string, sku: string): void {
    const id = productId.trim();
    if (!id || id.toLowerCase() === this._activeProductId.toLowerCase()) return;
    if (this._components.some((c) => c.componentProductId.toLowerCase() === id.toLowerCase())) return;
    this._components = [
      ...this._components,
      {
        componentProductId: id,
        componentName: name || localizeTerm(this, "merchelloProducts_columnProduct", "Product"),
        componentSku: sku || "",
        quantity: 1,
        isOptional: false,
        priceAdjustment: null,
      },
    ];
  }

  private _removeComponent(idx: number): void {
    this._components = this._components.filter((_, i) => i !== idx);
  }

  private _updateComponent(idx: number, patch: Partial<DraftBundleComponent>): void {
    this._components = this._components.map((c, i) => (i === idx ? { ...c, ...patch } : c));
  }

  private async _save(): Promise<void> {
    const activeId = this._activeProductId;
    if (!activeId || !this.canWrite || this._isSaving || !this._config) return;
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
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToSaveBundle", "Failed to save bundle"),
          message: error.message,
        },
      });
      return;
    }

    // Staff may have opened another variant while this one was saved
    if (data && this._activeProductId === activeId) {
      this._showConfig(data);
    }
    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_bundleSaved", "Bundle saved"),
        message: localizeTerm(this, "merchelloProducts_bundleConfigurationUpdated", "Bundle configuration updated."),
      },
    });
  }

  override render() {
    if (!this._activeProductId) return nothing;

    const variantFallback = localizeTerm(this, "merchelloProducts_variant", "Variant");
    const variantOptions = this.variants.map((v) => ({
      name: `${v.name || v.sku || variantFallback}${v.sku && v.name ? ` (${v.sku})` : ""}`,
      value: v.id,
      selected: v.id.toLowerCase() === this._activeProductId.toLowerCase(),
    }));

    const fulfilmentModeOptions = [
      {
        name: localizeTerm(
          this,
          "merchelloProducts_bundleModePrePackedFull",
          "Pre-Packed (Bundle tracks its own SKU inventory)",
        ),
        value: "0",
        selected: this._fulfilmentMode === 0,
      },
      {
        name: localizeTerm(
          this,
          "merchelloProducts_bundleModeExplodeFull",
          "Explode Components (Dynamic floor stock & atomic component deduction)",
        ),
        value: "1",
        selected: this._fulfilmentMode === 1,
      },
    ];

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloProducts_bundleHeadline", "Product Bundle & Kit Configuration")}>
        ${this.variants.length > 1
          ? html`
              <div class="field variant-selector">
                <label>${localizeTerm(this, "merchelloProducts_variant", "Variant")}</label>
                <uui-select
                  label=${localizeTerm(this, "merchelloProducts_bundleVariant", "Bundle variant")}
                  .options=${variantOptions}
                  @change=${(e: Event) => this._handleVariantChange((e.target as HTMLSelectElement).value)}
                ></uui-select>
              </div>
            `
          : nothing}
        ${this._isLoading
          ? html`<uui-loader></uui-loader>`
          : this._loadError
          ? html`
              <div class="load-error" role="alert">
                <p>${this._loadError}</p>
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                  @click=${() => void this._loadBundleConfig()}
                >
                  ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
                </uui-button>
              </div>
            `
          : html`
              <div class="stack">
                <uui-toggle
                  label=${localizeTerm(this, "merchelloProducts_isBundleToggle", "This product is a Bundle / Kit")}
                  .checked=${this._isBundle}
                  ?disabled=${!this.canWrite}
                  @change=${(e: Event) => {
                    this._isBundle = (e.target as HTMLInputElement).checked;
                  }}
                ></uui-toggle>

                ${this._isBundle
                  ? html`
                      <div class="row">
                        <div class="field mode-field">
                          <label>${localizeTerm(this, "merchelloProducts_inventoryFulfilmentMode", "Inventory & Fulfilment Mode")}</label>
                          ${this.canWrite
                            ? html`
                                <uui-select
                                  label=${localizeTerm(
                                    this,
                                    "merchelloProducts_inventoryFulfilmentMode",
                                    "Inventory & Fulfilment Mode",
                                  )}
                                  .options=${fulfilmentModeOptions}
                                  @change=${(e: Event) => {
                                    this._fulfilmentMode =
                                      Number((e.target as HTMLSelectElement).value) === 1 ? 1 : 0;
                                  }}
                                ></uui-select>
                              `
                            : html`
                                <uui-tag look="secondary">
                                  ${this._fulfilmentMode === 1
                                    ? localizeTerm(this, "merchelloProducts_bundleModeExplode", "Explode Components")
                                    : localizeTerm(this, "merchelloProducts_bundleModePrePacked", "Pre-Packed")}
                                </uui-tag>
                              `}
                        </div>
                        ${this._config
                          ? html`
                              <div class="metrics">
                                <span>
                                  ${localizeTerm(this, "merchelloProducts_componentCogsLabel", "Component COGS:")}
                                  <strong>${formatCurrency(this._config.computedComponentCogs)}</strong>
                                </span>
                                ${this._config.computedAvailableStock != null
                                  ? html`<span>
                                      ${localizeTerm(this, "merchelloProducts_availableFloorStockLabel", "Available Floor Stock:")}
                                      <strong>${this._config.computedAvailableStock}</strong>
                                    </span>`
                                  : nothing}
                              </div>
                            `
                          : nothing}
                      </div>

                      <div class="components-header">
                        <span class="section-label">
                          ${localizeTerm(
                            this,
                            "merchelloProducts_bundleComponentsHeading",
                            "Bundle Components (%0%)",
                            this._components.length,
                          )}
                        </span>
                        ${this.canWrite
                          ? html`
                              <uui-button
                                compact
                                look="secondary"
                                label=${localizeTerm(
                                  this,
                                  "merchelloProducts_selectComponentProducts",
                                  "Select Component Products",
                                )}
                                @click=${() => void this._openComponentPicker()}
                              >
                                <uui-icon name="icon-box"></uui-icon>
                                ${localizeTerm(
                                  this,
                                  "merchelloProducts_selectComponentProducts",
                                  "Select Component Products",
                                )}
                              </uui-button>
                            `
                          : nothing}
                      </div>

                      ${this._components.length > 0
                        ? html`
                            <div class="table-container">
                              <uui-table>
                              <uui-table-head>
                                <uui-table-head-cell>
                                  ${localizeTerm(this, "merchelloProducts_columnComponent", "Component")}
                                </uui-table-head-cell>
                                <uui-table-head-cell>
                                  ${localizeTerm(this, "merchelloProducts_columnQty", "Qty")}
                                </uui-table-head-cell>
                                <uui-table-head-cell>
                                  ${localizeTerm(this, "merchelloCommon_optional", "Optional")}
                                </uui-table-head-cell>
                                <uui-table-head-cell>
                                  ${localizeTerm(this, "merchelloProducts_priceAdjustment", "Price Adjustment")}
                                </uui-table-head-cell>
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
                                        label=${localizeTerm(this, "merchelloCommon_quantity", "Quantity")}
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
                                        aria-label=${localizeTerm(this, "merchelloCommon_optional", "Optional")}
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
                                        label=${localizeTerm(this, "merchelloProducts_priceAdjustment", "Price Adjustment")}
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
                                              look="outline"
                                              color="danger"
                                              label=${localizeTerm(this, "merchelloProducts_removeComponent", "Remove component")}
                                              @click=${() => this._removeComponent(idx)}
                                            >
                                              ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                                            </uui-button>
                                          </uui-table-cell>
                                        `
                                      : nothing}
                                  </uui-table-row>
                                `,
                              )}
                              </uui-table>
                            </div>
                          `
                        : html`<p class="hint">
                            ${localizeTerm(
                              this,
                              "merchelloProducts_noBundleComponentsHint",
                              'No component products added yet. Click "Select Component Products" above to pick variants from your catalogue.',
                            )}
                          </p>`}
                      ${this._config?.hiddenComponentCount
                        ? html`<p class="hint">
                            ${localizeTerm(
                              this,
                              "merchelloProducts_bundleHiddenParts",
                              "Parts that this store does not list: %0%. They stay in the bundle when you save. To see and change them, select “All Stores”.",
                              this._config.hiddenComponentCount,
                            )}
                          </p>`
                        : nothing}
                    `
                  : nothing}

                ${this.canWrite
                  ? html`
                      <div>
                        <uui-button
                          look="primary"
                          color="positive"
                          label=${localizeTerm(this, "merchelloProducts_saveBundleConfiguration", "Save Bundle Configuration")}
                          .state=${this._isSaving ? "waiting" : undefined}
                          ?disabled=${this._isSaving}
                          @click=${() => void this._save()}
                        >
                          ${localizeTerm(this, "merchelloProducts_saveBundleConfiguration", "Save Bundle Configuration")}
                        </uui-button>
                      </div>
                    `
                  : nothing}
              </div>
            `}
      </uui-box>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    css`
      :host { display: block; }
      .stack { display: flex; flex-direction: column; gap: var(--uui-size-space-4); }
      .variant-selector { margin-bottom: var(--uui-size-space-3); max-width: 380px; }
      .row { display: flex; justify-content: space-between; align-items: flex-end; gap: var(--uui-size-space-4); flex-wrap: wrap; }
      .field { display: flex; flex-direction: column; gap: 4px; }
      .field label, .section-label { font-size: var(--uui-type-small-size); font-weight: 600; color: var(--uui-color-text); }
      .field uui-select { width: 100%; }
      .mode-field { flex: 1; min-width: 280px; max-width: 520px; }
      .metrics { display: flex; gap: var(--uui-size-space-4); font-size: var(--uui-type-small-size); }
      .components-header { display: flex; align-items: center; justify-content: space-between; gap: var(--uui-size-space-3); }
      .load-error { display: flex; flex-direction: column; align-items: flex-start; gap: var(--uui-size-space-3); }
      .load-error p { color: var(--uui-color-danger); margin: 0; }
      .hint { color: var(--uui-color-text-alt); font-size: var(--uui-type-small-size); margin: 0; }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-bundle-panel": MerchelloProductBundlePanelElement;
  }
}
