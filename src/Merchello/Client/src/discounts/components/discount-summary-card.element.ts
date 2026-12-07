import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { DiscountDetailDto } from "@discounts/types/discount.types.js";
import {
  BuyXTriggerType,
  DiscountCategory,
  DiscountMethod,
  DiscountRequirementType,
  DiscountValueType,
  DISCOUNT_CATEGORIES,
} from "@discounts/types/discount.types.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, subscribeStoreSettings } from "@api/store-settings.js";

function normalizeUtcIsoString(isoString: string): string {
  const trimmed = isoString.trim();
  if (/Z$|[+-]\d{2}:\d{2}$/i.test(trimmed)) {
    return trimmed;
  }
  return `${trimmed}Z`;
}

@customElement("merchello-discount-summary-card")
export class MerchelloDiscountSummaryCardElement extends UmbElementMixin(LitElement) {
  @property({ type: Object }) discount?: DiscountDetailDto;
  @property({ type: Boolean }) isNew = false;

  @state() private _currencyCode = getCurrencyCode();
  @state() private _currencySymbol = getCurrencySymbol();

  #unsubscribeSettings?: () => void;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribeSettings?.();
    this.#unsubscribeSettings = undefined;
  }

  private _getCategoryInfo(category: DiscountCategory): typeof DISCOUNT_CATEGORIES[number] | undefined {
    return DISCOUNT_CATEGORIES.find((c) => c.category === category);
  }

  private _formatValue(): string {
    if (!this.discount) return "";

    if (this.discount.category === DiscountCategory.FreeShipping) {
      return "Free shipping";
    }

    if (this.discount.category === DiscountCategory.BuyXGetY && this.discount.buyXGetYConfig) {
      const cfg = this.discount.buyXGetYConfig;
      const buyText =
        cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount
          ? `Spend ${formatCurrency(cfg.buyTriggerValue ?? 0, this._currencyCode, this._currencySymbol)}`
          : `Buy ${formatNumber(cfg.buyTriggerValue ?? 1, 0)}`;
      const getReward =
        cfg.getValueType === DiscountValueType.Free
          ? "free"
          : cfg.getValueType === DiscountValueType.Percentage
            ? `${formatNumber(cfg.getValue ?? 0, 2)}% off`
            : `${formatCurrency(cfg.getValue ?? 0, this._currencyCode, this._currencySymbol)} off`;
      return `${buyText}, get ${formatNumber(cfg.getQuantity ?? 1, 0)} ${getReward}`;
    }

    if (this.discount.valueType === DiscountValueType.Free) {
      return "Free (100% off)";
    }

    if (this.discount.valueType === DiscountValueType.Percentage) {
      return `${formatNumber(this.discount.value ?? 0, 2)}% off`;
    }

    if (this.discount.valueType === DiscountValueType.FixedAmount) {
      return `${formatCurrency(this.discount.value ?? 0, this._currencyCode, this._currencySymbol)} off`;
    }

    return this.discount.formattedValue;
  }

  private _formatDate(isoString: string | null | undefined): string {
    if (!isoString) return "Not set";
    const date = new Date(normalizeUtcIsoString(isoString));
    if (Number.isNaN(date.getTime())) return "Not set";
    return date.toLocaleDateString(undefined, {
      year: "numeric",
      month: "short",
      day: "numeric",
      hour: "2-digit",
      minute: "2-digit",
    });
  }

  private _renderSummaryItem(label: string, value: string | number | undefined | null, icon?: string): unknown {
    if (value === undefined || value === null || value === "") return nothing;

    return html`
      <div class="summary-item">
        ${icon ? html`<uui-icon name=${icon}></uui-icon>` : nothing}
        <div class="summary-item-content">
          <span class="summary-item-label">${label}</span>
          <span class="summary-item-value">${value}</span>
        </div>
      </div>
    `;
  }

  override render() {
    if (!this.discount) return nothing;

    const categoryInfo = this._getCategoryInfo(this.discount.category);
    const statusLabel = this.discount.statusLabel;
    const statusColor = this.discount.statusColor;
    const hasMinRequirement =
      this.discount.requirementType !== DiscountRequirementType.None &&
      this.discount.requirementValue !== null &&
      this.discount.requirementValue !== undefined;

    return html`
      <uui-box>
        <!-- Header with category icon -->
        <div class="card-header">
          <div class="category-badge">
            <uui-icon name=${categoryInfo?.icon ?? "icon-tag"}></uui-icon>
            <span>${categoryInfo?.label ?? "Discount"}</span>
          </div>
          ${!this.isNew
            ? html`<span class="badge ${statusColor}">${statusLabel}</span>`
            : nothing}
        </div>

        <!-- Code or Automatic badge -->
        <div class="method-section">
          ${this.discount.method === DiscountMethod.Code
            ? html`
                <div class="code-display">
                  <uui-icon name="icon-barcode"></uui-icon>
                  <span class="code-value">${this.discount.code || "No code set"}</span>
                </div>
              `
            : html`
                <div class="automatic-badge">
                  <uui-icon name="icon-flash"></uui-icon>
                  <span>Automatic discount</span>
                </div>
              `}
        </div>

        <hr class="divider" />

        <!-- Summary Details -->
        <div class="summary-list">
          ${this._renderSummaryItem("Value", this._formatValue(), "icon-coin")}

          ${hasMinRequirement
            ? this._renderSummaryItem(
                "Minimum",
                this.discount.requirementType === DiscountRequirementType.MinimumPurchaseAmount
                  ? `${formatCurrency(this.discount.requirementValue ?? 0, this._currencyCode, this._currencySymbol)} purchase`
                  : `${formatNumber(this.discount.requirementValue ?? 0, 0)} ${(this.discount.requirementValue ?? 0) === 1 ? "item" : "items"}`,
                "icon-shopping-basket"
              )
            : nothing}

          ${this._renderSummaryItem(
            "Usage",
            this.discount.totalUsageLimit
              ? `${formatNumber(this.discount.currentUsageCount, 0)} / ${formatNumber(this.discount.totalUsageLimit, 0)}`
              : `${formatNumber(this.discount.currentUsageCount, 0)} ${this.discount.currentUsageCount === 1 ? "use" : "uses"}`,
            "icon-users"
          )}

          ${this._renderSummaryItem("Starts", this._formatDate(this.discount.startsAt), "icon-calendar")}

          ${this.discount.endsAt
            ? this._renderSummaryItem("Ends", this._formatDate(this.discount.endsAt), "icon-calendar")
            : nothing}
        </div>

        <hr class="divider" />

        <!-- Combinations -->
        <div class="combinations-section">
          <span class="section-label">Combinations</span>
          <div class="combinations-chips">
            ${this.discount.canCombineWithProductDiscounts
              ? html`<span class="combo-chip"><uui-icon name="icon-tags"></uui-icon> Product</span>`
              : nothing}
            ${this.discount.canCombineWithOrderDiscounts
              ? html`<span class="combo-chip"><uui-icon name="icon-receipt-dollar"></uui-icon> Order</span>`
              : nothing}
            ${this.discount.canCombineWithShippingDiscounts
              ? html`<span class="combo-chip"><uui-icon name="icon-truck"></uui-icon> Shipping</span>`
              : nothing}
            ${!this.discount.canCombineWithProductDiscounts &&
            !this.discount.canCombineWithOrderDiscounts &&
            !this.discount.canCombineWithShippingDiscounts
              ? html`<span class="no-combinations">Cannot combine with other discounts</span>`
              : nothing}
          </div>
        </div>
      </uui-box>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    css`
      :host {
        display: block;
      }

      uui-box {
        --uui-box-default-padding: var(--uui-size-space-4);
      }

      .card-header {
        display: flex;
        justify-content: space-between;
        align-items: center;
        margin-bottom: var(--uui-size-space-3);
      }

      .category-badge {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        font-weight: 600;
        color: var(--uui-color-text);
      }

      .category-badge uui-icon {
        font-size: 1.2em;
      }

      .method-section {
        margin-bottom: var(--uui-size-space-3);
      }

      .code-display {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        border: 1px dashed var(--uui-color-border-emphasis);
      }

      .code-value {
        font-family: monospace;
        font-size: 1.1em;
        font-weight: 600;
        letter-spacing: 0.05em;
      }

      .automatic-badge {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        background: var(--uui-color-positive-standalone);
        color: var(--uui-color-positive-contrast);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
      }

      .divider {
        border: none;
        border-top: 1px solid var(--uui-color-border);
        margin: var(--uui-size-space-3) 0;
      }

      .summary-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .summary-item {
        display: flex;
        align-items: flex-start;
        gap: var(--uui-size-space-2);
      }

      .summary-item uui-icon {
        color: var(--uui-color-text-alt);
        margin-top: 2px;
      }

      .summary-item-content {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .summary-item-label {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .summary-item-value {
        font-weight: 500;
      }

      .section-label {
        display: block;
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        margin-bottom: var(--uui-size-space-2);
      }

      .combinations-section {
        margin-top: var(--uui-size-space-1);
      }

      .combinations-chips {
        display: flex;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .combo-chip {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        padding: 2px 8px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text);
      }

      .combo-chip uui-icon {
        color: var(--uui-color-positive);
      }

      .no-combinations {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }
    `,
  ];
}

export default MerchelloDiscountSummaryCardElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-discount-summary-card": MerchelloDiscountSummaryCardElement;
  }
}
