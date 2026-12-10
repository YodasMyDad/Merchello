import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UpsellTriggerType, type UpsellTriggerRuleDto } from "@upsells/types/upsell.types.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { getCurrencyCode, getCurrencySymbol, getStoreSettings, subscribeStoreSettings } from "@api/store-settings.js";
import { getCurrencyStep } from "@shared/utils/formatting.js";
import { MERCHELLO_COLLECTION_PICKER_MODAL } from "@collections/modals/collection-picker-modal.token.js";
import { MERCHELLO_PRODUCT_TYPE_PICKER_MODAL } from "@product-types/modals/product-type-picker-modal.token.js";
import { MERCHELLO_SUPPLIER_PICKER_MODAL } from "@suppliers/modals/supplier-picker-modal.token.js";
import { MERCHELLO_FILTER_PICKER_MODAL } from "@filters/modals/filter-picker-modal.token.js";
import { localizeTerm } from "@localization/utils/localize.js";

function getTriggerTypeSelectOptions(
  host: object | undefined,
  currentValue: UpsellTriggerType,
): Array<{ name: string; value: string; selected: boolean }> {
  return [
    { name: localizeTerm(host, "merchelloUpsells_ruleTypeProductTypes", "Product types"), value: String(UpsellTriggerType.ProductTypes), selected: UpsellTriggerType.ProductTypes === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_ruleTypeProductFilters", "Product filters"), value: String(UpsellTriggerType.ProductFilters), selected: UpsellTriggerType.ProductFilters === currentValue },
    { name: localizeTerm(host, "merchello_collections", "Collections"), value: String(UpsellTriggerType.Collections), selected: UpsellTriggerType.Collections === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_ruleTypeSpecificProducts", "Specific products"), value: String(UpsellTriggerType.SpecificProducts), selected: UpsellTriggerType.SpecificProducts === currentValue },
    { name: localizeTerm(host, "merchello_suppliers", "Suppliers"), value: String(UpsellTriggerType.Suppliers), selected: UpsellTriggerType.Suppliers === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_triggerMinCartValue", "Minimum cart value"), value: String(UpsellTriggerType.MinimumCartValue), selected: UpsellTriggerType.MinimumCartValue === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_triggerMaxCartValue", "Maximum cart value"), value: String(UpsellTriggerType.MaximumCartValue), selected: UpsellTriggerType.MaximumCartValue === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_triggerCartValueBetween", "Cart value between"), value: String(UpsellTriggerType.CartValueBetween), selected: UpsellTriggerType.CartValueBetween === currentValue },
  ];
}

interface SelectedChip {
  id: string;
  name: string;
}

@customElement("merchello-upsell-trigger-rule-builder")
export class MerchelloUpsellTriggerRuleBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) rules: UpsellTriggerRuleDto[] = [];
  @state() private _currencyCode = getCurrencyCode();
  @state() private _currencySymbol = getCurrencySymbol();

  #modalManager?: UmbModalManagerContext;
  #unsubscribeStoreSettings?: () => void;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#unsubscribeStoreSettings = subscribeStoreSettings((settings) => {
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
    void getStoreSettings().then((settings) => {
      if (!this.isConnected) return;
      this._currencyCode = settings.currencyCode;
      this._currencySymbol = settings.currencySymbol;
    });
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#unsubscribeStoreSettings?.();
    this.#unsubscribeStoreSettings = undefined;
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
    this.rules = [...this.rules, {
      triggerType: UpsellTriggerType.ProductTypes,
      triggerIds: [],
      triggerNames: [],
      extractFilterIds: [],
      extractFilterNames: [],
    }];
    this._dispatchChange();
  }

  private _handleRemoveRule(index: number): void {
    this.rules = this.rules.filter((_, i) => i !== index);
    this._dispatchChange();
  }

  private _handleUpdateRule(index: number, updates: Partial<UpsellTriggerRuleDto>): void {
    this.rules = this.rules.map((rule, i) => (i === index ? { ...rule, ...updates } : rule));
    this._dispatchChange();
  }

  private _handleTypeChange(index: number, triggerType: UpsellTriggerType): void {
    this._handleUpdateRule(index, {
      triggerType,
      triggerIds: [],
      triggerNames: [],
      value: undefined,
      min: undefined,
      max: undefined,
      extractFilterIds: [],
      extractFilterNames: [],
    });
  }

  private _needsEntityPicker(type: UpsellTriggerType): boolean {
    return [
      UpsellTriggerType.ProductTypes,
      UpsellTriggerType.ProductFilters,
      UpsellTriggerType.Collections,
      UpsellTriggerType.SpecificProducts,
      UpsellTriggerType.Suppliers,
    ].includes(type);
  }

  private _isCartValueTrigger(type: UpsellTriggerType): boolean {
    return [
      UpsellTriggerType.MinimumCartValue,
      UpsellTriggerType.MaximumCartValue,
      UpsellTriggerType.CartValueBetween,
    ].includes(type);
  }

  private _supportsFilterExtraction(type: UpsellTriggerType): boolean {
    return [
      UpsellTriggerType.ProductTypes,
      UpsellTriggerType.Collections,
      UpsellTriggerType.SpecificProducts,
    ].includes(type);
  }

  private _buildChips(ids?: string[], names?: string[]): SelectedChip[] {
    const idList = ids ?? [];
    return idList.map((id, idx) => ({
      id,
      name: names?.[idx]?.trim() || id,
    }));
  }

  private _mergeSelections(
    existingIds?: string[],
    existingNames?: string[],
    incomingIds?: string[],
    incomingNames?: string[]
  ): { ids: string[]; names: string[] } {
    const merged = new Map<string, string>();

    (existingIds ?? []).forEach((id, idx) => {
      if (id) merged.set(id, existingNames?.[idx]?.trim() || id);
    });

    (incomingIds ?? []).forEach((id, idx) => {
      if (id) merged.set(id, incomingNames?.[idx]?.trim() || id);
    });

    return {
      ids: [...merged.keys()],
      names: [...merged.values()],
    };
  }

  private _removeById(
    ids: string[] | undefined,
    names: string[] | undefined,
    idToRemove: string
  ): { ids: string[]; names: string[] } {
    const remainingIds: string[] = [];
    const remainingNames: string[] = [];
    (ids ?? []).forEach((id, idx) => {
      if (id !== idToRemove) {
        remainingIds.push(id);
        remainingNames.push(names?.[idx]?.trim() || id);
      }
    });
    return { ids: remainingIds, names: remainingNames };
  }

  private async _openPicker(index: number, rule: UpsellTriggerRuleDto): Promise<void> {
    if (!this.#modalManager) return;

    switch (rule.triggerType) {
      case UpsellTriggerType.SpecificProducts: {
        const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
          data: {
            config: {
              currencySymbol: this._currencySymbol,
              currencyCode: this._currencyCode,
              excludeProductIds: rule.triggerIds ?? [],
              propertyEditorMode: true,
              showAddons: false,
            },
          },
        });
        const result = await modal.onSubmit().catch(() => undefined);
        if (!this.isConnected || !result?.selections?.length) return;
        const currentRule = this.rules[index];
        if (!currentRule || currentRule.triggerType !== rule.triggerType) return;
        const merged = this._mergeSelections(
          currentRule.triggerIds,
          currentRule.triggerNames,
          result.selections.map((s) => s.productId),
          result.selections.map((s) => s.name)
        );
        this._handleUpdateRule(index, {
          triggerIds: merged.ids,
          triggerNames: merged.names,
        });
        break;
      }
      case UpsellTriggerType.Collections: {
        const modal = this.#modalManager.open(this, MERCHELLO_COLLECTION_PICKER_MODAL, {
          data: { excludeIds: rule.triggerIds ?? [], multiSelect: true },
        });
        const result = await modal.onSubmit().catch(() => undefined);
        if (!this.isConnected || !result?.selectedIds?.length) return;
        const currentRule = this.rules[index];
        if (!currentRule || currentRule.triggerType !== rule.triggerType) return;
        const merged = this._mergeSelections(
          currentRule.triggerIds,
          currentRule.triggerNames,
          result.selectedIds,
          result.selectedNames
        );
        this._handleUpdateRule(index, {
          triggerIds: merged.ids,
          triggerNames: merged.names,
        });
        break;
      }
      case UpsellTriggerType.ProductTypes: {
        const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_TYPE_PICKER_MODAL, {
          data: { excludeIds: rule.triggerIds ?? [], multiSelect: true },
        });
        const result = await modal.onSubmit().catch(() => undefined);
        if (!this.isConnected || !result?.selectedIds?.length) return;
        const currentRule = this.rules[index];
        if (!currentRule || currentRule.triggerType !== rule.triggerType) return;
        const merged = this._mergeSelections(
          currentRule.triggerIds,
          currentRule.triggerNames,
          result.selectedIds,
          result.selectedNames
        );
        this._handleUpdateRule(index, {
          triggerIds: merged.ids,
          triggerNames: merged.names,
        });
        break;
      }
      case UpsellTriggerType.Suppliers: {
        const modal = this.#modalManager.open(this, MERCHELLO_SUPPLIER_PICKER_MODAL, {
          data: { excludeIds: rule.triggerIds ?? [], multiSelect: true },
        });
        const result = await modal.onSubmit().catch(() => undefined);
        if (!this.isConnected || !result?.selectedIds?.length) return;
        const currentRule = this.rules[index];
        if (!currentRule || currentRule.triggerType !== rule.triggerType) return;
        const merged = this._mergeSelections(
          currentRule.triggerIds,
          currentRule.triggerNames,
          result.selectedIds,
          result.selectedNames
        );
        this._handleUpdateRule(index, {
          triggerIds: merged.ids,
          triggerNames: merged.names,
        });
        break;
      }
      case UpsellTriggerType.ProductFilters: {
        const modal = this.#modalManager.open(this, MERCHELLO_FILTER_PICKER_MODAL, {
          data: { excludeFilterIds: rule.triggerIds ?? [], multiSelect: true },
        });
        const result = await modal.onSubmit().catch(() => undefined);
        if (!this.isConnected || !result?.selectedFilterIds?.length) return;
        const currentRule = this.rules[index];
        if (!currentRule || currentRule.triggerType !== rule.triggerType) return;
        const merged = this._mergeSelections(
          currentRule.triggerIds,
          currentRule.triggerNames,
          result.selectedFilterIds,
          result.selectedFilterNames
        );
        this._handleUpdateRule(index, {
          triggerIds: merged.ids,
          triggerNames: merged.names,
        });
        break;
      }
    }
  }

  private async _openFilterValuePicker(index: number, rule: UpsellTriggerRuleDto): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_FILTER_PICKER_MODAL, {
      data: { excludeFilterIds: rule.extractFilterIds ?? [], multiSelect: true },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected || !result?.selectedFilterIds?.length) return;
    const currentRule = this.rules[index];
    if (!currentRule) return;
    const merged = this._mergeSelections(
      currentRule.extractFilterIds,
      currentRule.extractFilterNames,
      result.selectedFilterIds,
      result.selectedFilterNames
    );
    this._handleUpdateRule(index, {
      extractFilterIds: merged.ids,
      extractFilterNames: merged.names,
    });
  }

  private _removeItem(index: number, rule: UpsellTriggerRuleDto, idToRemove: string): void {
    const next = this._removeById(rule.triggerIds, rule.triggerNames, idToRemove);
    this._handleUpdateRule(index, {
      triggerIds: next.ids,
      triggerNames: next.names,
    });
  }

  private _removeFilter(index: number, rule: UpsellTriggerRuleDto, idToRemove: string): void {
    const next = this._removeById(rule.extractFilterIds, rule.extractFilterNames, idToRemove);
    this._handleUpdateRule(index, {
      extractFilterIds: next.ids,
      extractFilterNames: next.names,
    });
  }

  private _handleCartValueChange(index: number, field: "value" | "min" | "max", rawValue: string): void {
    if (!rawValue.trim()) {
      this._handleUpdateRule(index, { [field]: undefined } as Partial<UpsellTriggerRuleDto>);
      return;
    }

    const parsedValue = Number(rawValue);
    if (!Number.isFinite(parsedValue)) {
      return;
    }

    this._handleUpdateRule(index, { [field]: parsedValue } as Partial<UpsellTriggerRuleDto>);
  }

  private _getCartValueError(rule: UpsellTriggerRuleDto): string | null {
    if (rule.triggerType === UpsellTriggerType.MinimumCartValue || rule.triggerType === UpsellTriggerType.MaximumCartValue) {
      if (rule.value != null && rule.value < 0) {
        return localizeTerm(this, "merchelloUpsells_cartValueMinError", "Cart value must be 0 or greater.");
      }
      return null;
    }
    if (rule.triggerType === UpsellTriggerType.CartValueBetween) {
      if ((rule.min != null && rule.min < 0) || (rule.max != null && rule.max < 0)) {
        return localizeTerm(this, "merchelloUpsells_cartValueMinMaxError", "Minimum and maximum cart values must be 0 or greater.");
      }
      if (rule.min != null && rule.max != null && rule.min > rule.max) {
        return localizeTerm(this, "merchelloUpsells_cartValueRangeError", "Minimum cart value cannot exceed maximum cart value.");
      }
    }
    return null;
  }

  private _getPickerLabel(type: UpsellTriggerType): string {
    switch (type) {
      case UpsellTriggerType.ProductTypes: return localizeTerm(this, "merchelloUpsells_selectProductTypes", "Select product types");
      case UpsellTriggerType.ProductFilters: return localizeTerm(this, "merchelloUpsells_selectFilters", "Select filters");
      case UpsellTriggerType.Collections: return localizeTerm(this, "merchelloUpsells_selectCollections", "Select collections");
      case UpsellTriggerType.SpecificProducts: return localizeTerm(this, "merchelloCommon_selectProducts", "Select products");
      case UpsellTriggerType.Suppliers: return localizeTerm(this, "merchelloUpsells_selectSuppliers", "Select suppliers");
      default: return localizeTerm(this, "merchelloCommon_select", "Select");
    }
  }

  override render() {
    return html`
      ${this.rules.length === 0
        ? html`<div class="empty-state">${localizeTerm(this, "merchelloUpsells_noTriggerRules", "No trigger rules added. Add a rule to define when this upsell should appear.")}</div>`
        : nothing}
      ${this.rules.map((rule, index) => this._renderRule(rule, index))}
      <uui-button look="placeholder" @click=${this._handleAddRule} label=${localizeTerm(this, "merchelloUpsells_addTriggerRule", "Add trigger rule")}>
        <uui-icon name="icon-add"></uui-icon> ${localizeTerm(this, "merchelloUpsells_addTriggerRule", "Add trigger rule")}
      </uui-button>
    `;
  }

  private _renderRule(rule: UpsellTriggerRuleDto, index: number): unknown {
    const triggerChips = this._buildChips(rule.triggerIds, rule.triggerNames);
    const extractFilterChips = this._buildChips(rule.extractFilterIds, rule.extractFilterNames);

    return html`
      <div class="rule-card">
        <div class="rule-header">
          <uui-select
            label=${localizeTerm(this, "merchelloUpsells_triggerTypeRuleLabel", "Trigger type for rule %0%", index + 1)}
            .options=${getTriggerTypeSelectOptions(this, rule.triggerType)}
            @change=${(e: Event) => this._handleTypeChange(index, (e.target as HTMLSelectElement).value as UpsellTriggerType)}
          ></uui-select>
          <uui-button
            look="secondary"
            color="danger"
            compact
            label=${localizeTerm(this, "merchelloUpsells_removeTriggerRuleLabel", "Remove trigger rule %0%", index + 1)}
            @click=${() => this._handleRemoveRule(index)}
          >
            <uui-icon name="icon-trash"></uui-icon>
          </uui-button>
        </div>

        ${this._needsEntityPicker(rule.triggerType)
          ? html`
            <div class="rule-body">
              <div class="tags">
                ${triggerChips.length > 0
                  ? triggerChips.map((chip) => html`
                      <span class="chip">
                        <span>${chip.name}</span>
                        <uui-button compact label=${localizeTerm(this, "merchelloUpsells_removeItem", "Remove %0%", chip.name)} @click=${() => this._removeItem(index, rule, chip.id)}>
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      </span>
                    `)
                  : html`<span class="empty-selection">${localizeTerm(this, "merchelloUpsells_noTriggerItemsSelected", "No trigger items selected yet.")}</span>`}
              </div>
              <uui-button look="outline" @click=${() => this._openPicker(index, rule)} label=${this._getPickerLabel(rule.triggerType)}>
                ${this._getPickerLabel(rule.triggerType)}
              </uui-button>
            </div>

            ${this._supportsFilterExtraction(rule.triggerType)
              ? html`
                <div class="filter-extraction">
                  <label>
                    ${localizeTerm(
                      this,
                      "merchelloUpsells_extractFilterValuesLabel",
                      "Extract these filter values from matching trigger products for filter-matched recommendations (optional):",
                    )}
                  </label>
                  <div class="tags">
                    ${extractFilterChips.length > 0
                      ? extractFilterChips.map((chip) => html`
                          <span class="chip chip-filter">
                            <span>${chip.name}</span>
                            <uui-button compact label=${localizeTerm(this, "merchelloUpsells_removeFilter", "Remove filter %0%", chip.name)} @click=${() => this._removeFilter(index, rule, chip.id)}>
                              <uui-icon name="icon-wrong"></uui-icon>
                            </uui-button>
                          </span>
                        `)
                      : html`<span class="empty-selection">${localizeTerm(this, "merchelloUpsells_allFilterValuesExtracted", "All filter values on triggering products will be extracted when filter matching is enabled.")}</span>`}
                  </div>
                  <uui-button look="outline" @click=${() => this._openFilterValuePicker(index, rule)} label=${localizeTerm(this, "merchelloUpsells_selectFilterValuesToExtract", "Select filter values to extract")}>
                    ${localizeTerm(this, "merchelloUpsells_selectFilterValues", "Select filter values")}
                  </uui-button>
                </div>
              `
              : nothing}
          `
          : this._isCartValueTrigger(rule.triggerType)
            ? this._renderCartValueRule(rule, index)
            : nothing}
      </div>
    `;
  }

  private _renderCartValueRule(rule: UpsellTriggerRuleDto, index: number): unknown {
    const cartError = this._getCartValueError(rule);
    const step = getCurrencyStep(this._currencyCode);

    return html`
      <div class="rule-body cart-value-body">
        ${rule.triggerType === UpsellTriggerType.CartValueBetween
          ? html`
            <div class="cart-value-grid">
              <div class="cart-field">
                <uui-label for=${`cart-min-${index}`}>${localizeTerm(this, "merchelloUpsells_triggerMinCartValue", "Minimum cart value")}</uui-label>
                <uui-input
                  id=${`cart-min-${index}`}
                  type="number"
                  step=${step}
                  min="0"
                  label=${localizeTerm(this, "merchelloUpsells_triggerMinCartValue", "Minimum cart value")}
                  .value=${rule.min != null ? String(rule.min) : ""}
                  @input=${(e: Event) => this._handleCartValueChange(index, "min", (e.target as HTMLInputElement).value)}
                >
                  <span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>
                </uui-input>
              </div>
              <div class="cart-field">
                <uui-label for=${`cart-max-${index}`}>${localizeTerm(this, "merchelloUpsells_triggerMaxCartValue", "Maximum cart value")}</uui-label>
                <uui-input
                  id=${`cart-max-${index}`}
                  type="number"
                  step=${step}
                  min="0"
                  label=${localizeTerm(this, "merchelloUpsells_triggerMaxCartValue", "Maximum cart value")}
                  .value=${rule.max != null ? String(rule.max) : ""}
                  @input=${(e: Event) => this._handleCartValueChange(index, "max", (e.target as HTMLInputElement).value)}
                >
                  <span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>
                </uui-input>
              </div>
            </div>
          `
          : html`
            <div class="cart-field">
              <uui-label for=${`cart-val-${index}`}>
                ${rule.triggerType === UpsellTriggerType.MinimumCartValue
                  ? localizeTerm(this, "merchelloUpsells_triggerMinCartValue", "Minimum cart value")
                  : localizeTerm(this, "merchelloUpsells_triggerMaxCartValue", "Maximum cart value")}
              </uui-label>
              <uui-input
                id=${`cart-val-${index}`}
                type="number"
                step=${step}
                min="0"
                label=${rule.triggerType === UpsellTriggerType.MinimumCartValue
                  ? localizeTerm(this, "merchelloUpsells_triggerMinCartValue", "Minimum cart value")
                  : localizeTerm(this, "merchelloUpsells_triggerMaxCartValue", "Maximum cart value")}
                .value=${rule.value != null ? String(rule.value) : ""}
                @input=${(e: Event) => this._handleCartValueChange(index, "value", (e.target as HTMLInputElement).value)}
              >
                <span slot="prepend" class="currency-prefix">${this._currencySymbol}</span>
              </uui-input>
            </div>
          `}
        ${cartError ? html`<div class="validation-error" role="alert">${cartError}</div>` : nothing}
        <div class="cart-value-help">${localizeTerm(this, "merchelloUpsells_amountUsesStoreCurrency", "Amount uses store currency (%0%).", this._currencyCode)}</div>
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .rule-card {
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      padding: var(--uui-size-space-4);
      margin-bottom: var(--uui-size-space-3);
      background: var(--uui-color-surface);
    }

    .rule-header {
      display: flex;
      gap: var(--uui-size-space-3);
      align-items: center;
    }

    .rule-header uui-select {
      flex: 1;
    }

    .rule-body {
      margin-top: var(--uui-size-space-3);
    }

    .empty-state {
      margin-bottom: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .tags {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      margin-bottom: var(--uui-size-space-2);
    }

    .chip {
      display: inline-flex;
      align-items: center;
      gap: var(--uui-size-space-1);
      padding: 2px 4px 2px 10px;
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text);
    }

    .chip-filter {
      border-color: var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 12%, var(--uui-color-surface));
    }

    .empty-selection {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    .filter-extraction {
      margin-top: var(--uui-size-space-4);
      padding-top: var(--uui-size-space-3);
      border-top: 1px dashed var(--uui-color-border);
    }

    .filter-extraction label {
      display: block;
      font-size: 0.85em;
      color: var(--uui-color-text-alt);
      margin-bottom: var(--uui-size-space-2);
    }

    .cart-field {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .cart-value-body uui-input {
      width: 100%;
    }

    .currency-prefix {
      padding: 0 var(--uui-size-space-3);
      color: var(--uui-color-text-alt);
      font-weight: 500;
    }

    .cart-value-grid {
      display: grid;
      grid-template-columns: 1fr 1fr;
      gap: var(--uui-size-space-3);
    }

    .validation-error {
      margin-top: var(--uui-size-space-2);
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
    }

    .cart-value-help {
      margin-top: var(--uui-size-space-2);
      color: var(--uui-color-text-alt);
      font-size: 0.85em;
    }

    uui-button[look="placeholder"] {
      width: 100%;
    }
  `;
}

export default MerchelloUpsellTriggerRuleBuilderElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upsell-trigger-rule-builder": MerchelloUpsellTriggerRuleBuilderElement;
  }
}
