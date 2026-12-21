import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { UmbNotificationContext } from "@umbraco-cms/backoffice/notification";
import type { DiscountListItemDto } from "@discounts/types/discount.types.js";
import { DiscountMethod, getDiscountCategoryLabel } from "@discounts/types/discount.types.js";
import { formatRelativeDate } from "@shared/utils/formatting.js";
import { getDiscountDetailHref } from "@shared/utils/navigation.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

/** Event detail for discount click */
export interface DiscountClickEventDetail {
  discountId: string;
  discount: DiscountListItemDto;
}

/** Event detail for selection change */
export interface DiscountSelectionChangeEventDetail {
  selectedIds: string[];
}

/**
 * Reusable discount table component.
 *
 * @fires discount-click - Dispatched when a discount row is clicked.
 * @fires selection-change - Dispatched when selection changes.
 */
@customElement("merchello-discount-table")
export class MerchelloDiscountTableElement extends UmbElementMixin(LitElement) {
  /**
   * Array of discounts to display.
   */
  @property({ type: Array })
  discounts: DiscountListItemDto[] = [];

  /**
   * Enable row selection with checkboxes.
   */
  @property({ type: Boolean })
  selectable = false;

  /**
   * Currently selected discount IDs.
   */
  @property({ type: Array })
  selectedIds: string[] = [];

  /**
   * Make rows clickable (navigates to discount detail).
   */
  @property({ type: Boolean })
  clickable = true;

  @state()
  private _copiedCodeId: string | null = null;

  #notificationContext?: UmbNotificationContext;
  #copyTimer?: ReturnType<typeof setTimeout>;

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    if (this.#copyTimer) {
      clearTimeout(this.#copyTimer);
      this.#copyTimer = undefined;
    }
  }

  private async _handleCopyCode(e: Event, discount: DiscountListItemDto): Promise<void> {
    e.stopPropagation();
    if (!discount.code || !navigator.clipboard?.writeText) return;
    try {
      await navigator.clipboard.writeText(discount.code);
      this._copiedCodeId = discount.id;
      if (this.#copyTimer) clearTimeout(this.#copyTimer);
      this.#copyTimer = setTimeout(() => {
        this._copiedCodeId = null;
      }, 2000);
      this.#notificationContext?.peek("positive", {
        data: {
          headline: localizeTerm(this, "merchelloDiscounts_codeCopied", "Code copied"),
          message: localizeTerm(
            this,
            "merchelloDiscounts_codeCopiedMessage",
            "Discount code \"%0%\" copied to clipboard.",
            discount.code,
          ),
        },
      });
    } catch {
      this.#notificationContext?.peek("warning", {
        data: {
          headline: localizeTerm(this, "merchelloDiscounts_copyFailed", "Copy failed"),
          message: localizeTerm(this, "merchelloDiscounts_copyFailedMessage", "Unable to copy discount code."),
        },
      });
    }
  }

  private _getSelectedDiscountCount(): number {
    if (this.discounts.length === 0 || this.selectedIds.length === 0) return 0;

    const selected = new Set(this.selectedIds);
    return this.discounts.reduce((count, discount) => count + (selected.has(discount.id) ? 1 : 0), 0);
  }

  private _isAllDiscountsSelected(): boolean {
    return this.discounts.length > 0 && this._getSelectedDiscountCount() === this.discounts.length;
  }

  private _isPartiallySelected(): boolean {
    const selectedCount = this._getSelectedDiscountCount();
    return selectedCount > 0 && selectedCount < this.discounts.length;
  }

  private _handleSelectAll(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    const newSelection = checked ? this.discounts.map((d) => d.id) : [];
    this._dispatchSelectionChange(newSelection);
  }

  private _handleSelectDiscount(id: string, e: Event): void {
    e.stopPropagation();
    const checked = (e.target as HTMLInputElement).checked;
    const alreadySelected = this.selectedIds.includes(id);
    const newSelection = checked
      ? alreadySelected ? this.selectedIds : [...this.selectedIds, id]
      : this.selectedIds.filter((selectedId) => selectedId !== id);
    this._dispatchSelectionChange(newSelection);
  }

  private _dispatchSelectionChange(selectedIds: string[]): void {
    const detail: DiscountSelectionChangeEventDetail = { selectedIds: [...new Set(selectedIds)] };
    this.dispatchEvent(
      new CustomEvent("selection-change", {
        detail,
        bubbles: true,
        composed: true,
      })
    );
  }

  private _isAnchorClick(e: Event): boolean {
    const anchor = e
      .composedPath()
      .find(($elem): $elem is HTMLAnchorElement | SVGAElement => {
        const isSvgAnchor = typeof SVGAElement !== "undefined" && $elem instanceof SVGAElement;
        return $elem instanceof HTMLAnchorElement || isSvgAnchor;
      });

    return anchor !== undefined;
  }

  private _handleRowClick(e: Event, discount: DiscountListItemDto): void {
    if (!this.clickable) return;
    if (this._isAnchorClick(e)) return;

    const detail: DiscountClickEventDetail = { discountId: discount.id, discount };
    this.dispatchEvent(
      new CustomEvent("discount-click", {
        detail,
        bubbles: true,
        composed: true,
      })
    );
  }

  private _isInteractiveElement(e: Event): boolean {
    const interactiveTags = new Set(["A", "BUTTON", "UUI-BUTTON", "INPUT", "UUI-CHECKBOX", "SELECT", "UUI-SELECT"]);
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && interactiveTags.has(node.tagName));
  }

  private _handleRowKeydown(e: KeyboardEvent, discount: DiscountListItemDto): void {
    if (!this.clickable || (e.key !== "Enter" && e.key !== " ")) return;
    if (this._isInteractiveElement(e)) return;
    e.preventDefault();
    const detail: DiscountClickEventDetail = { discountId: discount.id, discount };
    this.dispatchEvent(
      new CustomEvent("discount-click", {
        detail,
        bubbles: true,
        composed: true,
      })
    );
  }

  private _getMethodIcon(method: DiscountMethod): string {
    return method === DiscountMethod.Automatic ? "icon-flash" : "icon-receipt-dollar";
  }

  private _formatUsage(discount: DiscountListItemDto): string {
    if (discount.totalUsageLimit) {
      return `${discount.currentUsageCount} / ${discount.totalUsageLimit}`;
    }
    return `${discount.currentUsageCount}`;
  }

  override render() {
    const allSelected = this._isAllDiscountsSelected();
    const partiallySelected = this._isPartiallySelected();

    return html`
      <div class="table-container">
        <uui-table>
          <uui-table-head>
            ${this.selectable
              ? html`
                  <uui-table-head-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
                    <uui-checkbox
                      label=${localizeTerm(this, "merchelloDiscounts_selectAll", "Select all discounts")}
                      aria-label=${localizeTerm(this, "merchelloDiscounts_selectAll", "Select all discounts")}
                      @change=${this._handleSelectAll}
                      .checked=${live(allSelected)}
                      .indeterminate=${live(partiallySelected)}
                      ?disabled=${this.discounts.length === 0}
                    >
                      <uui-visually-hidden>${localizeTerm(this, "merchelloDiscounts_selectAll", "Select all discounts")}</uui-visually-hidden>
                    </uui-checkbox>
                  </uui-table-head-cell>
                `
              : nothing}
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_name", "Name")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_type", "Type")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloDiscounts_method", "Method")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_value", "Value")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_status", "Status")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloDiscounts_usage", "Usage")}</uui-table-head-cell>
          <uui-table-head-cell>${localizeTerm(this, "merchelloCommon_created", "Created")}</uui-table-head-cell>
        </uui-table-head>

        ${this.discounts.map(
          (discount) => html`
            <uui-table-row
              class="${this.clickable ? 'clickable' : ''}"
              tabindex=${this.clickable ? "0" : nothing}
              @click=${(e: Event) => this._handleRowClick(e, discount)}
              @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, discount)}
            >
              ${this.selectable
                ? html`
                    <uui-table-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
                      <uui-checkbox
                        label=${localizeTerm(
                          this,
                          "merchelloDiscounts_selectDiscount",
                          "Select discount %0%",
                          discount.name || discount.id,
                        )}
                        aria-label=${localizeTerm(
                          this,
                          "merchelloDiscounts_selectDiscount",
                          "Select discount %0%",
                          discount.name || discount.id,
                        )}
                        .checked=${live(this.selectedIds.includes(discount.id))}
                        @change=${(e: Event) => this._handleSelectDiscount(discount.id, e)}
                        @click=${(e: Event) => e.stopPropagation()}
                      >
                        <uui-visually-hidden>
                          ${localizeTerm(
                            this,
                            "merchelloDiscounts_selectDiscount",
                            "Select discount %0%",
                            discount.name || discount.id,
                          )}
                        </uui-visually-hidden>
                      </uui-checkbox>
                    </uui-table-cell>
                  `
                : nothing}

              <uui-table-cell class="name-cell">
                <a href=${getDiscountDetailHref(discount.id)}>
                  ${discount.name}
                </a>
                ${discount.code
                  ? html`
                      <span class="code-group">
                        <span class="code">${discount.code}</span>
                        <uui-button
                          look="secondary"
                          compact
                          label=${localizeTerm(this, "merchelloDiscounts_copyCodeLabel", "Copy discount code %0%", discount.code)}
                          title=${localizeTerm(this, "merchelloDiscounts_copyCodeTitle", "Copy discount code")}
                          @click=${(e: Event) => void this._handleCopyCode(e, discount)}
                        >
                          <uui-icon name=${this._copiedCodeId === discount.id ? "icon-check" : "icon-documents"}></uui-icon>
                        </uui-button>
                      </span>
                    `
                  : nothing}
              </uui-table-cell>

              <uui-table-cell>
                ${getDiscountCategoryLabel(this, discount.category, discount.categoryLabel)}
              </uui-table-cell>

              <uui-table-cell class="method-cell">
                <uui-icon name="${this._getMethodIcon(discount.method)}"></uui-icon>
                ${discount.method === DiscountMethod.Automatic
                  ? localizeTerm(this, "merchelloDiscounts_methodAuto", "Auto")
                  : localizeTerm(this, "merchelloCommon_code", "Code")}
              </uui-table-cell>

              <uui-table-cell class="value-cell">
                ${discount.formattedValue}
              </uui-table-cell>

              <uui-table-cell>
                <span class="badge ${discount.statusColor}">
                  ${localizeStatusLabel(this, discount.statusLabel, discount.statusColor)}
                </span>
              </uui-table-cell>

              <uui-table-cell>
                ${this._formatUsage(discount)}
              </uui-table-cell>

              <uui-table-cell>
                ${formatRelativeDate(discount.dateCreated)}
              </uui-table-cell>
            </uui-table-row>
          `
        )}
        </uui-table>
      </div>
    `;
  }

  static override readonly styles = [
    badgeStyles,
    merchelloTableStyles,
    css`
      :host {
        display: block;
      }

      uui-table {
        width: 100%;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      uui-table-row.clickable:focus-visible {
        background: var(--uui-color-surface-emphasis);
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: -2px;
      }

      .checkbox-col {
        width: 40px;
      }

      .name-cell {
        font-weight: 500;
      }

      .name-cell a {
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .name-cell a:hover {
        text-decoration: underline;
        color: var(--uui-color-interactive-emphasis);
      }

      .code-group {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        margin-inline-start: var(--uui-size-space-2);
        vertical-align: middle;
      }

      .code {
        display: inline-block;
        padding: 2px 6px;
        background: var(--uui-color-surface-alt);
        border-radius: var(--uui-border-radius);
        font-size: var(--uui-type-small-size);
        font-family: monospace;
        color: var(--uui-color-text-alt);
      }

      .method-cell {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-1);
      }

      .value-cell {
        font-weight: 600;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-discount-table": MerchelloDiscountTableElement;
  }
}
