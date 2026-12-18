import { LitElement, html, css, nothing, customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import type { PropertyValues } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type {
  CollectionRuleDto,
  CollectionRuleField,
  CollectionRuleMatchMode,
  CollectionRuleOperator,
  ProductTagDto,
  ProductTypeDto,
  SmartCollectionPreviewResultDto,
} from "@products/types/product.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import {
  COLLECTION_RULE_FIELDS,
  createDefaultCollectionRule,
  getDefaultValueForField,
  getRuleFieldKey,
  getRuleOperatorKey,
  getSupportedOperatorsForField,
  isBooleanRuleField,
  isNumericRuleField,
} from "@collections/utils/collection-rules.utils.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { getProductDetailHref } from "@shared/utils/navigation.js";
import { formatNumber } from "@shared/utils/formatting.js";
import { localizeStatusLabel, localizeTerm } from "@localization/utils/localize.js";

export interface CollectionRulesChangedDetail {
  ruleMatchMode: CollectionRuleMatchMode;
  rules: CollectionRuleDto[];
}

@customElement("merchello-collection-rules-builder")
export class MerchelloCollectionRulesBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: String })
  public ruleMatchMode: CollectionRuleMatchMode = "All";

  @property({ attribute: false })
  public rules: CollectionRuleDto[] = [];

  @property({ type: Boolean })
  public readonly = false;

  @property({ attribute: false })
  public productTypes: ProductTypeDto[] = [];

  @property({ attribute: false })
  public knownVendors: string[] = [];

  @property({ attribute: false })
  public knownTags: ProductTagDto[] = [];

  @state() private _isPreviewing = false;
  @state() private _previewResult: SmartCollectionPreviewResultDto | null = null;
  @state() private _previewError: string | null = null;
  @state() private _openAutocompleteIndex: number | null = null;
  @state() private _highlightedSuggestionIndex = -1;

  #isConnected = false;
  #lastRulesSignature = "";

  #handleStoreChanged = (): void => {
    this._previewResult = null;
    this._previewError = null;
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
  }

  override disconnectedCallback(): void {
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  protected override willUpdate(changedProperties: PropertyValues): void {
    super.willUpdate(changedProperties);
    if (changedProperties.has("rules") || changedProperties.has("ruleMatchMode")) {
      const sig = JSON.stringify({ ruleMatchMode: this.ruleMatchMode, rules: this.rules });
      if (sig !== this.#lastRulesSignature) {
        this.#lastRulesSignature = sig;
        this._previewResult = null;
        this._previewError = null;
      }
    }
  }

  private _emitChange(ruleMatchMode: CollectionRuleMatchMode, rules: CollectionRuleDto[]): void {
    this._previewResult = null;
    this._previewError = null;
    this.dispatchEvent(
      new CustomEvent<CollectionRulesChangedDetail>("rules-change", {
        detail: { ruleMatchMode, rules },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private _handleMatchModeChange(mode: CollectionRuleMatchMode): void {
    if (this.readonly) return;
    this._emitChange(mode, this.rules);
  }

  private _handleAddRule(): void {
    if (this.readonly) return;
    this._emitChange(this.ruleMatchMode, [...this.rules, createDefaultCollectionRule("Tag")]);
  }

  private _handleRemoveRule(index: number): void {
    if (this.readonly) return;
    const next = this.rules.filter((_, i) => i !== index);
    this._emitChange(this.ruleMatchMode, next);
  }

  private _handleFieldChange(index: number, field: CollectionRuleField): void {
    if (this.readonly) return;
    const supported = getSupportedOperatorsForField(field);
    const current = this.rules[index];
    const nextOp = supported.includes(current.operator) ? current.operator : supported[0];
    let nextValue = getDefaultValueForField(field);
    if (field === "ProductType" && (nextOp === "Equals" || nextOp === "NotEquals") && this.productTypes.length > 0) {
      nextValue = this.productTypes[0].id;
    }

    const next = this.rules.map((r, i) => (i === index ? { field, operator: nextOp, value: nextValue } : r));
    this._emitChange(this.ruleMatchMode, next);
  }

  private _handleOperatorChange(index: number, operator: CollectionRuleOperator): void {
    if (this.readonly) return;
    const current = this.rules[index];
    let nextValue = current.value;

    if (current.field === "ProductType" && this.productTypes.length > 0) {
      const wasExact = current.operator === "Equals" || current.operator === "NotEquals";
      const isExact = operator === "Equals" || operator === "NotEquals";
      if (wasExact !== isExact) {
        const normalized = current.value.trim().toLowerCase();
        const matched = this.productTypes.find(
          (pt) =>
            pt.id.toLowerCase() === normalized ||
            (pt.alias ?? "").toLowerCase() === normalized ||
            pt.name.toLowerCase() === normalized,
        );
        if (isExact) {
          nextValue = matched ? matched.id : this.productTypes[0].id;
        } else {
          nextValue = matched ? matched.name : "";
        }
      }
    }

    const next = this.rules.map((r, i) => (i === index ? { ...r, operator, value: nextValue } : r));
    this._emitChange(this.ruleMatchMode, next);
  }

  private _handleValueChange(index: number, value: string): void {
    if (this.readonly) return;
    const next = this.rules.map((r, i) => (i === index ? { ...r, value } : r));
    this._emitChange(this.ruleMatchMode, next);
  }

  private _getAutocompleteSuggestions(field: "Vendor" | "Tag", rawValue: string): string[] {
    const source = field === "Vendor" ? this.knownVendors : this.knownTags.map((t) => t.name);
    const term = rawValue.trim().toLowerCase();
    const filtered = term ? source.filter((item) => item.toLowerCase().includes(term)) : source;
    return filtered.slice(0, 12);
  }

  private _handleComboboxKeydown(
    e: KeyboardEvent,
    index: number,
    suggestions: string[],
  ): void {
    if (suggestions.length === 0) return;

    if (e.key === "ArrowDown") {
      e.preventDefault();
      this._openAutocompleteIndex = index;
      this._highlightedSuggestionIndex = (this._highlightedSuggestionIndex + 1) % suggestions.length;
    } else if (e.key === "ArrowUp") {
      e.preventDefault();
      this._openAutocompleteIndex = index;
      this._highlightedSuggestionIndex =
        this._highlightedSuggestionIndex <= 0 ? suggestions.length - 1 : this._highlightedSuggestionIndex - 1;
    } else if (e.key === "Enter" && this._openAutocompleteIndex === index && this._highlightedSuggestionIndex >= 0) {
      e.preventDefault();
      const chosen = suggestions[this._highlightedSuggestionIndex];
      if (chosen) {
        this._handleValueChange(index, chosen);
      }
      this._openAutocompleteIndex = null;
      this._highlightedSuggestionIndex = -1;
    } else if (e.key === "Escape" && this._openAutocompleteIndex === index) {
      e.preventDefault();
      this._openAutocompleteIndex = null;
      this._highlightedSuggestionIndex = -1;
    }
  }

  private _isRelativeDateValue(value: string): boolean {
    return /^-?\d{1,5}d$/i.test(value.trim());
  }

  private _parseRelativeDays(value: string): string {
    const match = value.trim().match(/^-?(\d{1,5})d$/i);
    return match ? match[1] : "30";
  }

  private _parseIsoDate(value: string): string {
    const trimmed = value.trim();
    return /^\d{4}-\d{2}-\d{2}$/.test(trimmed) ? trimmed : "";
  }

  private async _handlePreview(): Promise<void> {
    if (this._isPreviewing) return;
    this._isPreviewing = true;
    this._previewError = null;

    const { data, error } = await MerchelloApi.previewSmartCollectionRules({
      ruleMatchMode: this.ruleMatchMode,
      rules: this.rules,
      maxSampleItems: 12,
    });

    if (!this.#isConnected) return;
    this._isPreviewing = false;

    if (error) {
      this._previewError = error.message;
      this._previewResult = null;
      return;
    }

    this._previewResult = data ?? null;
  }

  private _renderValueControl(rule: CollectionRuleDto, index: number): unknown {
    const valueAriaLabel = localizeTerm(this, "merchelloCollections_ruleValueLabel", "Condition value");

    if (isBooleanRuleField(rule.field)) {
      const boolValue = rule.value.toLowerCase() === "false" ? "false" : "true";
      const options = [
        { name: localizeTerm(this, "merchelloCommon_yes", "Yes"), value: "true", selected: boolValue === "true" },
        { name: localizeTerm(this, "merchelloCommon_no", "No"), value: "false", selected: boolValue === "false" },
      ];
      return html`
        <uui-select
          label=${valueAriaLabel}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${(e: Event) => this._handleValueChange(index, (e.target as HTMLSelectElement).value)}
        ></uui-select>
      `;
    }

    if (
      rule.field === "ProductType" &&
      (rule.operator === "Equals" || rule.operator === "NotEquals") &&
      this.productTypes.length > 0
    ) {
      const normalized = rule.value.trim().toLowerCase();
      let hasMatchedOption = false;
      const typeOptions = this.productTypes.map((pt) => {
        const isSelected =
          Boolean(normalized) &&
          (normalized === pt.id.toLowerCase() ||
            normalized === (pt.alias ?? "").toLowerCase() ||
            normalized === pt.name.toLowerCase());
        if (isSelected) {
          hasMatchedOption = true;
        }
        return { name: pt.name, value: pt.id, selected: isSelected };
      });
      const options = [
        {
          name: localizeTerm(this, "merchelloCollections_selectProductType", "Select product type..."),
          value: "",
          selected: !normalized,
        },
        ...typeOptions,
      ];
      if (normalized && !hasMatchedOption) {
        options.push({
          name: rule.value.trim(),
          value: rule.value.trim(),
          selected: true,
        });
      }
      return html`
        <uui-select
          label=${valueAriaLabel}
          .options=${options}
          ?disabled=${this.readonly}
          @change=${(e: Event) => this._handleValueChange(index, (e.target as HTMLSelectElement).value)}
        ></uui-select>
      `;
    }

    if (isNumericRuleField(rule.field)) {
      return html`
        <uui-input
          type="number"
          step="0.01"
          min="0"
          label=${valueAriaLabel}
          placeholder="0.00"
          .value=${rule.value}
          ?disabled=${this.readonly}
          @input=${(e: Event) => this._handleValueChange(index, (e.target as HTMLInputElement).value)}
        ></uui-input>
      `;
    }

    if (rule.field === "DateCreated") {
      const isRelative = !rule.value.trim() || this._isRelativeDateValue(rule.value);
      const modeOptions = [
        {
          name: localizeTerm(this, "merchelloCollections_dateModeRelative", "Last N days"),
          value: "relative",
          selected: isRelative,
        },
        {
          name: localizeTerm(this, "merchelloCollections_dateModeFixed", "Specific date"),
          value: "fixed",
          selected: !isRelative,
        },
      ];
      const todayIso = new Date().toISOString().slice(0, 10);

      return html`
        <div class="date-value-cell">
          <uui-select
            class="date-mode-select"
            label=${localizeTerm(this, "merchelloCollections_dateModeLabel", "Date mode")}
            .options=${modeOptions}
            ?disabled=${this.readonly}
            @change=${(e: Event) => {
              const mode = (e.target as HTMLSelectElement).value;
              if (mode === "relative") {
                this._handleValueChange(index, `${this._parseRelativeDays(rule.value)}d`);
              } else {
                this._handleValueChange(index, this._parseIsoDate(rule.value) || todayIso);
              }
            }}
          ></uui-select>
          ${isRelative
            ? html`
                <div class="relative-days-wrap">
                  <uui-input
                    type="number"
                    min="1"
                    max="99999"
                    step="1"
                    label=${localizeTerm(this, "merchelloCollections_relativeDaysLabel", "Days")}
                    .value=${this._parseRelativeDays(rule.value)}
                    ?disabled=${this.readonly}
                    @input=${(e: Event) => {
                      const raw = (e.target as HTMLInputElement).value.trim();
                      this._handleValueChange(index, raw ? `${raw}d` : "");
                    }}
                  ></uui-input>
                  <span class="days-suffix">${localizeTerm(this, "merchelloCommon_days", "days")}</span>
                </div>
              `
            : html`
                <uui-input
                  type="date"
                  label=${valueAriaLabel}
                  .value=${this._parseIsoDate(rule.value)}
                  ?disabled=${this.readonly}
                  @input=${(e: Event) => this._handleValueChange(index, (e.target as HTMLInputElement).value)}
                ></uui-input>
              `}
        </div>
      `;
    }

    if (rule.field === "Vendor" || rule.field === "Tag") {
      const suggestions = this._getAutocompleteSuggestions(rule.field, rule.value);
      const isOpen = !this.readonly && this._openAutocompleteIndex === index && suggestions.length > 0;
      const listboxId = `smart-collection-suggestions-${index}`;
      const placeholder =
        rule.field === "Vendor"
          ? localizeTerm(this, "merchelloCollections_vendorPlaceholder", "e.g., Acme")
          : localizeTerm(this, "merchelloCollections_tagPlaceholder", "e.g., summer");

      return html`
        <div class="combobox-wrap">
          <input
            type="text"
            class="combobox-input"
            role="combobox"
            aria-label=${valueAriaLabel}
            aria-autocomplete="list"
            aria-expanded=${isOpen ? "true" : "false"}
            aria-controls=${listboxId}
            aria-activedescendant=${isOpen && this._highlightedSuggestionIndex >= 0
              ? `${listboxId}-opt-${this._highlightedSuggestionIndex}`
              : ""}
            placeholder=${placeholder}
            .value=${rule.value}
            ?disabled=${this.readonly}
            @focus=${() => {
              this._openAutocompleteIndex = index;
              this._highlightedSuggestionIndex = -1;
            }}
            @blur=${() => {
              window.setTimeout(() => {
                if (this._openAutocompleteIndex === index) {
                  this._openAutocompleteIndex = null;
                  this._highlightedSuggestionIndex = -1;
                }
              }, 120);
            }}
            @keydown=${(e: KeyboardEvent) => this._handleComboboxKeydown(e, index, suggestions)}
            @input=${(e: Event) => {
              this._openAutocompleteIndex = index;
              this._highlightedSuggestionIndex = -1;
              this._handleValueChange(index, (e.target as HTMLInputElement).value);
            }}
          />
          ${isOpen
            ? html`
                <div class="combobox-dropdown" id=${listboxId} role="listbox" aria-label=${valueAriaLabel}>
                  ${suggestions.map(
                    (suggestion, sIdx) => html`
                      <button
                        type="button"
                        id="${listboxId}-opt-${sIdx}"
                        role="option"
                        aria-selected=${this._highlightedSuggestionIndex === sIdx ? "true" : "false"}
                        class="combobox-option ${this._highlightedSuggestionIndex === sIdx ? "highlighted" : ""}"
                        @mousedown=${(e: MouseEvent) => {
                          e.preventDefault();
                          this._handleValueChange(index, suggestion);
                          this._openAutocompleteIndex = null;
                          this._highlightedSuggestionIndex = -1;
                        }}
                      >
                        ${suggestion}
                      </button>
                    `,
                  )}
                </div>
              `
            : nothing}
        </div>
      `;
    }

    return html`
      <uui-input
        type="text"
        label=${valueAriaLabel}
        placeholder=${localizeTerm(this, "merchelloCollections_ruleValuePlaceholder", "Enter value...")}
        .value=${rule.value}
        ?disabled=${this.readonly}
        @input=${(e: Event) => this._handleValueChange(index, (e.target as HTMLInputElement).value)}
      ></uui-input>
    `;
  }

  private _renderRuleRow(rule: CollectionRuleDto, index: number): unknown {
    const fieldOptions = COLLECTION_RULE_FIELDS.map((field) => {
      const info = getRuleFieldKey(field);
      return {
        name: localizeTerm(this, info.key, info.fallback),
        value: field,
        selected: rule.field === field,
      };
    });

    const supportedOperators = getSupportedOperatorsForField(rule.field);
    const operatorOptions = supportedOperators.map((op) => {
      const info = getRuleOperatorKey(rule.field, op);
      return {
        name: localizeTerm(this, info.key, info.fallback),
        value: op,
        selected: rule.operator === op,
      };
    });

    const connectorLabel =
      index === 0
        ? localizeTerm(this, "merchelloCustomers_criteriaWhere", "Where")
        : this.ruleMatchMode === "Any"
          ? localizeTerm(this, "merchelloCustomers_criteriaOr", "OR")
          : localizeTerm(this, "merchelloCustomers_criteriaAnd", "AND");

    return html`
      <div class="rule-row" data-rule-index=${index}>
        <span class="rule-connector ${index === 0 ? "is-where" : ""}">${connectorLabel}</span>
        <uui-select
          class="rule-field"
          label=${localizeTerm(this, "merchelloCollections_ruleFieldLabel", "Field")}
          .options=${fieldOptions}
          ?disabled=${this.readonly}
          @change=${(e: Event) =>
            this._handleFieldChange(index, (e.target as HTMLSelectElement).value as CollectionRuleField)}
        ></uui-select>

        <uui-select
          class="rule-operator"
          label=${localizeTerm(this, "merchelloCollections_ruleOperatorLabel", "Condition")}
          .options=${operatorOptions}
          ?disabled=${this.readonly}
          @change=${(e: Event) =>
            this._handleOperatorChange(index, (e.target as HTMLSelectElement).value as CollectionRuleOperator)}
        ></uui-select>

        <div class="rule-value">
          ${this._renderValueControl(rule, index)}
        </div>

        ${!this.readonly
          ? html`
              <uui-button
                compact
                look="secondary"
                color="danger"
                label=${localizeTerm(this, "merchelloCollections_removeCondition", "Remove condition")}
                @click=${() => this._handleRemoveRule(index)}
              >
                <uui-icon name="icon-trash"></uui-icon>
              </uui-button>
            `
          : nothing}
      </div>
    `;
  }

  private _renderPreview(): unknown {
    if (this._previewError) {
      return html`
        <div class="preview-error" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <span>${this._previewError}</span>
        </div>
      `;
    }

    if (!this._previewResult) {
      return nothing;
    }

    if (this._previewResult.validationErrors.length > 0) {
      return html`
        <div class="preview-error" role="alert">
          <uui-icon name="icon-alert"></uui-icon>
          <ul class="error-list">
            ${this._previewResult.validationErrors.map((err) => html`<li>${err}</li>`)}
          </ul>
        </div>
      `;
    }

    const count = this._previewResult.matchingCount;
    const sampleCount = this._previewResult.sampleProducts.length;
    const countLabel =
      count === 1
        ? localizeTerm(this, "merchelloCollections_previewMatchSingular", "1 product currently matches these conditions.")
        : localizeTerm(
            this,
            "merchelloCollections_previewMatchPlural",
            "%0% products currently match these conditions.",
            formatNumber(count, 0),
          );

    return html`
      <div class="preview-box">
        <div class="preview-header">
          <uui-icon name="icon-check"></uui-icon>
          <strong>${countLabel}</strong>
        </div>
        ${sampleCount > 0
          ? html`
              <ul class="preview-list">
                ${this._previewResult.sampleProducts.map(
                  (p) => html`
                    <li class="preview-item">
                      <a class="preview-name" href=${getProductDetailHref(p.productRootId)}>${p.rootName}</a>
                      <span class="preview-meta">
                        ${p.formattedPriceRange}
                        ${p.statusLabel
                          ? html` <span class="status-pill ${p.statusCssClass}">${localizeStatusLabel(this, p.statusLabel)}</span>`
                          : nothing}
                      </span>
                    </li>
                  `,
                )}
              </ul>
              ${count > sampleCount
                ? html`
                    <p class="preview-truncated-note">
                      ${localizeTerm(
                        this,
                        "merchelloCollections_previewTruncatedNote",
                        "Showing first %0% of %1% matching products.",
                        formatNumber(sampleCount, 0),
                        formatNumber(count, 0),
                      )}
                    </p>
                  `
                : nothing}
            `
          : nothing}
      </div>
    `;
  }

  override render() {
    const matchOptions = [
      {
        name: localizeTerm(this, "merchelloCollections_matchAll", "All conditions (AND)"),
        value: "All",
        selected: this.ruleMatchMode === "All",
      },
      {
        name: localizeTerm(this, "merchelloCollections_matchAny", "Any condition (OR)"),
        value: "Any",
        selected: this.ruleMatchMode === "Any",
      },
    ];

    const hasDateRule = this.rules.some((r) => r.field === "DateCreated");

    return html`
      <div class="rules-builder">
        <div class="match-mode-row">
          <uui-label for="collection-match-mode">
            ${localizeTerm(this, "merchelloCollections_productsMustMatch", "Products must match:")}
          </uui-label>
          <uui-select
            id="collection-match-mode"
            label=${localizeTerm(this, "merchelloCollections_productsMustMatch", "Products must match:")}
            .options=${matchOptions}
            ?disabled=${this.readonly}
            @change=${(e: Event) =>
              this._handleMatchModeChange((e.target as HTMLSelectElement).value as CollectionRuleMatchMode)}
          ></uui-select>
        </div>

        ${this.rules.length === 0
          ? html`
              <p class="empty-rules">
                ${localizeTerm(
                  this,
                  "merchelloCollections_noRulesYet",
                  "Add at least one condition to automatically populate this collection.",
                )}
              </p>
            `
          : html`
              <div class="rules-list">
                ${this.rules.map((rule, index) => this._renderRuleRow(rule, index))}
              </div>
            `}

        ${hasDateRule
          ? html`
              <p class="rule-hint">
                ${localizeTerm(
                  this,
                  "merchelloCollections_dateRuleHint",
                  "Tip: Use YYYY-MM-DD for a fixed date or relative days like 30d (e.g., created within the last 30 days).",
                )}
              </p>
            `
          : nothing}

        <div class="builder-actions">
          ${!this.readonly
            ? html`
                <uui-button
                  look="secondary"
                  label=${localizeTerm(this, "merchelloCollections_addCondition", "Add condition")}
                  @click=${this._handleAddRule}
                >
                  <uui-icon name="icon-add"></uui-icon>
                  ${localizeTerm(this, "merchelloCollections_addCondition", "Add condition")}
                </uui-button>
              `
            : nothing}

          <uui-button
            look="outline"
            label=${localizeTerm(this, "merchelloCollections_previewMatches", "Preview matching products")}
            ?disabled=${this._isPreviewing || this.rules.length === 0}
            @click=${() => void this._handlePreview()}
          >
            <uui-icon name="icon-eye"></uui-icon>
            ${this._isPreviewing
              ? localizeTerm(this, "merchelloCollections_previewing", "Checking...")
              : localizeTerm(this, "merchelloCollections_previewMatches", "Preview matching products")}
          </uui-button>
        </div>

        ${this._renderPreview()}
      </div>
    `;
  }

  static override readonly styles = css`
    :host {
      display: block;
    }

    .rules-builder {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .match-mode-row {
      display: flex;
      align-items: center;
      flex-wrap: wrap;
      gap: var(--uui-size-space-3);
    }

    .match-mode-row uui-select {
      min-width: 220px;
    }

    .rules-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .rule-row {
      display: grid;
      grid-template-columns: 48px minmax(0, 1fr) minmax(0, 1.15fr) minmax(0, 1.45fr) auto;
      gap: var(--uui-size-space-2);
      align-items: center;
      box-sizing: border-box;
      width: 100%;
      padding: var(--uui-size-space-2) var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
    }

    .rule-connector {
      display: inline-flex;
      align-items: center;
      justify-content: center;
      padding: 2px 6px;
      border-radius: var(--uui-border-radius);
      font-size: 0.7rem;
      font-weight: 700;
      text-transform: uppercase;
      letter-spacing: 0.03em;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      color: var(--uui-color-text-alt);
    }

    .rule-connector.is-where {
      background: transparent;
      border-color: transparent;
    }

    .rule-field,
    .rule-operator,
    .rule-value,
    .rule-value uui-input,
    .rule-value uui-select {
      width: 100%;
      min-width: 0;
    }

    .date-value-cell {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
      align-items: center;
      min-width: 0;
    }

    .date-value-cell .date-mode-select {
      flex: 1 1 112px;
      min-width: 0;
    }

    .date-value-cell > uui-input {
      flex: 1 1 120px;
      min-width: 0;
    }

    .relative-days-wrap {
      display: flex;
      flex: 1 1 100px;
      align-items: center;
      gap: var(--uui-size-space-2);
      min-width: 0;
    }

    .relative-days-wrap uui-input {
      width: 72px;
      min-width: 64px;
      flex: 1 1 64px;
    }

    .days-suffix {
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
      white-space: nowrap;
    }

    .combobox-wrap {
      position: relative;
      width: 100%;
    }

    .combobox-input {
      width: 100%;
      box-sizing: border-box;
      min-height: 36px;
      padding: 6px 10px;
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface);
      color: var(--uui-color-text);
      font: inherit;
    }

    .combobox-input:focus-visible {
      outline: 2px solid var(--uui-color-focus);
      outline-offset: -1px;
    }

    .combobox-input:disabled {
      opacity: 0.65;
      cursor: not-allowed;
    }

    .combobox-dropdown {
      position: absolute;
      inset-inline: 0;
      top: calc(100% + 2px);
      z-index: 20;
      max-height: 220px;
      overflow-y: auto;
      background: var(--uui-color-surface);
      border: 1px solid var(--uui-color-border);
      border-radius: var(--uui-border-radius);
      box-shadow: var(--uui-shadow-depth-3);
      padding: var(--uui-size-space-1);
    }

    .combobox-option {
      display: block;
      width: 100%;
      text-align: start;
      padding: 6px 10px;
      border: none;
      border-radius: var(--uui-border-radius);
      background: transparent;
      color: var(--uui-color-text);
      font: inherit;
      font-size: var(--uui-type-small-size);
      cursor: pointer;
    }

    .combobox-option:hover,
    .combobox-option.highlighted {
      background: var(--uui-color-surface-emphasis);
    }

    .status-pill {
      display: inline-flex;
      align-items: center;
      padding: 2px 8px;
      border-radius: 999px;
      font-size: 0.72rem;
      font-weight: 600;
      line-height: 1.3;
      margin-inline-start: var(--uui-size-space-1);
    }

    .status-pill.active {
      background: var(--uui-color-positive-standalone);
      color: var(--uui-color-positive-contrast);
    }

    .status-pill.draft {
      background: var(--merchello-color-warning-status-background, #8a6500);
      color: #fff;
    }

    .status-pill.archived {
      background: var(--uui-color-text-alt);
      color: var(--uui-color-surface);
    }

    .preview-truncated-note {
      margin: var(--uui-size-space-2) 0 0 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .empty-rules,
    .rule-hint {
      margin: 0;
      font-size: var(--uui-type-small-size);
      color: var(--uui-color-text-alt);
    }

    .builder-actions {
      display: flex;
      flex-wrap: wrap;
      gap: var(--uui-size-space-2);
    }

    .preview-box {
      padding: var(--uui-size-space-3);
      border: 1px solid var(--uui-color-border);
      border-inline-start: 3px solid var(--uui-color-positive);
      border-radius: var(--uui-border-radius);
      background: var(--uui-color-surface-alt);
    }

    .preview-header {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      color: var(--uui-color-text);
    }

    .preview-header uui-icon {
      color: var(--uui-color-positive);
    }

    .preview-list {
      list-style: none;
      margin: var(--uui-size-space-3) 0 0 0;
      padding: 0;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .preview-item {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-3);
      padding-top: var(--uui-size-space-2);
      border-top: 1px solid var(--uui-color-divider);
      font-size: var(--uui-type-small-size);
    }

    .preview-name {
      color: var(--uui-color-interactive);
      font-weight: 600;
      text-decoration: none;
    }

    .preview-name:hover {
      text-decoration: underline;
    }

    .preview-meta {
      color: var(--uui-color-text-alt);
      white-space: nowrap;
    }

    .preview-error {
      display: flex;
      align-items: flex-start;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-danger-standalone);
      color: var(--uui-color-danger-contrast);
      border-radius: var(--uui-border-radius);
      font-size: var(--uui-type-small-size);
    }

    .error-list {
      margin: 0;
      padding-inline-start: var(--uui-size-space-4);
    }

    @media (max-width: 1180px) {
      .rule-row {
        grid-template-columns: 48px minmax(0, 1fr) minmax(0, 1fr) auto;
      }

      .rule-value {
        grid-column: 2 / 4;
      }
    }

    @media (max-width: 760px) {
      .rule-row {
        grid-template-columns: 1fr;
      }

      .rule-value {
        grid-column: auto;
      }
    }
  `;
}

export default MerchelloCollectionRulesBuilderElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-collection-rules-builder": MerchelloCollectionRulesBuilderElement;
  }
}
