import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import { UMB_MODAL_MANAGER_CONTEXT } from "@umbraco-cms/backoffice/modal";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import type {
  SegmentCriteriaDto,
  SegmentMatchMode,
  CriteriaFieldMetadataDto,
  SegmentCriteriaOptionsDto,
} from "@customers/types/segment.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { getCurrencyCode, getStoreSettings } from "@api/store-settings.js";
import { MERCHELLO_PRODUCT_PICKER_MODAL } from "@shared/product-picker/product-picker-modal.token.js";
import { MERCHELLO_STORE_CHANGED_EVENT } from "@stores/services/active-store.store.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface CriteriaRow extends SegmentCriteriaDto {
  id: string; // Stable UI row ID
}

const NO_VALUE_OPERATORS = new Set(["IsEmpty", "IsNotEmpty"]);
const PURCHASE_FIELDS = new Set(["PurchasedProduct", "PurchasedSku", "PurchasedCollection"]);

@customElement("merchello-segment-criteria-builder")
export class MerchelloSegmentCriteriaBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) criteria: SegmentCriteriaDto[] = [];
  @property({ type: String }) matchMode: SegmentMatchMode = "All";
  @property({ type: Boolean }) readonly = false;

  @state() private _criteriaRows: CriteriaRow[] = [];
  @state() private _availableFields: CriteriaFieldMetadataDto[] = [];
  @state() private _options: SegmentCriteriaOptionsDto | null = null;
  @state() private _isLoadingFields = true;
  @state() private _fieldLoadError: string | null = null;
  @state() private _resolvedProductNames: Record<string, string> = {};
  @state() private _openAutocompleteRowId: string | null = null;
  @state() private _highlightedSuggestionIndex = -1;

  #modalManager?: UmbModalManagerContext;
  #isConnected = false;
  #rowIdCounter = 0;
  #lastEmittedSignature = "";
  #pendingProductLookups = new Set<string>();
  #currencySymbol = "$";
  #currencyCode = "USD";
  #blurTimer?: ReturnType<typeof setTimeout>;

  constructor() {
    super();
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  #handleStoreChanged = (): void => {
    void this._loadMetadata();
  };

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    window.addEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    void this._loadMetadata();
    this._syncCriteriaRowsFromProperty();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
    window.removeEventListener(MERCHELLO_STORE_CHANGED_EVENT, this.#handleStoreChanged);
    if (this.#blurTimer) {
      clearTimeout(this.#blurTimer);
      this.#blurTimer = undefined;
    }
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (changedProperties.has("criteria")) {
      const incomingSignature = this._serializeCriteria(this.criteria || []);
      if (incomingSignature !== this.#lastEmittedSignature) {
        this._syncCriteriaRowsFromProperty();
      }
    }
  }

  private _serializeCriteria(criteria: SegmentCriteriaDto[]): string {
    return JSON.stringify(
      criteria.map(({ field, operator, value, value2 }) => ({
        field,
        operator,
        value: value ?? null,
        value2: value2 ?? null,
      })),
    );
  }

  private _syncCriteriaRowsFromProperty(): void {
    const incoming = this.criteria || [];
    this._criteriaRows = incoming.map((c, index) => ({
      ...c,
      id: this._criteriaRows[index]?.id ?? `row-${this.#rowIdCounter++}`,
    }));
    this._resolveSavedProductNames();
  }

  private async _loadMetadata(): Promise<void> {
    this._isLoadingFields = true;
    this._fieldLoadError = null;

    const [fieldsResult, optionsResult, settings] = await Promise.all([
      MerchelloApi.getCriteriaFields(),
      MerchelloApi.getSegmentCriteriaOptions(),
      getStoreSettings().catch(() => null),
    ]);

    if (!this.#isConnected) return;

    if (settings) {
      this.#currencySymbol = settings.currencySymbol || "$";
      this.#currencyCode = settings.currencyCode || getCurrencyCode();
    }

    if (fieldsResult.error) {
      this._fieldLoadError = fieldsResult.error.message;
      this._isLoadingFields = false;
      return;
    }

    this._availableFields = fieldsResult.data ?? [];
    if (optionsResult.data) {
      this._options = optionsResult.data;
    }
    this._isLoadingFields = false;
    this._resolveSavedProductNames();
  }

  private _resolveSavedProductNames(): void {
    const idsToResolve: string[] = [];
    for (const row of this._criteriaRows) {
      if (row.field !== "PurchasedProduct") continue;
      const productId = typeof row.value === "string" ? row.value.trim() : "";
      if (!productId || this._resolvedProductNames[productId] || this.#pendingProductLookups.has(productId)) {
        continue;
      }
      this.#pendingProductLookups.add(productId);
      idsToResolve.push(productId);
    }

    if (idsToResolve.length === 0) return;

    void (async () => {
      const unresolvedVariantIds: string[] = [];
      const resolvedBatch: Record<string, string> = {};

      await Promise.all(
        idsToResolve.map(async (productId) => {
          const { data } = await MerchelloApi.getProductDetail(productId);
          if (data?.rootName) {
            resolvedBatch[productId] = data.rootName;
          } else {
            unresolvedVariantIds.push(productId);
          }
        }),
      );

      if (unresolvedVariantIds.length > 0 && typeof MerchelloApi.getVariantsByIds === "function") {
        const { data: variants } = await MerchelloApi.getVariantsByIds(unresolvedVariantIds);
        if (variants) {
          for (const v of variants) {
            if (!v.found) continue;
            const displayName =
              v.rootName && v.name && v.name !== v.rootName
                ? `${v.rootName} — ${v.name}`
                : v.rootName || v.name || v.sku;
            if (displayName) {
              resolvedBatch[v.id] = displayName;
            }
          }
        }
      }

      for (const id of idsToResolve) {
        this.#pendingProductLookups.delete(id);
      }

      if (!this.#isConnected || Object.keys(resolvedBatch).length === 0) return;
      this._resolvedProductNames = {
        ...this._resolvedProductNames,
        ...resolvedBatch,
      };
    })();
  }

  private _getFieldMetadata(fieldName: string): CriteriaFieldMetadataDto | undefined {
    return this._availableFields.find((f) => f.field === fieldName);
  }

  private _getSelectableFieldsForRow(row: CriteriaRow): CriteriaFieldMetadataDto[] {
    return this._availableFields.filter((f) => !f.isDeprecated || f.field === row.field);
  }

  private _getOperatorsForField(fieldName: string): string[] {
    const metadata = this._getFieldMetadata(fieldName);
    return metadata?.supportedOperators ?? [];
  }

  private _getFieldLabel(field: CriteriaFieldMetadataDto): string {
    switch (field.field) {
      case "OrderCount":
        return localizeTerm(this, "merchelloCustomers_fieldOrderCount", field.label);
      case "TotalSpend":
        return localizeTerm(this, "merchelloCustomers_fieldTotalSpend", field.label);
      case "AverageOrderValue":
        return localizeTerm(this, "merchelloCustomers_fieldAverageOrderValue", field.label);
      case "FirstOrderDate":
        return localizeTerm(this, "merchelloCustomers_fieldFirstOrderDate", field.label);
      case "LastOrderDate":
        return localizeTerm(this, "merchelloCustomers_fieldLastOrderDate", field.label);
      case "DaysSinceLastOrder":
        return localizeTerm(this, "merchelloCustomers_fieldDaysSinceLastOrder", field.label);
      case "DateCreated":
        return localizeTerm(this, "merchelloCustomers_fieldCustomerSince", field.label);
      case "Email":
        return localizeTerm(this, "merchelloCommon_email", field.label);
      case "Country":
        return localizeTerm(this, "merchelloCustomers_fieldCountryLegacy", field.label);
      case "CountryCode":
        return localizeTerm(this, "merchelloCommon_country", field.label);
      case "Tag":
        return localizeTerm(this, "merchelloCustomers_fieldCustomerTag", field.label);
      case "AcceptsMarketing":
        return localizeTerm(this, "merchelloCustomers_fieldAcceptsMarketing", field.label);
      case "TaxExempt":
        return localizeTerm(this, "merchelloCustomers_fieldTaxExempt", field.label);
      case "HasAccountTerms":
        return localizeTerm(this, "merchelloCustomers_fieldHasAccountTerms", field.label);
      case "IsFlagged":
        return localizeTerm(this, "merchelloCustomers_fieldIsFlagged", field.label);
      case "IsRegisteredMember":
        return localizeTerm(this, "merchelloCustomers_fieldIsRegisteredMember", field.label);
      case "PreferredCulture":
        return localizeTerm(this, "merchelloCustomers_fieldPreferredCulture", field.label);
      case "HasActiveSubscription":
        return localizeTerm(this, "merchelloCustomers_fieldHasActiveSubscription", field.label);
      case "HasAbandonedCheckout":
        return localizeTerm(this, "merchelloCustomers_fieldHasAbandonedCheckout", field.label);
      case "PurchasedProduct":
        return localizeTerm(this, "merchelloCustomers_fieldPurchasedProduct", field.label);
      case "PurchasedSku":
        return localizeTerm(this, "merchelloCustomers_fieldPurchasedSku", field.label);
      case "PurchasedCollection":
        return localizeTerm(this, "merchelloCustomers_fieldPurchasedCollection", field.label);
      case "OrderCurrency":
        return localizeTerm(this, "merchelloCustomers_fieldOrderCurrency", field.label);
      case "OrderChannel":
        return localizeTerm(this, "merchelloCustomers_fieldOrderChannel", field.label);
      default:
        return field.label;
    }
  }

  private _getOperatorLabel(fieldName: string, operator: string): string {
    const metadata = this._getFieldMetadata(fieldName);
    if (PURCHASE_FIELDS.has(fieldName)) {
      if (operator === "Contains") {
        return localizeTerm(this, "merchelloCustomers_operatorHasPurchased", "has purchased");
      }
      if (operator === "NotContains") {
        return localizeTerm(this, "merchelloCustomers_operatorHasNotPurchased", "has not purchased");
      }
    }

    if (metadata?.valueType === "Boolean" || metadata?.inputHint === "boolean") {
      if (operator === "Equals") {
        return localizeTerm(this, "merchelloCustomers_operatorIs", "is");
      }
      if (operator === "NotEquals") {
        return localizeTerm(this, "merchelloCustomers_operatorIsNot", "is not");
      }
    }

    switch (operator) {
      case "Equals":
        return localizeTerm(this, "merchelloCustomers_operatorEquals", "equals");
      case "NotEquals":
        return localizeTerm(this, "merchelloCustomers_operatorNotEquals", "does not equal");
      case "GreaterThan":
        return localizeTerm(this, "merchelloCustomers_operatorGreaterThan", "is greater than");
      case "GreaterThanOrEqual":
        return localizeTerm(this, "merchelloCustomers_operatorGreaterThanOrEqual", "is at least");
      case "LessThan":
        return localizeTerm(this, "merchelloCustomers_operatorLessThan", "is less than");
      case "LessThanOrEqual":
        return localizeTerm(this, "merchelloCustomers_operatorLessThanOrEqual", "is at most");
      case "Between":
        return localizeTerm(this, "merchelloCustomers_operatorBetween", "is between");
      case "Contains":
        return localizeTerm(this, "merchelloCustomers_operatorContains", "contains");
      case "NotContains":
        return localizeTerm(this, "merchelloCustomers_operatorNotContains", "does not contain");
      case "StartsWith":
        return localizeTerm(this, "merchelloCustomers_operatorStartsWith", "starts with");
      case "EndsWith":
        return localizeTerm(this, "merchelloCustomers_operatorEndsWith", "ends with");
      case "IsEmpty":
        return localizeTerm(this, "merchelloCustomers_operatorIsEmpty", "is empty");
      case "IsNotEmpty":
        return localizeTerm(this, "merchelloCustomers_operatorIsNotEmpty", "is not empty");
      default:
        return operator;
    }
  }

  private _getDefaultValueForField(fieldName: string): unknown {
    const metadata = this._getFieldMetadata(fieldName);
    if (metadata?.valueType === "Boolean" || metadata?.inputHint === "boolean") {
      return true;
    }
    return null;
  }

  private _addCriterion(): void {
    const defaultFieldMeta = this._availableFields.find((f) => !f.isDeprecated) ?? this._availableFields[0];
    const defaultField = defaultFieldMeta?.field ?? "OrderCount";
    const operators = this._getOperatorsForField(defaultField);
    const defaultOperator = operators[0] ?? "Equals";

    const newRow: CriteriaRow = {
      id: `row-${this.#rowIdCounter++}`,
      field: defaultField,
      operator: defaultOperator,
      value: this._getDefaultValueForField(defaultField),
      value2: undefined,
    };

    this._criteriaRows = [...this._criteriaRows, newRow];
    this._emitChange();
  }

  private _removeCriterion(rowId: string): void {
    this._criteriaRows = this._criteriaRows.filter((r) => r.id !== rowId);
    if (this._openAutocompleteRowId === rowId) {
      this._openAutocompleteRowId = null;
    }
    this._emitChange();
  }

  private _updateCriterion(rowId: string, updates: Partial<SegmentCriteriaDto>): void {
    this._criteriaRows = this._criteriaRows.map((row) => {
      if (row.id !== rowId) return row;

      const updated = { ...row, ...updates };

      // If field changed, reset operator and value cleanly
      if (updates.field && updates.field !== row.field) {
        const operators = this._getOperatorsForField(updates.field);
        updated.operator = operators[0] ?? "Equals";
        updated.value = this._getDefaultValueForField(updates.field);
        updated.value2 = undefined;
      }

      // If operator changed to non-Between, clear value2
      if (updates.operator && updates.operator !== "Between") {
        updated.value2 = undefined;
      }

      // If operator requires no value, clear value & value2
      if (updates.operator && NO_VALUE_OPERATORS.has(updates.operator)) {
        updated.value = null;
        updated.value2 = undefined;
      }

      return updated;
    });
    this._emitChange();
  }

  private _emitChange(): void {
    const criteria: SegmentCriteriaDto[] = this._criteriaRows.map(({ field, operator, value, value2 }) => ({
      field,
      operator,
      value,
      value2,
    }));

    this.#lastEmittedSignature = this._serializeCriteria(criteria);

    this.dispatchEvent(
      new CustomEvent("criteria-changed", {
        detail: { criteria },
        bubbles: true,
        composed: true,
      }),
    );
  }

  private async _handlePickProduct(row: CriteriaRow): Promise<void> {
    if (!this.#modalManager) return;
    const currentId = typeof row.value === "string" && row.value.trim() ? row.value.trim() : null;

    const modal = this.#modalManager.open(this, MERCHELLO_PRODUCT_PICKER_MODAL, {
      data: {
        config: {
          currencySymbol: this.#currencySymbol,
          currencyCode: this.#currencyCode,
          propertyEditorMode: true,
          selectRoots: true,
          maxItems: 1,
          showAddons: false,
          currentSelections: currentId ? [currentId] : [],
        },
      },
    });

    const result = await modal?.onSubmit().catch(() => undefined);
    if (!this.#isConnected || !result?.selections?.length) return;

    const selected = result.selections[0];
    const selectedId = selected.productRootId || selected.productId;
    if (!selectedId) return;

    this._resolvedProductNames = {
      ...this._resolvedProductNames,
      [selectedId]: selected.name,
    };
    this._updateCriterion(row.id, { value: selectedId });
  }

  private _getAutocompleteSuggestions(row: CriteriaRow, inputHint: string): string[] {
    const pool = inputHint === "tag"
      ? (this._options?.tags ?? [])
      : inputHint === "channel"
        ? (this._options?.channels ?? [])
        : [];
    const query = String(row.value ?? "").trim().toLowerCase();
    if (!query) {
      return pool.slice(0, 10);
    }
    return pool.filter((item) => item.toLowerCase().includes(query)).slice(0, 10);
  }

  private _getCategoryLabel(category?: string | null): string {
    switch (category?.trim().toLowerCase()) {
      case "orders":
        return localizeTerm(this, "merchello_orders", "Orders");
      case "purchases":
        return localizeTerm(this, "merchelloCustomers_categoryPurchases", "Purchases");
      case "customer":
        return localizeTerm(this, "merchelloCustomers_customer", "Customer");
      case "engagement":
        return localizeTerm(this, "merchelloCustomers_categoryEngagement", "Engagement");
      default:
        return category || "";
    }
  }

  private _renderAutocompleteInput(
    row: CriteriaRow,
    inputHint: string,
    inputLabel: string,
    placeholder: string,
  ): unknown {
    const suggestions = this._getAutocompleteSuggestions(row, inputHint);
    const isOpen = !this.readonly && this._openAutocompleteRowId === row.id && suggestions.length > 0;
    const listboxId = `seg-ac-list-${row.id}`;
    const activeOptionId =
      isOpen && this._highlightedSuggestionIndex >= 0
        ? `seg-ac-opt-${row.id}-${this._highlightedSuggestionIndex}`
        : undefined;

    return html`
      <div class="autocomplete-wrapper">
        <uui-input
          label=${inputLabel}
          type="text"
          role="combobox"
          aria-autocomplete="list"
          aria-expanded=${isOpen ? "true" : "false"}
          aria-controls=${listboxId}
          aria-activedescendant=${activeOptionId ?? ""}
          .value=${String(row.value ?? "")}
          ?readonly=${this.readonly}
          ?disabled=${this.readonly}
          placeholder=${placeholder}
          @focus=${() => {
            if (this.readonly) return;
            if (this.#blurTimer) {
              clearTimeout(this.#blurTimer);
              this.#blurTimer = undefined;
            }
            this._openAutocompleteRowId = row.id;
            this._highlightedSuggestionIndex = -1;
          }}
          @blur=${() => {
            if (this.#blurTimer) clearTimeout(this.#blurTimer);
            this.#blurTimer = setTimeout(() => {
              this.#blurTimer = undefined;
              if (this.#isConnected && this._openAutocompleteRowId === row.id) {
                this._openAutocompleteRowId = null;
                this._highlightedSuggestionIndex = -1;
              }
            }, 180);
          }}
          @input=${(e: Event) => {
            if (this.readonly) return;
            const val = (e.target as HTMLInputElement).value;
            this._openAutocompleteRowId = row.id;
            this._highlightedSuggestionIndex = -1;
            this._updateCriterion(row.id, { value: val });
          }}
          @keydown=${(e: KeyboardEvent) => {
            if (this.readonly || !isOpen) return;
            if (e.key === "ArrowDown") {
              e.preventDefault();
              this._highlightedSuggestionIndex = Math.min(this._highlightedSuggestionIndex + 1, suggestions.length - 1);
            } else if (e.key === "ArrowUp") {
              e.preventDefault();
              this._highlightedSuggestionIndex = Math.max(this._highlightedSuggestionIndex - 1, -1);
            } else if (e.key === "Enter" && this._highlightedSuggestionIndex >= 0) {
              e.preventDefault();
              this._updateCriterion(row.id, { value: suggestions[this._highlightedSuggestionIndex] });
              this._openAutocompleteRowId = null;
              this._highlightedSuggestionIndex = -1;
            } else if (e.key === "Escape") {
              this._openAutocompleteRowId = null;
              this._highlightedSuggestionIndex = -1;
            }
          }}>
        </uui-input>
        ${isOpen
          ? html`
              <div id=${listboxId} class="autocomplete-dropdown" role="listbox">
                ${suggestions.map(
                  (item, index) => html`
                    <button
                      id="seg-ac-opt-${row.id}-${index}"
                      type="button"
                      role="option"
                      aria-selected=${index === this._highlightedSuggestionIndex ? "true" : "false"}
                      class="autocomplete-option ${index === this._highlightedSuggestionIndex ? "autocomplete-option--active" : ""}"
                      @mousedown=${(e: MouseEvent) => {
                        e.preventDefault();
                        this._updateCriterion(row.id, { value: item });
                        this._openAutocompleteRowId = null;
                        this._highlightedSuggestionIndex = -1;
                      }}>
                      ${item}
                    </button>
                  `,
                )}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private _renderFieldSelect(row: CriteriaRow, rowIndex: number): unknown {
    const selectableFields = this._getSelectableFieldsForRow(row);

    return html`
      <uui-select
        label=${localizeTerm(this, "merchelloCustomers_criterionFieldLabel", "Criterion %0% field", rowIndex + 1)}
        ?disabled=${this.readonly}
        .options=${selectableFields.map((f) => ({
          name: f.category ? `${this._getCategoryLabel(f.category)} — ${this._getFieldLabel(f)}` : this._getFieldLabel(f),
          value: f.field,
          selected: f.field === row.field,
        }))}
        @change=${(e: Event) => {
          const select = e.target as HTMLSelectElement;
          this._updateCriterion(row.id, { field: select.value });
        }}>
      </uui-select>
    `;
  }

  private _renderOperatorSelect(row: CriteriaRow, rowIndex: number): unknown {
    const operators = this._getOperatorsForField(row.field);

    return html`
      <uui-select
        label=${localizeTerm(this, "merchelloCustomers_criterionOperatorLabel", "Criterion %0% operator", rowIndex + 1)}
        ?disabled=${this.readonly}
        .options=${operators.map((op) => ({
          name: this._getOperatorLabel(row.field, op),
          value: op,
          selected: op === row.operator,
        }))}
        @change=${(e: Event) => {
          const select = e.target as HTMLSelectElement;
          this._updateCriterion(row.id, { operator: select.value });
        }}>
      </uui-select>
    `;
  }

  private _renderValueInput(row: CriteriaRow, rowIndex: number): unknown {
    if (NO_VALUE_OPERATORS.has(row.operator)) {
      return nothing;
    }

    const fieldMetadata = this._getFieldMetadata(row.field);
    const valueType = fieldMetadata?.valueType ?? "String";
    const inputHint = fieldMetadata?.inputHint ?? null;
    const valueLabel = localizeTerm(this, "merchelloCustomers_criterionValueLabel", "Criterion %0% value", rowIndex + 1);

    // 1. Boolean fields
    if (valueType === "Boolean" || inputHint === "boolean") {
      const normalizedBool =
        row.value === false || String(row.value).toLowerCase() === "false" ? "false" : "true";
      return html`
        <uui-select
          label=${valueLabel}
          ?disabled=${this.readonly}
          .options=${[
            { name: localizeTerm(this, "merchelloCommon_yes", "Yes"), value: "true", selected: normalizedBool === "true" },
            { name: localizeTerm(this, "merchelloCommon_no", "No"), value: "false", selected: normalizedBool === "false" },
          ]}
          @change=${(e: Event) => {
            const val = (e.target as HTMLSelectElement).value === "true";
            this._updateCriterion(row.id, { value: val });
          }}>
        </uui-select>
      `;
    }

    // 2. Country code dropdown
    if (inputHint === "country") {
      const currentValue = String(row.value ?? "");
      const countries = this._options?.countries ?? [];
      const hasMatch = countries.some((c) => c.value === currentValue);
      return html`
        <uui-select
          label=${valueLabel}
          ?disabled=${this.readonly}
          .options=${[
            {
              name: localizeTerm(this, "merchelloCustomers_selectCountryPlaceholder", "Select country..."),
              value: "",
              selected: !currentValue,
            },
            ...(currentValue && !hasMatch ? [{ name: currentValue, value: currentValue, selected: true }] : []),
            ...countries.map((c) => ({
              name: c.label.includes(`(${c.value})`) ? c.label : `${c.label} (${c.value})`,
              value: c.value,
              selected: c.value === currentValue,
            })),
          ]}
          @change=${(e: Event) => {
            const val = (e.target as HTMLSelectElement).value || null;
            this._updateCriterion(row.id, { value: val });
          }}>
        </uui-select>
      `;
    }

    // 3. Collection dropdown
    if (inputHint === "collection") {
      const currentValue = String(row.value ?? "");
      const collections = this._options?.collections ?? [];
      const hasMatch = collections.some((c) => c.value === currentValue);
      return html`
        <uui-select
          label=${valueLabel}
          ?disabled=${this.readonly}
          .options=${[
            {
              name: localizeTerm(this, "merchelloCustomers_selectCollectionPlaceholder", "Select collection..."),
              value: "",
              selected: !currentValue,
            },
            ...(currentValue && !hasMatch
              ? [{ name: localizeTerm(this, "merchelloCustomers_unknownCollection", "Selected collection"), value: currentValue, selected: true }]
              : []),
            ...collections.map((c) => ({
              name: c.label,
              value: c.value,
              selected: c.value === currentValue,
            })),
          ]}
          @change=${(e: Event) => {
            const val = (e.target as HTMLSelectElement).value || null;
            this._updateCriterion(row.id, { value: val });
          }}>
        </uui-select>
      `;
    }

    // 4. Preferred language / culture dropdown
    if (inputHint === "culture") {
      const currentValue = String(row.value ?? "");
      const cultures = this._options?.cultures ?? [];
      const hasMatch = cultures.some((c) => c.value === currentValue);
      return html`
        <uui-select
          label=${valueLabel}
          ?disabled=${this.readonly}
          .options=${[
            {
              name: localizeTerm(this, "merchelloCustomers_selectLanguagePlaceholder", "Select language..."),
              value: "",
              selected: !currentValue,
            },
            ...(currentValue && !hasMatch ? [{ name: currentValue, value: currentValue, selected: true }] : []),
            ...cultures.map((c) => ({
              name: c.label,
              value: c.value,
              selected: c.value === currentValue,
            })),
          ]}
          @change=${(e: Event) => {
            const val = (e.target as HTMLSelectElement).value || null;
            this._updateCriterion(row.id, { value: val });
          }}>
        </uui-select>
      `;
    }

    // 5. Order currency dropdown
    if (inputHint === "currency") {
      const currentValue = String(row.value ?? "");
      const currencies = this._options?.currencies ?? [];
      if (currencies.length > 0) {
        const hasMatch = currencies.some((c) => c.toUpperCase() === currentValue.toUpperCase());
        return html`
          <uui-select
            label=${valueLabel}
            ?disabled=${this.readonly}
            .options=${[
              {
                name: localizeTerm(this, "merchelloCustomers_selectCurrencyPlaceholder", "Select currency..."),
                value: "",
                selected: !currentValue,
              },
              ...(currentValue && !hasMatch ? [{ name: currentValue.toUpperCase(), value: currentValue.toUpperCase(), selected: true }] : []),
              ...currencies.map((code) => ({
                name: code,
                value: code,
                selected: code.toUpperCase() === currentValue.toUpperCase(),
              })),
            ]}
            @change=${(e: Event) => {
              const val = (e.target as HTMLSelectElement).value || null;
              this._updateCriterion(row.id, { value: val });
            }}>
          </uui-select>
        `;
      }
    }

    // 6. Product picker (zero-GUID UI)
    if (inputHint === "product") {
      const selectedId = typeof row.value === "string" && row.value.trim() ? row.value.trim() : null;
      const productName = selectedId
        ? this._resolvedProductNames[selectedId] ?? localizeTerm(this, "merchelloCustomers_selectedProductFallback", "Selected product")
        : null;

      return html`
        <div class="product-picker-field">
          ${selectedId
            ? html`
                <span class="selected-product-chip">
                  <uui-icon name="icon-box"></uui-icon>
                  <span>${productName}</span>
                  ${!this.readonly
                    ? html`
                        <button
                          type="button"
                          class="chip-clear"
                          aria-label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                          @click=${() => this._updateCriterion(row.id, { value: null })}>
                          <uui-icon name="icon-wrong"></uui-icon>
                        </button>
                      `
                    : nothing}
                </span>
              `
            : nothing}
          ${!this.readonly
            ? html`
                <uui-button
                  look="secondary"
                  compact
                  label=${selectedId
                    ? localizeTerm(this, "merchelloCustomers_changeProduct", "Change product")
                    : localizeTerm(this, "merchelloCustomers_chooseProduct", "Choose product")}
                  @click=${() => void this._handlePickProduct(row)}>
                  <uui-icon name="icon-search"></uui-icon>
                  ${selectedId
                    ? localizeTerm(this, "merchelloCustomers_changeProduct", "Change product")
                    : localizeTerm(this, "merchelloCustomers_chooseProduct", "Choose product")}
                </uui-button>
              `
            : nothing}
        </div>
      `;
    }

    // 7. Tag or Channel autocomplete
    if (inputHint === "tag") {
      return this._renderAutocompleteInput(
        row,
        "tag",
        valueLabel,
        localizeTerm(this, "merchelloCustomers_tagAutocompletePlaceholder", "Type or choose a tag..."),
      );
    }

    if (inputHint === "channel") {
      return this._renderAutocompleteInput(
        row,
        "channel",
        valueLabel,
        localizeTerm(this, "merchelloCustomers_channelPlaceholder", "e.g. Online Store, POS"),
      );
    }

    // 8. Standard text / SKU / numeric / currency / date inputs
    const inputType =
      valueType === "Number" || valueType === "Currency"
        ? "number"
        : valueType === "Date"
          ? "date"
          : "text";

    const placeholder =
      inputHint === "sku"
        ? localizeTerm(this, "merchelloCustomers_skuPlaceholder", "Enter SKU...")
        : valueType === "Currency"
          ? localizeTerm(this, "merchelloCommon_amount", "Amount")
          : valueType === "Date"
            ? localizeTerm(this, "merchelloCustomers_selectDate", "Select date")
            : localizeTerm(this, "merchelloCommon_value", "Value");

    const numberStep = valueType === "Currency" ? "any" : "1";

    const renderInput = (value: unknown, onInput: (val: unknown) => void, inputLabel: string) => html`
      <uui-input
        label=${inputLabel}
        type=${inputType}
        step=${inputType === "number" ? numberStep : nothing}
        ?readonly=${this.readonly}
        ?disabled=${this.readonly}
        .value=${value ?? ""}
        @input=${(e: Event) => {
          const input = e.target as HTMLInputElement;
          const raw = input.value;
          if (inputType === "number") {
            if (raw.trim() === "") {
              onInput(null);
              return;
            }
            const parsed = Number(raw);
            if (!Number.isFinite(parsed)) {
              return;
            }
            onInput(parsed);
            return;
          }
          onInput(raw);
        }}
        placeholder=${placeholder}>
      </uui-input>
    `;

    if (row.operator === "Between") {
      return html`
        <div class="between-inputs">
          ${renderInput(
            row.value,
            (val) => this._updateCriterion(row.id, { value: val }),
            localizeTerm(this, "merchelloCustomers_criterionValueFromLabel", "Criterion %0% value from", rowIndex + 1),
          )}
          <span class="between-and">${localizeTerm(this, "merchelloCustomers_betweenAnd", "and")}</span>
          ${renderInput(
            row.value2,
            (val) => this._updateCriterion(row.id, { value2: val }),
            localizeTerm(this, "merchelloCustomers_criterionValueToLabel", "Criterion %0% value to", rowIndex + 1),
          )}
        </div>
      `;
    }

    return renderInput(row.value, (val) => this._updateCriterion(row.id, { value: val }), valueLabel);
  }

  private _renderCriterionRow(row: CriteriaRow, index: number): unknown {
    return html`
      <div class="criterion-row">
        <span class="row-prefix">
          ${index === 0
            ? localizeTerm(this, "merchelloCustomers_criteriaWhere", "Where")
            : this.matchMode === "All"
              ? localizeTerm(this, "merchelloCustomers_criteriaAnd", "AND")
              : localizeTerm(this, "merchelloCustomers_criteriaOr", "OR")}
        </span>
        <div class="row-inputs">
          ${this._renderFieldSelect(row, index)}
          ${this._renderOperatorSelect(row, index)}
          ${this._renderValueInput(row, index)}
        </div>
        ${!this.readonly
          ? html`
              <uui-button
                compact
                look="secondary"
                color="danger"
                label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
                @click=${() => this._removeCriterion(row.id)}>
                <uui-icon name="icon-delete"></uui-icon>
              </uui-button>
            `
          : nothing}
      </div>
    `;
  }

  override render() {
    if (this._isLoadingFields) {
      return html`<div class="loading"><uui-loader></uui-loader></div>`;
    }

    if (this._fieldLoadError) {
      return html`
        <uui-box headline=${localizeTerm(this, "merchelloCustomers_criteriaRules", "Criteria rules")}>
          <div class="error-banner" role="alert">
            <uui-icon name="icon-alert"></uui-icon>
            <span>${this._fieldLoadError}</span>
          </div>
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCustomers_retryLoadingFields", "Retry loading fields")}
            @click=${() => void this._loadMetadata()}>
            ${localizeTerm(this, "merchelloCommon_retry", "Retry")}
          </uui-button>
        </uui-box>
      `;
    }

    return html`
      <uui-box headline=${localizeTerm(this, "merchelloCustomers_criteriaRules", "Criteria rules")}>
        <div class="criteria-builder">
          <p class="description">
            ${this.matchMode === "All"
              ? localizeTerm(
                  this,
                  "merchelloCustomers_criteriaDescriptionAll",
                  "Define the conditions that customers must match to be included in this segment. All conditions must be met (AND).",
                )
              : localizeTerm(
                  this,
                  "merchelloCustomers_criteriaDescriptionAny",
                  "Define the conditions that customers must match to be included in this segment. Any condition can be met (OR).",
                )}
          </p>

          ${this._criteriaRows.length === 0
            ? html`<p class="empty-hint">${localizeTerm(this, "merchelloCustomers_noCriteriaDefined", "No criteria defined. Add conditions to filter customers.")}</p>`
            : html`
                <div class="criteria-list">
                  ${this._criteriaRows.map((row, index) => this._renderCriterionRow(row, index))}
                </div>
              `}

          ${!this.readonly
            ? html`
                <div class="add-criterion">
                  <uui-button
                    look="secondary"
                    label=${localizeTerm(this, "merchelloCustomers_addCondition", "Add condition")}
                    ?disabled=${this._availableFields.length === 0}
                    @click=${this._addCriterion}>
                    <uui-icon name="icon-add"></uui-icon>
                    ${localizeTerm(this, "merchelloCustomers_addCondition", "Add condition")}
                  </uui-button>
                </div>
              `
            : nothing}
        </div>
      </uui-box>
    `;
  }

  static override readonly styles = [
    css`
      :host {
        display: block;
      }

      .criteria-builder {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-4);
      }

      .description {
        color: var(--uui-color-text-alt);
        margin: 0;
      }

      .empty-hint {
        color: var(--uui-color-text-alt);
        font-style: italic;
        margin: 0;
      }

      .criteria-list {
        display: flex;
        flex-direction: column;
        gap: var(--uui-size-space-3);
      }

      .criterion-row {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-3);
        padding: var(--uui-size-space-3);
        background: var(--uui-color-surface-alt);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
      }

      .row-prefix {
        min-width: 52px;
        font-weight: 700;
        color: var(--uui-color-text-alt);
        text-transform: uppercase;
        font-size: var(--uui-type-small-size);
      }

      .row-inputs {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex: 1;
        flex-wrap: wrap;
      }

      .row-inputs uui-select {
        min-width: 170px;
      }

      .row-inputs uui-input {
        min-width: 150px;
      }

      .between-inputs {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .between-and {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
      }

      .autocomplete-wrapper {
        position: relative;
        min-width: 200px;
      }

      .autocomplete-dropdown {
        position: absolute;
        top: 100%;
        inset-inline: 0;
        z-index: 1000;
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        border-radius: var(--uui-border-radius);
        box-shadow: var(--uui-shadow-depth-2);
        max-height: 220px;
        overflow-y: auto;
        margin-top: 2px;
      }

      .autocomplete-option {
        display: block;
        width: 100%;
        text-align: start;
        background: none;
        border: none;
        padding: var(--uui-size-space-2) var(--uui-size-space-3);
        font: inherit;
        font-size: 0.875rem;
        color: var(--uui-color-text);
        cursor: pointer;
      }

      .autocomplete-option:hover,
      .autocomplete-option--active {
        background: var(--uui-color-surface-emphasis);
      }

      .product-picker-field {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        flex-wrap: wrap;
      }

      .selected-product-chip {
        display: inline-flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: 4px 10px;
        border-radius: var(--uui-border-radius);
        background: var(--uui-color-surface);
        border: 1px solid var(--uui-color-border);
        font-size: 0.875rem;
        font-weight: 500;
      }

      .chip-clear {
        display: inline-flex;
        align-items: center;
        justify-content: center;
        background: none;
        border: none;
        padding: 0;
        color: var(--uui-color-text-alt);
        cursor: pointer;
      }

      .chip-clear:hover {
        color: var(--uui-color-danger);
      }

      .add-criterion {
        margin-top: var(--uui-size-space-2);
      }

      .loading {
        display: flex;
        justify-content: center;
        padding: var(--uui-size-space-4);
      }

      .error-banner {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
        padding: var(--uui-size-space-3);
        margin-bottom: var(--uui-size-space-3);
        background: var(--uui-color-danger-standalone);
        color: var(--uui-color-danger-contrast);
        border-radius: var(--uui-border-radius);
      }

      .error-banner uui-icon {
        flex-shrink: 0;
      }
    `,
  ];
}

declare global {
  interface HTMLElementTagNameMap {
    "merchello-segment-criteria-builder": MerchelloSegmentCriteriaBuilderElement;
  }
}
