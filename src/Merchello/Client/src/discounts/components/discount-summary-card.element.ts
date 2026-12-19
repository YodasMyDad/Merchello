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
  getDiscountCategoryLabel,
} from "@discounts/types/discount.types.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { formatCurrency, formatNumber } from "@shared/utils/formatting.js";
import { getCurrencyCode, getCurrencySymbol, subscribeStoreSettings } from "@api/store-settings.js";
import {
  getActiveBackofficeLocale,
  localizeStatusLabel,
  localizeTerm,
} from "@localization/utils/localize.js";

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
      let label: string;
      if (this.discount.valueType === DiscountValueType.Percentage) {
        label = localizeTerm(
          this,
          "merchelloDiscounts_summaryShippingPercentOff",
          "%0% off shipping",
          `${formatNumber(this.discount.value ?? 0, 2)}%`,
        );
      } else if (this.discount.valueType === DiscountValueType.FixedAmount) {
        label = localizeTerm(
          this,
          "merchelloDiscounts_summaryShippingFixedOff",
          "%0% off shipping",
          formatCurrency(this.discount.value ?? 0, this._currencyCode, this._currencySymbol),
        );
      } else {
        label = localizeTerm(this, "merchelloDiscounts_categoryFreeShipping", "Free shipping");
      }
      if (this.discount.maxDiscountAmount && this.discount.maxDiscountAmount > 0) {
        return localizeTerm(
          this,
          "merchelloDiscounts_summaryValueWithCap",
          "%0% (max %1%)",
          label,
          formatCurrency(this.discount.maxDiscountAmount, this._currencyCode, this._currencySymbol),
        );
      }
      return label;
    }

    if (this.discount.category === DiscountCategory.BuyXGetY && this.discount.buyXGetYConfig) {
      const cfg = this.discount.buyXGetYConfig;
      const buyText =
        cfg.buyTriggerType === BuyXTriggerType.MinimumPurchaseAmount
          ? localizeTerm(
              this,
              "merchelloDiscounts_summarySpend",
              "Spend %0%",
              formatCurrency(cfg.buyTriggerValue ?? 0, this._currencyCode, this._currencySymbol),
            )
          : localizeTerm(
              this,
              "merchelloDiscounts_summaryBuy",
              "Buy %0%",
              formatNumber(cfg.buyTriggerValue ?? 1, 0),
            );
      const getReward =
        cfg.getValueType === DiscountValueType.Free
          ? localizeTerm(this, "merchelloDiscounts_summaryFreeLower", "free")
          : cfg.getValueType === DiscountValueType.Percentage
            ? localizeTerm(this, "merchelloDiscounts_summaryAmountOff", "%0% off", `${formatNumber(cfg.getValue ?? 0, 2)}%`)
            : localizeTerm(
                this,
                "merchelloDiscounts_summaryAmountOff",
                "%0% off",
                formatCurrency(cfg.getValue ?? 0, this._currencyCode, this._currencySymbol),
              );
      return localizeTerm(
        this,
        "merchelloDiscounts_summaryBuyGet",
        "%0%, get %1% %2%",
        buyText,
        formatNumber(cfg.getQuantity ?? 1, 0),
        getReward,
      );
    }

    if (this.discount.valueType === DiscountValueType.Free) {
      return localizeTerm(this, "merchelloDiscounts_summaryFreeFull", "Free (100% off)");
    }

    if (this.discount.valueType === DiscountValueType.Percentage) {
      const base = localizeTerm(
        this,
        "merchelloDiscounts_summaryAmountOff",
        "%0% off",
        `${formatNumber(this.discount.value ?? 0, 2)}%`,
      );
      return this.discount.maxDiscountAmount && this.discount.maxDiscountAmount > 0
        ? localizeTerm(
            this,
            "merchelloDiscounts_summaryValueWithCap",
            "%0% (max %1%)",
            base,
            formatCurrency(this.discount.maxDiscountAmount, this._currencyCode, this._currencySymbol),
          )
        : base;
    }

    if (this.discount.valueType === DiscountValueType.FixedAmount) {
      const base = localizeTerm(
        this,
        "merchelloDiscounts_summaryAmountOff",
        "%0% off",
        formatCurrency(this.discount.value ?? 0, this._currencyCode, this._currencySymbol),
      );
      return this.discount.maxDiscountAmount && this.discount.maxDiscountAmount > 0
        ? localizeTerm(
            this,
            "merchelloDiscounts_summaryValueWithCap",
            "%0% (max %1%)",
            base,
            formatCurrency(this.discount.maxDiscountAmount, this._currencyCode, this._currencySymbol),
          )
        : base;
    }

    return this.discount.formattedValue;
  }

  private _formatDate(isoString: string | null | undefined): string {
    if (!isoString) return localizeTerm(this, "merchelloDiscounts_notSet", "Not set");
    const date = new Date(normalizeUtcIsoString(isoString));
    if (Number.isNaN(date.getTime())) return localizeTerm(this, "merchelloDiscounts_notSet", "Not set");
    return date.toLocaleDateString(getActiveBackofficeLocale(this), {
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
    const statusLabel = localizeStatusLabel(this, this.discount.statusLabel, this.discount.statusColor);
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
            <span>${getDiscountCategoryLabel(this, this.discount.category, localizeTerm(this, "merchelloCommon_discount", "Discount"))}</span>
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
                  <span class="code-value">${this.discount.code || localizeTerm(this, "merchelloDiscounts_noCodeSet", "No code set")}</span>
                </div>
              `
            : html`
                <div class="automatic-badge">
                  <uui-icon name="icon-flash"></uui-icon>
                  <span>${localizeTerm(this, "merchelloDiscounts_methodAutomatic", "Automatic discount")}</span>
                </div>
              `}
        </div>

        <hr class="divider" />

        <!-- Summary Details -->
        <div class="summary-list">
          ${this._renderSummaryItem(localizeTerm(this, "merchelloCommon_value", "Value"), this._formatValue(), "icon-coin")}

          ${hasMinRequirement
            ? this._renderSummaryItem(
                localizeTerm(this, "merchelloDiscounts_minimum", "Minimum"),
                this.discount.requirementType === DiscountRequirementType.MinimumPurchaseAmount
                  ? localizeTerm(
                      this,
                      "merchelloDiscounts_minimumPurchaseSummary",
                      "%0% purchase",
                      formatCurrency(this.discount.requirementValue ?? 0, this._currencyCode, this._currencySymbol),
                    )
                  : (this.discount.requirementValue ?? 0) === 1
                    ? localizeTerm(
                        this,
                        "merchelloCommon_itemCountSingular",
                        "%0% item",
                        formatNumber(this.discount.requirementValue ?? 0, 0),
                      )
                    : localizeTerm(
                        this,
                        "merchelloCommon_itemCountPlural",
                        "%0% items",
                        formatNumber(this.discount.requirementValue ?? 0, 0),
                      ),
                "icon-shopping-basket"
              )
            : nothing}

          ${this._renderSummaryItem(
            localizeTerm(this, "merchelloDiscounts_usage", "Usage"),
            this.discount.totalUsageLimit
              ? `${formatNumber(this.discount.currentUsageCount, 0)} / ${formatNumber(this.discount.totalUsageLimit, 0)}`
              : this.discount.currentUsageCount === 1
                ? localizeTerm(
                    this,
                    "merchelloDiscounts_usageCountSingular",
                    "%0% use",
                    formatNumber(this.discount.currentUsageCount, 0),
                  )
                : localizeTerm(
                    this,
                    "merchelloDiscounts_usageCountPlural",
                    "%0% uses",
                    formatNumber(this.discount.currentUsageCount, 0),
                  ),
            "icon-users"
          )}

          ${this._renderSummaryItem(localizeTerm(this, "merchelloDiscounts_starts", "Starts"), this._formatDate(this.discount.startsAt), "icon-calendar")}

          ${this.discount.endsAt
            ? this._renderSummaryItem(localizeTerm(this, "merchelloDiscounts_ends", "Ends"), this._formatDate(this.discount.endsAt), "icon-calendar")
            : nothing}

          ${this.discount.maxDiscountAmount != null && this.discount.maxDiscountAmount > 0
            ? this._renderSummaryItem(
                localizeTerm(this, "merchelloDiscounts_maxDiscountCapSummaryLabel", "Max Discount Cap"),
                formatCurrency(this.discount.maxDiscountAmount, this._currencyCode),
                "icon-coin",
              )
            : nothing}

          ${this.discount.firstOrderOnly
            ? this._renderSummaryItem(
                localizeTerm(this, "merchelloDiscounts_firstOrderOnlySummaryLabel", "Eligibility"),
                localizeTerm(this, "merchelloDiscounts_firstOrderOnlyLabel", "First-order customers only"),
                "icon-user",
              )
            : nothing}

          ${this.discount.allowedChannels?.length
            ? this._renderSummaryItem(
                localizeTerm(this, "merchelloDiscounts_allowedChannelsLabel", "Allowed Sales Channels"),
                this.discount.allowedChannels
                  .map((ch) => {
                    const lower = ch.trim().toLowerCase();
                    if (lower === "web") return localizeTerm(this, "merchelloDiscounts_channelWeb", "Web Storefront");
                    if (lower === "ucp") return localizeTerm(this, "merchelloDiscounts_channelUcp", "UCP / Agentic Commerce");
                    if (lower === "draft") return localizeTerm(this, "merchelloDiscounts_channelDraft", "Draft Orders");
                    if (lower === "api") return localizeTerm(this, "merchelloDiscounts_channelApi", "Admin API");
                    if (lower === "pos") return localizeTerm(this, "merchelloDiscounts_channelPos", "Point of Sale (POS)");
                    return ch;
                  })
                  .join(", "),
                "icon-globe",
              )
            : nothing}

          ${this.discount.allowedMarketIds?.length
            ? this._renderSummaryItem(
                localizeTerm(this, "merchelloDiscounts_allowedMarketsLabel", "Allowed Markets"),
                localizeTerm(
                  this,
                  "merchelloDiscounts_marketsCountSummary",
                  "%0% market(s)",
                  this.discount.allowedMarketIds.length,
                ),
                "icon-map",
              )
            : nothing}
        </div>

        <hr class="divider" />

        <!-- Combinations -->
        <div class="combinations-section">
          <span class="section-label">${localizeTerm(this, "merchelloDiscounts_combinations", "Combinations")}</span>
          <div class="combinations-chips">
            ${this.discount.canCombineWithProductDiscounts
              ? html`<span class="combo-chip"><uui-icon name="icon-tags"></uui-icon> ${localizeTerm(this, "merchelloDiscounts_combinationProduct", "Product")}</span>`
              : nothing}
            ${this.discount.canCombineWithOrderDiscounts
              ? html`<span class="combo-chip"><uui-icon name="icon-receipt-dollar"></uui-icon> ${localizeTerm(this, "merchelloDiscounts_combinationOrder", "Order")}</span>`
              : nothing}
            ${this.discount.canCombineWithShippingDiscounts
              ? html`<span class="combo-chip"><uui-icon name="icon-truck"></uui-icon> ${localizeTerm(this, "merchelloCommon_shipping", "Shipping")}</span>`
              : nothing}
            ${!this.discount.canCombineWithProductDiscounts &&
            !this.discount.canCombineWithOrderDiscounts &&
            !this.discount.canCombineWithShippingDiscounts
              ? html`<span class="no-combinations">${localizeTerm(this, "merchelloDiscounts_cannotCombine", "Cannot combine with other discounts")}</span>`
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
