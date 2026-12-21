import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type {
  OrderListItemDto,
  OrderColumnKey,
  OrderClickEventDetail,
  OrderSelectionChangeEventDetail,
  OrderSortBy,
  OrderSortDir,
  OrderSortChangeEventDetail,
} from "@orders/types/order.types.js";
import { ORDER_COLUMN_LABELS, DEFAULT_ORDER_COLUMNS } from "@orders/types/order.types.js";
import {
  formatCurrency,
  formatDateTime,
  formatRelativeDate,
  formatItemCount,
} from "@shared/utils/formatting.js";
import { getOrderDetailHref } from "@shared/utils/navigation.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";
import { localizeFulfilmentStatusLabel } from "@orders/utils/order-localization.js";

// Re-export event types for backwards compatibility
export type {
  OrderClickEventDetail,
  OrderSelectionChangeEventDetail,
  OrderSortBy,
  OrderSortDir,
  OrderSortChangeEventDetail,
} from "@orders/types/order.types.js";

const SORTABLE_COLUMN_MAP: Partial<Record<OrderColumnKey, OrderSortBy>> = {
  invoiceNumber: "invoiceNumber",
  date: "date",
  customer: "customer",
  total: "total",
};

const INTERACTIVE_TAGS = new Set([
  "A",
  "BUTTON",
  "UUI-BUTTON",
  "INPUT",
  "UUI-CHECKBOX",
  "SELECT",
  "UUI-SELECT",
  "MERCHELLO-WARNING-POPOVER",
]);

/**
 * Reusable order table component with configurable columns.
 *
 * @fires order-click - Dispatched when an order row is clicked. Detail contains { orderId, order }
 * @fires selection-change - Dispatched when selection changes. Detail contains { selectedIds }
 *
 * @example
 * ```html
 * <merchello-order-table
 *   .orders=${this._orders}
 *   .columns=${['invoiceNumber', 'date', 'total', 'paymentStatus', 'fulfillmentStatus']}
 *   @order-click=${(e) => this._handleOrderClick(e.detail)}>
 * </merchello-order-table>
 * ```
 */
@customElement("merchello-order-table")
export class MerchelloOrderTableElement extends UmbElementMixin(LitElement) {
  /**
   * Array of orders to display.
   */
  @property({ type: Array })
  orders: OrderListItemDto[] = [];

  /**
   * Columns to display. 'invoiceNumber' is always included.
   */
  @property({ type: Array })
  columns: OrderColumnKey[] = [...DEFAULT_ORDER_COLUMNS];

  /**
   * Enable row selection with checkboxes.
   */
  @property({ type: Boolean })
  selectable = false;

  /**
   * Currently selected order IDs.
   */
  @property({ type: Array })
  selectedIds: string[] = [];

  /**
   * Make rows clickable (navigates to order detail).
   */
  @property({ type: Boolean })
  clickable = true;

  /**
   * Enable clickable sortable column headers for backend-supported sort fields.
   */
  @property({ type: Boolean })
  sortable = false;

  /**
   * Active sort column.
   */
  @property({ type: String })
  sortBy: OrderSortBy = "date";

  /**
   * Active sort direction.
   */
  @property({ type: String })
  sortDir: OrderSortDir = "desc";

  /**
   * Ensure invoiceNumber is always in columns and 'select' column is added if selectable.
   */
  private _getEffectiveColumns(): OrderColumnKey[] {
    const cols = [...this.columns];

    // Ensure invoiceNumber is always present
    if (!cols.includes("invoiceNumber")) {
      cols.unshift("invoiceNumber");
    }

    // Add select column if selectable
    if (this.selectable && !cols.includes("select")) {
      cols.unshift("select");
    }

    return cols;
  }

  private _handleSelectAll(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    const newSelection = checked ? this.orders.map((o) => o.id) : [];
    this._dispatchSelectionChange(newSelection);
  }

  private _handleSelectOrder(id: string, e: Event): void {
    e.stopPropagation();
    const checked = (e.target as HTMLInputElement).checked;
    const newSelection = checked
      ? Array.from(new Set([...this.selectedIds, id]))
      : this.selectedIds.filter((selectedId) => selectedId !== id);
    this._dispatchSelectionChange(newSelection);
  }

  private _dispatchSelectionChange(selectedIds: string[]): void {
    const detail: OrderSelectionChangeEventDetail = { selectedIds };
    this.dispatchEvent(
      new CustomEvent("selection-change", {
        detail,
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleSortClick(columnSortKey: OrderSortBy): void {
    const nextDir: OrderSortDir =
      this.sortBy === columnSortKey
        ? this.sortDir === "asc"
          ? "desc"
          : "asc"
        : columnSortKey === "date" || columnSortKey === "total"
          ? "desc"
          : "asc";

    const detail: OrderSortChangeEventDetail = {
      sortBy: columnSortKey,
      sortDir: nextDir,
    };

    this.dispatchEvent(
      new CustomEvent("sort-change", {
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

  private _isInteractiveElement(e: Event): boolean {
    if (this._isAnchorClick(e)) return true;
    return e
      .composedPath()
      .some((node) => node instanceof HTMLElement && INTERACTIVE_TAGS.has(node.tagName));
  }

  private _handleOrderLinkClick(e: MouseEvent, order: OrderListItemDto): void {
    // Allow browser default for modified / middle clicks (open in new tab, etc.)
    if (e.metaKey || e.ctrlKey || e.shiftKey || e.altKey || e.button !== 0) {
      return;
    }

    const detail: OrderClickEventDetail = { orderId: order.id, order };
    const linkEvent = new CustomEvent("order-link-click", {
      detail,
      bubbles: true,
      composed: true,
      cancelable: true,
    });
    this.dispatchEvent(linkEvent);
    if (linkEvent.defaultPrevented) {
      e.preventDefault();
    }
  }

  private _handleRowClick(e: Event, order: OrderListItemDto): void {
    if (!this.clickable) return;
    if (this._isInteractiveElement(e)) return;

    const detail: OrderClickEventDetail = { orderId: order.id, order };
    this.dispatchEvent(
      new CustomEvent("order-click", {
        detail,
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleRowKeydown(e: KeyboardEvent, order: OrderListItemDto): void {
    if (!this.clickable) return;
    if (e.key !== "Enter" && e.key !== " ") return;
    if (this._isInteractiveElement(e)) return;
    e.preventDefault();
    this._handleRowClick(e, order);
  }

  private _getColumnLabel(column: OrderColumnKey): string {
    switch (column) {
      case "select":
        return "";
      case "invoiceNumber":
        return localizeTerm(this, "merchelloOrders_colOrder", "Order");
      case "store":
        return localizeTerm(this, "merchelloCommon_store", "Store");
      case "date":
        return localizeTerm(this, "merchelloCommon_date", "Date");
      case "customer":
        return localizeTerm(this, "merchelloOrders_customer", "Customer");
      case "channel":
        return localizeTerm(this, "merchelloOrders_colChannel", "Channel");
      case "total":
        return localizeTerm(this, "merchelloCommon_total", "Total");
      case "paymentStatus":
        return localizeTerm(this, "merchelloOrders_colPayment", "Payment");
      case "fulfillmentStatus":
        return localizeTerm(this, "merchello_fulfilment", "Fulfilment");
      case "itemCount":
        return localizeTerm(this, "merchelloOrders_colItems", "Items");
      default:
        return ORDER_COLUMN_LABELS[column];
    }
  }

  private _renderHeaderCell(column: OrderColumnKey): unknown {
    if (column === "select") {
      const allSelected =
        this.orders.length > 0 && this.orders.every((o) => this.selectedIds.includes(o.id));
      const someSelected =
        !allSelected && this.orders.some((o) => this.selectedIds.includes(o.id));

      return html`
        <uui-table-head-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
          <uui-checkbox
            aria-label=${localizeTerm(this, "merchelloOrders_selectAllOrders", "Select all orders")}
            @change=${this._handleSelectAll}
            ?checked=${allSelected}
            .indeterminate=${someSelected}
          ></uui-checkbox>
        </uui-table-head-cell>
      `;
    }

    const columnLabel = this._getColumnLabel(column);
    const isNumeric = column === "total" || column === "itemCount";
    const sortKey = this.sortable ? SORTABLE_COLUMN_MAP[column] : undefined;
    if (sortKey) {
      const isActive = this.sortBy === sortKey;
      const ariaSort = isActive ? (this.sortDir === "asc" ? "ascending" : "descending") : "none";
      return html`
        <uui-table-head-cell class=${isNumeric ? "numeric-col" : ""} aria-sort=${ariaSort}>
          <button
            type="button"
            class="sort-header-btn ${isActive ? "active" : ""}"
            aria-label=${localizeTerm(this, "merchelloOrders_sortBy", "Sort by %0%", columnLabel)}
            @click=${() => this._handleSortClick(sortKey)}
          >
            <span>${columnLabel}</span>
            <uui-icon
              class="sort-icon ${isActive ? this.sortDir : "inactive"}"
              name="icon-arrow-down"
            ></uui-icon>
          </button>
        </uui-table-head-cell>
      `;
    }

    return html`<uui-table-head-cell class=${isNumeric ? "numeric-col" : ""}>${columnLabel}</uui-table-head-cell>`;
  }

  private _renderCell(order: OrderListItemDto, column: OrderColumnKey): unknown {
    switch (column) {
      case "select":
        return html`
          <uui-table-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
            <uui-checkbox
              aria-label=${localizeTerm(
                this,
                "merchelloOrders_selectOrderLabel",
                "Select order %0%",
                order.invoiceNumber || order.id,
              )}
              ?checked=${this.selectedIds.includes(order.id)}
              @change=${(e: Event) => this._handleSelectOrder(order.id, e)}
              @click=${(e: Event) => e.stopPropagation()}
            ></uui-checkbox>
          </uui-table-cell>
        `;

      case "invoiceNumber": {
        const visibleTags = (order.tags ?? []).slice(0, 3);
        const overflowTagCount = Math.max(0, (order.tags?.length ?? 0) - visibleTags.length);
        return html`
          <uui-table-cell class="order-number-cell">
            <div class="order-number ${order.isCancelled ? 'cancelled' : ''}">
              <a
                href=${getOrderDetailHref(order.id)}
                @click=${(e: MouseEvent) => this._handleOrderLinkClick(e, order)}
              >
                ${order.invoiceNumber || order.id.substring(0, 8)}
              </a>
              ${order.isCancelled
                ? html`<span class="badge cancelled">${localizeTerm(this, "merchelloStatus_cancelled", "Cancelled")}</span>`
                : nothing}
              ${order.isArchived
                ? html`<span class="badge archived">${localizeTerm(this, "merchelloOrders_archivedBadge", "Archived")}</span>`
                : nothing}
              ${order.isGift
                ? html`<span
                    class="badge gift"
                    title=${localizeTerm(this, "merchelloOrders_giftOrderTooltip", "Gift order (prices hidden on packing slip)")}
                  >
                    <uui-icon name="icon-gift"></uui-icon>
                    ${localizeTerm(this, "merchelloOrders_giftBadge", "Gift")}
                  </span>`
                : nothing}
              ${order.hasCustomerNote
                ? html`<span
                    class="order-note-indicator"
                    title=${localizeTerm(this, "merchelloOrders_hasCustomerNoteTooltip", "Has customer note or delivery instructions")}
                    aria-label=${localizeTerm(this, "merchelloOrders_hasCustomerNoteTooltip", "Has customer note or delivery instructions")}
                  >
                    <uui-icon name="icon-notepad"></uui-icon>
                  </span>`
                : nothing}
              ${order.riskLevel === 'high' || order.riskLevel === 'medium'
                ? html`<span class="badge ${order.riskLevel === 'high' ? 'danger' : 'warning'}">
                    <uui-icon name="icon-alert"></uui-icon>
                    ${order.riskLevel === 'high'
                      ? localizeTerm(this, "merchelloOrders_fraudRisk", "Fraud Risk")
                      : localizeTerm(this, "merchelloOrders_risk", "Risk")}
                  </span>`
                : nothing}
              ${order.creditLimitExceeded
                ? html`<span class="badge warning">
                    <uui-icon name="icon-alert"></uui-icon>
                    ${localizeTerm(this, "merchelloOrders_creditLimit", "Credit Limit")}
                  </span>`
                : nothing}
            </div>
            ${visibleTags.length > 0
              ? html`
                  <div class="order-tags-inline">
                    ${visibleTags.map(
                      (tag) => html`
                        <button
                          type="button"
                          class="order-tag-chip"
                          title=${localizeTerm(this, "merchelloOrders_filterByTagTooltip", "Filter by tag: %0%", tag)}
                          @click=${(e: Event) => {
                            e.stopPropagation();
                            this.dispatchEvent(
                              new CustomEvent("tag-click", {
                                detail: { tag },
                                bubbles: true,
                                composed: true,
                              }),
                            );
                          }}
                        >
                          <uui-icon name="icon-tag"></uui-icon>
                          <span>${tag}</span>
                        </button>
                      `,
                    )}
                    ${overflowTagCount > 0
                      ? html`<span class="order-tag-overflow">+${overflowTagCount}</span>`
                      : nothing}
                  </div>
                `
              : nothing}
          </uui-table-cell>
        `;
      }

      case "store":
        return html`
          <uui-table-cell>
            ${order.storeName
              ? html`<uui-tag look="secondary" color="default">${order.storeName}</uui-tag>`
              : html`<span class="muted">—</span>`}
          </uui-table-cell>
        `;

      case "date":
        return html`
          <uui-table-cell title=${formatDateTime(order.dateCreated)}>
            ${formatRelativeDate(order.dateCreated)}
          </uui-table-cell>
        `;

      case "customer":
        return html`<uui-table-cell>${order.customerName || localizeTerm(this, "merchelloOrders_guest", "Guest")}</uui-table-cell>`;

      case "channel":
        return html`<uui-table-cell>${order.channel}</uui-table-cell>`;

      case "total":
        return html`
          <uui-table-cell class="numeric-col">
            <div class="total-cell">
              <div class="total-primary">
                ${formatCurrency(order.total, order.currencyCode, order.currencySymbol)}
                ${order.isMultiCurrency
                  ? html`<span class="currency-indicator">${order.currencyCode}</span>`
                  : nothing}
              </div>
              ${order.isMultiCurrency && order.totalInStoreCurrency != null
                ? html`<div class="total-store-equivalent">
                    ≈ ${formatCurrency(order.totalInStoreCurrency, order.storeCurrencyCode, order.storeCurrencySymbol)}
                  </div>`
                : nothing}
            </div>
          </uui-table-cell>
        `;

      case "paymentStatus":
        return html`
          <uui-table-cell>
            <span class="badge ${order.paymentStatusCssClass}">
              ${localizeStatusLabel(this, order.paymentStatusDisplay, order.paymentStatusCssClass)}
            </span>
          </uui-table-cell>
        `;

      case "fulfillmentStatus":
        return html`
          <uui-table-cell>
            <div class="status-cell-stack">
              <span class="badge ${order.fulfillmentStatusCssClass}">
                ${localizeFulfilmentStatusLabel(this, order.fulfillmentStatus)}
              </span>
              ${order.customOrderStatusName
                ? html`
                    <span
                      class="custom-status-pill"
                      style="--custom-status-color: ${order.customOrderStatusColorHex || '#3544B1'}"
                    >
                      <span class="custom-status-dot"></span>
                      ${order.customOrderStatusName}
                    </span>
                  `
                : nothing}
            </div>
          </uui-table-cell>
        `;

      case "itemCount":
        return html`<uui-table-cell class="numeric-col">${formatItemCount(order.itemCount)}</uui-table-cell>`;

      default:
        return nothing;
    }
  }

  private _renderRow(order: OrderListItemDto): unknown {
    const cols = this._getEffectiveColumns();
    return html`
      <uui-table-row
        class=${this.clickable ? "clickable" : ""}
        tabindex=${this.clickable ? "0" : nothing}
        @click=${(e: Event) => this._handleRowClick(e, order)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, order)}
      >
        ${cols.map((col) => this._renderCell(order, col))}
      </uui-table-row>
    `;
  }

  override render() {
    const cols = this._getEffectiveColumns();

    return html`
      <div class="table-container">
        <uui-table class="order-table">
          <uui-table-head>
            ${cols.map((col) => this._renderHeaderCell(col))}
          </uui-table-head>
          ${this.orders.map((order) => this._renderRow(order))}
        </uui-table>
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    badgeStyles,
    css`
      :host {
        display: block;
      }

      .order-table {
        width: 100%;
        --uui-table-cell-padding: var(--uui-size-space-3) var(--uui-size-space-4);
      }

      uui-table-head-cell,
      uui-table-cell {
        white-space: nowrap;
      }

      .numeric-col {
        text-align: end;
        font-variant-numeric: tabular-nums;
      }

      .numeric-col .sort-header-btn {
        justify-content: flex-end;
      }

      uui-table-row.clickable {
        cursor: pointer;
      }

      uui-table-row.clickable:hover {
        background: var(--uui-color-surface-emphasis);
      }

      uui-table-row.clickable:focus-visible {
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: -2px;
      }

      .checkbox-col {
        width: 36px;
        padding-inline-end: 0;
      }

      .sort-header-btn {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        border: 0;
        background: transparent;
        padding: 0;
        font: inherit;
        font-weight: inherit;
        color: inherit;
        cursor: pointer;
      }

      .sort-header-btn:hover {
        color: var(--uui-color-interactive);
      }

      .sort-header-btn:focus-visible {
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: 2px;
        border-radius: 2px;
      }

      .sort-header-btn.active {
        color: var(--uui-color-interactive);
      }

      .sort-icon {
        font-size: 0.75rem;
        transition: transform 0.15s ease, opacity 0.15s ease;
      }

      .sort-icon.inactive {
        opacity: 0.3;
      }

      .sort-header-btn:hover .sort-icon.inactive {
        opacity: 0.7;
      }

      .sort-icon.asc {
        transform: rotate(180deg);
      }

      .order-number-cell {
        white-space: normal;
      }

      .order-number {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--uui-size-space-1) var(--uui-size-space-2);
      }

      .badge.archived {
        background: var(--uui-color-surface-emphasis);
        color: var(--uui-color-text-alt);
        border: 1px solid var(--uui-color-border);
      }

      .badge.gift {
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-interactive);
        border: 1px solid var(--uui-color-border);
      }

      .order-note-indicator {
        display: inline-flex;
        align-items: center;
        color: var(--uui-color-text-alt);
        font-size: 0.875rem;
      }

      .order-tags-inline {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 4px;
        margin-top: 4px;
      }

      .order-tag-chip {
        display: inline-flex;
        align-items: center;
        gap: 3px;
        padding: 1px 7px;
        border: 1px solid var(--uui-color-border);
        border-radius: 999px;
        background: var(--uui-color-surface-alt);
        color: var(--uui-color-text-alt);
        font: inherit;
        font-size: 0.7rem;
        line-height: 1.4;
        cursor: pointer;
      }

      .order-tag-chip:hover {
        border-color: var(--uui-color-interactive);
        color: var(--uui-color-interactive);
      }

      .order-tag-chip:focus-visible {
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: 1px;
      }

      .order-tag-chip uui-icon {
        font-size: 0.65rem;
      }

      .order-tag-overflow {
        font-size: 0.7rem;
        color: var(--uui-color-text-alt);
      }

      .order-number a {
        font-weight: 500;
        color: var(--uui-color-interactive);
        text-decoration: none;
        white-space: nowrap;
      }

      .order-number a:hover {
        text-decoration: underline;
      }

      .order-number.cancelled a {
        text-decoration: line-through;
        color: var(--uui-color-text-alt);
      }

      .currency-indicator {
        margin-inline-start: var(--uui-size-space-2);
        padding: 1px 6px;
        border: 1px solid var(--uui-color-border);
        border-radius: 999px;
        font-size: 0.7rem;
        color: var(--uui-color-text-alt);
      }

      .total-cell {
        display: flex;
        flex-direction: column;
        gap: 2px;
      }

      .total-primary {
        display: flex;
        align-items: center;
        justify-content: flex-end;
      }

      .total-store-equivalent {
        font-size: 0.75rem;
        color: var(--uui-color-text-alt);
      }

      .status-cell-stack {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 6px;
      }

      .custom-status-pill {
        display: inline-flex;
        align-items: center;
        gap: 5px;
        padding: 2px 8px;
        border-radius: 999px;
        font-size: 0.75rem;
        font-weight: 600;
        border: 1px solid var(--custom-status-color, #3544b1);
        color: var(--uui-color-text);
        background: var(--uui-color-surface);
      }

      .custom-status-dot {
        width: 7px;
        height: 7px;
        border-radius: 50%;
        background: var(--custom-status-color, #3544b1);
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-order-table": MerchelloOrderTableElement;
  }
}
