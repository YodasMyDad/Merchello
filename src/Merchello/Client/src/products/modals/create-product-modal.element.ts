import { html, css, nothing } from "@umbraco-cms/backoffice/external/lit";
import { customElement, state } from "@umbraco-cms/backoffice/external/lit";
import { UmbModalBaseElement } from "@umbraco-cms/backoffice/modal";
import { UMB_NOTIFICATION_CONTEXT } from "@umbraco-cms/backoffice/notification";
import type { CreateProductModalData, CreateProductModalValue } from "@products/modals/create-product-modal.token.js";
import { MerchelloApi } from "@api/merchello-api.js";
import { MerchelloMissingChoicesController } from "@shared/controllers/missing-choices.controller.js";
import { getStoreSettings } from "@api/store-settings.js";
import type { UmbPropertyDatasetElement, UmbPropertyValueData } from "@umbraco-cms/backoffice/property";
import { UmbPropertyEditorConfigCollection } from "@umbraco-cms/backoffice/property-editor";
import type { UmbPropertyEditorConfig } from "@umbraco-cms/backoffice/property-editor";
import "@umbraco-cms/backoffice/document-type";
import "@products/components/product-warehouse-selector.element.js";
import type { CreateProductRootDto, ElementTypeListItemDto, ProductTypeDto } from "@products/types/product.types.js";
import type { TaxGroupDto } from "@orders/types/order.types.js";
import type { WarehouseListDto } from "@warehouses/types/warehouses.types.js";
import type { WarehouseSelectionChangeDetail } from "@products/components/product-warehouse-selector.element.js";
import { getSelectedWarehouseSetupSummary } from "@products/utils/warehouse-setup.js";
import { modalLayoutStyles } from "@shared/styles/modal-layout.styles.js";
import { localizeTerm } from "@localization/utils/localize.js";

interface FormData {
  rootName: string;
  sku: string;
  price: number;
  productTypeId: string;
  taxGroupId: string;
  warehouseIds: string[];
  elementTypeAlias: string | null;
  isDigitalProduct: boolean;
  trackStock: boolean;
  initialStock: number;
}

interface FormErrors {
  rootName?: string;
  sku?: string;
  price?: string;
  productTypeId?: string;
  taxGroupId?: string;
  warehouseIds?: string;
}

@customElement("merchello-create-product-modal")
export class MerchelloCreateProductModalElement extends UmbModalBaseElement<
  CreateProductModalData,
  CreateProductModalValue
> {
  #notificationContext?: typeof UMB_NOTIFICATION_CONTEXT.TYPE;

  @state() private _isLoading = true;
  @state() private _isSaving = false;
  @state() private _isSimpleMode = false;
  @state() private _productTypes: ProductTypeDto[] = [];
  @state() private _taxGroups: TaxGroupDto[] = [];
  @state() private _warehouses: WarehouseListDto[] = [];
  @state() private _elementTypes: ElementTypeListItemDto[] = [];
  @state() private _formData: FormData = {
    rootName: "",
    sku: "",
    price: 0,
    productTypeId: "",
    taxGroupId: "",
    warehouseIds: [],
    elementTypeAlias: null,
    isDigitalProduct: false,
    trackStock: false,
    initialStock: 0,
  };
  @state() private _errors: FormErrors = {};

  private readonly _elementTypePickerConfig = new UmbPropertyEditorConfigCollection([
    { alias: "validationLimit", value: { min: 0, max: 1 } },
    { alias: "onlyPickElementTypes", value: true },
  ]);

  #missingChoices = new MerchelloMissingChoicesController(this);

  constructor() {
    super();
    this.consumeContext(UMB_NOTIFICATION_CONTEXT, (ctx) => {
      this.#notificationContext = ctx;
    });
  }

  override async connectedCallback(): Promise<void> {
    super.connectedCallback();
    await this._loadLookupData();
  }

  private async _loadLookupData(): Promise<void> {
    this._isLoading = true;

    const [storeSettings, productTypesResult, taxGroupsResult, warehousesResult, elementTypesResult] = await Promise.all([
      getStoreSettings(),
      MerchelloApi.getProductTypes(),
      MerchelloApi.getTaxGroups(),
      MerchelloApi.getWarehousesList(),
      MerchelloApi.getElementTypes(),
    ]);

    this._isSimpleMode = storeSettings.isSimpleMode;
    this.#missingChoices.report(
      "lists",
      productTypesResult.error ?? taxGroupsResult.error ?? warehousesResult.error ?? elementTypesResult.error,
      () => this._loadLookupData(),
    );

    // Check for errors
    if (productTypesResult.error || taxGroupsResult.error || warehousesResult.error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloCommon_failedToLoad", "Failed to load data"),
          message: localizeTerm(
            this,
            "merchelloProducts_failedToLoadCreateLookups",
            "Could not load product types, tax groups, or warehouses. Please try again.",
          ),
        },
      });
      this._isLoading = false;
      return;
    }

    if (productTypesResult.data) {
      this._productTypes = productTypesResult.data;
    }
    if (taxGroupsResult.data) {
      this._taxGroups = taxGroupsResult.data;
    }
    if (warehousesResult.data) {
      this._warehouses = warehousesResult.data;
    }
    if (elementTypesResult.data) {
      this._elementTypes = elementTypesResult.data;
    }

    // Set default values if only one option exists (or pre-select sensible first option in Simple Mode).
    // After a retry the user may have chosen already.
    const canPreselect = (count: number): boolean => count === 1 || (this._isSimpleMode && count > 0);
    if (!this._formData.productTypeId && canPreselect(this._productTypes.length)) {
      this._formData = { ...this._formData, productTypeId: this._productTypes[0].id };
    }
    if (!this._formData.taxGroupId && canPreselect(this._taxGroups.length)) {
      this._formData = { ...this._formData, taxGroupId: this._taxGroups[0].id };
    }
    if (this._isSimpleMode) {
      const defaultWhId = storeSettings.defaultWarehouseId ?? this._warehouses[0]?.id;
      if (defaultWhId) {
        this._formData = { ...this._formData, warehouseIds: [defaultWhId] };
      }
    } else if (this._warehouses.length === 1) {
      this._formData = { ...this._formData, warehouseIds: [this._warehouses[0].id] };
    }

    this._isLoading = false;
  }

  private _validate(): boolean {
    const errors: FormErrors = {};

    if (!this._formData.rootName.trim()) {
      errors.rootName = localizeTerm(this, "merchelloProducts_productNameRequired", "Product name is required");
    }

    if (!this._formData.sku.trim()) {
      errors.sku = localizeTerm(this, "merchelloProducts_skuRequired", "SKU is required");
    }

    if (this._formData.price < 0) {
      errors.price = localizeTerm(this, "merchelloProducts_priceMinZero", "Price must be 0 or greater");
    }

    if (!this._formData.productTypeId) {
      errors.productTypeId = localizeTerm(this, "merchelloProducts_productTypeRequired", "Product type is required");
    }

    if (!this._formData.taxGroupId) {
      errors.taxGroupId = localizeTerm(this, "merchelloProducts_taxGroupRequired", "Tax group is required");
    }

    if (!this._isSimpleMode && !this._formData.isDigitalProduct && this._formData.warehouseIds.length === 0) {
      errors.warehouseIds = localizeTerm(
        this,
        "merchelloProducts_warehouseRequired",
        "At least one warehouse is required",
      );
    }

    this._errors = errors;
    return Object.keys(errors).length === 0;
  }

  private async _handleSubmit(): Promise<void> {
    if (!this._validate()) {
      return;
    }

    this._isSaving = true;

    const request: CreateProductRootDto = {
      rootName: this._formData.rootName,
      productTypeId: this._formData.productTypeId,
      taxGroupId: this._formData.taxGroupId,
      warehouseIds: this._formData.isDigitalProduct ? [] : this._formData.warehouseIds,
      isDigitalProduct: this._formData.isDigitalProduct,
      digitalDeliveryMethod: this._formData.isDigitalProduct ? "InstantDownload" : undefined,
      elementTypeAlias: this._formData.elementTypeAlias,
      defaultVariant: {
        sku: this._formData.sku,
        price: this._formData.price,
        costOfGoods: 0,
        ...(this._isSimpleMode && !this._formData.isDigitalProduct
          ? {
              trackStock: this._formData.trackStock,
              initialStock: this._formData.trackStock ? Math.max(0, this._formData.initialStock) : 0,
            }
          : {}),
      },
    };

    const { data, error } = await MerchelloApi.createProduct(request);

    if (error) {
      this.#notificationContext?.peek("danger", {
        data: {
          headline: localizeTerm(this, "merchelloProducts_failedToCreateProduct", "Failed to create product"),
          message:
            error.message ||
            localizeTerm(this, "merchelloProducts_errorCreatingProduct", "An error occurred while creating the product"),
        },
      });
      this._isSaving = false;
      return;
    }

    this.#notificationContext?.peek("positive", {
      data: {
        headline: localizeTerm(this, "merchelloProducts_productCreated", "Product created"),
        message: localizeTerm(
          this,
          "merchelloProducts_productCreatedMessage",
          '"%0%" has been created successfully',
          this._formData.rootName,
        ),
      },
    });

    this.value = { isCreated: true, productId: data?.id };
    this.modalContext?.submit();
  }

  private _handleClose(): void {
    this.value = { isCreated: false };
    this.modalContext?.reject();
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

  private _getElementTypeSelectionKey(): string | undefined {
    const alias = this._formData.elementTypeAlias;
    if (!alias) return undefined;
    const match = this._elementTypes.find((t) => t.alias.toLowerCase() === alias.toLowerCase());
    return match?.key;
  }

  private async _setElementTypeAliasFromSelectionValue(value: unknown): Promise<void> {
    const selectedRawValue = this._getFirstDropdownValue(value);
    const selectedKey = selectedRawValue
      .split(",")
      .map((x) => x.trim())
      .filter(Boolean)[0];

    let selectedType = this._elementTypes.find((t) => t.key === selectedKey);

    if (selectedKey && !selectedType) {
      const { data } = await MerchelloApi.getElementTypes();
      if (data) {
        this._elementTypes = data;
        selectedType = data.find((t) => t.key === selectedKey);
      }
    }

    this._formData = { ...this._formData, elementTypeAlias: selectedType?.alias ?? null };
  }

  private _handleWarehouseToggle(warehouseId: string, checked: boolean): void {
    const warehouseIds = this._formData.warehouseIds;
    this._formData = checked
      ? { ...this._formData, warehouseIds: [...warehouseIds, warehouseId] }
      : { ...this._formData, warehouseIds: warehouseIds.filter((id) => id !== warehouseId) };

    if (this._errors.warehouseIds) {
      this._errors = { ...this._errors, warehouseIds: undefined };
    }
  }

  private _handleWarehouseSelectionChange(e: CustomEvent<WarehouseSelectionChangeDetail>): void {
    this._handleWarehouseToggle(e.detail.warehouseId, e.detail.checked);
  }

  private _getProductTypePropertyConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(this, "merchelloProducts_selectProductTypePlaceholder", "Select product type..."),
            value: "",
          },
          ...this._productTypes.map((productType) => ({
            name: productType.name,
            value: productType.id,
          })),
        ],
      },
    ];
  }

  private _getTaxGroupPropertyConfig(): UmbPropertyEditorConfig {
    return [
      {
        alias: "items",
        value: [
          {
            name: localizeTerm(this, "merchelloProducts_selectTaxGroupPlaceholder", "Select tax group..."),
            value: "",
          },
          ...this._taxGroups.map((taxGroup) => ({
            name: taxGroup.name,
            value: taxGroup.id,
          })),
        ],
      },
    ];
  }

  private _getDatasetValue(): UmbPropertyValueData[] {
    const elementTypeKey = this._getElementTypeSelectionKey();

    return [
      { alias: "rootName", value: this._formData.rootName },
      { alias: "sku", value: this._formData.sku },
      { alias: "price", value: this._formData.price },
      { alias: "productTypeId", value: this._formData.productTypeId ? [this._formData.productTypeId] : [] },
      { alias: "taxGroupId", value: this._formData.taxGroupId ? [this._formData.taxGroupId] : [] },
      { alias: "elementTypeAlias", value: elementTypeKey },
      { alias: "isDigitalProduct", value: this._formData.isDigitalProduct },
    ];
  }

  private _handleDatasetChange(e: Event): void {
    const dataset = e.target as UmbPropertyDatasetElement;
    const values = this._toPropertyValueMap(dataset.value ?? []);
    const priceValue = typeof values.price === "number"
      ? values.price
      : Number(this._getStringFromPropertyValue(values.price));

    this._formData = {
      ...this._formData,
      rootName: this._getStringFromPropertyValue(values.rootName),
      sku: this._getStringFromPropertyValue(values.sku),
      price: Number.isFinite(priceValue) ? priceValue : 0,
      productTypeId: this._getFirstDropdownValue(values.productTypeId),
      taxGroupId: this._getFirstDropdownValue(values.taxGroupId),
      isDigitalProduct: Boolean(values.isDigitalProduct),
    };

    if (Object.keys(this._errors).length > 0) {
      this._errors = {};
    }

    void this._setElementTypeAliasFromSelectionValue(values.elementTypeAlias);
  }

  override render() {
    return html`
      <umb-body-layout headline=${localizeTerm(this, "merchelloProducts_addProduct", "Add Product")}>
        ${this._isLoading ? this._renderLoading() : this._renderForm()}
        <div slot="actions">
          <uui-button
            look="secondary"
            label=${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
            @click=${this._handleClose}
            ?disabled=${this._isSaving}>
            ${localizeTerm(this, "merchelloCommon_cancel", "Cancel")}
          </uui-button>
          <uui-button
            look="primary"
            color="positive"
            label=${localizeTerm(this, "merchelloProducts_createProduct", "Create Product")}
            @click=${this._handleSubmit}
            ?disabled=${this._isLoading || this._isSaving}
            .state=${this._isSaving ? "waiting" : undefined}>
            ${this._isSaving
              ? localizeTerm(this, "merchelloCommon_creating", "Creating...")
              : localizeTerm(this, "merchelloProducts_createProduct", "Create Product")}
          </uui-button>
        </div>
      </umb-body-layout>
    `;
  }

  private _renderLoading() {
    return html`
      <div class="loading-container">
        <uui-loader-bar></uui-loader-bar>
      </div>
    `;
  }

  private _renderWarehouseSelector() {
    const selectedWarehouseIds = this._formData.warehouseIds;

    return html`
      <merchello-product-warehouse-selector
        .warehouses=${this._warehouses}
        .selectedWarehouseIds=${selectedWarehouseIds}
        .showConfigureLinks=${false}
        @warehouse-selection-change=${this._handleWarehouseSelectionChange}>
      </merchello-product-warehouse-selector>
    `;
  }

  private _renderWarehouseSetupWarning(): unknown {
    const summary = getSelectedWarehouseSetupSummary(this._warehouses, this._formData.warehouseIds);
    if (summary.selectedNeedsSetupCount === 0 && summary.missingSelectedIdsCount === 0) {
      return nothing;
    }

    const warnings: string[] = [];
    if (summary.selectedNeedsSetupCount > 0) {
      warnings.push(
        summary.selectedNeedsSetupCount === 1
          ? localizeTerm(
              this,
              "merchelloProducts_warehouseMissingSetupSingle",
              "1 selected warehouse is missing regions or shipping options",
            )
          : localizeTerm(
              this,
              "merchelloProducts_warehousesMissingSetupPlural",
              "%0% selected warehouses are missing regions or shipping options",
              summary.selectedNeedsSetupCount,
            ),
      );
    }
    if (summary.missingSelectedIdsCount > 0) {
      warnings.push(
        summary.missingSelectedIdsCount === 1
          ? localizeTerm(
              this,
              "merchelloProducts_warehouseNotFoundSingle",
              "1 selected warehouse reference could not be found",
            )
          : localizeTerm(
              this,
              "merchelloProducts_warehousesNotFoundPlural",
              "%0% selected warehouse references could not be found",
              summary.missingSelectedIdsCount,
            ),
      );
    }

    return html`
      <div class="warehouse-setup-warning-banner" role="status">
        <uui-icon name="icon-alert"></uui-icon>
        <div>
          <strong>
            ${localizeTerm(this, "merchelloProducts_warehouseSetupNeedsAttention", "Warehouse setup needs attention")}
          </strong>
          <p>${warnings.join(". ")}.</p>
          <p class="hint">
            ${localizeTerm(
              this,
              "merchelloProducts_warehouseSetupWarningHint",
              "Product creation is still allowed, but shipping availability may be incomplete.",
            )}
          </p>
        </div>
      </div>
    `;
  }

  private _renderForm() {
    const errorMessages = Object.values(this._errors).filter((error): error is string => !!error);

    return html`
      <div class="form-content">
        ${this.#missingChoices.render()}
        ${errorMessages.length > 0
          ? html`
              <div class="error-summary">
                <strong>
                  ${localizeTerm(
                    this,
                    "merchelloProducts_fixErrorsBeforeCreating",
                    "Please fix the following before creating the product:",
                  )}
                </strong>
                ${errorMessages.map((message) => html`<div>${message}</div>`)}
              </div>
            `
          : nothing}

        <umb-property-dataset
          .value=${this._getDatasetValue()}
          @change=${this._handleDatasetChange}>
          <umb-property
            alias="rootName"
            label=${localizeTerm(this, "merchelloProducts_productName", "Product Name")}
            description=${localizeTerm(
              this,
              "merchelloProducts_productNameDescription",
              "The name that will be displayed to customers",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="sku"
            label=${localizeTerm(this, "merchelloCommon_sku", "SKU")}
            description=${localizeTerm(
              this,
              "merchelloProducts_createSkuDescription",
              "Stock Keeping Unit - a unique identifier for this product",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.TextBox"
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="price"
            label=${localizeTerm(this, "merchelloCommon_price", "Price")}
            description=${localizeTerm(
              this,
              "merchelloProducts_basePriceDescription",
              "The base price for this product",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Decimal"
            .config=${[{ alias: "validationRange", value: { min: 0 } }, { alias: "step", value: 0.01 }]}
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="productTypeId"
            label=${localizeTerm(this, "merchelloProducts_productType", "Product Type")}
            description=${localizeTerm(
              this,
              "merchelloProducts_productTypeDescription",
              "Categorise this product for reporting and organisation",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            .config=${this._getProductTypePropertyConfig()}
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="taxGroupId"
            label=${localizeTerm(this, "merchelloProducts_taxGroup", "Tax Group")}
            description=${localizeTerm(
              this,
              "merchelloProducts_taxGroupDescription",
              "The tax rate that applies to this product",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Dropdown.Single"
            .config=${this._getTaxGroupPropertyConfig()}
            .validation=${{ mandatory: true }}>
          </umb-property>

          <umb-property
            alias="elementTypeAlias"
            label=${localizeTerm(this, "merchelloProducts_elementType", "Element Type")}
            description=${localizeTerm(
              this,
              "merchelloProducts_elementTypeDescription",
              "Optional: select an Element Type to add custom properties to this product",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.DocumentTypePicker"
            .config=${this._elementTypePickerConfig}>
          </umb-property>

          <umb-property
            alias="isDigitalProduct"
            label=${localizeTerm(this, "merchelloProducts_digitalProduct", "Digital Product")}
            description=${localizeTerm(
              this,
              "merchelloProducts_digitalProductDescription",
              "Delivered electronically with no shipping or warehouse stock required",
            )}
            property-editor-ui-alias="Umb.PropertyEditorUi.Toggle">
          </umb-property>

        </umb-property-dataset>

        ${this._formData.isDigitalProduct
          ? nothing
          : this._isSimpleMode
          ? html`
              <umb-property-layout
                label=${localizeTerm(this, "merchelloProducts_trackInventory", "Track Inventory")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_createTrackInventoryDescription",
                  "Enable to limit purchases to available stock. Leave off for unlimited availability.",
                )}>
                <div slot="editor">
                  <uui-toggle
                    label=${localizeTerm(this, "merchelloProducts_trackInventory", "Track Inventory")}
                    .checked=${this._formData.trackStock}
                    @change=${(e: Event) => {
                      this._formData = {
                        ...this._formData,
                        trackStock: (e.target as HTMLInputElement).checked,
                      };
                    }}>
                    <uui-visually-hidden>
                      ${localizeTerm(this, "merchelloProducts_trackInventory", "Track Inventory")}
                    </uui-visually-hidden>
                  </uui-toggle>
                </div>
              </umb-property-layout>

              ${this._formData.trackStock
                ? html`
                    <umb-property-layout
                      label=${localizeTerm(this, "merchelloProducts_quantityAvailable", "Quantity Available")}
                      description=${localizeTerm(
                        this,
                        "merchelloProducts_initialStockDescription",
                        "Initial stock quantity for this product.",
                      )}>
                      <div slot="editor">
                        <uui-input
                          label=${localizeTerm(this, "merchelloProducts_quantityAvailable", "Quantity Available")}
                          type="number"
                          min="0"
                          .value=${String(this._formData.initialStock)}
                          @input=${(e: Event) => {
                            const val = parseInt((e.target as HTMLInputElement).value, 10);
                            this._formData = {
                              ...this._formData,
                              initialStock: Number.isFinite(val) && val >= 0 ? val : 0,
                            };
                          }}>
                        </uui-input>
                      </div>
                    </umb-property-layout>
                  `
                : nothing}
            `
          : html`
              <umb-property-layout
                label=${localizeTerm(this, "merchello_warehouses", "Warehouses")}
                description=${localizeTerm(
                  this,
                  "merchelloProducts_selectWarehousesDescription",
                  "Select which warehouses stock this product",
                )}
                mandatory
                ?invalid=${!!this._errors.warehouseIds}>
                <div slot="editor">
                  ${this._renderWarehouseSelector()}
                </div>
                ${this._errors.warehouseIds ? html`<span class="error-message">${this._errors.warehouseIds}</span>` : nothing}
              </umb-property-layout>
              ${this._renderWarehouseSetupWarning()}
            `}
      </div>
    `;
  }

  static override readonly styles = [
    modalLayoutStyles,
    css`
    :host {
      display: block;
    }

    .loading-container {
      padding: var(--uui-size-layout-2);
    }

    .form-content {
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-5);
      padding: var(--uui-size-layout-1);
    }

    umb-property uui-input,
    umb-property uui-select,
    umb-property uui-textarea,
    umb-property-layout uui-input,
    umb-property-layout uui-select,
    umb-property-layout uui-textarea {
      width: 100%;
    }

    .warehouse-setup-warning-banner {
      display: flex;
      gap: var(--uui-size-space-3);
      padding: var(--uui-size-space-3);
      margin-top: var(--uui-size-space-1);
      border: 1px solid var(--merchello-color-warning-status-background, #8a6500);
      border-inline-start: 4px solid var(--merchello-color-warning-status-background, #8a6500);
      border-radius: var(--uui-border-radius);
      background: color-mix(in srgb, var(--uui-color-warning) 14%, var(--uui-color-surface));
    }

    .warehouse-setup-warning-banner uui-icon {
      color: var(--merchello-color-warning-status-background, #8a6500);
      flex-shrink: 0;
    }

    .warehouse-setup-warning-banner strong {
      display: block;
      margin-bottom: var(--uui-size-space-1);
    }

    .warehouse-setup-warning-banner p {
      margin: 0;
    }

    .hint {
      color: var(--uui-color-text-alt);
      font-style: italic;
      margin: 0;
    }

    .error-summary {
      color: var(--uui-color-danger);
      font-size: var(--uui-type-small-size);
      margin: 0;
      display: flex;
      flex-direction: column;
      gap: var(--uui-size-space-1);
    }

    .error-message {
      color: var(--uui-color-danger);
      display: block;
      font-size: var(--uui-type-small-size);
      margin-top: var(--uui-size-space-1);
    }

    [slot="actions"] {
      display: flex;
      gap: var(--uui-size-space-2);
      justify-content: flex-end;
    }
  `,
  ];
}

export default MerchelloCreateProductModalElement;

declare global {
  interface HTMLElementTagNameMap {
    "merchello-create-product-modal": MerchelloCreateProductModalElement;
  }
}

