import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT, type UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UpsellEligibilityType, type UpsellEligibilityRuleDto } from "@upsells/types/upsell.types.js";
import { MERCHELLO_CUSTOMER_PICKER_MODAL } from "@customers/modals/customer-picker-modal.token.js";
import { MERCHELLO_SEGMENT_PICKER_MODAL } from "@customers/modals/segment-picker-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

function getEligibilityTypeSelectOptions(
  host: object | undefined,
  currentValue: UpsellEligibilityType,
): Array<{ name: string; value: string; selected: boolean }> {
  return [
    { name: localizeTerm(host, "merchelloUpsells_eligibilityEveryone", "Everyone"), value: String(UpsellEligibilityType.AllCustomers), selected: UpsellEligibilityType.AllCustomers === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_eligibilityCustomerSegments", "Customer segments"), value: String(UpsellEligibilityType.CustomerSegments), selected: UpsellEligibilityType.CustomerSegments === currentValue },
    { name: localizeTerm(host, "merchelloUpsells_eligibilitySpecificCustomers", "Specific customers"), value: String(UpsellEligibilityType.SpecificCustomers), selected: UpsellEligibilityType.SpecificCustomers === currentValue },
  ];
}

interface SelectedChip {
  id: string;
  name: string;
}

@customElement("merchello-upsell-eligibility-rule-builder")
export class MerchelloUpsellEligibilityRuleBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) rules: UpsellEligibilityRuleDto[] = [];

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
    this.rules = [...this.rules, {
      eligibilityType: UpsellEligibilityType.AllCustomers,
      eligibilityIds: [],
      eligibilityNames: [],
    }];
    this._dispatchChange();
  }

  private _handleRemoveRule(index: number): void {
    this.rules = this.rules.filter((_, i) => i !== index);
    this._dispatchChange();
  }

  private _handleUpdateRule(index: number, updates: Partial<UpsellEligibilityRuleDto>): void {
    this.rules = this.rules.map((rule, i) => (i === index ? { ...rule, ...updates } : rule));
    this._dispatchChange();
  }

  private _handleTypeChange(index: number, eligibilityType: UpsellEligibilityType): void {
    this._handleUpdateRule(index, {
      eligibilityType,
      eligibilityIds: [],
      eligibilityNames: [],
    });
  }

  private _needsPicker(type: UpsellEligibilityType): boolean {
    return type === UpsellEligibilityType.CustomerSegments || type === UpsellEligibilityType.SpecificCustomers;
  }

  private _hasEveryoneWithRestrictive(): boolean {
    const hasEveryone = this.rules.some((r) => r.eligibilityType === UpsellEligibilityType.AllCustomers);
    const hasRestrictive = this.rules.some((r) => r.eligibilityType !== UpsellEligibilityType.AllCustomers);
    return hasEveryone && hasRestrictive;
  }

  private _buildChips(ids?: string[], names?: string[]): SelectedChip[] {
    return (ids ?? []).map((id, idx) => ({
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

  private async _openPicker(index: number, rule: UpsellEligibilityRuleDto): Promise<void> {
    if (!this.#modalManager) return;

    if (rule.eligibilityType === UpsellEligibilityType.CustomerSegments) {
      const modal = this.#modalManager.open(this, MERCHELLO_SEGMENT_PICKER_MODAL, {
        data: { excludeIds: rule.eligibilityIds ?? [], multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedIds?.length) return;
      const currentRule = this.rules[index];
      if (!currentRule || currentRule.eligibilityType !== rule.eligibilityType) return;
      const merged = this._mergeSelections(
        currentRule.eligibilityIds,
        currentRule.eligibilityNames,
        result.selectedIds,
        result.selectedNames
      );
      this._handleUpdateRule(index, {
        eligibilityIds: merged.ids,
        eligibilityNames: merged.names,
      });
    } else if (rule.eligibilityType === UpsellEligibilityType.SpecificCustomers) {
      const modal = this.#modalManager.open(this, MERCHELLO_CUSTOMER_PICKER_MODAL, {
        data: { excludeCustomerIds: rule.eligibilityIds ?? [], multiSelect: true },
      });
      const result = await modal.onSubmit().catch(() => undefined);
      if (!this.isConnected || !result?.selectedCustomerIds?.length) return;
      const customerNames = await Promise.all(
        result.selectedCustomerIds.map(async (customerId) => {
          try {
            const { data } = await MerchelloApi.getCustomer(customerId);
            if (!data) return customerId;
            return [data.firstName, data.lastName].filter(Boolean).join(" ") || data.email || customerId;
          } catch {
            return customerId;
          }
        })
      );
      if (!this.isConnected) return;
      const currentRule = this.rules[index];
      if (!currentRule || currentRule.eligibilityType !== rule.eligibilityType) return;

      const merged = this._mergeSelections(
        currentRule.eligibilityIds,
        currentRule.eligibilityNames,
        result.selectedCustomerIds,
        customerNames
      );

      this._handleUpdateRule(index, {
        eligibilityIds: merged.ids,
        eligibilityNames: merged.names,
      });
    }
  }

  private _removeItem(index: number, rule: UpsellEligibilityRuleDto, idToRemove: string): void {
    const next = this._removeById(rule.eligibilityIds, rule.eligibilityNames, idToRemove);
    this._handleUpdateRule(index, {
      eligibilityIds: next.ids,
      eligibilityNames: next.names,
    });
  }

  private _getPickerLabel(type: UpsellEligibilityType): string {
    switch (type) {
      case UpsellEligibilityType.CustomerSegments: return localizeTerm(this, "merchelloUpsells_selectSegments", "Select segments");
      case UpsellEligibilityType.SpecificCustomers: return localizeTerm(this, "merchelloUpsells_selectCustomers", "Select customers");
      default: return localizeTerm(this, "merchelloCommon_select", "Select");
    }
  }

  override render() {
    return html`
      ${this.rules.length === 0
        ? html`<div class="empty-state">${localizeTerm(this, "merchelloUpsells_noEligibilityRules", "No eligibility rules added. This upsell is available to everyone.")}</div>`
        : nothing}
      ${this._hasEveryoneWithRestrictive()
        ? html`
            <div class="warning-banner" role="alert">
              ${localizeTerm(
                this,
                "merchelloUpsells_everyoneOverrideWarning",
                "Eligibility rules use OR logic. Because an \"Everyone\" rule is included, this upsell will be shown to all customers regardless of other segment or customer rules.",
              )}
            </div>
          `
        : nothing}
      ${this.rules.map((rule, index) => this._renderRule(rule, index))}
      <uui-button look="placeholder" @click=${this._handleAddRule} label=${localizeTerm(this, "merchelloUpsells_addEligibilityRule", "Add eligibility rule")}>
        <uui-icon name="icon-add"></uui-icon> ${localizeTerm(this, "merchelloUpsells_addEligibilityRule", "Add eligibility rule")}
      </uui-button>
    `;
  }

  private _renderRule(rule: UpsellEligibilityRuleDto, index: number): unknown {
    const chips = this._buildChips(rule.eligibilityIds, rule.eligibilityNames);

    return html`
      <div class="rule-card">
        <div class="rule-header">
          <uui-select
            label=${localizeTerm(this, "merchelloUpsells_eligibilityTypeRuleLabel", "Eligibility type for rule %0%", index + 1)}
            .options=${getEligibilityTypeSelectOptions(this, rule.eligibilityType)}
            @change=${(e: Event) => this._handleTypeChange(index, (e.target as HTMLSelectElement).value as UpsellEligibilityType)}
          ></uui-select>
          <uui-button
            look="secondary"
            color="danger"
            compact
            label=${localizeTerm(this, "merchelloUpsells_removeEligibilityRuleLabel", "Remove eligibility rule %0%", index + 1)}
            @click=${() => this._handleRemoveRule(index)}
          >
            <uui-icon name="icon-trash"></uui-icon>
          </uui-button>
        </div>

        ${this._needsPicker(rule.eligibilityType)
          ? html`
            <div class="rule-body">
              <div class="tags">
                ${chips.length > 0
                  ? chips.map((chip) => html`
                      <span class="chip">
                        <span>${chip.name}</span>
                        <uui-button compact label=${localizeTerm(this, "merchelloUpsells_removeItem", "Remove %0%", chip.name)} @click=${() => this._removeItem(index, rule, chip.id)}>
                          <uui-icon name="icon-wrong"></uui-icon>
                        </uui-button>
                      </span>
                    `)
                  : html`<span class="empty-selection">${localizeTerm(this, "merchelloUpsells_noItemsSelectedYet", "No items selected yet.")}</span>`}
              </div>
              <uui-button look="outline" @click=${() => this._openPicker(index, rule)} label=${this._getPickerLabel(rule.eligibilityType)}>
                ${this._getPickerLabel(rule.eligibilityType)}
              </uui-button>
            </div>
          `
          : nothing}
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

    .warning-banner {
      margin-bottom: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      border-radius: var(--uui-border-radius);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      background: color-mix(in srgb, var(--merchello-color-warning-status-background, #8a6500) 10%, var(--uui-color-surface));
      color: var(--uui-color-text);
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

    .empty-selection {
      color: var(--uui-color-text-alt);
      font-size: var(--uui-type-small-size);
    }

    uui-button[look="placeholder"] {
      width: 100%;
    }
  `;
}

export default MerchelloUpsellEligibilityRuleBuilderElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-upsell-eligibility-rule-builder": MerchelloUpsellEligibilityRuleBuilderElement;
  }
}
