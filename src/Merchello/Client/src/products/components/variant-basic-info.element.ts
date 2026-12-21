import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { UmbPropertyDatasetElement, UmbPropertyValueData } from "@umbraco-cms/backoffice/property";
import type { ProductVariantDto } from "@products/types/product.types.js";
import { parseUtcTimestamp } from "@products/utils/validation.js";
import { getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { localizeTerm } from "@localization/utils/localize.js";

/**
 * Shared component for editing variant basic info fields.
 * Used by both product-detail (single-variant mode) and variant-detail.
 *
 * @fires variant-change - Fired when any field changes, with updated form data in detail
 */
@customElement("merchello-variant-basic-info")
export class MerchelloVariantBasicInfoElement extends UmbElementMixin(LitElement) {
  @property({ type: Object }) formData: Partial<ProductVariantDto> = {};
  @property({ type: Object }) fieldErrors: Record<string, string> = {};
  @property({ type: Boolean }) showVariantName = false;

  @state() private _pricesIncludeTax = false;
  #unsubscribeStoreSettings?: () => void;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._pricesIncludeTax = Boolean(settings.pricesIncludeTax);
    });
    void getStoreSettings().then((settings) => {
      if (this.isConnected) {
        this._pricesIncludeTax = Boolean(settings.pricesIncludeTax);
      }
    });
  }

  override disconnectedCallback(): void {
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
    super.disconnectedCallback();
  }

  private _dispatchVariantChange(updated: Partial<ProductVariantDto>): void {
    this.dispatchEvent(new CustomEvent("variant-change", { detail: updated, bubbles: true, composed: true }));
  }

  private _toPropertyValueMap(values: UmbPropertyValueData[]): Record<string, unknown> {
    const map: Record<string, unknown> = {};
    for (const value of values) {
      map[value.alias] = value.value;
    }
    return map;
  }

  private _getStringFromPropertyValue(value: unknown): string {
    return typeof value === "string" ? value : "";
  }

  private _getNumberFromPropertyValue(value: unknown, fallback = 0): number {
    if (typeof value === "number" && Number.isFinite(value)) return value;
    if (typeof value === "string") {
      const parsed = Number(value);
      return Number.isFinite(parsed) ? parsed : fallback;
    }
    return fallback;
  }

  private _getBooleanFromPropertyValue(value: unknown, fallback: boolean): boolean {
    if (typeof value === "boolean") return value;
    if (typeof value === "string") {
      if (value.toLowerCase() === "true") return true;
      if (value.toLowerCase() === "false") return false;
    }
    return fallback;
  }

  private _getNullableNumberFromPropertyValue(value: unknown): number | null {
    if (value === null || value === undefined || value === "") return null;
    if (typeof value === "number" && Number.isFinite(value)) return value;
    if (typeof value === "string") {
      const trimmed = value.trim();
      if (!trimmed) return null;
      const parsed = Number(trimmed);
      return Number.isFinite(parsed) ? parsed : null;
    }
    return null;
  }

  private _getDatasetValue(): UmbPropertyValueData[] {
    const values: UmbPropertyValueData[] = [
      { alias: "sku", value: this.formData.sku ?? "" },
      { alias: "gtin", value: this.formData.gtin ?? "" },
      { alias: "supplierSku", value: this.formData.supplierSku ?? "" },
      { alias: "hsCode", value: this.formData.hsCode ?? "" },
      { alias: "price", value: this.formData.price ?? 0 },
      { alias: "costOfGoods", value: this.formData.costOfGoods ?? 0 },
      { alias: "onSale", value: this.formData.onSale ?? false },
      { alias: "previousPrice", value: this.formData.previousPrice ?? "" },
      { alias: "availableForPurchase", value: this.formData.availableForPurchase ?? true },
      { alias: "canPurchase", value: this.formData.canPurchase ?? true },
      { alias: "isPreOrder", value: this.formData.isPreOrder ?? false },
    ];

    if (this.showVariantName) {
      values.unshift({ alias: "name", value: this.formData.name ?? "" });
    }

    return values;
  }

  private _handleDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const hasPreviousPrice = Object.prototype.hasOwnProperty.call(values, "previousPrice");

    const updated: Partial<ProductVariantDto> = {
      ...this.formData,
      ...(this.showVariantName ? { name: this._getStringFromPropertyValue(values.name) } : {}),
      sku: this._getStringFromPropertyValue(values.sku),
      gtin: this._getStringFromPropertyValue(values.gtin),
      supplierSku: this._getStringFromPropertyValue(values.supplierSku),
      hsCode: this._getStringFromPropertyValue(values.hsCode),
      price: this._getNumberFromPropertyValue(values.price, 0),
      costOfGoods: this._getNumberFromPropertyValue(values.costOfGoods, 0),
      onSale: this._getBooleanFromPropertyValue(values.onSale, false),
      availableForPurchase: this._getBooleanFromPropertyValue(values.availableForPurchase, true),
      canPurchase: this._getBooleanFromPropertyValue(values.canPurchase, true),
      isPreOrder: this._getBooleanFromPropertyValue(values.isPreOrder, false),
    };

    if (hasPreviousPrice) {
      updated.previousPrice = this._getNullableNumberFromPropertyValue(values.previousPrice);
    }

    if (!updated.onSale && (this.formData.saleStartUtc || this.formData.saleEndUtc)) {
      updated.saleStartUtc = null;
      updated.saleEndUtc = null;
    }

    this._dispatchVariantChange(updated);
  }

  private _formatDateTimeLocal(isoString: string | null | undefined): string {
    if (!isoString) return "";
    const normalized = /Z$|[+-]\d{2}:\d{2}$/i.test(isoString.trim()) ? isoString.trim() : `${isoString.trim()}Z`;
    const date = new Date(normalized);
    if (Number.isNaN(date.getTime())) return "";
    const year = date.getFullYear();
    const month = String(date.getMonth() + 1).padStart(2, "0");
    const day = String(date.getDate()).padStart(2, "0");
    const hours = String(date.getHours()).padStart(2, "0");
    const minutes = String(date.getMinutes()).padStart(2, "0");
    return `${year}-${month}-${day}T${hours}:${minutes}`;
  }

  private _handleSaleDateChange(field: "saleStartUtc" | "saleEndUtc", e: Event): void {
    const raw = (e.target as HTMLInputElement).value.trim();
    if (!raw) {
      this._dispatchVariantChange({
        ...this.formData,
        [field]: null,
      });
      return;
    }
    const parsed = new Date(raw);
    if (!Number.isNaN(parsed.getTime())) {
      this._dispatchVariantChange({
        ...this.formData,
        [field]: parsed.toISOString(),
      });
    }
  }

  private _clearSaleDate(field: "saleStartUtc" | "saleEndUtc"): void {
    this._dispatchVariantChange({
      ...this.formData,
      [field]: null,
    });
  }

  private _computeSalePreviewStatus(): "None" | "Scheduled" | "Active" | "Ended" | "Invalid" {
    if (!this.formData.onSale) return "None";
    const now = Date.now();
    const startMs = parseUtcTimestamp(this.formData.saleStartUtc);
    const endMs = parseUtcTimestamp(this.formData.saleEndUtc);
    if (Number.isFinite(startMs) && Number.isFinite(endMs) && endMs <= startMs) return "Invalid";
    if (Number.isFinite(startMs) && startMs > now) return "Scheduled";
    if (Number.isFinite(endMs) && endMs < now) return "Ended";
    return "Active";
  }

  private _renderSaleStatusSummary(): unknown {
    if (!this.formData.onSale) return nothing;
    const status = this._computeSalePreviewStatus();
    const price = this.formData.price ?? 0;
    const prev = this.formData.previousPrice ?? null;
    const pct = prev !== null && prev > price && prev > 0 ? Math.round(((prev - price) / prev) * 100) : null;
    const tagColor =
      status === "Active"
        ? "positive"
        : status === "Scheduled"
          ? "warning"
          : status === "Invalid"
            ? "danger"
            : "default";
    const label =
      status === "Invalid"
        ? localizeTerm(this, "merchelloProducts_saleStatusInvalidRange", "Invalid schedule")
        : status === "Scheduled"
          ? localizeTerm(this, "merchelloProducts_saleStatusScheduled", "Scheduled")
          : status === "Ended"
            ? prev !== null && prev > 0
              ? localizeTerm(this, "merchelloProducts_saleStatusEnded", "Ended (reverted to regular price)")
              : localizeTerm(this, "merchelloProducts_saleStatusEndedSimple", "Ended")
            : pct !== null
              ? localizeTerm(this, "merchelloProducts_saleStatusActivePercent", "Active (-%0%)", `${pct}%`)
              : localizeTerm(this, "merchelloProducts_saleStatusActive", "Active");

    return html`
      <div class="sale-status-row">
        <uui-tag color=${tagColor} look="secondary">${label}</uui-tag>
        ${status !== "Active" && status !== "Invalid" && prev !== null && prev > 0
          ? html`
              <span class="sale-status-hint">
                ${localizeTerm(
                  this,
                  "merchelloProducts_saleRegularPriceCharged",
                  "Shoppers currently see %0% outside the sale window.",
                  formatCurrency(prev),
                )}
              </span>
            `
          : nothing}
      </div>
    `;
  }

  private _formatReleaseDateForInput(): string {
    const raw = this.formData.expectedReleaseDateUtc;
    if (!raw) return "";
    const date = new Date(raw);
    if (Number.isNaN(date.getTime())) return "";
    return date.toISOString().slice(0, 10);
  }

  private _handleExpectedReleaseDateChange(e: Event): void {
    const raw = (e.target as HTMLInputElement).value.trim();
    const expectedReleaseDateUtc = raw ? `${raw}T00:00:00.000Z` : null;
    this._dispatchVariantChange({
      ...this.formData,
      expectedReleaseDateUtc,
    });
  }

  private _clearExpectedReleaseDate(): void {
    this._dispatchVariantChange({
      ...this.formData,
      expectedReleaseDateUtc: null,
    });
  }

  private _renderMarginSummary(): unknown {
    const price = this.formData.price ?? 0;
    const cost = this.formData.costOfGoods ?? 0;
    if (price <= 0 || cost <= 0) return nothing;

    const profit = price - cost;
    const marginPercent = (profit / price) * 100;
    const isNegative = profit < 0;

    return html`
      <div class="margin-summary ${isNegative ? "negative" : ""}">
        <span>
          <strong>${localizeTerm(this, "merchelloProducts_profitLabel", "Profit:")}</strong> ${formatCurrency(profit)}
        </span>
        <span class="margin-divider" aria-hidden="true">·</span>
        <span>
          <strong>${localizeTerm(this, "merchelloProducts_marginLabel", "Margin:")}</strong> ${formatNumber(marginPercent, 1)}%
        </span>
      </div>
    `;
  }

  override render() {
    const errorMessages = Object.values(this.fieldErrors).filter((error): error is string => !!error);

    return html`
      ${errorMessages.length > 0
        ? html`
            <div class="error-summary">
              ${errorMessages.map((message) => html`<div>${message}</div>`)}
            </div>
          `
        : nothing}

      <umb-property-dataset
        .value=${this._getDatasetValue()}
        @change=${this._handleDatasetChange}>
        <uui-box headline=${localizeTerm(this, "merchelloProducts_identification", "Identification")}>
          ${this.showVariantName
            ? html`
                <umb-property
                  alias="name"
                  label=${localizeTerm(this, "merchelloProducts_variantName", "Variant Name")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_variantNameDescription",
                    "If empty, generated from option values",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                  .config=${[{ alias: "maxChars", value: 500 }]}>
                </umb-property>
              `
            : nothing}

          <umb-property
            alias="sku"
            label=${localizeTerm(this, "merchelloCommon_sku", "SKU")}
            description=${localizeTerm(
              this,
              "merchelloProducts_skuDescription",
              "Stock Keeping Unit - unique product identifier",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            .config=${[{ alias: "maxChars", value: 150 }]}
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="gtin"
            label=${localizeTerm(this, "merchelloProducts_gtinBarcode", "GTIN/Barcode")}
            description=${localizeTerm(
              this,
              "merchelloProducts_gtinDescription",
              "Global Trade Item Number (EAN/UPC)",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            .config=${[{ alias: "maxChars", value: 150 }]}>
          </umb-property>

          <umb-property
            alias="supplierSku"
            label=${localizeTerm(this, "merchelloProducts_supplierSku", "Supplier SKU")}
            description=${localizeTerm(
              this,
              "merchelloProducts_supplierSkuDescription",
              "Your supplier's product code",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            .config=${[{ alias: "maxChars", value: 150 }]}>
          </umb-property>

          <umb-property
            alias="hsCode"
            label=${localizeTerm(this, "merchelloProducts_hsCode", "HS Code")}
            description=${localizeTerm(
              this,
              "merchelloProducts_hsCodeDescription",
              "Harmonised System code for customs/tariff classification",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            .config=${[{ alias: "maxChars", value: 10 }]}>
          </umb-property>
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_pricing", "Pricing")}>
          <umb-property
            alias="price"
            label=${localizeTerm(this, "merchelloCommon_price", "Price")}
            description=${this._pricesIncludeTax
              ? localizeTerm(
                  this,
                  "merchelloProducts_priceDescriptionIncTax",
                  "Customer-facing price (including tax)",
                )
              : localizeTerm(
                  this,
                  "merchelloProducts_priceDescription",
                  "Customer-facing price (excluding tax)",
                )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Decimal"
            .config=${[{ alias: "validationRange", value: { min: 0 } }, { alias: "step", value: 0.01 }]}
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="costOfGoods"
            label=${localizeTerm(this, "merchelloProducts_costOfGoods", "Cost of Goods")}
            description=${localizeTerm(
              this,
              "merchelloProducts_costOfGoodsDescription",
              "Your cost for profit margin calculation",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Decimal"
            .config=${[{ alias: "validationRange", value: { min: 0 } }, { alias: "step", value: 0.01 }]}>
          </umb-property>

          ${this._renderMarginSummary()}

          <umb-property
            alias="onSale"
            label=${localizeTerm(this, "merchelloProducts_onSale", "On Sale")}
            description=${localizeTerm(this, "merchelloProducts_onSaleDescription", "Enable sale pricing")}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
          </umb-property>

          ${(this.formData.onSale ?? false)
            ? html`
                ${this._renderSaleStatusSummary()}

                <umb-property
                  alias="previousPrice"
                  label=${localizeTerm(this, "merchelloProducts_previousPriceWas", "Previous Price (Was)")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_previousPriceDescription",
                    "Original regular price to show discount and charge outside any scheduled sale window",
                  )}
                  property-editor-ui-alias="Umb.PropertyEditorUi.Decimal"
                  .config=${[{ alias: "validationRange", value: { min: 0 } }, { alias: "step", value: 0.01 }]}>
                </umb-property>

                <umb-property-layout
                  label=${localizeTerm(this, "merchelloProducts_saleStartUtc", "Sale Start Date & Time")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_saleStartUtcDescription",
                    "Optional date/time when the sale price becomes active (leave blank to start immediately).",
                  )}>
                  <div slot="editor" class="release-date-column">
                    <div class="release-date-row">
                      <input
                        type="datetime-local"
                        class="datetime-input"
                        aria-label=${localizeTerm(this, "merchelloProducts_saleStartUtc", "Sale Start Date & Time")}
                        .value=${this._formatDateTimeLocal(this.formData.saleStartUtc)}
                        @change=${(e: Event) => this._handleSaleDateChange("saleStartUtc", e)}
                      />
                      ${this.formData.saleStartUtc
                        ? html`
                            <uui-button
                              look="secondary"
                              compact
                              label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                              @click=${() => this._clearSaleDate("saleStartUtc")}>
                              ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                            </uui-button>
                          `
                        : nothing}
                    </div>
                    <span class="sale-status-hint">
                      ${localizeTerm(this, "merchelloProducts_localTimeHint", "Uses your local browser time zone; stored in UTC.")}
                    </span>
                  </div>
                </umb-property-layout>

                <umb-property-layout
                  label=${localizeTerm(this, "merchelloProducts_saleEndUtc", "Sale End Date & Time")}
                  description=${localizeTerm(
                    this,
                    "merchelloProducts_saleEndUtcDescription",
                    "Optional date/time when the sale price automatically reverts to Previous Price.",
                  )}
                  ?invalid=${Boolean(this.fieldErrors?.saleEndUtc)}>
                  <div slot="editor" class="release-date-column">
                    <div class="release-date-row">
                      <input
                        type="datetime-local"
                        class="datetime-input ${this.fieldErrors?.saleEndUtc ? "invalid" : ""}"
                        aria-invalid=${this.fieldErrors?.saleEndUtc ? "true" : "false"}
                        aria-label=${localizeTerm(this, "merchelloProducts_saleEndUtc", "Sale End Date & Time")}
                        .value=${this._formatDateTimeLocal(this.formData.saleEndUtc)}
                        @change=${(e: Event) => this._handleSaleDateChange("saleEndUtc", e)}
                      />
                      ${this.formData.saleEndUtc
                        ? html`
                            <uui-button
                              look="secondary"
                              compact
                              label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                              @click=${() => this._clearSaleDate("saleEndUtc")}>
                              ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                            </uui-button>
                          `
                        : nothing}
                    </div>
                    ${this.fieldErrors?.saleEndUtc
                      ? html`<div class="field-error" role="alert">${this.fieldErrors.saleEndUtc}</div>`
                      : html`<span class="sale-status-hint">${localizeTerm(this, "merchelloProducts_localTimeHint", "Uses your local browser time zone; stored in UTC.")}</span>`}
                  </div>
                </umb-property-layout>
              `
            : nothing}
        </uui-box>

        <uui-box headline=${localizeTerm(this, "merchelloProducts_availability", "Availability")}>
          <umb-property
            alias="availableForPurchase"
            label=${localizeTerm(this, "merchelloProducts_visibleOnWebsite", "Visible on Website")}
            description=${localizeTerm(
              this,
              "merchelloProducts_visibleOnWebsiteDescription",
              "Show on storefront and allow adding to basket",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
          </umb-property>

          <umb-property
            alias="canPurchase"
            label=${localizeTerm(this, "merchelloProducts_allowPurchase", "Allow Purchase")}
            description=${localizeTerm(
              this,
              "merchelloProducts_allowPurchaseDescription",
              "Enable checkout (used for stock/inventory validation)",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
          </umb-property>

          <umb-property
            alias="isPreOrder"
            label=${localizeTerm(this, "merchelloProducts_preOrderToggle", "Pre-Order")}
            description=${localizeTerm(
              this,
              "merchelloProducts_preOrderDescription",
              "Mark this variant as a pre-order item and display Pre-Order messaging on the storefront and order confirmations.",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
          </umb-property>

          <umb-property-layout
            label=${localizeTerm(this, "merchelloProducts_expectedReleaseDate", "Expected Release / Restock Date")}
            description=${localizeTerm(
              this,
              "merchelloProducts_expectedReleaseDateDescription",
              "Optional expected ship date shown on product pages and confirmation emails for pre-orders and backordered items.",
            )}>
            <div slot="editor" class="release-date-row">
              <uui-input
                type="date"
                label=${localizeTerm(this, "merchelloProducts_expectedReleaseDate", "Expected Release / Restock Date")}
                .value=${this._formatReleaseDateForInput()}
                @change=${this._handleExpectedReleaseDateChange}>
              </uui-input>
              ${this.formData.expectedReleaseDateUtc
                ? html`
                    <uui-button
                      look="secondary"
                      compact
                      label=${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                      @click=${this._clearExpectedReleaseDate}>
                      ${localizeTerm(this, "merchelloCommon_clear", "Clear")}
                    </uui-button>
                  `
                : nothing}
            </div>
          </umb-property-layout>
        </uui-box>
      </umb-property-dataset>
    `;
  }

  static override readonly styles = css`
    :host {
      display: contents;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    uui-box + uui-box {
      margin-top: var(--uui-size-space-5);
    }

    .error-summary {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    umb-property uui-input,
    umb-property uui-textarea {
      width: 100%;
    }

    .margin-summary {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      margin-bottom: var(--uui-size-space-4);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
      font-variant-numeric: tabular-nums;
    }

    .margin-summary.negative {
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
      color: var(--uui-color-danger);
    }

    .margin-divider {
      color: var(--uui-color-text-alt);
    }

    .release-date-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .release-date-row uui-input {
      max-width: 220px;
    }

    .release-date-column {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .datetime-input {
      padding: 6px 10px;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font-family: inherit;
      font-size: var(--uui-type-default-size);
    }

    .datetime-input:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: 1px;
    }

    .datetime-input.invalid {
      border-color: var(--uui-color-danger);
    }

    .field-error {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-danger);
    }

    uui-tag[color="warning"] {
      --uui-color-warning: var(--merchello-color-warning-status-background, #8a6500);
      --uui-color-warning-contrast: #ffffff;
    }

    .sale-status-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-3);
    }

    .sale-status-hint {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }
  `;
}

export default MerchelloVariantBasicInfoElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-variant-basic-info": MerchelloVariantBasicInfoElement;
  }
}
