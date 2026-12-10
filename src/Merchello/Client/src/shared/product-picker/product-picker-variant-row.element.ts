import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { PickerVariant } from "@shared/product-picker/product-picker.types.js";
import { formatPrice } from "@shared/product-picker/product-picker.types.js";
import { getCurrencyCode, getCurrencySymbol } from "@api/store-settings.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import "@shared/components/product-image.element.js";

/**
 * Variant row component for the product picker.
 * Displays a single variant with checkbox, name, SKU, price, and eligibility status.
 *
 * Events:
 * - `select`: Fired when the checkbox is clicked (only if variant can be selected)
 */
@customElement("merchello-product-picker-variant-row")
export class MerchelloProductPickerVariantRowElement extends UmbElementMixin(LitElement) {
  @property({ type: Object })
  variant!: PickerVariant;

  @property({ type: Boolean })
  selected = false;

  @property({ type: String })
  currencySymbol = "";

  @property({ type: String })
  currencyCode = "";

  @property({ type: Boolean })
  showImage = true;

  private _handleClick(): void {
    if (!this.variant.canSelect) return;

    this.dispatchEvent(
      new CustomEvent("select", {
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleCheckboxChange(e: Event): void {
    e.stopPropagation();
    if (!this.variant.canSelect) return;

    this.dispatchEvent(
      new CustomEvent("select", {
        bubbles: true,
        composed: true,
      })
    );
  }

  private _renderImage() {
    return html`<merchello-product-image
      class="variant-image"
      .mediaKey=${this.variant.imageUrl}
      size="small"
      alt=${this.variant.name ?? ""}
    ></merchello-product-image>`;
  }

  private _renderName() {
    const displayName =
      this.variant.optionValuesDisplay ??
      this.variant.name ??
      localizeTerm(this, "merchelloCommon_default", "Default");
    return html`<span class="variant-name">${displayName}</span>`;
  }

  private _renderSku() {
    if (!this.variant.sku) return nothing;
    return html`<span class="variant-sku">${this.variant.sku}</span>`;
  }

  private _renderPrice() {
    return html`<span class="variant-price">${formatPrice(this.variant.price, this.currencySymbol || getCurrencySymbol(), this.currencyCode || getCurrencyCode())}</span>`;
  }

  /**
   * Renders stock status using backend-provided label and CSS class.
   * Backend is the single source of truth for stock status display.
   */
  private _renderStockStatus() {
    if (!this.variant.stockStatusLabel) return nothing;
    const countSuffix = this.variant.availableStock > 0 ? ` (${this.variant.availableStock})` : "";
    const statusLabel = localizeStatusLabel(
      this,
      this.variant.stockStatusLabel,
      this.variant.stockStatusCssClass,
    );
    return html`<span class="badge ${this.variant.stockStatusCssClass}">${statusLabel}${countSuffix}</span>`;
  }

  private _renderRegionStatus() {
    if (!this.variant.canShipToRegion) {
      return html`<span class="status blocked">${this.variant.regionMessage ?? localizeTerm(this, "merchelloShared_cannotShip", "Cannot ship")}</span>`;
    }
    return nothing;
  }

  private _renderBlockedReason() {
    if (!this.variant.canSelect && this.variant.blockedReason) {
      return html`
        <div class="blocked-overlay">
          <uui-icon name="icon-block"></uui-icon>
          <span>${this.variant.blockedReason}</span>
        </div>
      `;
    }
    return nothing;
  }

  override render() {
    const isBlocked = !this.variant.canSelect;

    return html`
      <div
        class="variant-row ${isBlocked ? "blocked" : ""} ${this.selected ? "selected" : ""}"
        @click=${this._handleClick}
        role="option"
        aria-selected=${this.selected}
        aria-disabled=${isBlocked}
      >
        <uui-checkbox
          .checked=${this.selected}
          ?disabled=${isBlocked}
          @click=${(e: Event) => e.stopPropagation()}
          @change=${this._handleCheckboxChange}
          aria-label=${localizeTerm(
            this,
            "merchelloShared_selectNamedItem",
            "Select %0%",
            this.variant.name || this.variant.sku || this.variant.id,
          )}
        ></uui-checkbox>

        ${this.showImage ? this._renderImage() : nothing}

        <div class="variant-info">
          <div class="variant-name-row">
            ${this._renderName()}
            ${this._renderSku()}
          </div>
          <div class="variant-meta">
            ${this._renderPrice()}
            ${this._renderStockStatus()}
            ${this._renderRegionStatus()}
          </div>
        </div>

        ${this._renderBlockedReason()}
      </div>
    `;
  }

  static override styles = css`
    :host {
      display: block;
    }

    .variant-row {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      cursor: pointer;
      position: relative;
      transition: background-color 0.15s ease;
    }

    .variant-row:hover:not(.blocked) {
      background-color: var(--uui-color-surface-emphasis);
    }

    .variant-row.selected {
      background-color: var(--uui-color-selected);
      color: var(--uui-color-selected-contrast);
    }

    .variant-row.selected .variant-sku,
    .variant-row.selected .variant-price,
    .variant-row.selected .status {
      color: var(--uui-color-selected-contrast);
    }

    .variant-row.blocked {
      opacity: 0.6;
      cursor: not-allowed;
    }

    uui-checkbox {
      flex-shrink: 0;
    }

    .variant-image {
      flex-shrink: 0;
    }

    .variant-info {
      flex: 1;
      min-width: 0;
    }

    .variant-name-row {
      display: flex;
      align-items: baseline;
      gap: var(--uui-size-space-2);
    }

    .variant-name {
      font-weight: 500;
      font-size: 0.875rem;
    }

    .variant-sku {
      font-size: 0.75rem;
      color: var(--uui-color-text-alt);
    }

    .variant-meta {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-1);
      font-size: 0.75rem;
    }

    .variant-price {
      font-weight: 500;
      color: var(--uui-color-text);
    }

    .status {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
    }

    .badge {
      display: inline-flex;
      align-items: center;
      padding: 0 var(--uui-size-space-2);
      border-radius: var(--uui-border-radius);
      font-size: 0.6875rem;
      font-weight: 500;
      text-transform: uppercase;
    }

    .status.blocked {
      color: var(--uui-color-danger);
    }

    .badge.badge-positive {
      background-color: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .badge.badge-warning {
      background-color: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .badge.badge-danger {
      background-color: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
    }

    .badge.badge-default {
      background-color: var(--uui-color-default-standalone);
      color: var(--uui-color-default-contrast);
    }

    .blocked-overlay {
      position: absolute;
      right: var(--uui-size-space-3);
      top: 50%;
      transform: translateY(-50%);
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: var(--uui-size-space-1) var(--uui-size-space-2);
      background-color: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      font-size: 0.6875rem;
      font-weight: 500;
    }

    .blocked-overlay uui-icon {
      font-size: 0.75rem;
    }
  `;
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-picker-variant-row": MerchelloProductPickerVariantRowElement;
  }
}
