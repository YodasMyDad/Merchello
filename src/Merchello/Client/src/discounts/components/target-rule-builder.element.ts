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
import { localizeTerm } from "@localization/utils/localize.js";

/** Get localized label for a target type */
function getTargetTypeLabel(host: object | undefined, targetType: DiscountTargetType): string {
  switch (targetType) {
    case DiscountTargetType.AllProducts:
      return localizeTerm(host, "merchelloDiscounts_targetAllProducts", "All products");
    case DiscountTargetType.SpecificProducts:
      return localizeTerm(host, "merchelloDiscounts_targetSpecificProducts", "Specific products");
    case DiscountTargetType.Collections:
      return localizeTerm(host, "merchelloDiscounts_targetSpecificCollections", "Specific collections");
    case DiscountTargetType.ProductFilters:
      return localizeTerm(host, "merchelloDiscounts_targetProductFilters", "Product filters");
    case DiscountTargetType.ProductTypes:
      return localizeTerm(host, "merchelloDiscounts_targetProductTypes", "Product types");
    case DiscountTargetType.Suppliers:
      return localizeTerm(host, "merchello_suppliers", "Suppliers");
    case DiscountTargetType.Warehouses:
      return localizeTerm(host, "merchello_warehouses", "Warehouses");
    default:
      return localizeTerm(host, "merchelloCommon_unknown", "Unknown");
  }
}

/** Get select options for target type dropdown with selected state */
function getTargetTypeSelectOptions(
  host: object | undefined,
  currentValue: DiscountTargetType,
  exclusionsOnly = false,
): Array<{ name: string; value: string; selected: boolean }> {
  const simpleMode = isSimpleMode();
  return [
    DiscountTargetType.AllProducts,
    DiscountTargetType.SpecificProducts,
    DiscountTargetType.Collections,
    DiscountTargetType.ProductFilters,
    DiscountTargetType.ProductTypes,
    DiscountTargetType.Suppliers,
    DiscountTargetType.Warehouses,
  ]
    .filter(
      (value) =>
        (!exclusionsOnly || value === currentValue || value !== DiscountTargetType.AllProducts) &&
        (!simpleMode ||
          value === currentValue ||
          (value !== DiscountTargetType.Suppliers && value !== DiscountTargetType.Warehouses)),
    )
    .map((value) => ({
      name: getTargetTypeLabel(host, value),
      value: String(value),
      selected: value === currentValue,
    }));
}

/** Get select options for include/exclude action with selected state */
function getActionSelectOptions(
  host: object | undefined,
  isExclusion: boolean,
): Array<{ name: string; value: string; selected: boolean }> {
  return [
    { name: localizeTerm(host, "merchelloDiscounts_includeProducts", "Include these products"), value: "include", selected: !isExclusion },
    { name: localizeTerm(host, "merchelloDiscounts_excludeProducts", "Exclude these products"), value: "exclude", selected: isExclusion },
  ];
}

@customElement("merchello-target-rule-builder")
export class MerchelloTargetRuleBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) rules: DiscountTargetRuleEdit[] = [];
  @property({ type: Boolean }) readonly = false;
  @property({ type: Boolean }) exclusionsOnly = false;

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
    if (this.readonly) return;
    const newRule: DiscountTargetRuleEdit = this.exclusionsOnly
      ? {
          id: crypto.randomUUID(),
          targetType: DiscountTargetType.SpecificProducts,
          targetIds: [],
          targetNames: [],
          isExclusion: true,
        }
      : {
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
    if (this.readonly) return;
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
    if (this.readonly) return;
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
    return getTargetTypeLabel(this, targetType);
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
        return localizeTerm(this, "merchelloCommon_selectProducts", "Select products");
      case DiscountTargetType.Collections:
        return localizeTerm(this, "merchelloDiscounts_selectCollections", "Select collections");
      case DiscountTargetType.ProductFilters:
        return localizeTerm(this, "merchelloDiscounts_selectProductFilters", "Select product filters");
      case DiscountTargetType.ProductTypes:
        return localizeTerm(this, "merchelloDiscounts_selectProductTypes", "Select product types");
      case DiscountTargetType.Suppliers:
        return localizeTerm(this, "merchelloDiscounts_selectSuppliers", "Select suppliers");
      case DiscountTargetType.Warehouses:
        return localizeTerm(this, "merchelloDiscounts_selectWarehouses", "Select warehouses");
      default:
        return localizeTerm(this, "merchelloDiscounts_selectItems", "Select items");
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
    const isEditing = !this.readonly && this._editingRule?.index === index;
    const hasSelection = rule.targetIds && rule.targetIds.length > 0;

    return html`
      <div class="rule-card ${rule.isExclusion ? "exclusion" : "inclusion"}">
        <div class="rule-header">
          <div class="rule-type">
            ${rule.isExclusion
              ? html`<uui-tag look="secondary" color="danger">${localizeTerm(this, "merchelloDiscounts_exclude", "Exclude")}</uui-tag>`
              : html`<uui-tag look="secondary" color="positive">${localizeTerm(this, "merchelloDiscounts_include", "Include")}</uui-tag>`}
            <span>${this._getTargetTypeLabel(rule.targetType)}</span>
          </div>
          ${!this.readonly
            ? html`
                <div class="rule-actions">
                  <uui-button
                    look="secondary"
                    compact
                    label=${isEditing ? localizeTerm(this, "merchelloCommon_done", "Done") : localizeTerm(this, "merchelloCommon_edit", "Edit")}
                    @click=${() => (this._editingRule = isEditing ? undefined : { index, rule })}
                  >
                    ${isEditing ? localizeTerm(this, "merchelloCommon_done", "Done") : localizeTerm(this, "merchelloCommon_edit", "Edit")}
                  </uui-button>
                  <uui-button
                    look="secondary"
                    color="danger"
                    compact
                    label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                    @click=${() => this._handleRemoveRule(index)}
                  >
                    ${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>

        ${isEditing
          ? html`
              <div class="rule-edit-form">
                <uui-form-layout-item>
                  <uui-label slot="label">${localizeTerm(this, "merchelloDiscounts_ruleType", "Rule Type")}</uui-label>
                  <uui-select
                    label=${localizeTerm(this, "merchelloDiscounts_ruleType", "Rule Type")}
                    .options=${getTargetTypeSelectOptions(this, rule.targetType, this.exclusionsOnly)}
                    @change=${(e: Event) =>
                      this._handleTargetTypeChange(index, (e.target as HTMLSelectElement).value as DiscountTargetType)}
                  ></uui-select>
                </uui-form-layout-item>

                ${!this.exclusionsOnly
                  ? html`
                      <uui-form-layout-item>
                        <uui-label slot="label">${localizeTerm(this, "merchelloDiscounts_action", "Action")}</uui-label>
                        <uui-select
                          label=${localizeTerm(this, "merchelloDiscounts_action", "Action")}
                          ?disabled=${rule.targetType === DiscountTargetType.AllProducts}
                          .options=${getActionSelectOptions(this, rule.isExclusion)}
                          @change=${(e: Event) =>
                            this._handleUpdateRule(index, { isExclusion: (e.target as HTMLSelectElement).value === "exclude" })}
                        ></uui-select>
                      </uui-form-layout-item>
                    `
                  : nothing}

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
                                          label=${localizeTerm(this, "merchelloDiscounts_removeItem", "Remove %0%", name)}
                                          @click=${(e: Event) => {
                                            e.stopPropagation();
                                            this._removeTargetItemById(index, rule, id);
                                          }}>${localizeTerm(this, "merchelloCommon_remove", "Remove")}</uui-button>
                                      </uui-action-bar>
                                    </uui-ref-node>
                                  `;
                                })}
                              </uui-ref-list>
                            `
                          : html`<small class="no-selection">${localizeTerm(this, "merchelloDiscounts_noItemsSelected", "No items selected")}</small>`}
                      </div>
                    `
                  : nothing}
              </div>
            `
          : html`
              <div class="rule-summary">
                ${rule.targetType === DiscountTargetType.AllProducts
                  ? html`<span>${localizeTerm(this, "merchelloDiscounts_appliesToAllProducts", "Applies to all products")}</span>`
                  : html`
                      <span>
                        ${hasSelection
                          ? rule.targetIds?.length === 1
                            ? localizeTerm(this, "merchelloDiscounts_itemsSelectedSingular", "%0% item selected", rule.targetIds.length)
                            : localizeTerm(this, "merchelloDiscounts_itemsSelectedPlural", "%0% items selected", rule.targetIds?.length ?? 0)
                          : localizeTerm(this, "merchelloDiscounts_noItemsSelected", "No items selected")}
                      </span>
                    `}
              </div>
            `}
      </div>
    `;
  }

  override render() {
    const title = this.exclusionsOnly
      ? localizeTerm(this, "merchelloDiscounts_exclusionRules", "Exclusion Rules")
      : localizeTerm(this, "merchelloDiscounts_targetRules", "Target Rules");
    const description = this.exclusionsOnly
      ? localizeTerm(
          this,
          "merchelloDiscounts_exclusionRulesDescription",
          "Exclude specific products, collections, or categories from this Buy X Get Y offer",
        )
      : localizeTerm(this, "merchelloDiscounts_targetRulesDescription", "Define which products this discount applies to");
    const emptyText = this.exclusionsOnly
      ? localizeTerm(
          this,
          "merchelloDiscounts_noExclusionRules",
          "No exclusions defined. All qualifying items configured on the Details tab are eligible.",
        )
      : localizeTerm(
          this,
          "merchelloDiscounts_noTargetRules",
          "No target rules defined. By default, the discount applies to all products.",
        );
    const addLabel = this.exclusionsOnly
      ? localizeTerm(this, "merchelloDiscounts_addExclusionRule", "Add exclusion rule")
      : localizeTerm(this, "merchelloDiscounts_addTargetRule", "Add target rule");

    return html`
      <div class="target-rule-builder">
        <div class="builder-header">
          <span class="builder-title">${title}</span>
          <span class="builder-description">${description}</span>
        </div>

        ${this.rules.length === 0
          ? html`
              <div class="empty-state">
                <uui-icon name="icon-filter"></uui-icon>
                <p>${emptyText}</p>
              </div>
            `
          : html`
              <div class="rules-list">
                ${this.rules.map((rule, index) => this._renderRuleCard(rule, index))}
              </div>
            `}

        ${!this.readonly
          ? html`
              <uui-button
                look="secondary"
                label=${addLabel}
                @click=${this._handleAddRule}
              >
                <uui-icon name="icon-add"></uui-icon>
                ${addLabel}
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
      border-inline-start: 3px solid var(--uui-color-positive);
    }

    .rule-card.exclusion {
      border-inline-start: 3px solid var(--uui-color-danger);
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
