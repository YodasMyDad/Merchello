import { LitElement, html, css, nothing, live } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type { ProductFilterGroupDto, ProductFilterDto } from "@filters/types/filters.types.js";
import { getFiltersListHref } from "@shared/utils/navigation.js";
import { localizeTerm } from "@localization/utils/localize.js";

// ============================================
// Event Types
// ============================================

/** Event detail for filter selection change (single-variant mode) */
export interface FiltersChangeDetail {
  filterIds: string[];
}

/** Event detail for batch filter delta changes (multi-variant mode) */
export interface BatchFiltersChangeDetail {
  addFilterIds: string[];
  removeFilterIds: string[];
}

// ============================================
// Component
// ============================================

/**
 * Shared component for assigning filters to products/variants.
 * Used by both product-detail (single-variant and multi-variant batch modes) and variant-detail.
 *
 * Filters help customers find products on the storefront.
 * Each filter belongs to a filter group (e.g., "Color", "Material", "Size").
 *
 * Note: Filters are stored on Products (variants). In multi-variant mode,
 * toggling a filter stages a batch add/remove delta across all variants while
 * leaving untouched mixed per-variant filters intact.
 *
 * @fires filters-change - Fired when filter selection changes in single-variant mode
 * @fires batch-filters-change - Fired when batch add/remove deltas change in multi-variant mode
 */
@customElement("merchello-product-filters")
export class MerchelloProductFiltersElement extends UmbElementMixin(LitElement) {
  /** All available filter groups with their filters */
  @property({ type: Array }) filterGroups: ProductFilterGroupDto[] = [];

  /** Currently assigned filter IDs (single-variant mode) */
  @property({ type: Array }) assignedFilterIds: string[] = [];

  /** Total variant count (> 1 enables product-level batch mode with mixed-state preservation) */
  @property({ type: Number }) variantCount = 1;

  /** Map of filterId -> number of variants currently assigned that filter (multi-variant mode) */
  @property({ attribute: false }) filterVariantCounts: Record<string, number> = {};

  /** Filter IDs staged to be applied to all variants on save (multi-variant mode) */
  @property({ type: Array }) pendingAddFilterIds: string[] = [];

  /** Filter IDs staged to be removed from all variants on save (multi-variant mode) */
  @property({ type: Array }) pendingRemoveFilterIds: string[] = [];

  /** Show "save required" message for new products */
  @property({ type: Boolean }) isNewProduct = false;

  /** Read-only RBAC gate (disables filter toggling when caller lacks catalog write permission) */
  @property({ type: Boolean }) readonly = false;

  private get _isMultiVariantMode(): boolean {
    return this.variantCount > 1;
  }

  // ============================================
  // Event Handlers
  // ============================================

  /** Handle filter checkbox toggle in single-variant mode */
  private _handleSingleFilterToggle(filterId: string, checked: boolean): void {
    if (this.readonly) return;
    const newFilterIds = checked
      ? [...new Set([...this.assignedFilterIds, filterId])]
      : this.assignedFilterIds.filter((id) => id !== filterId);

    this.dispatchEvent(
      new CustomEvent<FiltersChangeDetail>("filters-change", {
        detail: { filterIds: newFilterIds },
        bubbles: true,
        composed: true,
      }),
    );
  }

  /** Handle filter checkbox click in multi-variant batch mode */
  private _handleBatchFilterToggle(filterId: string): void {
    if (this.readonly) return;
    const assignedCount = this.filterVariantCounts[filterId] ?? 0;
    const isOriginalAll = assignedCount >= this.variantCount;
    const isOriginalMixed = assignedCount > 0 && assignedCount < this.variantCount;
    const isPendingAdd = this.pendingAddFilterIds.includes(filterId);
    const isPendingRemove = this.pendingRemoveFilterIds.includes(filterId);

    let nextAdd = this.pendingAddFilterIds.filter((id) => id !== filterId);
    let nextRemove = this.pendingRemoveFilterIds.filter((id) => id !== filterId);

    if (isOriginalMixed) {
      // Cycle: Mixed (untouched) -> Apply to all -> Remove from all -> Mixed (untouched)
      if (!isPendingAdd && !isPendingRemove) {
        nextAdd = [...nextAdd, filterId];
      } else if (isPendingAdd) {
        nextRemove = [...nextRemove, filterId];
      }
      // If isPendingRemove, leaving both filtered restores original mixed per-variant state
    } else if (isOriginalAll) {
      // Toggle: All variants -> Remove from all -> All variants
      if (!isPendingRemove) {
        nextRemove = [...nextRemove, filterId];
      }
    } else {
      // Toggle: None -> Apply to all -> None
      if (!isPendingAdd) {
        nextAdd = [...nextAdd, filterId];
      }
    }

    this._dispatchBatchChange(nextAdd, nextRemove);
  }

  private _handleResetPendingFilter(filterId: string): void {
    if (this.readonly) return;
    const nextAdd = this.pendingAddFilterIds.filter((id) => id !== filterId);
    const nextRemove = this.pendingRemoveFilterIds.filter((id) => id !== filterId);
    this._dispatchBatchChange(nextAdd, nextRemove);
  }

  private _dispatchBatchChange(addFilterIds: string[], removeFilterIds: string[]): void {
    this.dispatchEvent(
      new CustomEvent<BatchFiltersChangeDetail>("batch-filters-change", {
        detail: { addFilterIds, removeFilterIds },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _getEffectiveMultiVariantState(filterId: string): {
    checked: boolean;
    indeterminate: boolean;
    assignedCount: number;
    pendingAction: "add" | "remove" | null;
  } {
    const assignedCount = this.filterVariantCounts[filterId] ?? 0;
    const isPendingAdd = this.pendingAddFilterIds.includes(filterId);
    const isPendingRemove = this.pendingRemoveFilterIds.includes(filterId);

    if (isPendingAdd) {
      return { checked: true, indeterminate: false, assignedCount, pendingAction: "add" };
    }
    if (isPendingRemove) {
      return { checked: false, indeterminate: false, assignedCount, pendingAction: "remove" };
    }
    if (assignedCount >= this.variantCount) {
      return { checked: true, indeterminate: false, assignedCount, pendingAction: null };
    }
    if (assignedCount > 0) {
      return { checked: false, indeterminate: true, assignedCount, pendingAction: null };
    }
    return { checked: false, indeterminate: false, assignedCount, pendingAction: null };
  }

  // ============================================
  // Render Methods
  // ============================================

  override render() {
    if (this.isNewProduct) {
      return html`
        <uui-box class="info-banner warning">
          <div class="info-content">
            <uui-icon name="icon-alert"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloProducts_saveRequired", "Save Required")}</strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloProducts_saveBeforeAssigningFilters",
                  "You must save the product before assigning filters.",
                )}
              </p>
            </div>
          </div>
        </uui-box>
      `;
    }

    if (this.filterGroups.length === 0) {
      return html`
        <uui-box class="info-banner">
          <div class="info-content">
            <uui-icon name="icon-info"></uui-icon>
            <div>
              <strong>${localizeTerm(this, "merchelloProducts_noFilterGroups", "No Filter Groups")}</strong>
              <p>
                ${localizeTerm(
                  this,
                  "merchelloProducts_noFilterGroupsPrefix",
                  "No filter groups have been created yet. Go to",
                )}
                <a href=${getFiltersListHref()}>${localizeTerm(this, "merchello_filters", "Filters")}</a>
                ${localizeTerm(
                  this,
                  "merchelloProducts_noFilterGroupsSuffix",
                  "to create filter groups and filter values.",
                )}
              </p>
            </div>
          </div>
        </uui-box>
      `;
    }

    const assignedCount = this._isMultiVariantMode
      ? Object.values(this.filterVariantCounts).filter((count) => count > 0).length
      : this.assignedFilterIds.length;

    const pendingCount = this.pendingAddFilterIds.length + this.pendingRemoveFilterIds.length;

    return html`
      <uui-box class="info-banner">
        <div class="info-content">
          <uui-icon name="icon-info"></uui-icon>
          <div>
            <strong>
              ${this._isMultiVariantMode
                ? localizeTerm(this, "merchelloProducts_batchFiltersHeadline", "Manage Filters Across Variants")
                : localizeTerm(this, "merchelloProducts_assignFilters", "Assign Filters")}
            </strong>
            <p>
              ${this._isMultiVariantMode
                ? localizeTerm(
                    this,
                    "merchelloProducts_batchFiltersDescription",
                    "Check a filter to apply it to all %0% variants, or uncheck to remove it from all variants. Untouched mixed filters keep their individual variant assignments (edit individual variants on the Variants tab for variant-specific filters).",
                    this.variantCount,
                  )
                : localizeTerm(
                    this,
                    "merchelloProducts_assignFiltersDescription",
                    "Select the filters that apply to this product. Filters help customers find products on your storefront.",
                  )}
              ${!this._isMultiVariantMode && assignedCount > 0
                ? assignedCount === 1
                  ? localizeTerm(this, "merchelloProducts_filterAssignedSingle", "1 filter assigned.")
                  : localizeTerm(this, "merchelloProducts_filtersAssignedPlural", "%0% filters assigned.", assignedCount)
                : ""}
              ${this._isMultiVariantMode && pendingCount > 0
                ? html`
                    <span class="pending-summary">
                      ${localizeTerm(
                        this,
                        "merchelloProducts_pendingFilterUpdates",
                        "%0% filter change(s) will apply to all variants on save.",
                        pendingCount,
                      )}
                    </span>
                  `
                : nothing}
            </p>
          </div>
        </div>
      </uui-box>

      ${this.filterGroups.map((group) => this._renderFilterGroupSection(group))}
    `;
  }

  /** Renders a filter group section with checkboxes for each filter */
  private _renderFilterGroupSection(group: ProductFilterGroupDto): unknown {
    if (!group.filters || group.filters.length === 0) {
      return nothing;
    }

    return html`
      <uui-box headline=${group.name}>
        <div class="filter-checkbox-list">
          ${group.filters.map((filter: ProductFilterDto) =>
            this._isMultiVariantMode
              ? this._renderMultiVariantFilterItem(filter)
              : this._renderSingleVariantFilterItem(filter),
          )}
        </div>
      </uui-box>
    `;
  }

  private _renderSingleVariantFilterItem(filter: ProductFilterDto): unknown {
    const isChecked = this.assignedFilterIds.includes(filter.id);
    return html`
      <div class="filter-checkbox-item">
        <uui-checkbox
          label=${filter.name}
          ?disabled=${this.readonly}
          .checked=${live(isChecked)}
          @change=${(e: Event) => this._handleSingleFilterToggle(filter.id, (e.target as HTMLInputElement).checked)}>
          ${filter.hexColour
            ? html`<span class="filter-color-swatch" style="background: ${filter.hexColour}"></span>`
            : nothing}
          ${filter.name}
        </uui-checkbox>
      </div>
    `;
  }

  private _renderMultiVariantFilterItem(filter: ProductFilterDto): unknown {
    const state = this._getEffectiveMultiVariantState(filter.id);
    const isMixed = state.indeterminate;
    const isOriginalMixed = state.assignedCount > 0 && state.assignedCount < this.variantCount;
    const isRowHighlighted = isMixed || state.pendingAction !== null;
    const mixedTooltip = isOriginalMixed
      ? localizeTerm(
          this,
          "merchelloProducts_mixedFilterCycleTooltip",
          "Mixed (%0%/%1% variants): click to apply to all, remove from all, or keep mixed.",
          state.assignedCount,
          this.variantCount,
        )
      : "";

    return html`
      <div class="filter-checkbox-item filter-checkbox-item--multi ${isMixed ? "partial" : ""} ${state.pendingAction ? `pending-${state.pendingAction}` : ""}">
        <uui-checkbox
          label=${filter.name}
          title=${mixedTooltip}
          aria-checked=${state.indeterminate ? "mixed" : String(state.checked)}
          ?disabled=${this.readonly}
          .checked=${live(state.checked)}
          .indeterminate=${live(state.indeterminate)}
          @change=${() => this._handleBatchFilterToggle(filter.id)}>
          <span class="filter-label-wrap">
            ${filter.hexColour
              ? html`<span class="filter-color-swatch" style="background: ${filter.hexColour}"></span>`
              : nothing}
            <span>${filter.name}</span>
          </span>
        </uui-checkbox>

        <div class="filter-badges">
          ${state.pendingAction === "add"
            ? html`
                <span class="status-pill status-pill--positive">
                  ${localizeTerm(this, "merchelloProducts_applyToAllVariants", "Apply to all")}
                </span>
              `
            : state.pendingAction === "remove"
              ? html`
                  <span class="status-pill status-pill--danger">
                    ${localizeTerm(this, "merchelloProducts_removeFromAllVariants", "Remove from all")}
                  </span>
                `
              : isMixed
                ? html`
                    <span class="partial-count">
                      ${localizeTerm(
                        this,
                        "merchelloProducts_variantsAssignedRatio",
                        "%0%/%1% variants",
                        state.assignedCount,
                        this.variantCount,
                      )}
                    </span>
                    <span class="status-pill status-pill--warning">
                      ${localizeTerm(this, "merchelloProducts_mixed", "Mixed")}
                    </span>
                  `
                : state.assignedCount >= this.variantCount
                  ? html`
                      <span class="all-count">
                        ${localizeTerm(
                          this,
                          "merchelloProducts_variantsAssignedRatio",
                          "%0%/%1% variants",
                          state.assignedCount,
                          this.variantCount,
                        )}
                      </span>
                    `
                  : nothing}
          ${!this.readonly && isRowHighlighted && state.pendingAction !== null
            ? html`
                <uui-button
                  compact
                  look="outline"
                  label=${localizeTerm(this, "merchelloCommon_reset", "Reset")}
                  @click=${() => this._handleResetPendingFilter(filter.id)}>
                  ${localizeTerm(this, "merchelloCommon_reset", "Reset")}
                </uui-button>
              `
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
      display: contents;
    }

    /* Info banners */
    .info-banner {
      background: var(--uui-color-surface);
      border-inline-start: 3px solid var(--uui-color-selected);
    }

    .info-banner.warning {
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
    }

    .info-banner.warning uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .info-content {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
    }

    .info-content uui-icon {
      font-size: 24px;
      flex-shrink: 0;
    }

    .info-content strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
    }

    .info-content p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .pending-summary {
      display: inline-block;
      margin-inline-start: var(--uui-size-space-2);
      font-weight: 600;
      color: var(--uui-color-interactive);
    }

    .info-content a {
      color: var(--uui-color-interactive);
      text-decoration: none;
    }

    .info-content a:hover {
      text-decoration: underline;
    }

    /* Box spacing */
    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    uui-box + uui-box {
      margin-top: var(--uui-size-space-5);
    }

    /* Filter checkbox list */
    .filter-checkbox-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .filter-checkbox-item {
      display: flex;
      align-items: center;
    }

    .filter-checkbox-item--multi {
      justify-content: space-between;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      background: var(--uui-color-surface);
    }

    .filter-checkbox-item--multi.partial {
      border-color: var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--uui-color-warning) 8%, var(--uui-color-surface));
    }

    .filter-checkbox-item--multi.pending-add {
      border-color: var(--uui-color-positive);
      background: color-mix(in srgb, var(--uui-color-positive) 8%, var(--uui-color-surface));
    }

    .filter-checkbox-item--multi.pending-remove {
      border-color: var(--uui-color-danger);
      background: color-mix(in srgb, var(--uui-color-danger) 8%, var(--uui-color-surface));
    }

    .filter-checkbox-item uui-checkbox {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .filter-label-wrap {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
    }

    .filter-badges {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }

    .partial-count {
      font-size: var(--uui-type-small-size);
      color: var(--merchello-color-warning-status-background, #8a6500);
      font-weight: 500;
    }

    .all-count {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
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

    .status-pill--warning {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-pill--positive {
      background: var(--uui-color-positive);
      color: var(--uui-color-positive-contrast, #fff);
    }

    .status-pill--danger {
      background: var(--uui-color-danger);
      color: var(--uui-color-danger-contrast, #fff);
    }

    /* Color swatch for color filters */
    .filter-color-swatch {
      display: inline-block;
      width: 16px;
      height: 16px;
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--uui-color-border);
      margin-inline-end: var(--uui-size-space-1);
      vertical-align: middle;
    }
  `;
}

export default MerchelloProductFiltersElement;

// ============================================
// Type Declarations
// ============================================

declare global {
  interface HTMLElementTagNameMap {
    "merchello-product-filters": MerchelloProductFiltersElement;
  }
}
