import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { DiscountTargetRuleEdit } from "@discounts/types/discount.types.js";
import { DiscountTargetType } from "@discounts/types/discount.types.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { getCurrencyCode, getCurrencySymbol } from "@api/store-settings.js";
import { MERCHELLO_COLLECTION_PICKER_MODAL } from "@collections/modals/collection-picker-modal.token.js";
import { MERCHELLO_PRODUCT_TYPE_PICKER_MODAL } from "@product-types/modals/product-type-picker-modal.token.js";
import { MERCHELLO_SUPPLIER_PICKER_MODAL } from "@suppliers/modals/supplier-picker-modal.token.js";
import { MERCHELLO_WAREHOUSE_PICKER_MODAL } from "@warehouses/modals/warehouse-picker-modal.token.js";
import { MERCHELLO_FILTER_PICKER_MODAL } from "@filters/modals/filter-picker-modal.token.js";
import { isSimpleMode } from "@api/store-settings.js";

/** Target type options for the dropdown */
const TARGET_TYPE_OPTIONS = [
  { value: DiscountTargetType.AllProducts, label: "All products" },
  { value: DiscountTargetType.SpecificProducts, label: "Specific products" },
  { value: DiscountTargetType.Collections, label: "Specific collections" },
  { value: DiscountTargetType.ProductFilters, label: "Product filters" },
  { value: DiscountTargetType.ProductTypes, label: "Product types" },
  { value: DiscountTargetType.Suppliers, label: "Suppliers" },
  { value: DiscountTargetType.Warehouses, label: "Warehouses" },
];

/** Get select options for target type dropdown with selected state */
function getTargetTypeSelectOptions(currentValue: DiscountTargetType): Array<{ name: string; value: string; selected: boolean }> {
  const simpleMode = isSimpleMode();
  return TARGET_TYPE_OPTIONS
    .filter((opt) =>
      !simpleMode ||
      opt.value === currentValue ||
      (opt.value !== DiscountTargetType.Suppliers && opt.value !== DiscountTargetType.Warehouses),
    )
    .map((opt) => ({
      name: opt.label,
      value: String(opt.value),
      selected: opt.value === currentValue,
    }));
}

/** Get select options for include/exclude action with selected state */
function getActionSelectOptions(isExclusion: boolean): Array<{ name: string; value: string; selected: boolean }> {
  return [
    { name: "Include these products", value: "include", selected: !isExclusion },
    { name: "Exclude these products", value: "exclude", selected: isExclusion },
  ];
}

@customElement("merchello-target-rule-builder")
export class MerchelloTargetRuleBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) rules: DiscountTargetRuleEdit[] = [];
  @property({ type: Boolean }) readonly = false;

  @state() private _editingRule?: { index: number; rule: DiscountTargetRuleEdit };

  #modalManager?: UmbModalManagerContext;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  private _dispatchChange(): void {
    this.dispatchEvent(
      new CustomEvent("rules-change", {
        detail: { rules: this.rules },
        bubbles: true,
        composed: true,
      })
    );
  }

  private _handleAddRule(): void {
    const newRule: DiscountTargetRuleEdit = {
      id: crypto.randomUUID(),
      targetType: DiscountTargetType.AllProducts,
      targetIds: null,
      targetNames: null,
      isExclusion: false,
    };

    this.rules = [...this.rules, newRule];
    this._editingRule = { index: this.rules.length - 1, rule: newRule };
    this._dispatchChange();
  }

  private _handleRemoveRule(index: number): void {
    this.rules = this.rules.filter((_, i) => i !== index);
    if (this._editingRule) {
      if (this._editingRule.index === index) {
        this._editingRule = undefined;
      } else if (this._editingRule.index > index) {
        this._editingRule = {
          index: this._editingRule.index - 1,
          rule: this._editingRule.rule,
        };
      }
    }
    this._dispatchChange();
  }

  private _handleUpdateRule(index: number, updates: Partial<DiscountTargetRuleEdit>): void {
    this.rules = this.rules.map((rule, i) => (i === index ? { ...rule, ...updates } : rule));
    if (this._editingRule?.index === index) {
      this._editingRule = { index, rule: this.rules[index] };
    }
    this._dispatchChange();
  }

  private _handleTargetTypeChange(index: number, targetType: DiscountTargetType): void {
    // Clear IDs when changing target type; AllProducts cannot be an exclusion
    this._handleUpdateRule(index, {
      targetType,
      targetIds: targetType === DiscountTargetType.AllProducts ? null : [],
      targetNames: targetType === DiscountTargetType.AllProducts ? null : [],
      ...(targetType === DiscountTargetType.AllProducts ? { isExclusion: false } : {}),
    });
  }

  private _appendTargets(
    index: number,
    rule: DiscountTargetRuleEdit,
    pickedIds: string[],
    pickedNames: string[],
  ): void {
    const existingIds = rule.targetIds ?? [];
    const existingNames = existingIds.map((id, i) => rule.targetNames?.[i] ?? id);
    const seen = new Set(existingIds);
    const nextIds = [...existingIds];
    const nextNames = [...existingNames];

    pickedIds.forEach((id, i) => {
      if (!seen.has(id)) {
        seen.add(id);
        nextIds.push(id);
        nextNames.push(pickedNames[i] ?? id);
      }
    });

    this._handleUpdateRule(index, {
      targetIds: nextIds,
      targetNames: nextNames,
    });
  }

  private _getTargetTypeLabel(targetType: DiscountTargetType): string {
    return TARGET_TYPE_OPTIONS.find((opt) => opt.value === targetType)?.label ?? "Unknown";
  }

  private async _openProductPicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: getCurrencySymbol(),
          currencyCode: getCurrencyCode(),
          excludeProductIds: rule.targetIds ?? [],
          propertyEditorMode: true,
          showAddons: false,
        },
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selections?.length) {
      this._appendTargets(
        index,
        rule,
        result.selections.map((s) => s.productId),
        result.selections.map((s) => s.name),
      );
    }
  }

  private async _openCollectionPicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_COLLECTION_PICKER_MODAL, {
      data: {
        excludeIds: rule.targetIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedIds?.length) {
      this._appendTargets(index, rule, result.selectedIds, result.selectedNames ?? []);
    }
  }

  private async _openProductTypePicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_TYPE_PICKER_MODAL, {
      data: {
        excludeIds: rule.targetIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedIds?.length) {
      this._appendTargets(index, rule, result.selectedIds, result.selectedNames ?? []);
    }
  }

  private async _openSupplierPicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SUPPLIER_PICKER_MODAL, {
      data: {
        excludeIds: rule.targetIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedIds?.length) {
      this._appendTargets(index, rule, result.selectedIds, result.selectedNames ?? []);
    }
  }

  private async _openWarehousePicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_WAREHOUSE_PICKER_MODAL, {
      data: {
        excludeIds: rule.targetIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedIds?.length) {
      this._appendTargets(index, rule, result.selectedIds, result.selectedNames ?? []);
    }
  }

  private async _openFilterPicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_FILTER_PICKER_MODAL, {
      data: {
        excludeFilterIds: rule.targetIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedFilterIds?.length) {
      this._appendTargets(index, rule, result.selectedFilterIds, result.selectedFilterNames ?? []);
    }
  }

  private _removeTargetItemById(index: number, rule: DiscountTargetRuleEdit, idToRemove: string): void {
    const existingIds = rule.targetIds ?? [];
    const existingNames = existingIds.map((id, i) => rule.targetNames?.[i] ?? id);
    const removeIdx = existingIds.indexOf(idToRemove);
    if (removeIdx === -1) return;

    const newIds = existingIds.filter((_, i) => i !== removeIdx);
    const newNames = existingNames.filter((_, i) => i !== removeIdx);

    this._handleUpdateRule(index, {
      targetIds: newIds,
      targetNames: newNames,
    });
  }

  private _getIconForTargetType(targetType: DiscountTargetType): string {
    switch (targetType) {
      case DiscountTargetType.SpecificProducts:
        return "icon-box";
      case DiscountTargetType.Collections:
        return "icon-categories";
      case DiscountTargetType.ProductFilters:
        return "icon-filter";
      case DiscountTargetType.ProductTypes:
        return "icon-item-arrangement";
      case DiscountTargetType.Suppliers:
        return "icon-truck";
      case DiscountTargetType.Warehouses:
        return "icon-store";
      default:
        return "icon-document";
    }
  }

  private _getPickerButtonLabel(targetType: DiscountTargetType): string {
    switch (targetType) {
      case DiscountTargetType.SpecificProducts:
        return "Select products";
      case DiscountTargetType.Collections:
        return "Select collections";
      case DiscountTargetType.ProductFilters:
        return "Select product filters";
      case DiscountTargetType.ProductTypes:
        return "Select product types";
      case DiscountTargetType.Suppliers:
        return "Select suppliers";
      case DiscountTargetType.Warehouses:
        return "Select warehouses";
      default:
        return "Select items";
    }
  }

  private async _openPicker(index: number, rule: DiscountTargetRuleEdit): Promise<void> {
    switch (rule.targetType) {
      case DiscountTargetType.SpecificProducts:
        await this._openProductPicker(index, rule);
        break;
      case DiscountTargetType.Collections:
        await this._openCollectionPicker(index, rule);
        break;
      case DiscountTargetType.ProductFilters:
        await this._openFilterPicker(index, rule);
        break;
      case DiscountTargetType.ProductTypes:
        await this._openProductTypePicker(index, rule);
        break;
      case DiscountTargetType.Suppliers:
        await this._openSupplierPicker(index, rule);
        break;
      case DiscountTargetType.Warehouses:
        await this._openWarehousePicker(index, rule);
        break;
    }
  }

  private _renderRuleCard(rule: DiscountTargetRuleEdit, index: number): unknown {
    const isEditing = this._editingRule?.index === index;
    const hasSelection = rule.targetIds && rule.targetIds.length > 0;

    return html`
      <div class="rule-card ${rule.isExclusion ? "exclusion" : "inclusion"}">
        <div class="rule-header">
          <div class="rule-type">
            ${rule.isExclusion
              ? html`<uui-tag look="secondary" color="danger">Exclude</uui-tag>`
              : html`<uui-tag look="secondary" color="positive">Include</uui-tag>`}
            <span>${this._getTargetTypeLabel(rule.targetType)}</span>
          </div>
          ${!this.readonly
            ? html`
                <div class="rule-actions">
                  <uui-button
                    look="secondary"
                    compact
                    label=${isEditing ? "Done" : "Edit"}
                    @click=${() => (this._editingRule = isEditing ? undefined : { index, rule })}
                  >
                    ${isEditing ? "Done" : "Edit"}
                  </uui-button>
                  <uui-button look="secondary" color="danger" compact label="Remove" @click=${() => this._handleRemoveRule(index)}>
                    Remove
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        ${isEditing
          ? html`
              <div class="rule-edit-form">
                <uui-form-layout-item>
                  <uui-label slot="label">Rule Type</uui-label>
                  <uui-select
                    label="Rule type"
                    .options=${getTargetTypeSelectOptions(rule.targetType)}
                    @change=${(e: Event) =>
                      this._handleTargetTypeChange(index, (e.target as HTMLSelectElement).value as DiscountTargetType)}
                  ></uui-select>
                </uui-form-layout-item>

                <uui-form-layout-item>
                  <uui-label slot="label">Action</uui-label>
                  <uui-select
                    label="Action"
                    ?disabled=${rule.targetType === DiscountTargetType.AllProducts}
                    .options=${getActionSelectOptions(rule.isExclusion)}
                    @change=${(e: Event) =>
                      this._handleUpdateRule(index, { isExclusion: (e.target as HTMLSelectElement).value === "exclude" })}
                  ></uui-select>
                </uui-form-layout-item>

                ${rule.targetType !== DiscountTargetType.AllProducts
                  ? html`
                      <div class="selection-area">
                        <uui-button look="secondary" label=${this._getPickerButtonLabel(rule.targetType)} @click=${() => this._openPicker(index, rule)}>
                          <uui-icon name="icon-search"></uui-icon>
                          ${this._getPickerButtonLabel(rule.targetType)}
                        </uui-button>
                        ${hasSelection
                          ? html`
                              <uui-ref-list>
                                ${(rule.targetIds ?? []).map((id, itemIndex) => {
                                  const name = rule.targetNames?.[itemIndex] ?? id;
                                  return html`
                                    <uui-ref-node name=${name}>
                                      <uui-icon slot="icon" name=${this._getIconForTargetType(rule.targetType)}></uui-icon>
                                      <uui-action-bar slot="actions">
                                        <uui-button
                                          label="Remove ${name}"
                                          @click=${(e: Event) => {
                                            e.stopPropagation();
                                            this._removeTargetItemById(index, rule, id);
                                          }}>Remove</uui-button>
                                      </uui-action-bar>
                                    </uui-ref-node>
                                  `;
                                })}
                              </uui-ref-list>
                            `
                          : html`<small class="no-selection">No items selected</small>`}
                      </div>
                    `
                  : nothing}
              </div>
            `
          : html`
              <div class="rule-summary">
                ${rule.targetType === DiscountTargetType.AllProducts
                  ? html`<span>Applies to all products</span>`
                  : html`
                      <span>
                        ${hasSelection ? `${rule.targetIds?.length} item(s) selected` : "No items selected"}
                      </span>
                    `}
              </div>
            `}
      </div>
    `;
  }

  override render() {
    return html`
      <div class="target-rule-builder">
        <div class="builder-header">
          <span class="builder-title">Target Rules</span>
          <span class="builder-description">Define which products this discount applies to</span>
        </div>

        ${this.rules.length === 0
          ? html`
              <div class="empty-state">
                <uui-icon name="icon-filter"></uui-icon>
                <p>No target rules defined. By default, the discount applies to all products.</p>
              </div>
            `
          : html`
              <div class="rules-list">
                ${this.rules.map((rule, index) => this._renderRuleCard(rule, index))}
              </div>
            `}

        ${!this.readonly
          ? html`
              <uui-button look="secondary" label="Add target rule" @click=${this._handleAddRule}>
                <uui-icon name="icon-add"></uui-icon>
                Add target rule
              </uui-button>
            `
          : nothing}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .target-rule-builder {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-4);
    }

    .builder-header {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .builder-title {
      font-weight: 600;
    }

    .builder-description {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .empty-state {
      display: flex;
      flex-direction: column;
      align-items: center;
      padding: var(--uui-size-space-5);
      text-align: center;
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      color: var(--uui-color-text-alt);
    }

    .empty-state uui-icon {
      font-size: 2em;
      margin-bottom: var(--uui-size-space-2);
    }

    .empty-state p {
      margin: 0;
    }

    .rules-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .rule-card {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      overflow: hidden;
    }

    .rule-card.inclusion {
      border-left: 3px solid var(--uui-color-positive);
    }

    .rule-card.exclusion {
      border-left: 3px solid var(--uui-color-danger);
    }

    .rule-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
    }

    .rule-type {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
    }

    .rule-actions {
      display: flex;
      gap: var(--uui-size-space-2);
    }

    .rule-edit-form {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-4);
    }

    .rule-summary {
      padding: var(--uui-size-space-3);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .selection-area {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    uui-ref-list {
      margin-top: var(--uui-size-space-2);
    }

    .no-selection {
      color: var(--uui-color-text-alt);
    }

    uui-form-layout-item {
      margin: 0;
    }

    uui-select {
      width: 100%;
    }
  `;
}

export default MerchelloTargetRuleBuilderElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-target-rule-builder": MerchelloTargetRuleBuilderElement;
  }
}
