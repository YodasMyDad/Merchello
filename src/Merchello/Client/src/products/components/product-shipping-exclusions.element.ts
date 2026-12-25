import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { ShippingOptionExclusionDto } from "@products/types/product.types.js";
import { localizeTerm } from "@localization/utils/localize.js";

// ============================================
// Event Types
// ============================================

/** Event detail for shipping exclusions change */
export interface ShippingExclusionsChangeDetail {
  excludedShippingOptionIds: string[];
  /** The option the user toggled */
  optionId: string;
  isExcluded: boolean;
}

// ============================================
// Component
// ============================================

/**
 * Shared component for managing shipping option exclusions.
 * Used in the Shipping Tab of both product-detail (bulk mode) and variant-detail (individual mode).
 *
 * @fires shipping-exclusions-change - Fired when exclusion selection changes
 */
@customElement("merchello-product-shipping-exclusions")
export class MerchelloProductShippingExclusionsElement extends UmbElementMixin(LitElement) {
  /** Available shipping options with exclusion status */
  @property({ type: Array }) shippingOptions: ShippingOptionExclusionDto[] = [];

  /** When true, shows inherited exclusions as read-only */
  @property({ type: Boolean }) variantMode = false;

  /** IDs of exclusions inherited from ProductRoot (read-only in variant mode) */
  @property({ type: Array }) inheritedExclusionIds: string[] = [];

  /** When true, shows message to save product first */
  @property({ type: Boolean }) isNewProduct = false;

  /** Disables all checkboxes */
  @property({ type: Boolean }) disabled = false;

  // ============================================
  // Event Handlers
  // ============================================

  private _handleExclusionToggle(optionId: string, checked: boolean): void {
    const currentExclusions = this.shippingOptions
      .filter((o) => o.isExcluded)
      .map((o) => o.id);

    const newExclusions = checked
      ? [...currentExclusions, optionId]
      : currentExclusions.filter((id) => id !== optionId);

    this.dispatchEvent(
      new CustomEvent<ShippingExclusionsChangeDetail>("shipping-exclusions-change", {
        detail: { excludedShippingOptionIds: newExclusions, optionId, isExcluded: checked },
        bubbles: true,
        composed: true,
      })
    );
  }

  // ============================================
  // Render Methods
  // ============================================

  override render() {
    // Handle new/unsaved product state
    if (this.isNewProduct) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloProducts_shippingExclusions", "Shipping Exclusions")}>
          <div class="empty-state">
            <uui-icon name="icon-info"></uui-icon>
            <p>
              ${localizeTerm(
                this,
                "merchelloProducts_saveBeforeShippingExclusions",
                "Save the product before configuring shipping exclusions.",
              )}
            </p>
          </div>
        </uui-box>
      `;
    }

    // Handle no shipping options available
    if (this.shippingOptions.length === 0) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloProducts_shippingExclusions", "Shipping Exclusions")}>
          <div class="empty-state">
            <uui-icon name="icon-truck"></uui-icon>
            <p>${localizeTerm(this, "merchelloProducts_noShippingOptionsAvailable", "No shipping options available.")}</p>
            <p class="hint">
              ${localizeTerm(
                this,
                "merchelloProducts_assignWarehousesHint",
                "Assign warehouses with shipping options configured on the Details tab.",
              )}
            </p>
          </div>
        </uui-box>
      `;
    }

    const excludedCount = this.shippingOptions.filter((o) => o.isExcluded).length;

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloProducts_shippingExclusions", "Shipping Exclusions")}>
        <p class="description">
          ${localizeTerm(
            this,
            "merchelloProducts_checkOptionsToExclude",
            "Check options to exclude them from checkout.",
          )}
          ${excludedCount > 0
            ? html`<span class="excluded-count">
                ${localizeTerm(this, "merchelloProducts_excludedCount", "%0% excluded", excludedCount)}
              </span>`
            : html`<span class="all-available">
                ${localizeTerm(this, "merchelloProducts_allOptionsAvailable", "All options available")}
              </span>`}
        </p>

        ${this.variantMode && this.inheritedExclusionIds.length > 0
          ? this._renderInheritedNote()
          : nothing}

        <div class="option-list">
          ${this.shippingOptions.map((option) => this._renderOption(option))}
        </div>
      </uui-box>
    `;
  }

  private _renderInheritedNote(): unknown {
    return html`
      <div class="inherited-note">
        <uui-icon name="icon-info"></uui-icon>
        <span>
          ${localizeTerm(
            this,
            "merchelloProducts_inheritedExclusionsNote",
            "Some exclusions are inherited from the product level and cannot be changed here.",
          )}
        </span>
      </div>
    `;
  }

  private _formatDeliveryWindow(option: ShippingOptionExclusionDto): string | null {
    if (option.isNextDay) {
      return localizeTerm(this, "merchelloShipping_nextDay", "Next Day");
    }
    if (option.daysFrom != null && option.daysTo != null) {
      if (option.daysFrom === option.daysTo) {
        return option.daysFrom === 1
          ? localizeTerm(this, "merchelloShipping_daySingular", "%0% day", option.daysFrom)
          : localizeTerm(this, "merchelloShipping_dayPlural", "%0% days", option.daysFrom);
      }
      return localizeTerm(this, "merchelloShipping_daysRange", "%0%–%1% days", option.daysFrom, option.daysTo);
    }
    return null;
  }

  private _renderOption(option: ShippingOptionExclusionDto): unknown {
    const isInherited = this.inheritedExclusionIds.includes(option.id);
    const hasPartialState = option.isPartiallyExcluded && !this.variantMode;
    const optionName = option.name ?? localizeTerm(this, "merchelloProducts_unnamed", "Unnamed");
    const warehouseName = option.warehouseName ?? localizeTerm(this, "merchelloProducts_unknownWarehouse", "Unknown warehouse");
    const deliveryWindow = this._formatDeliveryWindow(option);
    const metaParts: string[] = [warehouseName];
    if (option.providerKey && option.providerKey !== "flat-rate") {
      metaParts.push(option.providerKey);
    }
    if (deliveryWindow) {
      metaParts.push(deliveryWindow);
    }
    if (option.destinationSummary) {
      metaParts.push(option.destinationSummary);
    }
    const metaText = metaParts.join(" · ");
    const checkboxLabel = metaText ? `${optionName} — ${metaText}` : optionName;

    return html`
      <div class="option-item ${isInherited ? "inherited" : ""} ${hasPartialState ? "partial" : ""}">
        <uui-checkbox
          label=${checkboxLabel}
          ?checked=${option.isExcluded || option.isPartiallyExcluded}
          .indeterminate=${hasPartialState}
          ?disabled=${this.disabled || isInherited}
          @change=${(e: Event) =>
            this._handleExclusionToggle(option.id, (e.target as HTMLInputElement).checked)}>
          <span class="option-label">
            <span class="option-name">${optionName}</span>
            <span class="option-meta">
              ${metaText}
              ${hasPartialState
                ? html` ·
                    <em class="partial-count">
                      ${localizeTerm(
                        this,
                        "merchelloProducts_variantsExcludedRatio",
                        "%0%/%1% variants excluded",
                        option.excludedVariantCount,
                        option.totalVariantCount,
                      )}
                    </em>`
                : nothing}
            </span>
          </span>
        </uui-checkbox>
        <div class="badges">
          ${option.isEnabled === false
            ? html`<span class="status-pill status-pill--default">
                ${localizeTerm(this, "merchelloCommon_disabled", "Disabled")}
              </span>`
            : nothing}
          ${isInherited
            ? html`<span class="status-pill status-pill--default">
                ${localizeTerm(this, "merchelloProducts_inherited", "Inherited")}
              </span>`
            : nothing}
          ${hasPartialState
            ? html`<span class="status-pill status-pill--warning">
                ${localizeTerm(this, "merchelloProducts_mixed", "Mixed")}
              </span>`
            : nothing}
        </div>
      </div>
    `;
  }

  // ============================================
  // Styles
  // ============================================

  static override readonly styles = css`
    :host {
      display: block;
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    .description {
      margin: 0 0 var(--uui-size-space-4) 0;
      color: var(--uui-color-text-alt);
    }

    .excluded-count {
      color: var(--uui-color-danger);
      font-weight: 500;
    }

    .all-available {
      color: var(--uui-color-positive);
    }

    .empty-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-5);
      text-align: center;
      color: var(--uui-color-text-alt);
    }

    .empty-state uui-icon {
      font-size: 32px;
    }

    .empty-state p {
      margin: 0;
    }

    .hint {
      font-size: 0.875rem;
    }

    .option-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .option-item {
      display: flex;
      align-items: center;
      justify-content: space-between;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
    }

    .option-item.inherited {
      background: var(--uui-color-surface-alt);
      opacity: 0.7;
    }

    .option-item.partial {
      border-color: var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--uui-color-warning) 8%, var(--uui-color-surface));
    }

    .partial-count {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .option-label {
      display: flex;
      flex-direction: column;
      gap: 2px;
    }

    .option-name {
      font-weight: 500;
    }

    .option-meta {
      font-size: 0.8rem;
      color: var(--uui-color-text-alt);
    }

    .inherited-note {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      color: var(--uui-color-text);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      margin-bottom: var(--uui-size-space-4);
      font-size: 0.875rem;
    }

    .inherited-note uui-icon {
      flex-shrink: 0;
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .badges {
      display: flex;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }

    .status-pill {
      display: inline-flex;
      align-items: center;
      padding: 2px 8px;
      border-radius: 999px;
      font-size: 0.75rem;
      font-weight: 600;
      line-height: 1.4;
    }

    .status-pill--default {
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
    }

    .status-pill--warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }
  `;
}

export default MerchelloProductShippingExclusionsElement;

// ============================================
// Type Declarations
// ============================================

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-shipping-exclusions": MerchelloProductShippingExclusionsElement;
  }
}
