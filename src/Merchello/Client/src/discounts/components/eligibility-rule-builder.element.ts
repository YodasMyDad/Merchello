import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type { DiscountEligibilityRuleEdit } from "@discounts/types/discount.types.js";
import { DiscountEligibilityType } from "@discounts/types/discount.types.js";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import { MERCHELLO_SEGMENT_PICKER_MODAL } from "@customers/modals/segment-picker-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

/** Get localized label for an eligibility type */
function getEligibilityTypeLabel(host: object | undefined, eligibilityType: DiscountEligibilityType): string {
  switch (eligibilityType) {
    case DiscountEligibilityType.AllCustomers:
      return localizeTerm(host, "merchelloDiscounts_eligibilityEveryone", "Everyone");
    case DiscountEligibilityType.CustomerSegments:
      return localizeTerm(host, "merchelloDiscounts_eligibilityCustomerSegments", "Customer segments");
    case DiscountEligibilityType.SpecificCustomers:
      return localizeTerm(host, "merchelloDiscounts_eligibilitySpecificCustomers", "Specific customers");
    default:
      return localizeTerm(host, "merchelloCommon_unknown", "Unknown");
  }
}

/** Get select options for eligibility type dropdown with selected state */
function getEligibilityTypeSelectOptions(
  host: object | undefined,
  currentValue: DiscountEligibilityType,
): Array<{ name: string; value: string; selected: boolean }> {
  return [
    DiscountEligibilityType.AllCustomers,
    DiscountEligibilityType.CustomerSegments,
    DiscountEligibilityType.SpecificCustomers,
  ].map((value) => ({
    name: getEligibilityTypeLabel(host, value),
    value: String(value),
    selected: value === currentValue,
  }));
}

@customElement("merchello-eligibility-rule-builder")
export class MerchelloEligibilityRuleBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) rules: DiscountEligibilityRuleEdit[] = [];
  @property({ type: Boolean }) readonly = false;

  @state() private _editingRule?: { index: number; rule: DiscountEligibilityRuleEdit };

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
    const newRule: DiscountEligibilityRuleEdit = {
      id: crypto.randomUUID(),
      eligibilityType: DiscountEligibilityType.AllCustomers,
      eligibilityIds: null,
      eligibilityNames: null,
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

  private _handleUpdateRule(index: number, updates: Partial<DiscountEligibilityRuleEdit>): void {
    if (this.readonly) return;
    this.rules = this.rules.map((rule, i) => (i === index ? { ...rule, ...updates } : rule));
    if (this._editingRule?.index === index) {
      this._editingRule = { index, rule: this.rules[index] };
    }
    this._dispatchChange();
  }

  private _handleEligibilityTypeChange(index: number, eligibilityType: DiscountEligibilityType): void {
    // Clear IDs when changing eligibility type
    this._handleUpdateRule(index, {
      eligibilityType,
      eligibilityIds: eligibilityType === DiscountEligibilityType.AllCustomers ? null : [],
      eligibilityNames: eligibilityType === DiscountEligibilityType.AllCustomers ? null : [],
    });
  }

  private _appendEligibility(
    index: number,
    rule: DiscountEligibilityRuleEdit,
    pickedIds: string[],
    pickedNames: string[],
  ): void {
    const existingIds = rule.eligibilityIds ?? [];
    const existingNames = existingIds.map((id, i) => rule.eligibilityNames?.[i] ?? id);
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
      eligibilityIds: nextIds,
      eligibilityNames: nextNames,
    });
  }

  private _getEligibilityTypeLabel(eligibilityType: DiscountEligibilityType): string {
    return getEligibilityTypeLabel(this, eligibilityType);
  }

  private _getTypeIcon(eligibilityType: DiscountEligibilityType): string {
    switch (eligibilityType) {
      case DiscountEligibilityType.AllCustomers:
        return "icon-globe";
      case DiscountEligibilityType.CustomerSegments:
        return "icon-users";
      case DiscountEligibilityType.SpecificCustomers:
        return "icon-user";
      default:
        return "icon-user";
    }
  }

  private async _openCustomerPicker(index: number, rule: DiscountEligibilityRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
      data: {
        excludeCustomerIds: rule.eligibilityIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedCustomerIds?.length) {
      // Fetch customer names in parallel with guaranteed 1:1 fallback so IDs and names never drift
      const names = await Promise.all(
        result.selectedCustomerIds.map(async (customerId) => {
          const { data } = await MerchelloApi.getCustomer(customerId);
          if (data) {
            return [data.firstName, data.lastName].filter(Boolean).join(" ") || data.email || customerId;
          }
          return localizeTerm(this, "merchelloDiscounts_unknownCustomer", "Unknown Customer");
        }),
      );
      if (!this.isConnected) return;

      this._appendEligibility(index, rule, result.selectedCustomerIds, names);
    }
  }

  private async _openSegmentPicker(index: number, rule: DiscountEligibilityRuleEdit): Promise<void> {
    if (!this.#modalManager) return;

    const modal = this.#modalManager.open(this, MERCHELLO_SEGMENT_PICKER_MODAL, {
      data: {
        excludeIds: rule.eligibilityIds ?? [],
        multiSelect: true,
      },
    });

    const result = await modal.onSubmit().catch(() => undefined);
    if (!this.isConnected) return;
    if (result?.selectedIds?.length) {
      this._appendEligibility(index, rule, result.selectedIds, result.selectedNames ?? []);
    }
  }

  private _removeEligibilityItemById(index: number, rule: DiscountEligibilityRuleEdit, idToRemove: string): void {
    const existingIds = rule.eligibilityIds ?? [];
    const existingNames = existingIds.map((id, i) => rule.eligibilityNames?.[i] ?? id);
    const removeIdx = existingIds.indexOf(idToRemove);
    if (removeIdx === -1) return;

    const newIds = existingIds.filter((_, i) => i !== removeIdx);
    const newNames = existingNames.filter((_, i) => i !== removeIdx);

    this._handleUpdateRule(index, {
      eligibilityIds: newIds,
      eligibilityNames: newNames,
    });
  }

  private _getPickerButtonLabel(eligibilityType: DiscountEligibilityType): string {
    switch (eligibilityType) {
      case DiscountEligibilityType.SpecificCustomers:
        return localizeTerm(this, "merchelloDiscounts_selectCustomers", "Select customers");
      case DiscountEligibilityType.CustomerSegments:
        return localizeTerm(this, "merchelloDiscounts_selectSegments", "Select segments");
      default:
        return localizeTerm(this, "merchelloDiscounts_selectItems", "Select items");
    }
  }

  private async _openPicker(index: number, rule: DiscountEligibilityRuleEdit): Promise<void> {
    switch (rule.eligibilityType) {
      case DiscountEligibilityType.SpecificCustomers:
        await this._openCustomerPicker(index, rule);
        break;
      case DiscountEligibilityType.CustomerSegments:
        await this._openSegmentPicker(index, rule);
        break;
    }
  }

  private _renderRuleCard(rule: DiscountEligibilityRuleEdit, index: number): unknown {
    const isEditing = !this.readonly && this._editingRule?.index === index;
    const hasSelection = rule.eligibilityIds && rule.eligibilityIds.length > 0;

    return html`
      <div class="rule-card">
        <div class="rule-header">
          <div class="rule-type">
            <uui-icon name=${this._getTypeIcon(rule.eligibilityType)}></uui-icon>
            <span>${this._getEligibilityTypeLabel(rule.eligibilityType)}</span>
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
                  <uui-label slot="label">${localizeTerm(this, "merchelloDiscounts_whoCanUse", "Who can use this discount?")}</uui-label>
                  <uui-select
                    label=${localizeTerm(this, "merchelloDiscounts_whoCanUse", "Who can use this discount?")}
                    .options=${getEligibilityTypeSelectOptions(this, rule.eligibilityType)}
                    @change=${(e: Event) =>
                      this._handleEligibilityTypeChange(index, (e.target as HTMLSelectElement).value as DiscountEligibilityType)}
                  ></uui-select>
                </uui-form-layout-item>

                ${rule.eligibilityType !== DiscountEligibilityType.AllCustomers
                  ? html`
                      <div class="selection-area">
                        <uui-button look="secondary" label=${this._getPickerButtonLabel(rule.eligibilityType)} @click=${() => this._openPicker(index, rule)}>
                          <uui-icon name="icon-search"></uui-icon>
                          ${this._getPickerButtonLabel(rule.eligibilityType)}
                        </uui-button>
                        ${hasSelection
                          ? html`
                              <uui-ref-list>
                                ${(rule.eligibilityIds ?? []).map((id, itemIndex) => {
                                  const name = rule.eligibilityNames?.[itemIndex] ?? id;
                                  return html`
                                    <uui-ref-node name=${name}>
                                      <uui-icon slot="icon" name=${this._getTypeIcon(rule.eligibilityType)}></uui-icon>
                                      <uui-action-bar slot="actions">
                                        <uui-button
                                          label=${localizeTerm(this, "merchelloDiscounts_removeItem", "Remove %0%", name)}
                                          @click=${(e: Event) => {
                                            e.stopPropagation();
                                            this._removeEligibilityItemById(index, rule, id);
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
                  : html`
                      <div class="info-message">
                        <uui-icon name="icon-info"></uui-icon>
                        <span>${localizeTerm(this, "merchelloDiscounts_availableToAll", "This discount will be available to all customers.")}</span>
                      </div>
                    `}
              </div>
            `
          : html`
              <div class="rule-summary">
                ${rule.eligibilityType === DiscountEligibilityType.AllCustomers
                  ? html`<span>${localizeTerm(this, "merchelloDiscounts_availableToEveryone", "Available to everyone")}</span>`
                  : html`
                      <span>
                        ${hasSelection
                          ? rule.eligibilityIds?.length === 1
                            ? localizeTerm(this, "merchelloDiscounts_itemsSelectedSingular", "%0% item selected", rule.eligibilityIds.length)
                            : localizeTerm(this, "merchelloDiscounts_itemsSelectedPlural", "%0% items selected", rule.eligibilityIds?.length ?? 0)
                          : localizeTerm(this, "merchelloDiscounts_noItemsSelected", "No items selected")}
                      </span>
                    `}
              </div>
            `}
      </div>
    `;
  }

  override render() {
    const hasEveryoneAndRestricted =
      this.rules.some((r) => r.eligibilityType === DiscountEligibilityType.AllCustomers) &&
      this.rules.some((r) => r.eligibilityType !== DiscountEligibilityType.AllCustomers);

    return html`
      <div class="eligibility-rule-builder">
        <div class="builder-header">
          <span class="builder-title">${localizeTerm(this, "merchelloDiscounts_customerEligibility", "Customer Eligibility")}</span>
          <span class="builder-description">
            ${localizeTerm(
              this,
              "merchelloDiscounts_customerEligibilityDescription",
              "Define who can use this discount (customers matching any rule are eligible)",
            )}
          </span>
        </div>

        ${hasEveryoneAndRestricted
          ? html`
              <div class="info-message warning-message" role="alert">
                <uui-icon name="icon-alert"></uui-icon>
                <span>
                  ${localizeTerm(
                    this,
                    "merchelloDiscounts_everyoneOverrideWarning",
                    "An \"Everyone\" rule overrides more specific customer or segment restrictions. Remove the \"Everyone\" rule to restrict access.",
                  )}
                </span>
              </div>
            `
          : nothing}

        ${this.rules.length === 0
          ? html`
              <div class="empty-state">
                <uui-icon name="icon-users"></uui-icon>
                <p>
                  ${localizeTerm(
                    this,
                    "merchelloDiscounts_noEligibilityRules",
                    "No eligibility rules defined. By default, the discount is available to everyone.",
                  )}
                </p>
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
                label=${localizeTerm(this, "merchelloDiscounts_addEligibilityRule", "Add eligibility rule")}
                @click=${this._handleAddRule}
              >
                <uui-icon name="icon-add"></uui-icon>
                ${localizeTerm(this, "merchelloDiscounts_addEligibilityRule", "Add eligibility rule")}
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

    .eligibility-rule-builder {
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

    .rule-type uui-icon {
      color: var(--uui-color-interactive);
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

    .info-message {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
      color: var(--uui-color-text-alt);
    }

    .info-message uui-icon {
      color: var(--uui-color-interactive);
    }

    .warning-message {
      border: 1px solid var(--uui-color-warning);
      color: var(--uui-color-text);
    }

    .warning-message uui-icon {
      color: var(--uui-color-warning-standalone);
    }

    uui-form-layout-item {
      margin: 0;
    }

    uui-select {
      width: 100%;
    }
  `;
}

export default MerchelloEligibilityRuleBuilderElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-eligibility-rule-builder": MerchelloEligibilityRuleBuilderElement;
  }
}
