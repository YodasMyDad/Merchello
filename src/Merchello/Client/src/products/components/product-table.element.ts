import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type {
  ProductListItemDto,
  ProductColumnKey,
  ProductClickEventDetail,
  ProductSelectionChangeEventDetail,
  ProductSortBy,
  ProductSortDir,
  ProductSortChangeEventDetail,
} from "@products/types/product.types.js";
import { DEFAULT_PRODUCT_COLUMNS } from "@products/types/product.types.js";
import { formatCurrency } from "@shared/utils/formatting.js";
import { getProductDetailHref } from "@shared/utils/navigation.js";
import { badgeStyles } from "@shared/styles/badge.styles.js";
import { merchelloTableStyles } from "@shared/styles/table.styles.js";
import type { WarningItem } from "@shared/types/index.js";
import "@shared/components/warning-popover.element.js";
import "@shared/components/product-image.element.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

// Re-export event types for backwards compatibility
export type {
  ProductClickEventDetail,
  ProductSelectionChangeEventDetail,
  ProductSortBy,
  ProductSortDir,
  ProductSortChangeEventDetail,
} from "@products/types/product.types.js";

const SORTABLE_COLUMN_MAP: Partial<Record<ProductColumnKey, ProductSortBy>> = {
  rootName: "name",
  price: "price",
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

@customElement("merchello-product-table")
export class MerchelloProductTableElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) products: ProductListItemDto[] = [];
  @property({ type: Array }) columns: ProductColumnKey[] = [...DEFAULT_PRODUCT_COLUMNS];
  @property({ type: Boolean }) selectable = false;
  @property({ type: Array }) selectedIds: string[] = [];
  @property({ type: Boolean }) clickable = true;
  @property({ type: Boolean }) sortable = false;
  @property({ type: String }) sortBy: ProductSortBy = "name";
  @property({ type: String }) sortDir: ProductSortDir = "asc";

  private _getEffectiveColumns(): ProductColumnKey[] {
    const cols = [...this.columns];
    if (!cols.includes("rootName")) cols.unshift("rootName");
    if (this.selectable && !cols.includes("select")) cols.unshift("select");
    return cols;
  }

  private _handleSelectAll(e: Event): void {
    const checked = (e.target as HTMLInputElement).checked;
    const visibleIds = this.products.map((p) => p.id);
    const visibleIdSet = new Set(visibleIds);
    const currentlySelected = this._getSelectedIdSet();

    const nextSelection = checked
      ? new Set([...currentlySelected, ...visibleIds])
      : new Set([...currentlySelected].filter((id) => !visibleIdSet.has(id)));

    const newSelection = Array.from(nextSelection);
    this._dispatchSelectionChange(newSelection);
  }

  private _handleSelectProduct(id: string, e: Event): void {
    e.stopPropagation();
    const checked = (e.target as HTMLInputElement).checked;
    const selection = this._getSelectedIdSet();

    if (checked) {
      selection.add(id);
    } else {
      selection.delete(id);
    }

    const newSelection = Array.from(selection);
    this._dispatchSelectionChange(newSelection);
  }

  private _dispatchSelectionChange(selectedIds: string[]): void {
    const uniqueSelectedIds = Array.from(new Set(selectedIds));

    this.dispatchEvent(new CustomEvent("selection-change", {
      detail: { selectedIds: uniqueSelectedIds } as ProductSelectionChangeEventDetail,
      bubbles: true,
      composed: true,
    }));
  }

  private _handleSortClick(columnSortKey: ProductSortBy): void {
    const nextDir: ProductSortDir =
      this.sortBy === columnSortKey && this.sortDir === "asc" ? "desc" : "asc";

    this.dispatchEvent(new CustomEvent<ProductSortChangeEventDetail>("sort-change", {
      detail: { sortBy: columnSortKey, sortDir: nextDir },
      bubbles: true,
      composed: true,
    }));
  }

  private _getSelectedIdSet(): Set<string> {
    return new Set(this.selectedIds);
  }

  private _getVisibleSelectedCount(): number {
    const selected = this._getSelectedIdSet();
    return this.products.filter((product) => selected.has(product.id)).length;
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

  private _handleRowClick(e: Event, product: ProductListItemDto): void {
    if (!this.clickable) return;
    if (this._isInteractiveElement(e)) return;
    this.dispatchEvent(new CustomEvent("product-click", {
      detail: { productId: product.productRootId, product } as ProductClickEventDetail,
      bubbles: true,
      composed: true,
    }));
  }

  private _handleRowKeydown(e: KeyboardEvent, product: ProductListItemDto): void {
    if (!this.clickable) return;
    if (e.key !== "Enter" && e.key !== " ") return;
    if (this._isInteractiveElement(e)) return;
    e.preventDefault();
    this._handleRowClick(e, product);
  }

  private _getColumnLabel(column: ProductColumnKey): string {
    switch (column) {
      case "rootName":
        return localizeTerm(this, "merchelloProducts_columnProduct", "Product");
      case "productType":
        return localizeTerm(this, "merchelloCommon_type", "Type");
      case "sku":
        return localizeTerm(this, "merchelloCommon_sku", "SKU");
      case "price":
        return localizeTerm(this, "merchelloCommon_price", "Price");
      case "status":
        return localizeTerm(this, "merchelloCommon_status", "Status");
      case "purchaseable":
        return this.columns.includes("status")
          ? localizeTerm(this, "merchelloProducts_availability", "Availability")
          : localizeTerm(this, "merchelloCommon_status", "Status");
      case "variants":
        return localizeTerm(this, "merchelloProducts_columnVariants", "Variants");
      default:
        return "";
    }
  }

  private _localizePurchaseStatusLabel(label: string | undefined, cssClass?: string): string {
    const trimmed = (label ?? "").trim();
    if (!trimmed) return "";
    switch (trimmed.toLowerCase()) {
      case "available":
        return localizeTerm(this, "merchelloProducts_available", trimmed);
      case "unavailable":
        return localizeTerm(this, "merchelloProducts_unavailable", trimmed);
      case "purchaseable":
        return localizeTerm(this, "merchelloProducts_purchaseable", trimmed);
      case "not purchaseable":
        return localizeTerm(this, "merchelloProducts_notPurchaseable", trimmed);
      default:
        return localizeStatusLabel(this, trimmed, cssClass);
    }
  }

  private _resolveLifecycleStatus(product: ProductListItemDto): { label: string; cssClass: string } {
    const rawLabel = (product.statusLabel ?? "").trim().toLowerCase();
    const rawStatus = product.status;

    if (rawLabel === "draft" || rawStatus === 0 || String(rawStatus).toLowerCase() === "draft") {
      return {
        label: localizeTerm(this, "merchelloStatus_draft", "Draft"),
        cssClass: product.statusCssClass || "badge-warning",
      };
    }

    if (rawLabel === "archived" || rawStatus === 20 || String(rawStatus).toLowerCase() === "archived") {
      return {
        label: localizeTerm(this, "merchelloStatus_archived", "Archived"),
        cssClass: product.statusCssClass || "badge-default",
      };
    }

    return {
      label: localizeTerm(this, "merchelloStatus_active", "Active"),
      cssClass: product.statusCssClass || "badge-positive",
    };
  }

  private _getColumnTooltip(column: ProductColumnKey): string | undefined {
    switch (column) {
      case "status":
        return localizeTerm(
          this,
          "merchelloProducts_columnStatusHint",
          "Publishing lifecycle status (Active, Draft, or Archived).",
        );
      case "purchaseable":
        return this.columns.includes("status")
          ? localizeTerm(
              this,
              "merchelloProducts_columnAvailabilityHint",
              "Storefront purchasability based on variant settings and stock.",
            )
          : undefined;
      default:
        return undefined;
    }
  }

  private _renderHeaderCell(column: ProductColumnKey): unknown {
    if (column === "select") {
      const visibleSelectedCount = this._getVisibleSelectedCount();
      const allVisibleSelected = this.products.length > 0 && visibleSelectedCount === this.products.length;
      const partiallySelected = visibleSelectedCount > 0 && visibleSelectedCount < this.products.length;

      return html`
        <uui-table-head-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
          <uui-checkbox
            aria-label="${localizeTerm(this, "merchelloProducts_selectAllProducts", "Select all products")}"
            .indeterminate=${live(partiallySelected)}
            .checked=${live(allVisibleSelected)}
            @change=${this._handleSelectAll}>
          </uui-checkbox>
        </uui-table-head-cell>
      `;
    }

    const columnLabel = this._getColumnLabel(column);
    const sortKey = this.sortable ? SORTABLE_COLUMN_MAP[column] : undefined;
    const numericHeaderClass = column === "price"
      ? "price-col numeric-col"
      : column === "variants"
        ? "variants-col numeric-col"
        : "";
    if (sortKey) {
      const isActive = this.sortBy === sortKey;
      const ariaSort = isActive ? (this.sortDir === "asc" ? "ascending" : "descending") : "none";
      return html`
        <uui-table-head-cell aria-sort=${ariaSort} class=${numericHeaderClass}>
          <button
            type="button"
            class="sort-header-btn ${isActive ? "active" : ""}"
            aria-label=${localizeTerm(this, "merchelloProducts_sortByColumn", "Sort by %0%", columnLabel)}
            @click=${() => this._handleSortClick(sortKey)}>
            <span>${columnLabel}</span>
            <uui-icon
              class="sort-icon ${isActive ? this.sortDir : "inactive"}"
              name="icon-arrow-down">
            </uui-icon>
          </button>
        </uui-table-head-cell>
      `;
    }

    const columnTooltip = this._getColumnTooltip(column);
    return html`<uui-table-head-cell class=${numericHeaderClass} title=${columnTooltip ?? nothing}>${columnLabel}</uui-table-head-cell>`;
  }

  private _renderCell(product: ProductListItemDto, column: ProductColumnKey): unknown {
    const hasDedicatedWarningsColumn = this.columns.includes("warnings");

    switch (column) {
      case "select":
        return html`
          <uui-table-cell class="checkbox-col" @click=${(e: Event) => e.stopPropagation()}>
            <uui-checkbox
              aria-label="${localizeTerm(
                this,
                "merchelloProducts_selectProductLabel",
                "Select %0%",
                product.rootName || product.id,
              )}"
              .checked=${live(this.selectedIds.includes(product.id))}
              @change=${(e: Event) => this._handleSelectProduct(product.id, e)}
              @click=${(e: Event) => e.stopPropagation()}></uui-checkbox>
          </uui-table-cell>
        `;
      case "rootName": {
        const inlineWarnings = hasDedicatedWarningsColumn ? [] : this._getProductWarnings(product);
        const collectionSummary = product.collectionNames?.length
          ? product.collectionNames.slice(0, 2).join(", ") +
            (product.collectionNames.length > 2 ? ` +${product.collectionNames.length - 2}` : "")
          : "";
        return html`
          <uui-table-cell class="product-name-cell">
            <div class="product-identity">
              <merchello-product-image
                class="product-thumb"
                .mediaKey=${product.imageUrl}
                size="small"
                .alt=${product.rootName || localizeTerm(this, "merchelloProducts_columnProduct", "Product")}>
              </merchello-product-image>
              <div class="product-identity-text">
                <div class="product-title-row">
                  <a href=${getProductDetailHref(product.productRootId)} class="product-link">
                    ${product.rootName}
                  </a>
                  ${product.isDigitalProduct
                    ? html`<span class="digital-pill">${localizeTerm(this, "merchelloProducts_digital", "Digital")}</span>`
                    : nothing}
                  ${inlineWarnings.length > 0
                    ? html`<merchello-warning-popover .warnings=${inlineWarnings}></merchello-warning-popover>`
                    : nothing}
                </div>
                ${(() => {
                  const metaParts: string[] = [];
                  if (product.vendor) metaParts.push(product.vendor);
                  if (collectionSummary) metaParts.push(collectionSummary);
                  if (product.tags?.length) {
                    const tagSummary =
                      product.tags.slice(0, 3).map((t) => `#${t}`).join(" ") +
                      (product.tags.length > 3 ? ` +${product.tags.length - 3}` : "");
                    metaParts.push(tagSummary);
                  }
                  return metaParts.length > 0
                    ? html`<span class="product-meta">${metaParts.join(" · ")}</span>`
                    : nothing;
                })()}
              </div>
            </div>
          </uui-table-cell>
        `;
      }
      case "productType":
        return html`
          <uui-table-cell class="type-cell">
            ${product.productTypeName || "-"}
          </uui-table-cell>
        `;
      case "sku":
        return html`<uui-table-cell class="sku-cell">${product.sku ?? "-"}</uui-table-cell>`;
      case "price":
        return html`<uui-table-cell class="price-cell numeric-col">${this._formatPriceRange(product)}</uui-table-cell>`;
      case "status": {
        const lifecycle = this._resolveLifecycleStatus(product);
        return html`<uui-table-cell><span class="badge ${lifecycle.cssClass}">${lifecycle.label}</span></uui-table-cell>`;
      }
      case "purchaseable":
        return html`<uui-table-cell><span class="badge ${product.purchaseStatusCssClass}">${this._localizePurchaseStatusLabel(product.purchaseStatusLabel, product.purchaseStatusCssClass)}</span></uui-table-cell>`;
      case "variants":
        return html`<uui-table-cell class="variants-cell numeric-col"><span class="badge badge-default">${product.variantCount}</span></uui-table-cell>`;
      case "warnings":
        return this._renderWarningsCell(product);
      default:
        return nothing;
    }
  }

  private _getProductWarnings(product: ProductListItemDto): WarningItem[] {
    const warnings: WarningItem[] = [];

    // Pending URL change flag applies to both physical and digital products
    const pendingUrlChanges = product.pendingUrlChangeCount ?? 0;
    if (pendingUrlChanges > 0) {
      warnings.push({
        type: "warning",
        message:
          pendingUrlChanges === 1
            ? localizeTerm(
                this,
                "merchelloSeo_productGridPendingUrlSingle",
                "1 product URL change awaiting review on the SEO tab (no automatic redirect created).",
              )
            : localizeTerm(
                this,
                "merchelloSeo_productGridPendingUrlPlural",
                "%0% product URL changes awaiting review on the SEO tab (no automatic redirect created).",
                pendingUrlChanges,
              ),
      });
    }

    // Digital products don't need warehouse or shipping
    if (product.isDigitalProduct) {
      return warnings;
    }

    // Error: No warehouse assigned
    if (!product.hasWarehouse) {
      warnings.push({
        type: "error",
        message: localizeTerm(
          this,
          "merchelloProducts_noWarehouseAssignedWarning",
          "No warehouse assigned. This product cannot be fulfilled.",
        ),
      });
    }

    // Warning: No shipping options (only if warehouse is assigned)
    if (product.hasWarehouse && !product.hasShippingOptions) {
      warnings.push({
        type: "warning",
        message: localizeTerm(
          this,
          "merchelloProducts_noShippingOptionsWarning",
          "No shipping options configured for assigned warehouses.",
        ),
      });
    }

    return warnings;
  }

  private _renderWarningsCell(product: ProductListItemDto): unknown {
    const warnings = this._getProductWarnings(product);
    return html`
      <uui-table-cell class="warnings-col">
        <merchello-warning-popover .warnings=${warnings}></merchello-warning-popover>
      </uui-table-cell>
    `;
  }

  private _formatPriceRange(product: ProductListItemDto): string {
    if (product.minPrice != null && product.maxPrice != null && product.minPrice !== product.maxPrice) {
      return `${formatCurrency(product.minPrice)} - ${formatCurrency(product.maxPrice)}`;
    }
    return formatCurrency(product.price);
  }

  private _renderRow(product: ProductListItemDto): unknown {
    const cols = this._getEffectiveColumns();
    return html`
      <uui-table-row
        class=${this.clickable ? "clickable" : ""}
        tabindex=${this.clickable ? "0" : nothing}
        @click=${(e: Event) => this._handleRowClick(e, product)}
        @keydown=${(e: KeyboardEvent) => this._handleRowKeydown(e, product)}>
        ${cols.map((col) => this._renderCell(product, col))}
      </uui-table-row>
    `;
  }

  override render() {
    const cols = this._getEffectiveColumns();
    return html`
      <div class="table-container">
        <uui-table class="product-table">
          <uui-table-head>${cols.map((col) => this._renderHeaderCell(col))}</uui-table-head>
          ${this.products.map((product) => this._renderRow(product))}
        </uui-table>
      </div>
    `;
  }

  static override readonly styles = [
    merchelloTableStyles,
    badgeStyles,
    css`
      :host { display: block; }
      .product-table { width: 100%; }
      uui-table-head-cell, uui-table-cell { white-space: nowrap; }
      .numeric-col .sort-header-btn { justify-content: flex-end; width: 100%; }
      .checkbox-col { width: 40px; }
      .warnings-col { width: 40px; text-align: center; }

      .sort-header-btn {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-1);
        padding: 0;
        border: none;
        background: transparent;
        color: inherit;
        font: inherit;
        font-weight: inherit;
        cursor: pointer;
      }

      .sort-header-btn:hover,
      .sort-header-btn.active {
        color: var(--uui-color-interactive);
      }

      .sort-header-btn:focus-visible {
        outline: 2px solid var(--uui-color-interactive);
        outline-offset: 2px;
        border-radius: 2px;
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

      .product-name-cell {
        white-space: normal;
        min-width: 240px;
      }

      .product-identity {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
      }

      .product-thumb {
        flex-shrink: 0;
      }

      .product-identity-text {
        display: flex;
        flex-direction: column;
        gap: 2px;
        min-width: 0;
      }

      .product-title-row {
        display: flex;
        align-items: center;
        flex-wrap: wrap;
        gap: var(--uui-size-space-2);
      }

      .product-link {
        font-weight: 600;
        color: var(--uui-color-interactive);
        text-decoration: none;
      }

      .product-link:hover {
        text-decoration: underline;
      }

      .product-meta {
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
        max-width: clamp(240px, 32vw, 480px);
      }

      .digital-pill {
        display: inline-flex;
        align-items: center;
        padding: 1px 7px;
        border-radius: 999px;
        font-size: 0.7rem;
        font-weight: 600;
        background: color-mix(in srgb, var(--uui-color-interactive) 14%, var(--uui-color-surface));
        color: var(--uui-color-interactive);
      }

      .type-cell {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .sku-cell {
        font-family: var(--uui-font-monospace, monospace);
        font-size: var(--uui-type-small-size);
        color: var(--uui-color-text-alt);
      }

      .price-cell {
        font-variant-numeric: tabular-nums;
        font-weight: 500;
      }

      .variants-cell {
        font-variant-numeric: tabular-nums;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-table": MerchelloProductTableElement;
  }
}
