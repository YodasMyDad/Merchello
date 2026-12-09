import { LitElement, html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, property, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbElementMixin } from "@umbraco-cms/backoffice/element-api";
import type {
  SegmentCriteriaDto,
  SegmentMatchMode,
  CriteriaFieldMetadataDto,
} from "@customers/types/segment.types.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface CriteriaRow extends SegmentCriteriaDto {
  id: string; // Unique ID for tracking in UI
}

@customElement("merchello-segment-criteria-builder")
export class MerchelloSegmentCriteriaBuilderElement extends UmbElementMixin(LitElement) {
  @property({ type: Array }) criteria: SegmentCriteriaDto[] = [];
  @property({ type: String }) matchMode: SegmentMatchMode = "All";

  @state() private _criteriaRows: CriteriaRow[] = [];
  @state() private _availableFields: CriteriaFieldMetadataDto[] = [];
  @state() private _isLoadingFields = true;
  @state() private _fieldLoadError: string | null = null;

  #isConnected = false;
  #rowIdCounter = 0;

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    this._loadAvailableFields();
    this._initializeCriteriaRows();
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  override updated(changedProperties: Map<string, unknown>): void {
    if (changedProperties.has("criteria")) {
      this._initializeCriteriaRows();
    }
  }

  private _initializeCriteriaRows(): void {
    this._criteriaRows = (this.criteria || []).map((c) => ({
      ...c,
      id: `row-${this.#rowIdCounter++}`,
    }));
  }

  private async _loadAvailableFields(): Promise<void> {
    this._isLoadingFields = true;
    this._fieldLoadError = null;

    const { data, error } = await MerchelloApi.getCriteriaFields();

    if (!this.#isConnected) return;

    if (error) {
      this._fieldLoadError = error.message;
      this._isLoadingFields = false;
      return;
    }

    this._availableFields = data ?? [];
    this._isLoadingFields = false;
  }

  private _getFieldMetadata(fieldName: string): CriteriaFieldMetadataDto | undefined {
    return this._availableFields.find((f) => f.field === fieldName);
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
        return localizeTerm(this, "merchelloCommon_country", field.label);
      case "Tag":
        return localizeTerm(this, "merchelloCustomers_fieldCustomerTag", field.label);
      default:
        return field.label;
    }
  }

  private _getOperatorLabel(operator: string): string {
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

  private _addCriterion(): void {
    const defaultField = this._availableFields[0]?.field ?? "OrderCount";
    const operators = this._getOperatorsForField(defaultField);
    const defaultOperator = operators[0] ?? "Equals";

    const newRow: CriteriaRow = {
      id: `row-${this.#rowIdCounter++}`,
      field: defaultField,
      operator: defaultOperator,
      value: null,
      value2: undefined,
    };

    this._criteriaRows = [...this._criteriaRows, newRow];
    this._emitChange();
  }

  private _removeCriterion(rowId: string): void {
    this._criteriaRows = this._criteriaRows.filter((r) => r.id !== rowId);
    this._emitChange();
  }

  private _updateCriterion(rowId: string, updates: Partial<SegmentCriteriaDto>): void {
    this._criteriaRows = this._criteriaRows.map((row) => {
      if (row.id !== rowId) return row;

      const updated = { ...row, ...updates };

      // If field changed, reset operator and value
      if (updates.field && updates.field !== row.field) {
        const operators = this._getOperatorsForField(updates.field);
        updated.operator = operators[0] ?? "Equals";
        updated.value = null;
        updated.value2 = undefined;
      }

      // If operator changed to non-Between, clear value2
      if (updates.operator && updates.operator !== "Between") {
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

    this.dispatchEvent(
      new CustomEvent("criteria-changed", {
        detail: { criteria },
        bubbles: true,
        composed: true,
      })
    );
  }

  private _renderFieldSelect(row: CriteriaRow, rowIndex: number): unknown {
    return html`
      <uui-select
        label=${localizeTerm(this, "merchelloCustomers_criterionFieldLabel", "Criterion %0% field", rowIndex + 1)}
        .options=${this._availableFields.map((f) => ({
          name: this._getFieldLabel(f),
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
        .options=${operators.map((op) => ({
          name: this._getOperatorLabel(op),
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
    // No value needed for IsEmpty/IsNotEmpty
    if (row.operator === "IsEmpty" || row.operator === "IsNotEmpty") {
      return nothing;
    }

    const fieldMetadata = this._getFieldMetadata(row.field);
    const valueType = fieldMetadata?.valueType ?? "String";

    const inputType = valueType === "Number" || valueType === "Currency" ? "number" : valueType === "Date" ? "date" : "text";

    const placeholder =
      valueType === "Currency"
        ? localizeTerm(this, "merchelloCommon_amount", "Amount")
        : valueType === "Date"
          ? localizeTerm(this, "merchelloCustomers_selectDate", "Select date")
          : localizeTerm(this, "merchelloCommon_value", "Value");

    const renderInput = (
      value: unknown,
      onInput: (val: unknown) => void,
      inputLabel: string
    ) => html`
      <uui-input
        label=${inputLabel}
        type=${inputType}
        .value=${value ?? ""}
        @input=${(e: Event) => {
          const input = e.target as HTMLInputElement;
          let val: unknown = input.value;
          if (inputType === "number") {
            val = input.value ? Number(input.value) : null;
          }
          onInput(val);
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
            localizeTerm(this, "merchelloCustomers_criterionValueFromLabel", "Criterion %0% value from", rowIndex + 1)
          )}
          <span class="between-and">${localizeTerm(this, "merchelloCustomers_betweenAnd", "and")}</span>
          ${renderInput(
            row.value2,
            (val) => this._updateCriterion(row.id, { value2: val }),
            localizeTerm(this, "merchelloCustomers_criterionValueToLabel", "Criterion %0% value to", rowIndex + 1)
          )}
        </div>
      `;
    }

    return renderInput(
      row.value,
      (val) => this._updateCriterion(row.id, { value: val }),
      localizeTerm(this, "merchelloCustomers_criterionValueLabel", "Criterion %0% value", rowIndex + 1)
    );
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
        <uui-button
          compact
          look="secondary"
          label=${localizeTerm(this, "merchelloCommon_remove", "Remove")}
          @click=${() => this._removeCriterion(row.id)}>
          <uui-icon name="icon-delete"></uui-icon>
        </uui-button>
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
            @click=${() => this._loadAvailableFields()}>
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

          <div class="add-criterion">
            <uui-button
              look="primary"
              label=${localizeTerm(this, "merchelloCustomers_addCondition", "Add condition")}
              ?disabled=${this._availableFields.length === 0}
              @click=${this._addCriterion}>
              <uui-icon name="icon-add"></uui-icon>
              ${localizeTerm(this, "merchelloCustomers_addCondition", "Add condition")}
            </uui-button>
          </div>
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
        border-radius: var(--uui-border-radius);
      }

      .row-prefix {
        min-width: 50px;
        font-weight: 600;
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
        min-width: 150px;
      }

      .row-inputs uui-input {
        min-width: 120px;
      }

      .between-inputs {
        display: flex;
        align-items: center;
        gap: var(--uui-size-space-2);
      }

      .between-and {
        color: var(--uui-color-text-alt);
        font-size: var(--uui-type-small-size);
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
