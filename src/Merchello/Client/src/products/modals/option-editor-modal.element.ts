import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement, UMB_MODAL_MANAGER_CONTEXT, UMB_CONFIRM_MODAL } from "@umbraco-cms/backoffice/modal";
import { UmbSorterController } from "@umbraco-cms/backoffice/sorter";
import type { UmbModalManagerContext } from "@umbraco-cms/backoffice/modal";
import { UMB_MEDIA_PICKER_MODAL, UmbMediaPickerInputContext } from "@umbraco-cms/backoffice/media";
import type { UmbPropertyDatasetElement, UmbPropertyValueData } from "@umbraco-cms/backoffice/property";
import type { UmbPropertyEditorConfig } from "@umbraco-cms/backoffice/property-editor";
import "@umbraco-cms/backoffice/imaging";
import type { OptionEditorModalData, OptionEditorModalValue } from "@products/modals/option-editor-modal.token.js";
import type { OptionInputType, ProductOptionDto, ProductOptionValueDto } from "@products/types/product.types.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

@customElement("merchello-option-editor-modal")
export class MerchelloOptionEditorModalElement extends UmbModalBaseElement<
  OptionEditorModalData,
  OptionEditorModalValue
> {
  @state() private _formData: Partial<ProductOptionDto> = {
    name: "",
    alias: "",
    sortOrder: 0,
    optionTypeAlias: "",
    optionUiAlias: "dropdown",
    isVariant: false,
    isMultiSelect: true,
    isRequired: false,
    inputType: 0,
    maxLength: null,
    validationRegex: null,
    allowedFileExtensions: null,
    maxFileSizeBytes: null,
    values: [],
  };
  @state() private _isSaving = false;
  @state() private _errorMessage: string | null = null;
  @state() private _originalIsVariant = false;
  @state() private _hasAttemptedSave = false;

  #modalManager?: UmbModalManagerContext;
  #isConnected = false;

  #valueSorter = new UmbSorterController<ProductOptionValueDto>(this, {
    getUniqueOfElement: (el) => el.getAttribute("data-value-id") ?? "",
    getUniqueOfModel: (model) => model.id,
    identifier: "Merchello.OptionValues.Sorter",
    itemSelector: ".value-row",
    containerSelector: ".values-list",
    onChange: ({ model }) => {
      const updatedValues = model.map((v, i) => ({ ...v, sortOrder: i }));
      this._formData = { ...this._formData, values: updatedValues };
      this.#valueSorter.setModel(updatedValues);
    },
  });

  constructor() {
    super();
    // Provides UMB_PICKER_INPUT_CONTEXT on this element, enabling the media picker
    // modal's interaction memory (remembers last navigated folder between opens).
    new UmbMediaPickerInputContext(this);
    this.consumeContext(UMB_MODAL_MANAGER_CONTEXT, (context) => {
      this.#modalManager = context;
    });
  }

  override connectedCallback(): void {
    super.connectedCallback();
    this.#isConnected = true;
    if (this.data?.option) {
      const configuredTypes = this.data?.settings?.optionTypeAliases ?? [];
      let normalizedType = this.data.option.optionTypeAlias ?? "";
      // Gracefully map legacy US/UK spelling alias (e.g. "color" -> "colour") when configured
      if (
        normalizedType &&
        !configuredTypes.includes(normalizedType) &&
        normalizedType.toLowerCase() === "color" &&
        configuredTypes.includes("colour")
      ) {
        normalizedType = "colour";
      }

      this._formData = {
        ...this.data.option,
        optionTypeAlias: normalizedType,
        isVariant: this.data.isDigitalProduct ? false : this.data.option.isVariant,
        isMultiSelect: this.data.option.isMultiSelect ?? !this.data.option.isVariant,
        isRequired: this.data.option.isVariant ? false : (this.data.option.isRequired ?? false),
        inputType: this.data.option.isVariant ? 0 : (this.data.option.inputType ?? 0),
        maxLength: this.data.option.maxLength ?? null,
        validationRegex: this.data.option.validationRegex ?? null,
        allowedFileExtensions: this.data.option.allowedFileExtensions ?? null,
        maxFileSizeBytes: this.data.option.maxFileSizeBytes ?? null,
      };
      this._originalIsVariant = this.data.option.isVariant;
    } else if (this.data?.isDigitalProduct) {
      this._formData = {
        ...this._formData,
        isVariant: false,
      };
    }
    this.#valueSorter.setModel(this._formData.values ?? []);
  }

  override disconnectedCallback(): void {
    super.disconnectedCallback();
    this.#isConnected = false;
  }

  private _toPropertyValueMap(values: UmbPropertyValueData[]): Record<string, unknown> {
    const map: Record<string, unknown> = {};
    for (const value of values) {
      map[value.alias] = value.value;
    }
    return map;
  }

  private _getStringFromPropertyValue(value: unknown): string {
    return typeof value === "string" ? value : "";
  }

  private _getFirstDropdownValue(value: unknown): string {
    if (Array.isArray(value)) {
      const first = value.find((x) => typeof x === "string");
      return typeof first === "string" ? first : "";
    }
    return typeof value === "string" ? value : "";
  }

  private _getBooleanFromPropertyValue(value: unknown, fallback: boolean): boolean {
    if (typeof value === "boolean") return value;
    if (typeof value === "string") {
      if (value.toLowerCase() === "true") return true;
      if (value.toLowerCase() === "false") return false;
    }
    return fallback;
  }

  private _getOptionTypePropertyConfig(): UmbPropertyEditorConfig {
    const typeAliases = [...(this.data?.settings?.optionTypeAliases ?? [])];
    const currentType = this._formData.optionTypeAlias;
    if (currentType && !typeAliases.includes(currentType)) {
      typeAliases.unshift(currentType);
    }
    return [
      {
        alias: "items",
        value: [
          { name: localizeTerm(this, "merchelloProducts_selectTypePlaceholder", "Select type..."), value: "" },
          ...typeAliases.map((alias) => ({
            name: alias.charAt(0).toUpperCase() + alias.slice(1),
            value: alias,
          })),
        ],
      },
    ];
  }

  private _getOptionUiPropertyConfig(): UmbPropertyEditorConfig {
    const uiAliases = this.data?.settings?.optionUiAliases ?? [];
    return [
      {
        alias: "items",
        value: uiAliases.map((alias) => ({
          name: alias.charAt(0).toUpperCase() + alias.slice(1),
          value: alias,
        })),
      },
    ];
  }

  private _getOptionDetailsDatasetValue(): UmbPropertyValueData[] {
    return [
      { alias: "name", value: this._formData.name ?? "" },
      { alias: "alias", value: this._formData.alias ?? "" },
      { alias: "optionTypeAlias", value: this._formData.optionTypeAlias ? [this._formData.optionTypeAlias] : [] },
      { alias: "optionUiAlias", value: this._formData.optionUiAlias ? [this._formData.optionUiAlias] : [] },
      { alias: "isVariant", value: this._formData.isVariant ?? false },
      { alias: "isMultiSelect", value: this._formData.isMultiSelect ?? true },
      { alias: "isRequired", value: this._formData.isRequired ?? false },
    ];
  }

  private _handleOptionDetailsDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const isVariant = this.data?.isDigitalProduct
      ? false
      : this._getBooleanFromPropertyValue(values.isVariant, false);

    this._formData = {
      ...this._formData,
      name: this._getStringFromPropertyValue(values.name),
      alias: this._getStringFromPropertyValue(values.alias),
      optionTypeAlias: this._getFirstDropdownValue(values.optionTypeAlias),
      optionUiAlias: this._getFirstDropdownValue(values.optionUiAlias),
      isVariant,
      isMultiSelect: isVariant ? false : this._getBooleanFromPropertyValue(values.isMultiSelect, true),
      isRequired: isVariant ? false : this._getBooleanFromPropertyValue(values.isRequired, false),
    };
  }

  private async _handleSave(): Promise<void> {
    if (!this._validateForm()) {
      return;
    }

    // Warn if changing isVariant on existing option
    if (this.data?.option && this._originalIsVariant !== this._formData.isVariant) {
      const warningMessage = this._formData.isVariant
        ? localizeTerm(
            this,
            "merchelloProducts_enableGeneratesVariantsWarning",
            "Enabling 'Generates Variants' will create new product variants. You'll need to regenerate variants for this to take effect.",
          )
        : localizeTerm(
            this,
            "merchelloProducts_disableGeneratesVariantsWarning",
            "Disabling 'Generates Variants' will not delete existing variants, but they won't be regenerated.",
          );

      const modalContext = this.#modalManager?.open(this, UMB_CONFIRM_MODAL, {
        data: {
          headline: localizeTerm(this, "merchelloProducts_changeVariantOptionHeadline", "Change Variant Option"),
          content: warningMessage,
          confirmLabel: localizeTerm(this, "merchelloCommon_continue", "Continue"),
          color: "warning",
        },
      });

      try {
        await modalContext?.onSubmit();
      } catch {
        return; // User cancelled
      }
      if (!this.#isConnected) return; // Component disconnected while modal was open
    }

    this.value = {
      isSaved: true,
      option: {
        id: this._formData.id || crypto.randomUUID(),
        name: this._formData.name || "",
        alias: this._formData.alias || null,
        sortOrder: this._formData.sortOrder || 0,
        optionTypeAlias: this._formData.optionTypeAlias || null,
        optionUiAlias: this._formData.optionUiAlias || null,
        isVariant: this._formData.isVariant || false,
        isMultiSelect: this._formData.isVariant ? false : this._formData.isMultiSelect ?? true,
        isRequired: this._formData.isVariant ? false : this._formData.isRequired ?? false,
        inputType: this._formData.isVariant ? 0 : (this._formData.inputType ?? 0),
        maxLength: this._formData.isVariant ? null : (this._formData.maxLength ?? null),
        validationRegex: this._formData.isVariant ? null : (this._formData.validationRegex?.trim() || null),
        allowedFileExtensions: this._formData.isVariant ? null : (this._formData.allowedFileExtensions ?? null),
        maxFileSizeBytes: this._formData.isVariant ? null : (this._formData.maxFileSizeBytes ?? null),
        values: this._formData.values || [],
      },
    };
    this.modalContext?.submit();
  }

  private _handleDelete(): void {
    this.value = {
      isSaved: true,
      isDeleted: true,
    };
    this.modalContext?.submit();
  }

  private _validateForm(): boolean {
    this._hasAttemptedSave = true;
    this._errorMessage = null;

    if (!this._formData.name?.trim()) {
      this._errorMessage = localizeTerm(this, "merchelloProducts_optionNameRequired", "Option name is required");
      return false;
    }
    const isFreeformInput = !this._formData.isVariant && (this._formData.inputType ?? 0) !== 0;
    if (!isFreeformInput && (!this._formData.values || this._formData.values.length === 0)) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloProducts_optionValueRequired",
        "At least one value is required",
      );
      return false;
    }

    const emptyValues = (this._formData.values ?? []).filter((v) => !v.name?.trim());
    if (emptyValues.length > 0) {
      this._errorMessage =
        emptyValues.length === 1
          ? localizeTerm(
              this,
              "merchelloProducts_emptyOptionValueSingle",
              "One option value has an empty name. All values must have a name.",
            )
          : localizeTerm(
              this,
              "merchelloProducts_emptyOptionValuesPlural",
              "%0% option values have empty names. All values must have a name.",
              emptyValues.length,
            );
      return false;
    }

    const nameSet = new Set<string>();
    for (const v of this._formData.values ?? []) {
      const normalized = v.name.trim().toLowerCase();
      if (nameSet.has(normalized)) {
        this._errorMessage = localizeTerm(
          this,
          "merchelloProducts_duplicateOptionValueName",
          'Duplicate value name "%0%". Each value must have a unique name.',
          v.name.trim(),
        );
        return false;
      }
      nameSet.add(normalized);
    }

    return true;
  }

  private async _addValue(): Promise<void> {
    const values = [...(this._formData.values || [])];

    if (values.length > 0 && !values[values.length - 1].name?.trim()) {
      this._errorMessage = localizeTerm(
        this,
        "merchelloProducts_nameCurrentValueFirst",
        "Please name the current value before adding another",
      );
      return;
    }

    this._errorMessage = null;
    values.push({
      id: crypto.randomUUID(),
      name: "",
      fullName: null,
      sortOrder: values.length,
      hexValue: null,
      mediaKey: null,
      priceAdjustment: 0,
      costAdjustment: 0,
      skuSuffix: null,
      weightKg: null,
    });
    this._formData = { ...this._formData, values };
    this.#valueSorter.setModel(values);

    await this.updateComplete;
    const inputs = this.renderRoot.querySelectorAll<HTMLElement>(".value-row uui-input[data-value-name-input]");
    const lastInput = inputs[inputs.length - 1];
    lastInput?.focus();
  }

  private _removeValue(index: number): void {
    const spliced = [...(this._formData.values || [])];
    spliced.splice(index, 1);
    const values = spliced.map((v, i) => ({ ...v, sortOrder: i }));
    this._formData = { ...this._formData, values };
    this.#valueSorter.setModel(values);
  }

  private _updateValue(index: number, field: keyof ProductOptionValueDto, value: string | number | null): void {
    const values = [...(this._formData.values || [])];
    values[index] = { ...values[index], [field]: value };
    this._formData = { ...this._formData, values };

    if (field === "name" && this._errorMessage) {
      this._errorMessage = null;
    }
  }

  private async _openMediaPicker(index: number): Promise<void> {
    const value = this._formData.values?.[index];
    if (!value) return;

    const modalContext = this.#modalManager?.open(this, UMB_MEDIA_PICKER_MODAL, {
      data: {
        multiple: false,
      },
      value: {
        selection: value.mediaKey ? [value.mediaKey] : [],
      },
    });

    try {
      const result = await modalContext?.onSubmit();
      if (!this.#isConnected) return; // Component disconnected while modal was open
      if (result?.selection?.length) {
        this._updateValue(index, "mediaKey", result.selection[0]);
      }
    } catch {
      // User cancelled
    }
  }

  private _clearMedia(index: number): void {
    this._updateValue(index, "mediaKey", null);
  }

  private _renderValueEditor(value: ProductOptionValueDto, index: number): unknown {
    const uiAlias = this._formData.optionUiAlias;
    const isAddon = !this._formData.isVariant;

    return html`
      <div class="value-row ${isAddon ? "is-addon" : ""}" data-value-id=${value.id}>
        <uui-icon class="value-drag-handle" name="icon-navigation"></uui-icon>
        <div class="value-content">
          <div class="value-name-row">
            <uui-input
              data-value-name-input
              label=${localizeTerm(this, "merchelloProducts_valueName", "Value name")}
              .value=${value.name}
              placeholder=${localizeTerm(this, "merchelloProducts_valueName", "Value name")}
              ?error=${this._hasAttemptedSave && !value.name?.trim()}
              @input=${(e: Event) => this._updateValue(index, "name", (e.target as HTMLInputElement).value)}>
            </uui-input>

            ${uiAlias === "colour"
              ? html`
                  <uui-input
                    label=${localizeTerm(this, "merchelloProducts_colour", "Colour")}
                    type="color"
                    class="color-input"
                    .value=${value.hexValue || "#000000"}
                    @input=${(e: Event) => this._updateValue(index, "hexValue", (e.target as HTMLInputElement).value)}>
                  </uui-input>
                `
              : nothing}

            ${uiAlias === "image"
              ? html`
                  <div class="image-picker">
                    ${value.mediaKey
                      ? html`
                          <div class="image-preview" @click=${() => this._openMediaPicker(index)}>
                            <umb-imaging-thumbnail
                              .unique=${value.mediaKey}
                              .width=${40}
                              .height=${40}
                              icon="icon-picture">
                            </umb-imaging-thumbnail>
                          </div>
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloProducts_removeImage", "Remove image")}
                            @click=${() => this._clearMedia(index)}>
                            <uui-icon name="icon-delete"></uui-icon>
                          </uui-button>
                        `
                      : html`
                          <uui-button
                            compact
                            look="secondary"
                            label=${localizeTerm(this, "merchelloProducts_selectImage", "Select image")}
                            @click=${() => this._openMediaPicker(index)}>
                            <uui-icon name="icon-picture"></uui-icon>
                          </uui-button>
                        `}
                  </div>
                `
              : nothing}
          </div>

          ${isAddon
            ? html`
                <div class="addon-fields">
                  <div class="addon-field">
                    <label class="field-label">
                      ${localizeTerm(this, "merchelloProducts_priceDeltaLabel", "Price +/-")}
                    </label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloProducts_priceAdjustment", "Price Adjustment")}
                      type="number"
                      step="0.01"
                      .value=${String(value.priceAdjustment)}
                      placeholder="0.00"
                      @change=${(e: Event) => {
                        const parsed = parseFloat((e.target as HTMLInputElement).value);
                        this._updateValue(index, "priceAdjustment", Number.isFinite(parsed) ? parsed : 0);
                      }}>
                    </uui-input>
                  </div>

                  <div class="addon-field">
                    <label class="field-label">
                      ${localizeTerm(this, "merchelloProducts_costDeltaLabel", "Cost +/-")}
                    </label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloProducts_costAdjustment", "Cost adjustment")}
                      type="number"
                      step="0.01"
                      .value=${String(value.costAdjustment)}
                      placeholder="0.00"
                      @change=${(e: Event) => {
                        const parsed = parseFloat((e.target as HTMLInputElement).value);
                        this._updateValue(index, "costAdjustment", Number.isFinite(parsed) ? parsed : 0);
                      }}>
                    </uui-input>
                  </div>

                  <div class="addon-field sku-field">
                    <label class="field-label">
                      ${localizeTerm(this, "merchelloProducts_skuSuffix", "SKU Suffix")}
                    </label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloProducts_skuSuffix", "SKU Suffix")}
                      .value=${value.skuSuffix || ""}
                      placeholder=${localizeTerm(this, "merchelloProducts_skuSuffixPlaceholder", "e.g., -GW")}
                      @input=${(e: Event) => this._updateValue(index, "skuSuffix", (e.target as HTMLInputElement).value)}>
                    </uui-input>
                  </div>
                </div>

                <div class="addon-fields shipping-fields">
                  <div class="addon-field weight-field">
                    <label class="field-label">
                      ${localizeTerm(this, "merchelloProducts_additionalWeightKg", "+ Weight (kg)")}
                    </label>
                    <uui-input
                      label=${localizeTerm(this, "merchelloCommon_weight", "Weight")}
                      type="number"
                      step="0.001"
                      .value=${value.weightKg != null ? String(value.weightKg) : ""}
                      placeholder="0.000"
                      title=${localizeTerm(
                        this,
                        "merchelloProducts_additionalWeightTooltip",
                        "Additional weight added to the product for shipping",
                      )}
                      @input=${(e: Event) => {
                        const val = (e.target as HTMLInputElement).value;
                        this._updateValue(index, "weightKg", val ? parseFloat(val) : null);
                      }}>
                    </uui-input>
                    <span class="field-hint">
                      ${localizeTerm(this, "merchelloProducts_addedToProductWeight", "Added to product weight")}
                    </span>
                  </div>
                </div>
              `
            : nothing}
        </div>

        <uui-button
          compact
          look="secondary"
          color="danger"
          label=${localizeTerm(this, "merchelloProducts_removeValue", "Remove value")}
          @click=${() => this._removeValue(index)}>
          <uui-icon name="icon-trash"></uui-icon>
        </uui-button>
      </div>
    `;
  }

  private _getMaxValues(): number {
    return this.data?.settings?.maxOptionValuesPerOption ?? 20;
  }

  private _isAtMaxValues(): boolean {
    return (this._formData.values?.length ?? 0) >= this._getMaxValues();
  }

  override render() {
    const isNew = !this.data?.option;
    const valueCount = this._formData.values?.length || 0;
    const maxValues = this._getMaxValues();
    const variantEstimateMessage =
      valueCount === 1
        ? localizeTerm(
            this,
            "merchelloProducts_variantEstimateSingle",
            "Will create 1 variant (when combined with other variant options, this creates a Cartesian product)",
          )
        : localizeTerm(
            this,
            "merchelloProducts_variantEstimatePlural",
            "Will create %0% variants (when combined with other variant options, this creates a Cartesian product)",
            valueCount,
          );

    return html`
      <umb-body-layout
        headline=${isNew
          ? localizeTerm(this, "merchelloProducts_addOption", "Add Option")
          : localizeTerm(this, "merchelloProducts_editOptionHeadline", "Edit Option: %0%", this._formData.name ?? "")}>
        <div class="modal-content">
          ${this._errorMessage
            ? html`
                <div class="error-banner">
                  <uui-icon name="icon-alert"></uui-icon>
                  ${this._errorMessage}
                </div>
              `
            : nothing}

          ${this._formData.isVariant && valueCount > 0
            ? html`
                <div class="info-banner">
                  <uui-icon name="icon-info"></uui-icon>
                  <div>
                    <strong>${localizeTerm(this, "merchelloProducts_variantGeneration", "Variant Generation")}</strong>
                    <p>${variantEstimateMessage}</p>
                  </div>
                </div>
              `
            : nothing}

          ${!this._formData.isVariant && valueCount > 0
            ? html`
                <div class="info-banner addon-info">
                  <uui-icon name="icon-coin"></uui-icon>
                  <div>
                    <strong>
                      ${localizeTerm(this, "merchelloProducts_addonPricingShipping", "Add-on Pricing & Shipping")}
                    </strong>
                    <p>
                      ${localizeTerm(
                        this,
                        "merchelloProducts_addonPricingShippingDescription",
                        "Price, cost, and weight adjustments are added to the base product when customers select this option. Weight affects shipping calculations.",
                      )}
                    </p>
                  </div>
                </div>
              `
            : nothing}
          <uui-box headline=${localizeTerm(this, "merchelloProducts_optionDetails", "Option Details")}>
            <umb-property-dataset
              .value=${this._getOptionDetailsDatasetValue()}
              @change=${this._handleOptionDetailsDatasetChange}>
              <umb-property
                alias="name"
                label=${localizeTerm(this, "merchelloProducts_optionName", "Option Name")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_optionNameDescription",
                  "Customer-facing name for this option",
                )}
                property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
                .validation=${{ mandatory: true }}>
              </umb-property>

              <umb-property
                alias="alias"
                label=${localizeTerm(this, "merchelloCommon_alias", "Alias")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_optionAliasDescription",
                  "Used in code/integrations (auto-generated if empty)",
                )}
                property-editor-ui-alias="Umb.PropertyEditorUi.TextBox">
              </umb-property>

              <umb-property
                alias="optionTypeAlias"
                label=${localizeTerm(this, "merchelloProducts_optionType", "Option Type")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_optionTypeDescription",
                  "Categorise this option (e.g., colour, size, material)",
                )}
                property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
                .config=${this._getOptionTypePropertyConfig()}>
              </umb-property>

              <umb-property
                alias="optionUiAlias"
                label=${localizeTerm(this, "merchelloProducts_displayAs", "Display As")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_displayAsDescription",
                  "How customers select this option on your storefront",
                )}
                property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
                .config=${this._getOptionUiPropertyConfig()}>
              </umb-property>

              ${this.data?.isDigitalProduct
                ? html`
                    <umb-property-layout
                      label=${localizeTerm(this, "merchelloProducts_optionMode", "Option Mode")}
                      description=${localizeTerm(
                        this,
                        "merchelloProducts_digitalOptionModeDescription",
                        "Digital products do not support variant combinations. Options are configured as add-ons.",
                      )}>
                      <div slot="editor">
                        <uui-tag look="secondary">
                          ${localizeTerm(this, "merchelloProducts_addonOnly", "Add-on only")}
                        </uui-tag>
                      </div>
                    </umb-property-layout>
                  `
                : html`
                    <umb-property
                      alias="isVariant"
                      label=${localizeTerm(this, "merchelloProducts_generatesVariants", "Generates Variants")}
                      description=${localizeTerm(
                        this,
                        "merchelloProducts_generatesVariantsDescription",
                        "Creates all combinations (e.g., 3 sizes x 4 colours = 12 variants). If disabled, this is an add-on that modifies price.",
                      )}
                      property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
                    </umb-property>
                  `}

              ${!(this._formData.isVariant ?? false)
                ? html`
                    <umb-property
                      alias="isMultiSelect"
                      label=${localizeTerm(this, "merchelloProducts_allowMultipleSelections", "Allow Multiple Selections")}
                      description=${localizeTerm(
                        this,
                        "merchelloProducts_allowMultipleSelectionsDescription",
                        "Enabled = multi-select. Disabled = single-select (one value only).",
                      )}
                      property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
                    </umb-property>

                    <umb-property
                      alias="isRequired"
                      label=${localizeTerm(this, "merchelloProducts_requiredAddon", "Required Add-on")}
                      description=${localizeTerm(
                        this,
                        "merchelloProducts_requiredAddonDescription",
                        "If enabled, customers must select at least one value from this add-on option before adding to basket.",
                      )}
                      property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
                    </umb-property>
                  `
                : nothing}
            </umb-property-dataset>

            ${!(this._formData.isVariant ?? false)
              ? html`
                  <div class="custom-input-config">
                    <h4>
                      ${localizeTerm(
                        this,
                        "merchelloProducts_customInputPersonalisation",
                        "Custom Input & Personalisation",
                      )}
                    </h4>
                    <div class="custom-input-grid">
                      <label>
                        ${localizeTerm(this, "merchelloProducts_inputType", "Input Type")}
                        <select
                          class="native-select"
                          .value=${String(this._formData.inputType ?? 0)}
                          @change=${(e: Event) => {
                            const nextType = Number((e.target as HTMLSelectElement).value) as OptionInputType;
                            this._formData = { ...this._formData, inputType: nextType };
                          }}
                        >
                          <option value="0">
                            ${localizeTerm(this, "merchelloProducts_inputTypeSelect", "Select (Predefined choices)")}
                          </option>
                          <option value="10">
                            ${localizeTerm(
                              this,
                              "merchelloProducts_inputTypeText",
                              "Text (Single-line engraving / monogram)",
                            )}
                          </option>
                          <option value="20">
                            ${localizeTerm(this, "merchelloProducts_inputTypeTextArea", "TextArea (Multi-line gift note)")}
                          </option>
                          <option value="30">
                            ${localizeTerm(this, "merchelloProducts_inputTypeDate", "Date (Preferred date)")}
                          </option>
                          <option value="40">
                            ${localizeTerm(
                              this,
                              "merchelloProducts_inputTypeNumber",
                              "Number (Custom dimension / numeric value)",
                            )}
                          </option>
                          <option value="50">
                            ${localizeTerm(
                              this,
                              "merchelloProducts_inputTypeFileUpload",
                              "File Upload (Artwork / PDF / image)",
                            )}
                          </option>
                        </select>
                      </label>

                      ${(this._formData.inputType ?? 0) === 10 || (this._formData.inputType ?? 0) === 20
                        ? html`
                            <label>
                              ${localizeTerm(this, "merchelloProducts_maxLength", "Max Length")}
                              <uui-input
                                type="number"
                                min="1"
                                label=${localizeTerm(this, "merchelloProducts_maxLength", "Max Length")}
                                placeholder=${localizeTerm(this, "merchelloProducts_maxLengthPlaceholder", "e.g. 120")}
                                .value=${this._formData.maxLength != null ? String(this._formData.maxLength) : ""}
                                @input=${(e: Event) => {
                                  const raw = (e.target as HTMLInputElement).value.trim();
                                  this._formData = { ...this._formData, maxLength: raw ? Number(raw) : null };
                                }}
                              ></uui-input>
                            </label>
                            <label>
                              ${localizeTerm(
                                this,
                                "merchelloProducts_validationRegexOptional",
                                "Validation Regex (optional)",
                              )}
                              <uui-input
                                label=${localizeTerm(this, "merchelloProducts_validationRegex", "Validation Regex")}
                                placeholder="^[A-Za-z0-9 ]+$"
                                .value=${this._formData.validationRegex ?? ""}
                                @input=${(e: Event) => {
                                  this._formData = {
                                    ...this._formData,
                                    validationRegex: (e.target as HTMLInputElement).value || null,
                                  };
                                }}
                              ></uui-input>
                            </label>
                          `
                        : nothing}

                      ${(this._formData.inputType ?? 0) === 50
                        ? html`
                            <label>
                              ${localizeTerm(
                                this,
                                "merchelloProducts_allowedFileExtensionsLabel",
                                "Allowed File Extensions (comma-separated)",
                              )}
                              <uui-input
                                label=${localizeTerm(
                                  this,
                                  "merchelloProducts_allowedFileExtensions",
                                  "Allowed File Extensions",
                                )}
                                placeholder=".png, .jpg, .pdf"
                                .value=${(this._formData.allowedFileExtensions ?? []).join(", ")}
                                @input=${(e: Event) => {
                                  const list = (e.target as HTMLInputElement).value
                                    .split(/[,\s]+/)
                                    .map((s) => s.trim())
                                    .filter(Boolean);
                                  this._formData = {
                                    ...this._formData,
                                    allowedFileExtensions: list.length > 0 ? list : null,
                                  };
                                }}
                              ></uui-input>
                            </label>
                            <label>
                              ${localizeTerm(this, "merchelloProducts_maxFileSizeBytes", "Max File Size (bytes)")}
                              <uui-input
                                type="number"
                                min="1024"
                                label=${localizeTerm(this, "merchelloProducts_maxFileSizeBytes", "Max File Size (bytes)")}
                                placeholder=${localizeTerm(
                                  this,
                                  "merchelloProducts_maxFileSizePlaceholder",
                                  "5242880 (5 MB)",
                                )}
                                .value=${this._formData.maxFileSizeBytes != null ? String(this._formData.maxFileSizeBytes) : ""}
                                @input=${(e: Event) => {
                                  const raw = (e.target as HTMLInputElement).value.trim();
                                  this._formData = { ...this._formData, maxFileSizeBytes: raw ? Number(raw) : null };
                                }}
                              ></uui-input>
                            </label>
                          `
                        : nothing}
                    </div>
                  </div>
                `
              : nothing}
          </uui-box>

          <uui-box>
            <div class="section-header" slot="headline">
              <span>${localizeTerm(this, "merchelloProducts_optionValues", "Option Values")}</span>
              <span class="value-count">${valueCount}/${maxValues}</span>
            </div>

            <div class="values-list">
              ${this._formData.values && this._formData.values.length > 0
                ? this._formData.values.map((value, index) => this._renderValueEditor(value, index))
                : html`
                    <div class="empty-state">
                      <uui-icon name="icon-list"></uui-icon>
                      <p>${localizeTerm(this, "merchelloProducts_noOptionValuesYet", "No values added yet")}</p>
                      <p class="hint">
                        ${localizeTerm(
                          this,
                          "merchelloProducts_noOptionValuesHint",
                          'Use the "Add Value" button below to add options like Small, Medium, Large',
                        )}
                      </p>
                    </div>
                  `}
            </div>

            <div class="values-footer">
              <uui-button
                compact
                look="primary"
                color="positive"
                @click=${this._addValue}
                label=${localizeTerm(this, "merchelloProducts_addValue", "Add Value")}
                ?disabled=${this._isAtMaxValues()}>
                <uui-icon name="icon-add"></uui-icon>
                ${localizeTerm(this, "merchelloProducts_addValue", "Add Value")}
              </uui-button>
            </div>
          </uui-box>
        </div>

        <div slot="actions" class="modal-actions">
          ${!isNew
            ? html`
                <uui-button
                  class="delete-action"
                  look="secondary"
                  color="danger"
                  @click=${this._handleDelete}
                  label=${localizeTerm(this, "merchelloProducts_deleteOption", "Delete Option")}>
                  <uui-icon name="icon-trash"></uui-icon>
                  ${localizeTerm(this, "merchelloProducts_deleteOption", "Delete Option")}
                </uui-button>
              `
            : nothing}
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${() => this.modalContext?.reject()}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloCommon_save", "Save")}
            ?disabled=${this._isSaving}
            @click=${this._handleSave}>
            <uui-icon name="icon-check"></uui-icon>
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_saving", "Saving...")
              : localizeTerm(this, "merchelloCommon_save", "Save")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .modal-content {
      padding: var(--uui-size-layout-1);
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
    }

    uui-box {
      --uui-box-default-padding: var(--uui-size-space-5);
    }

    .section-header {
      display: flex;
      justify-content: space-between;
      align-items: center;
      gap: var(--uui-size-space-3);
    }

    .value-count {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      font-weight: normal;
    }

    .hint {
      font-size: 0.875rem;
      color: var(--uui-color-text-alt);
      display: block;
      margin: 0;
    }

    .info-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface);
      border-inline-start: 3px solid var(--uui-color-selected);
      border-radius: var(--uui-border-radius);
    }

    .info-banner uui-icon {
      font-size: 24px;
      color: var(--uui-color-selected);
      flex-shrink: 0;
    }

    .info-banner strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
    }

    .info-banner p {
      margin: 0;
      color: var(--uui-color-text-alt);
    }

    .error-banner {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      padding: var(--uui-size-space-3);
      background: color-mix(in srgb, var(--uui-color-danger) 10%, var(--uui-color-surface));
      color: var(--uui-color-danger);
      border-radius: var(--uui-border-radius);
      border-inline-start: 3px solid var(--uui-color-danger);
    }

    .values-list {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-3);
    }

    .values-footer {
      display: flex;
      justify-content: flex-end;
      margin-top: var(--uui-size-space-4);
      padding-top: var(--uui-size-space-3);
      border-top: 1px solid var(--uui-color-border);
    }

    .value-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: flex-start;
      padding: var(--uui-size-space-3);
      background: var(--uui-color-surface-alt);
      border-radius: var(--uui-border-radius);
    }

    .value-row.--umb-sorter-placeholder {
      opacity: 0.3;
    }

    .value-drag-handle {
      cursor: grab;
      color: var(--uui-color-text-alt);
      flex-shrink: 0;
      margin-top: var(--uui-size-space-1);
    }

    .value-drag-handle:active {
      cursor: grabbing;
    }

    .value-row.is-addon {
      padding: var(--uui-size-space-4);
    }

    .value-content {
      flex: 1;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-2);
    }

    .value-name-row {
      display: flex;
      gap: var(--uui-size-space-2);
      align-items: center;
    }

    .value-name-row > uui-input:first-child {
      flex: 1;
    }

    .value-name-row uui-input[error] {
      --uui-input-border-color: var(--uui-color-danger);
    }

    .color-input {
      width: 48px;
      flex-shrink: 0;
    }

    .image-picker {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      flex-shrink: 0;
    }

    .image-preview {
      width: 40px;
      height: 40px;
      border-radius: var(--uui-border-radius);
      overflow: hidden;
      cursor: pointer;
      border: 1px solid var(--uui-color-border);
    }

    .image-preview:hover {
      border-color: var(--uui-color-selected);
    }

    .image-preview umb-imaging-thumbnail {
      width: 100%;
      height: 100%;
    }

    .addon-fields {
      display: flex;
      gap: var(--uui-size-space-3);
      flex-wrap: wrap;
      padding-top: var(--uui-size-space-2);
      border-top: 1px dashed var(--uui-color-border);
    }

    .addon-field {
      flex: 1;
      min-width: 100px;
      max-width: 140px;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .addon-field.sku-field {
      flex: 1.2;
      max-width: 160px;
    }

    .addon-field .field-label {
      font-size: 0.6875rem;
      font-weight: 600;
      color: var(--uui-color-text-alt);
      text-transform: uppercase;
      letter-spacing: 0.025em;
    }

    .addon-field uui-input {
      width: 100%;
    }

    .shipping-fields {
      margin-top: var(--uui-size-space-2);
      padding-top: var(--uui-size-space-2);
      border-top: 1px dashed var(--uui-color-border);
    }

    .shipping-fields .weight-field {
      min-width: 120px;
      max-width: 160px;
    }

    .field-hint {
      font-size: 0.625rem;
      color: var(--uui-color-text-alt);
      font-style: italic;
    }

    .info-banner.addon-info {
      border-inline-start-color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .info-banner.addon-info uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
    }

    .modal-actions {
      display: flex;
      align-items: center;
      gap: var(--uui-size-space-2);
      width: 100%;
    }

    .modal-actions .delete-action {
      margin-inline-end: auto;
    }

    .modal-actions uui-button uui-icon {
      margin-inline-end: var(--uui-size-space-1);
    }

    .empty-state {
      text-align: center;
      padding: var(--uui-size-space-5);
      color: var(--uui-color-text-alt);
    }

    .empty-state uui-icon {
      font-size: 36px;
      opacity: 0.5;
      margin-bottom: var(--uui-size-space-2);
    }

    .empty-state p {
      margin: var(--uui-size-space-2) 0;
    }

    .empty-state strong {
      color: var(--uui-color-text);
    }

    umb-property uui-input,
    umb-property uui-select {
      width: 100%;
    }
  `,
  ];
}

export default MerchelloOptionEditorModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-option-editor-modal": MerchelloOptionEditorModalElement;
  }
}


